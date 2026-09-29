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
            builder.Extras = new System.Text.Json.Nodes.JsonObject
            {
                ["unityMaterial"] = mat.m_Name ?? "",
                ["unityShader"] = shaderName,
                ["unityWorkflow"] = GetFloat(mat, "_WorkflowMode")?.ToString("F1") ?? "unknown",
            };

            // Base color factor from _Color. URP/HDRP also use _BaseColor (same semantic).
            var baseColor = GetColor(mat, "_Color") ?? GetColor(mat, "_BaseColor") ?? new SN.Vector4(1, 1, 1, 1);
            builder.WithBaseColor(baseColor);

            // URP stores specular workflow differently from metallic.
            //   _WorkflowMode 0 = Specular (use _SpecColor + _SpecGlossMap; roughness = 1 - smoothness)
            //   _WorkflowMode 1 = Metallic (use _Metallic + _MetallicGlossMap; roughness = 1 - smoothness)
            // Default to specular (rougher) so props don't come out mirror-shiny.
            float workflow = GetFloat(mat, "_WorkflowMode") ?? 1f;
            float metallic = workflow >= 0.5f ? (GetFloat(mat, "_Metallic") ?? 0f) : 0f;
            float smoothness = GetFloat(mat, "_Smoothness") ?? GetFloat(mat, "_Glossiness") ?? 0.5f;
            float roughness = 1f - smoothness;

            // Clamp: don't emit fully-smooth mirror finish; floor roughness so textures
            // don't accidentally read as perfect reflectors in Godot's default ambient.
            roughness = Math.Max(roughness, 0.15f);

            builder.WithMetallicRoughness(metallic, roughness);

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
                        var e = GetColor(mat, "_EmissionColor") ?? GetColor(mat, "_EmissiveColor") ?? SN.Vector4.One;
                        builder.WithEmissive(image.Value, new SN.Vector3(e.X, e.Y, e.Z));
                        ApplyTransform(KnownChannel.Emissive);
                        break;
                    case "_OcclusionMap":
                        builder.WithOcclusion(image.Value);
                        ApplyTransform(KnownChannel.Occlusion);
                        break;
                }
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

        private static string Sanitize(string name)
        {
            var chars = name.Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray();
            return new string(chars);
        }
    }
}
