// TestCLI/MeshFilterProbe.cs
// Load the exact TscnExport load set for a scene bundle, then trace how a named
// GO's MeshFilter m_Mesh PPtr resolves (file externals, manager tables, object lists).
using AssetStudio;
using System;
using System.IO;
using System.Linq;

class MeshFilterProbe
{
    public static void Run(string sceneBundle, string gameDir, string[] names)
    {
        var am = new AssetsManager();
        am.LoadFiles(sceneBundle);
        var cachedAm = s_bundleCache ?? null;
        var dir = Path.GetDirectoryName(Path.GetFullPath(sceneBundle));
        var search = new[] { dir, gameDir }.Where(d => !string.IsNullOrEmpty(d) && Directory.Exists(d)).ToArray();
        foreach (var s in new[] { "default.prefabs_assets_all.bundle", "default.meshes_assets_all.bundle",
                                  "default.materials_assets_all.bundle", "default.textures_assets_all.bundle",
                                  "mainmap_assets_all.bundle" })
            foreach (var d in search)
            {
                var p = Path.Combine(d, s);
                if (File.Exists(p))
                {
                    var m = new AssetsManager(); m.LoadFiles(p);
                    foreach (var f in m.assetsFileList)
                        if (!am.assetsFileList.Any(x => x.fileName == f.fileName)) am.assetsFileList.Add(f);
                    am.AdoptFiles(am.assetsFileList);
                    break;
                }
            }

        Console.WriteLine($"merged files: {am.assetsFileList.Count}");

        // Does the meshes bundle's object list actually CONTAIN the TerrainWrap meshes?
        var cab = am.assetsFileList.FirstOrDefault(x => x.fileName == "CAB-e3862aec2a6259299f03469e7f318065");
        if (cab != null)
        {
            int meshCount = cab.Objects.Count(x => x is AssetStudio.Mesh);
            Console.WriteLine($"meshes-bundle CAB {cab.fileName}: parsed total={cab.Objects.Count}, Mesh objects={meshCount}");

            // Re-run the parse for the unparsed objects and surface the real exception
            // (AssetsManager logs via Logger, which the CLI swallows).
            var parsedIds = cab.Objects.Select(x => x.m_PathID).ToHashSet();
            int shown = 0;
            foreach (var info in cab.m_Objects)
            {
                if (parsedIds.Contains(info.m_PathID)) continue;
                if (shown >= 12) break;
                shown++;
                try
                {
                    var or = new ObjectReader(cab.reader, cab, info);
                    var m = new AssetStudio.Mesh(or);
                    Console.WriteLine($"  re-parsed {info.m_PathID} (typeId {info.classID}): {m.m_Name} (worked now?!)");
                }
                catch (Exception e)
                {
                    Console.WriteLine($"  re-parse {info.m_PathID} (declared typeId {info.classID}) FAILED: {e.GetType().Name}: {e.Message}");
                    for (var x = e.InnerException; x != null; x = x.InnerException)
                        Console.WriteLine($"      inner: {x.GetType().Name}: {x.Message}");
                    if (shown <= 2)
                    {
                        foreach (var line in (e.StackTrace ?? "").Split('\n').Take(15))
                            Console.WriteLine($"      at {line.Trim()}");
                        Console.WriteLine($"      targetsite: {e.TargetSite?.DeclaringType?.Name}.{e.TargetSite?.Name}");
                    }
                }
            }
            Console.WriteLine($"  unparsed infos in bundle: {cab.m_Objects.Count - parsedIds.Count}");
        }

        var want = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);

        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
        {
            if (o is not MeshFilter mf) continue;
            if (!mf.m_GameObject.TryGet<GameObject>(out var go)) continue;
            if (!want.Contains(go.m_Name)) continue;
            var p = mf.m_Mesh;
            Console.WriteLine($"\nGO '{go.m_Name}' pid={go.m_PathID} file={f.fileName} pptr(fid={p.m_FileID}, pid={p.m_PathID})");
            var exts = f.m_Externals;
            if (p.m_FileID > 0 && p.m_FileID <= exts.Count)
            {
                var ext = exts[p.m_FileID - 1].pathName;
                Console.WriteLine($"  fid->{p.m_FileID} external: {ext}");
                var name = Path.GetFileNameWithoutExtension(ext.Replace(".sharedAssets", ""));
                var idx = am.assetsFileList.FindIndex(x => x.fileName == name);
                Console.WriteLine($"  target file loaded? {(idx >= 0 ? "YES " + am.assetsFileList[idx].fileName : "NO")}");
            }
            bool ok = p.TryGet<AssetStudio.Mesh>(out var mesh);
            Console.WriteLine($"  TryGet: {(ok && mesh != null ? mesh.m_Name + " verts " + mesh.m_VertexCount + " subs " + mesh.m_SubMeshes?.Length : "FAILED")}");
        }
        Console.WriteLine("done");
    }

    // Program.cs keeps its own cache; a local one avoids cross-uses.
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, AssetsManager> s_bundleCache =
        new(StringComparer.Ordinal);
}