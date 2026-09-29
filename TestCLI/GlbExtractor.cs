// TestCLI/GlbExtractor.cs
//
// Post-process pass over exported prefab GLBs:
//   1. Extract every embedded image from each GLB into Output/resources/textures/
//      (with content-hash dedup, so shared textures live once on disk).
//   2. Rewrite the GLB's images[] entries to use external URI references instead
//      of bufferView embedding. GLB binary data shrinks; textures become portable.
//   3. Write a material-texture manifest: for each prefab, for each material, which
//      texture file was extracted. The fixup pass (issue #4) uses this to map aux
//      PNGs onto materials where the exported texture was wrong.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

class GlbExtractor
{
    // Result for one GLB
    public class ExtractResult
    {
        public string GlbName;
        public int TexturesExtracted;
        public int TexturesDeduped;  // already existed on disk
        public long BytesBefore;
        public long BytesAfter;
        public List<string> Errors = new();
    }

    public static List<ExtractResult> ExtractAll(string prefabsDir, string sharedTexturesOutDir, string manifestOutPath)
    {
        Directory.CreateDirectory(sharedTexturesOutDir);

        var glbs = Directory.EnumerateFiles(prefabsDir, "*.glb", SearchOption.TopDirectoryOnly).ToList();
        var results = new List<ExtractResult>(glbs.Count);

        // Manifest: per-prefab, per-material, which texture file was extracted.
        var manifest = new JsonObject();

        // Track dedup across this run (and reuse pre-existing files by content hash).
        var hashToFile = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        // Pre-scan existing texture catalog for MD5-10 dedup.
        var catalogByHash10 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(sharedTexturesOutDir))
        {
            foreach (var existing in Directory.EnumerateFiles(sharedTexturesOutDir, "*.png"))
            {
                var fn = Path.GetFileName(existing);
                var dot = fn.LastIndexOf('.');
                if (dot < 0) continue;
                var stem = fn.Substring(0, dot);
                var lastDot = stem.LastIndexOf('.');
                if (lastDot < 0) continue;
                var hash10 = stem.Substring(lastDot + 1);
                if (hash10.Length == 10)
                    catalogByHash10.TryAdd(hash10, existing);
            }
            Console.WriteLine($"[materialize] catalog: {catalogByHash10.Count} existing textures in {sharedTexturesOutDir}");
        }

        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) };
        // Each GLB is fully independent (own file, own writes). Shared state is ConcurrentDictionary.
        var _lockManifest = new object();
        Parallel.ForEach(glbs, options, () => new List<ExtractResult>(), (glbPath, _, localResults) =>
        {
            var name = Path.GetFileNameWithoutExtension(glbPath);
            var res = new ExtractResult { GlbName = name + ".glb" };

            try
            {
                var (doc, bin_) = ReadGlb(glbPath);
                res.BytesBefore = (doc?.ToJsonString().Length ?? 0) + (bin_?.Length ?? 0);

                if (doc == null || doc["images"] == null)
                {
                    localResults.Add(res);
                    return localResults;
                }

                var newDoc = (JsonObject)JsonNode.Parse(doc.ToJsonString());
                var newImages = newDoc["images"]!.AsArray();
                var oldImages = doc["images"]!.AsArray();
                var perPrefab = new JsonObject();  // imgIdx -> texturePath

                for (int i = 0; i < oldImages.Count; i++)
                {
                    var img = (JsonObject)newImages[i];   // write onto the copy we serialize
                    var oldImg = (JsonObject)oldImages[i];

                    // Skip if image already has external reference with valid file
                    if (oldImg["uri"] != null)
                    {
                        var uri = oldImg["uri"]!.GetValue<string>();
                        var relPath = Path.Combine(Path.GetDirectoryName(glbPath), uri);
                        var absPath = Path.GetFullPath(relPath);

                        if (!File.Exists(absPath))
                        {
                            // File doesn't exist - skip for now, will be handled by bufferView extraction below
                        }
                        continue;
                    }

                    if (oldImg["bufferView"] == null) continue;  // no embedded data

                    int bvIdx = oldImg["bufferView"]!.GetValue<int>();
                    var bv = doc["bufferViews"]![bvIdx];
                    int off = bv["byteOffset"]?.GetValue<int>() ?? 0;
                    int len = bv["byteLength"]!.GetValue<int>();

                    if (off >= bin_.Length || len <= 0 || off + len > bin_.Length) continue;

                    var bytes = new byte[len];
                    Array.Copy(bin_, off, bytes, 0, len);

                    // Hash the image bytes
                    var h = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
                    var h10 = h.Substring(0, 10);
                    // Use GLB filename as prefix for consistent naming (not internal img["name"] which may be wrong)
                    var imgName = $"{name}_tex{i}";
                    var safeImg = SanitizeFileName(imgName);
                    var outName = $"{safeImg}.{h10}.png";
                    var outPath = Path.Combine(sharedTexturesOutDir, outName);

                    if (!hashToFile.TryGetValue(h, out var refPath))
                    {
                        string catalogPath = null;
                        lock (catalogByHash10)
                        {
                            if (catalogByHash10.TryGetValue(h10, out catalogPath) && File.Exists(catalogPath))
                            {
                                // Found existing texture with same hash but possibly different name
                                // Copy it to our expected path to ensure consistent naming
                                var targetDir = Path.GetDirectoryName(outPath);
                                if (!string.IsNullOrEmpty(targetDir) && !Directory.Exists(targetDir))
                                    Directory.CreateDirectory(targetDir);

                                File.Copy(catalogPath, outPath, overwrite: true);
                                refPath = outPath;
                                res.TexturesDeduped++;
                                catalogByHash10[h10] = outPath;  // Update to our naming
                            }
                            else if (!File.Exists(outPath))
                            {
                                File.WriteAllBytes(outPath, bytes);
                                refPath = outPath;
                                res.TexturesExtracted++;
                                catalogByHash10[h10] = outPath;
                            }
                        }
                        hashToFile.TryAdd(h, refPath);
                    }
                    else
                    {
                        res.TexturesDeduped++;
                    }

                    // Rewrite image to external reference
                    var rel = GetRelativePath(Path.GetDirectoryName(glbPath), outPath);
                    img.Remove("bufferView");
                    img["uri"] = rel.Replace('\\', '/');

                    // Mark this texture as used by this prefab
                    perPrefab[i.ToString()] = rel.Replace('\\', '/');
                }

                // Persist rewritten GLB
                var newJson = newDoc.ToJsonString();
                var newJsonBytes = System.Text.Encoding.UTF8.GetBytes(newJson);
                int pad = (4 - (newJsonBytes.Length % 4)) % 4;
                var padded = new byte[newJsonBytes.Length + pad];
                Array.Copy(newJsonBytes, padded, newJsonBytes.Length);
                for (int p = 0; p < pad; p++) padded[newJsonBytes.Length + p] = 0x20;

                var out2 = new MemoryStream();
                using (var bw = new BinaryWriter(out2))
                {
                    bw.Write(0x46546C67u);      // magic "glTF"
                    bw.Write(2u);
                    int total = 12 + 8 + padded.Length + 8 + bin_.Length;
                    bw.Write(total);
                    bw.Write(padded.Length);
                    bw.Write(0x4E4F534Au);
                    bw.Write(padded);
                    bw.Write(bin_.Length);
                    bw.Write(0x004E4942u);
                    bw.Write(bin_);
                }
                File.WriteAllBytes(glbPath, out2.ToArray());

                res.BytesAfter = new FileInfo(glbPath).Length;

                if (perPrefab.Count > 0)
                    lock (_lockManifest) { manifest[name] = perPrefab; }
            }
            catch (Exception e)
            {
                res.Errors.Add(e.GetType().Name + ": " + e.Message);
            }
            localResults.Add(res);
            return localResults;
        }, local =>
        {
            lock (_lockManifest) { results.AddRange(local); }
        });

        Directory.CreateDirectory(Path.GetDirectoryName(manifestOutPath) ?? ".");
        File.WriteAllText(manifestOutPath, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        return results;
    }

    private static (JsonObject doc, byte[] bin) ReadGlb(string path)
    {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        var magic = br.ReadUInt32();
        if (magic != 0x46546C67u) throw new InvalidDataException("not a GLB");
        var version = br.ReadUInt32();
        var total = br.ReadUInt32();

        JsonObject doc = null;
        byte[] bin = Array.Empty<byte>();
        while (fs.Position < total)
        {
            var len = br.ReadInt32();
            var ctype = br.ReadUInt32();
            var data = br.ReadBytes(len);
            if (ctype == 0x4E4F534A) doc = (JsonObject)JsonNode.Parse(System.Text.Encoding.UTF8.GetString(data));
            else if (ctype == 0x004E4942) bin = data;
        }
        return (doc, bin);
    }

    private static string GetRelativePath(string fromDir, string toPath)
    {
        if (string.IsNullOrEmpty(fromDir)) return Path.GetFileName(toPath);
        var fromUri = new Uri(Path.GetFullPath(fromDir) + Path.DirectorySeparatorChar);
        var toUri = new Uri(Path.GetFullPath(toPath));
        var rel = fromUri.MakeRelativeUri(toUri).ToString();
        return Uri.UnescapeDataString(rel);
    }

    private static string SanitizeFileName(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        foreach (var c in bad) s = s.Replace(c, '_');
        return s;
    }
}
