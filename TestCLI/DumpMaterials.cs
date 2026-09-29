using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio;

// DumpMaterials: print each MeshRenderer's material array with every material's texture
// pointers, so a texture mix-up can be attributed to the bundle or to the exporter.
//
// WHY: the exported GLBs show eight distinct collared models - Plate_daddy, Plate_mommy,
// Plate_master, Plate_mistress, Plate_owned, Plate_yoshua, Plate_pred - all resolving to ONE
// image (568561876651...). The pathID cache fix changed nothing, so the pointers themselves
// have to be read. Two very different causes need different fixes and this separates them:
//
//   (a) the bundle really points every Plate_* _MainTex at the same Texture2D  -> the mod
//       ships one shared plate texture and no exporter change is correct;
//   (b) the pointers differ but resolve to one texture  -> a PPtr resolution bug.
//
// For each material this prints the (m_FileID, m_PathID) of every texture slot AND the name
// of the object that pointer resolves to, plus the owning file, so a collapsed pair is visible
// as two identical names under two different pointers (or two different names under one).
class DumpMaterials
{
    public static void Run(string bundleDir, string[] nameFilters)
    {
        var am = new AssetsManager();
        if (Directory.Exists(bundleDir))
            foreach (var b in Directory.GetFiles(bundleDir, "*.bundle"))
                am.LoadFiles(b);
        else
            am.LoadFiles(bundleDir);
        am.AdoptFiles(am.assetsFileList);

        var filters = new HashSet<string>(nameFilters, StringComparer.OrdinalIgnoreCase);
        bool Match(string n) => filters.Count == 0 || (n != null && filters.Contains(n));

        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
        {
            if (o is not MeshRenderer mr) continue;
            if (!mr.m_GameObject.TryGet<GameObject>(out var go)) continue;
            if (!Match(go.m_Name)) continue;

            Console.WriteLine($"{go.m_Name}  (file={f.fileName} goPathID={go.m_PathID})");
            var mats = mr.m_Materials;
            if (mats == null || mats.Length == 0) { Console.WriteLine("    (no materials)"); continue; }
            for (int i = 0; i < mats.Length; i++)
            {
                var mp = mats[i];
                string where = $"[{i}] fileID={mp.m_FileID} pathID={mp.m_PathID}";
                if (!mp.TryGet<Material>(out var mat) || mat == null)
                {
                    Console.WriteLine($"    {where} -> UNRESOLVED");
                    continue;
                }
                var owner = mat.assetsFile?.fileName ?? "?";
                Console.WriteLine($"    {where} -> {mat.m_Name}  (material in {owner})");
                var te = mat.m_SavedProperties?.m_TexEnvs;
                if (te == null) { Console.WriteLine("        (no tex envs)"); continue; }
                foreach (var kv in te)
                {
                    var p = kv.Value.m_Texture;
                    string res;
                    if (p.TryGet<Texture2D>(out var tex) && tex != null)
                        res = $"{tex.m_Name}  ({tex.m_Width}x{tex.m_Height}, file={tex.assetsFile?.fileName}, pathID={tex.m_PathID})";
                    else
                        res = "UNRESOLVED";
                    Console.WriteLine($"        {kv.Key,-18} fileID={p.m_FileID} pathID={p.m_PathID} -> {res}");
                }
            }
        }
    }
}
