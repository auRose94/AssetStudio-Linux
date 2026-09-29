// TestCLI/AnimationExtractor.cs
// Extract Unity AnimationClip (generic + streamed/dense/constant) into per-path
// TRS keyframe tracks, then attach to a built glTF scene via NodeBuilder.
//
// Coordinate conversion matches port_agent convention (LH -> RH, Z-mirror):
//   position: (x,y,z)    -> (x, y, -z)
//   rotation: (x,y,z,w)  -> (x, y, z, w) — basis conversion handles handedness
//   scale unchanged.

using AssetStudio;
using SharpGLTF.Scenes;
using System;
using System.Collections.Generic;
using System.Linq;
using SN = System.Numerics;

static class AnimationExtractor
{
    public class Track
    {
        public string Path;
        public SortedDictionary<float, SN.Vector3> Pos = new();
        public SortedDictionary<float, SN.Quaternion> Rot = new();
        public SortedDictionary<float, SN.Vector3> Scale = new();
        public bool Any => Pos.Count > 0 || Rot.Count > 0 || Scale.Count > 0;
    }

    /// <summary>
    /// Convert an AnimationClip into TRS tracks keyed by bone path.
    /// pathByCrc provides hashed-path resolution for streamed clips; may be null
    /// (falls back to clip.Avatar TOS or empty).
    /// </summary>
    public static Dictionary<string, Track> Extract(AnimationClip clip, IReadOnlyDictionary<uint, string> pathByCrc)
    {
        var tracks = new Dictionary<string, Track>();
        var unresolvedHashes = new HashSet<uint>();
        Track For(string path)
        {
            if (string.IsNullOrEmpty(path)) path = "";
            if (!tracks.TryGetValue(path, out var t)) tracks[path] = t = new Track { Path = path };
            return t;
        }

        // ---- generic curves (uncompressed) ----
        if (clip.m_PositionCurves != null)
            foreach (var c in clip.m_PositionCurves)
            {
                var tr = For(c.path);
                foreach (var k in c.curve.m_Curve)
                    tr.Pos[k.time] = CoordinateConverter.ConvertPosition(k.value.X, k.value.Y, k.value.Z);
            }
        if (clip.m_RotationCurves != null)
            foreach (var c in clip.m_RotationCurves)
            {
                var tr = For(c.path);
                foreach (var k in c.curve.m_Curve)
                    tr.Rot[k.time] = CoordinateConverter.ConvertRotation(new SN.Quaternion(k.value.X, k.value.Y, k.value.Z, k.value.W));
            }
        if (clip.m_EulerCurves != null)
            foreach (var c in clip.m_EulerCurves)
            {
                var tr = For(c.path);
                foreach (var k in c.curve.m_Curve)
                    tr.Rot[k.time] = CoordinateConverter.ConvertRotation(EulerDegToQuat(k.value.X, k.value.Y, k.value.Z));
            }
        if (clip.m_ScaleCurves != null)
            foreach (var c in clip.m_ScaleCurves)
            {
                var tr = For(c.path);
                foreach (var k in c.curve.m_Curve)
                    tr.Scale[k.time] = new SN.Vector3(k.value.X, k.value.Y, k.value.Z);
            }

        // ---- streamed + dense + constant (muscle clip container) ----
        var mClip = clip.m_MuscleClip?.m_Clip;
        var bindings = clip.m_ClipBindingConstant ?? mClip?.ConvertValueArrayToGenericBinding();
        if (mClip != null && bindings != null)
        {
            // Resolve a Unity animation path hash to a real bone path.
            //   1. the clip's Avatar Transform-Offset table (authoritative for humanoid clips)
            //   2. a caller-supplied hash -> path map
            //   3. give up and return "" (a null path, which Extract drops) rather than a
            //      "crc:<n>" key that can never match a node.
            string Resolve(uint crc)
            {
                if (crc == 0) return "";
                if (pathByCrc != null && pathByCrc.TryGetValue(crc, out var p) && !string.IsNullOrEmpty(p))
                    return p;
                unresolvedHashes.Add(crc);
                return "";
            }

            // streamed
            if (mClip.m_StreamedClip != null && mClip.m_StreamedClip.curveCount > 0)
            {
                var frames = mClip.m_StreamedClip.ReadData();
                for (int fi = 1; fi < frames.Count - 1; fi++)
                {
                    var frame = frames[fi];
                    var vals = frame.keyList.Select(x => x.value).ToArray();
                    int cursor = 0;
                    while (cursor < frame.keyList.Length)
                        ReadBinding(bindings, frame.keyList[cursor].index, frame.time, vals, 0, ref cursor, Resolve, For);
                }
            }

            // dense
            var dense = mClip.m_DenseClip;
            var streamCount = (int)(mClip.m_StreamedClip?.curveCount ?? 0);
            if (dense != null && dense.m_SampleArray != null && dense.m_FrameCount > 0 && dense.m_CurveCount > 0)
            {
                for (int fi = 0; fi < dense.m_FrameCount; fi++)
                {
                    float time = dense.m_BeginTime + fi / dense.m_SampleRate;
                    int frameOffset = (int)(fi * dense.m_CurveCount);
                    int cursor = 0;
                    while (cursor < dense.m_CurveCount)
                    {
                        int idx = streamCount + cursor;
                        ReadBinding(bindings, idx, time, dense.m_SampleArray, frameOffset, ref cursor, Resolve, For);
                    }
                }
            }

            // constant (apply at t=0 and t=end so the pose holds for the whole clip)
            var constant = mClip.m_ConstantClip;
            if (constant?.data != null && constant.data.Length > 0)
            {
                int denseCount = (int)(dense?.m_CurveCount ?? 0);
                float t0 = 0, t1 = clip.m_MuscleClip.m_StopTime;
                foreach (var t in new[] { t0, t1 })
                {
                    int cursor = 0;
                    while (cursor < constant.data.Length)
                    {
                        int idx = streamCount + denseCount + cursor;
                        // constant curves only make sense to record if nothing animated them;
                        // skip if the track already has keys at this time
                        var before = cursor;
                        ReadBinding(bindings, idx, t, constant.data, 0, ref cursor, Resolve, For, skipIfKeyed: true);
                        if (cursor == before) break; // safety
                    }
                }
            }
        }

        // drop empty/anonymous tracks
        var result2 = tracks.Where(kv => kv.Value.Any && !string.IsNullOrEmpty(kv.Key))
                           .ToDictionary(kv => kv.Key, kv => kv.Value);
        return result2;
    }

    private static void ReadBinding(AnimationClipBindingConstant bindings, int index, float time,
        float[] data, int offset, ref int cursor, Func<uint, string> resolve, Func<string, Track> trackFor,
        bool skipIfKeyed = false)
    {
        var b = bindings.FindBinding(index);
        if (b == null || b.typeID != ClassIDType.Transform)
        {
            cursor++;
            return;
        }
        var path = resolve(b.path);
        var track = trackFor(path);
        switch (b.attribute)
        {
            case 1: // position
                {
                    var v = CoordinateConverter.ConvertPosition(data[cursor++ + offset], data[cursor++ + offset], data[cursor++ + offset]);
                    if (!skipIfKeyed || !track.Pos.ContainsKey(time)) track.Pos[time] = v;
                    break;
                }
            case 2: // quaternion
                {
                    var q = new SN.Quaternion(data[cursor++ + offset], data[cursor++ + offset], data[cursor++ + offset], data[cursor++ + offset]);
                    if (q.LengthSquared() < 1e-8f) q = SN.Quaternion.Identity;
                    else q = SN.Quaternion.Normalize(q);
                    if (!skipIfKeyed || !track.Rot.ContainsKey(time)) track.Rot[time] = q;
                    break;
                }
            case 3: // scale
                {
                    var v = new SN.Vector3(data[cursor++ + offset], data[cursor++ + offset], data[cursor++ + offset]);
                    if (!skipIfKeyed || !track.Scale.ContainsKey(time)) track.Scale[time] = v;
                    break;
                }
            case 4: // euler degrees
                {
                    var q = CoordinateConverter.ConvertRotation(EulerDegToQuat(data[cursor++ + offset], data[cursor++ + offset], data[cursor++ + offset]));
                    if (!skipIfKeyed || !track.Rot.ContainsKey(time)) track.Rot[time] = q;
                    break;
                }
            default:
                cursor++;
                break;
        }
    }

    static SN.Quaternion EulerDegToQuat(float xDeg, float yDeg, float zDeg)
    {
        // Unity applies Z, then X, then Y (intrinsic ZXY); equivalent to Qy*Qx*Qz.
        // Caller converts the resulting Unity quaternion to Godot (Z-up) via CoordinateConverter.
        float D2R = MathF.PI / 180f;
        var qx = SN.Quaternion.CreateFromAxisAngle(SN.Vector3.UnitX, xDeg * D2R);
        var qy = SN.Quaternion.CreateFromAxisAngle(SN.Vector3.UnitY, yDeg * D2R);
        var qz = SN.Quaternion.CreateFromAxisAngle(SN.Vector3.UnitZ, zDeg * D2R);
        return SN.Quaternion.Normalize(qy * qx * qz);
    }

    /// <summary>
    /// Attach extracted tracks to the scene. nodeByPath maps Unity bone path
    /// ("Armature/Hips/Spine") to the built NodeBuilder. Track name = clip name.
    /// Returns number of channels attached.
    /// </summary>
    public static int AttachToScene(Dictionary<string, NodeBuilder> nodeByPath,
        string clipName, Dictionary<string, Track> tracks)
    {
        int channels = 0;
        foreach (var (path, tr) in tracks)
        {
            if (!nodeByPath.TryGetValue(path, out var node)) continue;
            if (tr.Pos.Count > 0) { node.WithLocalTranslation(clipName, tr.Pos); channels++; }
            if (tr.Rot.Count > 0)
            {
                // glTF requires hemisphere-continuous quats; flip signs so consecutive
                // keys stay in the same hemisphere (dot >= 0).
                var keys = tr.Rot.Keys.ToList();
                var dict = new SortedDictionary<float, SN.Quaternion>();
                SN.Quaternion prev = tr.Rot[keys[0]];
                dict[keys[0]] = prev;
                for (int i = 1; i < keys.Count; i++)
                {
                    var q = tr.Rot[keys[i]];
                    if (SN.Quaternion.Dot(prev, q) < 0) q = -q;
                    dict[keys[i]] = q;
                    prev = q;
                }
                node.WithLocalRotation(clipName, dict);
                channels++;
            }
            if (tr.Scale.Count > 0) { node.WithLocalScale(clipName, tr.Scale); channels++; }
        }
        return channels;
    }
}
