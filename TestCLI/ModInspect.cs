using System;
using System.IO;
using System.Linq;
using AssetStudio;

class ModInspect
{
    public static void Run(string modBundlePath)
    {
        var am = new AssetsManager();
        am.LoadFiles(modBundlePath);
        foreach (var f in am.assetsFileList)
        {
            Console.WriteLine($"file: {f.fileName} ({f.Objects.Count} objects)");
            var classes = f.Objects.GroupBy(o => o.type).OrderByDescending(g => g.Count());
            foreach (var g in classes.Take(12))
                Console.WriteLine($"  {g.Key,-30} x{g.Count()}");
        }
        Console.WriteLine("\n=== SkinnedMeshRenderer + materials ===");
        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
            if (o is SkinnedMeshRenderer smr)
            {
                var go = smr.m_GameObject.TryGet<GameObject>(out var g) ? g.m_Name : "?";
                Console.WriteLine($"SMR on '{go}': mats={smr.m_Materials?.Length ?? 0}, mesh pathID={smr.m_Mesh.m_PathID}");
                foreach (var m in smr.m_Materials ?? Array.Empty<PPtr<Material>>())
                {
                    if (m.TryGet<Material>(out var mat))
                    {
                        var texCount = mat.m_SavedProperties?.m_TexEnvs?.Count(te => te.Value.m_Texture.m_PathID != 0) ?? 0;
                        Console.WriteLine($"  mat '{mat.m_Name}' texEnvs w/ real textures: {texCount}");
                    }
                    else
                    {
                        Console.WriteLine($"  mat UNRESOLVED (fileID={m.m_FileID} pathID={m.m_PathID})");
                    }
                }
                Console.WriteLine($"  bones: {smr.m_Bones?.Length ?? 0}");
            }
    }
}
