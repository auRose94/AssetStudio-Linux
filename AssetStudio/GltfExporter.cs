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
        // CoordinateConverter. Maps (x,y,z) -> (x,y,-z), det=-1 — a reflection, so the
        // apparent triangle winding reverses. The emission sites below therefore write each
        // triangle REVERSED ((a, c, b); measured in README_EXPORT_FIXES 20.4). The
        // conditional normal pass below no longer exists to fix winding: it only runs where
        // Unity's own authored normals disagree with the (already reversed) emitted winding,
        // which measurement says is the small minority of meshes with genuinely broken
        // authored normals.

        /// <summary>
        /// Built mesh ready to attach to a glTF scene: geometry builder plus skinning joints
        /// (null if the mesh is static). Joints are named Bone_N — callers that already have a
        /// bone hierarchy should use them for IBMs only, not for node identity.
        /// </summary>
        public sealed class BuiltMesh
        {
            public MeshBuilder<VertexPositionNormalTangent, VertexColor1Texture3, VertexJoints4> Builder;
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
            // True while vertices are expected to carry Unity's authored tangent. Cleared for
            // meshes whose normals the pipeline below replaces, because Unity's tangent is
            // orthogonalised against the ORIGINAL normal and would then be skewed relative to
            // the exported one - which is itself a source of shading seams.
            bool useUnityTangents = !recalcNormals;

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

            var vertices = new List<VertexBuilder<VertexPositionNormalTangent, VertexColor1Texture3, VertexJoints4>>(outVertexCount);
            // Which vertices carry a real (Unity) tangent, as opposed to a placeholder. Only
            // placeholders may be replaced after the normal pipeline runs.
            var tangentFromUnity = new bool[outVertexCount];
            // Which vertices Unity gave a usable normal for. Zero-length and non-finite values
            // count as unusable and are the ones the repair pass has to fill in.
            var unityNormalUsable = new bool[outVertexCount];

            for (int dst = 0; dst < outVertexCount; dst++)
            {
                int i = srcToDst[dst];

                var position = CoordinateConverter.ConvertPosition(mesh.m_Vertices[i * 3], mesh.m_Vertices[i * 3 + 1], mesh.m_Vertices[i * 3 + 2]);

                // Unity's authored normal is read whether or not the recalculate pass will
                // run, because that pass is now conditional: it is skipped for meshes whose
                // authored normals already agree with the winding we emit, and those meshes
                // need the authored value kept in place to do so.
                SN.Vector3 normal = SN.Vector3.Zero;
                if (mesh.m_Normals != null && mesh.m_Normals.Length >= (i + 1) * 3)
                {
                    var candidate = CoordinateConverter.ConvertDirection(mesh.m_Normals[i * 3], mesh.m_Normals[i * 3 + 1], mesh.m_Normals[i * 3 + 2]);
                    if (candidate.LengthSquared() > 0.000001f
                        && IsFinite(candidate.X) && IsFinite(candidate.Y) && IsFinite(candidate.Z))
                    {
                        normal = SN.Vector3.Normalize(candidate);
                        unityNormalUsable[dst] = true;
                    }
                }

                SN.Vector2 uv0 = hasUv0 ? new SN.Vector2(mesh.m_UV0[i * 2], 1f - mesh.m_UV0[i * 2 + 1]) : new SN.Vector2(0, 0);
                SN.Vector2 uv1 = hasUv1 ? new SN.Vector2(mesh.m_UV1[i * 2], 1f - mesh.m_UV1[i * 2 + 1]) : new SN.Vector2(0, 0);
                SN.Vector2 uv2 = hasUv2 ? new SN.Vector2(mesh.m_UV2[i * 2], 1f - mesh.m_UV2[i * 2 + 1]) : new SN.Vector2(0, 0);

                SN.Vector4 color = hasColor
                    ? new SN.Vector4(mesh.m_Colors[i * 4], mesh.m_Colors[i * 4 + 1], mesh.m_Colors[i * 4 + 2], mesh.m_Colors[i * 4 + 3])
                    : new SN.Vector4(1, 1, 1, 1);

                // Tangent. Unity's tangent is orthogonal to Unity's NORMAL, so it is only
                // usable when that same normal is the one we export: the skinned path, and the
                // static meshes that keep their authored normals. Where the recalculate pass
                // replaces the normals it would be skewed, and is regenerated afterwards by
                // RecomputeTangents against the final normals and UV0.
                SN.Vector4 tangent = new SN.Vector4(1, 0, 0, 1);
                bool tangentWasFromUnity = false;
                if (mesh.m_Tangents != null && mesh.m_Tangents.Length >= (i + 1) * 4)
                {
                    var tc = CoordinateConverter.ConvertDirection(
                        mesh.m_Tangents[i * 4], mesh.m_Tangents[i * 4 + 1], mesh.m_Tangents[i * 4 + 2]);
                    if (tc.LengthSquared() > 1e-8f && IsFinite(tc.X) && IsFinite(tc.Y) && IsFinite(tc.Z))
                    {
                        tc = SN.Vector3.Normalize(tc);
                        // F is a reflection (det -1) and cross(Fa,Fb) = -F(a x b), so the
                        // binormal flips handedness and the sign component must be negated.
                        float tw = mesh.m_Tangents[i * 4 + 3] < 0f ? 1f : -1f;
                        tangent = new SN.Vector4(tc.X, tc.Y, tc.Z, tw);
                        tangentWasFromUnity = true;
                    }
                }
                if (!tangentWasFromUnity && normal.LengthSquared() > 1e-12f)
                {
                    // Placeholder for meshes with no UV0, where RecomputeTangents will not run.
                    // It must still be ORTHOGONAL to this vertex's normal: a fixed (1,0,0) is
                    // 45 degrees off for a normal like (0.707, 0.707, 0), which measured as
                    // |N.T| = 0.707 on CavePillar and skews the frame for any material that
                    // happens to sample a normal map.
                    var nn = SN.Vector3.Normalize(normal);
                    var seed = Math.Abs(nn.X) < 0.9f ? new SN.Vector3(1, 0, 0) : new SN.Vector3(0, 1, 0);
                    var tp = SN.Vector3.Cross(nn, seed);
                    if (tp.LengthSquared() > 1e-12f)
                        tp = SN.Vector3.Normalize(tp);
                    else
                        tp = new SN.Vector3(1, 0, 0);
                    tangent = new SN.Vector4(tp.X, tp.Y, tp.Z, 1f);
                }

                var geometry = new VertexPositionNormalTangent(position, normal, tangent);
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

                tangentFromUnity[dst] = tangentWasFromUnity;
                vertices.Add(new VertexBuilder<VertexPositionNormalTangent, VertexColor1Texture3, VertexJoints4>(geometry, materialAttrs, skinning));
            }

            var meshBuilder = new MeshBuilder<VertexPositionNormalTangent, VertexColor1Texture3, VertexJoints4>(mesh.m_Name ?? "mesh");

            // Provenance extras: tell the importer what source asset this mesh came from,
            // so EditorImportPlugin can rebind materials and tag the node correctly.
            // glTF spec: extras is free-form JSON.
            // sourceMeshFile + sourceMeshPathId identify the Unity mesh asset exactly. The
            // scene exporter uses them to decide which prefab a scene GameObject really came
            // from, instead of guessing by name: base names collide across asset types in this
            // game (OilBarrel.obj and OilBarrel.blend are different assets with the same base
            // name), and a name match silently picks the wrong one or drops the other.
            var meshFile = mesh.assetsFile != null ? System.IO.Path.GetFileName(mesh.assetsFile.fileName) : "";
            meshBuilder.Extras = new System.Text.Json.Nodes.JsonObject
            {
                ["sourceMeshName"] = mesh.m_Name ?? "",
                ["sourceMeshFile"] = meshFile,
                ["sourceMeshPathId"] = mesh.m_PathID,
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
                    // Emit REVERSED. See the winding note at the submesh loop below.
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
                             // Emit REVERSED (a, c, b).
                             //
                             // CoordinateConverter mirrors positions and normals by
                             // F = diag(1,1,-1) (det = -1). For a reflection,
                             // cross(Fu, Fv) = -F(u x v), so mirroring the positions ALONE
                             // reverses the apparent winding, and mirroring the normals alone
                             // does not: the two together invert their agreement. A triangle
                             // whose winding agreed with its normals in Unity therefore
                             // disagrees after conversion unless the index order is reversed
                             // as well.
                             //
                             // Measured (README_EXPORT_FIXES 20.4) when this reversal was
                             // first applied: skinned meshes went from 0.0% winding-vs-normal
                             // agreement / 27-of-27 negative signed volume (fully inside-out)
                             // to 100% / 0-of-18, and static meshes from 99.9% (the recalc
                             // pass silently compensating) to 100%. Skinned meshes run with
                             // recalcNormals: false, so the emission order is the ONLY thing
                             // that can fix them - do not emit forward here.
                             perSubmeshTris.Add((a, c, b, mat));
                             allTris.Add((a, c, b));
                        }
                    }
                    runningOffset += (int)sub.indexCount;
                }
            }

            // ---------------------------------------------------------------------
            // Do Unity's authored normals already agree with the winding we emit?
            //
            // The winding is emitted reversed, (a, c, b), because mirroring positions by
            // F = diag(1,1,-1) is a reflection and reverses apparent winding. So a correct
            // conversion should leave Unity's F-mirrored normals pointing the same way as the
            // geometric normal of the triangle we emit - and measurement says it does, for the
            // great majority of meshes:
            //
            //     construct  2249 meshes  median 100.00%  mean 99.55%  98.7% at >=99.5%  0.8% <50%
            //     novalis      64 meshes  median  99.82%  mean 86.02%  75.0% at >=85%   20.3% <50%
            //
            // Both maps are bimodal with nothing between 70% and 85%. The recalculate-outside
            // pass below was overriding those correct normals on 100% of meshes. The sharpest
            // case is worldspawn_7595: no zero-length normals in Unity, 100% agreement, and
            // the pass emits the exact NEGATION of Unity's normals (dot -1.0000).
            //
            // The minority that genuinely needs recalculating is real - prop_static_16511
            // agrees at 32% with a mean dot of +0.08, so Unity's own normals there are garbage
            // (373 of 1124 are zero-length) rather than inverted - and novalis has 20% of them.
            // So this is a per-mesh test, not a blanket policy: the pass runs only where the
            // authored normals do not corroborate the winding.
            float unityCornersTested = 0f, unityCornersAgreeing = 0f;
            if (recalcNormals && allTris.Count > 0)
            {
                foreach (var (ta, tb, tc) in allTris)
                {
                    var pa = vertices[ta].Geometry.Position;
                    var pb = vertices[tb].Geometry.Position;
                    var pc = vertices[tc].Geometry.Position;
                    var fn = SN.Vector3.Cross(pb - pa, pc - pa);
                    var len = fn.Length();
                    if (len <= 1e-12f) continue;
                    fn /= len;
                    // Counted per corner, so a vertex duplicated along a UV seam weighs once
                    // per duplicate - which is the right weight, since each duplicate has its
                    // own normal and each is independently either right or not.
                    foreach (var vi in new[] { ta, tb, tc })
                    {
                        if (!unityNormalUsable[vi]) continue;
                        unityCornersTested++;
                        if (SN.Vector3.Dot(fn, vertices[vi].Geometry.Normal) > 0f) unityCornersAgreeing++;
                    }
                }
            }
            float unityAgreement = unityCornersTested > 0f ? unityCornersAgreeing / unityCornersTested : 0f;
            // 0.80 sits inside the measured gap. The 8-corner floor stops a handful of
            // corners deciding the fate of a whole mesh.
            bool trustUnityNormals = !recalcNormals
                || (unityCornersTested >= 8f && unityAgreement >= 0.80f);
            if (recalcNormals)
            {
                System.Threading.Interlocked.Increment(ref LastNormalMeshesKeptUnity);
                if (!trustUnityNormals)
                    System.Threading.Interlocked.Increment(ref LastNormalMeshesRecalced);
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
            if (recalcNormals && !trustUnityNormals && allTris.Count > 0)
            {
                const float creaseDegrees = 30f;
                float creaseDot = (float)Math.Cos(creaseDegrees * (float)Math.PI / 180f);

                // (1) Reset normals, keeping a copy of the authored ones.
                //
                // The copy matters: a vertex that no surviving triangle touches accumulates no
                // face normal, and the smoothing pass below then leaves it at ZERO. A zero-length
                // NORMAL is invalid glTF and the importer then normalises garbage. Measured 263,726
                // such vertices across the prefab export before this fallback existed.
                //
                // Note this is all-ZERO on the static path. Unity's normal is only read when
                // recalcNormals is false (see the normalValid test above), so on a static mesh
                // the restore below can never fire and the recalculated value is always the one
                // exported. That is intentional - the recalculated normal is derived from the
                // already-mirrored positions and therefore agrees with them by construction -
                // but it means Unity's authored normals are unused for every static mesh, and
                // the resulting smoothing is the pass's own, not Unity's. Counted below rather
                // than left implicit.
                var authoredNormals = new SN.Vector3[outVertexCount];
                for (int v = 0; v < outVertexCount; v++)
                {
                    var vb = vertices[v];
                    authoredNormals[v] = vb.Geometry.Normal;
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
                // Each face's own sign per edge, in the same a→b, b→c, c→a order used to fill
                // edgeToTris. The propagation below compares a neighbour's sign against the
                // current face's sign for the SAME edge, so both sides have to be recorded.
                var triEdgeSigns = new sbyte[triCount * 3];
                for (int t = 0; t < triCount; t++)
                {
                    var (a, b, c) = triVerts[t];
                    var edges = new[] { (a, b), (b, c), (c, a) };
                    for (int e = 0; e < 3; e++)
                    {
                        var (u, w) = edges[e];
                        var ku = posKey[u]; var kw = posKey[w];
                        bool forward = ComparePos(ku, kw) < 0;
                        var key = forward ? (ku, kw) : (kw, ku);
                        if (!edgeToTris.TryGetValue(key, out var list)) edgeToTris[key] = list = new List<(int, int)>(2);
                        // +1 if u->w matches tri winding, else -1
                        // Unity winding emitted (a,b,c) so edges are a→b, b→c, c→a
                        list.Add((t, forward ? 1 : -1));
                        triEdgeSigns[t * 3 + e] = (sbyte)(forward ? 1 : -1);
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
                // The outward seed face per patch. The propagation below needs the seed's
                // INDEX, not only its score: it defines the frame every other face in the
                // patch is made consistent with.
                var seedFace = new int[patchCount];
                int undecidablePatches = 0, undecidableFaces = 0;
                for (int p = 0; p < patchCount; p++)
                {
                    // Find most outward-facing face in this patch
                    float bestDot = float.NegativeInfinity;
                    int best = -1;
                    for (int t = 0; t < triCount; t++)
                    {
                        if (triPatch[t] != p) continue;
                        var (ta, tb, tc) = triVerts[t];
                        var center = (vertices[ta].Geometry.Position + vertices[tb].Geometry.Position + vertices[tc].Geometry.Position) / 3f;
                        var outward = center - patchCentroid[p];
                        // Degenerate for a COPLANAR patch: faceCenter - patchCentroid is ~0 for
                        // every face, so no face can ever be scored and bestDot stays at
                        // -Infinity below.
                        if (outward.LengthSquared() < 1e-12f) continue;
                        var d = SN.Vector3.Dot(faceNormals[t], SN.Vector3.Normalize(outward));
                        if (d > bestDot) { bestDot = d; best = t; }
                    }
                    seedFace[p] = best;
                    if (best < 0)
                    {
                        // UNDECIDABLE. The heuristic has no evidence for this patch. It used to
                        // read as `bestDot < 0f`, which for -Infinity is TRUE, so the patch was
                        // mirrored on the strength of no measurement at all - and since normals
                        // are derived from the post-flip faces, the inverted result then looked
                        // perfectly self-consistent. Planar patches (terrain slabs, prop floors,
                        // walls, leaf cards) are all coplanar, so this hit exactly the
                        // static-batch geometry.
                        //
                        // Keep Unity's authored winding instead. It needs no repair, and doing
                        // nothing is strictly better than a blind mirror.
                        flipPatch[p] = false;
                        undecidablePatches++;
                        undecidableFaces += patchSamples[p];
                    }
                    else
                    {
                        // If the best face still points INWARD, flip the whole patch.
                        flipPatch[p] = bestDot < 0f;
                    }
                }
                if (undecidablePatches > 0)
                {
                    // Interlocked: the prefab and scene steps call BuildMesh concurrently.
                    System.Threading.Interlocked.Add(ref LastNormalUndecidablePatches, undecidablePatches);
                    System.Threading.Interlocked.Add(ref LastNormalUndecidableFaces, undecidableFaces);
                }

                // (2b) Propagate a consistent winding WITHIN each patch.
                //
                // edgeToTris records, per shared edge, whether a face traverses that edge in
                // the sorted (min,max) direction (+1) or against it (-1). Two faces sharing an
                // edge are consistently wound iff they traverse it in OPPOSITE directions, so
                // a neighbour whose sign EQUALS the current face's sign is inconsistent and
                // has to be flipped. Walking outward from the seed makes the whole patch agree.
                //
                // This is the step the header comment already promised. Without it the flood
                // fill only GROUPED faces and one per-patch boolean was applied to all of them,
                // so any face whose authored winding disagreed with its neighbours shipped
                // inside-out. Static-batch meshes are where that occurs: Unity's baked terrain
                // and prop meshes contain mixed winding, and a whole patch inherits the
                // majority orientation.
                var relFlip = new bool[triCount];
                var orientationKnown = new bool[triCount];
                int oriented = 0, orientedFlipped = 0;
                for (int p = 0; p < patchCount; p++)
                {
                    int seed = seedFace[p];
                    if (seed < 0) continue;
                    var queue = new Queue<int>();
                    queue.Enqueue(seed);
                    orientationKnown[seed] = true;
                    relFlip[seed] = false;   // the seed defines this patch's frame
                    while (queue.Count > 0)
                    {
                        var t = queue.Dequeue();
                        var (ta, tb, tc) = triVerts[t];
                        var edges = new[] { (ta, tb), (tb, tc), (tc, ta) };
                        for (int e = 0; e < 3; e++)
                        {
                            var (u, w) = edges[e];
                            var ku = posKey[u]; var kw = posKey[w];
                            var key = (ComparePos(ku, kw) < 0) ? (ku, kw) : (kw, ku);
                            if (!edgeToTris.TryGetValue(key, out var peers)) continue;
                            int mySign = triEdgeSigns[t * 3 + e];
                            foreach (var (peer, peerSign) in peers)
                            {
                                if (peer == t || orientationKnown[peer]) continue;
                                // Same direction across the shared edge => inconsistent.
                                bool need = relFlip[t] ^ (peerSign == mySign);
                                relFlip[peer] = need;
                                orientationKnown[peer] = true;
                                oriented++;
                                if (need) orientedFlipped++;
                                queue.Enqueue(peer);
                            }
                        }
                    }
                }

                // Apply: the patch's own outward decision XOR the within-patch propagation.
                for (int t = 0; t < triCount; t++)
                {
                    if (!(flipPatch[triPatch[t]] ^ relFlip[t])) continue;
                    var tr = allTris[t];
                    allTris[t] = (tr.a, tr.c, tr.b); // swap b,c flips winding
                    triVerts[t] = (tr.a, tr.c, tr.b);
                    faceNormals[t] = -faceNormals[t];
                }

                // Interlocked because the prefab and scene steps call BuildMesh concurrently.
                System.Threading.Interlocked.Add(ref LastNormalPropagationFaces, oriented);
                System.Threading.Interlocked.Add(ref LastNormalPropagationFlips, orientedFlipped);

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

                int restoredAuthored = 0;
                int recomputedHere = 0;
                for (int v = 0; v < outVertexCount; v++)
                {
                    var n = smoothed[v];
                    if (n.LengthSquared() >= 1e-12f)
                    {
                        var vb = vertices[v];
                        vb.Geometry.Normal = SN.Vector3.Normalize(n);
                        vertices[v] = vb;
                        recomputedHere++;
                        continue;
                    }
                    // No incident face. Prefer the authored normal: it is at least a real
                    // surface direction, which beats both a zero vector and an arbitrary axis.
                    var a = authoredNormals[v];
                    if (a.LengthSquared() >= 1e-12f)
                    {
                        var vb = vertices[v];
                        vb.Geometry.Normal = SN.Vector3.Normalize(a);
                        vertices[v] = vb;
                        restoredAuthored++;
                    }
                }
                LastTangentRunDegenerate += 0;
                // Interlocked because the prefab and scene steps call BuildMesh concurrently.
                System.Threading.Interlocked.Add(ref LastNormalRecomputedVerts, recomputedHere);
                System.Threading.Interlocked.Add(ref LastNormalRestoredAuthored, restoredAuthored);
                if (restoredAuthored > 0)
                    Console.WriteLine($"[normals] {restoredAuthored} vertex(es) had no incident face; " +
                                      $"restored the authored normal");

                // Keep perSubmeshTris in sync with the (possibly flipped) allTris.
                for (int i = 0; i < perSubmeshTris.Count; i++)
                {
                    perSubmeshTris[i] = (allTris[i].a, allTris[i].b, allTris[i].c, perSubmeshTris[i].mat);
                }
            }

            // Kept-Unity path: the authored normals stay, but Unity does leave some of them
            // blank - 373 of 1124 on prop_static_16511, for instance - and a zero-length NORMAL
            // is invalid glTF that the importer normalises into garbage. Repair those vertices
            // from the mesh's own faces.
            //
            // Deliberately a plain area-weighted accumulate with no patch, crease or outward
            // logic: this path exists precisely because the winding is already corroborated by
            // Unity's own normals, so there is nothing here to orient. A zero is still possible
            // for a vertex no surviving triangle touches, so the authored value - here, zero -
            // is the last resort, and the count is reported.
            int keptPathRepaired = 0, keptPathUnrepairable = 0;
            if (recalcNormals && trustUnityNormals && allTris.Count > 0)
            {
                var v2t = new List<int>[outVertexCount];
                for (int t = 0; t < allTris.Count; t++)
                {
                    var (a, b, c) = allTris[t];
                    if (v2t[a] == null) v2t[a] = new List<int>(); v2t[a].Add(t);
                    if (v2t[b] == null) v2t[b] = new List<int>(); v2t[b].Add(t);
                    if (v2t[c] == null) v2t[c] = new List<int>(); v2t[c].Add(t);
                }
                for (int v = 0; v < outVertexCount; v++)
                {
                    if (unityNormalUsable[v]) continue;
                    var faces = v2t[v];
                    if (faces == null) continue;
                    var sum = SN.Vector3.Zero;
                    foreach (var t in faces)
                    {
                        var (a, b, c) = allTris[t];
                        var pa = vertices[a].Geometry.Position;
                        var fn = SN.Vector3.Cross(vertices[b].Geometry.Position - pa,
                                                  vertices[c].Geometry.Position - pa);
                        var area2 = fn.Length();
                        if (area2 <= 1e-12f) continue;
                        sum += fn;   // |fn| is 2x the area, which is the weight we want
                    }
                    if (sum.LengthSquared() >= 1e-12f)
                    {
                        var vb = vertices[v];
                        vb.Geometry.Normal = SN.Vector3.Normalize(sum);
                        vertices[v] = vb;
                        keptPathRepaired++;
                    }
                    else
                    {
                        keptPathUnrepairable++;
                    }
                }
                System.Threading.Interlocked.Add(ref LastNormalKeptPathRepaired, keptPathRepaired);
                System.Threading.Interlocked.Add(ref LastNormalKeptPathUnrepairable, keptPathUnrepairable);
            }

            // Tangents for meshes whose normals were replaced above. Generating them from the
            // FINAL normals and UV0 is what keeps the TBN frame consistent; reusing Unity's
            // would leave a tangent orthogonal to a normal that is no longer there.
            //
            // A mesh that kept Unity's normals kept Unity's tangents too, so it is excluded
            // here just as the skinned path is.
            if (!useUnityTangents && !trustUnityNormals)
            {
                if (hasUv0 && allTris.Count > 0)
                    RecomputeTangents(vertices, allTris, outVertexCount);
                else
                    // No UV0, so there is no gradient to build a frame from - but the normal
                    // pipeline may still have replaced every normal, which would leave the
                    // placeholder tangent non-orthogonal to the normal actually exported.
                    // Measured: |N.T| reached 0.707 on CavePillar and 0.717 on Bush this way.
                    ReorthogonalizeTangents(vertices, tangentFromUnity);
            }

            // Emit primitives grouped by material (preserves submesh->primitive order).
            var byMaterial = new Dictionary<MaterialBuilder, PrimitiveBuilder<MaterialBuilder, VertexPositionNormalTangent, VertexColor1Texture3, VertexJoints4>>();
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
                    // ConvertUnityBindPoseToGltf already returns a matrix in SharpGLTF's storage
                    // convention: translation in the 4th ROW (M41/M42/M43), so M14/M24/M34 are 0
                    // and M44 is 1 - which is exactly what SharpGLTF's MatrixCheck.IdentityColumn4
                    // guard (and the glTF spec) requires. SharpGLTF writes SN storage linearly and
                    // glTF reads it column-major, so this already lands as F*E*F in glTF space.
                    //
                    // An extra Transpose() here (as previously written) moved the translation INTO
                    // M14/M24/M34, which made every IBM fail SharpGLTF's guard
                    // ("Invalid Matrix. Fail: IdentityColumn4") and made PrefabExporter substitute
                    // identity for every joint - i.e. every skinned mesh was bound with identity
                    // inverse-bind matrices.
                    var ibm = ConvertUnityBindPoseToGltf(bindPose);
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
                    // Validate for glTF IdentityColumn4 requirement (M14=M24=M34=0, M44=1)
                    if (!IsFiniteMatrix(ibm) || !IsValidIdentityColumn4(ibm))
                    {
                        Console.WriteLine($"[skinned] Invalid inverse bind matrix for '{name}', using identity");
                        joints.Add((new NodeBuilder(name), SN.Matrix4x4.Identity));
                    }
                    else
                    {
                        var joint = new NodeBuilder(name);
                        armature.AddNode(joint);
                        joints.Add((joint, ibm));
                    }
                }
                if (joints.Count > 0)
                {
                    scene.AddSkinnedMesh(meshBuilder, joints.ToArray());
                }
            }
            else
            {
                scene.AddRigidMesh(meshBuilder, SN.Matrix4x4.Identity);
            }

            var model = scene.ToGltf2();
            // Share images by content hash instead of embedding a copy in every model.
            //
            // This path writes the per-mesh map GLBs that TscnExporter references from a .tscn.
            // Maps reuse one material set across hundreds of objects, and BufferView mode copied
            // the full PNG into each file: measured 178 MB of the 257 MB base map export (69%)
            // was byte-identical embedded images, and a mod's 12-triangle prop GLB came out at
            // 9.7 MB purely because of it. SceneExporter and PrefabExporter already deduped;
            // this one did not, which is why only the map GLBs were bloated.
            var sharedImages = GltfImageDeduper.Externalize(model, exportPath);
            model.Save(
                exportPath,
                new WriteSettings
                {
                    ImageWriting = sharedImages
                        ? ResourceWriteMode.SatelliteFile
                        : binary ? ResourceWriteMode.BufferView : ResourceWriteMode.Default
                }
            );
        }

        /// <summary>
        /// Recompute a per-vertex tangent frame from the CURRENT normals and UV0.
        ///
        /// Accumulate each triangle's UV-space tangent/bitangent onto its three vertices, then
        /// Gram-Schmidt the result against the vertex normal and store the handedness in w, so
        /// that Godot's bitangent = cross(normal, tangent.xyz) * w reproduces the UV-space
        /// bitangent. Vertices are accumulated independently, which is what makes the frame
        /// agree across a UV island split: a vertex duplicated for a seam is shared by exactly
        /// the faces that reference it, and its tangent is the average over those.
        ///
        /// This is the standard per-vertex construction, not MikkTSpace. It is sufficient here
        /// because we are matching Unity's own tangent convention rather than re-authoring the
        /// mesh, and it only runs on the path where Unity's tangents could not be reused.
        /// </summary>
        public static int LastTangentRunTris = -1;
        public static int LastTangentRunVerts = -1;
        public static int LastTangentRunDegenerate = -1;

        /// <summary>
        /// Faces given an explicit orientation by the within-patch propagation, and how many
        /// of those the propagation actually flipped. Faces that already agreed with the seed
        /// count toward the first and not the second.
        ///
        /// Reported rather than logged per mesh: a map export runs BuildMesh thousands of
        /// times, and the point of the counter is that a substituted normal is visible in one
        /// total instead of being lost in a per-mesh line nobody reads.
        ///
        /// Accumulated with Interlocked.Add, never `+=`. The prefab and scene steps run
        /// concurrently and both reach BuildMesh, so a plain increment races and drops counts.
        /// </summary>
        public static int LastNormalPropagationFaces;
        public static int LastNormalPropagationFlips;

        /// <summary>
        /// Vertices whose exported normal came from the recalculate-outside pass rather than
        /// from Unity's authored value, and those that had to fall back to the authored value
        /// because no surviving face touched them.
        ///
        /// On the static path (recalcNormals: true) the count is EVERY vertex: the authored
        /// normal is only read when recalcNormals is false, so the restore path below can
        /// never fire there. See the note at the reset step.
        ///
        /// Accumulated with Interlocked.Add, never `+=`, for the same reason.
        /// </summary>
        public static int LastNormalRecomputedVerts;
        public static int LastNormalRestoredAuthored;

        /// <summary>
        /// Patches the outward-orientation heuristic could not score at all, and the faces
        /// they cover. A patch is undecidable when it is coplanar: faceCenter - patchCentroid is
        /// then ~0 for every face, so no face is a candidate and there is no evidence either way.
        ///
        /// These used to be MIRRORED anyway, because the test was `bestDot < 0f` against a
        /// bestDot that had never left -Infinity. Reporting them is the point: the resulting
        /// mesh was internally consistent (normals come from the post-flip faces) and therefore
        /// invisible to any winding-vs-normal check.
        ///
        /// Accumulated with Interlocked.Add, never `+=`, for the same reason.
        /// </summary>
        public static int LastNormalUndecidablePatches;
        public static int LastNormalUndecidableFaces;

        /// <summary>
        /// Meshes whose authored normals corroborated the emitted winding, and meshes that did
        /// not and were recalculated instead. The ratio is the whole argument for making the
        /// pass conditional: measured median agreement with the winding is 100.00% on construct
        /// and 99.82% on novalis, so the pass was previously overriding correct normals on
        /// essentially every mesh while inverting them outright on some (worldspawn_7595 came
        /// out as the exact negation of Unity's normals).
        /// </summary>
        public static int LastNormalMeshesKeptUnity;
        public static int LastNormalMeshesRecalced;

        /// <summary>
        /// Vertices whose zero-length authored normal was filled in from the mesh's own faces on
        /// the kept-Unity path, and vertices that had no incident face to fill from.
        /// </summary>
        public static int LastNormalKeptPathRepaired;
        public static int LastNormalKeptPathUnrepairable;

        private static void RecomputeTangents(
            List<VertexBuilder<VertexPositionNormalTangent, VertexColor1Texture3, VertexJoints4>> vertices,
            List<(int a, int b, int c)> tris, int vertexCount)
        {
            LastTangentRunTris = tris.Count;
            LastTangentRunVerts = vertexCount;
            var tan = new SN.Vector3[vertexCount];
            var bit = new SN.Vector3[vertexCount];

            foreach (var (ia, ib, ic) in tris)
            {
                var pa = vertices[ia].Geometry.Position;
                var pb = vertices[ib].Geometry.Position;
                var pc = vertices[ic].Geometry.Position;
                var uva = vertices[ia].Material.TexCoord0;
                var uvb = vertices[ib].Material.TexCoord0;
                var uvc = vertices[ic].Material.TexCoord0;

                var x1 = pb - pa;
                var x2 = pc - pa;
                float s1x = uvb.X - uva.X, s1y = uvb.Y - uva.Y;
                float s2x = uvc.X - uva.X, s2y = uvc.Y - uva.Y;

                float det = s1x * s2y - s2x * s1y;
                // A degenerate UV triangle carries no tangent information. Skipping it leaves
                // the fallback below, which is better than dividing by ~0.
                if (Math.Abs(det) < 1e-12f) continue;
                float r = 1f / det;

                var tdir = (x1 * s2y - x2 * s1y) * r;
                var bdir = (x2 * s1x - x1 * s2x) * r;
                tan[ia] += tdir; bit[ia] += bdir;
                tan[ib] += tdir; bit[ib] += bdir;
                tan[ic] += tdir; bit[ic] += bdir;
            }

            for (int v = 0; v < vertexCount; v++)
            {
                var vb = vertices[v];
                var n = vb.Geometry.Normal;
                var t = tan[v];

                if (n.LengthSquared() < 1e-12f)
                {
                    LastTangentRunDegenerate++;
                    vb.Geometry.Tangent = new SN.Vector4(1, 0, 0, 1);
                    vertices[v] = vb;
                    continue;
                }
                n = SN.Vector3.Normalize(n);

                if (t.LengthSquared() < 1e-16f)
                {
                    // No usable UV gradient: any perpendicular will do, it just has to be
                    // deterministic and orthogonal.
                    var seed = Math.Abs(n.X) < 0.9f ? new SN.Vector3(1, 0, 0) : new SN.Vector3(0, 1, 0);
                    t = SN.Vector3.Cross(n, seed);
                }

                // Gram-Schmidt against the normal.
                t = t - n * SN.Vector3.Dot(n, t);
                if (t.LengthSquared() < 1e-16f)
                {
                    var seed = Math.Abs(n.X) < 0.9f ? new SN.Vector3(1, 0, 0) : new SN.Vector3(0, 1, 0);
                    t = SN.Vector3.Cross(n, seed);
                }
                t = SN.Vector3.Normalize(t);

                float w = SN.Vector3.Dot(SN.Vector3.Cross(n, t), bit[v]) < 0f ? -1f : 1f;
                vb.Geometry.Tangent = new SN.Vector4(t.X, t.Y, t.Z, w);
                vertices[v] = vb;
            }
        }

        /// <summary>
        /// Re-derive the placeholder tangent for every vertex that did not carry a real one, so
        /// that it is orthogonal to the normal as it now stands. Used when there is no UV0 and
        /// therefore no gradient to build a frame from, but the normal pipeline has run.
        /// </summary>
        private static void ReorthogonalizeTangents(
            List<VertexBuilder<VertexPositionNormalTangent, VertexColor1Texture3, VertexJoints4>> vertices,
            bool[] fromUnity)
        {
            for (int v = 0; v < vertices.Count && v < fromUnity.Length; v++)
            {
                if (fromUnity[v]) continue;
                var vb = vertices[v];
                var n = vb.Geometry.Normal;
                if (n.LengthSquared() < 1e-12f) continue;
                n = SN.Vector3.Normalize(n);

                var t = new SN.Vector3(vb.Geometry.Tangent.X, vb.Geometry.Tangent.Y, vb.Geometry.Tangent.Z);
                t = t - n * SN.Vector3.Dot(n, t);
                if (t.LengthSquared() < 1e-12f)
                {
                    var seed = Math.Abs(n.X) < 0.9f ? new SN.Vector3(1, 0, 0) : new SN.Vector3(0, 1, 0);
                    t = SN.Vector3.Cross(n, seed);
                }
                t = SN.Vector3.Normalize(t);
                float w = vb.Geometry.Tangent.W < 0f ? -1f : 1f;
                vb.Geometry.Tangent = new SN.Vector4(t.X, t.Y, t.Z, w);
                vertices[v] = vb;
            }
        }

        private static bool IsFinite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);

        private static bool IsFiniteMatrix(SN.Matrix4x4 m)
        {
            // Check all 16 elements for finiteness (M11..M44 = row-major storage)
            if (!IsFinite(m.M11) || !IsFinite(m.M12) || !IsFinite(m.M13) || !IsFinite(m.M14)) return false;
            if (!IsFinite(m.M21) || !IsFinite(m.M22) || !IsFinite(m.M23) || !IsFinite(m.M24)) return false;
            if (!IsFinite(m.M31) || !IsFinite(m.M32) || !IsFinite(m.M33) || !IsFinite(m.M34)) return false;
            if (!IsFinite(m.M41) || !IsFinite(m.M42) || !IsFinite(m.M43) || !IsFinite(m.M44)) return false;
            return true;
        }

        private static bool IsValidIdentityColumn4(SN.Matrix4x4 m)
        {
            // glTF spec requires fourth column to be [0, 0, 0, 1]
            if (m.M14 != 0 || m.M24 != 0 || m.M34 != 0 || Math.Abs(m.M44 - 1) > 1e-5f)
                return false;
            return true;
        }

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
            // AssetStudio's Matrix4x4(float[]) assigns M_rc = values[c*4 + r], so the parsed
            // matrix U has Unity's bind translation in its ROW 3 (column 3 is zero). Copy the
            // fields straight across - the SN constructor is row-major, so arg order == field
            // order and this is a plain copy.
            var m = new SN.Matrix4x4(
                unityBindPose.M00, unityBindPose.M01, unityBindPose.M02, unityBindPose.M03,
                unityBindPose.M10, unityBindPose.M11, unityBindPose.M12, unityBindPose.M13,
                unityBindPose.M20, unityBindPose.M21, unityBindPose.M22, unityBindPose.M23,
                unityBindPose.M30, unityBindPose.M31, unityBindPose.M32, unityBindPose.M33
            );

            // U is AssetStudio's parse, whose ROW 3 already holds the bind translation
            // (verified on Body(Clone): basis lengths 1,1,1, [3][3]=1, translation in row 3).
            // F * U * F therefore lands the translation in m[12..14] with m[3]/m[7]/m[11] = 0
            // and m[15] = 1, i.e. exactly the glTF affine form. Verified equal to a known-good
            // reference export (Kobold_Body_Body_Clone_.gltf) to 4.1e-06, float32 rounding.
            //
            // Do NOT zero the 4th row here: that row carries the translation and zeroing it
            // strips the bone's bind offset (max error 0.916 on Hips, i.e. the full Y offset).

            var result = CoordinateConverter.ConvertTransform(m);

            // Degenerate guard: substitute identity if a basis vector collapsed. A bind pose's
            // 3x3 basis is columns (M1c, M2c, M3c). Threshold on the squared length; a valid
            // unit-length basis gives ~1.0, so 1e-6 catches true collapse while tolerating
            // float32 noise (the previous 1e-12 was too lax to catch anything real).
            var bx = result.M11 * result.M11 + result.M12 * result.M12 + result.M13 * result.M13;
            var by = result.M21 * result.M21 + result.M22 * result.M22 + result.M23 * result.M23;
            var bz = result.M31 * result.M31 + result.M32 * result.M32 + result.M33 * result.M33;
            if (bx < 1e-6f || by < 1e-6f || bz < 1e-6f)
                return SN.Matrix4x4.Identity;

            return result;
        }
    }
}
