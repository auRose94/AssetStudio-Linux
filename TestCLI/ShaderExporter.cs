using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio;

static class ShaderExporter
{
    public class Result
    {
        public int Shaders;
        public int Succeeded;
        public int Failed;
        public int SpirvFiles;
        public int RawScript;
        public long Bytes;
        public readonly List<string> Warnings = new();
        public List<Entry> Entries = new();
    }

    public class Entry
    {
        public string Name;
        public string File;          // relative to outDir
        public string[] Platforms;   // e.g. DX11, VULKAN_SPIRV
        public string Error;         // set when the ShaderLab text export failed
        public string[] SpirvFiles;  // relative paths, when disassembled
    }

    /// <summary>
    /// Export every Shader object in the manager as readable text:
    ///   &lt;name&gt;.shader       - ShaderConverter's decompiled ShaderLab (properties, passes,
    ///                              subprogram keywords, embedded GLSL/GL programs inlined where supported)
    ///   &lt;name&gt;.&lt;n&gt;.spirv.txt  - SPIR-V disassembly for per-section program code, best effort
    ///   manifest.json      - names, files, failures (written by the caller)
    /// Never throws: each shader is isolated so one bad asset cannot abort the run.
    /// </summary>
    public static Result Export(IEnumerable<Shader> shaders, string outDir, string nameSuffix = "")
    {
        var result = new Result();
        Directory.CreateDirectory(outDir);

        var entries = new ConcurrentBag<Entry>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var shader in shaders)
        {
            result.Shaders++;
            var entry = new Entry { Name = ShaderDisplayName(shader) };
            try
            {
                entry.Platforms = shader.platforms?.Select(p => $"0x{(uint)p:x2} {p}")?.ToArray();
                var text = ShaderConverter.Convert(shader);
                if (string.IsNullOrEmpty(text))
                {
                    // Converter returned nothing (e.g. unhandled version): fall back to the raw
                    // serialized shader text when the asset carries one, so the shader still
                    // exports as SOMETHING readable instead of silently vanishing.
                    text = shader.m_Script is { Length: > 0 } raw
                        ? Encoding.UTF8.GetString(raw)
                        : null;
                    if (text != null) result.RawScript++;
                }

                var fileBase = UniqueName(names, Sanitize(entry.Name) + nameSuffix);
                if (text == null)
                {
                    result.Failed++;
                    entry.Error = "ShaderConverter returned no text (unsupported serialized form)";
                    Console.WriteLine($"  [shaders] FAIL {entry.Name}: {entry.Error}");
                    entries.Add(entry);
                    continue;
                }

                var relPath = fileBase + ".shader";
                File.WriteAllText(Path.Combine(outDir, relPath), text);
                entry.File = relPath;
                result.Succeeded++;
                result.Bytes += text.Length;
                Console.WriteLine($"  [shaders] {entry.Name} -> {relPath} ({text.Length / 1024}KB)");

                try
                {
                    entry.SpirvFiles = ExportSpirv(shader, outDir, fileBase).ToArray();
                    result.SpirvFiles += entry.SpirvFiles.Length;
                }
                catch (Exception se)
                {
                    result.Warnings.Add($"SPIR-V extraction failed for {entry.Name}: {se.Message}");
                }
            }
            catch (Exception e)
            {
                result.Failed++;
                entry.Error = $"{e.GetType().Name}: {e.Message}";
                Console.WriteLine($"  [shaders] FAIL {entry.Name}: {entry.Error}");
            }
            entries.Add(entry);
        }

        result.Entries = entries.OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
        return result;
    }

    /// <summary>
    /// Disassemble SPIR-V program segments (best effort). Called per shader; throws only to the
    /// caller's catch so a bad blob can never take down the export.
    /// </summary>
    static List<string> ExportSpirv(Shader shader, string outDir, string fileBase)
    {
        var written = new List<string>();
        if (shader.compressedBlob == null || shader.platforms == null ||
            shader.offsets == null || shader.compressedLengths == null || shader.decompressedLengths == null)
            return written;

        for (int i = 0; i < shader.platforms.Length; i++)
        {
            // ShaderCompilerPlatform values are the serialized ones; SPIR-V targets land in
            // the 16..18 range (Vulkan variants), DX/Metal/GL programs are ASCII or D3D blobs.
            int plat = (int)shader.platforms[i];
            if (plat < 16 || plat > 18) continue;

            var segments = shader.offsets[i];
            for (int j = 0; j < segments.Length; j++)
            {
                var decompressed = new byte[shader.decompressedLengths[i][j]];
                K4os.Compression.LZ4.LZ4Codec.Decode(
                    shader.compressedBlob, (int)shader.offsets[i][j], (int)shader.compressedLengths[i][j],
                    decompressed, 0, (int)shader.decompressedLengths[i][j]);
                using var br = new BinaryReader(new MemoryStream(decompressed));
                var program = new ShaderProgram(br, shader.version);
                program.Read(br, j);
                foreach (var sub in program.m_SubPrograms)
                {
                    if (sub == null || sub.m_ProgramCode is not { Length: > 0 } code) continue;
                    if (sub.m_ProgramType != ShaderGpuProgramType.SPIRV) continue;
                    try
                    {
                        var dis = SpirVShaderConverter.Convert(code);
                        if (string.IsNullOrWhiteSpace(dis)) continue;
                        var rel = $"{fileBase}.p{i}x{j}.spirv.txt";
                        File.WriteAllText(Path.Combine(outDir, rel), dis);
                        written.Add(rel);
                    }
                    catch (Exception de)
                    {
                        written.Add($"// SPIR-V segment {i}/{j} of {fileBase}: "
                                    + $"disassembly failed ({de.Message}), kept as .spirv.bin below");
                        var rel = $"{fileBase}.p{i}x{j}.spirv.bin";
                        File.WriteAllBytes(Path.Combine(outDir, rel), code);
                        written.Add(rel);
                    }
                }
            }
        }
        return written;
    }

    static string ShaderDisplayName(Shader shader)
    {
        try
        {
            if (!string.IsNullOrEmpty(shader.m_Name)) return shader.m_Name;
            if (shader.m_ParsedForm != null && !string.IsNullOrEmpty(shader.m_ParsedForm.m_Name))
                return shader.m_ParsedForm.m_Name;
        }
        catch { }
        return shader.m_PathID.ToString();
    }

    static string Sanitize(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "unnamed";
        var chars = name.Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '[' || c == ']' || c == '(' || c == ')' || c == ' ' ? c : '_').ToArray();
        var s = new string(chars).Trim();
        return s.Length == 0 ? "unnamed" : s;
    }

    static string UniqueName(HashSet<string> names, string baseName)
    {
        var candidate = baseName;
        int n = 2;
        while (!names.Add(candidate))
        {
            candidate = $"{baseName}_{n++}";
        }
        return candidate;
    }
}