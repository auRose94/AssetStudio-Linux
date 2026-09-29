// TestCLI/ResourceMatcher.cs
//
// Matches Unity assets across bundles using multiple signals (not just name).
// Used to link scene meshes to prefab originals, textures to materials, etc.

using AssetStudio;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

static class ResourceMatcher
{
    /// <summary>
    /// Fingerprint for a mesh — used to match a scene baked-mesh to its prefab original.
    /// </summary>
    public struct MeshFingerprint
    {
        public string Name;
        public int VertexCount;
        public int IndexCount;
        public int SubmeshCount;
        public bool HasSkin;
        public bool HasBlendShapes;
        public long PathID;

        /// <summary>
        /// Quick comparison: name + vertex count eliminates most false positives.
        /// </summary>
        public bool Matches(MeshFingerprint other)
        {
            return VertexCount == other.VertexCount
                && IndexCount == other.IndexCount
                && SubmeshCount == other.SubmeshCount
                && HasSkin == other.HasSkin
                && HasBlendShapes == other.HasBlendShapes
                && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Loose match: vertex count + topology only (for when names diverge post-bake).
        /// </summary>
        public bool LooseMatch(MeshFingerprint other)
        {
            return VertexCount == other.VertexCount
                && IndexCount == other.IndexCount
                && SubmeshCount == other.SubmeshCount;
        }
    }

    public static MeshFingerprint Fingerprint(Mesh mesh)
    {
        return new MeshFingerprint
        {
            Name = mesh.m_Name ?? "",
            VertexCount = mesh.m_VertexCount,
            IndexCount = mesh.m_Indices?.Count ?? 0,
            SubmeshCount = mesh.m_SubMeshes?.Length ?? 0,
            HasSkin = mesh.m_Skin != null && mesh.m_Skin.Length > 0,
            HasBlendShapes = mesh.m_Shapes?.channels != null && mesh.m_Shapes.channels.Length > 0,
            PathID = mesh.m_PathID,
        };
    }

    /// <summary>
    /// Index of all meshes across all loaded asset files, keyed by fingerprint.
    /// </summary>
    public class MeshIndex
    {
        private readonly Dictionary<long, (Mesh mesh, MeshFingerprint fp)> _byPathId = new();
        private readonly List<(Mesh mesh, MeshFingerprint fp)> _all = new();

        public int Count => _all.Count;

        public void Build(AssetsManager am)
        {
            foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
                if (o is Mesh m && m.m_VertexCount > 0)
                {
                    var fp = Fingerprint(m);
                    _byPathId[m.m_PathID] = (m, fp);
                    _all.Add((m, fp));
                }
        }

        /// <summary>
        /// Find the best match for a scene mesh among all indexed meshes.
        /// Prefers exact name+topology match, falls back to loose topology match.
        /// </summary>
        public Mesh FindMatch(Mesh sceneMesh)
        {
            var target = Fingerprint(sceneMesh);

            // Strategy 1: exact fingerprint match (name + all topology)
            foreach (var (m, fp) in _all)
            {
                if (m.m_PathID == sceneMesh.m_PathID) continue; // skip self
                if (fp.Matches(target)) return m;
            }

            // Strategy 2: loose match (topology only, name may differ post-bake)
            foreach (var (m, fp) in _all)
            {
                if (m.m_PathID == sceneMesh.m_PathID) continue;
                if (fp.LooseMatch(target)) return m;
            }

            return null;
        }

        /// <summary>
        /// Find match by name among indexed meshes.
        /// </summary>
        public Mesh FindByName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            foreach (var (m, fp) in _all)
            {
                if (string.Equals(fp.Name, name, StringComparison.OrdinalIgnoreCase))
                    return m;
            }
            return null;
        }
    }

    /// <summary>
    /// Index of textures on disk — matches embedded GLB images to pre-existing catalog files.
    /// </summary>
    public class TextureIndex
    {
        private readonly Dictionary<string, string> _hash10ToPath = new(StringComparer.OrdinalIgnoreCase);
        public int Count => _hash10ToPath.Count;

        /// <summary>
        /// Scan a directory for *.png files with MD5-10 suffix pattern.
        /// e.g. "AnimatableKobold_tex0.f988de77b3.png"
        /// </summary>
        public void Build(string texturesDir)
        {
            if (!Directory.Exists(texturesDir)) return;
            foreach (var png in Directory.EnumerateFiles(texturesDir, "*.png"))
            {
                var fn = Path.GetFileName(png);
                var dot = fn.LastIndexOf('.');
                if (dot < 0) continue;
                // extract the 10-char hash between the last two dots
                var stem = fn.Substring(0, dot);
                var lastDot = stem.LastIndexOf('.');
                if (lastDot < 0) continue;
                var hash10 = stem.Substring(lastDot + 1);
                if (hash10.Length == 10)
                    _hash10ToPath.TryAdd(hash10, png);
            }
        }

        /// <summary>
        /// Check if a texture with this MD5-10 hash already exists on disk.
        /// Returns the path if found, null otherwise.
        /// </summary>
        public string FindByHash10(string hash10)
        {
            if (string.IsNullOrEmpty(hash10) || hash10.Length < 10) return null;
            return _hash10ToPath.TryGetValue(hash10.Substring(0, 10), out var path) ? path : null;
        }

        /// <summary>
        /// Compute MD5-10 hash of raw image bytes and check catalog.
        /// </summary>
        public string FindByBytes(byte[] imageBytes)
        {
            var hash = Convert.ToHexString(MD5.HashData(imageBytes)).ToLowerInvariant();
            return FindByHash10(hash);
        }
    }

    /// <summary>
    /// Match a model name + material name to a texture file in the catalog.
    /// Uses convention: <ModelName>_<MaterialName>_BaseMap or _BaseColor.
    /// </summary>
    public static string FindTextureByConvention(TextureIndex texIndex, string modelName, string materialName)
    {
        if (texIndex == null || string.IsNullOrEmpty(modelName) || string.IsNullOrEmpty(materialName))
            return null;

        // Try common suffixes
        string[] suffixes = { "_BaseMap", "_BaseColor", "_Diffuse", "_Albedo", "" };
        foreach (var suffix in suffixes)
        {
            var pattern = $"{modelName}_{materialName}{suffix}";
            // Scan for matching filenames (brute force, but catalog is small)
            // This is a placeholder — real implementation would need a filename index
        }
        return null;
    }
}
