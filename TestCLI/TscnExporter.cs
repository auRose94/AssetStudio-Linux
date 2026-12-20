// TestCLI/TscnExporter.cs
//
// Export a Unity scene bundle to a Godot .tscn, following the project's established
// convention (see Output/scenes/MainMap.tscn):
//
//   - GameObject whose name (minus " (N)" suffix) matches a prefab GLB on disk:
//         [node name="X" parent="P" instance=ExtResource("n")]
//         transform = Transform3D(...)
//     The prefab GLB already contains its full subtree -> do NOT recurse into children.
//
//   - Other GameObjects with a MeshFilter/SkinnedMeshRenderer mesh:
//         [node name="X" type="Node3D" parent="P"]
//         transform = Transform3D(...)
//         [node name="X_mesh" parent="P/X" instance=ExtResource("n")]
//     The mesh is exported once to models/maps/<map>/<Map>_<go>_<mesh>.glb and shared
//     by every GO that uses the same mesh object.
//
//   - Everything else:
//         [node name="X" type="Node3D" parent="P"]
//         transform = Transform3D(...)
//
// Unity (LH, Y-up) -> Godot (RH, Y-up) local TRS — identical to PrefabExporter and
// GltfExporter so instanced GLBs compose correctly:
//   position  (x, y, -z)
//   rotation  (qx, qy, qz, qw) — basis conversion handles handedness
//   scale     passthrough
// The .tscn Transform3D(...) takes the 9 basis values row-major, then origin
// (verified against Godot 4.8 headless parse).
//
// Hardening: per-node non-finite TRS guard, scale degenerate clamp, name sanitization
// + per-parent dedup, per-mesh export isolation (one bad mesh never kills the scene),
// res:// paths derived from an explicit project root (no substring heuristics).

using AssetStudio;
using ASMaterial = AssetStudio.Material;
using ASMatrix = AssetStudio.Matrix4x4;
using SharpGLTF.Materials;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SN = System.Numerics;

class TscnExporter
{
        public class TscnResult
    {
        /// <summary>Set when --prefab-audit is on: (prefab, prefabMesh, ownMesh, baked) per instance.</summary>
        public List<(string prefab, string prefabMesh, string ownMesh, bool baked, string how)> PrefabAudit;
        /// <summary>Top "GameObject name [reason]" entries for nodes left with no mesh.</summary>
        public List<(string what, int count)> NoMeshTally;
        public string OutPath = null;
        public int TotalNodes;
        public int PrefabInstances;
        public int MeshNodes;
        public int Containers;
        public int MeshesExported;
        public int MeshesFailed;
        public int Skinned;
        public int RecoveredFromCollider;   // baked object recovered via its MeshCollider
        public int BuiltinPrimitives;       // meshes that live in Unity's unshipped built-ins
        public int BatchedEmptyRenderers;   // renderers Unity gave subMeshCount == 0 (no geometry)
        public int BatchedSubmeshOwned;     // renderers whose submesh is already inside an emitted blob
        public int BatchedBlobs;            // combined meshes emitted, chosen via m_StaticBatchInfo
        public int TerrainsEmitted;         // Unity Terrain components turned into heightmap GLBs
        public int InstanceOverrides;       // prefab-instance children re-emitted as editable overrides
        public int WaterStandins;           // water planes given the translucent blue stand-in
        public int TerrainsFailed;          // Terrain components whose TerrainData could not be decoded
        public int BakedIdentity;           // baked object exported as-is with identity TRS
        public int BakedDuplicatesSuppressed;  // renderers collapsed onto an already-emitted blob
        public int BakedPrefabMatched;      // baked GOs handled by a prefab instance instead
        public int RecoveredDistinctMeshes;    // distinct original meshes recovered via collider
        public long BlobMaterialSlots;         // blob submesh slots given a material (out of the count below)
        public long BlobMaterialSlotCount;     // blob submesh slots covered by the ownership map
        // ---- MonoBehaviour container emission (MonoBehaviourContainer.gd children) ----
        public int MonoBehaviours;             // container nodes emitted
        public int MonoClassResolved;          // real script class name resolved via MonoScript
        public int MonoGuidResolved;           // script guid found in guid_assets.json
        public int MonoScriptUnresolved;       // m_Script PPtr did not resolve -> "MonoBehaviour" fallback
        public int MonoNoFields;               // typetree missing -> minimal typed-fields dict
        public int MonoNameCollisions;         // container name collided with an existing node name
        // ---- prefab-internal MonoBehaviour container emission (children of a prefab instance) ----
        public int MonoPrefabEmit;             // prefab-subtree container nodes emitted
        public int MonoPrefabClassResolved;    // prefab-subtree container with a real script class name
        public int MonoPrefabScriptUnresolved; // prefab-subtree container whose m_Script did not resolve
        public long Bytes;
        public string Error = null;
        public List<string> Warnings = new List<string>();
    }

    // One emitted node, in DFS order (parent before children).
    class NodeRec
    {
        public string Name;
        public string Parent;     // "." for direct children of the root
        public string Kind;       // "container" | "instance" | "mesh" | "meshinstance" | "mono"
        public string ExtId;      // assigned for instance/mesh
        public string MeshKey;    // set for mesh nodes (index into mesh order)
        public bool TopLevel;     // ignore the parent's transform (static-batched blobs)
        public List<string> Props; // verbatim property lines (Kind == "mono")
        public float[] B = new float[9];
        public float[] O = new float[3];
    }

    // A prefab-instance child override: the shipped scene bundle is FULLY FLATTENED
    // (Unity builds contain no PrefabInstance objects), so the scene's own children of an
    // instance root carry the final, override-applied local transforms - the exact data
    // the source project kept as prefab-internal m_Modifications and that used to be
    // dropped (pawnshop pipe_straight_b (8): child "default" pos z=-1, rot -90 deg Z,
    // which made the pipe spear through the building). We re-emit each scene child's TRS
    // as a Godot editable-instance override; the scene TRS is authoritative, so this is
    // correct whether or not it differs from the prefab default.
    class InstanceOverrideRec
    {
        public string EditablePath; // tscn path of the instance node (for [editable path=...])
        public string NodeParent;   // parent for the override node: instancePath + "/" + the
                                    // GLB's internal root node (a prefab GLB imports as
                                    // instanceNode -> glTF root -> children, so overrides for
                                    // prefab-root-level children hang off the glTF root)
        public string ChildName;    // must match the GLB's node name (Godot matches by name)
        public int Index;           // child position among the instance's children
        public float[] B = new float[9];
        public float[] O = new float[3];
    }

    class MeshJob
    {
        public AssetStudio.Mesh Mesh;
        public MaterialBuilder[] Mats;
        public string GlbPath;
        public string GoName;
        public string MeshName;
        public bool Skinned;
        public bool Failed;
    }

    /// <summary>
    /// Set by --prefab-audit: record, for every GameObject the exporter replaces with a
    /// name-matched prefab instance, what mesh that GameObject actually carried. A name match
    /// is a guess; this makes the guess auditable instead of silent.
    /// </summary>
    public static bool PrefabAudit;

    /// <summary>
    /// Emit Rx(180) on the synthetic _mesh child for Quake BSP entities.
    ///
    /// Reproduces what the hand-fixed reference scene does, and is OFF by default because the
    /// direction could not be verified - see the note by IsBspEntity below.
    /// </summary>
    public static bool BspBrushChildFlip;

    public static int BspBrushChildFlips;

    // ---------------------------------------------------- MonoBehaviour emission
    //
    // Every MonoBehaviour on every exported GameObject is emitted as a child node
    // running the port's generic container script (MonoBehaviourContainer.gd):
    //
    //   [node name="{ClassName}" type="Node3D" parent="{path}"]
    //    script = ExtResource("N")                ; res://KoboldKare/Scripts/MonoBehaviourContainer.gd
    //    unity_class = "{RealUnityClassName}"     ; from the MonoScript, guid-resolved via the catalog
    //    unity_guid = "{script guid}"
    //    fields = { full serialized field dict }
    //
    // The fields dict reproduces the shape the old DB-driven exporter wrote (see
    // legacy port scenes (now KodotKare/) e.g. KodotKare/prefabs/DragonMailboxPrefab.tscn): PPtr refs as {"fileID": N} (same-file),
    // script refs as GUID strings, nested dicts/lists as Godot literals, x/y/z-only
    // dicts as Vector3(...), r/g/b dicts as Color(...). External refs we cannot
    // guid-resolve keep their identity as {"fileID": N, "file": "CAB-..."}.

    /// <summary>Master switch (--no-mono on the --tscn path). On by default: without it a
    /// freshly exported map can never grow gameplay, because no component data ships.</summary>
    public static bool EmitMonoBehaviours = true;

    /// <summary>res:// path of the container script, relative to the target Godot project.
    /// The port keeps it at KoboldKare/Scripts/MonoBehaviourContainer.gd (KodotKare tree),
    /// the same path every old prefab .tscn references.</summary>
    public static string ContainerScriptResPath = "res://KoboldKare/Scripts/MonoBehaviourContainer.gd";

    /// <summary>Prebuilt catalog guid -> {class, path, kind} (KodotKare/asset_catalog/
    /// guid_assets.json). Bundles do not carry .cs meta guids, so script guids are
    /// recovered by REVERSE lookup on the MonoScript's class name (kind == "cs" rows;
    /// only one duplicated script class name exists in the catalog: RichTextHelper).</summary>
    public static string GuidMapPath = "/home/rose/Work/kodot-kare/KodotKare/asset_catalog/guid_assets.json";

    static Dictionary<string, string> s_guidByScriptClass;
    static bool s_guidMapAttempted;
    static readonly object s_guidMapLock = new object();

    /// <summary>class name -> script guid, from guid_assets.json (cs rows only). Loaded
    /// once per process; a missing/unreadable map degrades to guid-less containers.</summary>
    static Dictionary<string, string> ScriptClassToGuid()
    {
        lock (s_guidMapLock)
        {
            if (s_guidMapAttempted) return s_guidByScriptClass;
            s_guidMapAttempted = true;
            s_guidByScriptClass = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(GuidMapPath));
                foreach (var kv in doc.RootElement.EnumerateObject())
                {
                    if (!kv.Value.TryGetProperty("kind", out var kind) || kind.GetString() != "cs")
                        continue;
                    if (!kv.Value.TryGetProperty("class", out var clsEl)) continue;
                    var cls = clsEl.GetString();
                    if (string.IsNullOrEmpty(cls)) continue;
                    // A duplicated class name keeps the first guid deterministically.
                    if (!s_guidByScriptClass.ContainsKey(cls)) s_guidByScriptClass[cls] = kv.Name;
                }
                Console.WriteLine($"[tscn] guid map: {s_guidByScriptClass.Count} script class(es) from {GuidMapPath}");
            }
            catch (Exception e)
            {
                Console.WriteLine($"[tscn] WARN guid map unreadable ({e.Message}); " +
                                  "MonoBehaviour containers will carry no script guids");
            }
            return s_guidByScriptClass;
        }
    }

    /// <summary>Per-export context for converting serialized values into Godot literals.</summary>
    class MonoEmitCtx
    {
        public AssetsManager Am;
        public SerializedFile SceneFile;              // file owning the MonoBehaviour
        public Dictionary<string, string> ClassToGuid;
        public int GuidRefs;                          // PPtrs rendered as guid strings
    }

    static string GdString(string s)
    {
        var sb = new System.Text.StringBuilder("\"");
        foreach (var c in s ?? "")
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    // Raw control bytes (0x00-0x1f, 0x7f) make the .tscn unparseable — they
                    // have come through ManagedReference type records that were read as raw
                    // memory (Penetrable.listeners RefIds, mod 2964696240, 2026-10-31). Emit
                    // them as \uXXXX so the file always parses; the value is already garbage
                    // upstream, this only keeps the container loadable.
                    if (c < ' ' || c == 0x7f) sb.Append($"\\u{(int)c:x4}");
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    // %.6g equivalent (the old DB emitter used Python :.6g; keeps files small and
    // matches values like 3.40282e+38 seen in the old prefab exports).
    static string GdFloat(double v)
    {
        if (double.IsNaN(v) || double.IsInfinity(v)) return "0";
        return v.ToString("G6", CultureInfo.InvariantCulture);
    }

    /// <summary>One serialized value -> a Godot .tscn literal, mirroring the old
    /// emit_tscn._gd_literal rules (Vector3/Color folding, nested dicts, guid strings).</summary>
    static string GdLiteral(object v, MonoEmitCtx ctx)
    {
        if (v == null) return "null";
        if (v is bool b) return b ? "true" : "false";
        if (v is string s) return GdString(s);
        if (v is char c) return GdString(c.ToString());
        if (v is float || v is double || v is decimal) return GdFloat(Convert.ToDouble(v));
        if (v.GetType().IsPrimitive) return Convert.ToString(v, CultureInfo.InvariantCulture); // ints
        if (v is byte[] bytes) return GdString($"byte[{bytes.Length}]");   // TypelessData blob
        if (v is OrderedDictionary d) return GdDictLiteral(d, ctx);
        if (v is List<KeyValuePair<object, object>> map)                     // serialized Dictionary<K,V>
            return "[" + string.Join(", ", map.Select(kv =>
                "[" + GdLiteral(kv.Key, ctx) + ", " + GdLiteral(kv.Value, ctx) + "]")) + "]";
        if (v is System.Collections.IEnumerable en)                           // arrays/vectors
            return "[" + string.Join(", ", en.Cast<object>().Select(x => GdLiteral(x, ctx))) + "]";
        return GdString(v.ToString());
    }

    static string GdDictLiteral(OrderedDictionary d, MonoEmitCtx ctx)
    {
        // PPtr {m_FileID, m_PathID} -> the old export's ref forms.
        if (d.Contains("m_FileID") && d.Contains("m_PathID"))
            return GdPPrLiteral(d, ctx);
        // {x,y,z}-only dict -> Vector3 (the old emitter's folding rule).
        if (d.Contains("x") && d.Contains("y") && d.Contains("z") && d.Count <= 3)
            return $"Vector3({GdLiteral(d["x"], ctx)}, {GdLiteral(d["y"], ctx)}, {GdLiteral(d["z"], ctx)})";
        // {r,g,b[,a]} -> Color.
        if (d.Contains("r") && d.Contains("g") && d.Contains("b"))
            return $"Color({GdLiteral(d["r"], ctx)}, {GdLiteral(d["g"], ctx)}, " +
                   $"{GdLiteral(d["b"], ctx)}, {GdLiteral(d.Contains("a") ? d["a"] : 1, ctx)})";
        var sb = new StringBuilder("{");
        bool first = true;
        foreach (System.Collections.DictionaryEntry kv in d)
        {
            if (!first) sb.Append(", ");
            first = false;
            sb.Append(GdString(kv.Key?.ToString())).Append(": ").Append(GdLiteral(kv.Value, ctx));
        }
        return sb.Append("}").ToString();
    }

    /// <summary>
    /// PPtr dict -> old-export ref literal:
    ///   null ref            -> {"fileID": 0}
    ///   same-file ref       -> {"fileID": N}
    ///   external ref to a script whose guid the catalog knows -> "guid"
    ///   other external ref  -> {"fileID": N, "file": "CAB-..."}   (identity kept)
    /// </summary>
    static string GdPPrLiteral(OrderedDictionary d, MonoEmitCtx ctx)
    {
        int fid = Convert.ToInt32(d["m_FileID"], CultureInfo.InvariantCulture);
        long pid = Convert.ToInt64(d["m_PathID"], CultureInfo.InvariantCulture);
        if (pid == 0) return "{\"fileID\": 0}";
        if (fid == 0) return "{\"fileID\": " + pid.ToString(CultureInfo.InvariantCulture) + "}";
        var extName = fid - 1 < ctx.SceneFile.m_Externals.Count
            ? ctx.SceneFile.m_Externals[fid - 1].fileName : null;
        if (extName != null)
        {
            var targetFile = ctx.Am.assetsFileList.FirstOrDefault(
                f => string.Equals(f.fileName, extName, StringComparison.OrdinalIgnoreCase));
            if (targetFile != null && targetFile.ObjectsDic.TryGetValue(pid, out var obj) &&
                obj is MonoScript ms)
            {
                var full = string.IsNullOrEmpty(ms.m_Namespace)
                    ? ms.m_ClassName : ms.m_Namespace + "." + ms.m_ClassName;
                if (ctx.ClassToGuid.TryGetValue(full, out var g) ||
                    ctx.ClassToGuid.TryGetValue(ms.m_ClassName, out g))
                {
                    ctx.GuidRefs++;
                    return GdString(g);
                }
            }
        }
        return "{\"fileID\": " + pid.ToString(CultureInfo.InvariantCulture) +
               (extName != null ? ", \"file\": " + GdString(extName) : "") + "}";
    }

    /// <summary>Class name for a MonoBehaviour's script, or null when the PPtr does not
    /// resolve (monoscripts bundle not loaded / dangling reference).</summary>
    static MonoScript ResolveScript(MonoBehaviour mb)
    {
        try { return mb?.m_Script != null && mb.m_Script.TryGet(out var ms) ? ms : null; }
        catch { return null; }
    }

    static string ScriptGuidOf(MonoScript ms, Dictionary<string, string> classToGuid)
    {
        if (ms == null || string.IsNullOrEmpty(ms.m_ClassName)) return null;
        var full = string.IsNullOrEmpty(ms.m_Namespace)
            ? ms.m_ClassName : ms.m_Namespace + "." + ms.m_ClassName;
        return classToGuid.TryGetValue(full, out var g) || classToGuid.TryGetValue(ms.m_ClassName, out g)
            ? g : null;
    }


    /// <summary>
    /// Quake/HL2 BSP entity names, from the hand-fixed reference's 2249 Rx(180) children:
    /// func_detail 1123, worldspawn 1034, prop_static 53, info_overlay 11, func_brush 10,
    /// prop_dynamic 5, prop_physics 4, and one each of func_illusionary, func_ladder and
    /// func_reflective_glass.
    ///
    /// The 133 remaining prop_static in that file carry individually-chosen rotations, so they
    /// are deliberately NOT in this list: a per-object eyeballed value is not a rule and cannot
    /// be reproduced.
    ///
    /// CAVEAT - the direction is unverified and one case argues it is backwards. For
    /// worldspawn_7595, which the reference also gives Rx(180): Unity's mesh is a Z-thin slab
    /// with +Z normals on a -90 deg X node, so in Unity it faces up; our export reproduces the
    /// same AABB exactly (so it is not double-mirrored) with the node at Rx(+90) and the normal
    /// at -Z, which also faces up WITHOUT a child rotation. Adding Rx(180) there would make a
    /// floor a ceiling. Hence a flag to A/B rather than a default.
    /// </summary>
    static readonly string[] s_bspPrefixes =
    {
        "func_detail", "func_brush", "func_illusionary", "func_ladder",
        "func_reflective_glass", "func_door", "func_door_rotating", "func_breakable",
        "func_train", "func_pendulum", "func_rotating", "func_wall", "func_wall_toggle",
        "func_plat", "func_plat", "func_conveyor", "func_conveyor_belt",
        "worldspawn", "info_overlay", "info_intermission", "info_null",
        "prop_static", "prop_dynamic", "prop_physics", "prop_explodable",
    };

    static bool IsBspEntity(string rawName)
    {
        if (string.IsNullOrEmpty(rawName)) return false;
        foreach (var pre in s_bspPrefixes)
            if (rawName.StartsWith(pre, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>Rx(180) as a Godot column-major basis: diag(1,-1,-1), no translation.</summary>
    static readonly float[] s_flip180Basis = { 1, 0, 0, 0, -1, 0, 0, 0, -1 };
    static readonly float[] s_flip180Origin = { 0, 0, 0 };

    /// <summary>What a prefab GLB says about the Unity meshes it was built from.</summary>
    public readonly struct PrefabMeshInfo
    {
        public readonly string Name;        // sourceMeshName of the FIRST mesh
        public readonly string File;        // sourceMeshFile  (asset file name)
        public readonly long PathId;        // sourceMeshPathId of the first mesh
        public readonly long[] AllPathIds;  // content-addressed pathIDs of ALL meshes it carries
        public PrefabMeshInfo(string name, string file, long pathId, long[] allIds)
        {
            Name = name; File = file; PathId = pathId; AllPathIds = allIds;
        }
    }

    /// <summary>Per prefab GLB: its mesh name, its mesh identity, and its key name.</summary>
    static Dictionary<string, PrefabMeshInfo> ReadPrefabMeshNames(string prefabsDir)
    {
        var map = new Dictionary<string, PrefabMeshInfo>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(prefabsDir)) return map;
        foreach (var f in Directory.EnumerateFiles(prefabsDir, "*.glb"))
        {
            try
            {
                using var fs = File.OpenRead(f);
                using var br = new BinaryReader(fs);
                if (br.ReadUInt32() != 0x46546C67) continue;      // "glTF"
                br.ReadUInt32();                                   // version
                br.ReadUInt32();                                   // total length
                uint len = br.ReadUInt32();
                uint type = br.ReadUInt32();
                if (type != 0x4E4F534A) continue;                  // "JSON"
                var json = System.Text.Encoding.UTF8.GetString(br.ReadBytes((int)len));
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("meshes", out var meshes)) continue;
                int meshN = meshes.GetArrayLength();
                var nm = ""; var file = ""; long pathId = 0;
                var allIds = new long[meshN];
                for (int mi = 0; mi < meshN; mi++)
                {
                    var e0 = meshes[mi];
                    if (mi == 0 && e0.TryGetProperty("name", out var n1)) nm = n1.GetString() ?? "";
                    if (e0.TryGetProperty("extras", out var ex) && ex.ValueKind == JsonValueKind.Object)
                    {
                        if (mi == 0 && ex.TryGetProperty("sourceMeshFile", out var f1)) file = f1.GetString() ?? "";
                        if (ex.TryGetProperty("sourceMeshPathId", out var p1) &&
                            p1.ValueKind == JsonValueKind.Number) allIds[mi] = p1.GetInt64();
                        if (mi == 0) pathId = allIds[mi];
                    }
                }
                map[Path.GetFileNameWithoutExtension(f)] = new PrefabMeshInfo(nm, file, pathId, allIds);
            }
            catch { /* a prefab we cannot read is simply not audited */ }
        }
        return map;
    }

    /// <summary>Identity of a Unity mesh asset, as stamped into prefab GLB extras.</summary>
    static string MeshIdentity(string assetFileName, long pathId)
        => (assetFileName ?? "") + "#" + pathId.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// True when the prefab GLB's stamped mesh pathIDs exactly equal the node's subtree mesh
    /// set. An empty subtree accepts an empty-stamp GLB (meshless containers over meshless
    /// prefab roots); anything else demands a full match, so a GLB carrying part of the
    /// subtree's geometry (item prefabs behind interactive machines, mid-prefab children)
    /// never replaces the node.
    /// </summary>
    static bool CoversSubtree(Dictionary<string, PrefabMeshInfo> prefabMeshNames, string stem, HashSet<long> subtreeSet)
    {
        if (stem == null) return false;
        if (!prefabMeshNames.TryGetValue(stem, out var info)) return false;
        var glbSet = new HashSet<long>(info.AllPathIds);
        return glbSet.SetEquals(subtreeSet ?? new HashSet<long>());
    }

    public static TscnResult Export(AssetsManager am, SerializedFile sceneFile, string outPath,
        string prefabsDir, string projectRoot, string mapName,
        bool recalcNormals = true, SourceMaterialResolver resolver = null,
        string resPrefix = "")
    {
        var result = new TscnResult { OutPath = outPath };
        try
        {
            GltfMaterialBuilder.ClearCache();

            // ------------------------------------------------ index all objects
            var goByPid = new Dictionary<long, GameObject>();
            var trByPid = new Dictionary<long, Transform>();
            var mfByGo = new Dictionary<long, MeshFilter>();
            var mcByGo = new Dictionary<long, AssetStudio.MeshCollider>();
            var matsByGo = new Dictionary<long, PPtr<ASMaterial>[]>();
            var smrByGo = new Dictionary<long, SkinnedMeshRenderer>();
            // GO -> raw MeshFilter mesh PPtr (scene file only). The static-batch blob
            // material assembly below needs to know WHICH renderers share a "Combined Mesh"
            // blob, via this pointer, because a blob's submesh owners each reference the
            // same mesh pathID and carry only their own materials.
            var meshPtrByGo = new Dictionary<long, PPtr<AssetStudio.Mesh>>();
            // MeshRenderer is needed for m_StaticBatchInfo, which is the only record of which
            // submeshes of a shared "Combined Mesh" this renderer actually owns.
            var mrByGo = new Dictionary<long, MeshRenderer>();
            // Every MonoBehaviour on a scene GameObject, for container emission. As with the
            // indexes above, SCENE FILE ONLY: pathIDs are file-scoped and a bare-pathID key
            // across bundles lets a sibling file silently substitute unrelated components.
            var mbByGo = new Dictionary<long, List<MonoBehaviour>>();

            // Index the SCENE FILE ONLY. pathIDs are file-scoped, so keying by bare
            // m_PathID across every loaded bundle lets a sibling file silently overwrite a
            // scene GameObject and its MeshCollider with unrelated objects. That is what
            // broke collider recovery: 0 of 1322 baked objects resolved, even though 95% of
            // the colliders are valid (measured with --ptr-probe). Cross-file mesh PPtrs
            // still resolve, because PPtr.TryGet goes through the shared AssetsManager,
            // which has every sibling bundle merged in.
            foreach (var o in sceneFile.Objects)
            {
                    switch (o)
                    {
                        case GameObject go:
                            goByPid[go.m_PathID] = go;
                            break;
                        case Transform t:
                            trByPid[t.m_PathID] = t;
                            break;
                        case MeshFilter mf when mf.m_GameObject.TryGet<GameObject>(out var g1):
                            mfByGo[g1.m_PathID] = mf;
                            meshPtrByGo[g1.m_PathID] = mf.m_Mesh;
                            break;
                        case AssetStudio.MeshCollider mc when mc.m_GameObject.TryGet<GameObject>(out var g0):
                            mcByGo[g0.m_PathID] = mc;
                            break;
                        case SkinnedMeshRenderer smr when smr.m_GameObject.TryGet<GameObject>(out var g2):
                            smrByGo[g2.m_PathID] = smr;
                            if (smr.m_Materials != null) matsByGo[g2.m_PathID] = smr.m_Materials;
                            break;
                        case MeshRenderer mr when mr.m_GameObject.TryGet<GameObject>(out var g3):
                            // Needed for m_StaticBatchInfo: the only record of which submeshes of
                            // a shared "Combined Mesh" this renderer owns.
                            mrByGo[g3.m_PathID] = mr;
                            if (mr.m_Materials != null) matsByGo[g3.m_PathID] = mr.m_Materials;
                            break;
                        case MonoBehaviour mb when mb.m_GameObject.TryGet<GameObject>(out var g4):
                            if (!mbByGo.TryGetValue(g4.m_PathID, out var mbList))
                                mbByGo[g4.m_PathID] = mbList = new List<MonoBehaviour>();
                            mbList.Add(mb);
                            break;
                    }
            }
            Console.WriteLine($"[mono] sceneFile={sceneFile.fileName} objs={sceneFile.Objects.Count}; mbByGo GOs={mbByGo.Count} components={mbByGo.Values.Sum(l => l.Count)}");

            // ----------------------------------------- prefab-internal MonoBehaviour index
            // The scene walk above only indexes components that live on the SCENE FILE's
            // GameObjects. A prefab-instance root's OWN components are scene data, so they are
            // in mbByGo. But every GO INSIDE the prefab (its subtree) is serialized in the
            // prefab bundle, not the scene, so none of their MonoBehaviours are in mbByGo -
            // and the instance block below `continue`s without visiting the subtree. That is
            // the ~498 scripts that bind to nothing.
            //
            // Build a second index here: for every prefab root Transform (m_Father pathID 0)
            // in the non-scene bundles, walk its subtree and record, per GO, the MonoBehaviours
            // on it, keyed by the node path those components should hang off inside the
            // instanced scene (instance root = goPath, descendants = goPath + "/" + relPath).
            //
            // Keying by GO m_PathID is safe here because prefab GO pids are content-addressed
            // hashes unique to the prefab bundle (the same reason the scene index keys by
            // pid) - a sibling file cannot collide with them the way it could with scene pids.
            //
            // A GO can appear under more than one prefab (a shared sub-prefab), so we keep a
            // list of (rootName, relPath) per GO pid and emit once per matching instance.
            var prefabRootsByName = new Dictionary<string, List<(Transform root, string rootFile)>>(
                StringComparer.OrdinalIgnoreCase);
            var prefabGoToMb = new Dictionary<long, List<MonoBehaviour>>();
            // For each prefab root name, a map of GO pid -> node path relative to the root
            // (e.g. "Root/Child/Leaf"), so a component on that GO emits at
            // instanceGoPath + "/" + relPath.
            var prefabRelPaths = new Dictionary<string, Dictionary<long, string>>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var f in am.assetsFileList)
            {
                if (f == sceneFile) continue;
                var goIdx = new Dictionary<long, GameObject>();
                var trIdx = new Dictionary<long, Transform>();
                foreach (var o in f.Objects)
                {
                    switch (o)
                    {
                        case GameObject go: goIdx[go.m_PathID] = go; break;
                        case Transform t: trIdx[t.m_PathID] = t; break;
                    }
                }
                foreach (var o in f.Objects)
                {
                    if (o is MonoBehaviour mb && mb.m_GameObject.TryGet<GameObject>(out var g))
                    {
                        if (!prefabGoToMb.TryGetValue(g.m_PathID, out var list))
                            prefabGoToMb[g.m_PathID] = list = new List<MonoBehaviour>();
                        list.Add(mb);
                    }
                }
                // Root Transforms of prefabs: father pathID 0.
                foreach (var t in trIdx.Values)
                {
                    if (t.m_Father.m_PathID != 0) continue;
                    if (!t.m_GameObject.TryGet<GameObject>(out var rgo)) continue;
                    var nm = rgo.m_Name;
                    if (string.IsNullOrEmpty(nm)) continue;
                    if (!prefabRootsByName.TryGetValue(nm, out var lst))
                        prefabRootsByName[nm] = lst = new List<(Transform, string)>();
                    lst.Add((t, f.fileName));
                    if (!prefabRelPaths.TryGetValue(nm, out var relMap))
                        prefabRelPaths[nm] = relMap = new Dictionary<long, string>();
                    // Iterative DFS so deep prefabs do not stack-overflow. The relPath here is
                    // relative to the INSTANCE NODE, not the prefab root: a GLB's scene root
                    // BECOMES the instance node when instanced (children land at
                    // goPath/<child>, there is no goPath/<RootName>/ level), so the root GO
                    // maps to "" and its components emit at goPath itself.
                    var relStack = new Stack<(Transform, string)>();
                    relStack.Push((t, ""));
                    while (relStack.Count > 0)
                    {
                        var (ct, rel) = relStack.Pop();
                        if (!ct.m_GameObject.TryGet<GameObject>(out var cg)) continue;
                        relMap[ct.m_GameObject.m_PathID] = rel;
                        if (ct.m_Children != null)
                            foreach (var ch in ct.m_Children)
                                if (ch.TryGet<Transform>(out var c2) &&
                                    c2.m_GameObject.TryGet<GameObject>(out var cgo))
                                {
                                    var childRel = string.IsNullOrEmpty(rel) ? cgo.m_Name : rel + "/" + cgo.m_Name;
                                    relStack.Push((c2, childRel));
                                }
                    }
                }
            }
            Console.WriteLine($"[mono] prefab roots={prefabRootsByName.Count}; prefab-internal GOs with MBs={prefabGoToMb.Count}; " +
                $"components={prefabGoToMb.Values.Sum(l => l.Count)}");

            // --------------------------------------------- Unity Terrain index
            // Terrains arrive as base AssetStudio.Object (no parser class) with the full
            // typetree: the component carries m_TerrainData, the data object carries the
            // heightmap. Maps authored with live Unity Terrain (both Kobold Islands) have
            // NO mesh for their ground otherwise — the ground does not exist in the export.
            var terrainCompByGo = new Dictionary<long, OrderedDictionary>();
            var terrainDataObjByPid = new Dictionary<long, AssetStudio.Object>();
            var terrainGlbByDataPid = new Dictionary<long, string>();
            // Terrain components live in the scene file; TerrainData objects frequently
            // live in a SIBLING file of the same bundle, so scan every loaded file for
            // the data (components too — same loop, keyed by GO either way).
            foreach (var f in am.assetsFileList)
            {
                foreach (var oi in f.m_Objects)
                {
                    if (oi.stripped != 0) continue;
                    var isTerrain = oi.classID == (int)ClassIDType.Terrain;
                    var isData = oi.classID == (int)ClassIDType.TerrainData;
                    if (!isTerrain && !isData) continue;
                    if (!f.ObjectsDic.TryGetValue(oi.m_PathID, out var obj)) continue;
                    OrderedDictionary t = null;
                    try { t = obj.ToType(); } catch { }
                    if (t == null) continue;
                    if (isTerrain)
                    {
                        var go = t["m_GameObject"] as OrderedDictionary;
                        if (go == null) continue;
                        var goPid = Convert.ToInt64(go["m_PathID"] ?? 0L);
                        if (goPid != 0) terrainCompByGo[goPid] = t;
                    }
                    else
                    {
                        terrainDataObjByPid[oi.m_PathID] = obj;
                    }
                }
            }
            Console.WriteLine($"[terrain] components={terrainCompByGo.Count}; terrainData objects={terrainDataObjByPid.Count}");

            // --------------------------------------------- prefab GLBs on disk
            var prefabGlb = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(prefabsDir))
            {
                foreach (var f in Directory.EnumerateFiles(prefabsDir, "*.glb"))
                {
                    var nm = Path.GetFileNameWithoutExtension(f);
                    if (!string.IsNullOrEmpty(nm)) prefabGlb[nm] = f;
                }
            }
            var prefabMeshNames = ReadPrefabMeshNames(prefabsDir);
            // Exact index: Unity mesh asset identity -> prefab GLB that contains it. This is the
            // authoritative match. The name index is only a labelled fallback.
            var prefabByMeshId = new Dictionary<string, string>(StringComparer.Ordinal);
            // Content-address index: mesh pathID -> prefab stem. Unity mesh path IDs are
            // content hashes that survive across bundle copies - the prefab GLBs carry the
            // INSTALLED GAME's CAB names, while an editor build of the same scene resolves the
            // same meshes under that platform build's CAB names - so the file-qualified
            // prefabByMeshId above never fires on a cross-copies comparison (0 of 887 matches
            // on mainmap, 2026-10-02). The pathID alone disambiguates, with two guards: small
            // sequential pathIDs are file-local and COLLIDE across files, so only
            // content-hash-sized ids are indexed here; and a pathID match is only accepted
            // when the GameObject's stripped name equals the prefab stem, because a node can
            // sit INSIDE a prefab and merely use one of its meshes (a mid-prefab child must
            // not be swapped for that prefab's whole GLB - it would import the prefab root's
            // placement on top of its own and drop its subtree).
            var prefabByMeshPid = new Dictionary<long, string>();
            foreach (var kv in prefabMeshNames)
                foreach (var pid in kv.Value.AllPathIds)
                    if (pid != 0 && Math.Abs(pid) >= 1L << 40)
                    {
                        if (!prefabByMeshPid.ContainsKey(pid)) prefabByMeshPid[pid] = kv.Key;
                    }
            foreach (var kv in prefabMeshNames)
                if (!string.IsNullOrEmpty(kv.Value.File))
                {
                    var mid = MeshIdentity(kv.Value.File, kv.Value.PathId);
                    // Two prefabs claiming the same mesh is possible; keep the first and note it
                    // rather than silently letting dictionary order decide.
                    if (!prefabByMeshId.ContainsKey(mid)) prefabByMeshId[mid] = kv.Key;
                    else prefabByMeshId[mid] = prefabByMeshId[mid];   // first wins, deterministic
                }
            var audit = PrefabAudit
                ? new List<(string prefab, string prefabMesh, string ownMesh, bool baked, string how)>()
                : null;


            // ---------------------------------------------------- scene roots
            var sceneTrPids = new HashSet<long>();
            foreach (var o in sceneFile.Objects)
                if (o is Transform st) sceneTrPids.Add(st.m_PathID);

            var roots = trByPid.Values
                .Where(t => sceneTrPids.Contains(t.m_PathID) &&
                            (t.m_Father.m_PathID == 0 || !trByPid.ContainsKey(t.m_Father.m_PathID)))
                .OrderBy(t => t.m_PathID)
                .ToList();

            if (roots.Count == 0)
            {
                result.Error = "no root transforms found in scene file " + sceneFile.fileName;
                return result;
            }

            // ----------------------------------- subtree mesh census (instance guard)
            // A scene node may be named like a prefab while carrying content that prefab does
            // not own - the game's INTERACTIVE machines (Blender, Bathtub_UpgradeA) assemble
            // several meshes under a name that collides with the item prefab, and prefab-
            // instance roots may be RENAMED so their GO name does not equal the asset name
            // (Shoplight instances whose housing mesh is Shoplight_2's). Swapping such a node
            // for a name/pointer-matched prefab GLB drops its subtree or draws the wrong
            // variant. Guard: compute, per scene transform, the set of distinct mesh pathIDs
            // this subtree actually renders (the same resolution the walk below uses:
            // collider-recovered originals for baked renderers, built-in primitives included;
            // baked "Combined Mesh" blobs with no collider excluded, because those are other
            // renderers' geometry), and only commit a prefab instance when a candidate GLB's
            // stamped mesh set EQUALS that subtree set.
            var censusMeshPidByGo = new Dictionary<long, long>();
            foreach (var kv in mfByGo)
            {
                if (!kv.Value.m_Mesh.TryGet<AssetStudio.Mesh>(out var cm) || cm == null || cm.m_VertexCount == 0)
                    continue;
                long pid = cm.m_PathID;
                if (cm.m_Name != null && cm.m_Name.StartsWith("Combined Mesh"))
                {
                    // baked blob: the walk prefers the MeshCollider's original mesh
                    if (mcByGo.TryGetValue(kv.Key, out var mcx) &&
                        mcx.m_Mesh.TryGet<AssetStudio.Mesh>(out var om) && om != null && om.m_VertexCount > 0)
                        pid = om.m_PathID;
                    else
                        pid = 0;   // baked with no recovery: excluded from the set
                }
                if (pid != 0) censusMeshPidByGo[kv.Key] = pid;
            }
            foreach (var kv in smrByGo)
                if (kv.Value.m_Mesh.TryGet<AssetStudio.Mesh>(out var sm) && sm != null && sm.m_VertexCount > 0)
                    censusMeshPidByGo[kv.Key] = sm.m_PathID;

            var subtreePidByTr = new Dictionary<long, HashSet<long>>();
            var censusStack = new Stack<(Transform t, int state)>();
            foreach (var r in roots)
            {
                censusStack.Push((r, 0));
                while (censusStack.Count > 0)
                {
                    var (t, state) = censusStack.Pop();
                    if (state == 0)
                    {
                        censusStack.Push((t, 1));
                        if (t.m_Children != null)
                            for (int ci = t.m_Children.Length - 1; ci >= 0; ci--)
                                if (t.m_Children[ci].TryGet<Transform>(out var ch))
                                    censusStack.Push((ch, 0));
                    }
                    else
                    {
                        var set = new HashSet<long>();
                        if (censusMeshPidByGo.TryGetValue(t.m_GameObject.m_PathID, out var pidv))
                            set.Add(pidv);
                        if (t.m_Children != null)
                            foreach (var c in t.m_Children)
                                if (c.TryGet<Transform>(out var ch) &&
                                    subtreePidByTr.TryGetValue(ch.m_PathID, out var chSet))
                                    set.UnionWith(chSet);
                        subtreePidByTr[t.m_PathID] = set;
                    }
                }
            }

            // -------------------------------------------------------- walk
            var nodes = new List<NodeRec>();
            var instanceOverrides = new List<InstanceOverrideRec>();
            var extResources = new List<(string id, string resPath, string type)>();
            var meshOrder = new List<string>();                       // first-use order
            var meshByKey = new Dictionary<string, MeshJob>();
            var nameUsed = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<long>();
            // Distinct baked ("Combined Mesh") blobs already emitted. Unity's static batching
            // points many renderers at one blob, so this collapses the duplicates.
            var bakedMeshEmitted = new HashSet<long>();

        // Which GameObject emitted each combined ("Combined Mesh") blob, keyed by mesh pathID.
        // Unity's m_StaticBatchInfo decides which submeshes a renderer owns, so this is only
        // consulted for renderers that claim a specific submesh rather than a whole mesh.
        var bakedClaimed = new Dictionary<long, long>();
            var recoveredMeshes = new HashSet<long>();
            // name + reason -> count, for GameObjects that ended up with no mesh
            var noMeshTally = new Dictionary<string, int>(StringComparer.Ordinal);
            int bakedDupSuppressed = 0;
            int nextExtId = 1;

            string NewExtId(string resPath, string type = "PackedScene")
            {
                var id = (nextExtId++).ToString(CultureInfo.InvariantCulture);
                extResources.Add((id, resPath, type));
                return id;
            }

            string DedupName(string name, string parent)
            {
                var key = parent + "\x00" + name;
                if (nameUsed.Contains(key))
                {
                    int i = 1;
                    while (true)
                    {
                        var cand = name + "_" + i;
                        key = parent + "\x00" + cand;
                        if (!nameUsed.Contains(key)) { nameUsed.Add(key); return cand; }
                        i++;
                    }
                }
                nameUsed.Add(key);
                return name;
            }

            // ---- MonoBehaviour container emission ----
            // One child node per MonoBehaviour on the GameObject at goPath, running
            // MonoBehaviourContainer.gd and carrying the full serialized field dict.
            // Emitted for EVERY exported GameObject, prefab-instance roots included
            // (their scene-level components are serialized in the scene file, not in
            // the instanced GLB). GOs inside a prefab instance's subtree are never
            // visited by this walk, so their components are not covered.
            var classToGuid = ScriptClassToGuid();
            var monoCtx = new MonoEmitCtx { Am = am, SceneFile = sceneFile, ClassToGuid = classToGuid };
            string containerExtId = null;
            var unresolvedScriptRefs = new HashSet<string>(StringComparer.Ordinal);

            void EmitMonoBehaviours(long goPid, string goPath)
            {
                if (!TscnExporter.EmitMonoBehaviours) return;
                if (!mbByGo.TryGetValue(goPid, out var list)) return;
                foreach (var mb in list.OrderBy(m => m.m_PathID))
                {
                    var ms = ResolveScript(mb);
                    var className = ms != null && !string.IsNullOrEmpty(ms.m_ClassName)
                        ? ms.m_ClassName : null;
                    if (className == null)
                    {
                        // No resolvable script: keep the old export's fallback name and say so.
                        className = "MonoBehaviour";
                        result.MonoScriptUnresolved++;
                        var refKey = $"{mb.m_Script?.m_FileID ?? 0}:{mb.m_Script?.m_PathID ?? 0}";
                        if (unresolvedScriptRefs.Add(refKey) && unresolvedScriptRefs.Count <= 10)
                            Console.WriteLine($"[tscn] WARN unresolved m_Script PPtr {refKey} " +
                                              $"(MonoBehaviour pathID {mb.m_PathID}); container falls back to unity_class=\"MonoBehaviour\"");
                    }
                    else result.MonoClassResolved++;
                    var guid = ScriptGuidOf(ms, classToGuid);
                    if (guid != null) result.MonoGuidResolved++;

                    OrderedDictionary fields = null;
                    try { fields = mb.ToType(); } catch { /* typed fallback below */ }
                    if (fields == null)
                    {
                        // No serialized typetree for this object: emit the members the typed
                        // class did parse, so the container still points at the right GameObject.
                        result.MonoNoFields++;
                        fields = new OrderedDictionary
                        {
                            ["m_GameObject"] = mb.m_GameObject?.m_PathID ?? 0,
                            ["m_Enabled"] = mb.m_Enabled,
                            ["m_Script"] = guid ?? (object)(mb.m_Script?.m_PathID ?? 0),
                            ["m_Name"] = mb.m_Name ?? "",
                        };
                    }

                    if (containerExtId == null)
                        containerExtId = NewExtId(ContainerScriptResPath, "Script");

                    // Name the node after the script class (the old prefab exports did: a
                    // "MailboxUsable" child under DragonMailboxPrefab). Global dedup set, so a
                    // class name colliding with an existing child name suffixes instead of
                    // shadowing it; counted because that shows up as a rename in diffs.
                    var baseName = SanitizeNodeName(className);
                    var key = goPath + "\x00" + baseName;
                    if (nameUsed.Contains(key)) result.MonoNameCollisions++;
                    var nodeName = DedupName(baseName, goPath);

                    nodes.Add(new NodeRec
                    {
                        Name = nodeName,
                        Parent = goPath,
                        Kind = "mono",
                        Props = new List<string>
                        {
                            $" script = ExtResource(\"{containerExtId}\")",
                            $" unity_class = {GdString(className)}",
                            $" unity_guid = {GdString(guid ?? "")}",
                            $" fields = {GdDictLiteral(fields, monoCtx)}",
                        },
                    });
                    result.MonoBehaviours++;
                }
            }

            // Build (once per TerrainData) the heightmap grid mesh as a GLB next to the map's
            // other mesh GLBs and return the absolute path, or null when the data cannot be
            // decoded. Heights are Unity-normalized u16 (0..65535) scaled by m_Scale.y; the
            // grid spans [0..W]x[0..H] from the Terrain's GameObject (Unity anchors terrain
            // at its MIN CORNER), x→+X, row index→+Z (Unity's heightmap orientation), which
            // GltfExporter's Z-flip then converts like any mesh.
            string EmitTerrainGlb(long goPid, string goName)
            {
                if (!terrainCompByGo.TryGetValue(goPid, out var comp)) return null;
                var tdPtr = comp["m_TerrainData"] as OrderedDictionary;
                var tdPid = Convert.ToInt64(tdPtr?["m_PathID"] ?? 0L);
                if (tdPid == 0) return null;
                if (!terrainDataObjByPid.TryGetValue(tdPid, out var tdObj)) return null;
                if (!terrainGlbByDataPid.TryGetValue(tdPid, out var cached))
                {
                    cached = WriteTerrainGlb(tdObj, goName);
                    terrainGlbByDataPid[tdPid] = cached;
                }
                return cached;
            }

            string WriteTerrainGlb(AssetStudio.Object tdObj, string goName)
            {
                OrderedDictionary td = null;
                try { td = tdObj.ToType(); } catch { }
                var hm = td?["m_Heightmap"] as OrderedDictionary;
                var res = Convert.ToInt32(hm?["m_Resolution"] ?? 0);
                var scaleD = hm?["m_Scale"] as OrderedDictionary;
                if (hm == null || res < 2 || scaleD == null) return null;
                var rawHeights = hm["m_Heights"] as System.Collections.IEnumerable;
                if (rawHeights == null) return null;
                // m_Scale is Unity's heightmapScale: the PER-CELL world size. Total width
                // = cellX * (res-1); y is already the total height scale.
                float sx = Convert.ToSingle(scaleD["x"]) * (res - 1);
                float sy = Convert.ToSingle(scaleD["y"]);
                float sz = Convert.ToSingle(scaleD["z"]) * (res - 1);

                var heights = new float[res * res];
                int hi = 0;
                foreach (var hv in rawHeights)
                {
                    if (hi >= heights.Length) break;
                    heights[hi++] = Convert.ToSingle(hv) / 65535f;
                }
                if (hi < heights.Length) return null;

                var verts = new float[res * res * 3];
                var normals = new float[res * res * 3];
                var uvs = new float[res * res * 2];
                for (int gz = 0; gz < res; gz++)
                {
                    for (int gx = 0; gx < res; gx++)
                    {
                        int vi = gz * res + gx;
                        // Unity anchors the Terrain GameObject at the heightmap rect's
                        // MIN CORNER, not its center — bake 0..W / 0..H so the authored
                        // node transform lands the sheet exactly where Unity had it.
                        verts[vi * 3 + 0] = (gx / (float)(res - 1)) * sx;
                        verts[vi * 3 + 1] = heights[vi] * sy;
                        verts[vi * 3 + 2] = (gz / (float)(res - 1)) * sz;
                        // Smooth grid normal from neighbor height differences.
                        float hl = heights[gz * res + Math.Max(gx - 1, 0)];
                        float hr = heights[gz * res + Math.Min(gx + 1, res - 1)];
                        float hd = heights[Math.Max(gz - 1, 0) * res + gx];
                        float hu = heights[Math.Min(gz + 1, res - 1) * res + gx];
                        var n = new SN.Vector3(
                            (hl - hr) * sy / (2f * sx / (res - 1)),
                            2f,
                            (hd - hu) * sy / (2f * sz / (res - 1)));
                        n = SN.Vector3.Normalize(n);
                        normals[vi * 3 + 0] = n.X;
                        normals[vi * 3 + 1] = n.Y;
                        normals[vi * 3 + 2] = n.Z;
                        uvs[vi * 2 + 0] = gx / (float)(res - 1);
                        uvs[vi * 2 + 1] = gz / (float)(res - 1);
                    }
                }
                var tris = new uint[(res - 1) * (res - 1) * 6];
                int ti = 0;
                for (int gz = 0; gz < res - 1; gz++)
                {
                    for (int gx = 0; gx < res - 1; gx++)
                    {
                        uint a = (uint)(gz * res + gx);
                        uint b = (uint)(gz * res + gx + 1);
                        uint c = (uint)((gz + 1) * res + gx);
                        uint d = (uint)((gz + 1) * res + gx + 1);
                        tris[ti++] = a; tris[ti++] = c; tris[ti++] = b;
                        tris[ti++] = b; tris[ti++] = c; tris[ti++] = d;
                    }
                }

                float mnx = -sx * 0.5f, mxx = sx * 0.5f, mnz = -sz * 0.5f, mxz = sz * 0.5f;
                var mesh = new AssetStudio.Mesh
                {
                    m_Name = $"Terrain_{goName}",
                    m_VertexCount = res * res,
                    m_Vertices = verts,
                    m_Normals = normals,
                    m_UV0 = uvs,
                    m_Indices = new List<uint>(tris),
                    m_SubMeshes = new[] { new SubMesh
                    {
                        firstByte = 0,
                        indexCount = (uint)tris.Length,
                        topology = GfxPrimitiveType.Triangles,
                        triangleCount = (uint)(tris.Length / 3),
                        baseVertex = 0,
                        firstVertex = 0,
                        vertexCount = (uint)(res * res),
                        localAABB = new AABB
                        {
                            m_Center = new Vector3(sx * 0.5f, sy * 0.5f, sz * 0.5f),
                            m_Extent = new Vector3(sx * 0.5f, sy * 0.5f, sz * 0.5f),
                        },
                    } },
                };

                var meshMapDir = Path.Combine(projectRoot ?? ".", "models", "maps", mapName);
                Directory.CreateDirectory(meshMapDir);
                var glbPath = ClaimGlbPath(meshMapDir, $"{SanitizeFileName(mapName)}_Terrain_{SanitizeFileName(goName)}", mesh);
                // Single opaque base color: splat-blend layering is a follow-up; a shaped,
                // walkable landmass beats a hole even untextured.
                var mat = new SharpGLTF.Materials.MaterialBuilder("terrain_base")
                    .WithDoubleSide(false)
                    .WithBaseColor(new SN.Vector4(0.36f, 0.44f, 0.26f, 1f));
                try
                {
                    GltfExporter.ExportToGltf(mesh, glbPath, binary: true,
                        new[] { mat }, recalcNormals: false);
                    Console.WriteLine($"[terrain] {goName}: res={res} size=({sx:F0}x{sy:F0}x{sz:F0}) -> {Path.GetFileName(glbPath)}");
                    return glbPath;
                }
                catch (Exception te)
                {
                    result.Warnings.Add($"terrain '{goName}': {te.Message}");
                    return null;
                }
            }

            // Emit the components of every GameObject INSIDE the prefab that `rootName`
            // describes, as MonoBehaviourContainer children hanging off the instance node at
            // goPath. `relMap` maps each subtree GO pid to its node path relative to the
            // INSTANCE node — "" for the prefab root itself (the GLB scene root becomes the
            // instance node), "Child/Leaf" for descendants — so a component on "Child/Leaf"
            // emits under goPath + "/Child/Leaf". The instance block below `continue`s
            // before the scene walk can visit these subtrees, so this is the only place
            // they get emitted. The root's own bundle-side components share goPath with the
            // scene-side (modified) ones Unity keeps in the .scene; DedupName suffixes the
            // collision and the count lands in MonoNameCollisions.
            void EmitPrefabMonoBehaviours(long goPid, string goPath, string rootName, Dictionary<long, string> relMap)
            {
                if (!TscnExporter.EmitMonoBehaviours) return;
                if (relMap == null) return;
                foreach (var kv in relMap)
                {
                    var mbList = prefabGoToMb.TryGetValue(kv.Key, out var l) ? l : null;
                    if (mbList == null || mbList.Count == 0) continue;
                    var rel = kv.Value;
                    var childPath = string.IsNullOrEmpty(rel) ? goPath
                        : (goPath == "." ? rel : goPath + "/" + rel);
                    foreach (var mb in mbList.OrderBy(m => m.m_PathID))
                    {
                        var ms = ResolveScript(mb);
                        var className = ms != null && !string.IsNullOrEmpty(ms.m_ClassName)
                            ? ms.m_ClassName : null;
                        if (className == null)
                        {
                            className = "MonoBehaviour";
                            result.MonoPrefabScriptUnresolved++;
                        }
                        else result.MonoPrefabClassResolved++;
                        var guid = ScriptGuidOf(ms, classToGuid);

                        OrderedDictionary fields = null;
                        try { fields = mb.ToType(); } catch { }
                        if (fields == null)
                        {
                            fields = new OrderedDictionary
                            {
                                ["m_GameObject"] = mb.m_GameObject?.m_PathID ?? 0,
                                ["m_Enabled"] = mb.m_Enabled,
                                ["m_Script"] = guid ?? (object)(mb.m_Script?.m_PathID ?? 0),
                                ["m_Name"] = mb.m_Name ?? "",
                            };
                        }

                        if (containerExtId == null)
                            containerExtId = NewExtId(ContainerScriptResPath, "Script");

                        var baseName = SanitizeNodeName(className);
                        var key = childPath + "\x00" + baseName;
                        if (nameUsed.Contains(key)) result.MonoNameCollisions++;
                        var nodeName = DedupName(baseName, childPath);

                        nodes.Add(new NodeRec
                        {
                            Name = nodeName,
                            Parent = childPath,
                            Kind = "mono",
                            Props = new List<string>
                            {
                                $" script = ExtResource(\"{containerExtId}\")",
                                $" unity_class = {GdString(className)}",
                                $" unity_guid = {GdString(guid ?? "")}",
                                $" fields = {GdDictLiteral(fields, monoCtx)}",
                            },
                        });
                        result.MonoPrefabEmit++;
                        result.MonoBehaviours++;
                    }
                }
            }

            // Iterative DFS (scene hierarchies can be deep; avoid stack overflow).
            var prefabExtAssigned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<(Transform t, string parentPath)>();
            for (int ri = roots.Count - 1; ri >= 0; ri--) stack.Push((roots[ri], "."));

            while (stack.Count > 0)
            {
                var (t, parentPath) = stack.Pop();
                if (!visited.Add(t.m_PathID)) continue;

                goByPid.TryGetValue(t.m_GameObject.m_PathID, out var go);
                var rawName = go?.m_Name;
                var safeName = DedupName(SanitizeNodeName(rawName), parentPath);
                var goPid = t.m_GameObject.m_PathID;
                // Full path of this GameObject's node: children (_mesh, MonoBehaviour
                // containers, child GOs) hang off it.
                var goPath = parentPath == "." ? safeName : parentPath + "/" + safeName;

                ComposeBasis(t.m_LocalPosition, t.m_LocalRotation, t.m_LocalScale,
                    out var basis, out var origin, out var bad, safeName, result.Warnings);

                // Resolve this GO's mesh (MeshFilter first, then SkinnedMeshRenderer).
                //
                // Unity's static batching REPLACES a renderer's MeshFilter mesh with
                // "Combined Mesh (root: X)", whose vertices are baked into the batch root's
                // space - the per-object placement is gone and the batch root is not even
                // serialized (m_StaticBatchRoot is pathID 0 in the player build). But the
                // MeshCollider on the same GameObject still points at the ORIGINAL mesh in the
                // object's own local space, which is exactly what we want to export. So:
                //   baked + collider mesh  -> export the collider mesh, keep the authored TRS
                //   baked, no collider      -> export the baked blob itself with IDENTITY TRS
                //   normal                  -> export as-is
                AssetStudio.Mesh mesh = null;
                bool skinned = false;
                bool isBakedMesh = false;
                bool bakedNoCollider = false;

                // Unity's "Library/unity default resources" is never shipped in a player build,
                // so MeshFilters pointing into it (fileID != 0, a built-in pathID) resolve to
                // null and the object is emitted with no geometry. Measured on mainmap: 347
                // MeshFilters, ~3% of the scene's renderers. Stand in a generated primitive of
                // the right shape so these objects are not simply missing.
                AssetStudio.Mesh builtin = null;
                if (mfByGo.TryGetValue(goPid, out var mfForPrim))
                {
                    var p = mfForPrim.m_Mesh;
                    if (p.m_FileID != 0 && BuiltinPrimitives.IsBuiltinPathId(p.m_PathID))
                        builtin = BuiltinPrimitives.Get(p.m_PathID);
                }
                if (builtin != null)
                {
                    mesh = builtin;
                    result.BuiltinPrimitives++;
                }
                else if (mfByGo.TryGetValue(goPid, out var mf) &&
                    mf.m_Mesh.TryGet<AssetStudio.Mesh>(out var mm) && mm != null && mm.m_VertexCount > 0)
                    if (mm.m_Name != null && mm.m_Name.StartsWith("Combined Mesh"))
                    {
                        isBakedMesh = true;
                        // Prefer the unbaked original from the collider.
                        if (mcByGo.TryGetValue(goPid, out var mc)
                            && mc.m_Mesh.TryGet<AssetStudio.Mesh>(out var orig)
                            && orig != null && orig.m_VertexCount > 0)
                        {
                            mesh = orig;
                            result.RecoveredFromCollider++;
                            // A collider-recovered mesh is a per-object local-space mesh, so
                            // unlike the baked blobs it legitimately repeats per GameObject.
                            // Track distinct meshes so the report shows real coverage.
                            recoveredMeshes.Add(orig.m_PathID);
                        }
                        else
                        {
                            // Fall back to the baked blob. Its vertices are already in MAP
                            // space (measured on mainmap: AABB centre [-54.4, 11.9, 345.9],
                            // first vertex x=58 z=444 - world scale, matching the scene), so
                            // the renderer's own transform must NOT be applied.
                            //
                            // Many renderers share a single combined mesh (235 of them on
                            // "Combined Mesh (root: scene) 79"), so it must be emitted ONCE,
                            // not once per renderer, or hundreds of identical copies stack up.
                            //
                            // Which renderer "owns" the emission is decided by Unity, not by
                            // walk order: each MeshRenderer records the submesh range it owns
                            // in m_StaticBatchInfo {firstSubMesh, subMeshCount}. The combined
                            // mesh is emitted whole and at identity, so whichever renderer
                            // emits it does not change the geometry - but a renderer claiming
                            // NO submeshes must not be allowed to claim the whole blob, and a
                            // renderer must not be credited with submeshes it does not own.
                            var sbi = mrByGo.TryGetValue(goPid, out var mrr) ? mrr?.m_StaticBatchInfo : null;

                            // These two cases leave `mesh` null on purpose, so the node falls
                            // through to the normal "no mesh -> emit a container" path below.
                            // They must NOT `continue`: that would skip the rest of the loop
                            // body, dropping this node's NodeRec and never pushing its children,
                            // which silently deletes whole subtrees.
                            if (sbi != null && sbi.subMeshCount == 0)
                            {
                                // Unity gave this renderer no geometry. Emitting the shared blob
                                // here would invent a mountain the game never draws.
                                result.BatchedEmptyRenderers++;
                                bakedDupSuppressed++;
                            }
                            else if (sbi != null && bakedClaimed.TryGetValue(mm.m_PathID, out var owner)
                                && owner != goPid && sbi.firstSubMesh > 0)
                            {
                                // Another renderer already emitted this blob whole. This one owns
                                // one submesh of it, which is already inside that geometry, so it
                                // needs no node of its own.
                                bakedDupSuppressed++;
                                result.BatchedSubmeshOwned++;
                            }
                            else if (bakedMeshEmitted.Add(mm.m_PathID))
                            {
                                mesh = mm;
                                bakedNoCollider = true;
                                if (sbi != null)
                                {
                                    bakedClaimed[mm.m_PathID] = goPid;
                                    result.BatchedBlobs++;
                                }
                            }
                            else
                            {
                                bakedDupSuppressed++;
                            }
                        }
                    }
                    else
                    {
                        mesh = mm;
                    }
                else if (smrByGo.TryGetValue(goPid, out var smr) &&
                         smr.m_Mesh.TryGet<AssetStudio.Mesh>(out var sm) && sm != null && sm.m_VertexCount > 0)
                {
                    mesh = sm;
                    skinned = true;
                }

                // Tally why a GameObject carries no mesh. "Empty container in the .tscn" is
                // otherwise indistinguishable from "correctly has no geometry", and that
                // ambiguity hid 520 GroundBush LOD children whose MeshFilter PPtrs were valid.
                if (mesh == null)
                {
                    string why;
                    if (mfByGo.TryGetValue(goPid, out var mfD))
                    {
                        var mp = mfD.m_Mesh;
                        if (!mp.TryGet<AssetStudio.Mesh>(out var mres))
                            why = "filter-pptr-unresolved(fileID=" + mp.m_FileID + ",pathID=" + mp.m_PathID + ")";
                        else if (mres == null)
                            why = "filter-pptr-null";
                        else if (mres.m_VertexCount == 0)
                            why = "filter-mesh-zero-verts";
                        else
                            why = "filter-resolved-but-dropped";
                    }
                    else if (smrByGo.ContainsKey(goPid)) why = "skinned-mesh";
                    else why = "no-meshfilter";
                    // NB: dict[k] += 1 expands to get_Item (which THROWS on a missing key)
                    // followed by set_Item, so it cannot be used to build a tally.
                    var tallyKey = SanitizeNodeName(rawName) + "  [" + why + "]";
                    noMeshTally.TryGetValue(tallyKey, out int tallyN);
                    noMeshTally[tallyKey] = tallyN + 1;
                }

                var key = StripInstanceSuffix(rawName);

                // ---- Which prefab does this GameObject really come from? ----
                // Preferred: the Unity mesh asset it actually uses, matched by the mesh's
                // content-addressed pathID (see prefabByMeshPid) AND the stripped GO name
                // agreeing with the prefab stem, so only true instance roots swap.
                // Fallback: the old name match, kept but counted separately so the number of
                // guesses is visible in the log instead of being indistinguishable from the
                // exact matches.
                string matchedPrefab = null;
                string matchKind = null;
                subtreePidByTr.TryGetValue(t.m_PathID, out var subtreeSet);

                // Mesh-identity match by the node's own mesh's content-addressed pathID. This
                // used to try a FILE-qualified identity (sourceMeshFile + pathID) with NO root
                // check, which replaced mid-prefab nodes with their prefab's whole GLB when
                // the pointer resolved through the installed game's bundle copies: Blackout
                // (a mid-Barn child) became a whole Barn instance duplicating the barn,
                // Transformer01 became a lone foundation slab losing the Substation, each
                // StarDoor Mesh1 carried the whole StarDoor GLB - 17 mainmap nodes,
                // 2026-10-02.
                //
                // It also relied on a strict name==stem check, which wrongly REJECTED renamed
                // instance roots: the scene's Shoplight nodes actually carry Shoplight_2's
                // mesh, so the name match drew the wrong (very large) variant.
                //
                // Final rule (2026-10-02, round 4): a node commits to a prefab instance when
                // the candidate GLB's stamped mesh set EQUALS the candidate node's subtree
                // mesh set. A true instance root renders exactly its prefab's meshes (same
                // content-addressed pathIDs), renamed or not; a mid-prefab node, an interactive
                // machine with added parts, or a wrong-variant name collision fails equality
                // and keeps its own mesh nodes - the correct content either way.
                if (mesh != null && prefabByMeshPid.TryGetValue(mesh.m_PathID, out var pfp))
                {
                    if (CoversSubtree(prefabMeshNames, pfp, subtreeSet)) { matchedPrefab = pfp; matchKind = "mesh-id"; }
                }
                if (matchedPrefab == null && key.Length > 0 && prefabGlb.ContainsKey(key) &&
                    CoversSubtree(prefabMeshNames, key, subtreeSet))
                {
                    matchedPrefab = key;
                    matchKind = "name";
                }
                bool isPrefab = matchedPrefab != null;

                var rec = new NodeRec { Name = safeName, Parent = parentPath, Kind = "container" };
                Array.Copy(basis, rec.B, 9);
                Array.Copy(origin, rec.O, 3);

                // NB: the blob emitter's own node keeps its AUTHORED TRS. It used to be forced
                // to identity here ("the transform is applied twice"), which was true only
                // while the <name>_mesh child inherited it; that child is now top_level
                // (Godot ignores the parent chain for it), so clearing the container served
                // nothing - and actively corrupted DESCENDANTS: the pawnshop's LED node sits
                // at (0.41, 0, -2.06) under SlotMachineBig in Unity, and clearing it shifted
                // every LED child of that node by that offset in Godot.
                if (bakedNoCollider)
                {
                    result.BakedIdentity++;
                    result.BakedDuplicatesSuppressed = bakedDupSuppressed;
                }

                nodes.Add(rec);

                // If a MeshCollider gave us the original unbaked mesh for THIS GameObject,
                // prefer it over a name-matched prefab instance. The prefab GLB is a
                // name-based guess (StripInstanceSuffix); the collider mesh is authoritative
                // for this exact object and carries its authored local-space geometry. Only
                // fall back to instancing the prefab when no original mesh was recovered.
                // A static-batched GameObject whose own mesh did not resolve is ALREADY drawn by
                // the shared "Combined Mesh" blob - either this node emitted it, or another
                // renderer owns the submeshes, or Unity gave it no geometry at all
                // (subMeshCount == 0). Instancing a local-space prefab on top of that adds a
                // second, wrongly-placed copy.
                //
                // Measured on mainmap: all 33 name-matched prefabs whose mesh disagreed with the
                // object's own were of this form - BarStool x17, Shoplight x7, CardTable x4,
                // ConcreteFoundation x2, CashRegister, fogMesh, Kobold/Quad.
                bool drawnBySharedBlob = isBakedMesh && mesh == null;
                if (isPrefab && !drawnBySharedBlob && !bakedNoCollider && !(isBakedMesh && mesh != null))
                {
                    if (audit != null)
                    {
                        // What did this GameObject actually carry? `mesh` is the collider-recovered
                        // original when there is one, else null; fall back to the MeshFilter.
                        string ownMesh = mesh?.m_Name;
                        if (ownMesh == null && mfByGo.TryGetValue(goPid, out var amf) &&
                            amf.m_Mesh.TryGet<AssetStudio.Mesh>(out var amm))
                            ownMesh = amm?.m_Name;
                            prefabMeshNames.TryGetValue(matchedPrefab, out var pmn);
                        audit.Add((matchedPrefab, pmn.Name, ownMesh, isBakedMesh, matchKind));
                    }
                    if (bakedNoCollider) result.BakedPrefabMatched++;
                    // Prefab instance: the GLB already carries the subtree -> no child recursion.
                    rec.Kind = "instance";
                    if (!prefabExtAssigned.TryGetValue(matchedPrefab, out var id))
                    {
                        var res = ToResPath(prefabGlb[matchedPrefab], projectRoot);
                        id = NewExtId(res);
                        prefabExtAssigned[matchedPrefab] = id;
                    }
                    rec.ExtId = id;
                    result.PrefabInstances++;
                    // The instance root's OWN components are scene-file data (Unity
                    // serializes prefab-instance modifications in the scene), so they get
                    // containers too - only the instanced subtree below is off-limits.
                    EmitMonoBehaviours(goPid, goPath);
                    // The instanced subtree's components live in the prefab bundle, not the
                    // scene. Emit them as MonoBehaviourContainer children under the instance
                    // node, keyed by the prefab root name (== the GLB stem).
                    if (prefabRelPaths.TryGetValue(matchedPrefab, out var relMap))
                        EmitPrefabMonoBehaviours(goPid, goPath, matchedPrefab, relMap);
                    // The shipped scene is FLATTENED: Unity builds serialize prefab instances
                    // as plain GameObjects, so this node's scene children carry the final,
                    // override-applied local transforms (the source project kept these as
                    // prefab-internal m_Modifications - the pawnshop pipe_straight_b (8)
                    // child "default" pos z=-1 / rot -90 Z that made the pipe spear through
                    // the building was exactly such a dropped override). Re-emit each child's
                    // scene TRS as a Godot editable-instance override: the scene TRS is
                    // authoritative, so this is correct whether or not it differs from the
                    // prefab default. Recursion still stops here - the GLB already carries
                    // the subtree geometry; a scene child absent from the GLB gets ADDED by
                    // Godot's editable-instance mechanism, which restores previously
                    // dropped scene-added children.
                    if (t.m_Children != null)
                    {
                        for (int ci = 0; ci < t.m_Children.Length; ci++)
                        {
                            if (!t.m_Children[ci].TryGet<Transform>(out var childT)) continue;
                            goByPid.TryGetValue(childT.m_GameObject.m_PathID, out var childGo);
                            var childRaw = childGo?.m_Name;
                            if (string.IsNullOrEmpty(childRaw)) continue;
                            ComposeBasis(childT.m_LocalPosition, childT.m_LocalRotation, childT.m_LocalScale,
                                out var cb, out var cOrig, out var cbad,
                                safeName + "/" + childRaw, result.Warnings);
                            instanceOverrides.Add(new InstanceOverrideRec
                            {
                                EditablePath = goPath,
                                // The prefab GLB imports with an extra root level (glTF root
                                // node named after the prefab stem), so a prefab-root-level
                                // child's override parent is one level below the instance.
                                NodeParent = goPath + "/" + SanitizeNodeName(matchedPrefab),
                                ChildName = SanitizeNodeName(childRaw),
                                Index = ci,
                                B = cb,
                                O = cOrig,
                            });
                            result.InstanceOverrides++;
                        }
                    }
                    continue;
                }

                // Live Unity Terrain: the ground exists only as a TerrainData heightmap,
                // so synthesize a grid mesh from it and instance it here. Without this the
                // whole island/land sheet is missing from maps authored with real Terrain.
                if (terrainCompByGo.ContainsKey(goPid))
                {
                    var terrainGlb = EmitTerrainGlb(goPid, safeName);
                    if (terrainGlb != null)
                    {
                        rec.Kind = "instance";
                        if (!prefabExtAssigned.TryGetValue(terrainGlb, out var terrExt))
                        {
                            var res = ToResPath(terrainGlb, projectRoot);
                            terrExt = NewExtId(res);
                            prefabExtAssigned[terrainGlb] = terrExt;
                        }
                        rec.ExtId = terrExt;
                        result.TerrainsEmitted++;
                        continue;
                    }
                    result.TerrainsFailed++;
                }

                // Baked geometry that could not be unbaked (no collider on the object) is
                // still exported, on a node that was forced to identity above. Previously it
                // was dropped here as a bare container and the geometry was lost entirely.
                if (mesh != null)
                {
                    // Direct mesh: export once (dedup by mesh object + material set).
                    //
                    // A static-batched blob is shared by many renderers, and until now the
                    // material set came from whichever renderer happened to first claim
                    // emission - so a 200-submesh blob ("LED (root: scene) 96", mainmap) got
                    // 199 white `submesh_N` placeholders because only one renderer's single
                    // material reached the GLB. m_StaticBatchInfo on each renderer records
                    // exactly which submesh range it owns, so assemble the whole
                    // submesh -> material map from ALL renderers that share the blob.
                    PPtr<ASMaterial>[] mats = null;
                    if (bakedNoCollider)
                        mats = ComposeBlobMaterials(mesh, mrByGo, matsByGo, meshPtrByGo);
                    if (mats == null)
                        matsByGo.TryGetValue(goPid, out mats);
                    var mk = CacheKey(mesh, mats);
                    // Blob slot coverage is reported once per EXPORTED JOB, not per node visit
                    // (a blob shared by 235 renderers must not multiply the tally).
                    if (bakedNoCollider && !meshByKey.ContainsKey(mk) && mats != null)
                    {
                        result.BlobMaterialSlots += mats.Count(m => m != null && m.m_PathID != 0);
                        result.BlobMaterialSlotCount += mats.Length;
                    }
                    if (!meshByKey.TryGetValue(mk, out var job))
                    {
                        MaterialBuilder[] builtMats = null;
                        try
                        {
                            if (mats != null && mats.Length > 0)
                                builtMats = BuildMats(mats, resolver, rawName ?? mesh.m_Name);
                        }
                        catch (Exception me)
                        {
                            result.Warnings.Add($"materials for '{rawName}': {me.Message}");
                        }
                        // Water planes (Unity builtin quads named Water/WaterPlane/WaterDeepPlane,
                        // island oceans) resolve no material in the bundle and would render as
                        // OPAQUE WHITE sheets that bury the whole terrain beneath them. A
                        // translucent blue stand-in keeps the water readable and the land visible
                        // until real water materials are ported.
                        if ((builtMats == null || builtMats.Length == 0) &&
                            (rawName ?? mesh.m_Name ?? "").IndexOf("water", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            builtMats = new[]
                            {
                                new SharpGLTF.Materials.MaterialBuilder("water_standin")
                                    .WithDoubleSide(false)
                                    .WithBaseColor(new SN.Vector4(0.16f, 0.38f, 0.55f, 0.55f))
                                    .WithAlpha(SharpGLTF.Materials.AlphaMode.BLEND),
                            };
                            result.WaterStandins++;
                        }

                        var meshMapDir = Path.Combine(projectRoot ?? ".", "models", "maps", mapName);
                        var goFile = SanitizeFileName(rawName ?? "go");
                        var meshFile = SanitizeFileName(mesh.m_Name ?? "mesh");
                        // Claimed, not just composed: the stem is built from NAMES, and two
                        // different meshes can produce the same one. PrefabExporter has had
                        // ClaimOutputPath for exactly this since it was written; the map writer
                        // did not, so a name clash silently overwrote an export.
                        var glbPath = ClaimGlbPath(meshMapDir,
                            $"{SanitizeFileName(mapName)}_{goFile}_{meshFile}", mesh);

                        job = new MeshJob
                        {
                            Mesh = mesh,
                            Mats = builtMats,
                            GlbPath = glbPath,
                            GoName = goFile,
                            MeshName = meshFile,
                            Skinned = skinned,
                        };
                        meshByKey[mk] = job;
                        meshOrder.Add(mk);
                    }

                    rec.Kind = "mesh";
                    rec.MeshKey = mk;
                    rec.ExtId = NewExtId(ToResPath(job.GlbPath, projectRoot, resPrefix));
                    if (skinned) result.Skinned++;
                    result.MeshNodes++;

                    // Synthetic <name>_mesh child, emitted right after the parent node.
                    var nodePath = goPath;
                    var meshChild = new NodeRec
                    {
                        Name = safeName + "_mesh",
                        Parent = nodePath,
                        Kind = "meshinstance",
                        ExtId = rec.ExtId,
                        // A static-batched blob is authored in the batch root's WORLD space, so
                        // its transform is identity - but identity relative to a transformed
                        // ancestor is not world identity, and these nodes hang off whichever
                        // renderer happened to emit the blob (e.g. CityRegion/Shops/Pawnshop/
                        // SlotMachineBig/LED), which put the geometry inside the slot machine.
                        // top_level makes Godot ignore the parent chain, which is what identity
                        // was already trying to express.
                        TopLevel = bakedNoCollider,
                    };
                    // NodeRec's float arrays default to ZERO, and an all-zero BASIS collapses
                    // the instanced GLB to a point - nothing renders. The child must carry
                    // IDENTITY (inherit the parent transform, geometry at the GLB's local
                    // origin). This was shipped emitting the raw zero arrays: 2249 mainmap and
                    // 2624 construct mesh children went out as Transform3D(0,...,0), which is
                    // exactly the "objects are not being rendered" symptom, and why the
                    // hand-fixed construct master has a transform on every one of those
                    // children (the editor replaced the zero basis when a rotation was set).
                    meshChild.B[0] = meshChild.B[4] = meshChild.B[8] = 1f;
                    if (BspBrushChildFlip && IsBspEntity(rawName))
                    {
                        Array.Copy(s_flip180Basis, meshChild.B, 9);
                        Array.Copy(s_flip180Origin, meshChild.O, 3);
                        BspBrushChildFlips++;
                    }
                    nodes.Add(meshChild);
                }
                else
                {
                    result.Containers++;
                }

                // MonoBehaviour containers come after the _mesh child, before child GOs.
                EmitMonoBehaviours(goPid, goPath);

                // Push children (reversed so the first child is processed first).
                if (t.m_Children != null)
                {
                    var childPath = goPath;
                    for (int ci = t.m_Children.Length - 1; ci >= 0; ci--)
                    {
                        if (t.m_Children[ci].TryGet<Transform>(out var child))
                            stack.Push((child, childPath));
                    }
                }
            }

            // ------------------------------------------- export direct-mesh GLBs
            var mapDir = Path.Combine(projectRoot ?? ".", "models", "maps", mapName);
            int exported = 0;
            for (int i = 0; i < meshOrder.Count; i++)
            {
                var job = meshByKey[meshOrder[i]];
                try
                {
                    var jobDir = Path.GetDirectoryName(job.GlbPath);
                    if (!string.IsNullOrEmpty(jobDir)) Directory.CreateDirectory(jobDir);
                    GltfExporter.ExportToGltf(job.Mesh, job.GlbPath, binary: true,
                        submeshMaterials: job.Mats, recalcNormals: recalcNormals);
                    if (!File.Exists(job.GlbPath))
                    {
                        job.Failed = true;
                        TryDelete(job.GlbPath + ".empty.txt");
                    }
                    else
                    {
                        exported++;
                        if (job.Skinned) { /* skinned count already tracked */ }
                    }
                }
                catch (Exception e)
                {
                    job.Failed = true;
                    result.Warnings.Add($"mesh '{job.MeshName}' ({job.Mesh.m_PathID}): {e.Message}");
                }

                if ((i & 0x1F) == 0x1F)
                    Console.WriteLine($"[tscn]   meshes {i + 1}/{meshOrder.Count} exported ({exported} ok)");
            }

            // Nodes whose mesh failed become plain containers; drop their _mesh child.
            var failedExtIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var n in nodes)
            {
                if (n.Kind == "mesh" && n.MeshKey != null &&
                    meshByKey.TryGetValue(n.MeshKey, out var fj) && fj.Failed)
                {
                    n.Kind = "container";
                    n.MeshKey = null;
                    if (n.ExtId != null) failedExtIds.Add(n.ExtId);
                }
            }
            nodes.RemoveAll(n => n.Kind == "meshinstance" && n.ExtId != null && failedExtIds.Contains(n.ExtId));

            if (audit != null) result.PrefabAudit = audit;
            result.NoMeshTally = noMeshTally
                .OrderByDescending(kv => kv.Value)
                .Take(40)
                .Select(kv => (kv.Key, kv.Value))
                .ToList();
            // The console tally is top-40 and hides long tails (e.g. 248 single-occurrence
            // unresolvable MeshFilters once sorted below the UI noise). Dump EVERYTHING when
            // --prefab-audit is on, beside the .tscn.
            try
            {
                var tallyPath = Path.ChangeExtension(outPath, ".nomesh.txt");
                using (var tw = new StreamWriter(tallyPath))
                    foreach (var kv in noMeshTally.OrderByDescending(kv => kv.Value))
                        tw.WriteLine($"{kv.Value}\t{kv.Key}");
            }
            catch { /* diagnostics, not worth failing the export over */ }
            result.RecoveredDistinctMeshes = recoveredMeshes.Count;
            result.MeshesExported = exported;
            result.MeshesFailed = meshOrder.Count - exported;
            result.TotalNodes = nodes.Count;

            // Drop ext resources whose mesh failed (keep prefabs).
            var failedResPaths = new HashSet<string>(
                meshByKey.Values.Where(j => j.Failed).Select(j => ToResPath(j.GlbPath, projectRoot, resPrefix)),
                StringComparer.OrdinalIgnoreCase);
            var liveExt = extResources.Where(e => !failedResPaths.Contains(e.resPath)).ToList();

            // ------------------------------------------------------- write .tscn
            var dir2 = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir2)) Directory.CreateDirectory(dir2);

            using (var w = new StreamWriter(outPath))
            {
                w.WriteLine($"[gd_scene load_steps={liveExt.Count + 1} format=3]");
                foreach (var (id, res, rtype) in liveExt)
                    w.WriteLine($"[ext_resource type=\"{rtype}\" path=\"{res}\" id=\"{id}\"]");
                w.WriteLine();
                w.WriteLine($"[node name=\"{SanitizeNodeName(mapName)}\" type=\"Node3D\"]");
                w.WriteLine();

                foreach (var n in nodes)
                {
                    switch (n.Kind)
                    {
                        case "instance":
                            w.WriteLine($"[node name=\"{n.Name}\" parent=\"{n.Parent}\" instance=ExtResource(\"{n.ExtId}\")]");
                            w.WriteLine(TransformLine(n));
                            w.WriteLine();
                            break;
                        case "mesh":
                            w.WriteLine($"[node name=\"{n.Name}\" type=\"Node3D\" parent=\"{n.Parent}\"]");
                            if (n.TopLevel) w.WriteLine("top_level = true");
                            w.WriteLine(TransformLine(n));
                            break;
                        case "meshinstance":
                            w.WriteLine($"[node name=\"{n.Name}\" parent=\"{n.Parent}\" instance=ExtResource(\"{n.ExtId}\")]");
                            if (n.TopLevel) w.WriteLine("top_level = true");
                            w.WriteLine(TransformLine(n));
                            break;
                        case "mono":
                            w.WriteLine($"[node name=\"{n.Name}\" type=\"Node3D\" parent=\"{n.Parent}\"]");
                            foreach (var p in n.Props) w.WriteLine(p);
                            w.WriteLine();
                            break;
                        default:
                            w.WriteLine($"[node name=\"{n.Name}\" type=\"Node3D\" parent=\"{n.Parent}\"]");
                            w.WriteLine(TransformLine(n));
                            w.WriteLine();
                            break;
                    }
                }

                // Editable-instance child overrides. Godot requires one [editable path=...]
                // marker per instance that is edited; the override nodes themselves must
                // reference the instanced child BY NAME (index ties it to the child slot).
                // Markers go after all node blocks, matching Godot's own writer.
                if (instanceOverrides.Count > 0)
                {
                    w.WriteLine();
                    foreach (var o in instanceOverrides)
                    {
                        w.WriteLine($"[node name=\"{o.ChildName}\" parent=\"{o.NodeParent}\" index=\"{o.Index}\"]");
                        w.WriteLine($"transform = Transform3D({F(o.B[0])}, {F(o.B[1])}, {F(o.B[2])}, {F(o.B[3])}, {F(o.B[4])}, {F(o.B[5])}, {F(o.B[6])}, {F(o.B[7])}, {F(o.B[8])}, {F(o.O[0])}, {F(o.O[1])}, {F(o.O[2])})");
                        w.WriteLine();
                    }
                    foreach (var p in instanceOverrides.Select(o => o.EditablePath).Distinct())
                        w.WriteLine($"[editable path=\"{p}\"]");
                }
            }

            result.Bytes = new FileInfo(outPath).Length;
            return result;
        }
        catch (Exception e)
        {
            result.Error = e.GetType().Name + ": " + e.Message;
            return result;
        }
    }

    static string TransformLine(NodeRec n)
    {
        var b = n.B; var o = n.O;
        return $"transform = Transform3D({F(b[0])}, {F(b[1])}, {F(b[2])}, {F(b[3])}, {F(b[4])}, {F(b[5])}, {F(b[6])}, {F(b[7])}, {F(b[8])}, {F(o[0])}, {F(o[1])}, {F(o[2])})";
    }

    // Unity local TRS -> Godot basis (9 floats, ROW-major) + origin, with hardening.
    //
    // Convention: CoordinateConverter is the Z-flip MIRROR F = diag(1,1,-1) (see its header
    // for the ground-truth evidence). The Godot node must map converted locals the way the
    // Unity node maps Unity locals: with M' = F * R * F and scale S = diag(sx,sy,sz), the
    // local basis is M' * S (F commutes with the diagonal S, and F*T*F folds into the origin).
    //
    // Serialization: Godot 4.3+ parses the .tscn 9 floats as the basis matrix ROW-major
    // (probed on the project's own 4.7.2 binary: Transform3D(1,2,3, 4,5,6, 7,8,10, ...)
    // parses to basis.x = (1,4,7) = column 0, i.e. row 0 = the first three floats). So we
    // must write basis[r*3+c] = M'(r,c) * s_c.
    //
    // HISTORY (do not reintroduce): the writer below used to emit the SN members
    // row-for-row (godot.M11, M12, M13, M21, ...), which - because `godot` is the TRANSPOSE
    // of the math matrix, see below - wrote M'^T. Under the row-major parse every rotation
    // landed INVERTED: a Unity Rx(-90) Z-up import rendered as Rx(-90) instead of Rx(+90)
    // (upside-down slab), which is what the 2249 hand-applied Rx(180) children in
    // manual_fixes/2965073988 were compensating (R'R'^T == Rx(180) for those nodes), and
    // why the 133 prop_static needed per-object "eyeballed" fixes (Ry(2*theta) for Y turns).
    // An older comment here claimed Godot reads the 9 floats as COLUMNS (Basis::set taking
    // axis vectors); that was true of Godot <= 4.2 and is NOT true of 4.3+/4.7/4.8.
    static void ComposeBasis(Vector3 p, Quaternion r, Vector3 s,
        out float[] basis, out float[] origin, out bool bad,
        string nodeName, List<string> warnings)
    {
        basis = new float[9];
        origin = new float[3];
        bad = false;

        float px = p.X, py = p.Y, pz = p.Z;
        float rx = r.X, ry = r.Y, rz = r.Z, rw = r.W;
        float sx = s.X, sy = s.Y, sz = s.Z;

        if (IsFiniteAll(px, py, pz, rx, ry, rz, rw, sx, sy, sz))
        {
            // Do NOT clamp a legitimately-zero scale up to 1e-6. Unity UI (Canvas, RectTransform)
            // legitimately has scale 0, and clamping turned ~133 UI nodes into degenerate 3D
            // nodes. A zero scale collapses geometry to nothing, which is what the authored
            // value means; the clamp only hid that. Genuinely degenerate MESH nodes are
            // reported separately by the caller so they can be surfaced rather than hidden.

            // `godot` is a System.Numerics.Matrix4x4 (row-vector convention), i.e. the
            // TRANSPOSE of the column-vector math matrix M' = F*R*F: M'(r,c) = godot.M(c+1, r+1).
            // Scale multiplies COLUMNS of M' (basis = M' * S).
            var unityRot = ASMatrix.Rotate(new AssetStudio.Quaternion(rx, ry, rz, rw));
            var godot = CoordinateConverter.ConvertTransform(unityRot);

            // ROW-major emission: basis[r*3+c] = M'(r,c) * s_c = godot.M(c+1, r+1) * s_c.
            basis[0] = godot.M11 * sx;  // M'(0,0)*sx
            basis[1] = godot.M21 * sy;  // M'(0,1)*sy
            basis[2] = godot.M31 * sz;  // M'(0,2)*sz
            basis[3] = godot.M12 * sx;  // M'(1,0)*sx
            basis[4] = godot.M22 * sy;  // M'(1,1)*sy
            basis[5] = godot.M32 * sz;  // M'(1,2)*sz
            basis[6] = godot.M13 * sx;  // M'(2,0)*sx
            basis[7] = godot.M23 * sy;  // M'(2,1)*sy
            basis[8] = godot.M33 * sz;  // M'(2,2)*sz

            var convertedPos = CoordinateConverter.ConvertPosition(px, py, pz);
            origin = new float[] { convertedPos.X, convertedPos.Y, convertedPos.Z };

            for (int i = 0; i < 12; i++)
            {
                float v = i < 9 ? basis[i] : origin[i - 9];
                if (float.IsNaN(v) || float.IsInfinity(v))
                {
                    bad = true;
                    break;
                }
            }
        }
        else
        {
            bad = true;
        }

        if (bad)
        {
            warnings.Add($"node '{nodeName}': non-finite TRS, emitted as identity");
            basis = new float[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
            origin = new float[] { 0, 0, 0 };
        }
    }

    static bool IsFiniteAll(params float[] vs)
    {
        foreach (var v in vs)
            if (float.IsNaN(v) || float.IsInfinity(v)) return false;
        return true;
    }

    static MaterialBuilder[] BuildMats(PPtr<ASMaterial>[] mats, SourceMaterialResolver resolver, string modelHint)
    {
        if (mats == null || mats.Length == 0) return null;
        var arr = GltfMaterialBuilder.BuildMaterialArray(mats);
        if (resolver != null && arr != null)
        {
            for (int i = 0; i < arr.Length && i < mats.Length; i++)
            {
                bool needSource = arr[i] == null;
                if (!needSource && mats[i].TryGet<ASMaterial>(out var ph0))
                {
                    var te = ph0.m_SavedProperties?.m_TexEnvs;
                    bool hasTex = te != null && te.Any(t => t.Value.m_Texture.m_PathID != 0);
                    needSource = !hasTex;
                }
                if (needSource && mats[i].TryGet<ASMaterial>(out var ph))
                {
                    var fixed_ = resolver.TryResolve(ph.m_Name, modelHint, allowAnyMatch: true);
                    if (fixed_ != null) arr[i] = fixed_;
                }
            }
        }
        return arr;
    }

    /// <summary>
    /// Identity of a per-mesh GLB job: the mesh AND its material set, each qualified by the file
    /// that owns it.
    ///
    /// The owning file is not decoration. A Unity path ID is unique only WITHIN one asset file,
    /// and the exporters merge many bundles into a single AssetsManager, so keying on the bare
    /// path ID let two different meshes collide and the second job be dropped - its objects then
    /// rendered the first mesh's geometry. Same class of bug as the decoded-texture cache, which
    /// was keyed on m_PathID alone and served BCBlackDaddy the "Mommy" texture.
    ///
    /// Materials are qualified the same way, and include the material's own m_FileID so two
    /// materials from different files cannot collapse either.
    /// </summary>
    static string CacheKey(AssetStudio.Mesh mesh, PPtr<ASMaterial>[] mats)
    {
        var sb = new StringBuilder();
        sb.Append(mesh?.assetsFile?.fileName ?? "?").Append('#').Append(mesh?.m_PathID ?? 0);
        if (mats != null)
            foreach (var m in mats)
                sb.Append('|').Append(m.m_FileID).Append(':').Append(m.m_PathID);
        return sb.ToString();
    }

    /// <summary>
    /// Assemble the submesh -&gt; material PPtr map of a static-batched blob
    /// ("Combined Mesh (root: X)") from the renderers that share it.
    ///
    /// Unity's static batching gives every renderer two records: its own m_Materials (its
    /// ORIGINAL per-submesh materials, kept intact by the bake) and m_StaticBatchInfo
    /// {firstSubMesh, subMeshCount} - the contiguous submesh range it owns inside the
    /// combined mesh. Those ranges tile the blob's submesh list without overlap, so the
    /// union of all owners is the whole-blob material map.
    ///
    /// A renderer whose m_StaticBatchInfo is null is not part of the batch; it draws the
    /// whole mesh, so its materials fill any submesh no ranged owner claimed (lowest
    /// priority). subMeshCount == 0 means Unity gave the renderer no geometry at all.
    ///
    /// Unclaimed slots stay null and the GLB writer falls back to its `submesh_N`
    /// placeholder - same fallback as before, just no longer for ranges Unity DID record.
    /// </summary>
    static PPtr<ASMaterial>[] ComposeBlobMaterials(AssetStudio.Mesh blob,
        Dictionary<long, MeshRenderer> mrByGo,
        Dictionary<long, PPtr<ASMaterial>[]> matsByGo,
        Dictionary<long, PPtr<AssetStudio.Mesh>> meshPtrByGo)
    {
        int n = blob?.m_SubMeshes?.Length ?? 0;
        if (n == 0) return null;

        // (goPid, mats) for whole-mesh claims; (goPid, first, count, mats) for ranged ones.
        var wholeMeshOwners = new List<(long goPid, PPtr<ASMaterial>[] mats)>();
        var rangedOwners = new List<(long goPid, int first, int count, PPtr<ASMaterial>[] mats)>();

        foreach (var kv in meshPtrByGo)
        {
            var p = kv.Value;
            if (p == null || p.m_FileID != 0 || p.m_PathID != blob.m_PathID) continue;   // blob meshes are same-file
            if (!matsByGo.TryGetValue(kv.Key, out var mats) || mats == null || mats.Length == 0) continue;

            var sbi = mrByGo.TryGetValue(kv.Key, out var rr) ? rr?.m_StaticBatchInfo : null;
            if (sbi == null || (sbi.firstSubMesh == 0 && sbi.subMeshCount >= n))
                wholeMeshOwners.Add((kv.Key, mats));
            else if (sbi.subMeshCount > 0)
                rangedOwners.Add((kv.Key, sbi.firstSubMesh, sbi.subMeshCount, mats));
        }

        if (wholeMeshOwners.Count == 0 && rangedOwners.Count == 0) return null;

        var result = new PPtr<ASMaterial>[n];
        foreach (var (_, mats) in wholeMeshOwners.OrderBy(w => w.goPid))
            for (int s = 0; s < n; s++)
                if (result[s] == null)
                    result[s] = mats[Math.Min(s, mats.Length - 1)];
        foreach (var (_, first, count, mats) in rangedOwners.OrderBy(w => w.goPid))
            for (int j = 0; j < count; j++)
            {
                int idx = first + j;
                if (idx >= n) break;
                result[idx] = mats[Math.Min(j, mats.Length - 1)];
            }
        return result;
    }

    /// <summary>
    /// Filenames claimed this run, and which mesh claimed each. A second, DIFFERENT mesh
    /// identity claiming an already-claimed name is a real collision and gets a suffix; the
    /// same mesh identity re-claiming it is the intended dedup and is left alone.
    ///
    /// Several .tscn nodes pointing at one path is therefore not evidence of a bug on its own -
    /// meshByKey deliberately shares one GLB between identical (mesh, materials) pairs, so a
    /// rock instanced 482 times legitimately references one rock GLB with 482 transforms. Only
    /// a distinct mesh identity sharing a filename means an export was overwritten.
    /// </summary>
    static readonly Dictionary<string, (string file, long pathId)> s_glbClaims =
        new(StringComparer.OrdinalIgnoreCase);

    public static int GlbPathCollisions;
    public static int GlbPathsClaimed;

    static string ClaimGlbPath(string dir, string stem, AssetStudio.Mesh mesh)
    {
        var file = mesh?.assetsFile?.fileName ?? "";
        var pathId = mesh?.m_PathID ?? 0;
        var name = stem + ".glb";

        if (s_glbClaims.TryGetValue(name, out var owner))
        {
            if (string.Equals(owner.file, file, StringComparison.OrdinalIgnoreCase) && owner.pathId == pathId)
                return Path.Combine(dir, name);      // same mesh: the intended dedup

            string candidate;
            int n = 2;
            do
            {
                candidate = $"{stem}_{n}";
                n++;
            } while (s_glbClaims.ContainsKey(candidate + ".glb"));
            name = candidate + ".glb";
            GlbPathCollisions++;
            if (GlbPathCollisions <= 20)
                Console.WriteLine($"  [name-clash] '{stem}' already written by another mesh; " +
                                  $"writing '{Path.GetFileName(name)}' instead");
        }

        s_glbClaims[name] = (file, pathId);
        GlbPathsClaimed++;
        return Path.Combine(dir, name);
    }

    // .tscn node names: avoid quotes, path separators, and other structural chars.
    static string SanitizeNodeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "n";
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (c == '"' || c == '\\' || c == '/' || c == '[' || c == ']' ||
                c == '(' || c == ')' || c == '=' || c == ',' || char.IsWhiteSpace(c) || char.IsControl(c))
                sb.Append('_');
            else sb.Append(c);
        }
        var s = sb.ToString();
        if (s.Length == 0) return "n";
        if (s[0] == '.') s = "n" + s;
        return s;
    }

    static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "n";
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (Path.GetInvalidFileNameChars().Contains(c) || char.IsWhiteSpace(c)) sb.Append('_');
            else sb.Append(c);
        }
        var s = sb.ToString();
        return s.Length == 0 ? "n" : s;
    }

    static string StripInstanceSuffix(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        int paren = name.IndexOf(" (");
        if (paren > 0) name = name.Substring(0, paren);
        return name;
    }

    /// <param name="resPrefix">
    /// Path, relative to the GODOT PROJECT root, that <paramref name="projectRoot"/> sits under.
    /// Empty for the base export. A mod writes into &lt;project&gt;/mods/&lt;id&gt;/, so its .tscn
    /// must say res://mods/&lt;id&gt;/models/... and not res://models/... - Godot resolves
    /// res:// against the project root, so the shorter form points at nothing. Measured before
    /// this existed: 2645 of 2711 mod-scene references did not resolve.
    /// </param>
    static string ToResPath(string fullPath, string projectRoot, string resPrefix = "")
    {
        try
        {
            var p = Path.GetFullPath(fullPath).Replace('\\', '/');
            if (!string.IsNullOrEmpty(projectRoot))
            {
                var root = Path.GetFullPath(projectRoot).Replace('\\', '/').TrimEnd('/') + "/";
                if (p.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    // Exactly ONE slash between segments. The previous form was
                    // "res://" + prefix + "/" + rest, which with an empty prefix produced
                    // "res:///models/..." - three slashes, which is what every base-export
                    // reference in mainmap.tscn said. It was tolerated, but it is not the
                    // canonical res:// form and it is what a reader (or Godot's own parser)
                    // sees, so it is worth not emitting.
                    var rel = p.Substring(root.Length);
                    var trimmed = (resPrefix ?? "").Trim('/');
                    return string.IsNullOrEmpty(trimmed)
                        ? "res://" + rel
                        : "res://" + trimmed + "/" + rel;
                }
            }
            return p;
        }
        catch
        {
            return fullPath;
        }
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    static string F(float v)
    {
        if (float.IsNaN(v) || float.IsInfinity(v)) return "0";
        if (Math.Abs(v) < 1e-9f) return "0";
        // Avoid E-notation (keep the .tscn parser happy); keep full precision for tiny scales.
        if (Math.Abs(v) < 1e-3f || Math.Abs(v) >= 1e9f)
            return v.ToString("F9", CultureInfo.InvariantCulture);
        if (Math.Abs(v - (long)v) < 1e-6f)
            return ((long)v).ToString(CultureInfo.InvariantCulture);
        return v.ToString("G9", CultureInfo.InvariantCulture);
    }
}
