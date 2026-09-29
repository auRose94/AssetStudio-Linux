// TestCLI/IbmOracle.cs
// Runs the REAL ConvertUnityBindPoseToGltf via reflection and compares its output against
// the known-good reference export, so bindpose maths can be checked without a full export.

using System;
using System.Linq;
using System.Reflection;
using AssetStudio;
using ASMesh = AssetStudio.Mesh;
using SN = System.Numerics;

class IbmOracle
{
    public static void Run(string bundle, string meshName, double[] expectedFlat)
    {
        var am = new AssetsManager();
        am.LoadFiles(bundle);
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(bundle));
        foreach (var s in new[] { "default.meshes_assets_all.bundle", "default.prefabs_assets_all.bundle" })
        {
            var p = System.IO.Path.Combine(dir, s);
            if (System.IO.File.Exists(p)) { try { am.LoadFiles(p); } catch { } }
        }

        ASMesh mesh = null;
        foreach (var f in am.assetsFileList)
        {
            if (mesh != null) break;
            foreach (var o in f.Objects)
                if (o is ASMesh mm && mm.m_Name == meshName) { mesh = mm; break; }
        }
        if (mesh?.m_BindPose == null || mesh.m_BindPose.Length == 0)
        {
            Console.WriteLine($"no bind poses for '{meshName}'");
            return;
        }

        var mi = typeof(GltfExporter).GetMethod("ConvertUnityBindPoseToGltf",
            BindingFlags.NonPublic | BindingFlags.Static);
        if (mi == null) { Console.WriteLine("method not found"); return; }

        var g = mi.Invoke(null, new object[] { mesh.m_BindPose[0] });
        var m = (SN.Matrix4x4)g;

        // glTF column-major: element (r,c) -> index c*4+r
        var flat = new double[16];
        for (int c = 0; c < 4; c++)
            for (int r = 0; r < 4; r++)
                flat[c * 4 + r] = m[r, c];

        Console.WriteLine("production ConvertUnityBindPoseToGltf -> glTF colmajor:");
        for (int r = 0; r < 4; r++)
            Console.WriteLine("  " + string.Join("  ",
                Enumerable.Range(0, 4).Select(c => flat[c * 4 + r].ToString("F5").PadLeft(10))));

        if (expectedFlat != null)
        {
            double maxd = 0;
            for (int i = 0; i < 16; i++) maxd = Math.Max(maxd, Math.Abs(flat[i] - expectedFlat[i]));
            Console.WriteLine($"\nmax abs diff vs reference: {maxd:E3}   " +
                              (maxd < 1e-4 ? "MATCH" : "MISMATCH"));
        }
    }
}
