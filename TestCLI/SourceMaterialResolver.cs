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

    /// <summary>The source tree root this resolver was built from (null when none).</summary>
    public string Root => assetsRoot;

    /// <summary>
    /// A material's shader, resolved through the source tree: .mat files store the shader by
    /// GUID (m_Shader: {fileID: 4800000, guid: ...}), and the sibling .meta maps that GUID to
    /// the .shader or .shadergraph file. This fills the shader name the bundles rarely contain
    /// (most of this game's shaders are not serialized into any bundle) and flags ShaderGraphs
    /// so downstream tooling can bind the VisualShader .tres conversions. The lookup handed to
    /// GltfMaterialBuilder is keyed by material name.
    /// </summary>
    private Dictionary<string, GltfMaterialBuilder.ShaderRef> shaderRefByGuid = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, GltfMaterialBuilder.ShaderRef> shaderRefByMat = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Lookup installed into GltfMaterialBuilder; keyed by material name.</summary>
    public GltfMaterialBuilder.ShaderRef TryGetShaderRef(string materialName)
        => materialName != null && shaderRefByMat.TryGetValue(materialName, out var r) ? r : null;

    public static void InstallShaderLookup(SourceMaterialResolver resolver)
    {
        GltfMaterialBuilder.ShaderLookup = resolver == null ? null : resolver.TryGetShaderRef;
    }

    class MatDef
    {
        public string Name;
        public string Path;
        public string BaseMapGuid;      // _BaseMap (URP) or _MainTex (Built-in)
        public string NormalMapGuid;
        public string ShaderGuid;       // m_Shader's guid in the .mat
        public SN.Vector4 BaseColor = new SN.Vector4(1, 1, 1, 1);
    }

    public SourceMaterialResolver(string assetsRoot)
    {
        this.assetsRoot = assetsRoot;
        BuildIndexes();
        IndexConvention();
        ResolveShaderIndexes();
        var matFileCount = Directory.EnumerateFiles(assetsRoot, "*.mat", SearchOption.AllDirectories).Count();
        Console.WriteLine($"  .mat files found: {matFileCount}, parse succeeded for {matsByName.Count}");
        Console.WriteLine($"  convention index: {_conventionIndex.Count} *_BaseMap.png files");
        Console.WriteLine($"  shader index: {shaderRefByGuid.Count} shaders by guid, {shaderRefByMat.Count} by material");
    }

    /// <summary>
    /// Material -> Shader resolution through the source tree. Every .shader/.shadergraph's
    /// sibling .meta gives the GUID -> file map; every .mat's m_Shader guid names the source; the
    /// .shader's first line gives Unity's display name (ShaderGraph graphs are named
    /// 'Shader Graphs/&lt;file>' in-game, matching what materials record).
    /// </summary>
    private void ResolveShaderIndexes()
    {
        foreach (var kv in guidToPath)
        {
            var ext = Path.GetExtension(kv.Value).ToLowerInvariant();
            if (ext != ".shader" && ext != ".shadergraph") continue;
            try
            {
                var shaderRef = new GltfMaterialBuilder.ShaderRef
                {
                    SourceRel = Path.GetRelativePath(assetsRoot, kv.Value),
                    Kind = ext == ".shadergraph" ? "shadergraph" : "shader",
                };
                if (ext == ".shader")
                {
                    // Shader name is not always line 1 — Amplify Shader Editor shaders carry
                    // comment headers (+ BOM, CRLF) before 'Shader "..."'.
                    string name = null;
                    foreach (var line in File.ReadLines(kv.Value))
                    {
                        var match = System.Text.RegularExpressions.Regex.Match(line,
                            @"^\s*Shader\s+""([^""]+)""");
                        if (match.Success) { name = match.Groups[1].Value; break; }
                        if (name == null && line.TrimStart().StartsWith("{")) break; // ran past the header
                    }
                    shaderRef.Name = name;
                }
                else
                {
                    // Unity titles a ShaderGraph shader "<m_Path>/<base file name>"; record the
                    // canonical form plus the bare graph name (both match on lookup).
                    shaderRef.Name = "Shader Graphs/" + Path.GetFileNameWithoutExtension(kv.Value);
                }
                if (!string.IsNullOrEmpty(shaderRef.Name))
                    shaderRefByGuid[kv.Key] = shaderRef;
            }
            catch { }
        }

        foreach (var def in matsByName.Values)
        {
            if (def.ShaderGuid != null && shaderRefByGuid.TryGetValue(def.ShaderGuid, out var shaderRef))
                shaderRefByMat[def.Name] = shaderRef;
        }

        // Hand the bundle-side material builder the bridge for GLTF extras.
        GltfMaterialBuilder.ShaderLookup = TryGetShaderRef;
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
                // A .mat can carry later, empty m_Name: lines (e.g. inside embedded
                // serialization blocks). The last such line must NOT clobber the real name —
                // 246 of 519 .mats here failed to parse because an empty trailing m_Name wiped
                // the name this loop had already read. Keep the first non-empty one.
                var nm = line.TrimStart().Substring(7).Trim();
                if (nm.Length > 0) def.Name = nm;
                continue;
            }
            if (line.TrimStart().StartsWith("m_Shader:"))
            {
                var guidMatch = Regex.Match(line, @"guid:\s*([0-9a-fA-F]+)");
                if (guidMatch.Success)
                    def.ShaderGuid = guidMatch.Groups[1].Value;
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
