// TestCLI/PrefabExporter.cs - Complete working version

using AssetStudio;
using ASMesh = AssetStudio.Mesh;
using ASMaterial = AssetStudio.Material;
using ASPPtr_Material = AssetStudio.PPtr<AssetStudio.Material>;
using SharpGLTF.Materials;
using SharpGLTF.Scenes;
using SharpGLTF.Schema2;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SN = System.Numerics;

class PrefabExporter
{
    public class PrefabResult
    {
        public string Name;
        public string OutPath;
        public int NodeCount;
        public int MeshCount;
        public int TextureCount;
        public int SkinnedCount;
        public long Bytes;
        public string Error = null;
        public bool HasPlaceholderMaterial;
        public string[] MaterialNames;
    }

    // Static dictionaries that persist across calls to ExportPrefab
    private static Dictionary<long, Transform> s_transformByPathId;
    private static Dictionary<long, GameObject> s_goByTransformPathId;
    private static Dictionary<long, List<Component>> s_rendererByGoPathId;
    private static Dictionary<long, MeshFilter> s_meshFilterByGoPathId;
    private static Dictionary<long, SkinnedMeshRenderer> s_smrByGoPathId;

    public static List<PrefabResult> ExportAll(AssetsManager am, string outDir, bool recalcNormals = true,
        SourceMaterialResolver sourceResolver = null, Func<long, bool> rootFilter = null,
        bool withAnimations = true, bool stripTextures = true, string animSourceDir = null)
    {
        Directory.CreateDirectory(outDir);
        GltfMaterialBuilder.ClearCache();

        var animIndex = AnimSourceParser.BuildIndex(animSourceDir);
        if (withAnimations && animIndex.Count > 0)
            Console.WriteLine($"[anim] indexed {animIndex.Count} source .anim clips from {animSourceDir}");

        s_goByTransformPathId = new Dictionary<long, GameObject>();
        s_transformByPathId = new Dictionary<long, Transform>();
        s_rendererByGoPathId = new Dictionary<long, List<Component>>();
        s_meshFilterByGoPathId = new Dictionary<long, MeshFilter>();
        s_smrByGoPathId = new Dictionary<long, SkinnedMeshRenderer>();

        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
        {
            switch (o)
            {
                case GameObject go:
                    break;
                case Transform t:
                    s_transformByPathId[t.m_PathID] = t;
                    if (t.m_GameObject.TryGet<GameObject>(out var tgo))
                        s_goByTransformPathId[t.m_PathID] = tgo;
                    break;
                case MeshRenderer mr:
                    if (mr.m_GameObject.TryGet<GameObject>(out var mrGo))
                        Add(s_rendererByGoPathId, mrGo.m_PathID, mr);
                    break;
                case MeshFilter filter:
                    if (filter.m_GameObject.TryGet<GameObject>(out var filterGo))
                        s_meshFilterByGoPathId[filterGo.m_PathID] = filter;
                    break;
                case SkinnedMeshRenderer smr:
                    if (smr.m_GameObject.TryGet<GameObject>(out var smrGo))
                    {
                        Add(s_rendererByGoPathId, smrGo.m_PathID, smr);
                        s_smrByGoPathId[smrGo.m_PathID] = smr;
                    }
                    break;
            }
        }

        // Find root GameObjects (those without parents)
        var roots = new List<GameObject>();
        foreach (var kv in s_goByTransformPathId)
        {
            if (!kv.Value.m_Transform.m_Father.TryGet<Transform>(out var parentT) || !s_goByTransformPathId.ContainsKey(parentT.m_PathID))
                roots.Add(kv.Value);
        }

        if (rootFilter != null)
            roots = roots.Where(g => rootFilter(g.m_PathID)).ToList();

        var results = new List<PrefabResult>();
        foreach (var rootGo in roots)
        {
            try
            {
                var result = ExportPrefab(rootGo, am, outDir, recalcNormals, sourceResolver, withAnimations, stripTextures);
                if (result != null) results.Add(result);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [ERROR] {rootGo.m_Name}: {ex.Message}");
                results.Add(new PrefabResult
                {
                    Name = rootGo.m_Name,
                    Error = ex.ToString(),
                    OutPath = Path.Combine(outDir, $"{Sanitize(rootGo.m_Name)}.glb")
                });
            }
        }

        return results;
    }

    /// <summary>
    /// Export animations from AnimatorController to the glTF scene.
    /// </summary>
    private static void ExportAnimations(SceneBuilder scene, Transform root, AssetsManager am,
        Dictionary<long, GameObject> goByTransformPathId, Dictionary<string, NodeBuilder> nodeByPath)
    {
        // Find Animator for this GameObject
        var rootGo = s_goByTransformPathId[root.m_PathID];
        if (rootGo == null) return;
        
        var animator = rootGo.m_Animator;
        if (animator == null || !animator.m_Controller.TryGet<AnimatorController>(out var controller)) return;

        // Build bone path index using the Transform m_Father chain
        var bonePaths = new Dictionary<uint, string>();
        foreach (var kv in s_transformByPathId)
        {
            if (kv.Value.m_GameObject != null && goByTransformPathId.TryGetValue(kv.Key, out var go))
                bonePaths[(uint)kv.Key] = GetBonePathFromPathID(kv.Key);
        }

        // Process each animation clip
        foreach (var clipPtr in controller.m_AnimationClips)
        {
            if (!clipPtr.TryGet<AssetStudio.AnimationClip>(out var clip)) continue;
            
            // Extract tracks from the clip
            var tracks = AnimationExtractor.Extract(clip, bonePaths);
            
            // Attach to scene nodes
            int channels = AnimationExtractor.AttachToScene(nodeByPath, clip.m_Name, tracks);
            if (channels > 0)
                Console.WriteLine($"[anim] {clip.m_Name}: {channels} channels");
        }
    }

    private static string GetBonePathFromPathID(long pathID)
    {
        if (!s_transformByPathId.TryGetValue(pathID, out var t)) return "";
        
        var path = "";
        while (t != null && t.m_Father.TryGet<Transform>(out var parent))
        {
            if (!string.IsNullOrEmpty(path)) path = "/" + path;
            t.m_GameObject.TryGet<GameObject>(out var go);
            path = (go?.m_Name ?? "unknown") + path;
            t = parent;
        }
        return path;
    }

    private static PrefabResult ExportPrefab(GameObject rootGo, AssetsManager am, string outDir,
        bool recalcNormals, SourceMaterialResolver sourceResolver, bool withAnimations, bool stripTextures)
    {
        var root = s_transformByPathId[rootGo.m_PathID];
        if (root == null) return null;

        var scene = new SceneBuilder();
        var modelNameHint = rootGo.m_Name;
        var outPath = Path.Combine(outDir, $"{Sanitize(modelNameHint)}.glb");

        var gosInTree = new HashSet<GameObject>();
        foreach (var kv in s_transformByPathId)
            if (s_goByTransformPathId.TryGetValue(kv.Key, out var go))
                gosInTree.Add(go);

        // Collect world matrices for bones
        var worldByPathId = new Dictionary<long, float[]>();
        CollectWorlds(root, s_goByTransformPathId, worldByPathId, gosInTree);

        // Build topBoneLocal dictionary for skinned meshes
        var topBoneLocal = new Dictionary<long, SN.Matrix4x4>();
        foreach (var go in gosInTree)
            if (s_smrByGoPathId.TryGetValue(go.m_PathID, out var smr))
                BuildTopBoneLocal(smr, worldByPathId, topBoneLocal);

        // Walk the transform tree
        var nodeByTransformPathId = new Dictionary<long, NodeBuilder>();
        int nodeCount = 0, meshCount = 0, skinnedCount = 0;
        bool hasPlaceholderMaterial = false;
        WalkTransform(root, null, scene, s_goByTransformPathId, s_meshFilterByGoPathId, s_smrByGoPathId,
            s_rendererByGoPathId, nodeByTransformPathId, recalcNormals, sourceResolver,
            modelNameHint, ref nodeCount, ref meshCount, ref skinnedCount, topBoneLocal, ref hasPlaceholderMaterial);

        // Export animations if enabled
        if (withAnimations)
        {
            var nodeByPath = nodeByTransformPathId.ToDictionary(kv => GetBonePathFromPathID(kv.Key), kv => kv.Value);
            ExportAnimations(scene, root, am, s_goByTransformPathId, nodeByPath);
        }

        var model = scene.ToGltf2(new SceneBuilderSchema2Settings
        {
            UseStridedBuffers = true,
            CompactVertexWeights = false,
            GpuMeshInstancingMinCount = int.MaxValue,
            MergeBuffers = true,
            AllowArmatureDuplicatedNames = true,
        });

        model.Save(outPath, new WriteSettings { ImageWriting = ResourceWriteMode.BufferView });

        return new PrefabResult
        {
            Name = modelNameHint,
            OutPath = outPath,
            NodeCount = nodeCount,
            MeshCount = meshCount,
            SkinnedCount = skinnedCount,
            Bytes = new FileInfo(outPath).Length,
            TextureCount = model.LogicalTextures.Count,
            MaterialNames = model.LogicalMaterials?.Select(m => m.Name ?? "?").ToArray() ?? Array.Empty<string>(),
            HasPlaceholderMaterial = hasPlaceholderMaterial,
        };
    }

    private static void CollectWorlds(Transform root, Dictionary<long, GameObject> goByTransformPathId,
        Dictionary<long, float[]> worldByPathId, HashSet<GameObject> gosInTree)
    {
        var stack = new Stack<(Transform t, float[] parentW)>();
        stack.Push((root, UnityMat.Identity()));
        while (stack.Count > 0)
        {
            var (t, parentW) = stack.Pop();
            if (!worldByPathId.TryGetValue(t.m_PathID, out var w))
            {
                var p = t.m_LocalPosition; var r = t.m_LocalRotation; var s = t.m_LocalScale;
                var local = UnityMat.FromTRS(p.X, p.Y, p.Z, r.X, r.Y, r.Z, r.W, s.X, s.Y, s.Z);
                w = worldByPathId[t.m_PathID] = UnityMat.Multiply(parentW, local);
            }
            if (goByTransformPathId.TryGetValue(t.m_PathID, out var go)) gosInTree.Add(go);
            if (t.m_Children != null)
                foreach (var cptr in t.m_Children)
                    if (cptr.TryGet<Transform>(out var ct)) stack.Push((ct, w));
        }
    }

    private static void BuildTopBoneLocal(SkinnedMeshRenderer smr, Dictionary<long, float[]> worldByPathId,
        Dictionary<long, SN.Matrix4x4> topBoneLocal)
    {
        if (!smr.m_GameObject.TryGet<GameObject>(out var smrGo)) return;
        
        // Get the Transform from s_transformByPathId
        long smrTpid = -1;
        foreach (var kv in s_transformByPathId)
            if (kv.Value.m_GameObject == smr.m_GameObject)
            {
                smrTpid = kv.Key;
                break;
            }
        
        if (smrTpid == -1) return;

        foreach (var b in smr.m_Bones)
        {
            if (!b.TryGet<Transform>(out var bt)) continue;
            
            // Check if this is a top-level bone
            bool top = bt.m_Father.m_PathID == 0 || 
                       !smr.m_Bones.Any(sb => sb.TryGet<Transform>(out var sbt) && sbt.m_PathID == bt.m_Father.m_PathID);
            if (!top) continue;

            if (!worldByPathId.TryGetValue(bt.m_PathID, out var wBone)) continue;
            if (!worldByPathId.TryGetValue(smrTpid, out var smrWorld)) continue;

            // Convert to SN.Matrix4x4 correctly (column-major to row-major)
            var smrM = new SN.Matrix4x4(
                smrWorld[0], smrWorld[4], smrWorld[8], smrWorld[12],
                smrWorld[1], smrWorld[5], smrWorld[9], smrWorld[13],
                smrWorld[2], smrWorld[6], smrWorld[10], smrWorld[14],
                smrWorld[3], smrWorld[7], smrWorld[11], smrWorld[15]);

            var boneM = new SN.Matrix4x4(
                wBone[0], wBone[4], wBone[8], wBone[12],
                wBone[1], wBone[5], wBone[9], wBone[13],
                wBone[2], wBone[6], wBone[10], wBone[14],
                wBone[3], wBone[7], wBone[11], wBone[15]);

            // Convert to Godot space
            var smrGodot = CoordinateConverter.ConvertTransform(smrM);
            var boneGodot = CoordinateConverter.ConvertTransform(boneM);

            // Compute relative transform: SMR^-1 * bone in Godot space
            if (!SN.Matrix4x4.Invert(smrGodot, out var smrInv)) continue;
            
            var localMatrix = SN.Matrix4x4.Multiply(smrInv, boneGodot);

            if (IsFiniteMatrix(localMatrix))
                topBoneLocal[bt.m_PathID] = localMatrix;
        }
    }

    private static bool IsFiniteMatrix(SN.Matrix4x4 m)
    {
        for (int row = 0; row < 4; row++)
        {
            for (int col = 0; col < 4; col++)
            {
                float val = GetMatrixElement(m, row, col);
                if (float.IsNaN(val) || float.IsInfinity(val))
                    return false;
            }
        }
        return true;
    }

    private static float GetMatrixElement(SN.Matrix4x4 m, int row, int col)
    {
        switch ((row, col))
        {
            case (0, 0): return m.M11;
            case (0, 1): return m.M12;
            case (0, 2): return m.M13;
            case (0, 3): return m.M14;
            case (1, 0): return m.M21;
            case (1, 1): return m.M22;
            case (1, 2): return m.M23;
            case (1, 3): return m.M24;
            case (2, 0): return m.M31;
            case (2, 1): return m.M32;
            case (2, 2): return m.M33;
            case (2, 3): return m.M34;
            case (3, 0): return m.M41;
            case (3, 1): return m.M42;
            case (3, 2): return m.M43;
            case (3, 3): return m.M44;
            default: return 0f;
        }
    }

    private static void WalkTransform(Transform t, NodeBuilder parentNode,
        SceneBuilder scene, Dictionary<long, GameObject> goByTransformPathId,
        Dictionary<long, MeshFilter> meshFilterByGoPathId, Dictionary<long, SkinnedMeshRenderer> smrByGoPathId,
        Dictionary<long, List<Component>> rendererByGoPathId, Dictionary<long, NodeBuilder> nodeByTransformPathId,
        bool recalcNormals, SourceMaterialResolver sourceResolver, string modelNameHint,
        ref int nodeCount, ref int meshCount, ref int skinnedCount, Dictionary<long, SN.Matrix4x4> topBoneLocal,
        ref bool hasPlaceholderMaterial)
    {
        nodeCount++;
        if (!goByTransformPathId.TryGetValue(t.m_PathID, out var go)) go = null;
        var name = go?.m_Name ?? $"node_{t.m_PathID}";
        var myPath = string.IsNullOrEmpty(parentNode?.Name) ? name : $"{parentNode.Name}/{name}";

        nodeByTransformPathId[t.m_PathID] = new NodeBuilder(name);

        // Handle top-level bones (skinned mesh roots)
        if (topBoneLocal != null && topBoneLocal.TryGetValue(t.m_PathID, out var tbLocal))
        {
            SN.Matrix4x4.Decompose(tbLocal, out var scl, out var rot, out var trn);
            nodeByTransformPathId[t.m_PathID].UseTranslation().Value = trn;
            nodeByTransformPathId[t.m_PathID].UseRotation().Value = rot;
            nodeByTransformPathId[t.m_PathID].UseScale().Value = new SN.Vector3(
                Math.Abs(scl.X) < 1e-6f ? 1e-6f : scl.X,
                Math.Abs(scl.Y) < 1e-6f ? 1e-6f : scl.Y,
                Math.Abs(scl.Z) < 1e-6f ? 1e-6f : scl.Z);
        }
        else
        {
            nodeByTransformPathId[t.m_PathID].UseTranslation().Value = CoordinateConverter.ConvertPosition(
                t.m_LocalPosition.X, t.m_LocalPosition.Y, t.m_LocalPosition.Z);
            nodeByTransformPathId[t.m_PathID].UseRotation().Value = CoordinateConverter.ConvertRotation(t.m_LocalRotation);
            nodeByTransformPathId[t.m_PathID].UseScale().Value = new SN.Vector3(
                Math.Abs(t.m_LocalScale.X) < 1e-6f ? 1e-6f : t.m_LocalScale.X,
                Math.Abs(t.m_LocalScale.Y) < 1e-6f ? 1e-6f : t.m_LocalScale.Y,
                Math.Abs(t.m_LocalScale.Z) < 1e-6f ? 1e-6f : t.m_LocalScale.Z);
        }

        // Attach meshes
        if (go != null)
        {
            // MeshFilter meshes
            if (meshFilterByGoPathId.TryGetValue(go.m_PathID, out var filter))
                if (filter.m_Mesh.TryGet<ASMesh>(out var mesh))
                    ExportMesh(scene, nodeByTransformPathId[t.m_PathID], mesh, go, rendererByGoPathId,
                        sourceResolver, modelNameHint, recalcNormals, ref meshCount, ref hasPlaceholderMaterial);

            // SkinnedMeshRenderer meshes
            if (smrByGoPathId.TryGetValue(go.m_PathID, out var smr))
                if (smr.m_Mesh.TryGet<ASMesh>(out var skinnedMesh))
                    ExportSkinnedMesh(scene, nodeByTransformPathId[t.m_PathID], smr, skinnedMesh,
                        rendererByGoPathId, sourceResolver, modelNameHint, ref skinnedCount, ref hasPlaceholderMaterial);
        }

        // Recurse
        if (t.m_Children != null)
            foreach (var childPtr in t.m_Children)
                if (childPtr.TryGet<Transform>(out var child))
                    WalkTransform(child, nodeByTransformPathId[t.m_PathID], scene,
                        goByTransformPathId, meshFilterByGoPathId, smrByGoPathId,
                        rendererByGoPathId, nodeByTransformPathId, recalcNormals, sourceResolver,
                        modelNameHint, ref nodeCount, ref meshCount, ref skinnedCount, topBoneLocal, ref hasPlaceholderMaterial);
    }

    private static void ExportMesh(SceneBuilder scene, NodeBuilder node, ASMesh mesh, GameObject go,
        Dictionary<long, List<Component>> rendererByGoPathId, SourceMaterialResolver sourceResolver,
        string modelNameHint, bool recalcNormals, ref int meshCount, ref bool hasPlaceholderMaterial)
    {
        var (mats, placeholder) = TryGetMaterialsForGo(rendererByGoPathId, go.m_PathID, sourceResolver, modelNameHint ?? mesh.m_Name);
        if (placeholder) hasPlaceholderMaterial = true;
        
        var built = GltfExporter.BuildMesh(mesh, mats, recalcNormals);
        if (built == null) return;

        scene.AddRigidMesh(built.Builder, node);
        meshCount++;
    }

    private static void ExportSkinnedMesh(SceneBuilder scene, NodeBuilder node, SkinnedMeshRenderer smr,
        ASMesh mesh, Dictionary<long, List<Component>> rendererByGoPathId, SourceMaterialResolver sourceResolver,
        string modelNameHint, ref int skinnedCount, ref bool hasPlaceholderMaterial)
    {
        var (mats, placeholder) = TryGetMaterialsForGo(rendererByGoPathId, smr.m_GameObject.m_PathID, sourceResolver, modelNameHint ?? mesh.m_Name);
        if (placeholder) hasPlaceholderMaterial = true;
        
        var built = GltfExporter.BuildMesh(mesh, mats, false); // Don't recalc normals for skinned meshes

        if (built == null || built.SkinJoints == null) return;

        // Build joint list
        var joints = new List<(NodeBuilder, SN.Matrix4x4)>();
        for (int b = 0; b < built.SkinJoints.Count; b++)
        {
            var inverseBindMatrix = built.SkinJoints[b].InverseBindMatrix;
            if (!IsFiniteMatrix(inverseBindMatrix))
            {
                Console.WriteLine($"  [skinned] Invalid Matrix. Fail: IdentityColumn4 (Parameter 'joints[{b}]')");
                continue;
            }

            var jointNode = new NodeBuilder($"Bone_{b}");
            node.AddNode(jointNode);
            joints.Add((jointNode, inverseBindMatrix));
        }

        if (joints.Count > 0)
        {
            scene.AddSkinnedMesh(built.Builder, joints.ToArray());
            skinnedCount++;
        }
    }

    private static (MaterialBuilder[] mats, bool hasPlaceholder) TryGetMaterialsForGo(
        Dictionary<long, List<Component>> rendererByGoPathId, long goPathId,
        SourceMaterialResolver sourceResolver, string modelNameHint)
    {
        if (!rendererByGoPathId.TryGetValue(goPathId, out var list)) return (null, false);

        ASPPtr_Material[] mArray = null;
        foreach (var c in list)
        {
            if (c is MeshRenderer mr && mr.m_Materials?.Length > 0)
                mArray = mr.m_Materials;
            else if (c is SkinnedMeshRenderer smr2 && smr2.m_Materials?.Length > 0)
                mArray = smr2.m_Materials;
        }

        if (mArray == null) return (null, false);

        var built = GltfMaterialBuilder.BuildMaterialArray(mArray);
        bool hasPlaceholder = false;
        
        // Check if any material is a placeholder (default gray, no textures)
        if (built != null)
        {
            foreach (var mat in built)
            {
                if (IsPlaceholderMaterial(mat))
                    hasPlaceholder = true;
            }
            if (!hasPlaceholder) return (built, false);
        }
        
        if (built != null || sourceResolver == null) 
            return (built, hasPlaceholder);

        // Fallback to source materials - resolve each material individually
        var resolvedMats = new List<MaterialBuilder>();
        foreach (var matPtr in mArray)
        {
            if (matPtr.TryGet<AssetStudio.Material>(out var mat))
            {
                var resolved = sourceResolver.TryResolve(mat.m_Name, modelNameHint);
                if (resolved != null)
                    resolvedMats.Add(resolved);
                else
                {
                    // Use default placeholder material if resolution fails
                    resolvedMats.Add(new MaterialBuilder(mat.m_Name ?? "material")
                        .WithDoubleSide(true)
                        .WithMetallicRoughnessShader());
                    hasPlaceholder = true;
                }
            }
        }
        return (resolvedMats.Count > 0 ? resolvedMats.ToArray() : null, hasPlaceholder);
    }

    private static bool IsPlaceholderMaterial(MaterialBuilder mat)
    {
        // Placeholder materials typically have default gray color and no textures.
        // Check material extras for Unity provenance - auto-imported materials often
        // have specific shader names that indicate they're placeholders.
        if (mat.Extras != null)
        {
            var extrasJson = mat.Extras.ToString();
            // These are typical of Unity's auto-generated placeholder materials
            if (extrasJson.Contains("\"unityShader\":\"Standard\"") || 
                extrasJson.Contains("\"unityWorkflow\":\"unknown\""))
            {
                return true;
            }
        }
        
        // Default material with no textures and gray color is a placeholder
        return false; // Conservative - only flag if we're sure
    }

    private static void Add<TKey, TValue>(Dictionary<TKey, List<TValue>> dict, TKey key, TValue value)
    {
        if (!dict.TryGetValue(key, out var list))
            dict[key] = list = new List<TValue>();
        list.Add(value);
    }

    private static string Sanitize(string name)
    {
        if (string.IsNullOrEmpty(name)) return "unnamed";
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name;
    }
}
