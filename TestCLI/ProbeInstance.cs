// TestCLI/ProbeInstance.cs
// Probe: scene instance GO -> subtree (name, TRS, mesh refs) + matching prefab root in
// the prefab bundle + bounds comparison (baked blob vs original mesh transformed by
// the instance TRS). Used to validate the "export original + TRS, skip baked" design.
using AssetStudio;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

class ProbeInstance
{
    struct Bounds { public Vector3 min, max; }
    static void PrintTree(Transform t, string indent, Dictionary<long, GameObject> goByPid,
        bool stopAfterFirstMesh = false, int depth = 0)
    {
        goByPid.TryGetValue(t.m_GameObject.m_PathID, out var go);
        string name = go?.m_Name ?? $"t{t.m_PathID}";
        var p = t.m_LocalPosition; var r = t.m_LocalRotation; var s = t.m_LocalScale;
        string meshInfo = "";
        if (go?.m_Components != null)
            foreach (var c in go.m_Components)
                if (c.TryGet<MeshFilter>(out var mf) && mf.m_Mesh.TryGet<AssetStudio.Mesh>(out var m))
                    meshInfo = $"  [MF -> {m.m_Name} verts={m.m_VertexCount}]";
                else if (c.TryGet<SkinnedMeshRenderer>(out var smr) && smr.m_Mesh.TryGet<AssetStudio.Mesh>(out var sm))
                    meshInfo = $"  [SMR -> {sm.m_Name} verts={sm.m_VertexCount}]";
        Console.WriteLine($"{indent}{name}  pos=({p.X:0.###},{p.Y:0.###},{p.Z:0.###}) rot=({r.X:0.###},{r.Y:0.###},{r.Z:0.###},{r.W:0.###}) scl=({s.X:0.###},{s.Y:0.###},{s.Z:0.###}){meshInfo}");
        if (stopAfterFirstMesh && meshInfo.Contains("[MF") && depth > 0) return;
        if (t.m_Children != null)
            foreach (var c in t.m_Children)
                if (c.TryGet<Transform>(out var child))
                    PrintTree(child, indent + "  ", goByPid, stopAfterFirstMesh, depth + 1);
    }

    static Bounds GetBounds(AssetStudio.Mesh m)
    {
        float minx = float.MaxValue, miny = float.MaxValue, minz = float.MaxValue;
        float maxx = float.MinValue, maxy = float.MinValue, maxz = float.MinValue;
        for (int i = 0; i < m.m_VertexCount; i++)
        {
            float x = m.m_Vertices[i * 3], y = m.m_Vertices[i * 3 + 1], z = m.m_Vertices[i * 3 + 2];
            if (float.IsNaN(x)) continue;
            if (x < minx) minx = x; if (x > maxx) maxx = x;
            if (y < miny) miny = y; if (y > maxy) maxy = y;
            if (z < minz) minz = z; if (z > maxz) maxz = z;
        }
        return new Bounds { min = new Vector3(minx, miny, minz), max = new Vector3(maxx, maxy, maxz) };
    }

    static AssetStudio.Mesh FindFirstMesh(Transform t, Dictionary<long, GameObject> goByPid)
    {
        goByPid.TryGetValue(t.m_GameObject.m_PathID, out var go);
        if (go?.m_Components != null)
            foreach (var c in go.m_Components)
                if (c.TryGet<MeshFilter>(out var mf) && mf.m_Mesh.TryGet<AssetStudio.Mesh>(out var mm) && mm.m_VertexCount > 0)
                    return mm;
        if (t.m_Children != null)
            foreach (var c in t.m_Children)
                if (c.TryGet<Transform>(out var ch))
                {
                    var r = FindFirstMesh(ch, goByPid);
                    if (r != null) return r;
                }
        return null;
    }

    public static void ProbePrefab(string dir, string rootName)
    {
        var am = new AssetsManager();
        string[] bundles = { "default.prefabs_assets_all.bundle", "default.meshes_assets_all.bundle",
                             "default.materials_assets_all.bundle", "default.textures_assets_all.bundle" };
        foreach (var b in bundles)
        {
            var p = Path.Combine(dir, b);
            if (File.Exists(p)) { try { am.LoadFiles(p); Console.WriteLine($"loaded {b}"); } catch (Exception e) { Console.WriteLine($"skip {b}: {e.Message}"); } }
        }

        var goByPid = new Dictionary<long, GameObject>();
        var trByPid = new Dictionary<long, Transform>();
        var trFile = new Dictionary<long, string>();
        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
            {
                if (o is GameObject g) goByPid[g.m_PathID] = g;
                else if (o is Transform t) { trByPid[t.m_PathID] = t; trFile[t.m_PathID] = f.fileName; }
            }

        foreach (var t in trByPid.Values)
        {
            if (t.m_Father.m_PathID != 0) continue;
            goByPid.TryGetValue(t.m_GameObject.m_PathID, out var go);
            if (go == null || go.m_Name != rootName) continue;

            Console.WriteLine($"=== PREFAB '{rootName}' (pid={t.m_PathID}, file={Path.GetFileName(trFile[t.m_PathID])}) ===");
            PrintTree(t, "", goByPid, false, 0);
            Console.WriteLine();

            // materials of each renderer in subtree
            Console.WriteLine("=== RENDERERS/MATERIALS in subtree ===");
            CollectRenderers(t, goByPid, 0);
            return;
        }
        Console.WriteLine($"prefab '{rootName}' not found");
    }

    static void CollectRenderers(Transform t, Dictionary<long, GameObject> goByPid, int depth)
    {
        if (depth > 25) return;
        goByPid.TryGetValue(t.m_GameObject.m_PathID, out var go);
        if (go?.m_Components != null)
        {
            foreach (var c in go.m_Components)
            {
                if (c.TryGet<MeshFilter>(out var mf) && mf.m_Mesh.TryGet<AssetStudio.Mesh>(out var m))
                {
                    PrintRenderer(go, m, mf, "MF");
                }
                else if (c.TryGet<SkinnedMeshRenderer>(out var smr) && smr.m_Mesh.TryGet<AssetStudio.Mesh>(out var sm))
                {
                    PrintRenderer(go, sm, smr, "SMR");
                    if (smr.m_Bones != null)
                        Console.WriteLine($"    bones: {smr.m_Bones.Length}");
                }
            }
        }
        if (t.m_Children != null)
            foreach (var c in t.m_Children)
                if (c.TryGet<Transform>(out var ch)) CollectRenderers(ch, goByPid, depth + 1);
    }

    static void PrintRenderer(GameObject go, AssetStudio.Mesh m, System.Object rend, string kind)
    {
        string mats = "";
        if (rend is MeshRenderer mr && mr.m_Materials != null)
            for (int i = 0; i < mr.m_Materials.Length; i++)
                if (mr.m_Materials[i].TryGet<Material>(out var mm)) mats += $"'{mm.m_Name}' ";
        if (rend is SkinnedMeshRenderer smr2 && smr2.m_Materials != null)
            for (int i = 0; i < smr2.m_Materials.Length; i++)
                if (smr2.m_Materials[i].TryGet<Material>(out var mm)) mats += $"'{mm.m_Name}' ";
        bool skinned = m.m_Skin != null && m.m_Skin.Length > 0;
        int shapes = m.m_Shapes?.channels?.Sum(ch => ch.frameCount) ?? 0;
        Console.WriteLine($"  [{kind}] GO='{go.m_Name}' mesh='{m.m_Name}' verts={m.m_VertexCount} submeshes={m.m_SubMeshes?.Length} skinned={skinned} blendshapes={shapes} mats=[{mats}]");
    }

    public static void Run(string sceneBundle, string instanceName)
    {
        var am = new AssetsManager();
        am.LoadFiles(sceneBundle);
        var dir = Path.GetDirectoryName(sceneBundle);
        string[] sibs = { "default.prefabs_assets_all.bundle", "default.meshes_assets_all.bundle", "default.materials_assets_all.bundle" };
        foreach (var s in sibs)
        {
            var p = Path.Combine(dir, s);
            if (File.Exists(p)) { try { am.LoadFiles(p); } catch { } }
        }

        var goByPid = new Dictionary<long, GameObject>();
        var trByPid = new Dictionary<long, Transform>();
        var trFile = new Dictionary<long, string>();
        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
            {
                if (o is GameObject g) goByPid[g.m_PathID] = g;
                else if (o is Transform t) { trByPid[t.m_PathID] = t; trFile[t.m_PathID] = f.fileName; }
            }

        // BROAD SCAN: every GO whose name contains instanceName base or "Combined"
        string baseName = instanceName;
        int paren = baseName.IndexOf(" (");
        if (paren > 0) baseName = baseName.Substring(0, paren);
        Console.WriteLine($"=== ALL GOs named like '{baseName}*' or 'Combined*' ===");
        int shown = 0;
        foreach (var go in goByPid.Values)
        {
            if (go.m_Name == null) continue;
            bool match = go.m_Name.StartsWith(baseName) || go.m_Name.Contains("Combined");
            if (!match) continue;
            shown++;
            if (shown > 40) { Console.WriteLine("... (truncated)"); break; }
            var t = go.m_Transform;
            var p = t.m_LocalPosition; var r = t.m_LocalRotation; var s = t.m_LocalScale;
            var comps = new List<string>();
            if (go.m_Components != null)
                foreach (var c in go.m_Components)
                {
                    if (c.TryGet<MeshFilter>(out var mf))
                        comps.Add(mf.m_Mesh.TryGet<AssetStudio.Mesh>(out var mm) ? $"MF[{mm.m_Name}]" : "MF[?]");
                    else if (c.TryGet<SkinnedMeshRenderer>(out var smr))
                        comps.Add(smr.m_Mesh.TryGet<AssetStudio.Mesh>(out var sm) ? $"SMR[{sm.m_Name}]" : "SMR[?]");
                    else if (c.TryGet<MeshRenderer>(out var mr))
                        comps.Add($"MR[{(mr.m_Materials?.Length ?? 0)}mats]");
                }
            string father = "";
            if (t.m_Father.TryGet<Transform>(out var ft) && ft.m_GameObject.TryGet<GameObject>(out var fg))
                father = fg.m_Name;
            string fname = trFile.TryGetValue(t.m_PathID, out var fval) ? Path.GetFileName(fval) : "?";
            Console.WriteLine($"  '{go.m_Name}' (pid={go.m_PathID}, file={fname}) father='{father}' pos=({p.X:0.#},{p.Y:0.#},{p.Z:0.#}) scl=({s.X:0.###},{s.Y:0.###},{s.Z:0.###}) comp=[{string.Join(",", comps)}]");
        }
        Console.WriteLine($"(shown {shown})");

        // roots named baseName in any file
        Console.WriteLine($"=== ROOT transforms named exactly '{baseName}' (any file) ===");
        foreach (var t in trByPid.Values)
        {
            if (t.m_Father.m_PathID != 0) continue;
            goByPid.TryGetValue(t.m_GameObject.m_PathID, out var go);
            if (go != null && go.m_Name == baseName)
            {
                string fname2 = trFile.TryGetValue(t.m_PathID, out var fval2) ? Path.GetFileName(fval2) : "?";
                Console.WriteLine($"  file={fname2} pid={t.m_PathID}");
            }
        }

        // resolve scene file + instance first (needed by the deeper probe below)
        SerializedFile sceneFile = null; int best = -1;
        foreach (var f in am.assetsFileList)
        {
            int n = f.Objects.OfType<Transform>().Count();
            if (n > best) { best = n; sceneFile = f; }
        }
        var sceneTrPids = new HashSet<long>();
        foreach (var o in sceneFile.Objects) if (o is Transform t) sceneTrPids.Add(t.m_PathID);
        Transform instance = null;
        foreach (var t in sceneTrPids.Select(id => trByPid[id]))
        {
            goByPid.TryGetValue(t.m_GameObject.m_PathID, out var go);
            if (go != null && go.m_Name == instanceName) { instance = t; break; }
        }
        if (instance == null) { Console.WriteLine($"instance '{instanceName}' not found"); return; }

        // DEEPER: all meshes with 'quad' in name + all root GOs in non-scene files + raw MF target of the instance
        Console.WriteLine($"=== MESHES with '{baseName.ToLower()}' in name ===");
        int msh = 0;
        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
                if (o is AssetStudio.Mesh m && m.m_Name != null && m.m_Name.ToLower().Contains(baseName.ToLower()))
                {
                    msh++;
                    if (msh <= 20) Console.WriteLine($"  '{m.m_Name}' verts={m.m_VertexCount} file={Path.GetFileName(f.fileName)}");
                }
        Console.WriteLine($"(total {msh})");

        Console.WriteLine("=== ROOT GOs in non-scene files (sample) ===");
        int rgs = 0;
        foreach (var f in am.assetsFileList)
        {
            if (f == sceneFile) continue;
            foreach (var o in f.Objects)
                if (o is Transform t && t.m_Father.m_PathID == 0)
                {
                    goByPid.TryGetValue(t.m_GameObject.m_PathID, out var go);
                    if (go != null && go.m_Name != null)
                    {
                        rgs++;
                        if (rgs <= 25) Console.WriteLine($"  '{go.m_Name}' file={Path.GetFileName(f.fileName)}");
                    }
                }
        }
        Console.WriteLine($"(total {rgs})");

        // raw mesh target of the instance GO's MeshFilter
        goByPid.TryGetValue(instance.m_GameObject.m_PathID, out var ig);
        if (ig?.m_Components != null)
            foreach (var c in ig.m_Components)
                if (c.TryGet<MeshFilter>(out var mf))
                {
                    Console.WriteLine($"=== INSTANCE raw MeshFilter: m_Mesh.pathID={mf.m_Mesh.m_PathID} fileID={mf.m_Mesh.m_FileID} ===");
                    foreach (var f in am.assetsFileList)
                        foreach (var o in f.Objects)
                            if (o is AssetStudio.Mesh m && m.m_PathID == mf.m_Mesh.m_PathID)
                                Console.WriteLine($"  FOUND mesh pid in file {Path.GetFileName(f.fileName)}: '{m.m_Name}' verts={m.m_VertexCount}");
                }

        Console.WriteLine($"=== INSTANCE SUBTREE: {instanceName} ===");
        PrintTree(instance, "", goByPid, true, 0);
        Console.WriteLine();

        var prefabRoots = new List<Transform>();
        foreach (var f in am.assetsFileList)
        {
            if (f == sceneFile) continue;
            foreach (var o in f.Objects)
            {
                if (o is Transform t && t.m_Father.m_PathID == 0)
                {
                    goByPid.TryGetValue(t.m_GameObject.m_PathID, out var go);
                    if (go != null && go.m_Name == baseName) prefabRoots.Add(t);
                }
            }
        }
        Console.WriteLine($"=== PREFAB ROOTS named '{baseName}' (non-scene files): {prefabRoots.Count} ===");
        foreach (var pr in prefabRoots.Take(3))
        {
            PrintTree(pr, "", goByPid, false, 0);
            Console.WriteLine();
        }

        var baked = FindFirstMesh(instance, goByPid);
        var original = prefabRoots.Count > 0 ? FindFirstMesh(prefabRoots[0], goByPid) : null;
        if (baked != null && original != null)
        {
            var bb = GetBounds(baked); var ob = GetBounds(original);
            Console.WriteLine($"BAKED  '{baked.m_Name}'  min=({bb.min.X:0.#},{bb.min.Y:0.#},{bb.min.Z:0.#}) max=({bb.max.X:0.#},{bb.max.Y:0.#},{bb.max.Z:0.#})");
            Console.WriteLine($"ORIG   '{original.m_Name}' min=({ob.min.X:0.#},{ob.min.Y:0.#},{ob.min.Z:0.#}) max=({ob.max.X:0.#},{ob.max.Y:0.#},{ob.max.Z:0.#})");
            var ip = instance.m_LocalPosition; var ir = instance.m_LocalRotation; var iscl = instance.m_LocalScale;
            float qx = ir.X, qy = ir.Y, qz = ir.Z, qw = ir.W;
            float r00 = 1 - 2 * (qy * qy + qz * qz), r01 = 2 * (qx * qy - qw * qz), r02 = 2 * (qx * qz + qw * qy);
            float r10 = 2 * (qx * qy + qw * qz), r11 = 1 - 2 * (qx * qx + qz * qz), r12 = 2 * (qy * qz - qw * qx);
            float r20 = 2 * (qx * qz - qw * qy), r21 = 2 * (qy * qz + qw * qx), r22 = 1 - 2 * (qx * qx + qy * qy);
            float mnX = float.MaxValue, mnY = float.MaxValue, mnZ = float.MaxValue;
            float mxX = float.MinValue, mxY = float.MinValue, mxZ = float.MinValue;
            for (int cx = 0; cx <= 1; cx++) for (int cy = 0; cy <= 1; cy++) for (int cz = 0; cz <= 1; cz++)
            {
                var v = new Vector3(cx == 0 ? ob.min.X : ob.max.X, cy == 0 ? ob.min.Y : ob.max.Y, cz == 0 ? ob.min.Z : ob.max.Z);
                float tx = (r00 * v.X * iscl.X + r01 * v.Y * iscl.Y + r02 * v.Z * iscl.Z) + ip.X;
                float ty = (r10 * v.X * iscl.X + r11 * v.Y * iscl.Y + r12 * v.Z * iscl.Z) + ip.Y;
                float tz = (r20 * v.X * iscl.X + r21 * v.Y * iscl.Y + r22 * v.Z * iscl.Z) + ip.Z;
                if (tx < mnX) mnX = tx; if (tx > mxX) mxX = tx;
                if (ty < mnY) mnY = ty; if (ty > mxY) mxY = ty;
                if (tz < mnZ) mnZ = tz; if (tz > mxZ) mxZ = tz;
            }
            Console.WriteLine($"ORIG*TRS (approx, ignores internal hierarchy) min=({mnX:0.#},{mnY:0.#},{mnZ:0.#}) max=({mxX:0.#},{mxY:0.#},{mxZ:0.#})");
        }
        else
        {
            Console.WriteLine($"baked={(baked?.m_Name ?? "null")} original={(original?.m_Name ?? "null")}");
        }
    }
}