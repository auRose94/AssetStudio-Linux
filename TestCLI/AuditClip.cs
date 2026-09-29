using System;
using System.IO;
using System.Linq;
using AssetStudio;

class AuditClip
{
    static readonly string[] Interesting = { "idle", "walk", "run", "bounce", "jump", "anim", "open", "talk", "wags", "grab", "fish", "swim", "crank" };

    public static void Run(string bundlePath)
    {
        var am = new AssetsManager();
        am.LoadFiles(bundlePath);

        int total = 0;
        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
        {
            if (o is AnimationClip clip)
            {
                total++;
                bool interesting = Interesting.Any(k => clip.m_Name.ToLowerInvariant().Contains(k));
                var dense = clip.m_MuscleClip?.m_Clip?.m_DenseClip;
                var streamed = clip.m_MuscleClip?.m_Clip?.m_StreamedClip;
                var cc = clip.m_MuscleClip?.m_Clip?.m_ConstantClip;
                Console.WriteLine($"Clip: {clip.m_Name}  sampleRate={clip.m_SampleRate} wrap={clip.m_WrapMode} compressed={clip.m_Compressed} type={clip.m_AnimationType} muscleSz={clip.m_MuscleClipSize} dense={dense?.m_FrameCount ?? 0}:{dense?.m_CurveCount ?? 0}:{dense?.m_SampleArray?.Length ?? 0} streamed={streamed?.data?.Length ?? 0}:{streamed?.curveCount ?? 0} const={cc?.data?.Length ?? 0}{(interesting ? "  *" : "")}");
                Console.WriteLine($"  rot={clip.m_RotationCurves?.Length ?? 0}  crot={clip.m_CompressedRotationCurves?.Length ?? 0}  pos={clip.m_PositionCurves?.Length ?? 0}  euler={clip.m_EulerCurves?.Length ?? 0}  scale={clip.m_ScaleCurves?.Length ?? 0}  float={clip.m_FloatCurves?.Length ?? 0}  pptr={clip.m_PPtrCurves?.Length ?? 0}");

                if (!interesting) continue;

                // streamed transform-curve decode sample (CRC path hashes need the prefab
                // transform tree; here just show first-frame raw values)
                var sd = clip.m_MuscleClip?.m_Clip?.m_StreamedClip;
                if (sd != null && sd.curveCount > 0)
                {
                    var frames = sd.ReadData();
                    Console.WriteLine($"  streamed frames={frames.Count} curveCount={sd.curveCount}");
                    if (frames.Count > 0 && clip.m_ClipBindingConstant != null)
                    {
                        var f0 = frames[frames.Count > 2 ? 1 : 0];
                        for (int i = 0; i < Math.Min(3, f0.keyList.Length); i++)
                        {
                            var b = clip.m_ClipBindingConstant.FindBinding(f0.keyList[i].index);
                            Console.WriteLine($"    key[{i}] idx={f0.keyList[i].index} val={f0.keyList[i].value:F4} binding: typeID={b?.typeID} attr={b?.attribute} pathCRC={b?.path}");
                        }
                    }
                }

                if (clip.m_RotationCurves?.Length > 0)
                {
                    var c = clip.m_RotationCurves[0];
                    Console.WriteLine($"  [rot.0] path={c.path} keys={c.curve?.m_Curve?.Length ?? 0}");
                    if (c.curve?.m_Curve != null)
                        foreach (var k in c.curve.m_Curve.Take(3))
                            Console.WriteLine($"    t={k.time:F3}  q=({k.value.X:F4},{k.value.Y:F4},{k.value.Z:F4},{k.value.W:F4})");
                }
                if (clip.m_EulerCurves?.Length > 0)
                {
                    var c = clip.m_EulerCurves[0];
                    Console.WriteLine($"  [eul.0] path={c.path} keys={c.curve?.m_Curve?.Length ?? 0}");
                    if (c.curve?.m_Curve != null)
                        foreach (var k in c.curve.m_Curve.Take(3))
                            Console.WriteLine($"    t={k.time:F3}  e=({k.value.X:F2},{k.value.Y:F2},{k.value.Z:F2})");
                }
                if (clip.m_PositionCurves?.Length > 0)
                {
                    var c = clip.m_PositionCurves[0];
                    Console.WriteLine($"  [pos.0] path={c.path} keys={c.curve?.m_Curve?.Length ?? 0}");
                    if (c.curve?.m_Curve != null)
                        foreach (var k in c.curve.m_Curve.Take(3))
                            Console.WriteLine($"    t={k.time:F3}  p=({k.value.X:F4},{k.value.Y:F4},{k.value.Z:F4})");
                }
                if (clip.m_ScaleCurves?.Length > 0)
                {
                    var c = clip.m_ScaleCurves[0];
                    Console.WriteLine($"  [scl.0] path={c.path} keys={c.curve?.m_Curve?.Length ?? 0}");
                    if (c.curve?.m_Curve != null)
                        foreach (var k in c.curve.m_Curve.Take(3))
                            Console.WriteLine($"    t={k.time:F3}  s=({k.value.X:F3},{k.value.Y:F3},{k.value.Z:F3})");
                }
            }
        }
        Console.WriteLine($"total AnimationClips: {total}");
        if (total == 0)
        {
            Console.WriteLine("(scanning Animator/AnimatorController refs...)");
            foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
            {
                if (o is AnimatorController ac)
                    Console.WriteLine($"  AnimatorController: {ac.m_Name}");
                else if (o is Animation an)
                    Console.WriteLine($"  Animation: clips={an.m_Animations?.Length ?? 0}");
                else if (o is Animator ar && ar.m_GameObject.TryGet<GameObject>(out var ago))
                    Console.WriteLine($"  Animator on GO: {ago.m_Name} ctrl={ar.m_Controller.m_PathID} m_FileID={ar.m_Controller.m_FileID}");
            }
        }
        else
        {
            // also report what GOs carry Animators/Animations (clip owners)
            foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
            {
                if (o is Animation an2 && an2.m_GameObject.TryGet<GameObject>(out var ago2))
                    Console.WriteLine($"  [Animation] GO={ago2.m_Name} clips={an2.m_Animations?.Length ?? 0}");
                else if (o is Animator ar2 && ar2.m_GameObject.TryGet<GameObject>(out var ago3))
                    Console.WriteLine($"  [Animator] GO={ago3.m_Name} ctrl_pathid={ar2.m_Controller.m_PathID} fileid={ar2.m_Controller.m_FileID}");
            }
        }
    }
}
