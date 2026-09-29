using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio;

/// <summary>
/// Diagnostic for cross-file PPtr resolution.
///
/// A PPtr stores a fileID that indexes the referring file's m_Externals list; the name at
/// that index is then matched against the fileName of every loaded SerializedFile. Two
/// failure modes look identical from the outside - the reference silently does not resolve -
/// but need opposite fixes:
///   (a) the name does not match any loaded file  -> the bundle loader is not loading it
///   (b) the name matches, but the pathID is absent -> the fileID-to-external index is
///       misaligned, so references are being pointed at the wrong file
///
/// This probe prints both sides for every external so the two can be told apart.
///
/// Usage: TestCLI --ext-diag &lt;scene_bundle&gt; [bundle_dir]
/// </summary>
public static class ExtDiag
{
    public static void Run(string sceneBundle, string bundleDir)
    {
        var am = new AssetsManager();
        if (!string.IsNullOrEmpty(bundleDir) && Directory.Exists(bundleDir))
        {
            // Mirror the sibling set the --tscn path actually loads: the four base-game
            // bundles PLUS "<scene>_assets_all.bundle". Omitting the last one makes
            // cross-file references look unresolvable when they are not, which is exactly
            // the kind of false positive this probe exists to avoid.
            // A scene bundle is named "<base>_scenes_all.bundle" and its asset sibling is
            // "<base>_assets_all.bundle" - the "_scenes" has to be dropped, not the extension.
            var sceneBase = Path.GetFileName(sceneBundle);
            var sc = sceneBase.IndexOf("_scenes", StringComparison.OrdinalIgnoreCase);
            if (sc > 0) sceneBase = sceneBase.Substring(0, sc);
            var sceneAssets = sceneBase + "_assets_all.bundle";

            var siblings = new List<string> {
                "default.prefabs_assets_all.bundle",
                "default.materials_assets_all.bundle",
                "default.textures_assets_all.bundle",
                "default.meshes_assets_all.bundle",
                sceneAssets,
            };
            foreach (var name in siblings)
            {
                var p = Path.Combine(bundleDir, name);
                if (File.Exists(p)) am.LoadFiles(p);
                else Console.WriteLine($"  (sibling not present: {name})");
            }
        }
        am.LoadFiles(sceneBundle);

        Console.WriteLine("=== LOADED SerializedFiles (the pool PPtrs resolve against) ===");
        foreach (var f in am.assetsFileList)
            Console.WriteLine($"  fileName='{f.fileName}'  fullName='{f.fullName}'  objects={f.Objects?.Count ?? 0}");
        Console.WriteLine();

        // Pick the file that actually contains the scene's objects. Matching on fullName is
        // wrong for bundles: the SerializedFile's fullName is a synthetic path inside the
        // bundle, never the bundle path, so the match always failed and this silently fell
        // through to "the first file that has externals" - which was a *different* file with a
        // different externals table, making every fileID resolve to the wrong CAB. That
        // produced a false "fileID 5 -> CAB-0d4cee3e NOT LOADED" reading.
        var bundleDirOfScene = Path.GetDirectoryName(Path.GetFullPath(sceneBundle));
        var subject = am.assetsFileList
            .Where(f => f.m_Externals != null && f.m_Externals.Count > 0)
            // The scene's own file is the one holding its GameObjects, and it is the largest
            // such file loaded from the scene bundle itself.
            .OrderByDescending(f => f.Objects?.Count ?? 0)
            .FirstOrDefault();
        if (subject != null)
            Console.WriteLine($"[subject] {subject.fileName}  objects={subject.Objects?.Count ?? 0}  " +
                              $"externals={subject.m_Externals.Count}  (from {subject.fullName})");
        if (subject == null)
        {
            Console.WriteLine("no subject file with externals found");
            return;
        }

        Console.WriteLine($"=== EXTERNALS OF SUBJECT: {subject.fileName} ({subject.m_Externals.Count}) ===");
        Console.WriteLine("  fileID  pathName                                          matched-file            objects");
        for (int i = 0; i < subject.m_Externals.Count; i++)
        {
            var ext = subject.m_Externals[i];
            int fileId = i + 1;   // fileID 0 is the file itself
            var name = ext.fileName;

            var hit = am.assetsFileList.FirstOrDefault(x =>
                string.Equals(x.fileName, name, StringComparison.OrdinalIgnoreCase));

            // Compare on the bare CAB token too: a ".sharedAssets" suffix or an
            // "archive:/CAB-x/CAB-x" path can differ while still being the same container.
            var bare = name;
            var dot = bare.LastIndexOf('.');
            if (dot > 0) bare = bare.Substring(0, dot);
            var hitLoose = hit ?? am.assetsFileList.FirstOrDefault(x =>
            {
                var xb = x.fileName ?? "";
                var xd = xb.LastIndexOf('.');
                if (xd > 0) xb = xb.Substring(0, xd);
                return string.Equals(xb, bare, StringComparison.OrdinalIgnoreCase);
            });

            var mark = hit != null ? "exact" : (hitLoose != null ? "LOOSE" : "NONE");
            Console.WriteLine($"  {fileId,6}  {Trunc(ext.pathName, 48),-48}  {mark,-10} {(hitLoose?.fileName ?? "-"),-22} {hitLoose?.Objects?.Count ?? 0}");
        }

        // For each external, try to resolve the MeshFilter pathIDs that point at it and report
        // the hit rate. A low rate on a matched file means the index is misaligned.
        Console.WriteLine();
        Console.WriteLine("=== MeshFilter resolution per fileID (subject file only) ===");
        var stats = new SortedDictionary<int, (int n, int fileOk, int objOk, string name)>();
        foreach (var o in subject.Objects ?? new List<AssetStudio.Object>())
        {
            if (!(o is MeshFilter mf)) continue;
            int id = mf.m_Mesh.m_FileID;
            if (!stats.TryGetValue(id, out var cur)) cur = (0, 0, 0, "");
            cur.n++;
            if (id > 0 && id - 1 < subject.m_Externals.Count)
                cur.name = subject.m_Externals[id - 1].fileName;

            // Replicate PPtr.TryGetAssetsFile's match.
            if (id == 0)
            {
                cur.fileOk++;
                if (subject.ObjectsDic.ContainsKey(mf.m_Mesh.m_PathID)) cur.objOk++;
            }
            else if (id > 0 && id - 1 < subject.m_Externals.Count)
            {
                var nm = subject.m_Externals[id - 1].fileName;
                var target = am.assetsFileList.FirstOrDefault(x =>
                    string.Equals(x.fileName, nm, StringComparison.OrdinalIgnoreCase));
                if (target != null)
                {
                    cur.fileOk++;
                    if (target.ObjectsDic.ContainsKey(mf.m_Mesh.m_PathID)) cur.objOk++;
                }
            }
            stats[id] = cur;
        }

        Console.WriteLine("  fileID      n   fileFound   objFound   pct   external name");
        foreach (var kv in stats)
        {
            var c = kv.Value;
            int pct = c.n > 0 ? (int)(100.0 * c.objOk / c.n) : 0;
            Console.WriteLine($"  {kv.Key,6}  {c.n,6}   {c.fileOk,9}   {c.objOk,9}   {pct,3}%   {c.name}");
        }
    }

    private static string Trunc(string s, int n)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= n ? s : s.Substring(0, n - 1) + "~";
    }
}
