using System;
using System.IO;
using System.Linq;
using AssetStudio;

class FindCrystal
{
    public static void Run(string bundlePath)
    {
        var am = new AssetsManager();
        am.LoadFiles(bundlePath);
        var dir = Path.GetDirectoryName(bundlePath);
        string[] sibs = {"default.meshes_assets_all.bundle","default.prefabs_assets_all.bundle"};
        foreach (var s in sibs) { var p = Path.Combine(dir, s); if (File.Exists(p)) { try { am.LoadFiles(p); } catch {} } }

        int shown = 0;
        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
        {
            if (o is GameObject go && (go.m_Name == "Crystal_2 (32)" || go.m_Name == "Crystal_2"))
            {
                shown++;
                if (shown > 6) break;
                Console.WriteLine($"\n=== {go.m_Name} (pathID={go.m_PathID}) ===");
                foreach (var cPtr in go.m_Components)
                {
                    if (cPtr.TryGet<Transform>(out var tr))
                    {
                        Console.WriteLine($"  pos=({tr.m_LocalPosition.X:F2},{tr.m_LocalPosition.Y:F2},{tr.m_LocalPosition.Z:F2}) scale=({tr.m_LocalScale.X:F2},{tr.m_LocalScale.Y:F2},{tr.m_LocalScale.Z:F2})");
                        if (tr.m_Father.TryGet<Transform>(out var parent))
                        {
                            var pgo = parent.m_GameObject.TryGet<GameObject>(out var pgo2) ? pgo2.m_Name : "?";
                            Console.WriteLine($"  parent: {pgo} (scale={parent.m_LocalScale.X:F2})");
                        }
                    }
                    if (cPtr.TryGet<MeshFilter>(out var mf))
                    {
                        if (mf.m_Mesh.TryGet<Mesh>(out var m))
                        {
                            float mnX = float.MaxValue, mxX = float.MinValue;
                            for (int i = 0; i < m.m_Vertices.Length; i += 3) { mnX = Math.Min(mnX, m.m_Vertices[i]); mxX = Math.Max(mxX, m.m_Vertices[i]); }
                            Console.WriteLine($"  mesh '{m.m_Name}' verts={m.m_VertexCount} X-range={mxX-mnX:F4}");
                        } else Console.WriteLine($"  mesh unresolved pathID={mf.m_Mesh.m_PathID}");
                    }
                }
            }
        }
    }
}
