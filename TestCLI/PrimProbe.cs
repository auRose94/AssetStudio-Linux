using System;
using System.Linq;
using AssetStudio;

/// <summary>
/// Verifies the generated built-in primitives.
///
/// The winding check is the important one: for every triangle, does the geometric normal
/// (from the vertex order) agree with the stored vertex normals? glTF front faces are
/// counter-clockwise and shading uses the normals, so disagreement means a face is culled or
/// lit inside-out. The signed volume is a second, independent signal: a closed outward-wound
/// solid must report its true volume (unit cube 1.0, sphere 4/3*pi*0.5^3 = 0.5236).
///
/// This caught two real bugs during development: the sphere was wound inside-out (negative
/// volume) and the cube wrote all four corners of a face to the same vertex slot, leaving 21
/// of 24 vertices zero.
/// </summary>
public static class PrimProbe
{
    public static void Run()
    {
        foreach (var name in new[] { "Cube", "Sphere", "Plane", "Quad" })
        {
            var m = BuiltinPrimitives.Get(name);
            if (m == null) { Console.WriteLine($"{name}: NULL"); continue; }

            int vc = m.m_VertexCount;
            var mn = new float[3] { float.MaxValue, float.MaxValue, float.MaxValue };
            var mx = new float[3] { float.MinValue, float.MinValue, float.MinValue };
            for (int i = 0; i < vc; i++)
                for (int k = 0; k < 3; k++)
                {
                    var f = m.m_Vertices[i * 3 + k];
                    if (float.IsNaN(f) || float.IsInfinity(f)) Console.WriteLine($"  !! non-finite at v{i}");
                    if (f < mn[k]) mn[k] = f;
                    if (f > mx[k]) mx[k] = f;
                }

            int bad = m.m_Indices.Count(i => i >= (uint)vc);
            var sub = m.m_SubMeshes[0];

            double vol = 0;
            int agree = 0, disagree = 0;
            var t = m.m_Indices;
            for (int i = 0; i + 2 < t.Count; i += 3)
            {
                int a = (int)t[i], b = (int)t[i + 1], c = (int)t[i + 2];
                var va = V(m, a); var vb = V(m, b); var vc3 = V(m, c);
                vol += Dot(va, Cross(vb, vc3)) / 6.0;

                var geo = Cross(vb - va, vc3 - va);
                var stored = new System.Numerics.Vector3(
                    m.m_Normals[a * 3], m.m_Normals[a * 3 + 1], m.m_Normals[a * 3 + 2]);
                if (Dot(geo, stored) > 0) agree++; else disagree++;
            }

            Console.WriteLine($"{name,-7} verts={vc,4} tris={t.Count / 3,4} badIdx={bad}  " +
                              $"size=({mx[0]-mn[0]:F3},{mx[1]-mn[1]:F3},{mx[2]-mn[2]:F3})  " +
                              $"volume={vol,8:F4}  winding {agree}/{agree + disagree} agree" +
                              (disagree > 0 ? $"  <-- {disagree} DISAGREE" : ""));
        }

        var s1 = BuiltinPrimitives.Get("Sphere");
        var s2 = BuiltinPrimitives.Get("Sphere");
        Console.WriteLine($"\nSphere cached (same instance): {ReferenceEquals(s1, s2)}  pathID={s1.m_PathID}");
        var byId = BuiltinPrimitives.Get(10206L);
        Console.WriteLine($"Get(10206) -> {byId?.m_Name}  same as Get(\"Sphere\"): {ReferenceEquals(byId, s1)}");
        Console.WriteLine($"Get(99999) (unknown) -> {(BuiltinPrimitives.Get(99999L) == null ? "null" : "WRONG")}");
    }

    static System.Numerics.Vector3 V(Mesh m, int i) =>
        new System.Numerics.Vector3(m.m_Vertices[i * 3], m.m_Vertices[i * 3 + 1], m.m_Vertices[i * 3 + 2]);
    static System.Numerics.Vector3 Cross(System.Numerics.Vector3 a, System.Numerics.Vector3 b) =>
        System.Numerics.Vector3.Cross(a, b);
    static double Dot(System.Numerics.Vector3 a, System.Numerics.Vector3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
}
