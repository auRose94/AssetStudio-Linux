using System;
using System.IO;
using System.Linq;
using AssetStudio;

// DumpTrs: print raw Unity local TRS for GameObjects matching given names (under the scene file).
class DumpTrs
{
    public static void Run(string sceneBundle, string[] names)
    {
        var am = new AssetsManager();
        am.LoadFiles(sceneBundle);

        var goByPid = new Dictionary<long, GameObject>();
        var trByPid = new Dictionary<long, Transform>();
        var childrenByFather = new Dictionary<long, List<Transform>>();

        SerializedFile sceneFile = null; int best = -1;
        foreach (var f in am.assetsFileList)
        {
            int trs = f.Objects.OfType<Transform>().Count();
            if (trs > best) { best = trs; sceneFile = f; }
        }

        var sceneTrPids = new HashSet<long>();
        foreach (var o in sceneFile.Objects) if (o is Transform t) sceneTrPids.Add(t.m_PathID);

        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
        {
            if (o is GameObject go) goByPid[go.m_PathID] = go;
            else if (o is Transform t) trByPid[t.m_PathID] = t;
        }
        foreach (var t in trByPid.Values)
        {
            var fp = t.m_Father.m_PathID;
            if (fp != 0)
            {
                if (!childrenByFather.TryGetValue(fp, out var l)) childrenByFather[fp] = l = new List<Transform>();
                l.Add(t);
            }
        }

        // Build a name->transform index for the scene file only.
        var nameMap = new Dictionary<string, List<Transform>>(StringComparer.Ordinal);
        foreach (var t in sceneTrPids.Select(id => trByPid[id]))
        {
            goByPid.TryGetValue(t.m_GameObject.m_PathID, out var go);
            var nm = go?.m_Name;
            if (nm == null) continue;
            if (!nameMap.TryGetValue(nm, out var l)) nameMap[nm] = l = new List<Transform>();
            l.Add(t);
        }

        foreach (var nm in names)
        {
            if (!nameMap.TryGetValue(nm, out var list)) { Console.WriteLine($"{nm}: NOT FOUND"); continue; }
            foreach (var t in list)
            {
                var p = t.m_LocalPosition;
                var r = t.m_LocalRotation;
                var s = t.m_LocalScale;
                Console.WriteLine($"{nm}: pos=({p.X},{p.Y},{p.Z}) rot=({r.X},{r.Y},{r.Z},{r.W}) scl=({s.X},{s.Y},{s.Z})");
            }
        }
    }
}
