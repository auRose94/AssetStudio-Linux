using System;
using System.Linq;
using AssetStudio;

class FindAnim
{
    public static void Run(string bundlePath, string goFilter)
    {
        var am = new AssetsManager();
        am.LoadFiles(bundlePath);
        foreach (var f in am.assetsFileList)
        foreach (var o in f.Objects)
        {
            if (o is Animator ar && ar.m_GameObject.TryGet<GameObject>(out var go))
            {
                if (!string.IsNullOrEmpty(goFilter) && !go.m_Name.Contains(goFilter)) continue;
                // find root name
                string root = go.m_Name;
                if (ar.m_GameObject.TryGet<GameObject>(out var g2) && g2.m_Components != null)
                {
                    // skip; just print
                }
                Console.WriteLine($"Animator GO={go.m_Name} file={f.fileName} avatar_pathid={ar.m_Avatar.m_PathID} avatar_fileid={ar.m_Avatar.m_FileID} ctrl_pathid={ar.m_Controller.m_PathID} ctrl_fileid={ar.m_Controller.m_FileID}");
                if (ar.m_Avatar.TryGet<Avatar>(out var av))
                    Console.WriteLine($"  Avatar: {av.m_Name} skeletonBones={av.m_Avatar?.m_AvatarSkeleton?.m_ID?.Length ?? 0} tos={av.m_TOS?.Length ?? 0}");
                if (ar.m_Controller.TryGet<AnimatorController>(out var ctl))
                    Console.WriteLine($"  Controller: {ctl.m_Name}");
            }
        }
    }
}
