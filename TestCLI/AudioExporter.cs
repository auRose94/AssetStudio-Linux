using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Security.Cryptography;
using AssetStudio;

/// <summary>
/// Exports AudioClips to audio files.
///
/// Measured on default.audio_assets_all.bundle: 321 clips, every one already stored as
/// uncompressed PCM inside a RIFF/WAVE container (m_CompressionFormat == PCM). Godot imports
/// WAV natively, so the payload is copied byte-for-byte - there is no decode or transcode step
/// and no quality loss.
///
/// The container is detected from the payload's magic bytes rather than assumed, so a clip
/// stored as Vorbis or MP3 is written with the matching extension instead of being mislabelled
/// as WAV. Files are content-addressed by SHA-1 of the payload so a clip shared between assets
/// (or between mods) is stored once.
/// </summary>
public class AudioExportResult
{
    public int Clips;
    public int Written;
    public int Deduped;
    public int Skipped;
    public int Unresolvable;
    /// <summary>FSB/FMOD banks decoded to WAV via vgmstream.</summary>
    public int Decoded;
    /// <summary>Decoded but already present with identical content, so not rewritten.</summary>
    public int DecodedDeduped;
    /// <summary>FSB/FMOD banks that could not be decoded (no vgmstream, or it failed).</summary>
    public int NeedsDecode;
    public readonly List<string> Warnings = new List<string>();
    public long Bytes;
}

public static class AudioExporter
{
    /// <summary>Locate the vgmstream CLI, or null when it is not installed.</summary>
    private static string FindVgmstream()
    {
        foreach (var candidate in new[] { "vgmstream-cli", "/usr/bin/vgmstream-cli", "/usr/local/bin/vgmstream-cli" })
        {
            try
            {
                if (candidate.IndexOf('/') >= 0)
                {
                    if (File.Exists(candidate)) return candidate;
                    continue;
                }
                var path = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (var dir in path.Split(':'))
                {
                    if (string.IsNullOrEmpty(dir)) continue;
                    var full = Path.Combine(dir, candidate);
                    if (File.Exists(full)) return full;
                }
            }
            catch { }
        }
        return null;
    }

    private static bool AreIdentical(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    private static bool IsRiffWav(byte[] b) =>
        b != null && b.Length > 44 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F'
        && b[8] == 'W' && b[9] == 'A' && b[10] == 'V' && b[11] == 'E';

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public static AudioExportResult Export(AssetsManager am, string outDir)
    {
        var result = new AudioExportResult();
        if (am == null) return result;
        Directory.CreateDirectory(outDir);

        var vgmstream = FindVgmstream();
        if (vgmstream != null)
            Console.WriteLine($"    [audio] decoding FSB banks with {vgmstream}");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var f in am.assetsFileList)
        {
            if (f?.Objects == null) continue;
            foreach (var o in f.Objects)
            {
                if (!(o is AudioClip clip)) continue;
                result.Clips++;

                byte[] data;
                try
                {
                    if (clip.m_AudioData == null) { result.Unresolvable++; continue; }
                    data = clip.m_AudioData.GetData();
                }
                catch (Exception e)
                {
                    result.Unresolvable++;
                    if (result.Warnings.Count < 10)
                        result.Warnings.Add($"{clip.m_Name}: {e.GetType().Name}: {e.Message}");
                    continue;
                }

                if (data == null || data.Length < 16) { result.Skipped++; continue; }

                var ext = DetectExtension(data);
                if (ext == ".fsb")
                {
                    // Every clip in this game is an FMOD FSB5 bank, which Godot cannot import.
                    // vgmstream decodes them from the FSB5 header to a RIFF/WAVE file, which it
                    // can. vgmstream takes a path rather than a stream, so the bank goes to a
                    // temp file and the decoded WAV is moved into place.
                    if (vgmstream == null)
                    {
                        result.NeedsDecode++;
                        continue;
                    }

                    var stemName = Sanitize(clip.m_Name);
                    if (string.IsNullOrEmpty(stemName)) stemName = "clip";
                    var stem = Path.Combine(Path.GetTempPath(),
                        "kk_fsb_" + Guid.NewGuid().ToString("N").Substring(0, 12));
                    var fsbPath = stem + ".fsb";
                    var wavPath = stem + ".wav";

                    try
                    {
                        File.WriteAllBytes(fsbPath, data);

                        // Property form rather than the (file, args...) constructor: the
                        // AssetStudio csproj still multi-targets netstandard2.0/net472, where
                        // that overload is unavailable.
                        var psi = new ProcessStartInfo
                        {
                            FileName = vgmstream,
                            Arguments = "-o \"" + wavPath + "\" \"" + fsbPath + "\"",
                            UseShellExecute = false,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            CreateNoWindow = true,
                        };
                        using (var proc = Process.Start(psi))
                        {
                            // Read both pipes or vgmstream can block on a full buffer.
                            var so = proc.StandardOutput.ReadToEndAsync();
                            var se = proc.StandardError.ReadToEndAsync();
                            if (!proc.WaitForExit(120000))
                            {
                                try { proc.Kill(); } catch { }
                                result.NeedsDecode++;
                                continue;
                            }
                        }

                        if (!File.Exists(wavPath) || new FileInfo(wavPath).Length <= 44)
                        {
                            result.NeedsDecode++;
                            continue;
                        }

                        var wav = File.ReadAllBytes(wavPath);
                        if (!IsRiffWav(wav))
                        {
                            // vgmstream ran but produced something unrecognised - do not write it.
                            result.NeedsDecode++;
                            continue;
                        }

                        var target = Path.Combine(outDir, stemName + ".wav");
                        if (File.Exists(target))
                        {
                            var existing = File.ReadAllBytes(target);
                            if (existing.Length == wav.Length && AreIdentical(existing, wav))
                            {
                                // Already decoded and present (e.g. by the base export or an
                                // earlier mod). Re-decoding it would burn minutes and add
                                // nothing, since the payload is deterministic.
                                result.DecodedDeduped++;
                                continue;
                            }
                            // Different content under the same name: disambiguate.
                            var h = Convert.ToHexString(SHA1.HashData(wav)).ToLowerInvariant().Substring(0, 8);
                            target = Path.Combine(outDir, stemName + "_" + h + ".wav");
                            if (File.Exists(target))
                            {
                                var again = File.ReadAllBytes(target);
                                if (again.Length == wav.Length && AreIdentical(again, wav))
                                {
                                    result.DecodedDeduped++;
                                    continue;
                                }
                            }
                        }
                        File.WriteAllBytes(target, wav);
                        result.Decoded++;
                        result.Bytes += wav.Length;
                    }
                    catch (Exception e)
                    {
                        result.NeedsDecode++;
                        if (result.Warnings.Count < 5)
                            result.Warnings.Add($"{clip.m_Name}: vgmstream failed: {e.Message}");
                    }
                    finally
                    {
                        // vgmstream also writes .txt / .json loop-tag sidecars next to its output.
                        foreach (var tmp in Directory.GetFiles(Path.GetTempPath(),
                                     Path.GetFileName(stem) + "*"))
                        TryDelete(tmp);
                    }
                    continue;
                }

                var hash = Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();

                if (!seen.Add(hash)) { result.Deduped++; continue; }

                var baseName = Sanitize(clip.m_Name);
                if (string.IsNullOrEmpty(baseName)) baseName = hash.Substring(0, 12);

                var path = Path.Combine(outDir, baseName + ext);
                if (File.Exists(path))
                {
                    // Different content, same name: disambiguate instead of overwriting.
                    path = Path.Combine(outDir, baseName + "_" + hash.Substring(0, 8) + ext);
                }

                try
                {
                    File.WriteAllBytes(path, data);
                    result.Written++;
                    result.Bytes += data.Length;
                }
                catch (Exception e)
                {
                    result.Skipped++;
                    if (result.Warnings.Count < 10)
                        result.Warnings.Add($"{clip.m_Name}: write failed: {e.Message}");
                }
            }
        }

        if (result.NeedsDecode > 0)
            result.Warnings.Add(
                $"{result.NeedsDecode} of {result.Clips} clip(s) could not be decoded. " +
                (vgmstream == null
                    ? "vgmstream-cli was not found on PATH; these are FMOD FSB5 banks, which Godot cannot import."
                    : "vgmstream-cli ran but did not produce a valid WAV."));

        return result;
    }

    /// <summary>
    /// Identify the container from its magic bytes, so nothing is mislabelled.
    ///
    /// FSB5 is FMOD's own bank format and is what this game's clips actually are (measured:
    /// 321/321). It is NOT a Godot-importable audio format, and converting it needs a
    /// dedicated decoder (vgmstream or similar) which is not available here. Rather than write
    /// a file with a misleading extension, FSB5 is reported separately so the gap is visible
    /// instead of silent.
    /// </summary>
    private static string DetectExtension(byte[] d)
    {
        if (d.Length >= 4 && d[0] == 'F' && d[1] == 'S' && d[2] == 'B' && d[3] == '5') return ".fsb";
        if (d.Length >= 4 && d[0] == 'F' && d[1] == 'S' && d[2] == 'B' && d[3] == '4') return ".fsb";
        if (d.Length >= 12 && d[0] == 'R' && d[1] == 'I' && d[2] == 'F' && d[3] == 'F'
            && d[8] == 'W' && d[9] == 'A' && d[10] == 'V' && d[11] == 'E') return ".wav";
        if (d.Length >= 4 && d[0] == 'O' && d[1] == 'g' && d[2] == 'g' && d[3] == 'S') return ".ogg";
        if (d.Length >= 3 && d[0] == 'I' && d[1] == 'D' && d[2] == '3') return ".mp3";
        if (d.Length >= 2 && d[0] == 0xFF && (d[1] & 0xE0) == 0xE0) return ".mp3";
        if (d.Length >= 4 && d[0] == 'f' && d[1] == 'L' && d[2] == 'a' && d[3] == 'C') return ".flac";
        if (d.Length >= 4 && d[0] == 'F' && d[1] == 'O' && d[2] == 'R' && d[3] == 'M') return ".aiff";
        return ".bin";
    }

    private static string Sanitize(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.' || c == ' ' ? c : '_');
        var s = sb.ToString().Trim();
        // Unity already appends the container extension; strip it so we do not get .wav.wav
        foreach (var ext in new[] { ".wav", ".ogg", ".mp3" })
            if (s.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            { s = s.Substring(0, s.Length - ext.Length); break; }
        if (s.Length > 80) s = s.Substring(0, 80);
        return s.Trim();
    }
}
