using System;
using System.Collections.Generic;
using System.Linq;
using AssetStudio;

// Debug: show AnimationClip paths vs prefab node paths for AnimatableKobold
class AnimDebug
{
    public static void Run(string bundlePath, string prefabName)
    {
        var am = new AssetsManager();
        // load siblings for cross-refs
        var dir = System.IO.Path.GetDirectoryName(bundlePath);
        foreach (var s in new[]{"default.prefabs_assets_all.bundle","default.meshes_assets_all.bundle"})
        {
            var p = System.IO.Path.Combine(dir, s);
            if (System.IO.File.Exists(p)) am.LoadFiles(p);
        }

        // find prefab root transform
        Transform root = null;
        var transformByPathId = new Dictionary<long, Transform>();
        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
            if (o is Transform t) transformByPathId[t.m_PathID] = t;

        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
        {
            if (o is GameObject go && go.m_Name == prefabName)
            {
                // find its transform via components
                foreach (var c in go.m_Components)
                    if (c.TryGet<Transform>(out var tt)) { root = tt; break; }
            }
        }
        if (root == null) { Console.WriteLine($"prefab {prefabName} not found"); return; }

        // show Animator + Avatar on the prefab GOs
        void ShowAnimators(Transform t)
        {
            if (!t.m_GameObject.TryGet<GameObject>(out var g)) return;
            foreach (var c in g.m_Components)
            {
                if (c.TryGet<Animator>(out var ar))
                {
                    Console.WriteLine($"Animator on {g.m_Name}:");
                    if (ar.m_Avatar.TryGet<Avatar>(out var av))
                    {
                        Console.WriteLine($"  avatar={av.m_Name} tos={av.m_TOS?.Length ?? 0}");
                        if (av.m_TOS != null)
                            foreach (var kv in av.m_TOS.Take(8))
                                Console.WriteLine($"    {kv.Key} -> {kv.Value}");
                    }
                    if (ar.m_Controller.TryGet<AnimatorController>(out var ctl))
                        Console.WriteLine($"  controller={ctl.m_Name} clips={ctl.m_AnimationClips?.Length ?? 0}");
                }
            }
            if (t.m_Children != null)
                foreach (var cp in t.m_Children)
                    if (cp.TryGet<Transform>(out var ch)) ShowAnimators(ch);
        }
        ShowAnimators(root);

        // build node path set from prefab tree
        var nodePaths = new List<string>();
        void Walk(Transform t, string parentPath)
        {
            if (!t.m_GameObject.TryGet<GameObject>(out var g)) return;
            var p = string.IsNullOrEmpty(parentPath) ? g.m_Name : parentPath + "/" + g.m_Name;
            nodePaths.Add(p);
            if (t.m_Children != null)
                foreach (var cp in t.m_Children)
                    if (cp.TryGet<Transform>(out var ch)) Walk(ch, p);
        }
        Walk(root, "");
        Console.WriteLine($"--- prefab node paths ({nodePaths.Count}) ---");
        foreach (var p in nodePaths.Take(40)) Console.WriteLine($"  N: {p}");
        if (nodePaths.Count > 40) Console.WriteLine($"  ... +{nodePaths.Count-40}");

        // build crc map from ALL transforms in loaded files (any hierarchy root)
        var crcMap = new Dictionary<uint, string>();
        void AddCrc(string s)
        {
            var crc = new SevenZip.CRC();
            var b = System.Text.Encoding.UTF8.GetBytes(s);
            crc.Update(b, 0, (uint)b.Length);
            crcMap.TryAdd(crc.GetDigest(), s);
        }
        var allNodePaths = new List<string>();
        foreach (var t in transformByPathId.Values)
        {
            if (!t.m_GameObject.TryGet<GameObject>(out var g)) continue;
            // build path upward through fathers
            var parts = new List<string>();
            Transform cur = t;
            int guard = 0;
            while (cur != null && guard++ < 64)
            {
                if (cur.m_GameObject.TryGet<GameObject>(out var cg)) parts.Insert(0, cg.m_Name);
                if (cur.m_Father.m_PathID == 0 || !transformByPathId.TryGetValue(cur.m_Father.m_PathID, out var par)) break;
                cur = par;
            }
            var full = string.Join("/", parts);
            allNodePaths.Add(full);
        }
        foreach (var p in allNodePaths)
        {
            AddCrc(p);
            var rest = p; int idx;
            while ((idx = rest.IndexOf('/')) >= 0) { rest = rest.Substring(idx+1); AddCrc(rest); }
        }
        Console.WriteLine($"--- crcMap from {allNodePaths.Count} paths across all loaded files ---");

        // dump Avatars' TOS tables
        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
        {
            if (o is Avatar av && av.m_TOS != null && av.m_TOS.Length > 0)
            {
                Console.WriteLine($"--- Avatar {av.m_Name} TOS ({av.m_TOS.Length}) ---");
                foreach (var kv in av.m_TOS.Take(20))
                {
                    var crc = new SevenZip.CRC();
                    var b = System.Text.Encoding.UTF8.GetBytes(kv.Value);
                    crc.Update(b, 0, (uint)b.Length);
                    Console.WriteLine($"  key={kv.Key} compute={crc.GetDigest()} path={kv.Value}");
                }
            }
        }

        // show each clip's paths (generic + streamed CRCs resolved)
        Console.WriteLine($"--- clips ---");
        int shown = 0;
        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
        {
            if (o is not AnimationClip clip) continue;
            var n = clip.m_Name.ToLowerInvariant();
            if (shown++ >= 200) break;
            if (!n.Contains("walk") && !n.Contains("idle") && !n.Contains("bounce") && !n.Contains("run")
                && !n.Contains("wags") && !n.Contains("thrust") && !n.Contains("knot")) continue;

            Console.WriteLine($"clip {clip.m_Name}:  generic={{pos:{clip.m_PositionCurves?.Length ?? 0} rot:{clip.m_RotationCurves?.Length ?? 0} eul:{clip.m_EulerCurves?.Length ?? 0} scale:{clip.m_ScaleCurves?.Length ?? 0}}}");
            foreach (var c in clip.m_PositionCurves ?? Array.Empty<Vector3Curve>()) Console.WriteLine($"  pos path='{c.path}'");
            foreach (var c in clip.m_RotationCurves ?? Array.Empty<QuaternionCurve>()) Console.WriteLine($"  rot path='{c.path}'");
            foreach (var c in clip.m_EulerCurves ?? Array.Empty<Vector3Curve>()) Console.WriteLine($"  eul path='{c.path}'");

            var bindings = clip.m_ClipBindingConstant;
            if (bindings?.genericBindings != null)
            {
                var counts = bindings.genericBindings.GroupBy(b => (b.typeID, b.attribute))
                    .Select(g => $"{g.Key.typeID}/attr{g.Key.attribute}x{g.Count()}");
                Console.WriteLine($"  bindings: {string.Join(" ", counts.Take(20))}{(counts.Count() > 20 ? " ..." : "")}");
                // show transform bindings only
                var avatarMap = new Dictionary<uint, string>();
                foreach (var f2 in am.assetsFileList)
                foreach (var o2 in f2.Objects)
                    if (o2 is Avatar av2 && av2.m_TOS != null)
                        foreach (var kv in av2.m_TOS) avatarMap.TryAdd(kv.Key, kv.Value);
                int shown3 = 0;
                // brute-force: search across all loaded Avatar TOS first, then prefab paths
                var allTos = new Dictionary<uint, string>();
                foreach (var f3 in am.assetsFileList)
                foreach (var o3 in f3.Objects)
                    if (o3 is Avatar av3 && av3.m_TOS != null)
                        foreach (var kv in av3.m_TOS) allTos.TryAdd(kv.Key, kv.Value);
                foreach (var b in bindings.genericBindings)
                {
                    if (b.typeID != ClassIDType.Transform) continue;
                    if (shown3++ >= 24) break;
                    string r = b.path != 0 && allTos.TryGetValue(b.path, out var pp) ? pp : "?";
                    Console.WriteLine($"  TRANSFORM attr={b.attribute} crc={b.path} -> {r}");
                }
            }
            else Console.WriteLine("  (no clip binding constant)");
        }
    }
}
