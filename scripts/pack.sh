#!/usr/bin/env bash

set -euo pipefail

root_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root_dir"

output_dir="artifacts/package"

VERSION=""
RELEASE=false
while getopts "v:r" opt; do
  case $opt in
    v) VERSION="$OPTARG" ;;
    # Releases ship the Guardrails CLI precompiled for linux-x64 and win-x64 (~23 MB each, ~12% faster Full checks).
    r) RELEASE=true ;;
    *) echo "Usage: $0 [-v <axial-version>] [-r]"; exit 1 ;;
  esac
done

version_args=()
if [[ -n "$VERSION" ]]; then
  version_args+=("-p:Version=$VERSION")
fi

# Same version as the packs below, so they reuse this build instead of rebuilding the analyzer and tool.
bash scripts/ensure-guardrails-built.sh Release "${version_args[@]}"

mkdir -p "$output_dir"
find "$output_dir" -maxdepth 1 -type f \( -name '*.nupkg' -o -name '*.snupkg' \) -delete

projects=(
  "src/Axial/Axial.fsproj"
  "src/Axial.Console/Axial.Console.fsproj"
  "src/Axial.ElmishFlows/Axial.ElmishFlows.fsproj"
  "src/Axial.FileSystem/Axial.FileSystem.fsproj"
  "src/Axial.HttpClient/Axial.HttpClient.fsproj"
  "src/Axial.WebSocket/Axial.WebSocket.fsproj"
  "src/Axial.Network/Axial.Network.fsproj"
  "src/Axial.Process/Axial.Process.fsproj"
  "src/Axial.Configuration/Axial.Configuration.fsproj"
  "src/Axial.Hosting/Axial.Hosting.fsproj"
  "src/Axial.Hosting.AspNetCore/Axial.Hosting.AspNetCore.fsproj"
  "src/Axial.Hosting.GenHttp/Axial.Hosting.GenHttp.fsproj"
  "src/Axial.Hosting.Node/Axial.Hosting.Node.fsproj"
  "src/Axial.Hosting.Browser/Axial.Hosting.Browser.fsproj"
  "src/Axial.Telemetry/Axial.Telemetry.fsproj"
  "src/Axial.Telemetry.JavaScript/Axial.Telemetry.JavaScript.fsproj"
  "src/Axial.Guardrails/Axial.Guardrails.fsproj"
  "src/Axial.Tool/Axial.Tool.fsproj"
)

echo "Packing projects to $output_dir..."

for project in "${projects[@]}"; do
  echo "--- Packing $(basename "$project") ---"
  project_args=()
  if [[ "$RELEASE" == true && "$(basename "$project")" == Axial.Guardrails.fsproj ]]; then
    project_args+=("-p:AxialGuardrailsPrecompileCli=true")
  fi
  dotnet pack "$project" --configuration Release --output "$output_dir" "${version_args[@]}" "${project_args[@]}"
done

echo "Done. Packages are in $output_dir"
ls -1 "$output_dir"/*.nupkg
