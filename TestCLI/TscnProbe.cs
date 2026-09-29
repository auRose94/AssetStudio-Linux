using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio;

// TscnProbe: characterizes the scene hierarchy to drive the .tscn exporter design.
// - Buckets scene GameObjects by prefab-name-match vs direct-mesh vs container.
// - For direct-mesh nodes, reports local TRS magnitudes + parent chain to detect
//   world-baked (Combined Mesh) vs placed geometry.
class TscnProbe
{
    public static void Run(string sceneBundle, string prefabsDir)
    {
        var am = new AssetsManager();
        am.LoadFiles(sceneBundle);

        var dir = Path.GetDirectoryName(sceneBundle);
        string[] sibs = {
            "default.prefabs_assets_all.bundle",
            "default.meshes_assets_all.bundle",
            "default.materials_assets_all.bundle",
            "default.textures_assets_all.bundle",
            "mainmap_assets_all.bundle",
        };
        foreach (var s in sibs)
        {
            var p = Path.Combine(dir, s);
            if (File.Exists(p)) { try { am.LoadFiles(p); } catch { } }
        }

        // prefab GLB names on disk
        var prefabNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(prefabsDir))
            foreach (var f in Directory.EnumerateFiles(prefabsDir, "*.glb"))
                prefabNames.Add(Path.GetFileNameWithoutExtension(f));

        Console.WriteLine("Per-file breakdown:");
        foreach (var f in am.assetsFileList)
        {
            int gos = 0, trs = 0, comb = 0;
            foreach (var o in f.Objects)
            {
                if (o is GameObject) gos++;
                else if (o is Transform) trs++;
                else if (o is AssetStudio.Mesh mm && mm.m_Name != null && mm.m_Name.StartsWith("Combined Mesh")) comb++;
            }
            Console.WriteLine($"  {f.fileName}: GOs={gos} transforms={trs} combinedMeshes={comb} totalObjs={f.Objects.Count}");
        }

        // Scene file = the one with baked "Combined Mesh" geometry (a scene, not a library).
        // Fallback: most GameObjects.
        SerializedFile sceneFilePick = null;
        int best = -1;
        foreach (var f in am.assetsFileList)
        {
            int comb = 0, gos = 0, trs = 0;
            foreach (var o in f.Objects)
            {
                if (o is AssetStudio.Mesh mm && mm.m_Name != null && mm.m_Name.StartsWith("Combined Mesh")) comb++;
                else if (o is GameObject) gos++;
                else if (o is Transform) trs++;
            }
            int score = trs * 10000 + gos + comb * 100;
            if (score > best) { best = score; sceneFilePick = f; }
        }
        Console.WriteLine($"Picked scene file: {sceneFilePick?.fileName} (score={best})");

        // Index by pathID (all files) but track the scene file's transform pathIDs.
        var goByPid = new Dictionary<long, GameObject>();
        var trByPid = new Dictionary<long, Transform>();
        var mfByGo = new Dictionary<long, MeshFilter>();
        var mrByGo = new Dictionary<long, MeshRenderer>();
        var smrByGo = new Dictionary<long, SkinnedMeshRenderer>();

        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
            {
                switch (o)
                {
                    case GameObject go: goByPid[go.m_PathID] = go; break;
                    case Transform t: trByPid[t.m_PathID] = t; break;
                    case MeshFilter mf when mf.m_GameObject.TryGet<GameObject>(out var g1): mfByGo[g1.m_PathID] = mf; break;
                    case MeshRenderer mr when mr.m_GameObject.TryGet<GameObject>(out var g2): mrByGo[g2.m_PathID] = mr; break;
                    case SkinnedMeshRenderer smr when smr.m_GameObject.TryGet<GameObject>(out var g3): smrByGo[g3.m_PathID] = smr; break;
                }
            }

        // Only walk the SCENE file's roots (father==0 within scene file).
        var sceneTrPids = new HashSet<long>();
        if (sceneFilePick != null)
            foreach (var o in sceneFilePick.Objects)
                if (o is Transform t2) sceneTrPids.Add(t2.m_PathID);

        var roots = trByPid.Values
            .Where(t => sceneTrPids.Contains(t.m_PathID) &&
                        (t.m_Father.m_PathID == 0 || !trByPid.ContainsKey(t.m_Father.m_PathID)))
            .OrderBy(t => t.m_PathID).ToList();

        int prefabMatch = 0, directMesh = 0, container = 0, combined = 0;
        var meshNameUse = new Dictionary<string, (int count, long verts, bool combined)>(StringComparer.OrdinalIgnoreCase);
        var sampled = new List<string>();

        var visited = new HashSet<long>();
        void Walk(Transform t)
        {
            if (!visited.Add(t.m_PathID)) return;
            goByPid.TryGetValue(t.m_GameObject.m_PathID, out var go);
            var name = go?.m_Name ?? "?";
            var key = Strip(name);

            AssetStudio.Mesh m = null;
            if (mfByGo.TryGetValue(t.m_GameObject.m_PathID, out var mf) &&
                mf.m_Mesh.TryGet<AssetStudio.Mesh>(out var mesh0) && mesh0 != null && mesh0.m_VertexCount > 0)
                m = mesh0;
            else if (smrByGo.TryGetValue(t.m_GameObject.m_PathID, out var smr0) &&
                     smr0.m_Mesh.TryGet<AssetStudio.Mesh>(out var sm0) && sm0 != null)
                m = sm0;

            if (prefabNames.Contains(key)) prefabMatch++;
            else if (m != null)
            {
                directMesh++;
                var isComb = m.m_Name != null && m.m_Name.StartsWith("Combined Mesh");
                if (isComb) combined++;
                if (meshNameUse.TryGetValue(m.m_Name ?? "?", out var prev))
                    meshNameUse[m.m_Name ?? "?"] = (prev.count + 1, prev.verts, isComb);
                else meshNameUse[m.m_Name ?? "?"] = (1, m.m_VertexCount, isComb);

                if (sampled.Count < 8)
                {
                    var pos = t.m_LocalPosition;
                    var scl = t.m_LocalScale;
                    string parentName = "(root)";
                    if (t.m_Father.m_PathID != 0 && t.m_Father.TryGet<GameObject>(out var fp) && goByPid.TryGetValue(fp.m_PathID, out var fgo))
                        parentName = fgo.m_Name;
                    sampled.Add($"{name} | mesh={m.m_Name} verts={m.m_VertexCount} pos=({pos.X:F1},{pos.Y:F1},{pos.Z:F1}) scl=({scl.X:F2},{scl.Y:F2},{scl.Z:F2}) parent={parentName} combined={isComb}");
                }
            }
            else container++;

            if (t.m_Children != null)
                foreach (var c in t.m_Children)
                    if (c.TryGet<Transform>(out var ct)) Walk(ct);
        }

        foreach (var r in roots) Walk(r);

        Console.WriteLine($"scene roots: {roots.Count}");
        Console.WriteLine($"prefab-name-match (instance): {prefabMatch}");
        Console.WriteLine($"direct-mesh (export GLB):     {directMesh}  (combined/static-baked: {combined})");
        Console.WriteLine($"container (no mesh):          {container}");
        Console.WriteLine($"distinct direct meshes:       {meshNameUse.Count}");
        Console.WriteLine("\nTop direct meshes by use:");
        foreach (var kv in meshNameUse.OrderByDescending(kv => kv.Value.count).Take(20))
            Console.WriteLine($"  {kv.Value.count,5}x verts={kv.Value.verts,8} {(kv.Value.combined ? "[COMBINED]" : "")} {kv.Key}");
        Console.WriteLine("\nSample direct-mesh node TRS:");
        foreach (var s in sampled) Console.WriteLine("  " + s);
    }

    static string Strip(string name)
    {
        if (name == null) return "";
        int p = name.IndexOf(" (");
        if (p > 0) name = name.Substring(0, p);
        return name;
    }
}
