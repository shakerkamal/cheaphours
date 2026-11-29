#!/usr/bin/env bash
# Renders every docs/diagrams/<name>.mmd into docs/images/<name>-light.svg and docs/images/<name>-dark.svg with the
# Mermaid CLI's Docker image, pinned by version and digest, and the settings in docs/diagrams/mermaid-config.json
# (SVG text labels, a system font, a fixed seed so an unchanged source renders byte for byte the same). Commit each
# source with both of its images. Needs Docker; runs on Linux, macOS and Git Bash. Exit codes: 0 done, 1 a source
# failed to render (named), 2 Docker is missing.
set -euo pipefail

cd "$(dirname "$0")/.."

readonly IMAGE=minlag/mermaid-cli:11.12.0@sha256:bad64c9d9ad917c8dfbe9d9e9c162b96f6615ff019b37058638d16eb27ce7783

command -v docker >/dev/null 2>&1 || { echo "render-diagrams: Docker is needed." >&2; exit 2; }
docker info >/dev/null 2>&1 || { echo "render-diagrams: the Docker engine is not reachable." >&2; exit 2; }

# Git Bash rewrites paths that start with / and needs the Windows form of the working directory for the mount.
repo=$PWD
if [ -n "${MSYSTEM:-}" ]; then
  export MSYS_NO_PATHCONV=1
  repo=$(pwd -W)
fi

render() {
  local source=$1 theme=$2 output=$3
  # The caller's user id, so the images are not owned by another user on Linux; Chromium needs a writable HOME.
  docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -v "$repo:/data" "$IMAGE" \
    -i "/data/$source" -o "/data/$output" -t "$theme" -b transparent -c /data/docs/diagrams/mermaid-config.json -q
}

count=0
for source in docs/diagrams/*.mmd; do
  name=$(basename "$source" .mmd)
  for variant in light dark; do
    theme=default
    [ "$variant" = dark ] && theme=dark
    if ! render "$source" "$theme" "docs/images/$name-$variant.svg" >/dev/null; then
      echo "render-diagrams: $source failed to render ($variant)." >&2
      exit 1
    fi
  done
  echo "rendered $source"
  count=$((count + 1))
done
echo "$count diagrams, $((count * 2)) images in docs/images/"
