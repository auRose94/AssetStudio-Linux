using System;
using System.IO;
using System.Linq;
using AssetStudio;

class DumpMaterial
{
    public static void Run(string dir, string[] goNames)
    {
        var am = new AssetsManager();
        string[] packs = { "default.prefabs_assets_all.bundle", "default.materials_assets_all.bundle", "default.textures_assets_all.bundle", "default.meshes_assets_all.bundle" };
        foreach (var s in packs)
        {
            var p = Path.Combine(dir, s);
            if (File.Exists(p)) { try { am.LoadFiles(p); } catch { } }
        }

        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
        {
            if (o is GameObject go && goNames.Any(n => go.m_Name.Contains(n)))
            {
                Console.WriteLine($"\n=== GameObject: {go.m_Name} (file={f.fileName}) ===");
                foreach (var cPtr in go.m_Components)
                {
                    if (cPtr.TryGet<MeshRenderer>(out var mr))
                        DumpMats("MeshRenderer", mr.m_Materials);
                    if (cPtr.TryGet<SkinnedMeshRenderer>(out var smr))
                        DumpMats("SkinnedMeshRenderer", smr.m_Materials);
                }
            }
        }
    }

    static void DumpMats(string label, PPtr<Material>[] mats)
    {
        if (mats == null) { Console.WriteLine($"  {label}: null mats"); return; }
        Console.WriteLine($"  {label}: {mats.Length} materials");
        foreach (var mp in mats)
        {
            Console.WriteLine($"    PPtr fileID={mp.m_FileID} pathID={mp.m_PathID}");
            if (!mp.TryGet<Material>(out var mat))
            {
                Console.WriteLine("      -> UNRESOLVED");
                continue;
            }
            Console.WriteLine($"      -> Material '{mat.m_Name}'");
            var texEnvs = mat.m_SavedProperties?.m_TexEnvs;
            if (texEnvs == null || texEnvs.Length == 0)
            {
                Console.WriteLine("         (no texEnvs)");
                continue;
            }
            foreach (var te in texEnvs)
            {
                Console.WriteLine($"         {te.Key}: PPtr fileID={te.Value.m_Texture.m_FileID} pathID={te.Value.m_Texture.m_PathID}");
                if (te.Value.m_Texture.TryGet<Texture2D>(out var t))
                    Console.WriteLine($"           -> Texture2D '{t.m_Name}' {t.m_Width}x{t.m_Height} fmt={t.m_TextureFormat}");
                else
                    Console.WriteLine("           -> UNRESOLVED");
            }
        }
    }
}
