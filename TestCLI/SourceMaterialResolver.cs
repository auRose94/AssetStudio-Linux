// TestCLI/SourceMaterialResolver.cs
// Resolves Unity source-side Materials (.mat files in Assets/) for prefabs whose bundle
// material is a Unity auto-import placeholder. Cross-references:
//
//   Assets/**/*.mat              -> material name -> texture GUIDs
//   Assets/**/*.meta             -> file GUID -> source texture path
//
// Lets the exporter bind REAL textures (from the Unity project source tree) for prefabs
// that shipped with auto-imported gray placeholder materials.

using AssetStudio;
using SharpGLTF.Materials;
using SharpGLTF.Memory;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SN = System.Numerics;

class SourceMaterialResolver
{
    private readonly string assetsRoot;
    private Dictionary<string, string> guidToPath;
    private Dictionary<string, MatDef> matsByName;
    private Dictionary<string, Image<Rgba32>> texCache;

    class MatDef
    {
        public string Name;
        public string Path;
        public string BaseMapGuid;      // _BaseMap (URP) or _MainTex (Built-in)
        public string NormalMapGuid;
        public SN.Vector4 BaseColor = new SN.Vector4(1, 1, 1, 1);
    }

    public SourceMaterialResolver(string assetsRoot)
    {
        this.assetsRoot = assetsRoot;
        BuildIndexes();
        IndexConvention();
        var matFileCount = Directory.EnumerateFiles(assetsRoot, "*.mat", SearchOption.AllDirectories).Count();
        Console.WriteLine($"  .mat files found: {matFileCount}, parse succeeded for {matsByName.Count}");
        Console.WriteLine($"  convention index: {_conventionIndex.Count} *_BaseMap.png files");
    }

    private void IndexConvention()
    {
        if (_conventionIndexed) return;
        _conventionIndexed = true;
        foreach (var p in Directory.EnumerateFiles(assetsRoot, "*_BaseMap.png", SearchOption.AllDirectories))
        {
            var stem = Path.GetFileNameWithoutExtension(p);
            _conventionIndex.TryAdd(stem, p);
        }
    }

    private void BuildIndexes()
    {
        // GUID -> source file path (from .meta files)
        guidToPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var metaFile in Directory.EnumerateFiles(assetsRoot, "*.meta", SearchOption.AllDirectories))
        {
            try
            {
                string guid = null;
                foreach (var line in File.ReadLines(metaFile))
                {
                    if (line.StartsWith("guid:", StringComparison.Ordinal))
                    {
                        guid = line.Substring(5).Trim();
                        break;
                    }
                }
                if (!string.IsNullOrEmpty(guid))
                {
                    var src = metaFile.Substring(0, metaFile.Length - ".meta".Length);
                    guidToPath[guid] = src;
                }
            }
            catch { }
        }

        // Material name -> .mat def
        matsByName = new Dictionary<string, MatDef>(StringComparer.OrdinalIgnoreCase);
        foreach (var matFile in Directory.EnumerateFiles(assetsRoot, "*.mat", SearchOption.AllDirectories))
        {
            try
            {
                var def = ParseMat(matFile);
                if (def != null && !string.IsNullOrEmpty(def.Name))
                {
                    // First registration wins — Unity allows duplicates; the auto-imported
                    // one typically wins over a stale duplicate in user folders.
                    if (!matsByName.ContainsKey(def.Name))
                        matsByName[def.Name] = def;
                }
            }
            catch { }
        }

        texCache = new Dictionary<string, Image<Rgba32>>(StringComparer.OrdinalIgnoreCase);
    }

    public int MaterialCount => matsByName.Count;
    public int GuidCount => guidToPath.Count;

    /// <summary>
    /// Try to build a real MaterialBuilder for the given bundle Material name. Returns
    /// null if the name looks like a placeholder AND we can't find a better match.
    ///
    /// Resolution strategies (in order):
    ///   1. Parse .mat file with matching name (author-bound materials).
    ///   2. Convention lookup: Textures/&lt;modelName&gt;_&lt;matName&gt;_BaseMap.png —
    ///      covers the Blender-imported-as-auto-material case the bundle holds as a stub.
    /// </summary>
    public MaterialBuilder TryResolve(string bundleMaterialName, string modelNameHint = null, bool allowAnyMatch = false)
    {
        bool isAutoPlaceholder = bundleMaterialName == "Material"
            || bundleMaterialName.StartsWith("submesh_")
            || bundleMaterialName.StartsWith("Material_")
            || bundleMaterialName == "No_Name";

        if (isAutoPlaceholder && !allowAnyMatch) return null;

        // Strategy 1: .mat file by name
        if (matsByName.TryGetValue(bundleMaterialName, out var def))
        {
            var buildFromDef = BuildFromDef(bundleMaterialName, def);
            if (buildFromDef != null) return buildFromDef;
        }

        // Strategy 2: convention <modelName>_<matName>_BaseMap.png.
        // Also try stripping "(Clone)" suffix and trailing "_Prefab".
        if (!string.IsNullOrEmpty(modelNameHint))
        {
            var stripped = StripModelName(modelNameHint);
            foreach (var modelVar in new[] { modelNameHint, stripped })
            {
                if (string.IsNullOrEmpty(modelVar)) continue;
                var keyStem = modelVar + "_" + bundleMaterialName + "_BaseMap";
                if (_conventionIndex.TryGetValue(keyStem, out _))
                {
                    Console.WriteLine($"[conv] HIT: mat={bundleMaterialName} model={modelVar} -> {keyStem}");
                }
                var byConvention = TryResolveByConvention(bundleMaterialName, modelVar);
                if (byConvention != null)
                {
                    Console.WriteLine($"[conv] resolved {bundleMaterialName} via {keyStem}");
                    return byConvention;
                }
            }
        }

        return null;
    }

    private static string StripModelName(string name)
    {
        var n = name;
        if (n.EndsWith("(Clone)")) n = n.Substring(0, n.Length - "(Clone)".Length).TrimEnd();
        if (n.EndsWith("Prefab", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - "Prefab".Length);
        return n;
    }

    private MaterialBuilder BuildFromDef(string name, MatDef def)
    {
        var builder = new MaterialBuilder(name)
            .WithDoubleSide(true)
            .WithMetallicRoughnessShader()
            .WithBaseColor(def.BaseColor);

        if (!string.IsNullOrEmpty(def.BaseMapGuid) && guidToPath.TryGetValue(def.BaseMapGuid, out var texPath))
        {
            var img = LoadImage(texPath);
            if (img != null)
            {
                var pngBytes = ImageToPng(img);
                if (pngBytes != null)
                {
                    builder.WithBaseColor(new MemoryImage(pngBytes), def.BaseColor);
                }
            }
        }

        if (!string.IsNullOrEmpty(def.NormalMapGuid) && guidToPath.TryGetValue(def.NormalMapGuid, out var nrmPath))
        {
            var img = LoadImage(nrmPath);
            if (img != null)
            {
                var pngBytes = ImageToPng(img);
                if (pngBytes != null)
                {
                    builder.WithNormal(new MemoryImage(pngBytes));
                }
            }
        }

        return builder;
    }

    private Image<Rgba32> LoadImage(string path)
    {
        if (texCache.TryGetValue(path, out var cached)) return cached;
        try
        {
            var bytes = File.ReadAllBytes(path);
            var ext = Path.GetExtension(path).ToLowerInvariant();
            Image<Rgba32> img;
            if (ext == ".tga")
            {
                img = Image.Load<Rgba32>(bytes); // ImageSharp TGA
            }
            else if (ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".bmp")
            {
                img = Image.Load<Rgba32>(bytes);
            }
            else
            {
                return null;
            }

            if (texCache.Count > 64) texCache.Clear(); // keep memory bounded; texture atlas is big
            texCache[path] = img;
            return img;
        }
        catch { return null; }
    }

    // ----------------------------------------------------------------
    // Convention lookup: Textures/<model>_<mat>_BaseMap.png
    // Unity's Blender/FBX importer auto-creates a material named after the source
    // model; the .mat file for it doesn't always ship in the bundle, but the texture
    // follows this naming pattern in the source Assets/Textures/ tree.
    // ----------------------------------------------------------------

    private readonly Dictionary<string, string> _conventionIndex = new(StringComparer.OrdinalIgnoreCase);
    private bool _conventionIndexed = false;

    private MaterialBuilder TryResolveByConvention(string matName, string modelName)
    {
        // Find "<modelName>_<matName>_BaseMap" exactly by key.
        var keyStem = modelName + "_" + matName + "_BaseMap";
        if (!_conventionIndex.TryGetValue(keyStem, out var pngPath)) return null;

        var builder = new MaterialBuilder(matName)
            .WithDoubleSide(true)
            .WithMetallicRoughnessShader()
            .WithBaseColor(new SN.Vector4(1, 1, 1, 1));

        // Bind texture via ImageBuilder (persists as image in the GLB).
        if (File.Exists(pngPath))
        {
            builder.WithBaseColor(ImageBuilder.From(File.ReadAllBytes(pngPath), matName + "_BaseMap"));
        }
        else
        {
            Console.WriteLine($"  [conv] {matName}: png path missing {pngPath}");
            return null;
        }

        var normalPath = pngPath.Replace("_BaseMap.png", "_Normal.png");
        if (File.Exists(normalPath))
        {
            builder.WithNormal(ImageBuilder.From(File.ReadAllBytes(normalPath), matName + "_Normal"));
        }
        return builder;
    }

    private byte[] LoadPngBytes(string path)
    {
        try
        {
            using var img = Image.Load<Rgba32>(path);
            using var ms = new MemoryStream();
            img.SaveAsPng(ms, new PngEncoder { CompressionLevel = PngCompressionLevel.BestSpeed });
            return ms.ToArray();
        }
        catch { return null; }
    }

    private static byte[] ImageToPng(Image img)
    {
        using var ms = new MemoryStream();
        img.SaveAsPng(ms, new PngEncoder { CompressionLevel = PngCompressionLevel.BestSpeed });
        return ms.ToArray();
    }

    // Minimal .mat YAML parser: only pulls the fields we care about.
    // Handles \r\n line endings and Unity's `%YAML` preamble.
    private static MatDef ParseMat(string path)
    {
        var def = new MatDef { Path = path };
        var text = File.ReadAllText(path);
        // Strip CR and BOM; Normalize line endings to \n
        var lines = text.Replace("\r", "").TrimStart('﻿').Split('\n');
        bool inProperties = false;
        string currentProp = null;

        foreach (var line in lines)
        {
            if (line.TrimStart().StartsWith("m_Name:"))
            {
                def.Name = line.TrimStart().Substring(7).Trim();
                continue;
            }
            if (line.TrimStart().StartsWith("m_SavedProperties:")) { inProperties = true; continue; }

            if (inProperties)
            {
                var propMatch = Regex.Match(line, @"^\s+-\s+(_\w+):");
                if (propMatch.Success)
                {
                    currentProp = propMatch.Groups[1].Value;
                    continue;
                }

                if (currentProp != null)
                {
                    var texMatch = Regex.Match(line, @"m_Texture:\s+\{fileID:\s*(-?\d+),\s*guid:\s*([0-9a-f]+)");
                    if (texMatch.Success)
                    {
                        var guid = texMatch.Groups[2].Value;
                        switch (currentProp)
                        {
                            case "_BaseMap":
                            case "_BaseColorMap":
                            case "_BaseColorMapA":
                            case "_MainTex":
                                if (def.BaseMapGuid == null) def.BaseMapGuid = guid;
                                break;
                            case "_BumpMap":
                            case "_NormalMap":
                            case "_BumpMapA":
                                if (def.NormalMapGuid == null) def.NormalMapGuid = guid;
                                break;
                        }
                    }

                    var colMatch = Regex.Match(line, @"\{r:\s*([\d.\-eE]+),\s*g:\s*([\d.\-eE]+),\s*b:\s*([\d.\-eE]+),\s*a:\s*([\d.\-eE]+)\}");
                    if (colMatch.Success && (currentProp == "_BaseColor" || currentProp == "_Color"))
                    {
                        def.BaseColor = new SN.Vector4(
                            float.Parse(colMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
                            float.Parse(colMatch.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture),
                            float.Parse(colMatch.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture),
                            float.Parse(colMatch.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture));
                    }
                }
            }
        }

        return string.IsNullOrEmpty(def.Name) ? null : def;
    }
}
