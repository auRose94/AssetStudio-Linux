#!/usr/bin/env bash
# rebuild.sh — SDK-10-proof TestCLI build + runtime restore.
#
# WHY THIS EXISTS: `dotnet build TestCLI.csproj -c Release` is unreliable under
# dotnet SDK 10 — the vendored SharpGLTF multi-target build breaks its non-net8
# legs, incremental builds skip AssetStudio silently (leaving stale artifacts),
# and --no-dependencies builds PRUNE TestCLI/bin (runtimeconfig.json, deps.json
# and the AssetStudio*/SharpGLTF private copies vanish). This script rebuilds
# only the net8.0 legs against the last-good assemblies and restores the
# runtime file set afterwards. If deps.json is ever lost, regenerate it from
# TestCLI.deps.json.bak.
#
# Usage: TestCLI/rebuild.sh    (then run TestCLI/bin/Release/net8.0/TestCLI.dll)
set -euo pipefail
cd "$(dirname "$0")"

echo "[rebuild] AssetStudio (net8.0 leg)"
DOTNET_ROLL_FORWARD=Major dotnet build ../AssetStudio/AssetStudio.csproj -c Release -p:TargetFramework=net8.0 --no-dependencies
echo "[rebuild] TestCLI"
DOTNET_ROLL_FORWARD=Major dotnet build TestCLI.csproj -c Release --no-dependencies

T=bin/Release/net8.0
printf '{"runtimeOptions":{"tfm":"net8.0","framework":{"name":"Microsoft.NETCore.App","version":"8.0.0","rollForward":"Major"}}}' > "$T/TestCLI.runtimeconfig.json"
[ -f "$T/TestCLI.deps.json" ] || cp "$T/TestCLI.deps.json.bak" "$T/TestCLI.deps.json"
# Refresh the obj intermediates too: TestCLI's reference-copy step pulls
# AssetStudio.dll from AssetStudio/obj, so a stale obj copy would silently
# overwrite the fresh bin build we just restored.
cp ../AssetStudio/bin/Release/net8.0/AssetStudio.dll ../AssetStudio/obj/Release/net8.0/AssetStudio.dll
cp ../AssetStudio/bin/Release/net8.0/*.dll "$T/"
cp ../AssetStudioUtility/bin/Release/net8.0/*.dll "$T/"
echo "[rebuild] runtime restored: $T/TestCLI.dll"
