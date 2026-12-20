using System;
using System.IO;
using System.Linq;
using AssetStudio;

class ModInspect
{
    /// <param name="filter">
    /// Restrict the per-material texture dump to materials whose name starts with this. Empty
    /// prints nothing extra; the class histogram and material list are always printed.
    /// </param>
    public static void Run(string modBundlePath, string filter = "")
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

                        // The pointer AND what it resolves to.
                        //
                        // The question this settles: eight materials (Plate_daddy, Plate_mommy,
                        // Plate_master, ...) carry eight different name tags on screen, so they
                        // are eight distinct images, not one atlas - yet all sixteen exported
                        // collars reference image 5685618766. Three outcomes, three different
                        // fixes:
                        //
                        //   pointers identical                 -> the mod ships one shared plate
                        //     texture; the repeated name the user noticed fits, and no exporter
                        //     change is correct
                        //   pointers differ, texture names equal -> the textures ARE distinct and
                        //     share a NAME, so any name-keyed lookup collapses them
                        //   pointers differ, names differ        -> correctly named, so the
                        //     collapse is in the exporter's own resolution
                        //
                        // The path ID must be qualified by the owning file, because it is only
                        // unique within one asset file - which is also the bug the decoded-texture
                        // cache had.
                        if (!string.IsNullOrEmpty(filter) &&
                            (mat.m_Name == null || !mat.m_Name.StartsWith(filter, StringComparison.OrdinalIgnoreCase)))
                            continue;
                        var envs = mat.m_SavedProperties?.m_TexEnvs;
                        if (envs == null) continue;
                        foreach (var te in envs)
                        {
                            var tp = te.Value.m_Texture;
                            if (tp == null || tp.m_PathID == 0) continue;
                            if (tp.TryGet<Texture2D>(out var tex) && tex != null)
                                Console.WriteLine($"      {te.Key,-16} ptr fileID={tp.m_FileID} pathID={tp.m_PathID}" +
                                                  $" -> tex '{tex.m_Name}' in {tex.assetsFile?.fileName}" +
                                                  $" pathID={tex.m_PathID} {tex.m_Width}x{tex.m_Height}");
                            else
                                Console.WriteLine($"      {te.Key,-16} ptr fileID={tp.m_FileID} pathID={tp.m_PathID} -> UNRESOLVED");

                            // The UV tiling/offset, which is the ONLY thing left that could
                            // select a different tag: all 48 collars were measured to have
                            // byte-identical plate mesh UVs (-0.082, 0.000 .. 1.082, 0.462), so
                            // the per-role differentiator has to live here. GltfMaterialBuilder
                            // turns these into KHR_texture_transform.
                            var sc = te.Value.m_Scale;
                            var of = te.Value.m_Offset;
                            Console.WriteLine($"      {te.Key,-16} scale=({sc.X},{sc.Y}) offset=({of.X},{of.Y})");
                        }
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
