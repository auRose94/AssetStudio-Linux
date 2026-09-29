// TestCLI/ExportDiag.cs
//
// Read-only audit of a scene bundle. Answers, with numbers, the questions that the
// GLB/TSCN exporters currently guess at:
//
//   1. Which component types actually carry renderable geometry (and which are ignored)?
//   2. For static-batched ("Combined Mesh") renderers, what is the StaticBatchRoot world
//      matrix? (identity assumption in SceneExporter is only valid if it always is)
//   3. How many GameObjects are prefab instances, and do their GLBs exist on disk?
//   4. How much geometry is silently dropped (baked mesh + no prefab fallback)?
//   5. For skinned meshes: are bones reachable in the scene walk, and are the "top" bones'
//      real parents present (the case that double-transforms them)?
//   6. Duplicate node paths (crashes PrefabExporter's ToDictionary).
//
// Usage: TestCLI --export-diag <scene_bundle> [--prefabs DIR]

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio;
using ASMesh = AssetStudio.Mesh;

class ExportDiag
{
    public static void Run(string sceneBundle, string prefabsDir)
    {
        var am = new AssetsManager();
        am.LoadFiles(sceneBundle);
        // Objects that belong to the file under audit (vs. the sibling bundles we also load
        // purely to resolve cross-file PPtrs).
        var subjectFiles = new HashSet<SerializedFile>(am.assetsFileList);
        var subjectNames = string.Join(",", subjectFiles.Select(f => f.fileName));
        var dir = Path.GetDirectoryName(Path.GetFullPath(sceneBundle));
        foreach (var s in new[]
        {
            "default.meshes_assets_all.bundle", "default.materials_assets_all.bundle",
            "default.prefabs_assets_all.bundle", "mainmap_assets_all.bundle",
        })
        {
            var p = Path.Combine(dir, s);
            if (File.Exists(p)) { try { am.LoadFiles(p); } catch { } }
        }

        // ------------------------------------------------------------- index
        var goByPid = new Dictionary<long, GameObject>();
        var trByPid = new Dictionary<long, Transform>();
        var nameOfTr = new Dictionary<long, string>();
        var renderers = new List<Renderer>();
        var smrByGo = new Dictionary<long, SkinnedMeshRenderer>();
        var mfMeshByGo = new Dictionary<long, ASMesh>();
        var colliderMeshByGo = new Dictionary<long, ASMesh>();
        var colliderRaw = new Dictionary<long, (long fileId, long pathId, bool convex)>();
        var typeCensus = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var f in am.assetsFileList)
        {
            if (!subjectFiles.Contains(f)) continue;
            foreach (var o in f.Objects)
            {
                if (o is GameObject go) goByPid[go.m_PathID] = go;
                else if (o is Transform t)
                {
                    trByPid[t.m_PathID] = t;
                    t.m_GameObject.TryGet<GameObject>(out var g);
                    nameOfTr[t.m_PathID] = g?.m_Name ?? $"t{t.m_PathID}";
                }
                else if (o is MeshFilter mf && mf.m_GameObject.TryGet<GameObject>(out var gf)
                         && mf.m_Mesh.TryGet<ASMesh>(out var m) && m != null)
                    mfMeshByGo[gf.m_PathID] = m;
                else if (o is SkinnedMeshRenderer smr && smr.m_GameObject.TryGet<GameObject>(out var gs))
                    smrByGo[gs.m_PathID] = smr;
                // NB: SkinnedMeshRenderer IS a Renderer, so the SMR test must come first.
                else if (o is Renderer r) renderers.Add(r);
                else if (o is MeshCollider mc && mc.m_GameObject.TryGet<GameObject>(out var gc))
                {
                    colliderRaw[gc.m_PathID] = (mc.m_Mesh.m_FileID, mc.m_Mesh.m_PathID, mc.m_Convex);
                    if (mc.m_Mesh.TryGet<ASMesh>(out var cm) && cm != null && cm.m_VertexCount > 0)
                        colliderMeshByGo[gc.m_PathID] = cm;
                }

                var tn = o?.GetType().Name;
                if (tn != null) typeCensus[tn] = typeCensus.GetValueOrDefault(tn) + 1;
            }
        }

        // ------------------------------------------- 1. component census
        Console.WriteLine($"=== AUDIT OF: {subjectNames} ===");
        Console.WriteLine();
        Console.WriteLine("=== 0a. PATHID COLLISIONS (pathIDs are FILE-scoped) ===");
        {
            // The exporters index objects into Dictionary<long, ...> keyed by bare m_PathID
            // across every loaded SerializedFile. Where two files reuse a pathID the later
            // one silently overwrites the earlier, so lookups return the wrong object.
            foreach (var kind in new[] { "GameObject", "Transform", "MeshFilter", "MeshRenderer", "SkinnedMeshRenderer" })
            {
                var perFile = new Dictionary<(int, long), int>();   // (fileIdx, pathId) -> n
                var collisions = new HashSet<long>();
                int fi = 0;
                foreach (var f in am.assetsFileList)
                {
                    fi++;
                    foreach (var o in f.Objects)
                    {
                        if (o?.GetType().Name != kind) continue;
                        var pid = (long)o.m_PathID;
                        perFile[(fi, pid)] = 0;
                        collisions.Add(pid);
                    }
                }
                int distinct = perFile.Keys.Select(k => k.Item2).Distinct().Count();
                int totalEntries = perFile.Count;
                int collided = perFile.Keys.Select(k => k.Item2).Distinct()
                    .Count(pid => perFile.Keys.Count(k => k.Item2 == pid) > 1);
                Console.WriteLine($"  {kind,-22} entries={totalEntries,6}  distinctPathIds={distinct,6}  " +
                                  $"COLLIDING={collided,6}  <-- Dictionary<long,...> loses {(totalEntries - distinct),6}");
            }
            // concrete damage for GameObject, which every exporter keys by pathID
            var goSeen = new Dictionary<long, string>();
            int goDup = 0, goTotalSeen = 0;
            foreach (var f in am.assetsFileList)
                foreach (var o in f.Objects)
                {
                    if (o is not GameObject g) continue;
                    goTotalSeen++;
                    var k = $"{f.fileName}#{g.m_PathID}";
                    if (goSeen.TryGetValue(g.m_PathID, out var prev))
                    {
                        goDup++;
                        if (goDup <= 4)
                            Console.WriteLine($"     collision: pathID {g.m_PathID}: '{prev}' vs '{k}' names " +
                                              $"'{g.m_Name}'");
                    }
                    else goSeen[g.m_PathID] = k;
                }
            Console.WriteLine($"  GameObjects scanned across ALL loaded files: {goTotalSeen}, " +
                              $"pathID collisions: {goDup}");
        }

        Console.WriteLine();
        Console.WriteLine("=== 0. MESHFILTER PPtr RESOLUTION FORENSICS (subject file only) ===");
        {
            int total = 0, resolved = 0, zeroPath = 0, extUnresolved = 0, nullMesh = 0, zeroVerts = 0;
            var fileIdHist = new Dictionary<long, int>();
            var fileIdResolved = new Dictionary<long, int>();
            var loadedNames = new HashSet<string>(am.assetsFileList.Select(x => x.fileName));
            foreach (var f in am.assetsFileList)
            {
                if (!subjectFiles.Contains(f)) continue;
                foreach (var o in f.Objects)
                {
                    if (o is not MeshFilter mf) continue;
                    total++;
                    var ptr = mf.m_Mesh;
                    fileIdHist[ptr.m_FileID] = fileIdHist.GetValueOrDefault(ptr.m_FileID) + 1;
                    if (ptr.m_PathID == 0) { zeroPath++; continue; }
                    if (ptr.TryGet<ASMesh>(out var mm) && mm != null)
                    {
                        resolved++;
                        fileIdResolved[ptr.m_FileID] = fileIdResolved.GetValueOrDefault(ptr.m_FileID) + 1;
                        if (mm.m_VertexCount == 0) zeroVerts++;
                    }
                    else if (ptr.m_FileID != 0) extUnresolved++;
                    else nullMesh++;
                }
            }
            Console.WriteLine($"  MeshFilters: {total}");
            Console.WriteLine($"    resolved to a Mesh:   {resolved}  ({100.0 * resolved / Math.Max(1, total):F1}%)");
            Console.WriteLine($"    m_PathID == 0:        {zeroPath}");
            Console.WriteLine($"    ext (fileID!=0) unresolved: {extUnresolved}");
            Console.WriteLine($"    local unresolved:     {nullMesh}");
            Console.WriteLine($"    resolved but 0 verts: {zeroVerts}");
            Console.WriteLine($"  loaded asset files ({loadedNames.Count}):");
            foreach (var n in loadedNames.Take(12)) Console.WriteLine($"    {n}");
            Console.WriteLine("  MeshFilter m_FileID histogram (fileID -> count / resolved):");
            foreach (var kv in fileIdHist.OrderByDescending(k => k.Value).Take(12))
            {
                string fn = kv.Key == 0 ? "(self)" : ResolveFileName(am, kv.Key);
                Console.WriteLine($"    fileID {kv.Key,4}  n={kv.Value,6}  resolved={fileIdResolved.GetValueOrDefault(kv.Key),6}  {fn}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("=== 1. RENDERABLE COMPONENT CENSUS ===");
        var relevant = new[] { "MeshRenderer", "SkinnedMeshRenderer", "MeshFilter", "ParticleSystemRenderer",
            "LineRenderer", "TrailRenderer", "SpriteRenderer", "Terrain", "LODGroup", "MonoBehaviour",
            "PrefabInstance", "Mesh", "Material", "Animator" };
        foreach (var k in relevant)
            Console.WriteLine($"  {k,-24} {typeCensus.GetValueOrDefault(k, 0)}");

        // --------------------------------- 2. static batching truth table
        Console.WriteLine();
        Console.WriteLine("=== 2. STATIC BATCHING (Combined Mesh) ===");
        var batchGroups = new Dictionary<string, (int n, string rootName, bool rootFound, bool rootIdentity, string goName)>();
        int batchedRenderers = 0, batchRootNull = 0;
        var rootPtrHist = new Dictionary<string, int>(StringComparer.Ordinal);
        // Unity embeds the static-batch root's GameObject name in the baked mesh name:
        //   "Combined Mesh (root: <name>)"   -> geometry lives in <name>'s space.
        var trByName = new Dictionary<string, List<long>>(StringComparer.Ordinal);
        foreach (var kv in nameOfTr)
        {
            if (!trByName.TryGetValue(kv.Value, out var l)) trByName[kv.Value] = l = new List<long>();
            l.Add(kv.Key);
        }
        var wCache = new Dictionary<long, float[]>();

        foreach (var r in renderers)
        {
            var rgo = r.m_GameObject.TryGet<GameObject>(out var rg) ? rg : null;
            if (!mfMeshByGo.TryGetValue(rgo?.m_PathID ?? -1, out var m)) continue;
            if (m.m_Name == null || !m.m_Name.StartsWith("Combined Mesh")) continue;
            batchedRenderers++;
            var pk = $"fileID={r.m_StaticBatchRoot.m_FileID} pathID={r.m_StaticBatchRoot.m_PathID}";
            rootPtrHist[pk] = rootPtrHist.GetValueOrDefault(pk) + 1;

            var rootName = ParseBatchRootName(m.m_Name);
            if (string.IsNullOrEmpty(rootName) || !trByName.TryGetValue(rootName, out var cands) || cands.Count == 0)
            { batchRootNull++; continue; }

            var w = WorldMatrix(trByPid, cands[0], wCache);
            var identity = IsIdentity(w);
            var key = m.m_Name;
            if (!batchGroups.TryGetValue(key, out var g))
                batchGroups[key] = (0, rootName, true, identity, rgo?.m_Name);
            batchGroups[key] = (g.n + 1, g.rootName, true, identity, g.goName);
        }
        Console.WriteLine($"  renderers on 'Combined Mesh': {batchedRenderers}");
        Console.WriteLine($"  of those, StaticBatchRoot PPtr unresolved (pathID==0): {rootPtrHist.Where(k => k.Key.EndsWith("pathID=0")).Sum(k => k.Value)}");
        Console.WriteLine($"  batch root name from mesh name NOT found in scene: {batchRootNull}");
        Console.WriteLine("  StaticBatchRoot PPtr values (top 6):");
        foreach (var kv in rootPtrHist.OrderByDescending(k => k.Value).Take(6))
            Console.WriteLine($"    {kv.Value,6}x  {kv.Key}");
        Console.WriteLine($"  distinct combined meshes: {batchGroups.Count}");
        Console.WriteLine("  batch-root names requested vs. transforms present in scene:");
        var wantRoots = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in renderers)
        {
            if (!r.m_GameObject.TryGet<GameObject>(out var rg0)) continue;
            if (!mfMeshByGo.TryGetValue(rg0.m_PathID, out var m0)) continue;
            if (m0.m_Name == null || !m0.m_Name.StartsWith("Combined Mesh")) continue;
            var rn = ParseBatchRootName(m0.m_Name);
            if (rn != null) wantRoots[rn] = wantRoots.GetValueOrDefault(rn) + 1;
        }
        foreach (var kv in wantRoots.OrderByDescending(k => k.Value).Take(8))
            Console.WriteLine($"    want '{kv.Key}' x{kv.Value,5}  present={trByName.ContainsKey(kv.Key)}");
        Console.WriteLine("    scene-ish transform names present: " +
            string.Join(", ", trByName.Keys.Where(n => n != null &&
                n.IndexOf("scene", StringComparison.OrdinalIgnoreCase) >= 0).Take(8)));
        int nonIdentity = batchGroups.Count(g => !g.Value.rootIdentity);
        Console.WriteLine($"  batches whose root is NOT identity: {nonIdentity}   <-- identity TRS is WRONG for these");
        Console.WriteLine("  worst offenders (most renderers collapsed into one batch):");
        foreach (var kv in batchGroups.OrderByDescending(k => k.Value.n).Take(8))
            Console.WriteLine($"    {kv.Value.n,5} renderers -> '{kv.Key}' root='{kv.Value.rootName}' identity={kv.Value.rootIdentity} go='{kv.Value.goName}'");

        // ------------------------------------------- 3. prefab match rate
        Console.WriteLine();
        Console.WriteLine("=== 3. PREFAB INSTANCE MATCH RATE ===");
        var prefabGlb = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(prefabsDir))
            foreach (var f in Directory.EnumerateFiles(prefabsDir, "*.glb"))
                prefabGlb.Add(Path.GetFileNameWithoutExtension(f));
        Console.WriteLine($"  prefab GLBs on disk ({prefabsDir}): {prefabGlb.Count}");

        int goTotal = 0, goWithMesh = 0, bakedNoPrefab = 0, plainMesh = 0, bakedAsPrefab = 0;
        var missNames = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kv in mfMeshByGo)
        {
            goTotal++;
            var m = kv.Value;
            var tf = goByPid.TryGetValue(kv.Key, out var g) ? g.m_Transform : null;
            if (tf == null) continue;
            nameOfTr.TryGetValue(tf.m_PathID, out var goName);
            bool baked = m.m_Name != null && m.m_Name.StartsWith("Combined Mesh");
            string key = StripSuffix(goName);
            bool hasPrefab = key.Length > 0 && prefabGlb.Contains(key);

            if (baked) { if (hasPrefab) bakedAsPrefab++; else { bakedNoPrefab++; missNames[key] = missNames.GetValueOrDefault(key) + 1; } }
            else { goWithMesh++; plainMesh++; }
        }
        Console.WriteLine($"  GameObjects with a resolvable MeshFilter mesh: {goTotal}");
        Console.WriteLine($"    non-baked meshes:            {plainMesh}  (exported individually)");
        Console.WriteLine($"    baked, prefab GLB matched:   {bakedAsPrefab}  (substituted)");
        Console.WriteLine($"    baked, NO prefab match:      {bakedNoPrefab}  <-- TscnExporter emits EMPTY container, geometry LOST");
        Console.WriteLine("  top baked-without-prefab names (geometry silently dropped):");
        foreach (var kv in missNames.OrderByDescending(k => k.Value).Take(12))
            Console.WriteLine($"    {kv.Value,5}x '{kv.Key}'");

        // ------------------------------------------- 3b. MeshCollider recovery
        Console.WriteLine();
        Console.WriteLine("=== 3b. MESHCOLLIDER RECOVERY (original unbaked mesh) ===");
        {
            int total = colliderRaw.Count, resolved = 0, zeroPath = 0;
            int convex = 0;
            var byFile = new Dictionary<long, int>();
            var nameSample = new List<string>();
            foreach (var kv in colliderRaw)
            {
                if (kv.Value.pathId == 0) zeroPath++;
                if (kv.Value.convex) convex++;
                byFile[kv.Value.fileId] = byFile.GetValueOrDefault(kv.Value.fileId) + 1;
                if (colliderMeshByGo.ContainsKey(kv.Key)) resolved++;
            }
            Console.WriteLine($"  MeshColliders (subject file): {total}");
            Console.WriteLine($"    m_Mesh pathID == 0:        {zeroPath}");
            Console.WriteLine($"    convex:                    {convex}");
            Console.WriteLine($"    resolved to Mesh w/ verts: {resolved}" +
                              (total > 0 ? $"  ({100.0 * resolved / total:F1}%)  <-- layout valid if high" : ""));
            Console.WriteLine("    m_FileID histogram: " + string.Join(", ",
                byFile.OrderByDescending(k => k.Value).Select(k => $"{k.Key}:{k.Value}")));

            // How many of the currently-DROPPED baked objects can be recovered?
            int bakedDropped = 0, recoverable = 0;
            var recoverNames = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kv in mfMeshByGo)
            {
                var m = kv.Value;
                if (m.m_Name == null || !m.m_Name.StartsWith("Combined Mesh")) continue;
                var t = goByPid.TryGetValue(kv.Key, out var g) ? g.m_Transform : null;
                if (t == null) continue;
                nameOfTr.TryGetValue(t.m_PathID, out var goName);
                var key = StripSuffix(goName);
                if (key.Length > 0 && prefabGlb.Contains(key)) continue;   // already substituted
                bakedDropped++;
                if (colliderMeshByGo.TryGetValue(kv.Key, out var cmesh))
                {
                    recoverable++;
                    var cn = cmesh.m_Name ?? "?";
                    recoverNames[cn] = recoverNames.GetValueOrDefault(cn) + 1;
                    if (nameSample.Count < 10) nameSample.Add($"'{goName}' -> '{cn}' ({cmesh.m_VertexCount}v)");
                }
            }
            Console.WriteLine($"  baked objects currently DROPPED: {bakedDropped}");
            Console.WriteLine($"    recoverable via MeshCollider: {recoverable}" +
                              (bakedDropped > 0 ? $"  ({100.0 * recoverable / bakedDropped:F1}%)" : ""));
            foreach (var s in nameSample) Console.WriteLine($"      {s}");
        }

        // --------------------------------------- 5. skinned mesh bone audit
        Console.WriteLine();
        Console.WriteLine("=== 4. SKINNED MESH STATE (why does a skin not get built?) ===");
        {
            // Replicates GltfExporter.BuildMesh's gating exactly, per skinned mesh, so we can see
            // which of the three conditions fails instead of guessing.
            int smrSeen = 0, meshNull = 0, skinNull = 0, skinLenBad = 0, bindZero = 0, skinOK = 0;
            var fails = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kv in smrByGo)
            {
                var s2 = kv.Value;
                if (!s2.m_Mesh.TryGet<ASMesh>(out var m) || m == null) { meshNull++; continue; }
                smrSeen++;
                bool hasSkin = m.m_Skin != null && m.m_Skin.Length == m.m_VertexCount;
                int boneCount = hasSkin ? (m.m_BindPose?.Length ?? 0) : 0;
                bool useSkin = hasSkin && boneCount > 0;

                if (m.m_Skin == null) { skinNull++; fails["m_Skin null (no blend channels)"] = fails.GetValueOrDefault("m_Skin null (no blend channels)") + 1; }
                else if (m.m_Skin.Length != m.m_VertexCount) { skinLenBad++; fails[$"m_Skin len {m.m_Skin.Length} != vtx {m.m_VertexCount}"] = 1; }
                if (hasSkin && boneCount == 0) { bindZero++; fails["m_BindPose empty"] = fails.GetValueOrDefault("m_BindPose empty") + 1; }
                if (useSkin) skinOK++;
            }
            Console.WriteLine($"  SMRs with a resolvable mesh: {smrSeen} (mesh null/unresolved: {meshNull})");
            Console.WriteLine($"    GltfExporter would build a skin for: {skinOK}");
            Console.WriteLine($"    m_Skin == null:            {skinNull}");
            Console.WriteLine($"    m_Skin.Length != vtxCount: {skinLenBad}");
            Console.WriteLine($"    m_BindPose empty:          {bindZero}");
            foreach (var kv in fails.OrderByDescending(k => k.Value).Take(6))
                Console.WriteLine($"      x{kv.Value,-5} {kv.Key}");
        }

        Console.WriteLine("=== 4. SKINNED MESH BONE REACHABILITY ===");
        // transforms reachable from scene roots
        var sceneRoots = trByPid.Values
            .Where(t => t.m_Father.m_PathID == 0 || !trByPid.ContainsKey(t.m_Father.m_PathID)).ToList();
        var reachable = new HashSet<long>();
        var st = new Stack<Transform>(sceneRoots);
        while (st.Count > 0)
        {
            var t = st.Pop();
            if (!reachable.Add(t.m_PathID)) continue;
            if (t.m_Children != null)
                foreach (var c in t.m_Children)
                    if (c.TryGet<Transform>(out var ct)) st.Push(ct);
        }
        Console.WriteLine($"  scene roots: {sceneRoots.Count}, reachable transforms: {reachable.Count} / {trByPid.Count}");

        int smrCount = 0, bonesTotal = 0, bonesReachable = 0, topBones = 0, topParentInTree = 0, topParentMissing = 0;
        int smrAllBonesReachable = 0;
        foreach (var kv in smrByGo)
        {
            var smr = kv.Value;
            if (!smr.m_Mesh.TryGet<ASMesh>(out var sm) || sm == null) continue;
            smrCount++;
            var boneSet = new HashSet<long>();
            foreach (var b in smr.m_Bones) if (b.TryGet<Transform>(out var bt)) boneSet.Add(bt.m_PathID);
            bonesTotal += boneSet.Count;
            int reach = 0;
            foreach (var b in boneSet) if (reachable.Contains(b)) reach++;
            bonesReachable += reach;
            if (reach == boneSet.Count && boneSet.Count > 0) smrAllBonesReachable++;

            foreach (var b in boneSet)
            {
                if (!trByPid.TryGetValue(b, out var bt)) continue;
                bool isTop = !boneSet.Contains(bt.m_Father.m_PathID);
                if (!isTop) continue;
                topBones++;
                if (reachable.Contains(bt.m_Father.m_PathID)) topParentInTree++;
                else if (bt.m_Father.m_PathID == 0) topParentInTree++;   // real root
                else topParentMissing++;
            }
        }
        Console.WriteLine($"  SkinnedMeshRenderers with mesh: {smrCount}");
        {
            // Which bundle do the skinned meshes actually live in? Without this we cannot even
            // load the right file, and every SMR silently exports nothing.
            int smrTotal = 0, smrMeshZero = 0;
            var needFile = new Dictionary<long, int>();
            var needName = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kv in smrByGo)
            {
                var s2 = kv.Value;
                smrTotal++;
                if (s2.m_Mesh.m_PathID == 0) { smrMeshZero++; continue; }
                needFile[s2.m_Mesh.m_FileID] = needFile.GetValueOrDefault(s2.m_Mesh.m_FileID) + 1;
                var cab = ResolveFileName(am, s2.m_Mesh.m_FileID);
                needName[cab] = needName.GetValueOrDefault(cab) + 1;
            }
            Console.WriteLine($"    SMRs indexed: {smrTotal}, m_Mesh pathID==0: {smrMeshZero}");
            Console.WriteLine("    SMR m_Mesh needs (fileID -> count -> external):");
            foreach (var kv in needFile.OrderByDescending(k => k.Value).Take(8))
                Console.WriteLine($"      fileID {kv.Key,3} n={kv.Value,5}  {ResolveFileName(am, kv.Key)}");
        }        Console.WriteLine($"  bones: {bonesTotal}, reachable from scene roots: {bonesReachable} " +
                          $"({100.0 * bonesReachable / Math.Max(1, bonesTotal):F1}%)");
        Console.WriteLine($"  SMRs with ALL bones reachable: {smrAllBonesReachable}/{smrCount}");
        Console.WriteLine($"  'top' bones (father not a bone): {topBones}");
        Console.WriteLine($"    father present in walk (override => DOUBLE TRANSFORM): {topParentInTree}");
        Console.WriteLine($"    father absent from walk  (override is correct):         {topParentMissing}");

        // ------------------------------------- 6. duplicate node paths
        Console.WriteLine();
        Console.WriteLine("=== 5. DUPLICATE NODE PATHS (PrefabExporter ToDictionary crash) ===");
        var paths = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in trByPid.Values)
        {
            var p = BuildPath(trByPid, nameOfTr, t.m_PathID);
            paths[p] = paths.GetValueOrDefault(p) + 1;
        }
        int dups = paths.Count(p => p.Value > 1);
        int dupNodes = paths.Where(p => p.Value > 1).Sum(p => p.Value);
        Console.WriteLine($"  distinct paths: {paths.Count}, paths used >1x: {dups} (covering {dupNodes} transforms)");
        Console.WriteLine($"  => PrefabExporter.ExportAnimations ToDictionary throws on these: {(dupNodes > 0 ? "YES, prefab export aborts" : "no")}");
        foreach (var kv in paths.Where(p => p.Value > 1).OrderByDescending(p => p.Value).Take(6))
            Console.WriteLine($"    {kv.Value,4}x '{kv.Key}'");
    }

    // ----------------------------------------------------------------- helpers
    /// <summary>"Combined Mesh (root: Foo)" -> "Foo". Returns null for other names.</summary>
    static string ParseBatchRootName(string meshName)
    {
        if (string.IsNullOrEmpty(meshName)) return null;
        const string tag = "(root: ";
        int i = meshName.IndexOf(tag, StringComparison.Ordinal);
        if (i < 0) return null;
        int end = meshName.IndexOf(')', i);
        if (end < 0) return null;
        return meshName.Substring(i + tag.Length, end - i - tag.Length);
    }

    static string ResolveFileName(AssetsManager am, long fileId)
    {
        // PPtr fileID indexes into the owning file's external list (1-based); the target
        // SerializedFile must be present in assetsFileList for TryGet to succeed.
        foreach (var f in am.assetsFileList)
        {
            if (f.m_Externals == null) continue;
            int i = 0;
            foreach (var e in f.m_Externals)
            {
                i++;
                if (i == fileId)
                    return am.assetsFileList.Any(x => x.fileName.Equals(e.fileName, StringComparison.OrdinalIgnoreCase))
                        ? e.fileName : e.fileName + "  [NOT LOADED]";
            }
        }
        return "<no external>";
    }

    static string StripSuffix(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var i = name.IndexOf(" (");
        return i > 0 ? name.Substring(0, i) : name;
    }

    static string BuildPath(Dictionary<long, Transform> tr, Dictionary<long, string> names, long pid)
    {
        if (!tr.TryGetValue(pid, out var t)) return "";
        var parts = new List<string>();
        var cur = t;
        int guard = 0;
        while (cur != null && guard++ < 256)
        {
            parts.Add(names.GetValueOrDefault(cur.m_PathID, "t"));
            if (!cur.m_Father.TryGet<Transform>(out var p)) break;
            if (!tr.ContainsKey(p.m_PathID)) break;
            cur = p;
        }
        parts.Reverse();
        return string.Join("/", parts);
    }

    /// <summary>Unity-space world matrix, column-major float[16].</summary>
    static float[] WorldMatrix(Dictionary<long, Transform> tr, long pid, Dictionary<long, float[]> cache)
    {
        if (cache.TryGetValue(pid, out var w)) return w;
        var chain = new List<Transform>();
        var cur = tr.TryGetValue(pid, out var t) ? t : null;
        int guard = 0;
        while (cur != null && guard++ < 256)
        {
            chain.Add(cur);
            if (!cur.m_Father.TryGet<Transform>(out var p) || !tr.ContainsKey(p.m_PathID)) break;
            cur = p;
        }
        w = UnityMat.Identity();
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            var c = chain[i];
            var p = c.m_LocalPosition; var r = c.m_LocalRotation; var s = c.m_LocalScale;
            w = UnityMat.Multiply(w, UnityMat.FromTRS(p.X, p.Y, p.Z, r.X, r.Y, r.Z, r.W, s.X, s.Y, s.Z));
        }
        cache[pid] = w;
        return w;
    }

    static bool IsIdentity(float[] m) =>
        Math.Abs(m[0] - 1) < 1e-4f && Math.Abs(m[5] - 1) < 1e-4f && Math.Abs(m[10] - 1) < 1e-4f &&
        Math.Abs(m[15] - 1) < 1e-4f && Math.Abs(m[1]) < 1e-4f && Math.Abs(m[2]) < 1e-4f && Math.Abs(m[3]) < 1e-4f &&
        Math.Abs(m[4]) < 1e-4f && Math.Abs(m[6]) < 1e-4f && Math.Abs(m[7]) < 1e-4f && Math.Abs(m[8]) < 1e-4f &&
        Math.Abs(m[9]) < 1e-4f && Math.Abs(m[11]) < 1e-4f;
}
