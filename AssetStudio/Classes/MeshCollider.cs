using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AssetStudio
{
    /// <summary>
    /// MeshCollider (classID 64).
    ///
    /// This was never added to the classID dispatch, so every collider in a bundle fell through
    /// to the default Object reader and its bytes were discarded. That matters a lot for scene
    /// export: Unity's static batching replaces a renderer's MeshFilter mesh with a
    /// "Combined Mesh (root: X)" whose vertices are baked into the batch root's space, which
    /// destroys per-object placement. The MeshCollider on the same GameObject still references
    /// the ORIGINAL, local-space mesh - that is the mesh that actually needs exporting.
    ///
    /// Note: there is no Collider base class here on purpose. AssetStudio already has an
    /// unrelated Collider type in Avatar.cs (an avatar limb), and the physics-collider base
    /// fields are few enough to read inline.
    ///
    /// Serialized layout for Unity 2020.2+ / format 21+, byte offsets verified against UnityPy
    /// on mainmap_scenes_all.bundle (2,715 colliders, 48-byte objects):
    ///    0..11  m_GameObject    PPtr
    ///   12      m_Enabled       bool   (+3 pad)
    ///   16..27  m_Material      PPtr
    ///   28      m_IsTrigger     bool
    ///   29      m_Convex        bool   <-- NOT 4-aligned; m_Convex directly follows
    ///   30..31  pad
    ///   32..35  m_CookingOptions uint
    ///   36..47  m_Mesh          PPtr
    /// Aligning after m_IsTrigger shifts every later field and yields garbage PPtrs.
    /// </summary>
    public sealed class MeshCollider : Behaviour
    {
        public PPtr<Material> m_Material;
        public bool m_IsTrigger;
        public bool m_Convex;
        public uint m_CookingOptions;
        public PPtr<Mesh> m_Mesh;

        public MeshCollider(ObjectReader reader) : base(reader)
        {
            m_Material = new PPtr<Material>(reader);
            m_IsTrigger = reader.ReadBoolean();
            m_Convex = reader.ReadBoolean();      // no AlignStream here - see layout note
            reader.AlignStream();
            m_CookingOptions = reader.ReadUInt32();
            m_Mesh = new PPtr<Mesh>(reader);
        }
    }
}
