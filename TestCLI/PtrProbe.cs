// TestCLI/PtrProbe.cs - why do MeshCollider m_Mesh PPtrs (fileID=5) fail to resolve?
// The exporters merge sibling bundles by appending to AssetsManager.assetsFileList, but
// PPtr.TryGetAssetsFile resolves via assetsFile.assetsManager - which may be a DIFFERENT
// manager instance (the per-bundle cache) than the one we merged into.

using System;
using System.IO;
using System.Linq;
using AssetStudio;
using ASMesh = AssetStudio.Mesh;

class PtrProbe
{
    public static void Run(string sceneBundle, string dir)
    {
        var am = new AssetsManager();
        am.LoadFiles(sceneBundle);
        int sceneFiles = am.assetsFileList.Count;

        string[] siblings = {
            "default.prefabs_assets_all.bundle", "default.meshes_assets_all.bundle",
            "default.materials_assets_all.bundle", "default.textures_assets_all.bundle",
            "mainmap_assets_all.bundle",
        };
        foreach (var s in siblings)
        {
            var p = Path.Combine(dir, s);
            if (!File.Exists(p)) continue;
            var sib = new AssetsManager();
            sib.LoadFiles(p);
            foreach (var f in sib.assetsFileList)
                if (!am.assetsFileList.Any(x => x.fileName == f.fileName))
                    am.assetsFileList.Add(f);
        }

        Console.WriteLine($"merged asset files: {am.assetsFileList.Count}");
        var sceneFile = am.assetsFileList.Take(sceneFiles)
            .MaxBy(f => f.Objects.OfType<Transform>().Count());
        Console.WriteLine($"scene file: {sceneFile.fileName}");
        Console.WriteLine($"sceneFile.assetsManager is the same instance as am: " +
                          $"{ReferenceEquals(sceneFile.assetsManager, am)}");
        Console.WriteLine($"sceneFile.assetsManager.assetsFileList.Count: " +
                          $"{sceneFile.assetsManager?.assetsFileList?.Count.ToString() ?? "null"}");

        Console.WriteLine("\nexternals of the scene file (fileID -> name -> present in merged list?):");
        if (sceneFile.m_Externals != null)
            for (int i = 0; i < sceneFile.m_Externals.Count; i++)
            {
                var n = sceneFile.m_Externals[i].fileName;
                bool present = am.assetsFileList.Any(x => x.fileName.Equals(n, StringComparison.OrdinalIgnoreCase));
                Console.WriteLine($"  fileID {i + 1,3}: {(present ? "OK      " : "MISSING ")} {n}");
            }

        // Now test actual resolution.
        int colliders = 0, resolved = 0;
        foreach (var o in sceneFile.Objects)
        {
            if (o is not MeshCollider mc) continue;
            colliders++;
            if (mc.m_Mesh.TryGet<ASMesh>(out var m) && m != null && m.m_VertexCount > 0) resolved++;
        }
        Console.WriteLine($"\nMeshColliders in scene file: {colliders}, mesh resolves: {resolved}");

        // Second pass: mirror Program.cs exactly - one cached manager per bundle, files
        // merged by appending to a fresh list. If this resolves 0, the cache is the cause.
        var am2 = new AssetsManager();
        var cache = new System.Collections.Generic.Dictionary<string, AssetsManager>();
        var a0 = new AssetsManager(); a0.LoadFiles(sceneBundle); cache[sceneBundle] = a0;
        foreach (var f in a0.assetsFileList) am2.assetsFileList.Add(f);
        foreach (var s2 in siblings)
        {
            var p2 = Path.Combine(dir, s2);
            if (!File.Exists(p2)) continue;
            var mgr = new AssetsManager(); mgr.LoadFiles(p2); cache[p2] = mgr;
            foreach (var f in mgr.assetsFileList)
                if (!am2.assetsFileList.Any(x => x.fileName == f.fileName))
                    am2.assetsFileList.Add(f);
        }
        var sf2 = am2.assetsFileList.Take(sceneFiles)
            .MaxBy(f => f.Objects.OfType<Transform>().Count());
        Console.WriteLine($"\n--- second pass (cache-style) ---");
        Console.WriteLine($"merged files: {am2.assetsFileList.Count}, scene: {sf2.fileName}");
        Console.WriteLine($"sceneFile.assetsManager == am2 : {ReferenceEquals(sf2.assetsManager, am2)}");
        Console.WriteLine($"sceneFile.assetsManager list  : {sf2.assetsManager?.assetsFileList?.Count.ToString() ?? "null"}");
        int c2 = 0, r2 = 0;
        foreach (var o in sf2.Objects)
        {
            if (o is not MeshCollider mc2) continue;
            c2++;
            if (mc2.m_Mesh.TryGet<ASMesh>(out var mm2) && mm2 != null && mm2.m_VertexCount > 0) r2++;
        }
        Console.WriteLine($"MeshColliders: {c2}, resolves: {r2}");
        Console.WriteLine("fileID 5 external name present in am2? " +
            (sf2.m_Externals != null && sf2.m_Externals.Count >= 5
                ? am2.assetsFileList.Any(x => x.fileName.Equals(sf2.m_Externals[4].fileName, StringComparison.OrdinalIgnoreCase)).ToString()
                : "n/a"));
    }
}
