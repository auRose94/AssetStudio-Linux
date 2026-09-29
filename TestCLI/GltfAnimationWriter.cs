// TestCLI/GltfAnimationWriter.cs
//
// Writes glTF animations onto an already-built ModelRoot.
//
// SharpGLTF's SceneBuilder.ToGltf2 has NO animation stage in this version (AnimationTrackNames
// is dead code), so NodeBuilder.WithLocalTranslation(track, keys) is silently discarded and
// every exported GLB comes out animation-free. This class does that missing job: it maps the
// Unity clip tracks onto the schema Nodes of the finished model and creates translation /
// rotation / scale channels.
//
// Node matching is by HIERARCHY PATH, not by name, because sibling GameObjects can share a
// name and glTF resolves animation targets by node index.

using System;
using System.Collections.Generic;
using System.Linq;
using SharpGLTF.Schema2;
using SN = System.Numerics;

static class GltfAnimationWriter
{
    public class Result
    {
        public int Animations;
        public int Channels;
        public int TracksMatched;
        public int TracksUnmatched;
        public List<string> UnmatchedSamples = new();
        public List<string> WriteErrors = new();
    }

    /// <summary>
    /// Adds one glTF animation per clip. <paramref name="tracks"/> maps a node path (relative
    /// to the model root, e.g. "Kobold/Armature/Hips") to its TRS curves.
    /// </summary>
    public static Result Write(ModelRoot model, string clipName,
                               IReadOnlyDictionary<string, AnimationExtractor.Track> tracks)
    {
        var result = new Result();
        if (model?.LogicalNodes == null || tracks == null || tracks.Count == 0) return result;

        // schema Node by hierarchy path. Node has no parent pointer (parentage is stored as
        // child index lists on the scene root), so walk down from each scene's roots.
        var byPath = new Dictionary<string, Node>(StringComparer.Ordinal);
        foreach (var scene in model.LogicalScenes)
            foreach (var rootIdx in Enumerable.Empty<int>().Concat(
                         scene.VisualChildren.Select(c => c.LogicalIndex)))
                Walk(model, rootIdx, "", byPath, 0);

        var anim = model.CreateAnimation(clipName);
        int channels = 0, matched = 0, unmatched = 0;

        foreach (var kv in tracks)
        {
            if (string.IsNullOrEmpty(kv.Key)) continue;
            var tr = kv.Value;
            if (!tr.Any) continue;

            // The track path came from Unity's hierarchy. Try the exact path first, then
            // progressively shorter suffixes, because the exported tree may be rooted at a
            // sub-node (e.g. the prefab root) and so drop leading segments.
            if (!byPath.TryGetValue(kv.Key, out var node))
            {
                var segs = kv.Key.Split('/');
                bool found = false;

                // (a) drop leading segments: track rooted deeper than the model
                for (int skip = 1; skip < segs.Length && !found; skip++)
                    if (byPath.TryGetValue(string.Join("/", segs.Skip(skip)), out node)) found = true;

                // (b) the model may be rooted deeper than the track (track is a suffix of the
                //     model path), e.g. track "Armature/Hips" vs model "Body/Armature/Hips"
                if (!found)
                    foreach (var kvPath in byPath)
                    {
                        if (kvPath.Value != node && kvPath.Key.EndsWith("/" + kv.Key, StringComparison.Ordinal))
                        { node = kvPath.Value; found = true; break; }
                    }

                // (c) last resort: unique leaf-name match
                if (!found)
                {
                    var leaf = segs[^1];
                    Node cand = null; int hits = 0;
                    foreach (var kvPath in byPath)
                        if (string.Equals(kvPath.Key.Split('/')[^1], leaf, StringComparison.Ordinal))
                        { cand = kvPath.Value; hits++; }
                    if (hits == 1) { node = cand; found = true; }
                }

                if (!found)
                {
                    unmatched++;
                    if (result.UnmatchedSamples.Count < 8)
                        result.UnmatchedSamples.Add(kv.Key);
                    continue;
                }
            }

            matched++;
            try
            {
                if (tr.Pos.Count > 0) { anim.CreateTranslationChannel(node, tr.Pos); channels++; }
                if (tr.Rot.Count > 0) { anim.CreateRotationChannel(node, tr.Rot); channels++; }
                if (tr.Scale.Count > 0) { anim.CreateScaleChannel(node, tr.Scale); channels++; }
            }
            catch (Exception ex)
            {
                result.WriteErrors.Add($"{kv.Key}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (channels == 0) return result;   // nothing landed: don't leave an empty animation

        result.Animations = 1;
        result.Channels = channels;
        result.TracksMatched = matched;
        result.TracksUnmatched = unmatched;
        return result;
    }

    /// <summary>Recursively records "A/B/C" -> node for every node under the given root.</summary>
    private static void Walk(ModelRoot model, int nodeIndex, string prefix,
                             Dictionary<string, Node> into, int depth)
    {
        if (depth > 512) return;
        var n = model.LogicalNodes[nodeIndex];
        var path = prefix.Length == 0 ? (n.Name ?? "") : prefix + "/" + (n.Name ?? "");
        if (!into.ContainsKey(path)) into[path] = n;
        foreach (var c in Enumerable.Empty<int>().Concat(n.VisualChildren.Select(c => c.LogicalIndex)))
            Walk(model, c, path, into, depth + 1);
    }
}
