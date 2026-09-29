// TestCLI/AnimSourceParser.cs
// Parses Unity editor .anim files (source assets) into named float curves and converts
// humanoid muscle clips + direct root/foot/hand Q/T channels into per-bone TRS tracks.
//
// Why: shipped bundle AnimationClips store these curves as mecanim generic bindings with
// numeric attributes that are not decodable from the bundle alone (per-clip IDs). The
// source .anim files carry the same curves under stable names ("Spine Front-Back",
// "RootQ.x", ...), so we parse them and match clips by name.
//
// Semantics (validated against bundle data):
//   - Muscle values are normalized deltas applied to each bone's authored local rest
//     rotation: q_unity(t) = rest * Rx(vx*range) * Ry(vy*range) * Rz(vz*range), composed
//     in dof order x, y, z (Unity applies muscles per-bone in that order).
//   - "RootQ/RootT", "<Foot|Hand>Q/T" channels are ABSOLUTE local transforms of the named
//     bone (root motion is baked in); at runtime they override the muscle output for that
//     bone, so bones with a direct Q channel skip their muscles entirely.
//   - Final Godot values: rotation = F-conjugation (-x,-y,z,w), position = (x,y,-z).

using AssetStudio;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SN = System.Numerics;

static class AnimSourceParser
{
    public class ClipData
    {
        public float StopTime;
        public bool Loop;
        // attribute -> keyframes (time, value) from m_FloatCurves
        public Dictionary<string, List<(float t, float v)>> Curves = new();
    }

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // muscle name -> (humanoid bone, dof axis, range degrees). Unity's fixed humanoid table
    // with this game's naming variants ("Upper Leg In-Out", "Forearm" spelling) and the
    // dot-form finger names used by its clips.
    static readonly Dictionary<string, (string bone, char dof, float range)> MUSCLES = new()
    {
        // feet / legs (game renames UpperLeg x from "Up-Down" to "In-Out")
        ["Left Foot Up-Down"] = ("LeftFoot", 'x', 90), ["Left Foot Twist In-Out"] = ("LeftFoot", 'y', 90),
        ["Right Foot Up-Down"] = ("RightFoot", 'x', 90), ["Right Foot Twist In-Out"] = ("RightFoot", 'y', 90),
        ["Left Toes Up-Down"] = ("LeftToes", 'x', 30), ["Right Toes Up-Down"] = ("RightToes", 'x', 30),
        ["Left Upper Leg Front-Back"] = ("LeftUpperLeg", 'y', 90), ["Left Upper Leg In-Out"] = ("LeftUpperLeg", 'x', 90),
        ["Left Upper Leg Twist In-Out"] = ("LeftUpperLeg", 'z', 90),
        ["Right Upper Leg Front-Back"] = ("RightUpperLeg", 'y', 90), ["Right Upper Leg In-Out"] = ("RightUpperLeg", 'x', 90),
        ["Right Upper Leg Twist In-Out"] = ("RightUpperLeg", 'z', 90),
        // standard Unity spellings (kept for other clips/variants)
        ["Left Leg Up-Down"] = ("LeftUpperLeg", 'x', 90), ["Left Leg Front-Back"] = ("LeftUpperLeg", 'y', 90),
        ["Right Leg Up-Down"] = ("RightUpperLeg", 'x', 90), ["Right Leg Front-Back"] = ("RightUpperLeg", 'y', 90),
        ["Left Lower Leg Stretch"] = ("LeftLowerLeg", 'x', 90), ["Left Lower Leg Twist In-Out"] = ("LeftLowerLeg", 'z', 90),
        ["Right Lower Leg Stretch"] = ("RightLowerLeg", 'x', 90), ["Right Lower Leg Twist In-Out"] = ("RightLowerLeg", 'z', 90),
        // spine / chest
        ["Spine Front-Back"] = ("Spine", 'x', 90), ["Spine Left-Right"] = ("Spine", 'y', 90), ["Spine Twist Left-Right"] = ("Spine", 'z', 90),
        ["Chest Front-Back"] = ("Chest", 'x', 90), ["Chest Left-Right"] = ("Chest", 'y', 90), ["Chest Twist Left-Right"] = ("Chest", 'z', 90),
        ["UpperChest Front-Back"] = ("UpperChest", 'x', 90), ["UpperChest Left-Right"] = ("UpperChest", 'y', 90), ["UpperChest Twist Left-Right"] = ("UpperChest", 'z', 90),
        // neck / head
        ["Neck Nod Down-Up"] = ("Neck", 'x', 90), ["Neck Tilt Left-Right"] = ("Neck", 'y', 90), ["Neck Turn Left-Right"] = ("Neck", 'z', 90),
        ["Head Nod Down-Up"] = ("Head", 'x', 90), ["Head Tilt Left-Right"] = ("Head", 'y', 90), ["Head Turn Left-Right"] = ("Head", 'z', 90),
    };

    static AnimSourceParser() { AddArms(); AddFingers(); }

    static void AddArms()
    {
        // shoulders / arms (both "ForeArm" and "Forearm" spellings occur)
        MUSCLES["Left Shoulder Down-Up"] = ("LeftShoulder", 'x', 90); MUSCLES["Left Shoulder Front-Back"] = ("LeftShoulder", 'y', 90);
        MUSCLES["Right Shoulder Down-Up"] = ("RightShoulder", 'x', 90); MUSCLES["Right Shoulder Front-Back"] = ("RightShoulder", 'y', 90);
        MUSCLES["Left Arm Down-Up"] = ("LeftUpperArm", 'x', 90); MUSCLES["Left Arm Front-Back"] = ("LeftUpperArm", 'y', 90); MUSCLES["Left Arm Twist In-Out"] = ("LeftUpperArm", 'z', 90);
        MUSCLES["Right Arm Down-Up"] = ("RightUpperArm", 'x', 90); MUSCLES["Right Arm Front-Back"] = ("RightUpperArm", 'y', 90); MUSCLES["Right Arm Twist In-Out"] = ("RightUpperArm", 'z', 90);
        foreach (var side in new[] { "Left", "Right" })
            foreach (var spell in new[] { "ForeArm", "Forearm" })
            {
                MUSCLES[$"{side} {spell} Stretch"] = ($"{side}LowerArm", 'x', 90);
                MUSCLES[$"{side} {spell} Twist In-Out"] = ($"{side}LowerArm", 'z', 90);
            }
        MUSCLES["Left Hand Down-Up"] = ("LeftHand", 'x', 90); MUSCLES["Left Hand In-Out"] = ("LeftHand", 'z', 90);
        MUSCLES["Right Hand Down-Up"] = ("RightHand", 'x', 90); MUSCLES["Right Hand In-Out"] = ("RightHand", 'z', 90);
    }

    static void AddFingers()
    {
        // dot-form finger names (the form actually used by this game's clips)
        string[] sides = { "LeftHand", "RightHand" };
        string[] sideBone = { "Left", "Right" };
        string[] fingers = { "Thumb", "Index", "Middle", "Ring", "Little" };
        string[] fingerBones = { "Proximal", "Intermediate", "Distal" };
        for (int s = 0; s < 2; s++)
            for (int f = 0; f < 5; f++)
                for (int j = 1; j <= 3; j++)
                    MUSCLES[$"{sides[s]}.{fingers[f]}.{j} Stretched"] = ($"{sideBone[s]}{fingers[f]}{fingerBones[j - 1]}", 'x', 45);
        for (int s = 0; s < 2; s++)
            for (int f = 0; f < 5; f++)
                MUSCLES[$"{sides[s]}.{fingers[f]}.Spread"] = ($"{sideBone[s]}{fingers[f]}{fingerBones[0]}", 'z', 45);
    }

    // Humanoid bone -> candidate real bone names (this project's skeletons first).
    static readonly Dictionary<string, string[]> BONE_ALIASES = new()
    {
        ["LeftFoot"] = new[] { "Foot.L", "LeftFoot" }, ["RightFoot"] = new[] { "Foot.R", "RightFoot" },
        ["LeftToes"] = new[] { "LeftToes" }, ["RightToes"] = new[] { "RightToes" },
        ["LeftUpperLeg"] = new[] { "UpLeg.L", "LeftUpLeg", "UpperLeg.L" }, ["RightUpperLeg"] = new[] { "UpLeg.R", "RightUpLeg", "UpperLeg.R" },
        ["LeftLowerLeg"] = new[] { "Leg.L", "LeftLeg", "LowerLeg.L" }, ["RightLowerLeg"] = new[] { "Leg.R", "RightLeg", "LowerLeg.R" },
        ["Spine"] = new[] { "Spine" }, ["Chest"] = new[] { "Chest" }, ["UpperChest"] = new[] { "UpperChest" },
        ["Neck"] = new[] { "Neck" }, ["Head"] = new[] { "Head" },
        ["LeftShoulder"] = new[] { "Shoulder.L", "LeftShoulder" }, ["RightShoulder"] = new[] { "Shoulder.R", "RightShoulder" },
        ["LeftUpperArm"] = new[] { "Arm.L", "LeftUpperArm" }, ["RightUpperArm"] = new[] { "Arm.R", "RightUpperArm" },
        ["LeftLowerArm"] = new[] { "ForeArm.L", "LeftLowerArm" }, ["RightLowerArm"] = new[] { "ForeArm.R", "RightLowerArm" },
        ["LeftHand"] = new[] { "Hand.L", "LeftHand" }, ["RightHand"] = new[] { "Hand.R", "RightHand" },
        ["LeftThumbProximal"] = new[] { "HandThumb1.L" }, ["LeftThumbIntermediate"] = new[] { "HandThumb2.L" }, ["LeftThumbDistal"] = new[] { "HandThumb3.L" },
        ["LeftIndexProximal"] = new[] { "HandIndex1.L" }, ["LeftIndexIntermediate"] = new[] { "HandIndex2.L" }, ["LeftIndexDistal"] = new[] { "HandIndex3.L" },
        ["LeftMiddleProximal"] = new[] { "HandMiddle1.L" }, ["LeftMiddleIntermediate"] = new[] { "HandMiddle2.L" }, ["LeftMiddleDistal"] = new[] { "HandMiddle3.L" },
        ["LeftRingProximal"] = new[] { "HandRing1.L" }, ["LeftRingIntermediate"] = new[] { "HandRing2.L" }, ["LeftRingDistal"] = new[] { "HandRing3.L" },
        ["LeftLittleProximal"] = new[] { "HandPinky1.L" }, ["LeftLittleIntermediate"] = new[] { "HandPinky2.L" }, ["LeftLittleDistal"] = new[] { "HandPinky3.L" },
        ["RightThumbProximal"] = new[] { "HandThumb1.R" }, ["RightThumbIntermediate"] = new[] { "HandThumb2.R" }, ["RightThumbDistal"] = new[] { "HandThumb3.R" },
        ["RightIndexProximal"] = new[] { "HandIndex1.R" }, ["RightIndexIntermediate"] = new[] { "HandIndex2.R" }, ["RightIndexDistal"] = new[] { "HandIndex3.R" },
        ["RightMiddleProximal"] = new[] { "HandMiddle1.R" }, ["RightMiddleIntermediate"] = new[] { "HandMiddle2.R" }, ["RightMiddleDistal"] = new[] { "HandMiddle3.R" },
        ["RightRingProximal"] = new[] { "HandRing1.R" }, ["RightRingIntermediate"] = new[] { "HandRing2.R" }, ["RightRingDistal"] = new[] { "HandRing3.R" },
        ["RightLittleProximal"] = new[] { "HandPinky1.R" }, ["RightLittleIntermediate"] = new[] { "HandPinky2.R" }, ["RightLittleDistal"] = new[] { "HandPinky3.R" },
        ["Jaw"] = new[] { "Jaw" },
        ["LeftEye"] = new[] { "Eye.L", "LeftEye" }, ["RightEye"] = new[] { "Eye.R", "RightEye" },
    };

    // Direct Q/T channel prefix -> candidate bone names. These channels carry ABSOLUTE
    // local transforms (root motion baked in) and override muscle output for that bone.
    static readonly Dictionary<string, string[]> DIRECT_BONES = new()
    {
        ["Root"] = new[] { "Hips" },
        ["LeftFoot"] = new[] { "Foot.L", "LeftFoot" },
        ["RightFoot"] = new[] { "Foot.R", "RightFoot" },
        ["LeftHand"] = new[] { "Hand.L", "LeftHand" },
        ["RightHand"] = new[] { "Hand.R", "RightHand" },
    };

    // Fallback key list for Q/T channels that omit a component (Sample returns 0 for it).
    static readonly List<(float t, float v)> NoKeys = new();

    /// <summary>Count how many humanoid muscle bones this skeleton can resolve (0 = non-humanoid).</summary>
    public static int HumanoidBoneScore(IEnumerable<string> boneNames)
    {
        var set = new HashSet<string>(boneNames);
        int score = 0;
        foreach (var kv in BONE_ALIASES)
            if (kv.Value.Any(c => set.Contains(c))) score++;
        return score;
    }

    /// <summary>Index source .anim files by clip name (exact base-name match).</summary>
    public static Dictionary<string, string> BuildIndex(string assetsDir)
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(assetsDir) || !Directory.Exists(assetsDir)) return index;
        foreach (var p in Directory.EnumerateFiles(assetsDir, "*.anim", SearchOption.AllDirectories))
            index.TryAdd(Path.GetFileNameWithoutExtension(p), p);
        return index;
    }

    /// <summary>Parse m_FloatCurves + clip settings from a .anim file.</summary>
    public static ClipData ParseClip(string path)
    {
        var data = new ClipData();
        string text;
        try { text = File.ReadAllText(path); } catch { return data; }
        text = text.Replace("\r", "");

        var stMatch = Regex.Match(text, @"m_StopTime:\s*([0-9.eE+-]+)");
        if (stMatch.Success && float.TryParse(stMatch.Groups[1].Value, NumberStyles.Float, Inv, out var st))
            data.StopTime = st;
        data.Loop = Regex.IsMatch(text, @"m_LoopTime:\s*1");

        int s = text.IndexOf("m_FloatCurves:");
        if (s < 0) return data;
        // empty section ("m_FloatCurves: []") has no curves
        var afterColon = text.Substring(s + "m_FloatCurves:".Length).TrimStart();
        if (afterColon.StartsWith("[]")) return data;

        int e = -1;
        foreach (var marker in new[] { "m_PPtrCurves:", "m_EditorCurves:", "m_EulerEditorCurves:" })
        {
            var m = text.IndexOf(marker, s);
            if (m >= 0 && (e < 0 || m < e)) e = m;
        }
        if (e < 0) e = text.Length;
        var section = text.Substring(s, e - s);

        foreach (var block in Regex.Split(section, @"\n  - curve:\n"))
        {
            var am = Regex.Match(block, @"attribute:\s*(.+)\n");
            if (!am.Success) continue;
            string attr = am.Groups[1].Value.Trim();
            var keys = new List<(float t, float v)>();
            // NOTE: this environment's System.Text.RegularExpressions (Mono-flavored) exposes
            // MatchCollection as a non-generic IEnumerable — declare the element type explicitly.
            foreach (Match km in Regex.Matches(block, @"time:\s*([0-9.eE+-]+)\s*\n\s*value:\s*(-?[0-9.eE+-]+)"))
            {
                if (float.TryParse(km.Groups[1].Value, NumberStyles.Float, Inv, out var t) &&
                    float.TryParse(km.Groups[2].Value, NumberStyles.Float, Inv, out var v))
                    keys.Add((t, v));
            }
            if (keys.Count > 0) data.Curves[attr] = keys;
        }
        return data;
    }

    static string ResolveBone(string humanoidBone, IEnumerable<string> available)
    {
        foreach (var cand in BONE_ALIASES.TryGetValue(humanoidBone, out var list) ? list : new[] { humanoidBone })
            if (available.Contains(cand)) return cand;
        return null;
    }

    static float Sample(List<(float t, float v)> keys, float t)
    {
        if (keys.Count == 0) return 0f;
        if (t <= keys[0].t) return keys[0].v;
        if (t >= keys[^1].t) return keys[^1].v;
        for (int i = 0; i + 1 < keys.Count; i++)
        {
            var (t0, v0) = keys[i]; var (t1, v1) = keys[i + 1];
            if (t >= t0 && t <= t1) return t1 == t0 ? v0 : v0 + (v1 - v0) * (t - t0) / (t1 - t0);
        }
        return keys[^1].v;
    }

    /// <summary>
    /// Convert a parsed .anim clip into per-bone tracks. restByBone maps each bone name in
    /// the target skin to its authored local rotation (Unity space) — used as the muscle
    /// reference pose (the avatar's T-pose for these characters).
    /// </summary>
    public static Dictionary<string, AnimationExtractor.Track> BuildTracks(
        ClipData data, IReadOnlyDictionary<string, SN.Quaternion> restByBone)
    {
        var tracks = new Dictionary<string, AnimationExtractor.Track>();
        if (data.Curves.Count == 0 || restByBone.Count == 0) return tracks;

        // ---- classify curves: direct Q/T channels vs muscles ----
        var directRot = new Dictionary<string, Dictionary<char, List<(float t, float v)>>>(); // bone -> axis -> keys
        var directPos = new Dictionary<string, Dictionary<char, List<(float t, float v)>>>();
        var muscleByBone = new Dictionary<string, Dictionary<char, (float range, List<(float t, float v)> keys)>>();

        foreach (var kv in data.Curves)
        {
            string attr = kv.Key;
            string bone = null;

            // Direct Q/T channels are named "<Bone>Q.<axis>" / "<Bone>T.<axis>".
            int dot = attr.IndexOf('.');
            if (dot > 0 && dot < attr.Length - 1)
            {
                var head = attr.Substring(0, dot);          // e.g. "RootQ", "LeftFootT"
                char axis = attr[attr.Length - 1];         // x/y/z/w
                if (head.Length >= 2 && (head[head.Length - 1] == 'Q' || head[head.Length - 1] == 'T') &&
                    DIRECT_BONES.TryGetValue(head.Substring(0, head.Length - 1), out var cands))
                {
                    foreach (var c in cands) if (restByBone.ContainsKey(c)) { bone = c; break; }
                    if (bone != null)
                    {
                        var table = head[head.Length - 1] == 'Q' ? directRot : directPos;
                        if (!table.TryGetValue(bone, out var axes)) table[bone] = axes = new();
                        if (!axes.ContainsKey(axis)) axes[axis] = kv.Value;
                        continue;
                    }
                }
            }

            // Muscle curves (names like "Spine Front-Back" carry no dot suffix).
            if (MUSCLES.TryGetValue(attr, out var mdef))
            {
                bone = ResolveBone(mdef.bone, restByBone.Keys);
                if (bone == null) continue;
                if (!muscleByBone.TryGetValue(bone, out var dofs)) muscleByBone[bone] = dofs = new();
                if (!dofs.ContainsKey(mdef.dof)) dofs[mdef.dof] = (mdef.range, kv.Value);
            }
        }

        // ---- direct-channel bones: absolute local transforms; skip their muscles ----
        foreach (var bone in new HashSet<string>(directRot.Keys).Union(directPos.Keys))
            muscleByBone.Remove(bone);

        foreach (var kv in directRot)
        {
            if (!tracks.TryGetValue(kv.Key, out var tr)) tracks[kv.Key] = tr = new AnimationExtractor.Track { Path = kv.Key };
            var times = new SortedSet<float>();
            foreach (var a in kv.Value.Values) foreach (var k in a) times.Add(k.t);
            List<(float t, float v)> xk = NoKeys, yk = NoKeys, zk = NoKeys, wk = NoKeys;
            if (kv.Value.TryGetValue('x', out var ax)) xk = ax;
            if (kv.Value.TryGetValue('y', out var ay)) yk = ay;
            if (kv.Value.TryGetValue('z', out var az)) zk = az;
            if (kv.Value.TryGetValue('w', out var aw)) wk = aw;

            float lastX = 0, lastY = 0, lastZ = 0, lastW = 1;
            foreach (float t in times)
            {
                float x = Sample(xk, t), y = Sample(yk, t), z = Sample(zk, t);
                float w;
                if (wk.Count > 0) w = Sample(wk, t);
                else
                {
                    // Reconstruct the omitted w from unit length, keeping sign continuity.
                    float s = 1f - x * x - y * y - z * z;
                    if (s < 0f) s = 0f;
                    w = MathF.Sqrt(s);
                    if (lastX * x + lastY * y + lastZ * z + lastW * w < 0f) w = -w;
                }
                var q = new SN.Quaternion(x, y, z, w);
                tr.Rot[t] = CoordinateConverter.FlipQuat(SN.Quaternion.Normalize(q));
                lastX = x; lastY = y; lastZ = z; lastW = w;
            }
        }
        foreach (var kv in directPos)
        {
            if (!tracks.TryGetValue(kv.Key, out var tr)) tracks[kv.Key] = tr = new AnimationExtractor.Track { Path = kv.Key };
            var times = new SortedSet<float>();
            foreach (var a in kv.Value.Values) foreach (var k in a) times.Add(k.t);
            List<(float t, float v)> xk = NoKeys, yk = NoKeys, zk = NoKeys;
            if (kv.Value.TryGetValue('x', out var ax)) xk = ax;
            if (kv.Value.TryGetValue('y', out var ay)) yk = ay;
            if (kv.Value.TryGetValue('z', out var az)) zk = az;
            foreach (float t in times)
                tr.Pos[t] = CoordinateConverter.ConvertPosition(Sample(xk, t), Sample(yk, t), Sample(zk, t));
        }

        // ---- muscle bones: compose deltas onto the authored rest rotation ----
        const float D2R = MathF.PI / 180f;
        foreach (var kv in muscleByBone)
        {
            string bone = kv.Key;
            if (!restByBone.TryGetValue(bone, out var rest)) continue;
            var times = new SortedSet<float>();
            foreach (var d in kv.Value.Values) foreach (var k in d.keys) times.Add(k.t);
            if (times.Count == 0) continue;

            if (!tracks.TryGetValue(bone, out var tr)) tracks[bone] = tr = new AnimationExtractor.Track { Path = bone };
            foreach (float t in times)
            {
                var q = rest;
                // Unity applies muscles per-bone in dof order x, y, z (local axes).
                foreach (char dof in new[] { 'x', 'y', 'z' })
                {
                    if (!kv.Value.TryGetValue(dof, out var d)) continue;
                    float v = Sample(d.keys, t);
                    if (MathF.Abs(v) < 1e-6f) continue;
                    var axisVec = dof == 'x' ? SN.Vector3.UnitX : dof == 'y' ? SN.Vector3.UnitY : SN.Vector3.UnitZ;
                    q = q * SN.Quaternion.CreateFromAxisAngle(axisVec, v * d.range * D2R);
                }
                tr.Rot[t] = CoordinateConverter.FlipQuat(SN.Quaternion.Normalize(q));
            }
        }

        // ---- loop closure: hold the first key's value at stop time so Godot loops cleanly ----
        if (data.Loop && data.StopTime > 0f)
        {
            foreach (var tr in tracks.Values)
            {
                if (tr.Pos.Count > 0 && tr.Pos.Keys.Max() < data.StopTime - 1e-4f)
                    tr.Pos[data.StopTime] = tr.Pos[tr.Pos.Keys.Min()];
                if (tr.Rot.Count > 0 && tr.Rot.Keys.Max() < data.StopTime - 1e-4f)
                    tr.Rot[data.StopTime] = tr.Rot[tr.Rot.Keys.Min()];
            }
        }

        return tracks;
    }
}