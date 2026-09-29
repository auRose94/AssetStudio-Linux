// TestCLI/BindPoseProbe.cs
//
// Isolate where a Unity inverse-bind matrix goes wrong: the raw bytes, or our conversion.
//
// AssetStudio parses Mesh.m_BindPose with a hardcoded field order (bundles carry no type
// tree), so a mis-sized earlier struct shifts every field after it. This prints what
// AssetStudio actually parsed for a given mesh and what ConvertUnityBindPoseToGltf derives
// from it, so the raw parse can be diffed against a trusted reader (UnityPy).
//
// Usage: TestCLI --bindpose <bundle> <meshName> [jointIndex]

using System;
using System.Linq;
using AssetStudio;
using ASMesh = AssetStudio.Mesh;
using SN = System.Numerics;

class BindPoseProbe
{
    public static void Run(string bundle, string meshName, int jointIndex)
    {
        var am = new AssetsManager();
        am.LoadFiles(bundle);
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(bundle));
        foreach (var s in new[]
        {
            "default.meshes_assets_all.bundle", "default.materials_assets_all.bundle",
            "default.prefabs_assets_all.bundle", "mainmap_assets_all.bundle",
        })
        {
            var p = System.IO.Path.Combine(dir, s);
            if (System.IO.File.Exists(p)) { try { am.LoadFiles(p); } catch { } }
        }

        ASMesh target = null;
        foreach (var f in am.assetsFileList)
        {
            if (target != null) break;
            foreach (var o in f.Objects)
            {
                if (o is not ASMesh meshObj) continue;
                if (meshObj.m_Name == null) continue;
                if (!meshObj.m_Name.Equals(meshName, StringComparison.OrdinalIgnoreCase)) continue;
                target = meshObj;
                break;
            }
        }

        if (target == null) { Console.WriteLine($"mesh '{meshName}' not found"); return; }

        Console.WriteLine($"=== mesh '{target.m_Name}' pathID={target.m_PathID} " +
                          $"vertices={target.m_VertexCount}");
        Console.WriteLine($"    m_BindPose == null : {target.m_BindPose == null}");
        Console.WriteLine($"    m_BindPose length  : {target.m_BindPose?.Length ?? 0}");
        Console.WriteLine($"    m_Skin == null     : {target.m_Skin == null}");
        Console.WriteLine($"    m_SubMeshes        : {target.m_SubMeshes?.Length ?? 0}");
        Console.WriteLine($"    blendShapes        : {target.m_Shapes?.shapes?.Length ?? 0}");

        var bp = target.m_BindPose;
        if (bp == null || bp.Length == 0) { Console.WriteLine("    -> no bind poses"); return; }
        if (jointIndex >= bp.Length) { Console.WriteLine($"    joint {jointIndex} out of range"); return; }

        // What AssetStudio parsed, in its own field names (M_rc = values[c*4+r]).
        var e = bp[jointIndex];
        Console.WriteLine($"    parsed M_rc (AssetStudio field names):");
        for (int r = 0; r < 4; r++)
            Console.WriteLine($"      [{r}] " + string.Join("  ",
                Enumerable.Range(0, 4).Select(c => e[r, c].ToString("G6").PadLeft(11))));

        // Sanity: a bind pose must be affine with unit basis.
        var basis = new[] { new[] { e[0, 0], e[0, 1], e[0, 2] },
                            new[] { e[1, 0], e[1, 1], e[1, 2] },
                            new[] { e[2, 0], e[2, 1], e[2, 2] } };
        Console.WriteLine("    basis column lengths: " + string.Join(", ",
            basis.Select(c => Math.Sqrt(c[0] * c[0] + c[1] * c[1] + c[2] * c[2]).ToString("G6"))));
        Console.WriteLine("    4th row (must be 0,0,0,1): " +
            $"{e[3, 0]:G6}, {e[3, 1]:G6}, {e[3, 2]:G6}, {e[3, 3]:G6}");
        Console.WriteLine("    translation col3  : " +
            $"{e[0, 3]:G6}, {e[1, 3]:G6}, {e[2, 3]:G6}");

        // Reproduce the C# -> glTF path exactly.
        var m = new SN.Matrix4x4(
            e[0, 0], e[0, 1], e[0, 2], e[0, 3],
            e[1, 0], e[1, 1], e[1, 2], e[1, 3],
            e[2, 0], e[2, 1], e[2, 2], e[2, 3],
            e[3, 0], e[3, 1], e[3, 2], e[3, 3]);
        var g = CoordinateConverter.ConvertTransform(m);

        // glTF stores column-major, so emit column-major.
        Console.WriteLine("    derived glTF IBM (column-major, what the .gltf should contain):");
        for (int c = 0; c < 4; c++)
            Console.WriteLine("      " + string.Join("  ",
                Enumerable.Range(0, 4).Select(r => g[r, c].ToString("F5").PadLeft(10))));
        Console.WriteLine("    -> translation m[12..14] = " +
            $"{g[0, 3]:F5}, {g[1, 3]:F5}, {g[2, 3]:F5}");
        Console.WriteLine("    -> m[3],m[7],m[11] = " +
            $"{g[3, 0]:G4}, {g[3, 1]:G4}, {g[3, 2]:G4}   m[15] = {g[3, 3]:G4}");
    }
}
