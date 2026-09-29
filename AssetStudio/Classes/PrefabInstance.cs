// AssetStudio/Classes/PrefabInstance.cs
// Unity's PrefabInstance (ClassID 1001) carries "this scene GameObject is an instance of
// prefab X, with these property modifications". We use it to find the source prefab asset
// for a scene instance — the prefab's original mesh (unbaked), plus the prefab's authored
// root transform.
//
// Ref: Unity editor serializes prefab instances with m_CorrespondingSourceObject refs
//      for each component that originates in the prefab.

using System;
using System.IO;

namespace AssetStudio
{
    public sealed class PrefabInstance : EditorExtension
    {
        public PPtr<Object> m_CorrespondingSourceObject;
        public PPtr<Object> m_SourcePrefab;       // the prefab asset this instance came from

        public PrefabInstance(ObjectReader reader) : base(reader)
        {
            m_CorrespondingSourceObject = new PPtr<Object>(reader);
            m_SourcePrefab = new PPtr<Object>(reader);
        }
    }
}
