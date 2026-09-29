using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using SharpGLTF.Schema2;

namespace AssetStudio
{
    /// <summary>
    /// Writes a model's images as content-addressed files in a shared "textures" folder beside
    /// the model, and points the model at them by relative URI.
    ///
    /// Embedding images as bufferViews (SharpGLTF's ResourceWriteMode.BufferView) copies the
    /// full image into every model that uses it. Measured on the prefabs bundle: 599 image
    /// references but only 297 unique images, so 574 MB of a 1.54 GB export - 53% - was
    /// byte-identical duplicates.
    ///
    /// The file name is the SHA-1 of the image content, so identical images collide onto the
    /// same file no matter which model references them, and re-writing one is a harmless
    /// overwrite of identical bytes. Paths must stay relative: SharpGLTF rejects rooted ones,
    /// and an absolute path would make the model non-portable.
    /// </summary>
    public static class GltfImageDeduper
    {
        public const string FolderName = "textures";

        // When set, every model in the run shares this one folder instead of each output
        // directory getting its own copy. The full texture set is ~505 MB, so pointing the
        // prefab and scene steps at one folder avoids storing it more than once.
        public static string SharedDir { get; set; }

        /// <summary>
        /// When set, <see cref="Externalize"/> refuses to externalize and every caller falls
        /// back to embedding. Set by the prefab exporter's --embed-textures flag so the choice
        /// is honoured consistently by the prefab, scene and per-mesh map writers.
        /// </summary>
        public static bool Embed { get; set; }

        /// <summary>
        /// Per-run tallies, so a caller can report what actually happened. <see cref="SkippedNoPayload"/>
        /// is the interesting one: those images get embedded as bufferViews instead of shared,
        /// which is what made a 12-triangle map GLB 9.7 MB.
        /// </summary>
        public static long ImagesSeen, Externalized, SkippedNoPayload, SkippedNoExtension;

        public static void ResetStats()
        {
            ImagesSeen = Externalized = SkippedNoPayload = SkippedNoExtension = 0;
        }

        /// <summary>Report the tallies for one export so a caller can see what stayed embedded.</summary>
        public static void PrintStats(string label)
        {
            Console.WriteLine($"  [images] {label}: {Externalized}/{ImagesSeen} shared by content hash, " +
                              $"{SkippedNoPayload} had no payload and stay embedded, " +
                              $"{SkippedNoExtension} had no file extension");
        }

        /// <summary>
        /// Externalize every image in <paramref name="model"/>. Images land in
        /// <see cref="SharedDir"/> if set, otherwise in a "textures" folder beside the model.
        /// Returns true if the model was switched to satellite writing, false if it was left
        /// embedded (no usable output directory).
        /// </summary>
        public static bool Externalize(ModelRoot model, string modelPath)
        {
            if (Embed) return false;
            var modelDir = Path.GetDirectoryName(modelPath);
            if (string.IsNullOrEmpty(modelDir)) return false;

            // Resolve the texture folder, and the relative prefix a model must use to reach it.
            string targetDir;
            string prefix;
            if (!string.IsNullOrEmpty(SharedDir))
            {
                targetDir = Path.GetFullPath(SharedDir);
                prefix = Path.GetRelativePath(modelDir, targetDir);
            }
            else
            {
                targetDir = Path.Combine(modelDir, FolderName);
                prefix = FolderName;
            }

            Directory.CreateDirectory(targetDir);
            // glTF URIs always use forward slashes, on every platform.
            prefix = prefix.Replace('\\', '/').TrimEnd('/');
            if (prefix.Length == 0) prefix = ".";

            foreach (var img in model.LogicalImages.ToArray())
            {
                ImagesSeen++;
                var content = img.Content;
                if (content.IsEmpty)
                {
                    // No encoded bytes on this Image. SharpGLTF will encode it at save time and
                    // inline it as a bufferView, so it cannot be shared by content hash.
                    SkippedNoPayload++;
                    continue;
                }
                var ext = content.FileExtension;
                if (string.IsNullOrEmpty(ext)) { SkippedNoExtension++; continue; }
                var hash = Convert.ToHexString(SHA1.HashData(content.Content.Span)).ToLowerInvariant();
                img.AlternateWriteFileName = $"{prefix}/{hash}.{ext}";

                // SharpGLTF's satellite writer only emits a satellite file for an Image whose
                // content it can stream; write the shared file here so the URI is never dangling.
                // The name is the content hash, so rewriting identical bytes is a no-op.
                var shared = Path.Combine(targetDir, hash + "." + ext);
                try
                {
                    if (!File.Exists(shared))
                    {
                        using var fs = File.Create(shared);
                        fs.Write(content.Content.Span);
                    }
                }
                catch (IOException)
                {
                    // A concurrent writer got there first with the same content-addressed name.
                }
                Externalized++;
            }

            return true;
        }
    }
}
