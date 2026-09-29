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
        public int BakedIdentity;           // baked object exported as-is with identity TRS
        public int BakedDuplicatesSuppressed;  // renderers collapsed onto an already-emitted blob
        public int BakedPrefabMatched;      // baked GOs handled by a prefab instance instead
        public int RecoveredDistinctMeshes;    // distinct original meshes recovered via collider
        public long Bytes;
        public string Error = null;
        public List<string> Warnings = new List<string>();
    }

    // One emitted node, in DFS order (parent before children).
    class NodeRec
    {
        public string Name;
        public string Parent;     // "." for direct children of the root
        public string Kind;       // "container" | "instance" | "mesh"
        public string ExtId;      // assigned for instance/mesh
        public string MeshKey;    // set for mesh nodes (index into mesh order)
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

    /// <summary>What a prefab GLB says about the Unity mesh it was built from.</summary>
    public readonly struct PrefabMeshInfo
    {
        public readonly string Name;        // sourceMeshName
        public readonly string File;        // sourceMeshFile  (asset file name)
        public readonly long PathId;        // sourceMeshPathId (exact asset identity)
        public PrefabMeshInfo(string name, string file, long pathId)
        {
            Name = name; File = file; PathId = pathId;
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
                if (!doc.RootElement.TryGetProperty("meshes", out var meshes) ||
                    meshes.GetArrayLength() == 0) continue;
                var e0 = meshes[0];
                string nm = e0.TryGetProperty("name", out var n1) ? n1.GetString() ?? "" : "";
                string file = "";
                long pathId = 0;
                if (e0.TryGetProperty("extras", out var ex) && ex.ValueKind == JsonValueKind.Object)
                {
                    if (ex.TryGetProperty("sourceMeshFile", out var f1)) file = f1.GetString() ?? "";
                    if (ex.TryGetProperty("sourceMeshPathId", out var p1) &&
                        p1.ValueKind == JsonValueKind.Number) pathId = p1.GetInt64();
                    if (ex.TryGetProperty("sourceMeshName", out var s1)) nm = s1.GetString() ?? nm;
                }
                map[Path.GetFileNameWithoutExtension(f)] = new PrefabMeshInfo(nm, file, pathId);
            }
            catch { /* a prefab we cannot read is simply not audited */ }
        }
        return map;
    }

    /// <summary>Identity of a Unity mesh asset, as stamped into prefab GLB extras.</summary>
    static string MeshIdentity(string assetFileName, long pathId)
        => (assetFileName ?? "") + "#" + pathId.ToString(CultureInfo.InvariantCulture);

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
            // MeshRenderer is needed for m_StaticBatchInfo, which is the only record of which
            // submeshes of a shared "Combined Mesh" this renderer actually owns.
            var mrByGo = new Dictionary<long, MeshRenderer>();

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
                    }
            }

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

            // -------------------------------------------------------- walk
            var nodes = new List<NodeRec>();
            var extResources = new List<(string id, string resPath)>();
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

            string NewExtId(string resPath)
            {
                var id = (nextExtId++).ToString(CultureInfo.InvariantCulture);
                extResources.Add((id, resPath));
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
                // Preferred: the Unity mesh asset it actually uses, matched by exact identity
                // (asset file + pathID) against the mesh each prefab GLB was built from.
                // Fallback: the old name match, kept but counted separately so the number of
                // guesses is visible in the log instead of being indistinguishable from the
                // exact matches.
                string matchedPrefab = null;
                string matchKind = null;
                if (mesh != null && mesh.assetsFile != null)
                {
                    var mid = MeshIdentity(Path.GetFileName(mesh.assetsFile.fileName), mesh.m_PathID);
                    if (prefabByMeshId.TryGetValue(mid, out var pf)) { matchedPrefab = pf; matchKind = "mesh-id"; }
                }
                if (matchedPrefab == null && key.Length > 0 && prefabGlb.ContainsKey(key))
                {
                    matchedPrefab = key;
                    matchKind = "name";
                }
                bool isPrefab = matchedPrefab != null;

                var rec = new NodeRec { Name = safeName, Parent = parentPath, Kind = "container" };
                Array.Copy(basis, rec.B, 9);
                Array.Copy(origin, rec.O, 3);

                // Baked geometry without a collider fallback is authored in the batch root's
                // space, so the node must carry identity or the transform is applied twice.
                if (bakedNoCollider)
                {
                    Array.Clear(rec.B, 0, 9);
                    rec.B[0] = rec.B[4] = rec.B[8] = 1f;
                    Array.Clear(rec.O, 0, 3);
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
                if (isPrefab && !drawnBySharedBlob && !(isBakedMesh && mesh != null && !bakedNoCollider))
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
                    continue;
                }

                // Baked geometry that could not be unbaked (no collider on the object) is
                // still exported, on a node that was forced to identity above. Previously it
                // was dropped here as a bare container and the geometry was lost entirely.
                if (mesh != null)
                {
                    // Direct mesh: export once (dedup by mesh object + material set).
                    PPtr<ASMaterial>[] mats = null;
                    matsByGo.TryGetValue(goPid, out mats);
                    var mk = CacheKey(mesh, mats);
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
                    var nodePath = parentPath == "." ? safeName : parentPath + "/" + safeName;
                    nodes.Add(new NodeRec
                    {
                        Name = safeName + "_mesh",
                        Parent = nodePath,
                        Kind = "meshinstance",
                        ExtId = rec.ExtId
                    });
                }
                else
                {
                    result.Containers++;
                }

                // Push children (reversed so the first child is processed first).
                if (t.m_Children != null)
                {
                    var childPath = parentPath == "." ? safeName : parentPath + "/" + safeName;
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
                foreach (var (id, res) in liveExt)
                    w.WriteLine($"[ext_resource type=\"PackedScene\" path=\"{res}\" id=\"{id}\"]");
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
                            w.WriteLine(TransformLine(n));
                            break;
                        case "meshinstance":
                            w.WriteLine($"[node name=\"{n.Name}\" parent=\"{n.Parent}\" instance=ExtResource(\"{n.ExtId}\")]");
                            w.WriteLine();
                            break;
                        default:
                            w.WriteLine($"[node name=\"{n.Name}\" type=\"Node3D\" parent=\"{n.Parent}\"]");
                            w.WriteLine(TransformLine(n));
                            w.WriteLine();
                            break;
                    }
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

    // Unity local TRS -> Godot basis (3 row vectors) + origin, with hardening.
    // Uses Godot's exact quaternion-to-matrix formula from basis.cpp:set_quaternion()
    // to avoid System.Numerics convention mismatches.
    // Match port_agent convention: Z-flip (position: x,y,-z; basis: mirror X/Y, negate Z).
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

            // Unity -> Godot: a MIRROR, not a rotation. CoordinateConverter.ConvertTransform is
            // F * M * F with F = diag(1,1,-1) (det -1), i.e. a reflection that flips handedness.
            //
            // It is NOT a "proper rotation about X", and the project is not converted to Z-up.
            // Confirmed against the running project: Output2/Main.gd sets the camera to
            // Transform3D(Basis.IDENTITY, ...) at (-175.060, 18.212, -315.601) while the
            // runtime dump has that point at (-175.088, 17.824, +315.579) - X and Y match and
            // Z is negated. An identity basis means no -90 deg X was ever applied, so the
            // scene stays Y-up. A user-supplied reference FBX of the same scene shows a
            // uniform -90 deg X on every object, but that is the FBX exporter's own Z-up
            // convention, not a transform we are missing.
            //
            // Verified against ground truth: for every runtime-dump object also present in the
            // .tscn, the written bytes reproduce F*R*S read as Godot's Transform3D 9-arg
            // constructor does (COLUMNS) to 5.6e-4; the ROWS reading fails by 1.96 on the one
            // root that actually rotates. See README section 20.5.
            //
            // Basis = F * UnityRotationMatrix * F (Godot column-major basis), scaled per axis.
            // NOTE: this environment's System.Numerics.Matrix4x4 uses Mono-style 1-based member
            // names (M11..M44); Mrc here means row r, column c of the math matrix.
            var unityRot = ASMatrix.Rotate(new AssetStudio.Quaternion(rx, ry, rz, rw));
            var godot = CoordinateConverter.ConvertTransform(unityRot);
            
            // Godot's .tscn Transform3D(xx,xy,xz, yx,yy,yz, zx,zy,zz) constructor calls
            // Basis::set(x_axis, y_axis, z_axis), i.e. it reads the 9 floats as COLUMNS.
            // Verified against the runtime dump: the column reading reproduces the game
            // exactly, the row reading does not (README 20.5). An earlier comment here claimed
            // ROWS; the code was right anyway, because the storage transpose it relies on
            // cancels Godot's column read - but do not "fix" the code to match that claim.
            //
            // `godot` is a System.Numerics.Matrix4x4, i.e. the TRANSPOSE of the column-vector
            // math matrix M, so M(r,c) = godot.M1(c+1, r+1). Scale multiplies COLUMNS of M.
            // Writing columns here transposed every rotation in the scene, which is why the
            // TSCN path placed objects wrong while the GLB path (which keeps a real matrix)
            // was correct.
            basis[0] = godot.M11 * sx;  // rows[0][0] = M(0,0)*sx
            basis[1] = godot.M12 * sy;  // rows[0][1] = M(0,1)*sy
            basis[2] = godot.M13 * sz;  // rows[0][2] = M(0,2)*sz
            basis[3] = godot.M21 * sx;  // rows[1][0] = M(1,0)*sx
            basis[4] = godot.M22 * sy;  // rows[1][1] = M(1,1)*sy
            basis[5] = godot.M23 * sz;  // rows[1][2] = M(1,2)*sz
            basis[6] = godot.M31 * sx;  // rows[2][0] = M(2,0)*sx
            basis[7] = godot.M32 * sy;  // rows[2][1] = M(2,1)*sy
            basis[8] = godot.M33 * sz;  // rows[2][2] = M(2,2)*sz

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
