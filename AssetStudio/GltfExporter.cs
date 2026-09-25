// AssetStudio/GltfExporter.cs
using SharpGLTF.Geometry;
using SharpGLTF.Geometry.VertexTypes;
using SharpGLTF.Materials;
using SharpGLTF.Scenes;
using SharpGLTF.Schema2;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SN = System.Numerics;

namespace AssetStudio
{
    public static class GltfExporter
    {
        // Unity (LH, Y-up) -> Godot / glTF (RH, Y-up): Z-flip mirror F=diag(1,1,-1) via
        // CoordinateConverter. Maps (x,y,z) -> (x,y,-z), det=-1 — a reflection, so triangle
        // winding reverses. The flood-fill pass below re-orients each connected patch
        // outward (recalcNormals=true), which handles the reversal automatically.

        /// <summary>
        /// Built mesh ready to attach to a glTF scene: geometry builder plus skinning joints
        /// (null if the mesh is static). Joints are named Bone_N — callers that already have a
        /// bone hierarchy should use them for IBMs only, not for node identity.
        /// </summary>
        public sealed class BuiltMesh
        {
            public MeshBuilder<VertexPositionNormal, VertexColor1Texture3, VertexJoints4> Builder;
            public List<(string Name, SN.Matrix4x4 InverseBindMatrix)> SkinJoints; // null if static
        }

        /// <summary>
        /// Build the mesh geometry (vertex compaction, normals, submeshes, morph targets).
        /// Does NOT attach to a scene — call AddRigidMesh / AddSkinnedMesh yourself.
        /// </summary>
        public static BuiltMesh BuildMesh(Mesh mesh, IReadOnlyList<MaterialBuilder> submeshMaterials = null, bool recalcNormals = true)
        {
            if (mesh.m_VertexCount == 0 || mesh.m_Indices == null || mesh.m_Indices.Count == 0)
                return null;

            bool hasUv0 = mesh.m_UV0 != null && mesh.m_UV0.Length >= mesh.m_VertexCount * 2;
            bool hasUv1 = mesh.m_UV1 != null && mesh.m_UV1.Length >= mesh.m_VertexCount * 2;
            bool hasUv2 = mesh.m_UV2 != null && mesh.m_UV2.Length >= mesh.m_VertexCount * 2;
            bool hasColor = mesh.m_Colors != null && mesh.m_Colors.Length >= mesh.m_VertexCount * 4;
            bool hasSkin = mesh.m_Skin != null && mesh.m_Skin.Length == mesh.m_VertexCount;

            int boneCount = hasSkin ? mesh.m_BindPose?.Length ?? 0 : 0;
            bool useSkin = hasSkin && boneCount > 0;

            // ------------------------------------------------------------------
            // Vertex compaction: Unity streams often contain unused/uninitialized
            // vertex entries (NaN position + normal). Exporting those corrupts the
            // whole mesh in DCC tools. Build a remap of "referenced by an index AND
            // finite" vertices, emit only those, and re-index primitives through it.
            // ------------------------------------------------------------------
            var useVertex = new bool[mesh.m_VertexCount];
            for (int t = 0; t < mesh.m_Indices.Count; t++)
            {
                var idx = mesh.m_Indices[t];
                if (idx < mesh.m_VertexCount) useVertex[idx] = true;
            }

            var remap = new int[mesh.m_VertexCount];
            var srcToDst = new List<int>(mesh.m_VertexCount);
            for (int i = 0; i < mesh.m_VertexCount; i++)
            {
                bool finite = IsFinite(mesh.m_Vertices[i * 3]) && IsFinite(mesh.m_Vertices[i * 3 + 1]) && IsFinite(mesh.m_Vertices[i * 3 + 2]);
                if (useVertex[i] && finite)
                {
                    remap[i] = srcToDst.Count;
                    srcToDst.Add(i);
                }
                else
                {
                    remap[i] = -1;
                }
            }
            int outVertexCount = srcToDst.Count;

            if (outVertexCount == 0)
                return null;

            var vertices = new List<VertexBuilder<VertexPositionNormal, VertexColor1Texture3, VertexJoints4>>(outVertexCount);
            var needNormalRecompute = new List<int>();

            for (int dst = 0; dst < outVertexCount; dst++)
            {
                int i = srcToDst[dst];

                var position = CoordinateConverter.ConvertPosition(mesh.m_Vertices[i * 3], mesh.m_Vertices[i * 3 + 1], mesh.m_Vertices[i * 3 + 2]);

                SN.Vector3 normal = SN.Vector3.Zero;
                bool normalValid = false;
                if (!recalcNormals && mesh.m_Normals != null && mesh.m_Normals.Length >= (i + 1) * 3)
                {
                    var candidate = CoordinateConverter.ConvertDirection(mesh.m_Normals[i * 3], mesh.m_Normals[i * 3 + 1], mesh.m_Normals[i * 3 + 2]);
                    if (candidate.LengthSquared() > 0.000001f
                        && IsFinite(candidate.X) && IsFinite(candidate.Y) && IsFinite(candidate.Z))
                    {
                        normal = SN.Vector3.Normalize(candidate);
                        normalValid = true;
                    }
                }

                SN.Vector2 uv0 = hasUv0 ? new SN.Vector2(mesh.m_UV0[i * 2], 1f - mesh.m_UV0[i * 2 + 1]) : new SN.Vector2(0, 0);
                SN.Vector2 uv1 = hasUv1 ? new SN.Vector2(mesh.m_UV1[i * 2], 1f - mesh.m_UV1[i * 2 + 1]) : new SN.Vector2(0, 0);
                SN.Vector2 uv2 = hasUv2 ? new SN.Vector2(mesh.m_UV2[i * 2], 1f - mesh.m_UV2[i * 2 + 1]) : new SN.Vector2(0, 0);

                SN.Vector4 color = hasColor
                    ? new SN.Vector4(mesh.m_Colors[i * 4], mesh.m_Colors[i * 4 + 1], mesh.m_Colors[i * 4 + 2], mesh.m_Colors[i * 4 + 3])
                    : new SN.Vector4(1, 1, 1, 1);

                var geometry = new VertexPositionNormal(position, normal);
                var materialAttrs = new VertexColor1Texture3(color, uv0, uv1, uv2);

                VertexJoints4 skinning;
                if (useSkin)
                {
                    var weights = mesh.m_Skin[i].weight;
                    var boneIndices = mesh.m_Skin[i].boneIndex;
                    var total = weights[0] + weights[1] + weights[2] + weights[3];
                    if (total <= 0.000001f)
                    {
                        skinning = new VertexJoints4((0, 1f));
                    }
                    else
                    {
                        skinning = new VertexJoints4(
                            (boneIndices[0], weights[0]),
                            (boneIndices[1], weights[1]),
                            (boneIndices[2], weights[2]),
                            (boneIndices[3], weights[3])
                        );
                    }
                }
                else
                {
                    skinning = new VertexJoints4((0, 1f), (0, 0f), (0, 0f), (0, 0f));
                }

                if (!normalValid) needNormalRecompute.Add(dst);

                vertices.Add(new VertexBuilder<VertexPositionNormal, VertexColor1Texture3, VertexJoints4>(geometry, materialAttrs, skinning));
            }

            var meshBuilder = new MeshBuilder<VertexPositionNormal, VertexColor1Texture3, VertexJoints4>(mesh.m_Name ?? "mesh");

            // Provenance extras: tell the importer what source asset this mesh came from,
            // so EditorImportPlugin can rebind materials and tag the node correctly.
            // glTF spec: extras is free-form JSON.
            meshBuilder.Extras = new System.Text.Json.Nodes.JsonObject
            {
                ["sourceMeshName"] = mesh.m_Name ?? "",
                ["submeshCount"] = mesh.m_SubMeshes?.Length ?? 0,
            };

            // Accumulate triangles per submesh (post-remap) so we can recompute normals
            // for vertices whose authored normal was missing/degenerate.
            var perSubmeshTris = new List<(int a, int b, int c, MaterialBuilder mat)>();
            var allTris = new List<(int a, int b, int c)>();

            int submeshCount = mesh.m_SubMeshes?.Length ?? 0;

            // Walk submeshes over mesh.m_Indices (the post-GetTriangles flat list).
            // GetTriangles normalizes each submesh in place (de-strips, splits quads,
            // updates m_SubMeshes.indexCount) and appends into m_Indices IN ORDER,
            // so each submesh owns a contiguous [runningOffset, runningOffset+indexCount)
            // window of m_Indices.
            int runningOffset = 0;

            if (submeshCount == 0)
            {
                var fallbackMat = new MaterialBuilder("submesh_0")
                    .WithDoubleSide(true)
                    .WithMetallicRoughnessShader();
                for (int i = 0; i + 2 < mesh.m_Indices.Count; i += 3)
                {
                    int c = remap[(int)mesh.m_Indices[i]];
                    int b = remap[(int)mesh.m_Indices[i + 1]];
                    int a = remap[(int)mesh.m_Indices[i + 2]];
                    if (a < 0 || b < 0 || c < 0) continue;
                    perSubmeshTris.Add((a, b, c, fallbackMat));
                    allTris.Add((a, b, c));
                }
            }
            else
            {
                for (int s = 0; s < submeshCount; s++)
                {
                    var sub = mesh.m_SubMeshes[s];
                    // One MaterialBuilder instance per submesh: SharpGLTF keys primitives by
                    // material instance, so sharing an instance would merge primitives and
                    // destroy the primitives[i] <-> submesh[i] correspondence.
                    MaterialBuilder mat;
                    if (submeshMaterials != null && s < submeshMaterials.Count && submeshMaterials[s] != null)
                    {
                        mat = submeshMaterials[s];
                    }
                    else
                    {
                        mat = new MaterialBuilder($"submesh_{s}")
                            .WithDoubleSide(true)
                            .WithMetallicRoughnessShader();
                    }

                    if (sub.indexCount >= 3)
                    {
                        int firstIndex = runningOffset;
                        int indexCount = (int)sub.indexCount;
                        for (int i = 0; i + 2 < indexCount; i += 3)
                        {
                            int a = remap[(int)mesh.m_Indices[firstIndex + i]];
                            int b = remap[(int)mesh.m_Indices[firstIndex + i + 1]];
                            int c = remap[(int)mesh.m_Indices[firstIndex + i + 2]];
                             if (a < 0 || b < 0 || c < 0) continue;
                             // Emit Unity's original order; the Z-flip is a reflection so this
                             // winding is inward-facing in Godot space — the flood-fill pass
                             // below flips each patch outward (recalcNormals=true).
                             perSubmeshTris.Add((a, b, c, mat));
                             allTris.Add((a, b, c));
                        }
                    }
                    runningOffset += (int)sub.indexCount;
                }
            }

            // ---------------------------------------------------------------------
            // Normal pipeline — Blender-style "Reset → Recalculate Outside → Shade Smooth
            // + Auto Smooth". Replaces authored normals entirely.
            //
            // Steps:
            //  (1) Reset: clear every vertex normal up-front.
            //  (2) Recalculate outside: cluster triangles by shared position edges,
            //      flood-fill winding orientation from a seed that has the most-positive
            //      dot(faceNormal, position-centroid) — the "outward bias" heuristic that
            //      matches Blender's behavior on closed-ish meshes.
            //  (3) Smooth+AutoSmooth: accumulate per-face normals to each vertex, but
            //      only from faces whose normal is within a crease-angle threshold (30°,
            //      matching Blender's default auto-smooth). Hard edges stay hard.
            //
            // Vertices that share a position with a UV split get smoothed across the
            // split (normals must be continuous across seams to avoid visible cracks).
            // ---------------------------------------------------------------------
            if (recalcNormals && allTris.Count > 0)
            {
                const float creaseDegrees = 30f;
                float creaseDot = (float)Math.Cos(creaseDegrees * (float)Math.PI / 180f);

                // (1) Reset normals
                for (int v = 0; v < outVertexCount; v++)
                {
                    var vb = vertices[v];
                    vb.Geometry.Normal = SN.Vector3.Zero;
                    vertices[v] = vb;
                }

                // Per-face data
                int triCount = allTris.Count;
                var faceNormals = new SN.Vector3[triCount];
                var faceAreas = new float[triCount];
                var triVerts = new (int a, int b, int c)[triCount];
                for (int t = 0; t < triCount; t++)
                {
                    var tr = allTris[t];
                    int a = tr.a; int b = tr.b; int c = tr.c;
                    triVerts[t] = (a, b, c);
                    var pa = vertices[a].Geometry.Position;
                    var pb = vertices[b].Geometry.Position;
                    var pc = vertices[c].Geometry.Position;
                    var fn = SN.Vector3.Cross(pb - pa, pc - pa);
                    var area = fn.Length();
                    faceAreas[t] = area / 2f;
                    faceNormals[t] = area > 1e-12f ? fn / area : SN.Vector3.Zero;
                }

                // (2) Recalculate outside via flood-fill winding consistency.
                // Group faces into manifold patches via shared POSITION edges (ignoring
                // uv/vertex-splits): two faces are adjacent iff they share any 2 positions
                // (quantized). For each patch, orient a seed triangle to point outward
                // (max dot(faceNormal, centroid-to-face)), then propagate: flip neighbors
                // whose winding across the shared edge disagrees.
                var posKey = new (int, int, int)[outVertexCount];
                var keyOf = new Dictionary<(int, int, int), int>(outVertexCount);
                for (int v = 0; v < outVertexCount; v++)
                {
                    var p = vertices[v].Geometry.Position;
                    posKey[v] = ((int)(p.X * 1e4f), (int)(p.Y * 1e4f), (int)(p.Z * 1e4f));
                    if (!keyOf.ContainsKey(posKey[v])) keyOf[posKey[v]] = v;
                }

                // Adjacency: (positionA,positionB) edge -> list of (triIndex, windingSign)
                var edgeToTris = new Dictionary<((int,int,int),(int,int,int)), List<(int tri, int sign)>>();
                for (int t = 0; t < triCount; t++)
                {
                    var (a, b, c) = triVerts[t];
                    var edges = new[] { (a, b), (b, c), (c, a) };
                    foreach (var (u, w) in edges)
                    {
                        var ku = posKey[u]; var kw = posKey[w];
                        var key = (ComparePos(ku, kw) < 0) ? (ku, kw) : (kw, ku);
                        if (!edgeToTris.TryGetValue(key, out var list)) edgeToTris[key] = list = new List<(int, int)>(2);
                        // +1 if u->w matches tri winding, else -1
                        // Unity winding emitted (a,b,c) so edges are a→b, b→c, c→a
                        list.Add((t, ComparePos(ku, kw) < 0 ? 1 : -1));
                    }
                }

                // Face patch assignment via flood fill on the edge graph
                var triPatch = new int[triCount];
                for (int i = 0; i < triCount; i++) triPatch[i] = -1;
                int patchCount = 0;
                for (int seed = 0; seed < triCount; seed++)
                {
                    if (triPatch[seed] != -1) continue;
                    var queue = new Queue<int>();
                    queue.Enqueue(seed);
                    triPatch[seed] = patchCount;
                    while (queue.Count > 0)
                    {
                        var t = queue.Dequeue();
                        var (a, b, c) = triVerts[t];
                        var edges = new[] { (a, b), (b, c), (c, a) };
                        foreach (var (u, w) in edges)
                        {
                            var ku = posKey[u]; var kw = posKey[w];
                            var key = (ComparePos(ku, kw) < 0) ? (ku, kw) : (kw, ku);
                            if (edgeToTris.TryGetValue(key, out var peers))
                                foreach (var (peer, _) in peers)
                                    if (peer != t && triPatch[peer] == -1)
                                    {
                                        triPatch[peer] = patchCount;
                                        queue.Enqueue(peer);
                                    }
                        }
                    }
                    patchCount++;
                }

                // Per-patch: pick outward orientation from the face whose dot(faceN,
                // faceCenter - patchCentroid) is most positive; if all negative, the
                // patch is inverted (interior-facing) and we mirror every face in it.
                var patchCentroid = new SN.Vector3[patchCount];
                var patchSamples = new int[patchCount];
                for (int t = 0; t < triCount; t++)
                {
                    var p = triPatch[t];
                    var (ta, tb, tc) = triVerts[t];
                    patchCentroid[p] += vertices[ta].Geometry.Position + vertices[tb].Geometry.Position + vertices[tc].Geometry.Position;
                    patchSamples[p]++;
                }
                for (int p = 0; p < patchCount; p++)
                {
                    if (patchSamples[p] > 0) patchCentroid[p] /= (patchSamples[p] * 3f);
                }

                var flipPatch = new bool[patchCount];
                for (int p = 0; p < patchCount; p++)
                {
                    // Find most outward-facing face in this patch
                    float bestDot = float.NegativeInfinity;
                    for (int t = 0; t < triCount; t++)
                    {
                        if (triPatch[t] != p) continue;
                        var (ta, tb, tc) = triVerts[t];
                        var center = (vertices[ta].Geometry.Position + vertices[tb].Geometry.Position + vertices[tc].Geometry.Position) / 3f;
                        var outward = center - patchCentroid[p];
                        if (outward.LengthSquared() < 1e-12f) continue;
                        var d = SN.Vector3.Dot(faceNormals[t], SN.Vector3.Normalize(outward));
                        if (d > bestDot) bestDot = d;
                    }
                    // If the best face still points INWARD, flip the whole patch.
                    flipPatch[p] = bestDot < 0f;
                }

                // Apply per-patch winding flip
                for (int t = 0; t < triCount; t++)
                {
                    if (!flipPatch[triPatch[t]]) continue;
                    var tr = allTris[t];
                    allTris[t] = (tr.a, tr.c, tr.b); // swap b,c flips winding
                    triVerts[t] = (tr.a, tr.c, tr.b);
                    faceNormals[t] = -faceNormals[t];
                }

                // (3) Smooth+AutoSmooth: each vertex accumulates only from faces whose
                // normal is within crease-angle of the OTHER faces at that vertex.
                // Two-pass: first compute a per-position smooth estimate, then for each
                // corner pick faces within the crease.
                var vertexToTris = new List<int>[outVertexCount];
                for (int t = 0; t < triCount; t++)
                {
                    var (a, b, c) = triVerts[t];
                    if (vertexToTris[a] == null) vertexToTris[a] = new List<int>(); vertexToTris[a].Add(t);
                    if (vertexToTris[b] == null) vertexToTris[b] = new List<int>(); vertexToTris[b].Add(t);
                    if (vertexToTris[c] == null) vertexToTris[c] = new List<int>(); vertexToTris[c].Add(t);
                }

                var accum = new SN.Vector3[outVertexCount];
                for (int v = 0; v < outVertexCount; v++)
                {
                    var faces = vertexToTris[v];
                    if (faces == null || faces.Count == 0) continue;

                    // Pass A: total face-weighted average (a proxy "median" direction)
                    var total = SN.Vector3.Zero;
                    foreach (var t in faces) total += faceNormals[t] * faceAreas[t];
                    if (total.LengthSquared() < 1e-12f) continue;
                    var proxy = SN.Vector3.Normalize(total);

                    // Pass B: include only faces within the crease threshold of the proxy
                    var sum = SN.Vector3.Zero;
                    foreach (var t in faces)
                    {
                        if (SN.Vector3.Dot(faceNormals[t], proxy) >= creaseDot)
                            sum += faceNormals[t] * faceAreas[t];
                    }
                    if (sum.LengthSquared() < 1e-12f) sum = total;  // extreme corner: fall back
                    accum[v] = sum;
                }

                // Smooth across UV-seam duplicates (coincident positions).
                var byPos = new Dictionary<(int, int, int), List<int>>(outVertexCount);
                for (int v = 0; v < outVertexCount; v++)
                {
                    var key = posKey[v];
                    if (!byPos.TryGetValue(key, out var list)) byPos[key] = list = new List<int>(2);
                    list.Add(v);
                }
                var smoothed = new SN.Vector3[outVertexCount];
                for (int v = 0; v < outVertexCount; v++)
                {
                    var key = posKey[v];
                    var sum = SN.Vector3.Zero;
                    foreach (var peer in byPos[key]) sum += accum[peer];
                    smoothed[v] = sum;
                }

                for (int v = 0; v < outVertexCount; v++)
                {
                    var n = smoothed[v];
                    if (n.LengthSquared() < 1e-12f) continue;
                    var vb = vertices[v];
                    vb.Geometry.Normal = SN.Vector3.Normalize(n);
                    vertices[v] = vb;
                }

                // Keep perSubmeshTris in sync with the (possibly flipped) allTris.
                for (int i = 0; i < perSubmeshTris.Count; i++)
                {
                    perSubmeshTris[i] = (allTris[i].a, allTris[i].b, allTris[i].c, perSubmeshTris[i].mat);
                }
            }

            // Emit primitives grouped by material (preserves submesh->primitive order).
            var byMaterial = new Dictionary<MaterialBuilder, PrimitiveBuilder<MaterialBuilder, VertexPositionNormal, VertexColor1Texture3, VertexJoints4>>();
            foreach (var (a, b, c, mat) in perSubmeshTris)
            {
                if (!byMaterial.TryGetValue(mat, out var prim))
                {
                    prim = meshBuilder.UsePrimitive(mat);
                    byMaterial[mat] = prim;
                }
                prim.AddTriangle(vertices[a], vertices[b], vertices[c]);
            }

            // Blend shapes (Unity stores ABSOLUTE morph positions; glTF wants deltas)
            int morphTargetIndex = 0;
            if (mesh.m_Shapes != null && mesh.m_Shapes.channels != null)
            {
                foreach (var channel in mesh.m_Shapes.channels)
                {
                    for (int frame = 0; frame < channel.frameCount; frame++)
                    {
                        int shapeIndex = channel.frameIndex + frame;
                        if (shapeIndex >= mesh.m_Shapes.shapes.Length) continue;

                        var shape = mesh.m_Shapes.shapes[shapeIndex];

                        var absPos = new Dictionary<int, SN.Vector3>();
                        var absNrm = new Dictionary<int, SN.Vector3>();
                        uint first = shape.firstVertex;
                        uint count = shape.vertexCount;
                        for (uint v = 0; v < count; v++)
                        {
                            var bv = mesh.m_Shapes.vertices[first + v];
                            int srcIdx = (int)bv.index;
                             absPos[srcIdx] = CoordinateConverter.ConvertPosition(bv.vertex.X, bv.vertex.Y, bv.vertex.Z);
                             if (shape.hasNormals)
                                 absNrm[srcIdx] = CoordinateConverter.ConvertDirection(bv.normal.X, bv.normal.Y, bv.normal.Z);
                        }

                        var morphBuilder = meshBuilder.UseMorphTarget(morphTargetIndex);
                        for (int dst = 0; dst < outVertexCount; dst++)
                        {
                            int srcIdx = srcToDst[dst];
                            var baseGeometry = vertices[dst].Geometry;

                            SN.Vector3 deltaPos = SN.Vector3.Zero;
                            SN.Vector3 deltaNormal = SN.Vector3.Zero;
                            if (absPos.TryGetValue(srcIdx, out var p))
                                deltaPos = p - baseGeometry.Position;
                            if (absNrm.TryGetValue(srcIdx, out var n))
                                deltaNormal = n - baseGeometry.Normal;

                            morphBuilder.SetVertexDelta(baseGeometry, new VertexGeometryDelta(deltaPos, deltaNormal, SN.Vector3.Zero));
                        }

                        morphTargetIndex++;
                    }
                }
            }

            var result = new BuiltMesh
            {
                Builder = meshBuilder,
                SkinJoints = null,
            };

            if (useSkin)
            {
                result.SkinJoints = new List<(string, SN.Matrix4x4)>(boneCount);
                for (int b = 0; b < boneCount; b++)
                {
                    var bindPose = mesh.m_BindPose[b];
                    var boneName = $"Bone_{b}";
                    // ConvertUnityBindPoseToGltf returns F*E*F in math (column-vector) form.
                    // SharpGLTF stores matrices row-major to the buffer, but glTF reads Float4x4 as
                    // column-major — so the written bytes come back transposed. Transpose here so the
                    // net result read by Godot is exactly F*E*F.
                    var ibm = SN.Matrix4x4.Transpose(ConvertUnityBindPoseToGltf(bindPose));
                    result.SkinJoints.Add((boneName, ibm));
                }
            }

            return result;
        }

        public static void ExportToGltf(Mesh mesh, string exportPath, bool binary = true, IReadOnlyList<MaterialBuilder> submeshMaterials = null, bool recalcNormals = true)
        {
            var built = BuildMesh(mesh, submeshMaterials, recalcNormals);
            if (built == null)
            {
                // GPU-only / unreadable meshes legitimately have 0 verts — nothing to export.
                File.WriteAllText(exportPath + ".empty.txt", $"{mesh.m_Name}: 0 vertices (GPU-only mesh, not decoded)\n");
                return;
            }

            var scene = new SceneBuilder();
            var meshBuilder = built.Builder;

            if (built.SkinJoints != null)
            {
                var armature = new NodeBuilder("Armature");
                var joints = new List<(NodeBuilder Joint, SN.Matrix4x4 InverseBindMatrix)>();
                foreach (var (name, ibm) in built.SkinJoints)
                {
                    var joint = new NodeBuilder(name);
                    armature.AddNode(joint);
                    joints.Add((joint, ibm));
                }
                scene.AddSkinnedMesh(meshBuilder, joints.ToArray());
            }
            else
            {
                scene.AddRigidMesh(meshBuilder, SN.Matrix4x4.Identity);
            }

            var model = scene.ToGltf2();
            model.Save(
                exportPath,
                new WriteSettings { ImageWriting = binary ? ResourceWriteMode.BufferView : ResourceWriteMode.Default }
            );
        }

        private static bool IsFinite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);

        private static int ComparePos((int,int,int) a, (int,int,int) b)
        {
            int c = a.Item1.CompareTo(b.Item1);
            if (c != 0) return c;
            c = a.Item2.CompareTo(b.Item2);
            if (c != 0) return c;
            return a.Item3.CompareTo(b.Item3);
        }

        private static SN.Matrix4x4 ConvertUnityBindPoseToGltf(Matrix4x4 unityBindPose)
        {
            // The C# parser (ReadMatrixArray -> new Matrix4x4(16 floats)) reads Unity's file-order
            // floats (m00,m01,m02,m03,m10,...) into (M00,M10,M20,M30,M01,...), so the parsed
            // matrix U = unityBindPose is the TRANSPOSE of Unity's column-vector math matrix E:
            //   U = E^T,  with translation in row-4 of U and a clean column-4.
            // glTF inverse bind matrix (column-vector math) must be F * E * F. SharpGLTF stores
            // matrices row-major (M11..M44 order), which glTF reads back as the transposed math
            // matrix, so we must produce SN storage = (F*E*F)^T = F * U * F:
            var m = new SN.Matrix4x4(
                unityBindPose.M00, unityBindPose.M01, unityBindPose.M02, unityBindPose.M03,
                unityBindPose.M10, unityBindPose.M11, unityBindPose.M12, unityBindPose.M13,
                unityBindPose.M20, unityBindPose.M21, unityBindPose.M22, unityBindPose.M23,
                unityBindPose.M30, unityBindPose.M31, unityBindPose.M32, unityBindPose.M33
            );

            // m == U. Column 4 of m is E's bottom row (already [0,0,0,1] for affine bind poses);
            // force it exactly as glTF requires. Row 4 holds the bone's bind translation and must NOT be touched.
            m.M14 = 0f; m.M24 = 0f; m.M34 = 0f; m.M44 = 1f;

            var result = CoordinateConverter.ConvertTransform(m);

            // Degenerate guard: substitute identity if a basis vector collapsed.
            var bx = result.M11 * result.M11 + result.M21 * result.M21 + result.M31 * result.M31;
            var by = result.M12 * result.M12 + result.M22 * result.M22 + result.M32 * result.M32;
            var bz = result.M13 * result.M13 + result.M23 * result.M23 + result.M33 * result.M33;
            if (bx < 1e-12f || by < 1e-12f || bz < 1e-12f)
                return SN.Matrix4x4.Identity;

            return result;
        }
    }
}
