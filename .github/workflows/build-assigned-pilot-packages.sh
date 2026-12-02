#!/usr/bin/env bash
set -euo pipefail

feed="$RUNNER_TEMP/assigned-pilot-feed"
mkdir -p "$feed"
config="$GITHUB_WORKSPACE/NuGet.config"
# Standalone source packages must not inherit Field's central package management.
sources=$(mktemp -d "$RUNNER_TEMP/assigned-pilot-sources.XXXXXXXX")
mv "$GITHUB_WORKSPACE/assigned-candidates/sdk" "$GITHUB_WORKSPACE/assigned-candidates/mobile" "$sources/"
for package in Abstractions Field; do
    (cd "$sources/sdk" && dotnet pack "src/Honua.Sdk.$package/Honua.Sdk.$package.csproj" \
        -p:RestoreConfigFile="$config" -p:PackageVersion=6.3.0-preview.669.2 -o "$feed")
done
for package in Sdk Offline Offline.Tasks; do
    (cd "$sources/mobile" && dotnet pack "src/Honua.Mobile.$package/Honua.Mobile.$package.csproj" \
        -p:RestoreConfigFile="$config" -p:PackageVersion=0.1.0-alpha.3.490.2 -o "$feed")
done
cat > "$RUNNER_TEMP/assigned-pilot.config" <<EOF
<configuration>
  <packageSources><clear/><add key="pilot" value="$feed"/><add key="nuget.org" value="https://api.nuget.org/v3/index.json"/></packageSources>
  <packageSourceMapping>
    <packageSource key="pilot"><package pattern="Honua.Sdk.Field"/><package pattern="Honua.Sdk.Abstractions"/><package pattern="Honua.Mobile.Sdk"/><package pattern="Honua.Mobile.Offline"/><package pattern="Honua.Mobile.Offline.Tasks"/></packageSource>
    <packageSource key="nuget.org"><package pattern="*"/><package pattern="Honua.Sdk.Field"/><package pattern="Honua.Sdk.Abstractions"/><package pattern="Honua.Mobile.Sdk"/><package pattern="Honua.Mobile.Offline"/><package pattern="Honua.Mobile.Offline.Tasks"/></packageSource>
  </packageSourceMapping>
</configuration>
EOF
