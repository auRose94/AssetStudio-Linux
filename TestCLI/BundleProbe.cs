using System;
using System.IO;
using System.Linq;
using AssetStudio;

/// <summary>
/// Diagnostic: what does the bundle loader actually register for a bundle's resource (.resS)
/// nodes, and does that match the names Texture2D asks for?
///
/// Textures inside a Unity AssetBundle reference their payload with a virtual path of the form
/// "archive:/&lt;CAB&gt;/&lt;CAB&gt;.resS". Those .resS payloads live inside the bundle file itself -
/// this game install ships zero .resS files on disk - so the only way to resolve them is via the
/// readers the bundle loader registers. This probe prints both sides so a mismatch is visible
/// instead of surfacing later as "Can't find the resource file ...".
/// </summary>
public static class BundleProbe
{
    public static void Run(string bundlePath)
    {
        Console.WriteLine($"[bundle-probe] {bundlePath}");

        var am = new AssetsManager();
        am.LoadFiles(new[] { bundlePath });

        Console.WriteLine($"[bundle-probe] SerializedFiles loaded: {am.assetsFileList.Count}");
        foreach (var f in am.assetsFileList)
            Console.WriteLine($"    assetsFile name='{f.fileName}' objects={f.Objects?.Count ?? 0} " +
                              $"dataOffset={f.header?.m_DataOffset}");

        var rrField = typeof(AssetsManager).GetField("resourceFileReaders",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var readers = (System.Collections.Generic.Dictionary<string, System.IO.BinaryReader>)
                      rrField.GetValue(am);

        Console.WriteLine($"[bundle-probe] resourceFileReaders registered: {readers.Count}");
        foreach (var kv in readers)
            Console.WriteLine($"    reader key='{kv.Key}'");

        // Collect what textures actually ask for.
        var wanted = new System.Collections.Generic.SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        int totalTex = 0;
        int inlineTex = 0;
        foreach (var f in am.assetsFileList)
        {
            if (f.Objects == null) continue;
            foreach (var o in f.Objects)
            {
                if (!(o is Texture2D tex)) continue;
                totalTex++;
                var p = tex.m_StreamData?.path;
                if (string.IsNullOrEmpty(p)) { inlineTex++; continue; }
                wanted.Add(Path.GetFileName(p));
            }
        }

        Console.WriteLine($"[bundle-probe] Texture2D total={totalTex} inline(no path)={inlineTex}");
        Console.WriteLine($"[bundle-probe] distinct payload names requested: {wanted.Count}");

        int hit = 0;
        int miss = 0;
        foreach (var w in wanted)
        {
            if (readers.ContainsKey(w)) hit++;
            else { miss++; if (miss <= 5) Console.WriteLine($"    MISSING reader for '{w}'"); }
        }
        Console.WriteLine($"[bundle-probe] resolvable={hit} missing={miss}");

        var dir = Path.GetDirectoryName(Path.GetFullPath(bundlePath));
        foreach (var w in wanted.Take(3))
        {
            var onDisk = Directory.Exists(dir) &&
                         Directory.GetFiles(dir, w, SearchOption.AllDirectories).Length > 0;
            Console.WriteLine($"    '{w}' present beside the bundle on disk: {onDisk}");
        }
    }
}
