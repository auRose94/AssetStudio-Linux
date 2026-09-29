using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using AssetStudio;

class MapProbe
{
    public static void Run(string sceneBundlePath)
    {
        var am = new AssetsManager();
        am.LoadFiles(sceneBundlePath);

        // Resolve cross-bundle references for mesh/material names.
        var dir = Path.GetDirectoryName(sceneBundlePath);
        string[] siblingBundles = {
            "default.meshes_assets_all.bundle",
            "default.materials_assets_all.bundle",
            "default.textures_assets_all.bundle",
            "mainmap_assets_all.bundle",  // map-specific materials/textures
        };
        foreach (var s in siblingBundles)
        {
            var p = Path.Combine(dir, s);
            if (File.Exists(p)) { try { am.LoadFiles(p); Console.WriteLine($"loaded: {s}"); } catch { } }
        }

        var meshUseCount = new Dictionary<long, int>();   // mesh pathID -> # of MeshFilters referencing it
        var matUseCount = new Dictionary<long, int>();
        int uniqueObjects = 0, totalTransforms = 0;

        var meshPaths = new Dictionary<long, string>();

        foreach (var f in am.assetsFileList)
        {
            foreach (var o in f.Objects)
            {
                if (o is MeshFilter mf)
                {
                    var mp = mf.m_Mesh.m_PathID;
                    if (mp != 0)
                    {
                        meshUseCount[mp] = meshUseCount.GetValueOrDefault(mp, 0) + 1;
                        if (!meshPaths.ContainsKey(mp) && mf.m_Mesh.TryGet<Mesh>(out var mm))
                            meshPaths[mp] = mm.m_Name;
                    }
                }
                else if (o is MeshRenderer mr && mr.m_Materials != null)
                {
                    foreach (var mp2 in mr.m_Materials)
                    {
                        if (mp2.m_PathID != 0)
                            matUseCount[mp2.m_PathID] = matUseCount.GetValueOrDefault(mp2.m_PathID, 0) + 1;
                    }
                }
                else if (o is Transform) totalTransforms++;
                else if (o is GameObject) uniqueObjects++;
            }
        }

        int totalUses = meshUseCount.Values.Sum();
        int distinctMeshes = meshUseCount.Count;
        int singletons = meshUseCount.Values.Count(n => n == 1);
        int instanced2 = meshUseCount.Values.Count(n => n >= 2);
        int heavily = meshUseCount.Values.Count(n => n >= 10);

        Console.WriteLine($"GameObjects: {uniqueObjects}, Transforms: {totalTransforms}");
        Console.WriteLine($"Distinct meshes referenced: {distinctMeshes}");
        Console.WriteLine($"  used 1x (unique): {singletons}");
        Console.WriteLine($"  used 2+ (instancable): {instanced2}");
        Console.WriteLine($"  used 10+ (heavy instancing): {heavily}");
        Console.WriteLine($"  TOTAL uses: {totalUses} -> savings ratio {(double)totalUses / distinctMeshes:F1}x");

        Console.WriteLine("\nTop instanced meshes:");
        foreach (var kv in meshUseCount.OrderByDescending(kv => kv.Value).Take(15))
        {
            var name = meshPaths.TryGetValue(kv.Key, out var n) ? n : "?";
            var tag = name.StartsWith("Combined Mesh") ? "[static-batched]" : "";
            Console.WriteLine($"  {kv.Value,4}x {name} {tag}");
        }

        // Top instanced NON-combined meshes — these are the prefab-reuse opportunities.
        Console.WriteLine("\nTop NON-batched instanced meshes (prefab reuse candidates):");
        int shown = 0;
        foreach (var kv in meshUseCount.OrderByDescending(kv => kv.Value))
        {
            var name = meshPaths.TryGetValue(kv.Key, out var n) ? n : "?";
            if (name.StartsWith("Combined Mesh")) continue;
            if (name == "?") continue;
            Console.WriteLine($"  {kv.Value,4}x {name}");
            if (++shown >= 15) break;
        }

        Console.WriteLine($"\nDistinct materials: {matUseCount.Count}");
    }
}
