using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio;

class CheckCrystalTransforms
{
    public static void Run(string[] args)
    {
        string bundleDir = args.Length > 0 ? args[0] :
            "/mnt/matrix/Work/kodot-kare/KoboldKareWinExtract2022/Library/com.unity.addressables/aa/Windows/StandaloneWindows64";

        var am = new AssetsManager();
        var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Load scene bundle + related bundles
        string[] bundleNames = {
            "mainmap_scenes_all.bundle",
            "mainmap_assets_all.bundle",
            "default.prefabs_assets_all.bundle",
            "default.meshes_assets_all.bundle",
            "default.materials_assets_all.bundle",
            "default.textures_assets_all.bundle",
        };

        foreach (var name in bundleNames)
        {
            var p = Path.Combine(bundleDir, name);
            if (File.Exists(p) && loaded.Add(name))
            {
                try { am.LoadFiles(p); Console.WriteLine($"Loaded: {name}"); }
                catch (Exception e) { Console.WriteLine($"  skip {name}: {e.Message}"); }
            }
        }

        // Index all GameObjects and Transforms
        var goByPid = new Dictionary<long, GameObject>();
        var trByPid = new Dictionary<long, Transform>();

        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
        {
            if (o is GameObject go) goByPid[go.m_PathID] = go;
            else if (o is Transform t) trByPid[t.m_PathID] = t;
        }

        // Find all GameObjects named "CaveRegion" to identify the subtree
        var caveRegionTransforms = new List<Transform>();
        foreach (var go in goByPid.Values)
        {
            if (go.m_Name == "CaveRegion")
            {
                foreach (var cPtr in go.m_Components)
                {
                    if (cPtr.TryGet<Transform>(out var t))
                        caveRegionTransforms.Add(t);
                }
            }
        }

        Console.WriteLine($"\nFound {caveRegionTransforms.Count} CaveRegion transform(s)");

        // Collect all transform pathIDs under CaveRegion (recursive)
        var underCaveRegion = new HashSet<long>();
        void CollectDescendants(Transform t)
        {
            underCaveRegion.Add(t.m_PathID);
            // Scan all transforms for children of this one
            foreach (var child in trByPid.Values)
            {
                if (child.m_Father.m_PathID == t.m_PathID)
                    CollectDescendants(child);
            }
        }
        foreach (var crt in caveRegionTransforms)
            CollectDescendants(crt);

        Console.WriteLine($"Transforms under CaveRegion: {underCaveRegion.Count}");

        // Find all Crystal-named objects under CaveRegion
        var results = new List<(string name, string parentName, Transform tr)>();

        foreach (var tr in trByPid.Values)
        {
            if (!underCaveRegion.Contains(tr.m_PathID)) continue;
            if (!goByPid.TryGetValue(tr.m_GameObject.m_PathID, out var go)) continue;
            if (!go.m_Name.Contains("Crystal")) continue;

            string parentName = "?";
            if (tr.m_Father.m_PathID != 0 && goByPid.TryGetValue(trByPid[tr.m_Father.m_PathID].m_GameObject.m_PathID, out var pgo))
                parentName = pgo.m_Name;

            results.Add((go.m_Name, parentName, tr));
        }

        Console.WriteLine($"\nCrystal objects under CaveRegion: {results.Count}");
        Console.WriteLine(new string('=', 100));

        int shown = 0;
        foreach (var (name, parentName, tr) in results)
        {
            if (shown >= 20) break;
            shown++;

            var p = tr.m_LocalPosition;
            var r = tr.m_LocalRotation;
            var s = tr.m_LocalScale;

            // Compute lossyScale = parent.lossyScale * localScale (approximate)
            float lossyX = 1f, lossyY = 1f, lossyZ = 1f;
            if (tr.m_Father.m_PathID != 0 && trByPid.TryGetValue(tr.m_Father.m_PathID, out var parent))
            {
                var ps = parent.m_LocalScale;
                lossyX = ps.X * s.X;
                lossyY = ps.Y * s.Y;
                lossyZ = ps.Z * s.Z;
            }

            Console.WriteLine($"[{shown}] {name}  parent={parentName}");
            Console.WriteLine($"    localPosition = ({p.X:F6}, {p.Y:F6}, {p.Z:F6})");
            Console.WriteLine($"    localRotation = ({r.X:F6}, {r.Y:F6}, {r.Z:F6}, {r.W:F6})");
            Console.WriteLine($"    localScale    = ({s.X:F6}, {s.Y:F6}, {s.Z:F6})");
            Console.WriteLine($"    lossyScale ≈  ({lossyX:F6}, {lossyY:F6}, {lossyZ:F6})");
            Console.WriteLine();
        }

        if (results.Count > 20)
            Console.WriteLine($"... and {results.Count - 20} more Crystal objects");
    }
}
