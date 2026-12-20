// AssetStudioUtility/GltfMaterialBuilder.cs
// Bridge Unity Material -> SharpGLTF MaterialBuilder with embedded PNG textures.
//
// Texture decode uses Texture2D.ConvertToImage (ImageSharp). PNG bytes are embedded
// as buffer views inside the .glb, so a single exported file is self-contained.
//
// Used by:
//   - GltfExporter.ExportToGltf via the submeshMaterials argument (Mesh.ExportToGltfGlb)
//   - TestCLI --scene export: per renderer, BuildMaterialArray(renderer.m_Materials)
//
// Texture convention (Unity Standard shader):
//   _MainTex -> base color   _BumpMap -> normal   _MetallicGlossMap -> metallic/roughness
//   _EmissionMap -> emissive _OcclusionMap -> occlusion
using System.Collections.Concurrent;
using SharpGLTF.Materials;
using SharpGLTF.Memory;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SN = System.Numerics;

namespace AssetStudio
{
    public static class GltfMaterialBuilder
    {
        /// <summary>
        /// A material's shader as recorded in the Unity SOURCE tree (.mat m_Shader GUID ->
        /// .shader/.shadergraph file). Most of this game's shaders are not serialized into any
        /// bundle, so parsed-asset name lookup alone yields "?"; the source-side lookup (installed
        /// by TestCLI's SourceMaterialResolver) fills the true name, the source-file path (relative
        /// to the resolved source tree) and the kind, all of which land in the material's glTF
        /// extras so Godot-side tooling can bind the readable code / VisualShader conversion.
        /// </summary>
        public class ShaderRef
        {
            public string Name;
            public string SourceRel;
            public string Kind;
        }

        public static Func<string, ShaderRef> ShaderLookup;
        // Cache decoded textures across materials in one export session — many materials
        // share the same 2K/4K textures, and PNG encoding is the dominant cost.
        //
        // Keyed by (owning file, pathID), NOT by pathID alone. A Unity path ID is unique only
        // WITHIN one asset file, and the exporters merge many bundles into a single
        // AssetsManager, so two Texture2D objects in different files routinely share a path ID
        // while being entirely different images. Keying on the path ID alone returned whichever
        // texture decoded first for any colliding ID.
        //
        // Reported as BCBlackDaddy.glb carrying the "Mommy" name tag: those two models'
        // textures collide on the path ID and not on the file, so the right model was built
        // from the wrong image. Same class of bug as section 21, which fixed it for meshes.
        //
        // The file discriminator is SerializedFile.fileName because that is what
        // PPtr.TryGetAssetsFile resolves m_FileID through, so this key is exactly the identity
        // a PPtr has. Compared with OrdinalIgnoreCase to match PPtr's own comparison, so the
        // key cannot disagree with what TryGet resolved.
        private static readonly ConcurrentDictionary<(string file, long pathId), MemoryImage> _imageCache =
            new(Environment.ProcessorCount, 4096);
        private static readonly object _initLock = new();
        private static bool _nativeReady;

        /// <summary>Force the TextureDecoder native init before any thread touches it.</summary>
        [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(_nativeReady))]
        internal static void EnsureNative()
        {
            if (_nativeReady) return;
            lock (_initLock)
            {
                if (_nativeReady) return;
                try
                {
                    var _ = typeof(Texture2DDecoder.TextureDecoder);
                    System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(
                        typeof(Texture2DDecoder.TextureDecoder).TypeHandle);
                    _nativeReady = true;
                }
                catch (Exception initEx)
                {
                    var inner = initEx is TypeInitializationException tie ? tie.InnerException : initEx;
                    Console.WriteLine($"[tex] native decoder failed to init: {inner?.GetType().Name}: {inner?.Message}");
                    _nativeReady = true; // don't retry, fail open
                }
            }
        }

        public static void ClearCache() => _imageCache.Clear();

        /// <summary>
        /// Mirror the normal map vertically (negative-Y KHR_texture_transform) as an A/B test.
        ///
        /// WHY THIS IS A TEST, NOT A FIX: mirroring a texture reorders samples, it does not
        /// negate stored values. So this does NOT convert a DirectX-convention normal map to
        /// OpenGL - that needs the green channel inverted. What it DOES do is cancel the
        /// 1-v UV flip the exporter already applies to the normal map's UVs, leaving only the
        /// base colour mirrored. If the seam disappears, the cause is a V-handling mismatch
        /// between the mesh UVs and the normal map; if it does not, the green channel still
        /// needs inverting and this flag is a dead end.
        ///
        /// The transform composes as v_sample = (1 - uvOffset.y) - uvScale.y * v, so it mirrors
        /// whatever Unity's own tiling/offset produced rather than replacing it.
        /// </summary>
        public static bool FlipNormalMapV;

        /// <summary>
        /// Resolve a Unity m_Materials[] array (from MeshRenderer/SkinnedMeshRenderer)
        /// to MaterialBuilders, one per slot. Unresolvable slots yield null so the
        /// exporter falls back to its per-submesh default without shifting indices.
        /// </summary>
        public static MaterialBuilder[] BuildMaterialArray(IReadOnlyList<PPtr<Material>> materials)
        {
            if (materials == null) return null;
            var result = new MaterialBuilder[materials.Count];
            for (int i = 0; i < materials.Count; i++)
            {
                if (materials[i].TryGet<Material>(out var mat) && mat != null)
                {
                    result[i] = FromUnityMaterial(mat);
                }
            }
            return result;
        }

        public static MaterialBuilder FromUnityMaterial(Material mat)
        {
            var builder = new MaterialBuilder(Sanitize(mat.m_Name ?? "material"))
                .WithDoubleSide(true)
                .WithMetallicRoughnessShader();

            // Provenance on the material itself, so the Godot-side import plugin can
            // rebind against the shared library or a custom shader without guessing.
            // glTF: MaterialBuilder.Extras is a JsonNode.
            var shaderName = "?";
            try
            {
                if (mat.m_Shader.TryGet<Shader>(out var sh) && sh?.m_Name != null)
                    shaderName = sh.m_Name;
            }
            catch { }
            ShaderRef srcRef = null;
            try
            {
                srcRef = ShaderLookup?.Invoke(mat.m_Name);
            }
            catch { }
            var resolvedName = shaderName != "?" ? shaderName
                : srcRef != null && !string.IsNullOrEmpty(srcRef.Name) ? srcRef.Name : "?";
            builder.Extras = new System.Text.Json.Nodes.JsonObject
            {
                ["unityMaterial"] = mat.m_Name ?? "",
                ["unityShader"] = resolvedName,
                ["unityWorkflow"] = GetFloat(mat, "_WorkflowMode")?.ToString("F1") ?? "unknown",
                ["unityShaderSource"] = srcRef?.SourceRel,
                ["unityShaderKind"] = srcRef?.Kind,
            };

            // Base color factor from _Color. URP/HDRP also use _BaseColor (same semantic).
            var baseColor = GetColor(mat, "_Color") ?? GetColor(mat, "_BaseColor") ?? new SN.Vector4(1, 1, 1, 1);
            builder.WithBaseColor(baseColor);

            // Default to specular (rougher) so props don't come out mirror-shiny.
            float workflow = GetFloat(mat, "_WorkflowMode") ?? 1f;
            float metallic = workflow >= 0.5f ? (GetFloat(mat, "_Metallic") ?? 0f) : 0f;
            float smoothness = GetFloat(mat, "_Smoothness") ?? GetFloat(mat, "_Glossiness") ?? 0.5f;
            float roughness = 1f - smoothness;

            // Clamp: don't emit fully-smooth mirror finish; floor roughness so textures
            // don't accidentally read as perfect reflectors in Godot's default ambient.
            roughness = Math.Max(roughness, 0.15f);

            builder.WithMetallicRoughness(metallic, roughness);

            // Alpha handling. Unity says how a material clips/blends:
            //   URP: _AlphaClip + _Cutoff, _Surface 1 = transparent,
            //        blend via _SrcBlend/_DstBlend (5/10 = conventional alpha blend).
            //   Built-in Standard: _Mode float (0 opaque, 1 cutout, 2 fade, 3 transparent)
            //        plus keywords ALPHATEST_ON / _ALPHABLEND_ON — 2021.3+ stores these in
            //        m_ValidKeywords, which AssetStudio used to DISCARD (they are captured
            //        on AssetStudio.Material now). Discarding them is why Standard-shader
            //        cutout foliage exported OPAQUE and rendered its clipped-away texels.
            bool hasColorAlpha = baseColor.W < 1f;
            float alphaClip = GetFloat(mat, "_AlphaClip") ?? 0f;
            float cutoff = GetFloat(mat, "_Cutoff") ?? 0.5f;
            bool srcBlendAlpha = (GetFloat(mat, "_SrcBlend") ?? 1f) >= 4.5f && (GetFloat(mat, "_DstBlend") ?? 0f) >= 9.5f;
            float mode = GetFloat(mat, "_Mode") ?? -1f;
            bool kwAlphaTest = HasKeyword(mat, "ALPHATEST");
            bool kwAlphaBlend = HasKeyword(mat, "_ALPHABLEND_ON");
            bool isCutout = alphaClip > 0.25f                       // URP alpha-clip slider
                         || kwAlphaTest                             // Standard ALPHATEST_ON
                         || (mode >= 0.5f && mode < 1.5f);          // _Mode == Cutout
            bool isFadeOrTransparent = mode >= 1.5f && mode <= 3.5f; // _Mode Fade/Transparent
            // NB: the game's Foliage material carries _AlphaClip == 0.5 exactly, so "any
            // believable clip weight" (> .25) is the right test; > .5 would miss it.
            //
            // The cutoff is also forced to an EXPLICIT non-default value when it is 0.5: the
            // glTF default for an absent alphaCutoff is 0.5, but Godot's scene importer was
            // observed honouring alphaMode=MASK only when alphaCutoff was present (Godot's
            // own export writes it; SharpGLTF's omission of the equal-to-default value made
            // the imported materials stay OPAQUE and foliage leaf cards render their clipped
            // texels as white). 0.499 is visually identical and forces the field out.
            if (isCutout)
            {
                var cutoffOut = Math.Clamp(cutoff, 0f, 1f);
                if (Math.Abs(cutoffOut - 0.5f) < 1e-4f) cutoffOut = 0.499f;
                builder.WithAlpha(AlphaMode.MASK, cutoffOut);
            }
            else if (kwAlphaBlend || srcBlendAlpha || isFadeOrTransparent)
            {
                builder.WithAlpha(AlphaMode.BLEND);
            }
            else if (hasColorAlpha && cutoff > 0f)
            {
                // Legacy fallback (no keywords, no _Mode): albedo alpha below 1 with a
                // cutoff present still means cutout.
                var cutoffOut = Math.Clamp(cutoff, 0f, 1f);
                if (Math.Abs(cutoffOut - 0.5f) < 1e-4f) cutoffOut = 0.499f;
                builder.WithAlpha(AlphaMode.MASK, cutoffOut);
            }

            // Emission gate. Unity serializes a stale _EmissionMap slot and _EmissionColor
            // on materials whose emission checkbox is OFF — the renderer only emits when
            // the _EMISSION keyword is set (2021.3+: m_ValidKeywords, authoritative).
            // Exporting the slot unconditionally is what made random map materials GLOW.
            // For legacy keyword-less files, fall back to "emission color is non-black".
            var eCol = GetColor(mat, "_EmissionColor") ?? GetColor(mat, "_EmissiveColor");
            bool kwEmission = HasKeyword(mat, "_EMISSION");
            bool emissionEnabled;
            if (mat.KeywordsAuthoritative)
                emissionEnabled = kwEmission;
            else
                emissionEnabled = kwEmission ||
                    (eCol.HasValue && (eCol.Value.X + eCol.Value.Y + eCol.Value.Z) > 0.003f);

            bool emissiveTexApplied = false;
            bool baseColorTexApplied = false;
            foreach (var env in EnumerateTexEnvs(mat))
            {
                var image = TryGetImage(env.Value.m_Texture);
                if (image == null) continue;

                // Pull UV tiling/offset for this specific texture channel. Unity's
                // UnityTexEnv carries it per-texture (m_Scale/m_Offset); glTF maps that
                // to KHR_texture_transform.
                var uvS = env.Value.m_Scale;
                var uvO = env.Value.m_Offset;
                bool hasUvTransform =
                    (Math.Abs(uvS.X - 1) > 0.001f || Math.Abs(uvS.Y - 1) > 0.001f) ||
                    (Math.Abs(uvO.X) > 0.001f || Math.Abs(uvO.Y) > 0.001f);

                void ApplyTransform(KnownChannel chKey)
                {
                    if (!hasUvTransform) return;
                    var tb = builder.UseChannel(chKey).UseTexture();
                    tb.WithTransform(new SN.Vector2(uvO.X, uvO.Y), new SN.Vector2(uvS.X, uvS.Y));
                }

                switch (env.Key)
                {
                    case "_MainTex":
                    case "_BaseMap":           // URP
                    case "_BaseColorMap":      // HDRP
                        builder.WithBaseColor(image.Value, baseColor);
                        ApplyTransform(KnownChannel.BaseColor);
                        baseColorTexApplied = true;
                        break;
                    case "_BaseColorMapA":     // game custom shader: second/base albedo
                    case "_Albedo":            // game custom shader: plain albedo
                        if (baseColorTexApplied) break;   // a primary albedo already won
                        builder.WithBaseColor(image.Value, baseColor);
                        ApplyTransform(KnownChannel.BaseColor);
                        baseColorTexApplied = true;
                        break;
                    case "_BumpMap":
                    case "_NormalMap":
                        builder.WithNormal(image.Value);
                        ApplyTransform(KnownChannel.Normal);
                        if (FlipNormalMapV)
                        {
                            // Mirror V: v_sample = (1 - offset.y) - scale.y * v. Applied even when
                            // Unity gave no tiling/offset, so the flag alone still flips the map.
                            builder.UseChannel(KnownChannel.Normal).UseTexture().WithTransform(
                                new SN.Vector2(uvO.X, 1f - uvO.Y),
                                new SN.Vector2(uvS.X, -uvS.Y));
                        }
                        break;
                    case "_MetallicGlossMap":
                    case "_MaskMap":           // HDRP: R=metal G=AO A=smooth
                        builder.WithMetallicRoughness(image.Value);
                        ApplyTransform(KnownChannel.MetallicRoughness);
                        break;
                    case "_EmissionMap":
                        if (!emissionEnabled) break;   // stale slot, checkbox off — no glow
                        var e = (eCol ?? SN.Vector4.One);
                        builder.WithEmissive(image.Value, new SN.Vector3(e.X, e.Y, e.Z));
                        ApplyTransform(KnownChannel.Emissive);
                        emissiveTexApplied = true;
                        break;
                    case "_OcclusionMap":
                        builder.WithOcclusion(image.Value);
                        ApplyTransform(KnownChannel.Occlusion);
                        break;
                }
            }

            // Emission enabled with no map: the color alone still glows in Unity.
            if (emissionEnabled && !emissiveTexApplied && eCol.HasValue)
            {
                var rgb = new SN.Vector3(eCol.Value.X, eCol.Value.Y, eCol.Value.Z);
                if (rgb.X + rgb.Y + rgb.Z > 0.003f)
                    builder.WithEmissive(rgb);
            }

            return builder;
        }

        private static IEnumerable<KeyValuePair<string, UnityTexEnv>> EnumerateTexEnvs(Material mat)
        {
            return mat.m_SavedProperties?.m_TexEnvs ?? Enumerable.Empty<KeyValuePair<string, UnityTexEnv>>();
        }

        private static MemoryImage? TryGetImage(PPtr<Texture> texPtr)
        {
            if (texPtr == null) return null;
            Texture2D tex;
            try
            {
                if (!texPtr.TryGet<Texture2D>(out tex) || tex == null) return null;
            }
            catch
            {
                return null; // cross-file pointer to unloaded asset
            }

            var cacheKey = (tex.assetsFile?.fileName ?? "", tex.m_PathID);
            if (_imageCache.TryGetValue(cacheKey, out var cached))
                return cached;

            // Trigger TextureDecoder static init early to surface load errors once (not per-texture)
            EnsureNative();

            try
            {
                using var image = tex.ConvertToImage(true);
                if (image == null)
                {
                    Console.WriteLine($"    [tex] {tex.m_Name}: ConvertToImage returned null (fmt={tex.m_TextureFormat})");
                    return null;
                }
                using var ms = new MemoryStream();
                image.SaveAsPng(ms, new PngEncoder { CompressionLevel = PngCompressionLevel.BestSpeed });
                var memImage = new MemoryImage(ms.ToArray());
                _imageCache[cacheKey] = memImage;
                return memImage;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"    [tex] {tex.m_Name} fmt={tex.m_TextureFormat}: {ex.GetType().Name} {ex.Message}");
                return null;
            }
        }

        private static SN.Vector4? GetColor(Material mat, string name)
        {
            var colors = mat.m_SavedProperties?.m_Colors;
            if (colors == null) return null;
            foreach (var kv in colors)
            {
                if (kv.Key == name)
                    return new SN.Vector4(kv.Value.R, kv.Value.G, kv.Value.B, kv.Value.A);
            }
            return null;
        }

        private static float? GetFloat(Material mat, string name)
        {
            var floats = mat.m_SavedProperties?.m_Floats;
            if (floats == null) return null;
            foreach (var kv in floats)
            {
                if (kv.Key == name) return kv.Value;
            }
            return null;
        }

        /// <summary>Keyword test, case-insensitive contains so "ALPHATEST" matches both the
        /// legacy "ALPHATEST_ON" and 2021.3+ "_ALPHATEST_ON" spellings.</summary>
        private static bool HasKeyword(Material mat, string keyword)
        {
            var kws = mat.Keywords;
            if (kws == null || kws.Length == 0) return false;
            foreach (var kw in kws)
            {
                if (string.IsNullOrEmpty(kw)) continue;
                if (kw.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private static string Sanitize(string name)
        {
            var chars = name.Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray();
            return new string(chars);
        }
    }
}
