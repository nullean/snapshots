#!/usr/bin/env bash
# Lays out the build context of container/Dockerfile: the Dockerfile and, per architecture, the native snap that the AOT jobs packed.
#   build/container-context.sh <folder with Nullean.Snapshots.Cli.<rid>.<version>.nupkg files> <context folder>
# The binary of each architecture is read out of the tool package, so the image holds exactly what NuGet gets.
set -euo pipefail

feed="${1:?the folder with the tool packages}"
context="${2:?the context folder to make}"
here="$(cd "$(dirname "$0")/.." && pwd)"

for pair in linux-x64:amd64 linux-arm64:arm64; do
  rid="${pair%%:*}"
  arch="${pair##*:}"
  package="$(find "$feed" -name "Nullean.Snapshots.Cli.${rid}.*.nupkg" | head -n 1)"
  [ -n "$package" ] || { echo "no package for $rid in $feed" >&2; exit 1; }
  mkdir -p "$context/linux-$arch"
  unzip -p "$package" "tools/any/$rid/snap" > "$context/linux-$arch/snap"
  chmod +x "$context/linux-$arch/snap"
done
cp "$here/container/Dockerfile" "$context/Dockerfile"
ls -la "$context" "$context"/linux-*
