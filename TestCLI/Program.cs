using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using AssetStudio;

class Program
{
    // Static cache to avoid redundant bundle loading
    // Key: bundle file path (full path), Value: AssetsManager instance
    private static readonly ConcurrentDictionary<string, AssetsManager> s_bundleCache = new();

    // Directories that may hold Unity *.resS resource payloads. Populated from the game
    // bundle dir and the game's *_Data dir.
    private static List<string> s_resourceRoots = new();
    
    /// <summary>
    /// Load a bundle from disk, reusing cached instances when available.
    /// This avoids redundant parsing of the same bundles during full exports.
    /// </summary>
    static AssetsManager LoadBundle(string filePath, string description = null)
    {
        var fullPath = Path.GetFullPath(filePath);
        if (s_bundleCache.TryGetValue(fullPath, out var cached))
        {
            Console.WriteLine($"  [cache] reuse: {Path.GetFileName(filePath)}");
            return cached;
        }
        
        var am = new AssetsManager();
        try
        {
            // Unity keeps *.resS payload files next to the game's data files, not next to the
            // addressable bundles, so ResourceReader cannot find them by searching the bundle
            // directory alone. Register the game dir (and its parent) as search roots.
            foreach (var root in s_resourceRoots)
                am.AddResourceSearchRoot(root);

            am.LoadFiles(filePath);
            
            s_bundleCache[fullPath] = am;
            if (description != null)
                Console.WriteLine($"  [load] +{description}: {Path.GetFileName(filePath)} ({am.assetsFileList.Count} files)");
            else
                Console.WriteLine($"  [load] loaded: {Path.GetFileName(filePath)} ({am.assetsFileList.Count} files)");
            
            return am;
        }
        catch (Exception e)
        {
            Console.WriteLine($"  [load] skip {description}: {e.Message}");
            return null;
        }
    }
    /// <summary>
    /// Register directories that may contain Unity *.resS payload files. Unity writes those
    /// next to the game's data files (e.g. KoboldKare_Data/), not next to the addressable
    /// bundles, so texture data is otherwise unresolvable - which is what produced the
    /// "Can't find the resource file CAB-....sharedAssets.resS" errors on mod maps.
    /// </summary>
    static void RegisterResourceRoots(string gameBundlesDir, string sceneBundle)
    {
        void AddDir(string d)
        {
            if (string.IsNullOrEmpty(d)) return;
            try { if (Directory.Exists(d)) s_resourceRoots.Add(d); } catch { }
        }

        if (!string.IsNullOrEmpty(gameBundlesDir))
        {
            AddDir(gameBundlesDir);
            // .../aa/<Platform> -> .../aa -> .../aa/../.. = the game's *_Data dir
            var data = Directory.GetParent(gameBundlesDir)?.Parent?.Parent?.FullName;
            AddDir(data);
        }
        if (!string.IsNullOrEmpty(sceneBundle))
        {
            var sd = Path.GetDirectoryName(Path.GetFullPath(sceneBundle));
            AddDir(sd);
            AddDir(Directory.GetParent(sd)?.FullName);
        }
        s_resourceRoots = s_resourceRoots.Distinct().ToList();
        if (s_resourceRoots.Count > 0)
            Console.WriteLine($"  [res] resource search roots: {string.Join(", ", s_resourceRoots)}");
    }

    static void Main(string[] args)
    {
        // Robustness contract: no command may abort the process with a raw unhandled exception
        // (a missing bundle path previously core-dumped). Every command runs inside this guard;
        // failures exit non-zero with a readable message instead.
        try
        {
            MainBody(args);
        }
        catch (Exception e)
        {
            Console.WriteLine($"[error] {e.GetType().Name}: {e.Message}");
            if (e is TypeInitializationException || e.InnerException != null)
                Console.WriteLine($"[error-inner] {e.InnerException?.GetType().Name}: {e.InnerException?.Message}\n{e.InnerException?.StackTrace}");
            Environment.Exit(1);
        }
    }

    static void MainBody(string[] args)
    {
        if (args.Length < 1)
        {
            Console.WriteLine("Usage: TestCLI <path_to_bundle_or_assets> [--gltf] [--no-recalc-normals] [--z-flip]");
            Console.WriteLine("       TestCLI --prefab <bundle> [--out DIR] [--no-recalc-normals] [--anim]");
            Console.WriteLine("       TestCLI --mod <modDir> --game <gameDir> [--out DIR] [--anim]");
            Console.WriteLine("       TestCLI --export-pipeline <bundle_dir> [--out ROOT] [--game DIR] [--source-assets DIR] [--no-anim]");
            Console.WriteLine("       TestCLI --export-ui <outDir> [--design W H] [--res PREFIX] <bundle...>");
            Console.WriteLine("       TestCLI --audit-anims <bundle>   dump AnimationClip metadata");
            Console.WriteLine("       TestCLI --inspect <path> <meshNameFilter>");
            Console.WriteLine("       TestCLI --export-shaders <bundleOrDir> [--out DIR]");
            Console.WriteLine("                  every parsed Shader asset -> decompiled ShaderLab (+ SPIR-V where available)");
            Console.WriteLine("       TestCLI --convert-shadergraphs <sourceAssetsDir> [--out DIR]");
            Console.WriteLine("                  Unity .shadergraph -> Godot VisualShader .tres (+ manifest, + report)");
            return;
        }

        // --flip-normal-v mirrors the normal map vertically (negative-Y KHR_texture_transform).
        // A/B test for the visible seam: see GltfMaterialBuilder.FlipNormalMapV for what this
        // does and does NOT prove. Set here, before any export path runs, so it applies to
        // prefabs, scenes and the full pipeline alike.
        GltfMaterialBuilder.FlipNormalMapV = args.Any(a => a == "--flip-normal-v");
        if (GltfMaterialBuilder.FlipNormalMapV)
            Console.WriteLine("[normal] --flip-normal-v: normal maps will be mirrored in V (A/B test)");

        if (args[0] == "--find075")
        {
            Find075.Run(args[1]);
            return;
        }

        if (args[0] == "--dump-material")
        {
            DumpMaterial.Run(args[1], args.Skip(2).ToArray());
            return;
        }

        if (args[0] == "--shader-refs")
        {
            // --shader-refs <sourceAssetsDir> [materialName ...]
            // Diagnostic: builds the .mat -> m_Shader-guid -> .shader/.shadergraph index and
            // prints resolutions for the named materials (or a sample when none given).
            var srcDir = args[1];
            var resolver = new SourceMaterialResolver(srcDir);
            var names = args.Skip(2).ToList();
            if (names.Count == 0)
                names = new[] { "NewRock", "WaterStream", "KoboldBasic", "Bark URP", "mapped" }.ToList();
            foreach (var name in names)
            {
                var r = resolver.TryGetShaderRef(name);
                Console.WriteLine($"  {name} -> " +
                    (r == null ? "(no .mat binding)" : $"{r.Kind} '{r.Name}' [{r.SourceRel}]"));
            }
            return;
        }

        if (args[0] == "--export-shaders")
        {
            // --export-shaders <bundle|dir> [--out DIR]
            // Exports every Shader asset in the file/dir as decompiled ShaderLab text (plus
            // best-effort SPIR-V disassembly for Vulkan-compiled segments) — the readable form
            // of what each game/mod shader actually does.
            ShadersCommand(args[1], GetArgValue(args, "--out") ?? "output_shaders");
            return;
        }

        if (args[0] == "--convert-shadergraphs")
        {
            // --convert-shadergraphs <sourceAssetsDir> [--out DIR]
            // Unity ShaderGraph graphs -> Godot VisualShader resources (.tres), openable in the
            // visual shader editor; unsupported nodes fall back to Expression stubs and all
            // findings land in the manifest.
            var src = args[1];
            var outs = GetArgValue(args, "--out") ?? "output_shaders";
            var results = ShaderGraphExporter.ConvertAll(src, outs);
            var manifest = Path.Combine(outs, "shadergraph_manifest.json");
            WriteShaderGraphManifest(manifest, results);
            return;
        }

        if (args[0] == "--inspect")
        {
            Inspect(args[1], args.Length > 2 ? args[2] : "");
            return;
        }

        if (args[0] == "--inspect-mod")
        {
            // --inspect-mod <bundle> [materialNamePrefix]
            // The prefix restricts the per-material texture dump, so the output stays small when
            // a bundle has thousands of materials.
            ModInspect.Run(args[1], GetArgValue(args, "--mat") ?? "");
            return;
        }

        if (args[0] == "--audit-anims")
        {
            AuditClip.Run(args[1]);
            return;
        }

        if (args[0] == "--find-crystal")
        {
            FindCrystal.Run(args[1]);
            return;
        }

        if (args[0] == "--check-crystal")
        {
            CheckCrystalTransforms.Run(args.Skip(1).ToArray());
            return;
        }

        if (args[0] == "--list-files")
        {
            ListFiles.Run(args[1]);
            return;
        }

        if (args[0] == "--find-anim")
        {
            FindAnim.Run(args[1], args.Length > 2 ? args[2] : "");
            return;
        }

        if (args[0] == "--anim-debug")
        {
            AnimDebug.Run(args[1], args[2]);
            return;
        }

        if (args[0] == "--probe-map")
        {
            MapProbe.Run(args[1]);
            return;
        }

        if (args[0] == "--terrain-inspect")
        {
            TerrainInspect.Run(args[1]);
            return;
        }

        if (args[0] == "--scan-components")
        {
            ComponentScan.Run(args.Skip(1).ToArray());
            return;
        }

        if (args[0] == "--dump-mono-fields")
        {
            // --dump-mono-fields <scriptName> <bundle...>
            ComponentScan.DumpMonoFields(args.Skip(2).ToArray(), args[1]);
            return;
        }

        if (args[0] == "--dump-object")
        {
            // --dump-object <pathID> <bundle...>
            ComponentScan.DumpObject(args.Skip(2).ToArray(), long.Parse(args[1]));
            return;
        }

        if (args[0] == "--export-ui")
        {
            // --export-ui <outDir> [--design W H] [--res PREFIX] <bundle...>
            UiExporter.Run(args.Skip(1).ToArray());
            return;
        }

        if (args[0] == "--class-stats")
        {
            TerrainInspect.DumpClassIds(args[1]);
            return;
        }

        if (args[0] == "--scene")
        {
            // --scene <scene_bundle> --out <glbPath> [--game <gameDir>] [--source-assets <dir>] [--no-recalc-normals] [--gpu-instancing N]
            var sceneBundle = args[1];
            GltfImageDeduper.SharedDir = GetArgValue(args, "--textures-dir");
            var outPath = GetArgValue(args, "--out") ?? "output_scene.glb";
            var gameDir = GetArgValue(args, "--game");
            var sourceAssets = GetArgValue(args, "--source-assets");
            var recalc = !args.Any(a => a == "--no-recalc-normals");
            var gpuInst = 2;
            var gpuArg = GetArgValue(args, "--gpu-instancing");
            if (gpuArg != null && int.TryParse(gpuArg, out var n)) gpuInst = n;
            SceneExport(sceneBundle, outPath, gameDir, sourceAssets, recalc, gpuInst);
            GltfImageDeduper.PrintStats($"scene {Path.GetFileName(outPath)}");
            return;
        }

        if (args[0] == "--materialize-prefabs")
        {
            // --materialize-prefabs [--prefabs DIR] [--shared-textures DIR] [--manifest PATH]
            var prefabsDir = GetArgValue(args, "--prefabs") ?? "/home/rose/Work/kodot-kare/KodotKare/models/prefabs";
            var sharedTex = GetArgValue(args, "--shared-textures") ?? "/home/rose/Work/kodot-kare/KodotKare/resources/textures";
            var manifest = GetArgValue(args, "--manifest") ?? "/home/rose/Work/kodot-kare/KodotKare/resources/materials/manifest.json";
            var results = GlbExtractor.ExtractAll(prefabsDir, sharedTex, manifest);

            int ok = results.Count(r => r.Errors.Count == 0);
            long bytesBefore = results.Sum(r => r.BytesBefore);
            long bytesAfter = results.Sum(r => r.BytesAfter);
            int extracted = results.Sum(r => r.TexturesExtracted);
            int deduped = results.Sum(r => r.TexturesDeduped);
            Console.WriteLine($"[materialize] prefabs={ok}/{results.Count} textures extracted={extracted} deduped={deduped} bytes {bytesBefore/1e6:F0}MB -> {bytesAfter/1e6:F0}MB");
            foreach (var err in results.Where(r => r.Errors.Count > 0).Take(5))
                Console.WriteLine($"  FAIL {err.GlbName}: {err.Errors[0]}");
            return;
        }
        if (args[0] == "--tscn")
        {
            // --tscn <scene_bundle> [--out path.tscn] [--prefabs DIR] [--project DIR]
            //        [--map NAME] [--source-assets DIR] [--no-recalc-normals]
            var sceneBundle = args[1];
            var outPath = GetArgValue(args, "--out") ?? "output_scene.tscn";
            var prefabsDir = GetArgValue(args, "--prefabs") ?? "/home/rose/Work/kodot-kare/KodotKare/models/prefabs";
            var projectRoot = GetArgValue(args, "--project") ?? "/home/rose/Work/kodot-kare/KodotKare";
            var baseName = Path.GetFileNameWithoutExtension(sceneBundle);
            var mapName = GetArgValue(args, "--map") ?? baseName.Replace("_scenes_all", "");
            var recalc = !args.Any(a => a == "--no-recalc-normals");
            var sourceAssets = GetArgValue(args, "--source-assets");
            var gameDir2 = GetArgValue(args, "--game");
            // The per-mesh map GLBs this writes share one content-addressed texture folder with
            // the prefab step, so the same PNG is not stored once per map as well.
            GltfImageDeduper.SharedDir = GetArgValue(args, "--textures-dir");
            // Honour --embed-textures here too, so the flag means the same thing on this path.
            GltfImageDeduper.Embed = args.Any(a => a == "--embed-textures");
            // --prefab-audit reports how often the name-matched prefab's mesh is actually the
            // mesh the GameObject carried, instead of silently replacing it.
            TscnExporter.PrefabAudit = args.Any(a => a == "--prefab-audit");
            // --bsp-brush-180x emits Rx(180) on the synthetic _mesh child of Quake BSP entities,
            // reproducing the hand-fixed reference scene. OFF by default: the direction could not
            // be verified, and for worldspawn_7595 the measurement says the export is already
            // correct without it. See TscnExporter.IsBspEntity for the derivation.
            TscnExporter.BspBrushChildFlip = args.Any(a => a == "--bsp-brush-180x");
            // MonoBehaviour containers (MonoBehaviourContainer.gd children carrying the full
            // serialized field dict) are ON by default - without them an exported map has no
            // gameplay data at all. --no-mono restores the bare-geometry export (also the
            // baseline for additive-only diffs). --guid-map overrides the script catalog used
            // to resolve class names to guids; --container-script overrides the res:// path.
            TscnExporter.EmitMonoBehaviours = !args.Any(a => a == "--no-mono");
            var guidMapOverride = GetArgValue(args, "--guid-map");
            if (guidMapOverride != null) TscnExporter.GuidMapPath = guidMapOverride;
            var containerScriptOverride = GetArgValue(args, "--container-script");
            if (containerScriptOverride != null) TscnExporter.ContainerScriptResPath = containerScriptOverride;
            RegisterResourceRoots(gameDir2, sceneBundle);
            TscnExport(sceneBundle, outPath, prefabsDir, projectRoot, mapName, recalc, sourceAssets, gameDir2);
            GltfImageDeduper.PrintStats($"tscn {mapName}");
            return;
        }

        if (args[0] == "--dump-materials")
        {
            // --dump-materials <bundle_or_dir> [GameObjectName...]
            DumpMaterials.Run(args[1], args.Skip(2).ToArray());
            return;
        }

        if (args[0] == "--dump-trs")
        {
            // --dump-trs <scene_bundle> <name> [name...]
            DumpTrs.Run(args[1], args.Skip(2).ToArray());
            return;
        }

        if (args[0] == "--export-diag")
        {
            // --export-diag <scene_bundle> [--prefabs DIR]
            var pdir2 = GetArgValue(args, "--prefabs")
                        ?? "/home/rose/Work/kodot-kare/KodotKare/models/prefabs";
            ExportDiag.Run(args[1], pdir2);
            return;
        }

        if (args[0] == "--ptr-probe")
        {
            // --ptr-probe <scene_bundle> [bundleDir]
            var bd = args.Length > 2
                ? args[2]
                : Path.GetDirectoryName(Path.GetFullPath(args[1]));
            PtrProbe.Run(args[1], bd);
            return;
        }

        if (args[0] == "--meshfilter-probe")
        {
            // --meshfilter-probe <scene_bundle> <game_dir> <GO name>...
            MeshFilterProbe.Run(args[1], args[2], args.Skip(3).ToArray());
            return;
        }

        if (args[0] == "--audio")
        {
            // --audio <bundle_dir_or_bundle> <out_dir>
            var am2 = new AssetsManager();
            var src = args[1];
            if (Directory.Exists(src))
                foreach (var b in Directory.GetFiles(src, "*_assets_all.bundle")) am2.LoadFiles(b);
            else
                am2.LoadFiles(src);
            var ar = AudioExporter.Export(am2, args[2]);
            Console.WriteLine($"audio: {ar.Written} written, {ar.Deduped} deduped, " +
                              $"{ar.Skipped} skipped, {ar.Unresolvable} unresolvable, {ar.Bytes / 1e6:F1} MB");
            foreach (var w in ar.Warnings) Console.WriteLine("  WARN " + w);
            return;
        }

        if (args[0] == "--batch-diag")
        {
            // --batch-diag <scene_bundle> [bundle_dir]
            BatchDiag.Run(args[1], args.Length > 2 ? args[2] : null);
            return;
        }

        if (args[0] == "--prim-probe")
        {
            PrimProbe.Run();
            return;
        }

        if (args[0] == "--ext-diag")
        {
            // --ext-diag <scene_bundle> [bundle_dir]
            var bd = args.Length > 2 ? args[2] : null;
            ExtDiag.Run(args[1], bd);
            return;
        }

        if (args[0] == "--bundle-probe")
        {
            // --bundle-probe <bundle>
            BundleProbe.Run(args[1]);
            return;
        }

        if (args[0] == "--ibm-oracle")
        {
            // --ibm-oracle <bundle> <meshName> <m0,m1,...,m15 expected glTF colmajor>
            var exp = args.Length > 3
                ? args[3].Split(',').Select(double.Parse).ToArray()
                : null;
            IbmOracle.Run(args[1], args[2], exp);
            return;
        }

        if (args[0] == "--bindpose")
        {
            // --bindpose <bundle> <meshName> [jointIndex]
            BindPoseProbe.Run(args[1], args[2],
                args.Length > 3 ? int.Parse(args[3]) : 0);
            return;
        }

        if (args[0] == "--tscn-probe")
        {
            // --tscn-probe <scene_bundle> [--prefabs <dir>]
            var pb = args[1];
            var pdir = GetArgValue(args, "--prefabs") ?? "/home/rose/Work/kodot-kare/KodotKare/models/prefabs";
            TscnProbe.Run(pb, pdir);
            return;
        }

        if (args[0] == "--find-prefabs-in-scene")
        {
            // --find-prefabs-in-scene <scene_bundle>
            // Dumps how many GameObjects have PrefabInstance companions and what prefabs they map to.
            FindPrefabInstances.Run(args[1]);
            return;
        }

        if (args[0] == "--probe-instance")
        {
            ProbeInstance.Run(args[1], args.Length > 2 ? args[2] : "");
            return;
        }

        if (args[0] == "--probe-prefab")
        {
            ProbeInstance.ProbePrefab(args[1], args.Length > 2 ? args[2] : "");
            return;
        }

        if (args[0] == "--prefab")
        {
            var path = args[1];
            var outDir = GetArgValue(args, "--out") ?? "output_prefabs";
            var recalc = !args.Any(a => a == "--no-recalc-normals");
            var sourceAssets = GetArgValue(args, "--source-assets");
            var withAnims = args.Any(a => a == "--anim");
            var onlyNames = GetArgValue(args, "--only");
            // Share images between models by default; --embed-textures opts back in to
            // self-contained single-file GLBs.
            PrefabExporter.SetEmbedImages(args.Any(a => a == "--embed-textures"));
            GltfImageDeduper.SharedDir = GetArgValue(args, "--textures-dir");
            PrefabExport(path, outDir, recalc, sourceAssets, withAnims, onlyNames);
            return;
        }

        if (args[0] == "--mod")
        {
            var modDir = args[1];  // mod's StandaloneWindows64/ dir
            var gameBundlesDir = GetArgValue(args, "--game");  // game's StandaloneWindows64/ dir for cross-refs
            var outDir = GetArgValue(args, "--out") ?? $"output_mods/{Path.GetFileName(modDir.TrimEnd(Path.DirectorySeparatorChar))}";
            var recalc = !args.Any(a => a == "--no-recalc-normals");
            var sourceAssets = GetArgValue(args, "--source-assets");
            var withAnims = args.Any(a => a == "--anim");
            ModExport(modDir, gameBundlesDir, outDir, recalc, sourceAssets, withAnims);
            return;
        }

        if (args[0] == "--all-mods")
        {
            var workshopDir = args[1];  // content/1102930/
            var gameBundlesDir = GetArgValue(args, "--game");
            var outDir = GetArgValue(args, "--out") ?? "output_mods/all";
            var recalc = !args.Any(a => a == "--no-recalc-normals");
            var sourceAssets = GetArgValue(args, "--source-assets");
            AllModsExport(workshopDir, gameBundlesDir, outDir, recalc, sourceAssets);
            return;
        }

        if (args[0] == "--export-pipeline")
        {
            // --export-pipeline <bundle_dir> [--out <outputRoot>] [--game <gameDir>]
            //        [--source-assets <dir>] [--no-recalc-normals] [--no-anim]
            //
            // Full pipeline:
            //   1. Load all bundles from <bundle_dir>
            //   2. Export prefabs → models/prefabs/*.glb (animations always, opt-out via --no-anim)
            //   3. Extract textures → resources/textures/*.png (MD5-10 dedup, skip existing)
            //   4. Export scenes → resources/scenes/*.tscn (referencing prefab GLBs)
            //   5. Write manifest → resources/materials/manifest.json
            var bundleDir = args[1];
            var outRoot = GetArgValue(args, "--out") ?? "/home/rose/Work/kodot-kare/KodotKare";
            var gameDir = GetArgValue(args, "--game");
            var sourceAssets = GetArgValue(args, "--source-assets");
            var recalc = !args.Any(a => a == "--no-recalc-normals");
            var withAnims = !args.Any(a => a == "--no-anim");
            // --textures-dir lets several pipeline runs (e.g. one per mod) share one
            // content-addressed image folder instead of each storing its own copy of the
            // base game's textures.
            ExportPipeline(bundleDir, outRoot, gameDir, sourceAssets, recalc, withAnims,
                           GetArgValue(args, "--textures-dir"),
                           skipPrefabs: args.Any(a => a == "--skip-prefabs"),
                           existingPrefabsDir: GetArgValue(args, "--prefabs"),
                           sharedAudioDir: GetArgValue(args, "--audio-dir"),
                           modOnly: args.Any(a => a == "--mod-only"),
                           resPrefix: GetArgValue(args, "--res-prefix") ?? "")
                .ConfigureAwait(false).GetAwaiter().GetResult();
            return;
        }

        string filePath = args[0];
        bool exportGltf = args.Any(a => a == "--gltf");
        bool recalcNormals = !args.Any(a => a == "--no-recalc-normals");


        if (!File.Exists(filePath))
        {
            Console.WriteLine("File not found: " + filePath);
            return;
        }

        try
        {
            var assetsManager = LoadBundle(filePath);
            if (assetsManager == null) return;
            Console.WriteLine("Loaded " + assetsManager.assetsFileList.Count + " assets files.");

            string outputDir = exportGltf ? "output_gltf" : "output";
            Directory.CreateDirectory(outputDir);

            foreach (var assetsFile in assetsManager.assetsFileList)
            {
                Console.WriteLine("Processing: " + assetsFile.fileName);
                foreach (var asset in assetsFile.Objects)
                {
                    if (asset is Mesh mesh)
                    {
                        Console.WriteLine("Found Mesh: " + mesh.m_Name + " Vertices: " + mesh.m_VertexCount);
                        try
                        {
                            string extension = exportGltf ? ".glb" : ".obj";
                            string exportPath = Path.Combine(outputDir, Sanitize(mesh.m_Name) + extension);

                            if (exportGltf)
                            {
                                mesh.ExportToGltf(exportPath, true, recalcNormals);
                            }
                            else
                            {
                                using (var writer = new StreamWriter(exportPath))
                                {
                                    writer.WriteLine("# Exported by AssetStudio");
                                    writer.WriteLine("o " + mesh.m_Name);
                                    for (int i = 0; i < mesh.m_Vertices.Length; i += 3)
                                    {
                                        writer.WriteLine("v " + mesh.m_Vertices[i] + " " + mesh.m_Vertices[i + 1] + " " + mesh.m_Vertices[i + 2]);
                                    }
                                    for (int i = 0; i < mesh.m_Indices.Count; i += 3)
                                    {
                                        writer.WriteLine("f " + (mesh.m_Indices[i] + 1) + " " + (mesh.m_Indices[i + 1] + 1) + " " + (mesh.m_Indices[i + 2] + 1));
                                    }
                                }
                            }
                            Console.WriteLine("Exported to: " + exportPath);
                        }
                        catch (Exception e)
                        {
                            Console.WriteLine("ERROR: " + e.Message);
                            Console.WriteLine(e.StackTrace);
                        }
                    }
                }
            }
        }
        catch (Exception e)
        {
            Console.WriteLine("FATAL ERROR: " + e.Message);
            Console.WriteLine(e.StackTrace);
        }
    }

    static string GetArgValue(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }

    /// <summary>
    /// Walk a mod's StandaloneWindows64 directory, loading all *_assets_all.bundle files
    /// plus the main game's default.* bundles for cross-references. Uses caching to avoid
    /// redundant bundle parsing across multiple mod exports.
    /// </summary>
    static void ModExport(string modDir, string gameBundlesDir, string outDir, bool recalcNormals, string sourceAssetsDir, bool withAnimations = false)
    {
        var am = new AssetsManager();
        var modGoPathIds = new HashSet<long>();

        // Load game bundles into cache (will be reused across mods)
        // The base set the scene/prefab exporters need for PPtr resolution, plus the bundles
        // that were previously never opened at all. default.audio holds 321 AudioClips;
        // default.cosmetics / default.equipment / default.plants contain real MeshRenderers
        // and Texture2Ds, so skipping them dropped visible content (see README section 17).
        string[] gameBundleNames = {
            "default.prefabs_assets_all.bundle",
            "default.materials_assets_all.bundle",
            "default.textures_assets_all.bundle",
            "default.meshes_assets_all.bundle",
            "default.audio_assets_all.bundle",
            "default.cosmetics_assets_all.bundle",
            "default.equipment_assets_all.bundle",
            "default.plants_assets_all.bundle",
            "default.penises_assets_all.bundle",
            "default.reagents_assets_all.bundle",
            "default.config_assets_all.bundle",
            "default.shaders_assets_all.bundle",
        };
        if (!string.IsNullOrEmpty(gameBundlesDir) && Directory.Exists(gameBundlesDir))
        {
            // Also pick up the name-hashed companion bundles (they never match the *_assets_all
            // pattern): unitybuiltinshaders carries Unity's built-in extra Shader asset, so
            // materials referencing built-ins can resolve their shader name.
            var hashedNames = Directory
                .EnumerateFiles(gameBundlesDir, "*.bundle")
                .Where(f =>
                {
                    var n = Path.GetFileName(f);
                    return n.EndsWith("_unitybuiltinshaders.bundle", StringComparison.OrdinalIgnoreCase)
                        || n.EndsWith("_monoscripts.bundle", StringComparison.OrdinalIgnoreCase);
                })
                .Select(f => Path.GetFileName(f))
                .ToList();
            foreach (var name in gameBundleNames.Concat(hashedNames).Distinct().ToArray())
            {
                var bp = Path.Combine(gameBundlesDir, name);
                if (File.Exists(bp))
                {
                    LoadBundle(bp, "game " + name);
                    // Merge cached bundle into am by re-reading just this file
                    var cachedAm = s_bundleCache[Path.GetFullPath(bp)];
                    foreach (var assetFile in cachedAm.assetsFileList)
                        if (!am.assetsFileList.Any(x => x.fileName == assetFile.fileName))
                            am.assetsFileList.Add(assetFile);
                }
            }
        }

        // Load mod bundle into cache and am
        foreach (var bp in Directory.EnumerateFiles(modDir, "*_assets_all.bundle"))
        {
            if (LoadBundle(bp, "mod bundle") != null)
            {
                var cachedAm = s_bundleCache[Path.GetFullPath(bp)];
                foreach (var assetFile in cachedAm.assetsFileList)
                    if (!am.assetsFileList.Any(x => x.fileName == assetFile.fileName))
                        am.assetsFileList.Add(assetFile);

                // index the newly added GameObjects
                var lastFile = cachedAm.assetsFileList.Last();
                foreach (var o in lastFile.Objects)
                    if (o is GameObject) modGoPathIds.Add(o.m_PathID);
            }
        }
        Console.WriteLine($"  mod owns {modGoPathIds.Count} GameObjects");

        SourceMaterialResolver resolver = null;
        if (!string.IsNullOrEmpty(sourceAssetsDir) && Directory.Exists(sourceAssetsDir))
        {
            resolver = new SourceMaterialResolver(sourceAssetsDir);
        }

        Directory.CreateDirectory(outDir);
        var results = PrefabExporter.ExportAll(am, outDir, recalcNormals, resolver,
            rootFilter: goPathId => modGoPathIds.Contains(goPathId), withAnimations: withAnimations,
            animSourceDir: sourceAssetsDir);

        int ok = results.Count(r => r.Error == null && r.MeshCount > 0);
        int failed = results.Count(r => r.Error != null);
        int withTex = results.Count(r => r.TextureCount > 0);
        Console.WriteLine($"\nMod export: {ok}/{results.Count} prefabs ({failed} failed, {withTex} with textures)");
    }

    /// <summary>
    /// Iterate all workshop mods in a content/&lt;appid&gt;/ directory and export each.
    /// Skips mods without a StandaloneWindows64 dir (source-only mods).
    /// </summary>
    static void AllModsExport(string workshopDir, string gameBundlesDir, string outDir, bool recalcNormals, string sourceAssetsDir)
    {
        if (!Directory.Exists(workshopDir))
        {
            Console.WriteLine($"workshop dir not found: {workshopDir}");
            return;
        }
        Directory.CreateDirectory(outDir);

        var modIds = Directory.EnumerateDirectories(workshopDir)
            .Select(d => Path.GetFileName(d))
            .OrderBy(x => x)
            .ToList();

        Console.WriteLine($"Found {modIds.Count} mod directories.");
        int processed = 0, exported = 0, skipped = 0;

        foreach (var modId in modIds)
        {
            var windir = Path.Combine(workshopDir, modId, "StandaloneWindows64");
            if (!Directory.Exists(windir) || !Directory.EnumerateFiles(windir, "*_assets_all.bundle").Any())
            {
                skipped++;
                continue;
            }

            var modOut = Path.Combine(outDir, modId);
            Console.WriteLine($"\n=== mod {modId} -> {modOut} ===");

            try
            {
                ModExport(windir, gameBundlesDir, modOut, recalcNormals, sourceAssetsDir);
                exported++;
            }
            catch (Exception e)
            {
                Console.WriteLine($"  FAILED: {e.Message}");
            }
            processed++;
        }

        Console.WriteLine($"\n=== Mod sweep complete. Processed {processed}, exported {exported}, skipped {skipped} (no game-format bundle). ===");
    }

    static void PrefabExport(string path, string outDir, bool recalcNormals, string sourceAssetsDir = null, bool withAnimations = false, string onlyNames = null)
    {
        var am = new AssetsManager();

        SourceMaterialResolver resolver = null;
        if (!string.IsNullOrEmpty(sourceAssetsDir) && Directory.Exists(sourceAssetsDir))
        {
            Console.WriteLine($"[source-resolver] indexing {sourceAssetsDir}...");
            resolver = new SourceMaterialResolver(sourceAssetsDir);
            Console.WriteLine($"[source-resolver] indexed {resolver.MaterialCount} materials, {resolver.GuidCount} guids");
        }

        // Single-pass bundle set: prefabs reference mesh/material/texture siblings by path ID.
        var dir = Path.GetDirectoryName(path);
        string[] siblings = {
            "default.prefabs_assets_all.bundle",
            "default.materials_assets_all.bundle",
            "default.textures_assets_all.bundle",
            "default.meshes_assets_all.bundle",
        };
        foreach (var s in siblings)
        {
            var p = Path.Combine(dir, s);
            if (File.Exists(p))
            {
                LoadBundle(p, "sibling " + s);
                // Merge into am
                var cachedSibling = s_bundleCache[Path.GetFullPath(p)];
                foreach (var f in cachedSibling.assetsFileList)
                    if (!am.assetsFileList.Any(x => x.fileName == f.fileName))
                        am.assetsFileList.Add(f);
                // Re-parent onto am so PPtr cross-file lookups see every bundle.
                am.AdoptFiles(am.assetsFileList);
            }
        }
        // Always load the target last so its file ID lands at the expected slot.
        if (Path.GetFileName(path) != siblings[0])
        {
            LoadBundle(path, "target");
            var cachedTarget = s_bundleCache[Path.GetFullPath(path)];
            foreach (var f in cachedTarget.assetsFileList)
                if (!am.assetsFileList.Any(x => x.fileName == f.fileName))
                    am.assetsFileList.Add(f);
            // Re-parent onto am so PPtr cross-file lookups see every bundle.
            am.AdoptFiles(am.assetsFileList);
        }

        Func<long, bool> rootFilter = null;
        if (!string.IsNullOrEmpty(onlyNames))
        {
            var want = onlyNames.Split(',').Select(x => x.Trim())
                               .Where(x => x.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Console.WriteLine($"[prefab] --only: {string.Join(", ", want)}");
            var ids = new HashSet<long>();
            foreach (var f in am.assetsFileList)
                foreach (var o in f.Objects)
                    if (o is GameObject g && g.m_Name != null && want.Contains(g.m_Name))
                        ids.Add(g.m_PathID);
            Console.WriteLine($"[prefab] matched {ids.Count} root GameObjects");
            rootFilter = pid => ids.Contains(pid);
        }

        var results = PrefabExporter.ExportAll(am, outDir, recalcNormals, resolver, rootFilter: rootFilter,
            withAnimations: withAnimations, animSourceDir: sourceAssetsDir);

        int ok = results.Count(r => r.Error == null && r.MeshCount > 0);
        int failed = results.Count(r => r.Error != null);
        int withTex = results.Count(r => r.TextureCount > 0);
        long totalBytes = results.Where(r => r.Error == null).Sum(r => r.Bytes);

        Console.WriteLine($"\nPrefabs exported: {ok}/{results.Count} ({failed} failed, {withTex} with textures, {totalBytes/1e6:F1}MB total)");
        // Prefabs whose root GameObject carried the MeshFilter, so the root's axis fix had no
        // child to fold into. These used to export lying on their side (see README section 25).
        Console.WriteLine($"  root-mesh refolded onto a synthetic node: {PrefabExporter.RootGeometryRefolded}");
        Console.WriteLine($"  skinned renderers with no bind poses, exported rigid: {PrefabExporter.RigidFromUnskinned}");

        // Cleanup manifest: flag prefabs needing manual material assignment
        var placeholders = results.Where(r => r.Error == null && r.HasPlaceholderMaterial).ToList();
        var manifestPath = Path.Combine(outDir, "_materials_manifest.txt");
        using (var w = new StreamWriter(manifestPath))
        {
            w.WriteLine("# Prefab material cleanup manifest");
            w.WriteLine($"# Generated {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            w.WriteLine("# Each line: <glb>\\t<materials>\\t<textures>");
            w.WriteLine("# Placeholder = Unity auto-import material or no textures embedded.");
            w.WriteLine();
            foreach (var r in placeholders.OrderBy(p => p.Name))
            {
                w.WriteLine($"{r.Name}.glb\tmats=[{string.Join(",", r.MaterialNames)}]\ttex={r.TextureCount}");
            }
            w.WriteLine();
            w.WriteLine($"# Total placeholders needing manual fix: {placeholders.Count}");
        }
        Console.WriteLine($"Cleanup manifest: {manifestPath} ({placeholders.Count} placeholder prefabs)");

        // Report the largest and any failures
        if (GltfExporter.LastTangentRunTris >= 0)
            Console.WriteLine($"  [tan] tangent generation: last mesh {GltfExporter.LastTangentRunTris} tris / " +
                              $"{GltfExporter.LastTangentRunVerts} verts; " +
                              $"{GltfExporter.LastTangentRunDegenerate} zero-normal fallbacks so far this run");
        foreach (var r in results.Where(r => r.Error != null).Take(10))
            Console.WriteLine($"  FAIL {r.Name}: {r.Error}");
        foreach (var r in results.Where(r => r.Error == null).OrderByDescending(r => r.Bytes).Take(5))
            Console.WriteLine($"  {r.Name,-40} {r.NodeCount,3} nodes {r.MeshCount,2} meshes {r.TextureCount,2} tex {r.Bytes/1e6,5:F2}MB");
    }

    /// <summary>
    /// Export a Unity scene (e.g. mainmap_scenes_all.bundle) to a single GLB with
    /// EXT_mesh_gpu_instancing for repeated (mesh, materials) pairs. Uses caching
    /// to avoid redundant bundle parsing.
    /// </summary>
    static void SceneExport(string sceneBundle, string outPath, string gameBundlesDir, string sourceAssetsDir, bool recalcNormals, int gpuInstancing)
    {
        var am = new AssetsManager();
        
        // Load main scene bundle into cache
        LoadBundle(sceneBundle, "scene");
        
        var cachedAm = s_bundleCache[Path.GetFullPath(sceneBundle)];
        foreach (var f in cachedAm.assetsFileList)
            if (!am.assetsFileList.Any(x => x.fileName == f.fileName))
                am.assetsFileList.Add(f);
        // Re-parent onto am so PPtr cross-file lookups see every bundle.
        am.AdoptFiles(am.assetsFileList);

        Console.WriteLine($"[scene] loaded {Path.GetFileName(sceneBundle)} ({am.assetsFileList.Count} files)");

        // Game bundle siblings for cross-references (mesh lib, materials, textures).
        var sceneDir = Path.GetDirectoryName(sceneBundle);
        string[] siblings = {
            "default.prefabs_assets_all.bundle",
            "default.meshes_assets_all.bundle",
            "default.materials_assets_all.bundle",
            "default.textures_assets_all.bundle",
            "mainmap_assets_all.bundle",
        };
        foreach (var s in siblings)
        {
            var p = Path.Combine(sceneDir, s);
            if (File.Exists(p))
            {
                LoadBundle(p, "[scene] +" + s);
                // Merge into am
                var cachedSibling = s_bundleCache[Path.GetFullPath(p)];
                foreach (var f in cachedSibling.assetsFileList)
                    if (!am.assetsFileList.Any(x => x.fileName == f.fileName))
                        am.assetsFileList.Add(f);
                // Re-parent onto am so PPtr cross-file lookups see every bundle.
                am.AdoptFiles(am.assetsFileList);
            }
        }

        SourceMaterialResolver resolver = null;
        if (!string.IsNullOrEmpty(sourceAssetsDir) && Directory.Exists(sourceAssetsDir))
        {
            resolver = new SourceMaterialResolver(sourceAssetsDir);
        }

        var result = SceneExporter.Export(am, outPath, recalcNormals, resolver, gpuInstancing);

        if (result.Error != null)
        {
            Console.WriteLine($"[scene] FAILED: {result.Error}");
            return;
        }

        Console.WriteLine($"\n[scene] saved {outPath}");
        Console.WriteLine($"  nodes:        {result.TotalNodes}");
        Console.WriteLine($"  unique meshes: {result.TotalMeshes}");
        Console.WriteLine($"  mesh instances: {result.TotalInstances} ({(double)result.TotalInstances / Math.Max(1, result.TotalMeshes):F1}x reuse)");
        Console.WriteLine($"  skinned:      {result.Skinned}");
        Console.WriteLine($"  materials:    {result.TotalMaterials}");
        Console.WriteLine($"  textures:     {result.TotalTextures}");
        Console.WriteLine($"  bytes:        {result.Bytes / 1e6:F1}MB");
    }

    static void TscnExport(string sceneBundle, string outPath, string prefabsDir, string projectRoot,
        string mapName, bool recalcNormals, string sourceAssets, string gameBundlesDir = null)
    {
        var am = new AssetsManager();
        
        // Load main scene bundle into cache
        LoadBundle(sceneBundle, "scene");
        
        var cachedAm = s_bundleCache[Path.GetFullPath(sceneBundle)];
        foreach (var f in cachedAm.assetsFileList)
            if (!am.assetsFileList.Any(x => x.fileName == f.fileName))
                am.assetsFileList.Add(f);
        // Re-parent onto am so PPtr cross-file lookups see every bundle.
        am.AdoptFiles(am.assetsFileList);

        int sceneFilesCount = am.assetsFileList.Count;
        Console.WriteLine($"[tscn] loaded {Path.GetFileName(sceneBundle)} ({sceneFilesCount} asset file(s))");

        // Sibling bundles for cross-references (mesh/material/texture data lives outside the scene file).
        var sceneDir = Path.GetDirectoryName(Path.GetFullPath(sceneBundle));
        string[] siblings = {
            "default.prefabs_assets_all.bundle",
            "default.meshes_assets_all.bundle",
            "default.materials_assets_all.bundle",
            "default.textures_assets_all.bundle",
            "mainmap_assets_all.bundle",
        };
        var searchDirs = new List<string> { sceneDir };
        if (!string.IsNullOrEmpty(gameBundlesDir) && Directory.Exists(gameBundlesDir) &&
            !string.Equals(Path.GetFullPath(gameBundlesDir), Path.GetFullPath(sceneDir),
                           StringComparison.Ordinal))
            searchDirs.Add(gameBundlesDir);
        var loadedSiblingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void LoadAndMergeSibling(string p, string label)
        {
            if (!loadedSiblingPaths.Add(Path.GetFullPath(p))) return;
            LoadBundle(p, label);
            // Merge into am
            var cachedSibling = s_bundleCache[Path.GetFullPath(p)];
            foreach (var f in cachedSibling.assetsFileList)
                if (!am.assetsFileList.Any(x => x.fileName == f.fileName))
                    am.assetsFileList.Add(f);
            // Re-parent onto am so PPtr cross-file lookups see every bundle.
            am.AdoptFiles(am.assetsFileList);
        }
        foreach (var s in siblings)
        {
            var p = searchDirs.Select(d => Path.Combine(d, s)).FirstOrDefault(File.Exists);
            if (p != null)
                LoadAndMergeSibling(p, "[tscn] +" + s);
        }
        // MonoScripts live in a name-hashed companion bundle (<hash>_monoscripts.bundle)
        // the exact-name list above can never name. Without it a MonoBehaviour's m_Script
        // PPtr does not resolve and every container would fall back to
        // unity_class="MonoBehaviour". Glob so a game update with a new hash keeps working.
        foreach (var d in searchDirs)
            foreach (var p in Directory.Exists(d)
                     ? Directory.EnumerateFiles(d, "*_monoscripts.bundle") : Enumerable.Empty<string>())
                LoadAndMergeSibling(p, "[tscn] +" + Path.GetFileName(p));

        // The scene hierarchy is the file with the most Transforms among the scene bundle's files.
        var sceneFile = am.assetsFileList.Take(sceneFilesCount)
            .MaxBy(f => f.Objects.OfType<Transform>().Count());
        Console.WriteLine($"[tscn] scene file: {sceneFile.fileName}");

        SourceMaterialResolver resolver = null;
        if (!string.IsNullOrEmpty(sourceAssets) && Directory.Exists(sourceAssets))
        {
            Console.WriteLine($"[tscn] source-resolver: {sourceAssets}");
            resolver = new SourceMaterialResolver(sourceAssets);
        }

        var result = TscnExporter.Export(am, sceneFile, outPath, prefabsDir, projectRoot, mapName, recalcNormals, resolver);

        if (result.Error != null)
        {
            Console.WriteLine($"[tscn] FAILED: {result.Error}");
            foreach (var w in result.Warnings.Take(10)) Console.WriteLine($"  warn: {w}");
            return;
        }

        Console.WriteLine($"\n[tscn] wrote {outPath} ({result.Bytes / 1024}KB)");
        Console.WriteLine($"  nodes: {result.TotalNodes}  (prefab instances: {result.PrefabInstances}, mesh nodes: {result.MeshNodes}, containers: {result.Containers})");
        Console.WriteLine($"  [mono] {result.MonoBehaviours} MonoBehaviour container(s) " +
                          $"({(TscnExporter.EmitMonoBehaviours ? "on" : "OFF --no-mono")}): " +
                          $"{result.MonoClassResolved} real class name(s), {result.MonoGuidResolved} guid(s) from the catalog, " +
                          $"{result.MonoScriptUnresolved} unresolved script ref(s) fell back to \"MonoBehaviour\", " +
                          $"{result.MonoNoFields} without a typetree; {result.MonoNameCollisions} name collision(s)");
        if (TscnExporter.EmitMonoBehaviours && result.MonoPrefabEmit > 0)
            Console.WriteLine($"  [mono] {result.MonoPrefabEmit} prefab-internal container(s): " +
                $"{result.MonoPrefabClassResolved} real class name(s), {result.MonoPrefabScriptUnresolved} unresolved");
        Console.WriteLine($"  static-batched recovery: {result.RecoveredFromCollider} objects " +
                          $"({result.RecoveredDistinctMeshes} distinct meshes) via MeshCollider, " +
                          $"{result.BakedPrefabMatched} handled by prefab instance, " +
                          $"{result.BakedIdentity} baked blobs at identity, " +
                          $"{result.BakedDuplicatesSuppressed} duplicate renderers collapsed");
        Console.WriteLine($"  built-in primitives substituted: {result.BuiltinPrimitives} " +
                          $"(meshes in Unity's unshipped 'unity default resources')");
        Console.WriteLine($"  static-batch submeshes: {result.BatchedBlobs} blob(s) emitted, " +
                          $"{result.BatchedSubmeshOwned} renderer(s) own a submesh already inside one, " +
                          $"{result.BatchedEmptyRenderers} renderer(s) Unity gave no geometry (subMeshCount=0)");
        if (result.BlobMaterialSlotCount > 0)
            Console.WriteLine($"  [blob-mats] {result.BlobMaterialSlots}/{result.BlobMaterialSlotCount} baked-blob submesh slot(s) got a material from an owning renderer");
        Console.WriteLine($"  meshes exported: {result.MeshesExported}  (failed: {result.MeshesFailed}, skinned: {result.Skinned})");
        // Same counters the pipeline summary prints, on this code path too. They were only on
        // ExportPipeline, which meant a --tscn run - the one used for every map - showed
        // nothing at all about what the normal pipeline did.
        Console.WriteLine($"  [normals] {GltfExporter.LastNormalMeshesKeptUnity} mesh(es) kept Unity's own normals " +
                          $"because they corroborated the emitted winding, " +
                          $"{GltfExporter.LastNormalMeshesRecalced} did not and were recalculated");
        Console.WriteLine($"  [normals] {GltfExporter.LastNormalRecomputedVerts} vertex normal(s) from the " +
                          $"recalculate-outside pass, {GltfExporter.LastNormalRestoredAuthored} restored from the " +
                          $"authored value (no incident face)");
        Console.WriteLine($"  [normals] kept-Unity path filled {GltfExporter.LastNormalKeptPathRepaired} zero-length " +
                          $"authored normal(s) from the mesh's own faces, " +
                          $"{GltfExporter.LastNormalKeptPathUnrepairable} had no incident face");
        Console.WriteLine($"  [normals] {GltfExporter.LastNormalUndecidablePatches} coplanar patch(es) covering " +
                          $"{GltfExporter.LastNormalUndecidableFaces} face(s) had no outward evidence and kept " +
                          $"Unity's authored winding (these used to be mirrored blind)");
        Console.WriteLine($"  [normals] winding propagated across {GltfExporter.LastNormalPropagationFaces} face(s) " +
                          $"within shared patches, {GltfExporter.LastNormalPropagationFlips} flipped");
        Console.WriteLine($"  [glb-path] {TscnExporter.GlbPathsClaimed} per-mesh GLB path(s) claimed, " +
                          $"{TscnExporter.GlbPathCollisions} collision(s) where a DIFFERENT mesh wanted a " +
                          $"name already taken (those exports used to overwrite each other silently)");
        Console.WriteLine($"  [bsp-flip] {TscnExporter.BspBrushChildFlips} _mesh child(ren) given Rx(180) " +
                          $"(--bsp-brush-180x is {(TscnExporter.BspBrushChildFlip ? "ON" : "OFF")}; " +
                          $"the hand-fixed reference has 2249 of 2383 in the construct map)");
        if (result.NoMeshTally != null && result.NoMeshTally.Count > 0)
        {
            int totalNoMesh = result.NoMeshTally.Sum(x => x.count);
            Console.WriteLine($"  [no-mesh] {totalNoMesh} node(s) left with no geometry, by reason:");
            foreach (var (what, n) in result.NoMeshTally)
                Console.WriteLine($"      {n,5}x  {what}");
        }
        if (result.PrefabAudit != null && result.PrefabAudit.Count > 0)
        {
            // A prefab instance REPLACES the mesh the GameObject actually had. The match is by
            // name, so it is a guess; print how often that guess agrees with the real mesh.
            var byPrefab = result.PrefabAudit
                .GroupBy(a => (a.prefab, a.how))
                .Select(g => new
                {
                    prefab = g.Key.prefab,
                    how = g.Key.how,
                    prefabMesh = g.First().prefabMesh,
                    n = g.Count(),
                    ownNames = g.Where(a => a.ownMesh != null).Select(a => a.ownMesh)
                                 .GroupBy(x => x).OrderByDescending(x => x.Count())
                                 .Take(3).Select(x => $"{x.Key}x{x.Count()}").ToList(),
                })
                .OrderByDescending(x => x.n)
                .ToList();
            int tot = result.PrefabAudit.Count;
            int byId = result.PrefabAudit.Count(a => a.how == "mesh-id");
            int byName = result.PrefabAudit.Count(a => a.how == "name");
            int agree = result.PrefabAudit.Count(a => a.ownMesh != null && a.ownMesh == a.prefabMesh);
            Console.WriteLine($"  [prefab-match] {tot} instances: {byId} matched by exact Unity mesh identity, " +
                              $"{byName} fell back to a NAME guess ({100.0 * byName / Math.Max(1, tot):F1}%)");
            Console.WriteLine($"  [prefab-audit] the prefab's mesh equals the GameObject's own mesh in " +
                              $"{agree} ({100.0 * agree / Math.Max(1, tot):F1}%), " +
                              $"{result.PrefabAudit.Count(a => a.ownMesh == null)} had no resolvable own mesh");
            // The only rows that are actually evidence of a WRONG match: the object's own mesh
            // resolved, the match came from the name fallback, and the mesh it uses is not the
            // mesh the prefab contains. Rows with ownMesh == null are undecidable, not wrong.
            var wrong = result.PrefabAudit
                .Where(a => a.how == "name" && a.ownMesh != null && a.prefabMesh != null
                            && a.ownMesh != a.prefabMesh)
                .GroupBy(a => (a.prefab, a.prefabMesh, a.ownMesh))
                .Select(g => new { g.Key.prefab, g.Key.prefabMesh, g.Key.ownMesh, n = g.Count() })
                .OrderByDescending(x => x.n)
                .ToList();
            int undecidable = result.PrefabAudit.Count(a => a.ownMesh == null);
            Console.WriteLine($"  [prefab-match] verdicts on the {byName} name-guessed instances: " +
                              $"{wrong.Sum(x => x.n)} DISAGREE with the prefab's mesh, " +
                              $"{byName - wrong.Sum(x => x.n) - undecidable} agree, " +
                              $"{undecidable} undecidable (no own mesh)");
            foreach (var r in wrong.Take(20))
                Console.WriteLine($"      WRONG {r.n,4}x prefab {r.prefab,-26} has mesh {r.prefabMesh,-22} " +
                                  $"but the object uses {r.ownMesh}");
        }
        foreach (var w in result.Warnings.Take(10))
            Console.WriteLine($"  warn: {w}");
        if (result.Warnings.Count > 10)
            Console.WriteLine($"  ... +{result.Warnings.Count - 10} more warnings");
    }

    static void Inspect(string path, string filter)
    {
        const string AXES = "XYZ";
        var am = LoadBundle(path);
        if (am == null) return;
        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
                if (o is Mesh m && (filter == "" || m.m_Name.Contains(filter)))
                {
                    Console.WriteLine($"{m.m_Name}: verts={m.m_VertexCount} tris={m.m_Indices.Count / 3} subMeshes={m.m_SubMeshes?.Length ?? 0}");
                    if (m.m_SubMeshes != null)
                        foreach (var s in m.m_SubMeshes)
                            Console.WriteLine($"  sub: firstByte={s.firstByte} indexCount={s.indexCount} topo={s.topology} baseVertex={s.baseVertex}");

                    // Orientation ground truth. The .tscn node transforms are already proven
                    // correct against --dump-trs, so a mesh that renders inverted has to be
                    // wrong in the DATA. This prints Unity's own AABB and normal spread so
                    // that can be checked without any inference about frame conventions.
                    if (m.m_Vertices != null && m.m_Vertices.Length >= 3)
                    {
                        float lo0 = float.MaxValue, lo1 = float.MaxValue, lo2 = float.MaxValue;
                        float hi0 = float.MinValue, hi1 = float.MinValue, hi2 = float.MinValue;
                        for (int i = 0; i + 2 < m.m_Vertices.Length; i += 3)
                        {
                            float x = m.m_Vertices[i], y = m.m_Vertices[i + 1], z = m.m_Vertices[i + 2];
                            if (x < lo0) lo0 = x; if (x > hi0) hi0 = x;
                            if (y < lo1) lo1 = y; if (y > hi1) hi1 = y;
                            if (z < lo2) lo2 = z; if (z > hi2) hi2 = z;
                        }
                        float ex = hi0 - lo0, ey = hi1 - lo1, ez = hi2 - lo2;
                        var ext = new[] { ex, ey, ez };
                        int flatAxis = 0, tallAxis = 0;
                        for (int k = 1; k < 3; k++)
                        {
                            if (ext[k] < ext[flatAxis]) flatAxis = k;
                            if (ext[k] > ext[tallAxis]) tallAxis = k;
                        }
                        Console.WriteLine($"  aabb: [{ex:F3}, {ey:F3}, {ez:F3}]  " +
                                          $"thinnest={AXES[flatAxis]} tallest={AXES[tallAxis]}  " +
                                          $"min=[{lo0:F3}, {lo1:F3}, {lo2:F3}]");
                    }

                    if (m.m_Normals != null && m.m_Normals.Length >= 3)
                    {
                        double sx = 0, sy = 0, sz = 0, mag = 0;
                        int n = 0, up = 0, down = 0, zero = 0;
                        for (int i = 0; i + 2 < m.m_Normals.Length; i += 3)
                        {
                            float x = m.m_Normals[i], y = m.m_Normals[i + 1], z = m.m_Normals[i + 2];
                            float L = (float)Math.Sqrt(x * x + y * y + z * z);
                            if (L < 1e-6f) { zero++; continue; }
                            x /= L; y /= L; z /= L;
                            sx += x; sy += y; sz += z; mag += L; n++;
                            if (y > 0.5f) up++;
                            if (y < -0.5f) down++;
                        }
                        if (n > 0)
                        {
                            double L2 = Math.Sqrt(sx * sx + sy * sy + sz * sz);
                            string mean = L2 > 1e-9
                                ? $"({sx / L2:F3}, {sy / L2:F3}, {sz / L2:F3})"
                                : "(balanced - no dominant direction)";
                            Console.WriteLine($"  normals: n={n} zero={zero} " +
                                              $"mean={mean} up>0.5={up} down<-0.5={down} " +
                                              $"({100.0 * up / n:F1}% up, {100.0 * down / n:F1}% down)");
                        }
                    }
                    else
                    {
                        Console.WriteLine("  normals: none");
                    }

                    // UV0 extents, from Unity's own array.
                    //
                    // Needed for the atlas case: the bellcollar mod puts all seven collar name
                    // tags in ONE 512x1024 texture (PLATES_NEW) and selects between them with a
                    // per-material V offset, so which tag a collar shows is decided entirely by
                    // geometry UVs plus that offset. The exported plate quad's V span measured
                    // 0.4622 - 3.24 tag heights, where showing exactly one tag needs 0.1429, so
                    // every collar showed a third of the atlas. Whether that span is the
                    // exporter's doing or the mod's own is decided by comparing this range with
                    // the GLB's, which is what this prints.
                    if (m.m_UV0 != null && m.m_UV0.Length >= 2)
                    {
                        float u0 = float.MaxValue, u1 = float.MinValue;
                        float w0 = float.MaxValue, w1 = float.MinValue;
                        int cnt = 0;
                        for (int v = 0; v + 1 < m.m_UV0.Length; v += 2)
                        {
                            if (float.IsNaN(m.m_UV0[v]) || float.IsInfinity(m.m_UV0[v]) ||
                                float.IsNaN(m.m_UV0[v + 1]) || float.IsInfinity(m.m_UV0[v + 1])) continue;
                            if (m.m_UV0[v] < u0) u0 = m.m_UV0[v];
                            if (m.m_UV0[v] > u1) u1 = m.m_UV0[v];
                            if (m.m_UV0[v + 1] < w0) w0 = m.m_UV0[v + 1];
                            if (m.m_UV0[v + 1] > w1) w1 = m.m_UV0[v + 1];
                            cnt++;
                        }
                        if (cnt > 0)
                            Console.WriteLine($"  uv0: n={cnt} u=[{u0:F4}, {u1:F4}] span={u1 - u0:F4}" +
                                              $"  v=[{w0:F4}, {w1:F4}] span={w1 - w0:F4}");
                    }
                    else
                    {
                        Console.WriteLine("  uv0: none");
                    }
                }

        // Textures, with the owning file and path ID.
        //
        // A Unity path ID is unique only WITHIN one asset file. The exporters merge many
        // bundles into a single AssetsManager, so two Texture2D objects in different files can
        // carry the same path ID while being entirely different images - which is how a
        // decoded-texture cache keyed on the path ID alone served one model another model's
        // artwork. Printing file + pathID is what makes such a collision checkable.
        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
                if (o is Texture2D t && (filter == "" || t.m_Name.Contains(filter)))
                    Console.WriteLine($"tex {t.m_Name}: file={f.fileName} pathID={t.m_PathID} " +
                                      $"{t.m_Width}x{t.m_Height} fmt={t.m_TextureFormat}");
    }

    /// <summary>
    /// Unified pipeline: load bundles → export prefabs → extract textures → export scenes.
    /// </summary>
    /// <param name="skipPrefabs">
    /// Skip the prefab step. A mod that only adds a map does not need the base game's whole
    /// prefab library re-exported into its own output root (466 MB per mod).
    /// </param>
    /// <param name="existingPrefabsDir">
    /// An already-exported prefab library for scenes to instance against, used when
    /// <paramref name="skipPrefabs"/> is set.
    /// </param>
    static async Task ExportPipeline(string bundleDir, string outRoot, string gameDir, string sourceAssetsDir,
        bool recalcNormals, bool withAnimations, string sharedTexturesDir = null,
        bool skipPrefabs = false, string existingPrefabsDir = null, string sharedAudioDir = null,
        bool modOnly = false, string resPrefix = "")
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Console.WriteLine($"=== Unity → Godot Pipeline ===");
        Console.WriteLine($"  bundle dir:  {bundleDir}");
        Console.WriteLine($"  output root: {outRoot}");

        // ---- Load all bundles (with caching) ----
        var am = new AssetsManager();

        // Load game bundles for cross-references (load into cache, then merge into am)
        // The base set the scene/prefab exporters need for PPtr resolution, plus the bundles
        // that were previously never opened at all. default.audio holds 321 AudioClips;
        // default.cosmetics / default.equipment / default.plants contain real MeshRenderers
        // and Texture2Ds, so skipping them dropped visible content (see README section 17).
        string[] gameBundleNames = {
            "default.prefabs_assets_all.bundle",
            "default.materials_assets_all.bundle",
            "default.textures_assets_all.bundle",
            "default.meshes_assets_all.bundle",
            "default.audio_assets_all.bundle",
            "default.cosmetics_assets_all.bundle",
            "default.equipment_assets_all.bundle",
            "default.plants_assets_all.bundle",
            "default.penises_assets_all.bundle",
            "default.reagents_assets_all.bundle",
            "default.config_assets_all.bundle",
            "default.shaders_assets_all.bundle",
        };
        if (!string.IsNullOrEmpty(gameDir) && Directory.Exists(gameDir))
        {
            // Exact defaults, plus the name-hashed companion bundles that never match the
            // *_assets_all pattern: unitybuiltinshaders holds Unity's built-in extra Shader asset
            // (so materials referencing built-ins resolve their shader NAME), monoscripts the
            // MonoScripts. Glob so a game update with a new hash keeps working.
            var hashedNames = Directory
                .EnumerateFiles(gameDir, "*.bundle")
                .Where(f =>
                {
                    var n = Path.GetFileName(f);
                    return n.EndsWith("_unitybuiltinshaders.bundle", StringComparison.OrdinalIgnoreCase)
                        || n.EndsWith("_monoscripts.bundle", StringComparison.OrdinalIgnoreCase);
                })
                .Select(f => Path.GetFileName(f))
                .ToList();
            foreach (var name in gameBundleNames.Concat(hashedNames).Distinct().ToArray())
            {
                var bp = Path.Combine(gameDir, name);
                if (File.Exists(bp))
                {
                    LoadBundle(bp, "game " + name);
                    // Merge into am
                    var cachedAm = s_bundleCache[Path.GetFullPath(bp)];
                    foreach (var f in cachedAm.assetsFileList)
                        if (!am.assetsFileList.Any(x => x.fileName == f.fileName))
                            am.assetsFileList.Add(f);
                    // Re-parent onto am so PPtr cross-file lookups see every bundle.
                    am.AdoptFiles(am.assetsFileList);
                }
            }
        }

        // Load all *_assets_all.bundle from bundle dir (with caching)
        //
        // When bundleDir is a mod (it contains the mod's own *_assets_all.bundle files, not
        // the base game's), remember which GameObjects came from it. The prefab step can then
        // be limited to the mod's own content instead of walking the merged manager, which
        // would re-export the entire base-game prefab library for every mod.
        var ownGoPathIds = new HashSet<long>();
        if (Directory.Exists(bundleDir))
        {
            foreach (var bp in Directory.EnumerateFiles(bundleDir, "*_assets_all.bundle"))
            {
                if (LoadBundle(bp, "bundle") != null)
                {
                    // Merge into am
                    var cachedAm = s_bundleCache[Path.GetFullPath(bp)];
                    foreach (var f in cachedAm.assetsFileList)
                    {
                        if (!am.assetsFileList.Any(x => x.fileName == f.fileName))
                            am.assetsFileList.Add(f);
                        foreach (var o in f.Objects)
                            if (o is GameObject g) ownGoPathIds.Add(g.m_PathID);
                    }
                    // Re-parent onto am so PPtr cross-file lookups see every bundle.
                    am.AdoptFiles(am.assetsFileList);
                }
            }
            if (ownGoPathIds.Count > 0)
                Console.WriteLine($"  bundle dir owns {ownGoPathIds.Count} GameObjects " +
                                  $"(prefabs will be limited to these)");
        }

        Console.WriteLine($"  loaded {am.assetsFileList.Count} asset files ({sw.ElapsedMilliseconds}ms)");
        long loadMs = sw.ElapsedMilliseconds;

        // ---- Setup output directories
        var prefabsDir = Path.Combine(outRoot, "models", "prefabs");
        var texturesDir = Path.Combine(outRoot, "resources", "textures");
        var scenesDir = Path.Combine(outRoot, "resources", "scenes");
        var materialsDir = Path.Combine(outRoot, "resources", "materials");
        Directory.CreateDirectory(prefabsDir);
        Directory.CreateDirectory(texturesDir);
        Directory.CreateDirectory(scenesDir);
        Directory.CreateDirectory(materialsDir);

        // One shared, content-addressed image folder for the whole tree. Prefabs and maps draw
        // on the same material set, so leaving this unset would store the ~505 MB texture set
        // once per output directory. Callers exporting several roots (one per mod) pass the
        // same folder so the set is stored once across all of them.
        GltfImageDeduper.SharedDir = string.IsNullOrEmpty(sharedTexturesDir)
            ? texturesDir
            : Path.GetFullPath(sharedTexturesDir);
        Directory.CreateDirectory(GltfImageDeduper.SharedDir);

        // ---- Source material resolver
        SourceMaterialResolver resolver = null;
        if (!string.IsNullOrEmpty(sourceAssetsDir) && Directory.Exists(sourceAssetsDir))
        {
            Console.WriteLine($"  indexing source materials: {sourceAssetsDir}");
            resolver = new SourceMaterialResolver(sourceAssetsDir);
            Console.WriteLine($"  source-resolver: {resolver.MaterialCount} materials, {resolver.GuidCount} guids");
        }

        // ---- Step 0: shaders — compiled (from bundles) + shadergraphs (from the source tree)
        //
        // The game/mod bundles carry a handful of compiled Shader assets (the game's own
        // .shader/.shadergraph shaders are usually not serialized into bundles at all), and the
        // material GLBs only record shader NAMES. Exporting (a) the decompiled ShaderLab of every
        // parsed Shader and (b) Godot VisualShader conversions of every .shadergraph found under
        // --source-assets gives the ported project's materials a lookup from material -> real
        // shader -> readable code / editable graph.
        var shadersDir = Path.Combine(outRoot, "resources", "shaders");
        Directory.CreateDirectory(shadersDir);
        try
        {
            var shaderResult = ShaderExporter.Export(am.assetsFileList.SelectMany(f => f.Objects).OfType<Shader>(),
                shadersDir);
            Console.WriteLine($"  shaders: {shaderResult.Succeeded}/{shaderResult.Shaders} exported to {shadersDir}" +
                              (shaderResult.Failed > 0 ? $", {shaderResult.Failed} FAILED" : "") +
                              (shaderResult.SpirvFiles > 0 ? $", {shaderResult.SpirvFiles} SPIR-V segments" : ""));
            foreach (var w in shaderResult.Warnings) Console.WriteLine($"    WARN {w}");

            var sgSource = resolver != null ? resolver.Root : null;
            if (sgSource != null)
            {
                var sgResults = ShaderGraphExporter.ConvertAll(sgSource, Path.Combine(shadersDir, "visualshader"));
                WriteShaderGraphManifest(Path.Combine(shadersDir, "shadergraph_manifest.json"), sgResults);
                int ok = sgResults.Count(r => r.Error == null);
                Console.WriteLine($"  shadergraphs: {ok}/{sgResults.Count} converted -> {Path.Combine(shadersDir, "visualshader")}");
                foreach (var r in sgResults.Where(r => r.Error != null).Take(5))
                    Console.WriteLine($"    FAIL {r.Name}: {r.Error}");
            }
        }
        catch (Exception e)
        {
            Console.WriteLine($"  [shaders] step failed (pipeline continues): {e.Message}");
        }

        // ---- Run Step 1 (prefabs) AND Step 3 (scenes) concurrently; they're independent ----
        Console.WriteLine($"\n--- Running prefabs + scenes in parallel ---");

        // Initialize static collections BEFORE starting parallel tasks
        // This prevents race conditions when multiple tasks access these shared dictionaries
        PrefabExporter.InitializeStaticCollections(am);

        // Where scenes look for prefab GLBs to instance. Defaults to this run's own prefab
        // output; a mod exporting only scenes points it at the already-exported base game so
        // it reuses those GLBs instead of writing copies of them.
        var prefabsLookupDir = prefabsDir;
        if (!string.IsNullOrEmpty(existingPrefabsDir) && Directory.Exists(existingPrefabsDir))
            prefabsLookupDir = Path.GetFullPath(existingPrefabsDir);
        else if (!string.IsNullOrEmpty(existingPrefabsDir))
            Console.WriteLine($"  [prefabs] WARNING: --prefabs dir does not exist, falling back to {prefabsDir}: {existingPrefabsDir}");

        List<PrefabExporter.PrefabResult> prefabResults;
        if (skipPrefabs)
        {
            // Still create the directory: the scene step writes per-mod resources next to it
            // and downstream tooling expects a consistent tree, even with no prefabs of its own.
            Directory.CreateDirectory(prefabsDir);
            Console.WriteLine($"  [prefabs] skipped (--skip-prefabs); this run writes none to {prefabsDir}, " +
                              $"scenes instance against {prefabsLookupDir}");
            prefabResults = new List<PrefabExporter.PrefabResult>();
        }
        else
        {
            // For a mod (--mod-only) limit the prefab step to the GameObjects that came from the
            // mod's own bundles. Without the filter ExportAll walks every root in the merged
            // manager, which includes all of core: measured 430 prefabs / 465 MB per mod, x39
            // asset-only mods = the 11 GB that was sitting in Output/mods.
            //
            // The filter stays non-null even when ownGoPathIds is EMPTY. A mod that ships no
            // prefabs of its own (verified: construct owns 0 GameObjects) must export nothing,
            // not everything - an empty set previously meant "no filter", which is backwards.
            //
            // The base export passes no --mod-only, so it runs unfiltered exactly as before.
            Func<long, bool> rootFilter = null;
            if (modOnly)
            {
                var owned = ownGoPathIds;
                rootFilter = pid => owned.Contains(pid);
                Console.WriteLine($"  [prefabs] --mod-only: limited to the {owned.Count} GameObjects owned by " +
                                  $"the bundle dir" +
                                  (owned.Count == 0 ? " (this mod ships no prefabs of its own, so none are exported)" : ""));
            }
            prefabResults = await Task.Run(() => PrefabExporter.ExportAll(am, prefabsDir, recalcNormals, resolver,
                rootFilter: rootFilter, withAnimations: withAnimations, animSourceDir: sourceAssetsDir));
        }
        var sceneNoMesh = new List<(string what, int count)>();
        var tScenes = Task.Run(() => ExportScenes(bundleDir, scenesDir, outRoot, materialsDir, gameBundleNames, prefabsLookupDir, recalcNormals, resolver, sceneNoMesh, resPrefix, gameDir));
        long parallelMs = sw.ElapsedMilliseconds;
        Console.WriteLine($"  [timing] prefabs+scenes done in {parallelMs}ms");
        int scenesExported = tScenes.Result;

        // Success is "no error", not "has a static mesh". A skinned-only prefab exports
        // perfectly well but has MeshCount == 0, so requiring MeshCount > 0 reported it as a
        // failure: bdmark's BDMark wrote a valid 2564-triangle GLB and still logged "0/1
        // prefabs". Keep the two facts separate so the number cannot mislead.
        int prefabOk = prefabResults.Count(r => r.Error == null);
        int prefabFailed = prefabResults.Count(r => r.Error != null);
        int prefabNoStaticMesh = prefabResults.Count(r => r.Error == null && r.MeshCount == 0 && r.SkinnedCount > 0);
        long prefabBytes = prefabResults.Where(r => r.Error == null).Sum(r => r.Bytes);
        Console.WriteLine($"  exported: {prefabOk}/{prefabResults.Count} prefabs ({prefabFailed} failed, {prefabBytes / 1e6:F1}MB)" +
                          (prefabNoStaticMesh > 0 ? $", {prefabNoStaticMesh} skinned-only" : ""));
        foreach (var r in prefabResults.Where(r => r.Error != null).Take(5))
            Console.WriteLine($"    FAIL {r.Name}: {r.Error}");

        // ---- Step 2: Audio
        // Unity stores these as uncompressed PCM in a RIFF/WAVE container, so the payload is
        // copied verbatim; Godot imports WAV natively. Measured: 321 clips, 564 MB, all unique.
        Console.WriteLine($"\n--- Step 2: Audio ---");
        var audioDir = string.IsNullOrEmpty(sharedAudioDir)
            ? Path.Combine(outRoot, "resources", "audio")
            : Path.GetFullPath(sharedAudioDir);
        var audioResult = AudioExporter.Export(am, audioDir);
        Console.WriteLine($"  audio: {audioResult.Written} written, {audioResult.Decoded} decoded from FSB, " +
                          $"{audioResult.DecodedDeduped} already present, {audioResult.Deduped} deduped, " +
                          $"{audioResult.Skipped} skipped, {audioResult.Unresolvable} unresolvable, " +
                          $"{audioResult.NeedsDecode} undecodable ({audioResult.Bytes / 1e6:F1} MB -> {audioDir})");
        foreach (var w in audioResult.Warnings)
            Console.WriteLine($"    WARN {w}");

        // ---- Step 3: Extract textures (MD5-10 dedup against existing catalog)
        Console.WriteLine($"\n--- Step 2: Extract textures ---");
        var manifestPath = Path.Combine(materialsDir, "manifest.json");
        long texStartMs = sw.ElapsedMilliseconds;
        // Scan the prefabs this run actually wrote. With --skip-prefabs that is an empty (but
        // freshly created) directory, so this is a no-op rather than a rescan of the base game.
        var texResults = GlbExtractor.ExtractAll(prefabsDir, texturesDir, manifestPath);
        long texMs = sw.ElapsedMilliseconds - texStartMs;
        Console.WriteLine($"  [timing] texture extraction done in {texMs}ms");

        int texOk = texResults.Count(r => r.Errors.Count == 0);
        int texExtracted = texResults.Sum(r => r.TexturesExtracted);
        int texDeduped = texResults.Sum(r => r.TexturesDeduped);
        Console.WriteLine($"  processed: {texOk}/{texResults.Count} GLBs");
        Console.WriteLine($"  textures: {texExtracted} extracted, {texDeduped} deduped (catalog: {texturesDir})");


        // ---- Summary
        long totalMs = sw.ElapsedMilliseconds;
        Console.WriteLine($"\n=== Pipeline complete ({totalMs}ms) ===");
        Console.WriteLine($"  [timing] bundle loading: {loadMs}ms | prefabs+scenes (parallel): {parallelMs - loadMs}ms | textures: {texMs}ms");
        Console.WriteLine($"  Output: {outRoot}");
        Console.WriteLine($"  Prefabs:    {prefabOk} → {prefabsDir}");
        Console.WriteLine($"  Textures:   {texExtracted} new → {texturesDir}");
        Console.WriteLine($"  Scenes:     {scenesExported} → {scenesDir}");
        if (sceneNoMesh.Count > 0)
        {
            var agg = sceneNoMesh.GroupBy(x => x.what).Select(g => (what: g.Key, n: g.Sum(x => x.count)))
                                 .OrderByDescending(x => x.n).ToList();
            Console.WriteLine($"  [no-mesh] {agg.Sum(x => x.n)} node(s) left with no geometry, by reason:");
            foreach (var e in agg.Take(25))
                Console.WriteLine($"      {e.n,5}x  {e.what}");
        }
        // The normal pipeline replaces every normal on a static mesh and reorients faces
        // within a patch. Both are fallbacks, so both are counted: the reason the static-batch
        // shading defect survived this long is that 373 substituted normals per mesh were never
        // surfaced anywhere.
        Console.WriteLine($"  [normals] {GltfExporter.LastNormalMeshesKeptUnity} mesh(es) kept Unity's own normals " +
                          $"because they corroborated the emitted winding, " +
                          $"{GltfExporter.LastNormalMeshesRecalced} did not and were recalculated");
        Console.WriteLine($"  [normals] {GltfExporter.LastNormalRecomputedVerts} vertex normal(s) taken from the " +
                          $"recalculate-outside pass rather than Unity's authored value, " +
                          $"{GltfExporter.LastNormalRestoredAuthored} restored from the authored value " +
                          $"(no incident face)");
        Console.WriteLine($"  [normals] kept-Unity path filled {GltfExporter.LastNormalKeptPathRepaired} zero-length " +
                          $"authored normal(s) from the mesh's own faces, " +
                          $"{GltfExporter.LastNormalKeptPathUnrepairable} had no incident face");
        Console.WriteLine($"  [normals] {GltfExporter.LastNormalUndecidablePatches} coplanar patch(es) covering " +
                          $"{GltfExporter.LastNormalUndecidableFaces} face(s) had no outward evidence and kept " +
                          $"Unity's authored winding (these used to be mirrored blind)");
        Console.WriteLine($"  [normals] winding propagated across {GltfExporter.LastNormalPropagationFaces} face(s) " +
                          $"within shared patches, {GltfExporter.LastNormalPropagationFlips} flipped to match " +
                          $"(before this pass existed the whole patch took one orientation)");
        Console.WriteLine($"  [glb-path] {TscnExporter.GlbPathsClaimed} per-mesh GLB path(s) claimed, " +
                          $"{TscnExporter.GlbPathCollisions} collision(s) where a DIFFERENT mesh wanted a " +
                          $"name already taken (those exports used to overwrite each other silently)");
        Console.WriteLine($"  GLB images: {GltfImageDeduper.Externalized}/{GltfImageDeduper.ImagesSeen} shared by content hash, " +
                          $"{GltfImageDeduper.SkippedNoPayload} had no payload and stay embedded, " +
                          $"{GltfImageDeduper.SkippedNoExtension} had no file extension");
        Console.WriteLine($"  Manifest:   {manifestPath}");
    }

    static int ExportScenes(string bundleDir, string scenesDir, string outRoot, string materialsDir,
        string[] gameBundleNames, string prefabsDir, bool recalcNormals, SourceMaterialResolver resolver,
        List<(string what, int count)> noMeshOut = null, string resPrefix = "", string gameDir = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (!Directory.Exists(bundleDir)) return 0;

        // Find scene bundles (files containing the most Transforms)
        var sceneBundles = Directory.EnumerateFiles(bundleDir, "*_scenes_all.bundle")
            .Concat(Directory.EnumerateFiles(bundleDir, "*_scene_all.bundle"))
            .ToList();

        int scenesExported = 0;
        foreach (var sceneBundle in sceneBundles)
        {
            var baseName = Path.GetFileNameWithoutExtension(sceneBundle);
            var mapName = baseName.Replace("_scenes_all", "").Replace("_scene_all", "");
            var outPath = Path.Combine(scenesDir, $"{Sanitize(mapName)}.tscn");

            try
            {
                // Load scene bundle + its siblings (with caching)
                LoadBundle(sceneBundle, "[scenes] " + baseName);
                
                var cachedAm = s_bundleCache[Path.GetFullPath(sceneBundle)];
                var sceneFilesCount = cachedAm.assetsFileList.Count;
                var sceneAm = new AssetsManager();
                foreach (var f in cachedAm.assetsFileList)
                    if (!sceneAm.assetsFileList.Any(x => x.fileName == f.fileName))
                        sceneAm.assetsFileList.Add(f);

                // Load game bundle siblings into cache and merge.
                //
                // A mod's bundle dir does not contain the game's default.* bundles, so the
                // mod-scene step must also look in --game. Without that fallback the scene
                // step resolved ONLY same-file PPtrs: on construct, 1116 renderer material
                // slots (fileID 3, the game materials bundle) and 248 MeshFilter meshes
                // (fileID 4, the game meshes bundle - the AnimationStation "SaleSign"
                // meshes, fluid_0, Cube.001...) were unresolved, which is exactly the
                // all-white baked world and the holes/gaps in it. The base-game export has
                // sceneDir2 == gameDir, so it loads either way.
                var sceneDir2 = Path.GetDirectoryName(Path.GetFullPath(sceneBundle));
                var gameDirReal = !string.IsNullOrEmpty(gameDir) && Directory.Exists(gameDir)
                    ? Path.GetFullPath(gameDir)
                    : null;
                var siblingPaths = new List<string>();
                foreach (var s in gameBundleNames)
                {
                    var p = Path.Combine(sceneDir2, s);
                    if (!File.Exists(p) && gameDirReal != null)
                        p = Path.Combine(gameDirReal, s);
                    if (File.Exists(p)) siblingPaths.Add(p);
                }
                // MonoScripts sit in a name-hashed companion bundle (*_monoscripts.bundle)
                // the exact-name list never matches; without them MonoBehaviour containers
                // cannot resolve their script class names. Globbed, not hardcoded, so a game
                // update that rehashes the name keeps working (same pattern as the load loop
                // in the main pipeline).
                foreach (var d in new[] { sceneDir2, gameDirReal })
                    if (!string.IsNullOrEmpty(d) && Directory.Exists(d))
                        foreach (var p in Directory.EnumerateFiles(d, "*_monoscripts.bundle"))
                            if (!siblingPaths.Contains(p, StringComparer.OrdinalIgnoreCase))
                                siblingPaths.Add(p);
                var mergedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in siblingPaths)
                {
                    if (!mergedPaths.Add(Path.GetFullPath(p))) continue;
                    LoadBundle(p, "[scenes] sibling " + Path.GetFileName(p));
                    var cachedSibling = s_bundleCache[Path.GetFullPath(p)];
                    foreach (var f in cachedSibling.assetsFileList)
                        if (!sceneAm.assetsFileList.Any(x => x.fileName == f.fileName))
                            sceneAm.assetsFileList.Add(f);
                }
                // Re-parent every merged file onto sceneAm so cross-file PPtrs resolve.
                //
                // This call was missing here while every other merge site in this file has it,
                // so the pipeline's scene step could not resolve ANY cross-file reference from
                // the scene file - including every MeshFilter pointing at
                // default.meshes_assets_all.bundle (m_FileID 5). Measured on mainmap: this
                // path produced 4724 nodes / 1232 instances / 322 mesh nodes and 0
                // GroundBush_LOD*_mesh children, where the --tscn path (which does call
                // AdoptFiles) produced 6660 / 3182 / 2249 and all 416. Both wrote into
                // resources/scenes/, so which file you opened decided whether the map looked
                // complete.
                sceneAm.AdoptFiles(sceneAm.assetsFileList);

                var sceneFile = sceneAm.assetsFileList.Take(sceneFilesCount)
                    .MaxBy(f => f.Objects.OfType<Transform>().Count());
                if (sceneFile == null) continue;

                var result = TscnExporter.Export(sceneAm, sceneFile, outPath, prefabsDir, outRoot,
                    mapName, recalcNormals, resolver, resPrefix);
                if (noMeshOut != null && result.NoMeshTally != null)
                    foreach (var e in result.NoMeshTally)
                        noMeshOut.Add(($"{mapName}: {e.what}", e.count));

                if (result.Error != null)
                    Console.WriteLine($"  [scenes] FAIL {mapName}: {result.Error}");
                else
                {
                    Console.WriteLine($"  [scenes] OK {mapName}: {result.TotalNodes} nodes, " +
                        $"{result.PrefabInstances} prefab instances, {result.MeshNodes} mesh nodes, " +
                        $"{result.Bytes / 1024}KB");
                    if (TscnExporter.EmitMonoBehaviours && result.MonoBehaviours > 0)
                        Console.WriteLine($"  [scenes]    [mono] {result.MonoBehaviours} container(s): " +
                            $"{result.MonoClassResolved} real class name(s), {result.MonoGuidResolved} guid(s), " +
                            $"{result.MonoScriptUnresolved} unresolved script(s), {result.MonoNoFields} no typetree");
                    scenesExported++;
                }
            }
            catch (Exception e)
            {
                Console.WriteLine($"  [scenes] FAIL {sceneBundle}: {e.Message}");
            }
        }

        Console.WriteLine($"  [scenes] exported: {scenesExported} ({sw.ElapsedMilliseconds}ms)");
        return scenesExported;
    }

    /// <summary>
    /// --export-shaders: export every Shader asset in one bundle, or in every bundle under a
    /// directory, to readable text. Standalone counterpart of the pipeline's shader step.
    /// </summary>
    static void ShadersCommand(string path, string outDir)
    {
        var targets = new List<string>();
        if (File.Exists(path)) targets.Add(path);
        else if (Directory.Exists(path))
            // Localization bundles can never hold shaders (they carry string tables) and there
            // are forty of them — loading all of them took minutes for zero hits.
            targets.AddRange(Directory.EnumerateFiles(path, "*.bundle")
                .Where(f => !Path.GetFileName(f).StartsWith("localization-", StringComparison.OrdinalIgnoreCase))
                .ToList());
        else
        {
            Console.WriteLine($"File not found: {path}");
            Environment.Exit(1);
        }

        var am = new AssetsManager();
        int loaded = 0, failed = 0;
        foreach (var t in targets)
        {
            try
            {
                am.LoadFiles(t);
                loaded++;
            }
            catch (Exception e)
            {
                failed++;
                Console.WriteLine($"  [load] FAIL {Path.GetFileName(t)}: {e.Message}");
            }
        }
        Console.WriteLine($"  loaded {loaded} bundle(s){(failed > 0 ? $", {failed} failed" : "")}");

        var shaders = am.assetsFileList.SelectMany(f => f.Objects).OfType<Shader>().ToList();
        if (shaders.Count == 0)
        {
            Console.WriteLine("  no Shader assets found");
            Environment.Exit(0);
        }
        var result = ShaderExporter.Export(shaders, outDir);
        foreach (var w in result.Warnings) Console.WriteLine($"    WARN {w}");
        Console.WriteLine($"  exported {result.Succeeded}/{result.Shaders} shaders to {outDir}" +
                          (result.Failed > 0 ? $", {result.Failed} FAILED" : "") +
                          (result.SpirvFiles > 0 ? $", {result.SpirvFiles} SPIR-V segments" : "") +
                          (result.RawScript > 0 ? $", {result.RawScript} raw-script fallbacks" : ""));
        foreach (var entry in result.Entries.Where(e => e.Error != null))
            Console.WriteLine($"    FAIL {entry.Name}: {entry.Error}");
        WriteShaderManifest(Path.Combine(outDir, "shaders_manifest.json"), result);
        Environment.Exit(result.Failed > 0 && result.Succeeded == 0 ? 1 : 0);
    }

    static void WriteShaderManifest(string path, ShaderExporter.Result result)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        using var ms = new MemoryStream();
        using (var jw = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions { Indented = true }))
        {
            jw.WriteStartObject();
            jw.WriteNumber("shaders", result.Shaders);
            jw.WriteNumber("exported", result.Succeeded);
            jw.WriteNumber("failed", result.Failed);
            jw.WriteNumber("spirv_segments", result.SpirvFiles);
            jw.WriteStartArray("shaders");
            foreach (var e in result.Entries)
            {
                jw.WriteStartObject();
                if (e.Error != null)
                {
                    jw.WriteString("error", e.Error);
                }
                else
                {
                    jw.WriteString("name", e.Name);
                    jw.WriteString("file", e.File);
                    if (e.Platforms != null)
                    {
                        jw.WriteStartArray("platforms");
                        foreach (var p in e.Platforms) jw.WriteStringValue(p);
                        jw.WriteEndArray();
                    }
                    if (e.SpirvFiles is { Length: > 0 })
                    {
                        jw.WriteStartArray("spirv");
                        foreach (var p in e.SpirvFiles) jw.WriteStringValue(p);
                        jw.WriteEndArray();
                    }
                }
                jw.WriteEndObject();
            }
            jw.WriteEndArray();
            jw.WriteEndObject();
        }
        File.WriteAllBytes(path, ms.ToArray());
    }

    static void WriteShaderGraphManifest(string path, List<ShaderGraphExporter.GraphResult> results)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        using var ms = new MemoryStream();
        using (var jw = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions { Indented = true }))
        {
            jw.WriteStartObject();
            jw.WriteNumber("shadergraphs", results.Count);
            jw.WriteNumber("converted", results.Count(r => r.Error == null));
            jw.WriteStartArray("graphs");
            foreach (var r in results)
            {
                jw.WriteStartObject();
                if (r.Error != null)
                {
                    jw.WriteString("name", r.Name);
                    jw.WriteString("error", r.Error);
                }
                else
                {
                    jw.WriteString("name", r.Name);
                    jw.WriteString("source", r.SourceFile);
                    jw.WriteString("file", r.OutFile);
                    jw.WriteNumber("nodes", r.NodesConverted);
                    jw.WriteNumber("stubbed", r.NodesStubbed);
                    jw.WriteNumber("shared_stage_dups", r.NodesDuplicated);
                    jw.WriteNumber("wires", r.EdgesConverted);
                    jw.WriteNumber("blocks_mapped", r.BlocksMapped);
                    jw.WriteNumber("blocks_unsupported", r.BlocksUnsupported);
                    if (r.Notes != null)
                    {
                        jw.WriteStartArray("notes");
                        foreach (var note in r.Notes) jw.WriteStringValue(note);
                        jw.WriteEndArray();
                    }
                }
                jw.WriteEndObject();
            }
            jw.WriteEndArray();
            jw.WriteEndObject();
        }
        File.WriteAllBytes(path, ms.ToArray());
    }

    static string Sanitize(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name;
    }
}