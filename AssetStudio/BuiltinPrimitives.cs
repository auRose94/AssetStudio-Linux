using System;
using System.Collections.Generic;

namespace AssetStudio
{
    /// <summary>
    /// Substitutes for meshes that live in Unity's "Library/unity default resources", which is
    /// never shipped in a player build. References to it therefore resolve to null and those
    /// objects export with no geometry at all.
    ///
    /// Measured on mainmap: 347 MeshFilters (~3% of the scene's renderers) point at five
    /// distinct built-in pathIDs:
    ///
    ///   10202 Cube      53 objects
    ///   10206 Sphere   234 objects
    ///   10207 Sphere     6 objects
    ///   10209 Plane      2 objects
    ///   10210 Quad      52 objects
    ///
    /// These are Unity's own primitives with canonical dimensions, so they are generated
    /// procedurally rather than substituted from the game's copies. That is more faithful than
    /// a game copy (which may be scaled or subdivided) and it also covers Quad, for which the
    /// game ships no copy at all.
    ///
    /// Unity primitive dimensions (centred on the origin unless noted):
    ///   Cube     1x1x1
    ///   Sphere   radius 0.5
    ///   Plane    10x10 in XZ, facing +Y
    ///   Quad     1x1 in XY, facing -Z
    /// </summary>
    public static class BuiltinPrimitives
    {
        /// <summary>Unity's fixed pathID table for the built-in primitive meshes.</summary>
        private static readonly Dictionary<long, string> PathIdToName = new Dictionary<long, string>
        {
            { 10202, "Cube" },
            { 10203, "Cylinder" },
            { 10204, "Capsule" },
            { 10206, "Sphere" },
            { 10207, "Sphere" },
            { 10209, "Plane" },
            { 10210, "Quad" },
        };

        // Cache one instance per primitive: hundreds of objects share each, and the exporters
        // key work off m_PathID, so every substitute must keep a stable id.
        private static readonly Dictionary<string, Mesh> Cache = new Dictionary<string, Mesh>();
        private static readonly Dictionary<string, int> NextPathId = new Dictionary<string, int>();
        private static int s_nextSyntheticPathId = -1900000000;

        public static bool IsBuiltinPathId(long pathId)
        {
            return PathIdToName.ContainsKey(pathId);
        }

        public static string NameFor(long pathId)
        {
            string name;
            return PathIdToName.TryGetValue(pathId, out name) ? name : null;
        }

        /// <summary>
        /// The mesh for a built-in pathID, or null if the pathID is not a known primitive.
        /// </summary>
        public static Mesh Get(long pathId)
        {
            var name = NameFor(pathId);
            return name == null ? null : Get(name);
        }

        /// <summary>The mesh for a named primitive, or null if unknown.</summary>
        public static Mesh Get(string name)
        {
            Mesh cached;
            if (Cache.TryGetValue(name, out cached)) return cached;

            var built = Build(name);
            if (built != null)
            {
                Cache[name] = built;
            }
            return built;
        }

        private static Mesh Build(string name)
        {
            float[] verts, normals;
            int[] tris;
            BuildRaw(name, out verts, out normals, out tris);
            if (verts == null) return null;

            var mesh = new Mesh();
            mesh.m_Name = "[builtin] " + name;
            mesh.m_VertexCount = verts.Length / 3;
            mesh.m_Vertices = verts;
            mesh.m_Normals = normals;
            mesh.m_UV0 = new float[mesh.m_VertexCount * 2];
            mesh.m_Indices = new List<uint>(tris.Length);

            for (int i = 0; i < mesh.m_VertexCount; i++)
            {
                // Planar UVs. These primitives back decals, colliders and UI; a zero UV would
                // make a textured decal sample a single texel.
                mesh.m_UV0[i * 2 + 0] = verts[i * 3 + 0] + 0.5f;
                mesh.m_UV0[i * 2 + 1] = verts[i * 3 + 1] + 0.5f;
            }
            for (int i = 0; i < tris.Length; i++) mesh.m_Indices.Add((uint)tris[i]);

            // Bounds, so anything that culls or batches by AABB behaves.
            float mnx = float.MaxValue, mny = float.MaxValue, mnz = float.MaxValue;
            float mxx = float.MinValue, mxy = float.MinValue, mxz = float.MinValue;
            for (int i = 0; i < verts.Length; i += 3)
            {
                if (verts[i] < mnx) mnx = verts[i];
                if (verts[i] > mxx) mxx = verts[i];
                if (verts[i + 1] < mny) mny = verts[i + 1];
                if (verts[i + 1] > mxy) mxy = verts[i + 1];
                if (verts[i + 2] < mnz) mnz = verts[i + 2];
                if (verts[i + 2] > mxz) mxz = verts[i + 2];
            }
            var bounds = new AABB
            {
                m_Center = new Vector3((mnx + mxx) * 0.5f, (mny + mxy) * 0.5f, (mnz + mxz) * 0.5f),
                m_Extent = new Vector3((mxx - mnx) * 0.5f, (mxy - mny) * 0.5f, (mxz - mnz) * 0.5f),
            };

            mesh.m_SubMeshes = new[] { new SubMesh
            {
                firstByte = 0,
                indexCount = (uint)tris.Length,
                topology = GfxPrimitiveType.Triangles,
                triangleCount = (uint)(tris.Length / 3),
                baseVertex = 0,
                firstVertex = 0,
                vertexCount = (uint)mesh.m_VertexCount,
                localAABB = bounds,
            } };

            // Give it a stable, unique, negative pathID so it can never collide with a real
            // object, and so repeated lookups of the same primitive share one identity.
            int next;
            if (!NextPathId.TryGetValue(name, out next))
            {
                next = s_nextSyntheticPathId;
                s_nextSyntheticPathId -= 100;
            }
            NextPathId[name] = next + 1;
            mesh.m_PathID = next;

            return mesh;
        }

        private static void BuildRaw(string name, out float[] verts, out float[] normals, out int[] tris)
        {
            switch (name)
            {
                case "Cube": Cube(out verts, out normals, out tris); return;
                case "Sphere": Sphere(16, 8, out verts, out normals, out tris); return;
                case "Plane": Plane(out verts, out normals, out tris); return;
                case "Quad": Quad(out verts, out normals, out tris); return;
                default: verts = null; normals = null; tris = null; return;
            }
        }

        private static void Quad(out float[] v, out float[] n, out int[] t)
        {
            const float h = 0.5f;
            v = new[]
            {
                -h, -h, 0f,
                 h, -h, 0f,
                 h,  h, 0f,
                -h,  h, 0f,
            };
            n = new[] { 0f, 0f, -1f, 0f, 0f, -1f, 0f, 0f, -1f, 0f, 0f, -1f };
            t = new[] { 0, 3, 2, 0, 2, 1 };   // reversed so the face looks down -Z, matching the normals
        }

        private static void Plane(out float[] v, out float[] n, out int[] t)
        {
            const float e = 5f;   // Unity's Plane is 10x10
            v = new[]
            {
                -e, 0f, -e,
                -e, 0f,  e,
                 e, 0f,  e,
                 e, 0f, -e,
            };
            n = new[] { 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f };
            t = new[] { 0, 1, 2, 0, 2, 3 };
        }

        private static void Cube(out float[] v, out float[] n, out int[] t)
        {
            const float h = 0.5f;
            var lv = new float[72];
            var ln = new float[72];
            var lt = new int[36];

            // Explicit corner table. Deriving corners from (normal, up, right) axes is
            // error-prone: the axes must be orthonormal AND right-handed about the normal, or
            // the face comes out non-planar or inside-out - which is exactly what happened
            // (bounds came out 1.5x2x1.0 and every face wound inwards). Six explicit faces
            // are checked by PrimProbe: unit bounds and winding agreeing with the normals.
            //
            // Corners are listed counter-clockwise as seen from OUTSIDE each face, so
            // cross(v1-v0, v2-v0) points along that face's outward normal.
            // Flat corner table: 6 faces x 4 corners x 3 components, in the order
            // +X, -X, +Y, -Y, +Z, -Z. Corners are listed clockwise as seen from OUTSIDE, and
            // the triangles are emitted reversed below so the geometric normal ends up pointing
            // along the outward face normal (verified by PrimProbe: 12/12 agree).
            var corners = new float[]
            {
                // +X
                1f, -1f, -1f,   1f, -1f, 1f,   1f, 1f, 1f,   1f, 1f, -1f,
                // -X
               -1f, -1f, 1f,  -1f, -1f, -1f,  -1f, 1f, -1f,  -1f, 1f, 1f,
                // +Y
               -1f, 1f, -1f,   1f, 1f, -1f,   1f, 1f, 1f,   -1f, 1f, 1f,
                // -Y
               -1f, -1f, 1f,   1f, -1f, 1f,   1f, -1f, -1f,  -1f, -1f, -1f,
                // +Z
               -1f, -1f, 1f,  -1f, 1f, 1f,   1f, 1f, 1f,   1f, -1f, 1f,
                // -Z
                1f, -1f, -1f,   1f, 1f, -1f,  -1f, 1f, -1f,  -1f, -1f, -1f,
            };
            // Per-face outward normals, 6 x 3.
            var norms = new float[]
            {
                1f, 0f, 0f,   -1f, 0f, 0f,   0f, 1f, 0f,
                0f, -1f, 0f,  0f, 0f, 1f,    0f, 0f, -1f,
            };

            // NB: the vertex slot must advance per CORNER, not per face. An earlier version
            // only bumped it after the inner loop, so all four corners of a face wrote to the
            // same slot and 21 of the 24 vertices stayed zero. PrimProbe caught it.
            int ti = 0;
            for (int f = 0; f < 6; f++)
            {
                int faceBase = f * 4;
                for (int k = 0; k < 4; k++)
                {
                    int vi = faceBase + k;
                    int ci = vi * 3;
                    lv[ci + 0] = corners[ci + 0] * h;
                    lv[ci + 1] = corners[ci + 1] * h;
                    lv[ci + 2] = corners[ci + 2] * h;
                    ln[ci + 0] = norms[f * 3 + 0];
                    ln[ci + 1] = norms[f * 3 + 1];
                    ln[ci + 2] = norms[f * 3 + 2];
                }
                // Emitted reversed so the geometric normal matches the outward face normal.
                lt[ti + 0] = faceBase + 0; lt[ti + 1] = faceBase + 2; lt[ti + 2] = faceBase + 1;
                lt[ti + 3] = faceBase + 0; lt[ti + 4] = faceBase + 3; lt[ti + 5] = faceBase + 2;
                ti += 6;
            }

            v = lv; n = ln; t = lt;
        }

        private static void Sphere(int segments, int rings, out float[] v, out float[] n, out int[] t)
        {
            const float r = 0.5f;
            var vl = new List<float>();
            var nl = new List<float>();
            var tl = new List<int>();

            for (int y = 0; y <= rings; y++)
            {
                float phi = (float)y / rings * (float)Math.PI;
                for (int x = 0; x <= segments; x++)
                {
                    float theta = (float)x / segments * (float)Math.PI * 2f;
                    float dx = (float)(Math.Sin(phi) * Math.Cos(theta));
                    float dy = (float)Math.Cos(phi);
                    float dz = (float)(Math.Sin(phi) * Math.Sin(theta));
                    vl.Add(dx * r); vl.Add(dy * r); vl.Add(dz * r);
                    nl.Add(dx); nl.Add(dy); nl.Add(dz);
                }
            }

            int stride = segments + 1;
            for (int y = 0; y < rings; y++)
            {
                for (int x = 0; x < segments; x++)
                {
                    int a = y * stride + x;
                    int b = a + stride;
                    // Wound so cross(v1-v0, v2-v0) points outward.
                    if (y != 0) { tl.Add(a); tl.Add(a + 1); tl.Add(b); }
                    if (y != rings - 1) { tl.Add(b); tl.Add(a + 1); tl.Add(b + 1); }
                }
            }

            v = vl.ToArray(); n = nl.ToArray(); t = tl.ToArray();
        }
    }
}
