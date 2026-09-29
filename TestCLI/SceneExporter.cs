// TestCLI/SceneExporter.cs
//
// Export a Unity scene (.unity inside an addressable bundle) to one GLB with
// EXT_mesh_gpu_instancing so any mesh used by N nodes becomes 1 mesh + N transform
// instances.
//
// KEY IDEA: scene bundles carry static-batched meshes — Unity's build pipeline merges
// prefab instance geometry into world-space blobs, so a scene GameObject's MeshFilter
// points at "Combined Mesh (root: scene) NNN" whose vertices are ALREADY in world coords.
// Applying the scene node's transform double-applies position/rotation/scale.
//
// To place prefabs correctly we find the prefab root (Transform.m_Father==0) and reuse
// its MeshFilter mesh, which is the original unbaked geometry. The scene instance then
// attaches this prefab mesh under its own transform — i.e. replacement, not application.
//
// Detection heuristic: strip " (N)" instance suffix from the GameObject name; the prefab
// root with the same name has the unbaked mesh.

using AssetStudio;
using ASMesh = AssetStudio.Mesh;
using ASMaterial = AssetStudio.Material;
using ASPPtr_Material = AssetStudio.PPtr<AssetStudio.Material>;
using SharpGLTF.Materials;
using SharpGLTF.Scenes;
using SharpGLTF.Schema2;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SN = System.Numerics;

class SceneExporter
{
    public class SceneResult
    {
        public string OutPath;
        public int TotalNodes;
        public int TotalMeshes;         // unique MeshBuilders
        public int TotalInstances;      // node-attached mesh instances
        public int TotalMaterials;
        public int TotalTextures;
        public int Skinned;
        public int PrefabReplaced;      // baked scene meshes swapped for prefab originals
        public int ColliderRecovered;   // baked meshes recovered via their MeshCollider
        public long Bytes;
        public string Error = null;
    }

    public static SceneResult Export(AssetsManager am, string outPath, bool recalcNormals = true,
        SourceMaterialResolver sourceResolver = null, int gpuInstancingMinCount = 2)
    {
        var result = new SceneResult { OutPath = outPath };
        try
        {
            GltfMaterialBuilder.ClearCache();

            var goByPathId = new Dictionary<long, GameObject>();
            var transformByPathId = new Dictionary<long, Transform>();
            var mfByGo = new Dictionary<long, MeshFilter>();
            var mrByGo = new Dictionary<long, MeshRenderer>();
            var smrByGo = new Dictionary<long, SkinnedMeshRenderer>();
            var mcByGo = new Dictionary<long, MeshCollider>();

            // Identify which files are prefab-bundle-like (many roots, few combined-baked meshes).
            // assetFile.fileName is a hash CAB — we can't distinguish by name alone. Use content shape.
            var prefabBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in am.assetsFileList)
            {
                int combinedMeshes = 0, prefabRoots = 0;
                foreach (var o in f.Objects)
                {
                    if (o is ASMesh m2 && m2.m_Name != null && m2.m_Name.StartsWith("Combined Mesh")) combinedMeshes++;
                    else if (o is GameObject go2 && go2.m_Transform != null && go2.m_Transform.m_Father.m_PathID == 0) prefabRoots++;
                }
                if (prefabRoots > 3 && combinedMeshes < prefabRoots / 2)
                    prefabBundles.Add(f.fileName);
            }
            Console.WriteLine($"[scene] prefab-bundle files identified: {prefabBundles.Count}");

            var prefabMeshByName = new Dictionary<string, (ASMesh mesh, ASPPtr_Material[] mats, SN.Vector3 pos, SN.Quaternion rot, SN.Vector3 scale)>(StringComparer.OrdinalIgnoreCase);

            foreach (var f in am.assetsFileList)
            {
                bool fileIsPrefabBundle = prefabBundles.Contains(f.fileName);
                foreach (var o in f.Objects)
                {
                    switch (o)
                    {
                        case GameObject go:
                            goByPathId[go.m_PathID] = go;
                            break;
                        case Transform t:
                            transformByPathId[t.m_PathID] = t;
                            break;
                        case MeshFilter mf:
                            if (mf.m_GameObject.TryGet<GameObject>(out var g1))
                            {
                                mfByGo[g1.m_PathID] = mf;

                                // Prefab-source check: root transform AND in a prefab-bundle file.
                                // Scene-bundle roots were baked by Unity's static batching — skip them.
                                if (fileIsPrefabBundle
                                    && g1.m_Transform != null && g1.m_Transform.m_Father.m_PathID == 0
                                    && mf.m_Mesh.TryGet<ASMesh>(out var pmesh) && pmesh != null && pmesh.m_VertexCount > 0)
                                {
                                    var cleanName = StripInstanceSuffix(g1.m_Name);
                                    if (!prefabMeshByName.ContainsKey(cleanName))
                                    {
                                        var pt = g1.m_Transform;
                                        ASPPtr_Material[] mats = null;
                                        if (mrByGo.TryGetValue(g1.m_PathID, out var mr2)) mats = mr2.m_Materials;
                                        // Store converted transforms (Unity -> Godot)
                                        prefabMeshByName[cleanName] = (
                                            pmesh,
                                            mats,
                                            CoordinateConverter.ConvertPosition(pt.m_LocalPosition.X, pt.m_LocalPosition.Y, pt.m_LocalPosition.Z),
                                            CoordinateConverter.ConvertRotation(pt.m_LocalRotation),
                                            new SN.Vector3(pt.m_LocalScale.X, pt.m_LocalScale.Y, pt.m_LocalScale.Z)
                                        );
                                    }
                                }
                            }
                            break;
                        case MeshRenderer mr:
                            if (mr.m_GameObject.TryGet<GameObject>(out var g2)) mrByGo[g2.m_PathID] = mr;
                            break;
                        case MeshCollider mc:
                            if (mc.m_GameObject.TryGet<GameObject>(out var g0)) mcByGo[g0.m_PathID] = mc;
                            break;
                        case SkinnedMeshRenderer smr:
                            if (smr.m_GameObject.TryGet<GameObject>(out var g3)) smrByGo[g3.m_PathID] = smr;
                            break;
                    }
                }
            }

            Console.WriteLine($"[scene] indexed {prefabMeshByName.Count} prefab roots (for instance mesh swap)");

            var rootTransforms = transformByPathId.Values
                .Where(t => t.m_Father.m_PathID == 0 || !transformByPathId.ContainsKey(t.m_Father.m_PathID))
                .OrderBy(t => t.m_PathID)
                .ToList();

            if (rootTransforms.Count == 0)
            {
                result.Error = "no root transforms found";
                return result;
            }

            var scene = new SceneBuilder();
            var visited = new HashSet<long>();
            var meshCache = new Dictionary<string, GltfExporter.BuiltMesh>();
            var nodeByTransformPathId = new Dictionary<long, NodeBuilder>();
            int nodeCount = 0, meshInstances = 0, skinned = 0, prefabReplaced = 0, colliderRecovered = 0;

            foreach (var root in rootTransforms)
            {
                WalkSceneTransform(root, null, scene, goByPathId, mfByGo, mrByGo, smrByGo,
                    mcByGo, sourceResolver, recalcNormals, meshCache, prefabMeshByName, nodeByTransformPathId, visited,
                    ref nodeCount, ref meshInstances, ref skinned, ref prefabReplaced, ref colliderRecovered);
            }

            if (meshInstances == 0)
            {
                result.Error = "no renderable content";
                return result;
            }

            var settings = new SceneBuilderSchema2Settings
            {
                UseStridedBuffers = true,
                CompactVertexWeights = false,
                GpuMeshInstancingMinCount = gpuInstancingMinCount,
                MergeBuffers = true,
                AllowArmatureDuplicatedNames = true,
            };

            var model = scene.ToGltf2(settings);

            var dir2 = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir2)) Directory.CreateDirectory(dir2);
            // Share images between scene models rather than embedding a copy in each - see
            // GltfImageDeduper. Maps reference the same material set repeatedly, so embedding
            // duplicates the identical bytes once per scene.
            var sharedImages = GltfImageDeduper.Externalize(model, outPath);
            model.Save(outPath, new WriteSettings
            {
                ImageWriting = sharedImages
                    ? ResourceWriteMode.SatelliteFile
                    : ResourceWriteMode.BufferView,
            });

            result.TotalNodes = nodeCount;
            result.TotalInstances = meshInstances;
            result.TotalMeshes = meshCache.Count;
            result.Skinned = skinned;
            result.PrefabReplaced = prefabReplaced;
            result.ColliderRecovered = colliderRecovered;
            result.TotalMaterials = model.LogicalMaterials.Count;
            result.TotalTextures = model.LogicalTextures.Count;
            result.Bytes = new FileInfo(outPath).Length;

            return result;
        }
        catch (Exception e)
        {
            result.Error = e.GetType().Name + ": " + e.Message;
            return result;
        }
    }

    private static string StripInstanceSuffix(string name)
    {
        if (name == null) return "";
        int paren = name.IndexOf(" (");
        if (paren > 0) name = name.Substring(0, paren);
        return name;
    }

    private static void WalkSceneTransform(
        Transform t,
        NodeBuilder parentNode,
        SceneBuilder scene,
        Dictionary<long, GameObject> goByPathId,
        Dictionary<long, MeshFilter> mfByGo,
        Dictionary<long, MeshRenderer> mrByGo,
        Dictionary<long, SkinnedMeshRenderer> smrByGo,
        Dictionary<long, MeshCollider> mcByGo,
        SourceMaterialResolver sourceResolver,
        bool recalcNormals,
        Dictionary<string, GltfExporter.BuiltMesh> meshCache,
        Dictionary<string, (ASMesh mesh, ASPPtr_Material[] mats, SN.Vector3 pos, SN.Quaternion rot, SN.Vector3 scale)> prefabMeshByName,
        Dictionary<long, NodeBuilder> nodeByTransformPathId,
        HashSet<long> visited,
        ref int nodeCount,
        ref int meshInstances,
        ref int skinned,
        ref int prefabReplaced,
        ref int colliderRecovered)
    {
        if (!visited.Add(t.m_PathID)) return;
        nodeCount++;

        goByPathId.TryGetValue(t.m_GameObject.m_PathID, out var go);
        var name = go?.m_Name ?? $"node_{t.m_PathID}";

        var pos = t.m_LocalPosition;
        var rot = t.m_LocalRotation;
        var scale = t.m_LocalScale;

        // Sanitize
        var safeScale = new SN.Vector3(
            Math.Abs(scale.X) < 1e-6f ? 1e-6f : scale.X,
            Math.Abs(scale.Y) < 1e-6f ? 1e-6f : scale.Y,
            Math.Abs(scale.Z) < 1e-6f ? 1e-6f : scale.Z);
        var localPos = CoordinateConverter.ConvertPosition(pos.X, pos.Y, pos.Z);
        var localScale = safeScale;
        var localRot = CoordinateConverter.ConvertRotation(rot);

        var node = new NodeBuilder(name);
        node.UseTranslation().Value = localPos;
        node.UseRotation().Value = localRot;
        node.UseScale().Value = localScale;
        if (parentNode != null) parentNode.AddNode(node);
        else scene.AddNode(node);

        nodeByTransformPathId[t.m_PathID] = node;

        // Decide whether to swap baked scene mesh for prefab original.
        string prefabKey = StripInstanceSuffix(name);
        bool hasPrefab = prefabMeshByName.TryGetValue(prefabKey, out var prefabEntry);

            // Static mesh
            if (mfByGo.TryGetValue(t.m_GameObject.m_PathID, out var mf) &&
                mf.m_Mesh.TryGet<ASMesh>(out var sceneMesh) && sceneMesh != null && sceneMesh.m_VertexCount > 0)
            {
                ASMesh meshToUse = sceneMesh;
                ASPPtr_Material[] matsToUse = null;

                if (mrByGo.TryGetValue(t.m_GameObject.m_PathID, out var mr)) matsToUse = mr.m_Materials;

                // Baked mesh detection: "Combined Mesh" = Unity static batching baked world-space
                // geometry. The mesh's vertices are ALREADY in world coords — applying the
                // scene node's transform would double-apply. Swap for the prefab's original
                // unbaked mesh which has the correct local-space geometry.
                bool isBaked = sceneMesh.m_Name != null && sceneMesh.m_Name.StartsWith("Combined Mesh");
                bool prefabDiffers = hasPrefab && prefabEntry.mesh.m_PathID != sceneMesh.m_PathID;

                // A static-batched renderer's MeshFilter points at a "Combined Mesh" whose
                // vertices are baked into the batch root's space (and that root isn't even
                // serialized in the player build). The MeshCollider on the same GameObject
                // still references the ORIGINAL local-space mesh, so prefer it: then this
                // node's authored TRS is correct as-is and no identity guess is needed.
                if (isBaked && mcByGo.TryGetValue(t.m_GameObject.m_PathID, out var mc)
                    && mc.m_Mesh.TryGet<ASMesh>(out var origMesh)
                    && origMesh != null && origMesh.m_VertexCount > 0)
                {
                    meshToUse = origMesh;
                    isBaked = false;
                    prefabDiffers = false;
                    colliderRecovered++;
                }
            bool bakedScaleMismatch = false;
            if (hasPrefab)
            {
                // Compare the GAMEOBJECT's scale (t.m_LocalScale) against prefab's root scale.
                // A 10x discrepancy in any axis signals static-bake composite.
                var s = t.m_LocalScale;
                var p = prefabEntry.scale;
                bool blowup = Math.Abs(s.X / Math.Max(1e-9f, p.X)) > 10f
                           || Math.Abs(s.Y / Math.Max(1e-9f, p.Y)) > 10f
                           || Math.Abs(s.Z / Math.Max(1e-9f, p.Z)) > 10f
                           || Math.Abs(p.X / Math.Max(1e-9f, s.X)) > 10f
                           || Math.Abs(p.Y / Math.Max(1e-9f, s.Y)) > 10f
                           || Math.Abs(p.Z / Math.Max(1e-9f, s.Z)) > 10f;
                bakedScaleMismatch = blowup;
            }
            if ((isBaked || prefabDiffers || bakedScaleMismatch) && hasPrefab)
            {
                meshToUse = prefabEntry.mesh;
                if (prefabEntry.mats != null) matsToUse = prefabEntry.mats;

                // Don't modify THIS node's TRS — it's the scene's authored placement.
                // Instead, attach the prefab-root mesh via a child node carrying prefab TRS.
                var prefabPos = prefabEntry.pos;
                var prefabRot = prefabEntry.rot;
                var prefabScale = prefabEntry.scale;

                var childNode = new NodeBuilder(prefabKey + "_root");
                childNode.UseTranslation().Value = CoordinateConverter.ConvertPosition(prefabPos.X, prefabPos.Y, prefabPos.Z);
                childNode.UseRotation().Value = CoordinateConverter.ConvertRotation(prefabRot);
                childNode.UseScale().Value = new SN.Vector3(prefabScale.X, prefabScale.Y, prefabScale.Z);
                node.AddNode(childNode);

                // Build the prefab mesh and attach to the CHILD node.
                string cacheKey2 = CacheKey(meshToUse.m_PathID, matsToUse);
                if (!meshCache.TryGetValue(cacheKey2, out var built2))
                {
                    var mats2 = BuildMats(matsToUse, sourceResolver, prefabKey, mf.m_GameObject);
                    built2 = GltfExporter.BuildMesh(meshToUse, mats2, recalcNormals);
                    meshCache[cacheKey2] = built2;
                }
                if (built2 != null)
                {
                    scene.AddRigidMesh(built2.Builder, childNode);
                    meshInstances++;
                }
                prefabReplaced++;
                goto SkipNormalAttach;   // don't also attach sceneMesh below
            }

            // Baked mesh without prefab fallback: vertices are already in world coords,
            // export with identity TRS to avoid double-transforming.
            if (isBaked)
            {
                Console.WriteLine($"  [baked-fallback] '{name}': no prefab match, exporting baked mesh with identity TRS");
                string cacheKeyBaked = CacheKey(meshToUse.m_PathID, matsToUse);
                if (!meshCache.TryGetValue(cacheKeyBaked, out var builtBaked))
                {
                    var matsBaked = BuildMats(matsToUse, sourceResolver, prefabKey, mf.m_GameObject);
                    builtBaked = GltfExporter.BuildMesh(meshToUse, matsBaked, recalcNormals);
                    meshCache[cacheKeyBaked] = builtBaked;
                }
                if (builtBaked != null)
                {
                    scene.AddRigidMesh(builtBaked.Builder, SN.Matrix4x4.Identity);
                    meshInstances++;
                }
                goto SkipNormalAttach;
            }

            string cacheKey = CacheKey(meshToUse.m_PathID, matsToUse);
            if (!meshCache.TryGetValue(cacheKey, out var built))
            {
                var mats = BuildMats(matsToUse, sourceResolver, prefabKey, mf.m_GameObject);
                built = GltfExporter.BuildMesh(meshToUse, mats, recalcNormals);
                meshCache[cacheKey] = built;
            }

            if (built != null)
            {
                scene.AddRigidMesh(built.Builder, node);
                meshInstances++;
            }

        SkipNormalAttach:;
        }

        // Skinned mesh
        if (smrByGo.TryGetValue(t.m_GameObject.m_PathID, out var smr) &&
            smr.m_Mesh.TryGet<ASMesh>(out var skinnedMesh) && skinnedMesh != null && skinnedMesh.m_VertexCount > 0)
        {
            var matsArray2 = smr.m_Materials;
            string cacheKey2 = CacheKey(skinnedMesh.m_PathID, matsArray2);
            if (!meshCache.TryGetValue(cacheKey2, out var built2))
            {
                var mats2 = BuildMats(matsArray2, sourceResolver, prefabKey, smr.m_GameObject);
                built2 = GltfExporter.BuildMesh(skinnedMesh, mats2, recalcNormals);
                meshCache[cacheKey2] = built2;
            }

            if (built2 != null && built2.SkinJoints != null)
            {
                // Build name-based lookup for cross-bundle bone resolution.
                var nodeByName = new Dictionary<string, NodeBuilder>(StringComparer.Ordinal);
                foreach (var kv in nodeByTransformPathId)
                {
                    var nm = kv.Value.Name;
                    if (!string.IsNullOrEmpty(nm)) nodeByName.TryAdd(nm, kv.Value);
                }

                var joints = new List<(NodeBuilder, SN.Matrix4x4)>(built2.SkinJoints.Count);
                var rendererBones = smr.m_Bones?.Length ?? 0;
                for (int b = 0; b < built2.SkinJoints.Count; b++)
                {
                    NodeBuilder jointNode = null;
                    if (b < rendererBones && smr.m_Bones[b].TryGet<Transform>(out var boneT))
                    {
                        if (nodeByTransformPathId.TryGetValue(boneT.m_PathID, out var nb))
                        {
                            jointNode = nb;
                        }
                        else if (boneT.m_GameObject.TryGet<GameObject>(out var boneGo)
                                 && nodeByName.TryGetValue(boneGo.m_Name, out var byName))
                        {
                            jointNode = byName;
                        }
                    }
                    if (jointNode == null)
                    {
                        jointNode = node; // last-resort: renderer node
                        Console.WriteLine($"  [skinned] bone {b} fallback for '{skinnedMesh.m_Name}'");
                    }
                    
                    // ibm is ALREADY the inverse bind matrix (GltfExporter converted the Unity
                    // bindpose). Invert() is only a singularity probe here - storing its result
                    // would ship the bind matrix instead of its inverse and shear the whole mesh.
                    var ibm = built2.SkinJoints[b].InverseBindMatrix;
                    if (!SN.Matrix4x4.Invert(ibm, out _))
                    {
                        Console.WriteLine($"  [skinned] Singular matrix at joint {b} for '{skinnedMesh.m_Name}', using identity");
                        ibm = SN.Matrix4x4.Identity;
                    }
                    joints.Add((jointNode, ibm));
                }
                scene.AddSkinnedMesh(built2.Builder, joints.ToArray());
                meshInstances++;
                skinned++;
            }
        }

        if (t.m_Children != null)
            foreach (var c in t.m_Children)
                if (c.TryGet<Transform>(out var child))
                    WalkSceneTransform(child, node, scene, goByPathId, mfByGo, mrByGo, smrByGo,
                        mcByGo, sourceResolver, recalcNormals, meshCache, prefabMeshByName, nodeByTransformPathId, visited,
                        ref nodeCount, ref meshInstances, ref skinned, ref prefabReplaced, ref colliderRecovered);
    }

    private static string CacheKey(long meshPathId, ASPPtr_Material[] mats)
    {
        if (mats == null || mats.Length == 0) return meshPathId.ToString();
        var sb = new System.Text.StringBuilder();
        sb.Append(meshPathId);
        foreach (var m in mats) sb.Append('|').Append(m.m_PathID);
        return sb.ToString();
    }

    private static MaterialBuilder[] BuildMats(ASPPtr_Material[] mats, SourceMaterialResolver resolver, string modelHint, PPtr<GameObject> goPtr)
    {
        if (mats == null || mats.Length == 0) return null;
        var arr = GltfMaterialBuilder.BuildMaterialArray(mats);
        if (resolver != null)
        {
            for (int i = 0; i < arr.Length; i++)
            {
                bool needSource = arr[i] == null;
                if (!needSource && mats[i].TryGet<ASMaterial>(out var placeholder))
                {
                    var te = placeholder.m_SavedProperties?.m_TexEnvs;
                    bool hasTex = te != null && te.Any(t => t.Value.m_Texture.m_PathID != 0);
                    needSource = !hasTex;
                }
                if (needSource && mats[i].TryGet<ASMaterial>(out var ph))
                {
                    var fixed_ = resolver.TryResolve(ph.m_Name, modelHint, allowAnyMatch: true);
                    if (fixed_ != null) arr[i] = fixed_;
                }
            }
        }
        return arr;
    }
}
