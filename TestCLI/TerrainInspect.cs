using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using AssetStudio;

class TerrainInspect
{
    /// <summary>
    /// Dump class ID stats for a bundle (debugging).
    /// </summary>
    public static void DumpClassIds(string bundlePath)
    {
        var am = new AssetsManager();
        am.LoadFiles(bundlePath);

        var classStats = new Dictionary<int, int>();
        foreach (var f in am.assetsFileList)
        {
            Console.WriteLine($"file: {f.fileName}");
            foreach (var o in f.Objects)
            {
                int cid = (int)o.type;
                classStats[cid] = classStats.GetValueOrDefault(cid, 0) + 1;
            }
        }
        Console.WriteLine();
        foreach (var kv in classStats.OrderByDescending(kv => kv.Value).Take(40))
        {
            Console.WriteLine($"  classID={kv.Key,4} count={kv.Value}");
        }
    }

    /// <summary>
    /// Inspect TerrainWrap_* GameObjects: their transforms and mesh bounds.
    /// </summary>
    public static void Run(string bundlePath)
    {
        var am = new AssetsManager();
        am.LoadFiles(bundlePath);

        var dir = Path.GetDirectoryName(bundlePath);
        string[] siblings = {
            "mainmap_assets_all.bundle",
            "default.meshes_assets_all.bundle",
            "default.prefabs_assets_all.bundle",
        };
        foreach (var s in siblings)
        {
            var p = Path.Combine(dir, s);
            if (File.Exists(p)) { try { am.LoadFiles(p); Console.WriteLine($"loaded: {s}"); } catch { } }
        }

        int shown = 0;
        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
        {
            if (o is GameObject go && go.m_Name.StartsWith("TerrainWrap_"))
            {
                shown++;
                if (shown > 5) break;
                Console.WriteLine($"\n=== {go.m_Name} (pathID={go.m_PathID}) ===");
                foreach (var cPtr in go.m_Components)
                {
                    if (cPtr.TryGet<Transform>(out var tr))
                    {
                        Console.WriteLine($"  Transform: pos=({tr.m_LocalPosition.X:F2},{tr.m_LocalPosition.Y:F2},{tr.m_LocalPosition.Z:F2}) scale=({tr.m_LocalScale.X:F2},{tr.m_LocalScale.Y:F2},{tr.m_LocalScale.Z:F2})");
                    }
                    if (cPtr.TryGet<MeshFilter>(out var mf))
                    {
                        if (mf.m_Mesh.TryGet<Mesh>(out var m))
                        {
                            float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
                            float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
                            for (int i = 0; i + 2 < m.m_Vertices.Length; i += 3)
                            {
                                minX = Math.Min(minX, m.m_Vertices[i]); maxX = Math.Max(maxX, m.m_Vertices[i]);
                                minY = Math.Min(minY, m.m_Vertices[i+1]); maxY = Math.Max(maxY, m.m_Vertices[i+1]);
                                minZ = Math.Min(minZ, m.m_Vertices[i+2]); maxZ = Math.Max(maxZ, m.m_Vertices[i+2]);
                            }
                            Console.WriteLine($"  Mesh '{m.m_Name}' verts={m.m_VertexCount} bounds=({minX:F1}..{maxX:F1}, {minY:F1}..{maxY:F1}, {minZ:F1}..{maxZ:F1})");
                        }
                        else
                        {
                            Console.WriteLine($"  MeshFilter -> mesh ref unresolved: pathID={mf.m_Mesh.m_PathID}");
                        }
                    }
                }
            }
        }
        Console.WriteLine($"\n{shown} TerrainWrap objects inspected");
    }
}
