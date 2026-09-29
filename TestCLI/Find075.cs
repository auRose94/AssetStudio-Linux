using System;
using System.IO;
using System.Linq;
using AssetStudio;

class Find075
{
    public static void Run(string dir)
    {
        var am = new AssetsManager();
        string[] packs = { "default.prefabs_assets_all.bundle", "default.materials_assets_all.bundle", "default.textures_assets_all.bundle", "default.meshes_assets_all.bundle" };
        foreach (var s in packs)
        {
            var p = Path.Combine(dir, s);
            if (File.Exists(p)) { try { am.LoadFiles(p); Console.WriteLine($"loaded {s}"); } catch (Exception e) { Console.WriteLine($"skip {s}: {e.Message}"); } }
        }

        // find the 075-FLAM gameobject (case-insensitive)
        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
        {
            if (o is GameObject go && (go.m_Name.Contains("075") || go.m_Name.Contains("Barrel")))
            {
                Console.WriteLine($"GameObject: {go.m_Name} pathID={go.m_PathID} file={f.fileName}");
                Console.WriteLine($"  has {go.m_Components?.Length ?? 0} components");
                foreach (var cPtr in go.m_Components)
                {
                    if (cPtr.TryGet<Transform>(out var tr))
                    {
                        Console.WriteLine($"  Transform children={tr.m_Children?.Length ?? 0}");
                        if (tr.m_Children != null)
                            foreach (var ch in tr.m_Children)
                                if (ch.TryGet<Transform>(out var chT) && chT.m_GameObject.TryGet<GameObject>(out var chGo))
                                    Console.WriteLine($"    -> {chGo.m_Name}");
                    }
                    if (cPtr.TryGet<MeshRenderer>(out var mr))
                    {
                        Console.WriteLine($"  MeshRenderer mats count={mr.m_Materials?.Length ?? 0}");
                        foreach (var m in mr.m_Materials ?? Array.Empty<PPtr<Material>>())
                        {
                            Console.WriteLine($"    PPtr fileID={m.m_FileID} pathID={m.m_PathID}");
                            if (m.TryGet<Material>(out var matObj))
                                Console.WriteLine($"      -> {matObj.m_Name}");
                            else
                                Console.WriteLine($"      -> (unresolved)");
                        }
                    }
                    if (cPtr.TryGet<MeshFilter>(out var filter))
                    {
                        if (filter.m_Mesh.TryGet<Mesh>(out var m2))
                            Console.WriteLine($"  MeshFilter -> Mesh '{m2.m_Name}' pathID={m2.m_PathID}");
                        else
                            Console.WriteLine($"  MeshFilter -> mesh UNRESOLVED (fileID={filter.m_Mesh.m_FileID} pathID={filter.m_Mesh.m_PathID})");
                    }
                }
            }
        }
    }
}
