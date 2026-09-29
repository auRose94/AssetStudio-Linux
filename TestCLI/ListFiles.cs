using System;
using System.IO;
using AssetStudio;

class ListFiles
{
    public static void Run(string bundlePath)
    {
        var am = new AssetsManager();
        am.LoadFiles(bundlePath);
        var dir = Path.GetDirectoryName(bundlePath);
        string[] sibs = { "default.prefabs_assets_all.bundle", "default.meshes_assets_all.bundle" };
        foreach (var s in sibs) { var p = Path.Combine(dir, s); if (File.Exists(p)) { try { am.LoadFiles(p); Console.WriteLine($"loaded {s}"); } catch {} } }
        Console.WriteLine();
        foreach (var f in am.assetsFileList)
        {
            Console.WriteLine($"  fileName = '{f.fileName}'  objs={f.Objects.Count}");
        }
    }
}
