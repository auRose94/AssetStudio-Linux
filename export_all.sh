#!/bin/bash

# AssetStudio-Linux One-Command Export Pipeline
# Usage: ./export_all.sh <bundle_dir> [--game dir] [--source-assets dir] [--no-anim]

set -e

BUNDLE_DIR=""
GAME_DIR=""
SOURCE_ASSETS=""
NO_ANIM=false
NO_MODS=false
MODS_ROOT_OVERRIDE=""
GAME_BUNDLES_OVERRIDE=""

# Parse arguments
while [[ $# -gt 0 ]]; do
    case "$1" in
        --game)
            GAME_DIR="$2"
            shift 2
            ;;
        --source-assets)
            SOURCE_ASSETS="$2"
            shift 2
            ;;
        --no-anim)
            NO_ANIM=true
            shift
            ;;
        --no-mods)
            NO_MODS=true
            shift
            ;;
        --mods-root)
            MODS_ROOT_OVERRIDE="$2"
            shift 2
            ;;
        --game-bundles)
            GAME_BUNDLES_OVERRIDE="$2"
            shift 2
            ;;
        -*)
            echo "Unknown option: $1"
            exit 1
            ;;
        *)
            if [ -d "$1" ] && [ -z "$BUNDLE_DIR" ]; then
                # Remove trailing slash if present and resolve symlinks
                BUNDLE_DIR=$(realpath -m "${1%/}" 2>/dev/null || echo "${1%/}")
            fi
            shift
            ;;
    esac
done

# Validate bundle directory
if [ -z "$BUNDLE_DIR" ]; then
    echo "Usage: $0 <bundle_dir> [--game dir] [--source-assets dir] [--no-anim] [--no-mods]"
    echo "       [--mods-root workshop/content/1102930] [--game-bundles <dir holding the base bundles>]"
    echo ""
    echo "Example:"
    echo "  $0 /mnt/matrix/Work/kodot-kare/KoboldKare/StandaloneWindows64"
    exit 1
fi

# Get script directory
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BUILD_DIR="$SCRIPT_DIR/TestCLI/bin/Release/net8.0"

# Build if needed — including when any source is newer than the DLL. An mtime-only "is the
# DLL present" check silently ran yesterday's binary after a source edit, which cost a whole
# debug round (commands looked missing from a freshly-built tree).
if [ ! -f "$BUILD_DIR/TestCLI.dll" ] || find "$SCRIPT_DIR/TestCLI" "$SCRIPT_DIR/AssetStudio" \
        "$SCRIPT_DIR/AssetStudioUtility" -name '*.cs' -newer "$BUILD_DIR/TestCLI.dll" 2>/dev/null | head -1 | grep -q .; then
    echo "Building TestCLI..."
    dotnet build "$SCRIPT_DIR/TestCLI/TestCLI.csproj" -c Release --no-incremental --nologo > /dev/null 2>&1 || {
        echo "BUILD FAILED"; exit 1;
    }
fi

echo "=============================================="
echo " AssetStudio-Linux Export Pipeline"
echo "=============================================="

# Create output directories
OUTPUT_ROOT="/mnt/matrix/Work/kodot-kare/Output"
mkdir -p "$OUTPUT_ROOT/models/prefabs"
mkdir -p "$OUTPUT_ROOT/resources/textures"
mkdir -p "$OUTPUT_ROOT/resources/scenes"
mkdir -p "$OUTPUT_ROOT/resources/materials"
mkdir -p "$OUTPUT_ROOT/logs"

echo ""
echo "[1/4] Exporting prefabs..."
ARGS=(
    "--export-pipeline" "$BUNDLE_DIR"
    "--out" "$OUTPUT_ROOT"
    # One shared, content-addressed texture folder for the whole tree. Prefabs and maps use the
    # same material set, so a per-directory copy would store the ~505 MB set more than once.
    "--textures-dir" "$OUTPUT_ROOT/resources/textures"
)

if [ "$NO_ANIM" = true ]; then
    ARGS+=("--no-anim")
fi

if [ -n "$GAME_DIR" ]; then
    ARGS+=("--game" "$GAME_DIR")
fi

if [ -n "$SOURCE_ASSETS" ]; then
    ARGS+=("--source-assets" "$SOURCE_ASSETS")
fi

echo "  Running: dotnet TestCLI.dll --export-pipeline $(basename $BUNDLE_DIR) --out $OUTPUT_ROOT"
dotnet "$BUILD_DIR/TestCLI.dll" "${ARGS[@]}" || echo "  Prefab export completed (some prefabs may have failed)"

echo ""
echo "[2/4] Extracting textures..."
# No need for separate texture extraction when using --export-pipeline as it's built-in
# Keep this section if you want explicit control, otherwise comment out or remove

echo "Texture extraction handled by pipeline"

echo ""
echo "[3/4] Exporting scenes to TSCN..."

for scene_bundle in "$BUNDLE_DIR"/*_scenes_all.bundle; do
    if [ -f "$scene_bundle" ]; then
        SCENE_NAME=$(basename "$scene_bundle" .bundle)
        
        ARGS=(
            "--tscn" "$scene_bundle"
            "--out" "$OUTPUT_ROOT/resources/scenes/${SCENE_NAME}.tscn"
            "--prefabs" "$OUTPUT_ROOT/models/prefabs"
            # Same shared texture folder as step 1. Without this the per-mesh map GLBs written
            # by the scene step fall back to a "textures" folder beside each model, storing a
            # second copy of every texture the map uses.
            "--textures-dir" "$OUTPUT_ROOT/resources/textures"
        )
        
        if [ -n "$GAME_DIR" ]; then
            ARGS+=("--game" "$GAME_DIR")
        fi
        
        if [ -n "$SOURCE_ASSETS" ]; then
            ARGS+=("--source-assets" "$SOURCE_ASSETS")
        fi
        
        echo "  Exporting: $SCENE_NAME"
        dotnet "$BUILD_DIR/TestCLI.dll" "${ARGS[@]}" || echo "    Scene export completed with some errors"
    fi
done


# ---- Invalidate Godot's import cache ----------------------------------------
# Rewriting a .glb does not update Godot's imported copy. Godot keys .godot/imported on
# the source digest but only re-checks on a filesystem scan, so an editor that was already
# open keeps serving the PREVIOUS geometry while the .glb on disk is already correct.
#
# That cost a whole verification cycle on 2026-09-28: all 608 prefab GLBs were rewritten at
# 17:07, all .import sidecars still read 16:50, and .godot/imported held 18303 entries, so
# a fixed exporter looked broken. Removing the sidecars forces Godot to rebuild them.
#
# Set KEEP_IMPORT_CACHE=1 to skip this (only useful when nothing under models/ changed).
if [ "${KEEP_IMPORT_CACHE:-0}" != "1" ]; then
    echo ""
    echo "==> Invalidating stale Godot .import sidecars under $OUTPUT_ROOT"
    n=$(find "$OUTPUT_ROOT" -name '*.import' 2>/dev/null | wc -l)
    if [ "$n" -gt 0 ]; then
        find "$OUTPUT_ROOT" -name '*.import' -delete 2>/dev/null || true
        echo "    removed $n .import file(s)"
        echo "    Godot will reimport on next editor open / filesystem scan."
        echo "    (KEEP_IMPORT_CACHE=1 skips this.)"
    else
        echo "    none found"
    fi
fi


# ---- Mods ------------------------------------------------------------------
# KoboldKare ships very little playable content itself and relies on the Steam
# Workshop for maps and props, so mods have to be part of the export or the port
# cannot be tested against real content.
#
# Mods live at <workshop>/content/<appid>/<modid>/StandaloneWindows64 and follow the
# same <name>_scenes_all.bundle / <name>_assets_all.bundle convention as the base game.
# Each mod is exported into its own output root so its scenes cannot collide with the
# base game's or with each other, and so a single broken mod cannot fail the whole run.
#
# --game MUST point at the directory that CONTAINs the base bundles
# (KoboldKare_Data/StreamingAssets/aa/StandaloneWindows64), not at KoboldKare_Data:
# the mod scenes reference base-game meshes, materials and textures, and they only
# resolve if those four bundles are loaded alongside the mod.

MODS_ROOT_DEFAULT="/mnt/gaming/SteamLibrary/steamapps/workshop/content/1102930"
GAME_BUNDLES_DIR_DEFAULT="/mnt/gaming/SteamLibrary/steamapps/common/KoboldKare/KoboldKare_Data/StreamingAssets/aa/StandaloneWindows64"

MODS_ROOT="$MODS_ROOT_DEFAULT"
GAME_BUNDLES_DIR="$GAME_BUNDLES_DIR_DEFAULT"
# NO_MODS is set by argument parsing above; do not reset it here.

if [ -n "$MODS_ROOT_OVERRIDE" ]; then
    MODS_ROOT="$MODS_ROOT_OVERRIDE"
fi
if [ -n "$GAME_BUNDLES_OVERRIDE" ]; then
    GAME_BUNDLES_DIR="$GAME_BUNDLES_OVERRIDE"
fi

export_mods() {
    if [ "$NO_MODS" = true ]; then
        echo "  mod export skipped (--no-mods)"
        return
    fi
    if [ ! -d "$MODS_ROOT" ]; then
        echo "  mod root not found, skipping: $MODS_ROOT"
        return
    fi
    if [ ! -d "$GAME_BUNDLES_DIR" ]; then
        echo "  WARNING: base bundle dir not found: $GAME_BUNDLES_DIR"
        echo "           mods will export without base-game assets and will be incomplete."
    fi

    local mod_manifest="$OUTPUT_ROOT/mods_manifest.txt"
    : > "$mod_manifest"
    local total=0 ok=0 scenes_total=0

    for mod_dir in "$MODS_ROOT"/*/; do
        [ -d "$mod_dir" ] || continue
        local mod_id
        mod_id=$(basename "$mod_dir")

        # Mods put their bundles in StandaloneWindows64/; a few ship them at the top level.
        local bundles="$mod_dir/StandaloneWindows64"
        [ -d "$bundles" ] || bundles="$mod_dir"

        # Only mods that actually ship bundles are worth running.
        local has_bundle=false
        for b in "$bundles"/*_assets_all.bundle; do
            if [ -f "$b" ]; then
                has_bundle=true
                break
            fi
        done
        if [ "$has_bundle" != true ]; then
            continue
        fi

        # Prefer the human-readable title from info.json, fall back to the mod id.
        local slug
        slug=$(python3 - "$mod_dir/info.json" "$mod_id" <<'PYEOF' 2>/dev/null || echo "$mod_id"
import json, os, re, sys
info, fallback = sys.argv[1], sys.argv[2]
name = fallback
if os.path.exists(info):
    try:
        with open(info) as fh:
            data = json.load(fh)
        name = data.get("title") or data.get("name") or fallback
    except Exception:
        pass
slug = re.sub(r"[^A-Za-z0-9._-]+", "_", str(name)).strip("_")
print(slug or fallback)
PYEOF
)
        if [ -z "$slug" ]; then
            slug="$mod_id"
        fi

        local out="$OUTPUT_ROOT/mods/$mod_id"
        mkdir -p "$out/models/prefabs" "$out/resources/scenes" "$out/resources/materials"

        total=$((total + 1))
        echo ""
        echo "  [$total] mod $mod_id ($slug)"

        # A mod must never re-export the base game's prefab library.
        #
        # The pipeline loads the base bundles alongside the mod's (so PPtrs into core resolve),
        # and PrefabExporter.ExportAll walks every root in that merged manager - so an
        # unfiltered run re-exports all 430 core prefabs per mod. Measured: 39 asset-only mods
        # x ~458 MB, which is where the 11 GB in Output/mods came from.
        #
        # --mod-only limits the prefab step to the GameObjects that came from the mod's own
        # bundles. It stays a filter even when the mod owns ZERO GameObjects (verified:
        # construct owns 0), because an empty set must mean "export nothing", not "export
        # everything". --skip-prefabs is deliberately NOT used: it would also suppress the
        # mod's OWN prefabs (bdmark ships BDMark, 14 GameObjects).
        #
        # --prefabs points the scene step at the already-exported core library, so a mod
        # instances core models rather than writing copies.
        # --audio-dir shares the already-decoded audio; without it every mod re-decodes all
        # ~380 FSB banks (580 MB) into its own tree.
        #
        # --res-prefix tells the scene step where this mod's output root sits relative to the
        # GODOT PROJECT root. A mod's .tscn has to say res://mods/<id>/models/... because Godot
        # resolves res:// against the project root, not against the mod's own folder. Without
        # it the mod scenes referenced res://models/... and 2645 of 2711 references resolved to
        # nothing - "can't find the glb it needs" in the editor.
        #
        # --prefabs is NOT prefixed: mods instance the shared core library, which already lives
        # at the project root under models/prefabs.
        local prefab_args=(--mod-only
                           --prefabs "$OUTPUT_ROOT/models/prefabs"
                           --audio-dir "$OUTPUT_ROOT/resources/audio"
                           --res-prefix "mods/$mod_id")
        if [ ! -d "$OUTPUT_ROOT/models/prefabs" ]; then
            echo "      WARNING: core prefabs not found at $OUTPUT_ROOT/models/prefabs"
            echo "               (the mod will still export its scenes, but will not be able to"
            echo "                instance core prefabs). Run the base export first."
        fi

        # --source-assets lets the shader step find the game's .shadergraph sources (mods ship
        # no shader assets of their own; their materials reuse the base game's).
        # A failing mod must not abort the run: keep going and record it.
        if dotnet "$BUILD_DIR/TestCLI.dll" \
                --export-pipeline "$bundles" \
                --out "$out" \
                --game "$GAME_BUNDLES_DIR" \
                --textures-dir "$OUTPUT_ROOT/resources/textures" \
                ${SOURCE_ASSETS:+--source-assets "$SOURCE_ASSETS"} \
                "${prefab_args[@]}" \
                > "$OUTPUT_ROOT/logs/mod_$mod_id.log" 2>&1; then
            ok=$((ok + 1))
            local n
            n=$(ls -1 "$out/resources/scenes"/*.tscn 2>/dev/null | wc -l)
            scenes_total=$((scenes_total + n))
            printf '%s\t%s\t%s\t%s\n' "$mod_id" "$slug" "ok" "$n" >> "$mod_manifest"
            echo "      ok - $n scene(s) -> $out"
        else
            printf '%s\t%s\t%s\t%s\n' "$mod_id" "$slug" "FAILED" "0" >> "$mod_manifest"
            echo "      FAILED - see $OUTPUT_ROOT/logs/mod_$mod_id.log"
        fi
    done

    echo ""
    echo "  mods: $ok/$total exported, $scenes_total scene(s) total"
    echo "  manifest: $mod_manifest"

    # ---- Re-apply hand-fixed scenes ------------------------------------------
    #
    # Some scenes have been corrected BY HAND in the Godot editor and those corrections
    # are not reproducible by the exporter - they are the reference the exporter is being
    # measured against. A plain re-export silently destroys them, because the scene step
    # writes resources/scenes/<map>.tscn unconditionally.
    #
    # manual_fixes/<mod_id>/<map>.tscn is the protected master copy. It lives outside
    # OUTPUT_ROOT precisely so no export step can touch it, and it is copied back over the
    # freshly-exported file after the mod loop. The checksum is verified before the copy, so
    # a corrupted or truncated master is reported instead of quietly propagated.
    #
    # To record a NEW hand fix: edit the scene in Godot, then
    #   cp Output/mods/<id>/resources/scenes/<map>.tscn manual_fixes/<id>/<map>.tscn
    #   (cd manual_fixes && find . -name '*.tscn' -exec sha256sum {} + > SHA256SUMS)
    local fixes_dir
    fixes_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/manual_fixes"
    if [ -d "$fixes_dir" ]; then
        local restored=0 checked=0
        while IFS= read -r -d '' master; do
            local rel="${master#"$fixes_dir"/}"
            local mod_id="${rel%%/*}"
            local map_name; map_name="$(basename "$master" .tscn)"
            local target="$OUTPUT_ROOT/mods/$mod_id/resources/scenes/$map_name.tscn"
            [ -d "$(dirname "$target")" ] || continue

            # Verify the master before overwriting anything with it.
            if [ -f "$fixes_dir/SHA256SUMS" ]; then
                local want got
                want="$(awk -v p="./$rel" '$2 == p {print $1}' "$fixes_dir/SHA256SUMS")"
                got="$(sha256sum "$master" | awk '{print $1}')"
                if [ -n "$want" ] && [ "$want" != "$got" ]; then
                    echo "    WARNING: $rel has been modified since it was recorded"
                    echo "             expected $want"
                    echo "             on disk   $got"
                    echo "             NOT restoring it. Re-record it if the change is intended."
                    continue
                fi
                checked=$((checked + 1))
            fi

            cp -f "$master" "$target"
            # Godot keys its imported copy on the source digest but only re-checks on a
            # filesystem scan, so a stale sidecar would keep serving the pre-fix scene.
            rm -f "$target.import" 2>/dev/null || true
            echo "    restored hand-fixed $mod_id/$map_name.tscn"
            restored=$((restored + 1))
        done < <(find "$fixes_dir" -mindepth 2 -maxdepth 2 -name '*.tscn' -print0 2>/dev/null)

        if [ "$restored" -gt 0 ]; then
            echo "  manual fixes: $restored scene(s) restored from $fixes_dir ($checked checksum-verified)"
        fi
    fi
}

echo ""
echo "[4/4] Exporting mods (Steam Workshop)..."
export_mods

echo ""
# Scene GLB export removed.
#
# The per-scene .glb files were a debugging aid, not pipeline output: nothing consumes them,
# and each one embeds the ENTIRE asset set (prefabs + meshes + materials + textures), so
# mainmap alone was ~17 GB. That wrecked Godot and Blender import times. Scenes are emitted
# as .tscn (step 3), which reference the shared per-prefab and per-map .glb assets.
#
# To regenerate one for inspection:
#   dotnet TestCLI/bin/Release/net8.0/TestCLI.dll --scene <scene_bundle> \
#       --out /tmp/inspect.glb [--game <game_bundle_dir>]
#
# And to delete any previously generated ones:
#   rm -f "$OUTPUT_ROOT"/resources/scenes/*.glb

echo "=============================================="
echo " Export Complete!"
echo "=============================================="
echo ""
echo "Output structure:"
echo "  $OUTPUT_ROOT/"
echo "  ├── models/prefabs/        (*.glb)"
echo "  │   └── <prefab_name>.glb"
echo "  ├── resources/"
echo "  │   ├── textures/          (*.png, MD5-deduped)"
echo "  │   │   └── <hash>.png"
echo "  │   ├── scenes/            (*.tscn)"
echo "  │   └── materials/"
echo "  │       └── manifest.json"
echo ""
echo "To use in Godot:"
echo "  1. Copy Output/ to your Godot project"
echo "  2. Use ImportPlugin with manifest.json"
echo ""
