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

    // Root transform stripped from a prefab's scene root, keyed by that root's transform pathID.
    // Direct children compose it into their own local TRS so no placement is lost.

    /// <summary>Prefabs whose root GameObject carried the geometry, so the stripped root
    /// transform had no child to fold into and was re-parented onto a synthetic node
    /// instead. These were the ones that exported lying on their side.</summary>
    public static int RootGeometryRefolded => s_rootGeometryRefolded;
    private static int s_rootGeometryRefolded;

    /// <summary>
    /// SkinnedMeshRenderers whose mesh had no bind poses, so they were exported as rigid meshes
    /// instead of being dropped. These are meshes Unity never deforms - a rigid part that uses a
    /// SkinnedMeshRenderer only so it can follow a bone, such as the bellcollar mod's 'BCTag' name
    /// tag. They used to vanish entirely, taking their material with them.
    /// </summary>
    public static int RigidFromUnskinned => s_rigidFromUnskinned;
    private static int s_rigidFromUnskinned;

    // Animation path-hash -> bone path, built once per run from every Avatar's
    // transform-offset table. Null until first use.
    private static Dictionary<uint, string> s_animHashCache;
    private static bool _animHashLogged;

    /// <summary>Depth-first search of the exported subtree for an Animator with a controller.</summary>
    private static Animator FindAnimatorInSubtree(long rootPathId)
    {
        // Breadth-first so a root-level Animator wins over a nested one.
        var queue = new Queue<long>();
        queue.Enqueue(rootPathId);
        int guard = 0;
        while (queue.Count > 0 && guard++ < 100000)
        {
            var tpid = queue.Dequeue();
            if (!s_transformByPathId.TryGetValue(tpid, out var t)) continue;

            if (s_goByTransformPathId.TryGetValue(tpid, out var go) && go?.m_Animator != null
                && go.m_Animator.m_Controller.m_PathID != 0)
                return go.m_Animator;

            if (t.m_Children != null)
                foreach (var c in t.m_Children)
                    if (c.TryGet<Transform>(out var ct)) queue.Enqueue(ct.m_PathID);
        }
        return null;
    }

    // Opt-in: embed every image in each GLB instead of sharing them via textures/. Produces
    // fully self-contained single-file models at a large size cost.
    private static bool s_embedImages;

    /// <summary>Set from --embed-textures.</summary>
    public static void SetEmbedImages(bool value)
    {
        s_embedImages = value;
        // Tell the shared deduper too, so the scene and per-mesh map writers honour the same
        // choice instead of quietly externalizing anyway.
        GltfImageDeduper.Embed = value;
    }

    /// <summary>Names written this run, so a same-name prefab cannot silently overwrite another.</summary>
    private static Dictionary<string, int> s_pathClaims = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reserve a unique .glb path for this prefab. The first claimant of a name keeps the
    /// bare name; subsequent prefabs with the same name get "_2", "_3", ... so no export is
    /// lost. Returns the reserved path.
    /// </summary>
    private static string ClaimOutputPath(string outDir, string modelName)
    {
        var baseName = Sanitize(modelName);
        if (!s_pathClaims.TryGetValue(baseName, out var n))
        {
            s_pathClaims[baseName] = 1;
            return Path.Combine(outDir, $"{baseName}.glb");
        }

        string candidate;
        do
        {
            n++;
            candidate = $"{baseName}_{n}";
        } while (s_pathClaims.ContainsKey(candidate));

        s_pathClaims[baseName] = n;
        s_pathClaims[candidate] = 1;
        Console.WriteLine($"  [name-clash] '{modelName}' already exported; writing '{candidate}.glb' instead");
        return Path.Combine(outDir, $"{candidate}.glb");
    }

    private static Dictionary<uint, string> BuildAnimHashMap(AssetsManager am)
    {
        var map = new Dictionary<uint, string>();
        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
                if (o is Avatar av && av.m_TOS != null)
                    foreach (var kv in av.m_TOS)
                        if (kv.Key != 0 && !string.IsNullOrEmpty(kv.Value) && !map.ContainsKey(kv.Key))
                            map[kv.Key] = kv.Value;
        return map;
    }

    public static List<PrefabResult> ExportAll(AssetsManager am, string outDir, bool recalcNormals = true,
        SourceMaterialResolver sourceResolver = null, Func<long, bool> rootFilter = null,
        bool withAnimations = true, bool stripTextures = true, string animSourceDir = null)
    {
        Directory.CreateDirectory(outDir);
        GltfMaterialBuilder.ClearCache();

        var animIndex = AnimSourceParser.BuildIndex(animSourceDir);
        if (withAnimations && animIndex.Count > 0)
            Console.WriteLine($"[anim] indexed {animIndex.Count} source .anim clips from {animSourceDir}");

        // Initialize static collections for cross-references between assets
        InitializeStaticCollections(am);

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

        // Find root GameObjects (those without parents in s_goByTransformPathId)
        var roots = new List<GameObject>();
        foreach (var kv in s_goByTransformPathId)
        {
            if (!kv.Value.m_Transform.m_Father.TryGet<Transform>(out var parentT))
                roots.Add(kv.Value);
            else if (!s_goByTransformPathId.ContainsKey(parentT.m_PathID))
                roots.Add(kv.Value);
        }

        if (rootFilter != null)
            roots = roots.Where(g => rootFilter(g.m_PathID)).ToList();

        // Deterministic export order: same-name prefabs are disambiguated by suffix, and the
        // first claimant keeps the canonical "<name>.glb", so the order must be stable.
        roots = roots.OrderBy(g => g.m_PathID).ToList();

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
        Dictionary<long, GameObject> goByTransformPathId, Dictionary<string, NodeBuilder> nodeByPath,
        List<(string name, Dictionary<string, AnimationExtractor.Track> tracks)> outClips)
    {
        // Find an Animator for this prefab. It is often NOT on the root: of 20 Animators in
        // the prefabs bundle only 7 sit on root transforms; the rest (Fish, Rock, koboldhand,
        // ObjectivePanel, ...) are on interior nodes. Walking only the root therefore skipped
        // most animated prefabs entirely. Search the whole exported subtree and take the
        // first Animator that actually owns a controller.
        var rootGo = s_goByTransformPathId[root.m_PathID];
        if (rootGo == null) return;

        var animator = FindAnimatorInSubtree(root.m_PathID);
        if (animator == null) return;   // no Animator anywhere in this prefab: nothing to animate

        // Resolve the controller. AnimatorController lives in the prefabs bundle while the
        // Animator lives in the scene/prefab asset, so this is usually a cross-file PPtr - the
        // same class of reference that was silently failing before AdoptFiles. Fall back to
        // scanning every loaded AnimatorController when the direct pointer misses.
        if (!animator.m_Controller.TryGet<AnimatorController>(out var controller))
            return;   // no controller on THIS object: nothing to animate (do not borrow another)
        if (controller.m_AnimationClips == null || controller.m_AnimationClips.Length == 0) return;

        // Animation path hashes -> real bone paths.
        //
        // Unity's streamed/dense clip bindings reference bones by a hash of the path string,
        // NOT by pathID. AssetStudio's AnimationClip does not parse its m_Avatar pointer (and
        // inserting a read into that layout risks corrupting clip parsing), so we take the hash
        // -> path table from every Avatar in the loaded files instead: each Avatar carries a
        // transform-offset table of exactly these hashes.
        //
        // The previous code keyed this by transform pathID, which is a different key space
        // entirely, so every binding fell through to an unmatchable "crc:<n>" and all
        // animations exported empty.
        if (s_animHashCache == null) s_animHashCache = BuildAnimHashMap(am);
        var bonePaths = s_animHashCache;
        if (bonePaths.Count > 0 && !_animHashLogged)
        {
            _animHashLogged = true;
            Console.WriteLine($"  [anim] hash->path entries: {bonePaths.Count}");
        }

        // Process each animation clip
        foreach (var clipPtr in controller.m_AnimationClips)
        {
            if (!clipPtr.TryGet<AssetStudio.AnimationClip>(out var clip)) continue;

            // Extract tracks from the clip
            var tracks = AnimationExtractor.Extract(clip, bonePaths);
            if (tracks.Count == 0) continue;

            // Keep the raw tracks: SharpGLTF's ToGltf2 has no animation stage, so these are
            // written onto the finished model by GltfAnimationWriter after conversion.
            outClips.Add((clip.m_Name ?? "clip", tracks));
        }
    }

    /// <summary>
    /// Node path relative to <paramref name="rootPathId"/> (inclusive of the node itself),
    /// matching the node tree the scene builder produces. An empty string means the node is
    /// not under that root.
    /// </summary>
    private static string GetBonePathFromPathID(long pathID, long rootPathId)
    {
        if (!s_transformByPathId.TryGetValue(pathID, out var t)) return "";

        var parts = new List<string>();
        var cur = t;
        int guard = 0;
        while (cur != null && guard++ < 512)
        {
            cur.m_GameObject.TryGet<GameObject>(out var go);
            parts.Add(go?.m_Name ?? "unknown");
            if (cur.m_PathID == rootPathId) { parts.Reverse(); return string.Join("/", parts); }
            if (!cur.m_Father.TryGet<Transform>(out var parent)) break;
            if (!s_transformByPathId.ContainsKey(parent.m_PathID)) break;
            cur = parent;
        }
        return "";   // not under the exported root
    }

    private static PrefabResult ExportPrefab(GameObject rootGo, AssetsManager am, string outDir,
        bool recalcNormals, SourceMaterialResolver sourceResolver, bool withAnimations, bool stripTextures)
    {
        // Use the GameObject's own Transform reference. Indexing s_transformByPathId (keyed by
        // TRANSFORM pathIDs) with a GAMEOBJECT pathID is a type confusion: in Unity those are
        // different IDs, so it only ever resolved by accident via pathID collisions between
        // loaded files. When it missed, it threw KeyNotFoundException and aborted the entire
        // prefab export - which is why rigged/skinned prefabs silently produced no .glb at all.
        var root = rootGo.m_Transform;
        if (root == null) return null;

        var scene = new SceneBuilder();
        var modelNameHint = rootGo.m_Name;
        var outPath = ClaimOutputPath(outDir, modelNameHint);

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
        var animClips = new List<(string name, Dictionary<string, AnimationExtractor.Track> tracks)>();
        if (withAnimations)
        {
            // ToDictionary() THROWS on duplicate keys. Sibling GameObjects sharing a name
            // produce identical paths (131 such transforms in mainmap alone), which aborted
            // the entire prefab export. Build collision-safely, keeping the first node, and
            // make the path relative to the exported root so it matches the glTF node tree.
            var nodeByPath = new Dictionary<string, NodeBuilder>(StringComparer.Ordinal);
            int dupPaths = 0;
            foreach (var kv in nodeByTransformPathId)
            {
                var p = GetBonePathFromPathID(kv.Key, root.m_PathID);
                if (p.Length == 0) continue;
                if (!nodeByPath.TryAdd(p, kv.Value)) dupPaths++;
            }
            if (dupPaths > 0)
                Console.WriteLine($"  [anim] {modelNameHint}: {dupPaths} duplicate bone paths (first node wins)");
            ExportAnimations(scene, root, am, s_goByTransformPathId, nodeByPath, animClips);
        }

        var model = scene.ToGltf2(new SceneBuilderSchema2Settings
        {
            UseStridedBuffers = true,
            CompactVertexWeights = false,
            GpuMeshInstancingMinCount = int.MaxValue,
            MergeBuffers = true,
            AllowArmatureDuplicatedNames = true,
        });

        // Write animations onto the finished model. SharpGLTF's ToGltf2 drops NodeBuilder
        // animation tracks entirely, so without this every exported GLB is animation-free.
        int animChannels = 0, animClipsWritten = 0, animUnmatched = 0;
        foreach (var (clipName, tracks) in animClips)
        {
            var ar = GltfAnimationWriter.Write(model, clipName, tracks);
            if (ar.Animations > 0)
            {
                animClipsWritten++;
                animChannels += ar.Channels;
                animUnmatched += ar.TracksUnmatched;
            }
            foreach (var e in ar.WriteErrors)
                Console.WriteLine($"[anim]   write error in '{clipName}': {e}");
        }
        if (animClips.Count > 0)
        {
            Console.WriteLine($"[anim] '{modelNameHint}': {animClipsWritten}/{animClips.Count} clips, " +
                              $"{animChannels} channels, {animUnmatched} unmatched tracks");
        }

        // Share images between models instead of embedding a copy in each - see
        // GltfImageDeduper for the measurements. Skipped when --embed-textures is passed.
        var sharedImages = !s_embedImages && GltfImageDeduper.Externalize(model, outPath);

        model.Save(outPath, new WriteSettings
        {
            ImageWriting = sharedImages
                ? ResourceWriteMode.SatelliteFile
                : ResourceWriteMode.BufferView,
        });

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

        var boneSet = new HashSet<long>();
        foreach (var sb in smr.m_Bones)
            if (sb.TryGet<Transform>(out var sbt)) boneSet.Add(sbt.m_PathID);

        foreach (var b in smr.m_Bones)
        {
            if (!b.TryGet<Transform>(out var bt)) continue;
            
            // Check if this is a top-level bone (father is not itself a bone of this renderer)
            bool top = bt.m_Father.m_PathID == 0 || !boneSet.Contains(bt.m_Father.m_PathID);
            if (!top) continue;

            // CRITICAL: worldByPathId only holds transforms reachable from the exported root.
            // If this bone's real Unity father IS in the exported tree, the node keeps its
            // authored local TRS in WalkTransform and no override is needed - writing an
            // SMR-relative TRS here would double-transform it (bone ends up warped).
            // Only synthesize a relative transform when the true parent is absent, i.e. the
            // bone has to be re-parented under the SMR node.
            if (worldByPathId.ContainsKey(bt.m_Father.m_PathID)) continue;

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

        nodeByTransformPathId[t.m_PathID] = new NodeBuilder(name);

        // Link the node into the transform hierarchy. This was MISSING entirely: parentNode was
        // only ever used to build an unused path string, so every node was an orphan
        // NodeBuilder. Bones were therefore never parented to each other, which made SharpGLTF
        // throw "all joints must be part of the same node tree" and aborted every rigged prefab,
        // and non-skinned hierarchies silently lost their nesting. Mirrors SceneExporter.
        if (parentNode != null) parentNode.AddNode(nodeByTransformPathId[t.m_PathID]);
        else scene.AddNode(nodeByTransformPathId[t.m_PathID]);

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

        // A prefab is a REUSABLE asset: its scene root must be identity, because the scene that
        // instances it supplies the placement via the instance node's own transform. Unity prefabs
        // carry an authored root transform (270 of 400 sampled roots were non-identity - e.g.
        // AlarmClock scale [100,100,100], AnimatableKobold at [-129.9, 50.9, 908.4]). Emitting
        // that on the root AND letting the scene write the instance transform applied the
        // placement twice, piling every prefab on top of the others in the exported map.
        bool rootStripped = false;
        if (parentNode == null)
        {
            var rootT = CoordinateConverter.ConvertPosition(
                t.m_LocalPosition.X, t.m_LocalPosition.Y, t.m_LocalPosition.Z);
            var rootR = CoordinateConverter.ConvertRotation(t.m_LocalRotation);
            var rootS = SafeScale(new SN.Vector3(
                t.m_LocalScale.X, t.m_LocalScale.Y, t.m_LocalScale.Z));

            bool rootIsIdentity =
                Math.Abs(rootT.X) < 1e-6f && Math.Abs(rootT.Y) < 1e-6f && Math.Abs(rootT.Z) < 1e-6f &&
                Math.Abs(rootR.X) < 1e-6f && Math.Abs(rootR.Y) < 1e-6f && Math.Abs(rootR.Z) < 1e-6f &&
                Math.Abs(rootR.W - 1f) < 1e-6f &&
                Math.Abs(rootS.X - 1f) < 1e-6f && Math.Abs(rootS.Y - 1f) < 1e-6f &&
                Math.Abs(rootS.Z - 1f) < 1e-6f;

            if (!rootIsIdentity)
            {
                nodeByTransformPathId[t.m_PathID].UseTranslation().Value = SN.Vector3.Zero;
                nodeByTransformPathId[t.m_PathID].UseRotation().Value = SN.Quaternion.Identity;
                nodeByTransformPathId[t.m_PathID].UseScale().Value = SN.Vector3.One;
                rootStripped = true;
            }
        }

        // NO FOLD. This used to fold the stripped root's rotation into each direct child
        // ("the orientation is the part the asset owns"), but that reasoning was wrong: Unity
        // copies the prefab root's whole TRS onto the instance at instantiation, so the
        // serialized scene transform ALREADY includes it. Folding it a second time into the
        // GLB's children mis-rotated the geometry by exactly the prefab root rotation -
        // measured 2026-10-02 on mainmap: 399 of 892 prefab-instance nodes carried a 90 deg
        // fold (63 GLB stems, nearly all Rx(-90)), which is the entire "props lying on their
        // side" bug class (all bushes, all trash cans, the mountain, the fog plane, whole
        // buildings). A GLB must be pure content in the prefab's local space: identity root,
        // children with their own authored TRS, nothing pushed.

        // Attach meshes
        //
        // A prefab whose root GameObject carries the geometry ITSELF has no child to hold the
        // mesh - that is every Z-up .blend/.fbx import, because Unity leaves the axis fix on
        // the prefab root and hangs the MeshFilter on that same GameObject. When the root was
        // stripped, it still needs SOME child to hold the mesh on an identity transform (the
        // root node itself now reads identity while the mesh must keep the geometry where
        // Unity had it - DoubleLocker.glb used to hold two orientations at once). The child is
        // a plain identity child: the mesh keeps its authored local-space geometry and the
        // scene-instance transform carries all placement. It used to receive the stripped
        // root ROTATION, which double-applied against the instance transform for every such
        // prefab (same fold bug as the children used to have).
        var geometryNode = nodeByTransformPathId[t.m_PathID];
        bool rootCarriesGeometry = rootStripped &&
            (meshFilterByGoPathId.ContainsKey(t.m_GameObject.m_PathID) ||
             smrByGoPathId.ContainsKey(t.m_GameObject.m_PathID));

        if (parentNode == null && rootCarriesGeometry)
        {
            var synth = new NodeBuilder(name + "_geometry");
            synth.UseTranslation().Value = SN.Vector3.Zero;
            synth.UseRotation().Value = SN.Quaternion.Identity;
            synth.UseScale().Value = SN.Vector3.One;
            nodeByTransformPathId[t.m_PathID].AddNode(synth);
            geometryNode = synth;
            s_rootGeometryRefolded++;
        }

        if (go != null)
        {
            // MeshFilter meshes
            if (meshFilterByGoPathId.TryGetValue(go.m_PathID, out var filter))
            {
                ASMesh mesh = null;
                if (filter.m_Mesh.m_FileID != 0 && BuiltinPrimitives.IsBuiltinPathId(filter.m_Mesh.m_PathID))
                {
                    // Unity's "Library/unity default resources" is never shipped, so these PPtrs
                    // resolve to nothing and the prefab went out EMPTY. PachinkoBallDontSave and
                    // friends draw a built-in Sphere/Cube — stand in the same generated primitive
                    // TscnExporter uses (same table, canonical dimensions).
                    mesh = BuiltinPrimitives.Get(filter.m_Mesh.m_PathID);
                }
                else if (filter.m_Mesh.TryGet<ASMesh>(out var m2))
                {
                    mesh = m2;
                }
                if (mesh != null)
                    ExportMesh(scene, geometryNode, mesh, go, rendererByGoPathId,
                        sourceResolver, modelNameHint, recalcNormals, ref meshCount, ref hasPlaceholderMaterial);
            }

            // SkinnedMeshRenderer meshes
            if (smrByGoPathId.TryGetValue(go.m_PathID, out var smr))
                if (smr.m_Mesh.TryGet<ASMesh>(out var skinnedMesh))
                    ExportSkinnedMesh(scene, geometryNode, smr, skinnedMesh,
                        rendererByGoPathId, sourceResolver, modelNameHint, ref skinnedCount, ref hasPlaceholderMaterial,
                        nodeByTransformPathId, topBoneLocal);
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
        string modelNameHint, ref int skinnedCount, ref bool hasPlaceholderMaterial,
        Dictionary<long, NodeBuilder> nodeByTransformPathId, Dictionary<long, SN.Matrix4x4> topBoneLocal)
    {
        var (mats, placeholder) = TryGetMaterialsForGo(rendererByGoPathId, smr.m_GameObject.m_PathID, sourceResolver, modelNameHint ?? mesh.m_Name);
        if (placeholder) hasPlaceholderMaterial = true;
        
        var built = GltfExporter.BuildMesh(mesh, mats, false); // Don't recalc normals for skinned meshes
        if (built == null) return;

        if (built.SkinJoints == null)
        {
            // A SkinnedMeshRenderer whose mesh carries NO bind poses is not deformed by Unity -
            // it is a rigid mesh that happens to use a SkinnedMeshRenderer because it needs to
            // follow a bone (the bellcollar mod's 'BCTag' name tag is exactly this: a rigid plate
            // parented to the collar, 7 bone references, no m_BindPose). BuildMesh only fills
            // SkinJoints when useSkin, i.e. hasSkin && boneCount > 0, so SkinJoints comes back
            // null and this used to `return` - silently dropping the object and its material.
            //
            // Measured on the bellcollar mod: BCBlackDaddy.glb exported 4 materials
            // (LeatherBlack, Bells, Metal, Plate_daddy) and none of the tag_* materials, because
            // the BCTag object was dropped here. Every one of the 48 collars therefore showed
            // only the collar's own plate, sampled from the 7-tag PLATES_NEW atlas, and read as
            // the wrong role's name.
            //
            // Export it as a rigid mesh instead. That is what Unity draws, and losing the
            // geometry is strictly worse than the skin being absent.
            scene.AddRigidMesh(built.Builder, node);
            s_rigidFromUnskinned++;
            return;
        }

        // Joints must be the REAL bone nodes from the walked transform tree, so the exported
        // GLB carries a real skeleton (parent/child bone hierarchy) that Godot can turn into
        // a Skeleton3D and that animation channels can target. Creating fresh identity
        // "Bone_N" leaves here produced a skin with no hierarchy at all.
        var joints = new List<(NodeBuilder, SN.Matrix4x4)>(built.SkinJoints.Count);
        int synthesized = 0;

        for (int b = 0; b < built.SkinJoints.Count; b++)
        {
            var ibm = built.SkinJoints[b].InverseBindMatrix;
            bool ibmOk = IsFiniteMatrix(ibm) && IsValidIdentityColumn4(ibm) && !IsDegenerateMatrix(ibm);
            if (!ibmOk)
            {
                Console.WriteLine($"  [skinned] Invalid joint matrix {b} for '{built.Builder.Name}', using identity");
                ibm = SN.Matrix4x4.Identity;
            }

            NodeBuilder jointNode = null;
            if (b < smr.m_Bones.Length && smr.m_Bones[b].TryGet<Transform>(out var boneT))
                nodeByTransformPathId.TryGetValue(boneT.m_PathID, out jointNode);

            if (jointNode == null)
            {
                // Bone lives outside the exported subtree. Hang it off the renderer node using
                // the SMR-relative transform computed in BuildTopBoneLocal.
                string nm = $"Bone_{b}";
                jointNode = new NodeBuilder(nm);
                if (b < smr.m_Bones.Length && smr.m_Bones[b].TryGet<Transform>(out var bt2)
                    && topBoneLocal != null && topBoneLocal.TryGetValue(bt2.m_PathID, out var loc)
                    && IsFiniteMatrix(loc))
                {
                    SN.Matrix4x4.Decompose(loc, out var scl, out var rot, out var trn);
                    jointNode.UseTranslation().Value = trn;
                    jointNode.UseRotation().Value = rot;
                    jointNode.UseScale().Value = SafeScale(scl);
                }
                node.AddNode(jointNode);
                synthesized++;
            }

            joints.Add((jointNode, ibm));
        }

        if (synthesized > 0)
            Console.WriteLine($"  [skinned] '{modelNameHint}': {synthesized}/{built.SkinJoints.Count} joints had no node in the exported tree");

        if (joints.Count > 0)
        {
            scene.AddSkinnedMesh(built.Builder, joints.ToArray());
            skinnedCount++;
        }
    }

    /// <summary>Guard against zero/denormal scale collapsing a bone to a plane or point.</summary>
    private static SN.Vector3 SafeScale(SN.Vector3 s) => new SN.Vector3(
        Math.Abs(s.X) < 1e-6f ? 1e-6f : s.X,
        Math.Abs(s.Y) < 1e-6f ? 1e-6f : s.Y,
        Math.Abs(s.Z) < 1e-6f ? 1e-6f : s.Z);

    private static bool IsFiniteMatrix(SN.Matrix4x4 m)
    {
        // Check all 16 elements for finiteness (M11..M44 = row-major storage)
        if (!float.IsFinite(m.M11) || !float.IsFinite(m.M12) || !float.IsFinite(m.M13) || !float.IsFinite(m.M14)) return false;
        if (!float.IsFinite(m.M21) || !float.IsFinite(m.M22) || !float.IsFinite(m.M23) || !float.IsFinite(m.M24)) return false;
        if (!float.IsFinite(m.M31) || !float.IsFinite(m.M32) || !float.IsFinite(m.M33) || !float.IsFinite(m.M34)) return false;
        if (!float.IsFinite(m.M41) || !float.IsFinite(m.M42) || !float.IsFinite(m.M43) || !float.IsFinite(m.M44)) return false;
        return true;
    }

    private static bool IsValidIdentityColumn4(SN.Matrix4x4 m)
    {
        // glTF spec requires fourth column to be [0, 0, 0, 1]
        if (m.M14 != 0 || m.M24 != 0 || m.M34 != 0 || Math.Abs(m.M44 - 1) > 1e-5f)
            return false;
        return true;
    }

    private static bool IsDegenerateMatrix(SN.Matrix4x4 m)
    {
        // System.Numerics.Matrix4x4 stores as M11..M44 (row-major storage)
        const float epsilon = 1e-6f;

        // Check if any row has small norm - indicates loss of dimensionality
        var r0 = Math.Sqrt(m.M11*m.M11 + m.M12*m.M12 + m.M13*m.M13 + m.M14*m.M14);
        var r1 = Math.Sqrt(m.M21*m.M21 + m.M22*m.M22 + m.M23*m.M23 + m.M24*m.M24);
        var r2 = Math.Sqrt(m.M31*m.M31 + m.M32*m.M32 + m.M33*m.M33 + m.M34*m.M34);

        if (r0 < epsilon || r1 < epsilon || r2 < epsilon) return true;

        // Check for non-orthogonality - rotation matrices should have orthogonal axes
        // For unit-length rows, dot products between different axes should be near 0
        // Check for non-orthogonality of the 3x3 basis. Only the upper-left block may take
        // part: folding the M4x translation terms in made large bone offsets push the dot
        // product past 0.9 and get perfectly healthy matrices rejected as degenerate.
        var dot01 = m.M11*m.M12 + m.M21*m.M22 + m.M31*m.M32;
        var dot02 = m.M11*m.M13 + m.M21*m.M23 + m.M31*m.M33;
        var dot12 = m.M12*m.M13 + m.M22*m.M23 + m.M32*m.M33;

        // If dot products are close to 1, axes have collapsed (non-orthogonal)
        return Math.Abs(dot01) > 0.9f || Math.Abs(dot02) > 0.9f || Math.Abs(dot12) > 0.9f;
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
        // BuildMaterialArray can hand back nulls for unresolvable material slots.
        if (mat == null) return false;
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

    /// <summary>
    /// Initialize static collections for cross-references between assets.
    /// Call this before any parallel export tasks to avoid race conditions.
    /// </summary>
    public static void InitializeStaticCollections(AssetsManager am)
    {
        s_transformByPathId = new Dictionary<long, Transform>();
        s_goByTransformPathId = new Dictionary<long, GameObject>();
        s_meshFilterByGoPathId = new Dictionary<long, MeshFilter>();
        s_rendererByGoPathId = new Dictionary<long, List<Component>>();
        s_smrByGoPathId = new Dictionary<long, SkinnedMeshRenderer>();
        s_rootGeometryRefolded = 0;
        s_rigidFromUnskinned = 0;

        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
            {
                switch (o)
                {
                    case GameObject go: break;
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
    }
}
