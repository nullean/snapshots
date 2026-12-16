#!/usr/bin/env bash
# Builds container/Dockerfile for both architectures from a context made by build/container-context.sh and pushes it as
# ghcr.io/nullean/snap:<version>, and for a stable release also :<major>.<minor>, :<major> and :latest. The caller is logged in to ghcr.io.
#   build/container-push.sh <context folder> <version> <repository, owner/name>
#
# One image per architecture (<version>-amd64, <version>-arm64), then a manifest that names both under each tag. The default builder is
# used because the multi-platform one boots a buildkit image from Docker Hub, whose rate limit (HTTP 429) failed the release of 0.28.0;
# this needs nothing from Docker Hub. Nothing is run in the build (the Dockerfile only copies), so the other architecture needs no emulation.
set -euo pipefail

context="${1:?the context folder}"
version="${2:?the version}"
repository="${3:?the repository, owner/name}"
image=ghcr.io/nullean/snap

tags=("$version")
# 0.27.0 also moves 0.27, 0 and latest; a pre-release (0.28.0-beta.1) is only itself.
if [[ "$version" =~ ^([0-9]+)\.([0-9]+)\.[0-9]+$ ]]; then
  tags+=("${BASH_REMATCH[1]}.${BASH_REMATCH[2]}" "${BASH_REMATCH[1]}" latest)
fi

labels=(
  --label org.opencontainers.image.source="https://github.com/$repository"
  --label org.opencontainers.image.version="$version"
  --label org.opencontainers.image.description="snap, the Nullean.Snapshots CLI, as a native binary on distroless"
  --label org.opencontainers.image.licenses=MIT
)
for arch in amd64 arm64; do
  docker build --platform "linux/$arch" "${labels[@]}" --tag "$image:$version-$arch" "$context"
  docker push "$image:$version-$arch"
done
for tag in "${tags[@]}"; do
  docker buildx imagetools create --tag "$image:$tag" "$image:$version-amd64" "$image:$version-arm64"
done
