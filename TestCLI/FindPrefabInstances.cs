using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using AssetStudio;
using ASObject = AssetStudio.Object;

class FindPrefabInstances
{
    public static void Run(string bundlePath)
    {
        var am = new AssetsManager();
        am.LoadFiles(bundlePath);

        var dir = Path.GetDirectoryName(bundlePath);
        string[] sibs = {
            "default.prefabs_assets_all.bundle",
            "default.meshes_assets_all.bundle",
            "default.materials_assets_all.bundle",
        };
        foreach (var s in sibs)
        {
            var p = Path.Combine(dir, s);
            if (File.Exists(p)) { try { am.LoadFiles(p); } catch { } }
        }

        int gos = 0, prefabs = 0, withPrefabInstance = 0;
        var prefabMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
        {
            if (o is GameObject go)
            {
                gos++;
                // Look for an attached PrefabInstance via a companion component
                bool hasPI = false;
                foreach (var cPtr in go.m_Components)
                {
                    if (cPtr.TryGet<PrefabInstance>(out var pi))
                    {
                        hasPI = true;
                        if (pi.m_SourcePrefab.TryGet<ASObject>(out var src))
                        {
                            var nm = (src as NamedObject)?.m_Name ?? src.GetType().Name;
                            prefabMap[nm] = prefabMap.GetValueOrDefault(nm, 0) + 1;
                        }
                        break;
                    }
                }
                if (hasPI) withPrefabInstance++;
            }
            else if (o is PrefabInstance)
            {
                prefabs++;
            }
        }

        Console.WriteLine($"GameObjects: {gos}");
        Console.WriteLine($"PrefabInstance objects: {prefabs}");
        Console.WriteLine($"GameObjects w/ PrefabInstance: {withPrefabInstance}");
        Console.WriteLine();
        Console.WriteLine("Top source prefabs:");
        foreach (var kv in prefabMap.OrderByDescending(kv => kv.Value).Take(15))
        {
            Console.WriteLine($"  {kv.Value,4}x {kv.Key}");
        }
    }
}
