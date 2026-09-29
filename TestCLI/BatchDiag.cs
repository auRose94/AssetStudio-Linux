using System;
using System.Collections.Generic;
using System.Linq;
using AssetStudio;

/// <summary>
/// Measures how much geometry Unity's static batching actually claims.
///
/// A combined ("Combined Mesh (root: X)") mesh holds one submesh per original renderer, and
/// each MeshRenderer records its own range via m_StaticBatchInfo { firstSubMesh, subMeshCount }.
/// The exporter emits a combined mesh in full, which is only correct if every submesh in it
/// is claimed by some renderer that is actually present in the exported scene.
///
/// This probe reports, per combined mesh, the claimed vs unclaimed submeshes and any
/// renderer with subMeshCount == 0 (Unity gave it no geometry at all).
///
/// Usage: TestCLI --batch-diag &lt;scene_bundle&gt; [bundle_dir]
/// </summary>
public static class BatchDiag
{
    public static void Run(string sceneBundle, string bundleDir)
    {
        var am = new AssetsManager();
        if (!string.IsNullOrEmpty(bundleDir) && System.IO.Directory.Exists(bundleDir))
        {
            var sceneBase = System.IO.Path.GetFileName(sceneBundle);
            var sc = sceneBase.IndexOf("_scenes", StringComparison.OrdinalIgnoreCase);
            if (sc > 0) sceneBase = sceneBase.Substring(0, sc);
            foreach (var name in new[] {
                "default.prefabs_assets_all.bundle", "default.materials_assets_all.bundle",
                "default.textures_assets_all.bundle", "default.meshes_assets_all.bundle",
                sceneBase + "_assets_all.bundle" })
            {
                var p = System.IO.Path.Combine(bundleDir, name);
                if (System.IO.File.Exists(p)) am.LoadFiles(p);
            }
        }
        am.LoadFiles(sceneBundle);

        var subject = am.assetsFileList
            .Where(f => f.Objects != null && f.Objects.Count > 0)
            .OrderByDescending(f => f.Objects.Count)
            .FirstOrDefault();
        if (subject == null) { Console.WriteLine("no objects loaded"); return; }
        Console.WriteLine($"[batch-diag] subject {subject.fileName}  objects={subject.Objects.Count}");

        // mesh pathID -> submesh count, for combined meshes only
        var combined = new Dictionary<long, (string name, int subMeshes)>();
        foreach (var o in subject.Objects)
        {
            if (o is Mesh m && m.m_Name != null && m.m_Name.StartsWith("Combined Mesh"))
                combined[m.m_PathID] = (m.m_Name, m.m_SubMeshes?.Length ?? 0);
        }
        Console.WriteLine($"[batch-diag] combined meshes in this file: {combined.Count}");

        // claimed submeshes per combined mesh
        var claimed = new Dictionary<long, SortedSet<int>>();
        var zeroCount = new List<string>();
        int batched = 0;
        foreach (var o in subject.Objects)
        {
            if (!(o is MeshRenderer mr)) continue;
            var sbi = mr.m_StaticBatchInfo;
            if (sbi == null) continue;
            if (sbi.subMeshCount == 0)
            {
                // Unity gave this renderer no geometry at all. The base Renderer has no
                // m_Name, so identify it through its GameObject.
                string who = "?";
                if (mr.m_GameObject.TryGet<GameObject>(out var zgo) && zgo != null)
                    who = zgo.m_Name ?? "?";
                zeroCount.Add(who);
                continue;
            }

            // The concrete MeshRenderer carries the mesh pointer, not the abstract base, and
            // in a combined-mesh GameObject the MeshFilter next to it is what names the blob.
            AssetStudio.Mesh m = null;
            if (mr.m_GameObject.TryGet<GameObject>(out var mrGo) && mrGo != null)
            {
                foreach (var comp in mrGo.m_Components)
                    if (comp.TryGet<MeshFilter>(out var mfp)
                        && mfp.m_Mesh.TryGet<Mesh>(out var mm0) && mm0 != null)
                    { m = mm0; break; }
            }
            if (m == null) continue;
            if (!combined.ContainsKey(m.m_PathID)) continue;
            batched++;
            if (!claimed.TryGetValue(m.m_PathID, out var set))
                claimed[m.m_PathID] = set = new SortedSet<int>();
            for (int i = 0; i < sbi.subMeshCount; i++) set.Add(sbi.firstSubMesh + i);
        }

        Console.WriteLine($"[batch-diag] batched renderers: {batched}   with subMeshCount==0: {zeroCount.Count}");
        if (zeroCount.Count > 0)
            Console.WriteLine($"             e.g. {string.Join(", ", zeroCount.Take(6))}");

        // The case that actually matters for the exporter: a renderer that REFERENCES a
        // combined mesh but claims ZERO submeshes. The exporter's "first renderer to touch a
        // combined blob emits it whole" rule would wrongly attribute geometry to it.
        int refsCombinedNoClaim = 0;
        var offenders = new List<string>();
        foreach (var o in subject.Objects)
        {
            if (!(o is MeshRenderer mr2)) continue;
            var sbi2 = mr2.m_StaticBatchInfo;
            if (sbi2 == null || sbi2.subMeshCount != 0) continue;
            if (!mr2.m_GameObject.TryGet<GameObject>(out var go2) || go2 == null) continue;
            AssetStudio.Mesh cm = null;
            foreach (var comp in go2.m_Components)
                if (comp.TryGet<MeshFilter>(out var mfp2)
                    && mfp2.m_Mesh.TryGet<Mesh>(out var mm2) && mm2 != null)
                { cm = mm2; break; }
            if (cm != null && cm.m_Name != null && cm.m_Name.StartsWith("Combined Mesh"))
            {
                refsCombinedNoClaim++;
                if (offenders.Count < 8) offenders.Add(go2.m_Name + " -> " + cm.m_Name);
            }
        }
        Console.WriteLine($"[batch-diag] renderers referencing a COMBINED mesh but claiming 0 submeshes: " +
                          $"{refsCombinedNoClaim}   <-- these get phantom geometry under the current rule");
        foreach (var x in offenders) Console.WriteLine($"             {x}");

        int totalSub = 0, totalClaimed = 0, meshesWithGaps = 0, meshesOverclaimed = 0;
        var worst = new List<(string name, int sub, int claimed, int over)>();
        foreach (var kv in combined)
        {
            string name = kv.Value.name;
            int subCount = kv.Value.subMeshes;
            totalSub += subCount;
            var set = claimed.TryGetValue(kv.Key, out var s) ? s : new SortedSet<int>();
            totalClaimed += set.Count;
            if (set.Count < subCount) meshesWithGaps++;
            // renderers claiming a submesh the mesh does not have
            int over = set.Count(s => s >= subCount);
            if (over > 0) meshesOverclaimed++;
            if (set.Count != subCount || over > 0)
                worst.Add((name, subCount, set.Count, over));
        }

        Console.WriteLine();
        Console.WriteLine($"  combined meshes:            {combined.Count}");
        Console.WriteLine($"  total submeshes:            {totalSub}");
        Console.WriteLine($"  distinct submeshes claimed: {totalClaimed}");
        Console.WriteLine($"  meshes with UNCLAIMED submeshes: {meshesWithGaps}" +
                          (meshesWithGaps > 0 ? "   <-- emitting them whole adds invisible geometry" : ""));
        Console.WriteLine($"  meshes with out-of-range claims: {meshesOverclaimed}");

        if (worst.Count > 0)
        {
            Console.WriteLine("\n  --- meshes whose claimed set != their submesh count ---");
            foreach (var w in worst.OrderByDescending(x => x.sub - x.claimed).Take(12))
                Console.WriteLine($"    {w.name,-42} submeshes={w.sub,4} claimed={w.claimed,4} outOfRange={w.over}");
        }
    }
}
