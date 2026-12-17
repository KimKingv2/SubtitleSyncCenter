#!/bin/bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
export PATH="$HOME/.dotnet:/opt/homebrew/bin:/opt/homebrew/sbin:/usr/local/bin:/usr/local/sbin:$PATH"
BUILD_ROOT="$HOME/Library/Caches/SubtitleSyncCenter-build-v0.2.3"
SOURCE_CACHE_DIR="$BUILD_ROOT/source-cache/SubtitleEdit-5.4.0"
PREVIOUS_SOURCE_DIR="$HOME/Library/Caches/SubtitleSyncCenter-build-v0.2.1/SubtitleEdit-5.4.0"
BUILD_SOURCE_DIR="$BUILD_ROOT/build-work/SubtitleEdit-5.4.0"
ARCHIVE="$BUILD_ROOT/subtitleedit-v5.4.0.tar.gz"
OUTPUT_DIR="$HOME/Applications/SubtitleSyncCenter-v0.2.3"
STAGE_DIR="$HOME/Applications/.SubtitleSyncCenter-v0.2.3-stage-$$"

printf '\nSubtitle Sync Center v0.2.3 | macOS Apple Silicon\n'
printf 'This hotfix corrects subtitle-candidate metadata argument order and keeps the v0.2.1 source cache intact.\n\n'

if [ "$(uname -m)" != "arm64" ]; then
  echo "This package targets native Apple Silicon (arm64). Open Terminal natively, not through Rosetta."
  read -r -p "Press Return to close..."
  exit 1
fi

mkdir -p "$BUILD_ROOT/source-cache" "$BUILD_ROOT/build-work" "$HOME/Applications"
cleanup() { rm -rf "$STAGE_DIR"; }
trap cleanup EXIT

if ! command -v dotnet >/dev/null 2>&1 || ! dotnet --list-sdks 2>/dev/null | grep -q '^10\.'; then
  echo ".NET 10 SDK is required. It will be installed per-user in ~/.dotnet (no admin password)."
  read -r -p "Install .NET 10 SDK now? [y/N] " ANSWER
  case "$ANSWER" in
    y|Y|yes|YES)
      curl -L --fail --retry 3 "https://dot.net/v1/dotnet-install.sh" -o "$BUILD_ROOT/dotnet-install.sh"
      bash "$BUILD_ROOT/dotnet-install.sh" --channel 10.0 --install-dir "$HOME/.dotnet"
      export DOTNET_ROOT="$HOME/.dotnet"
      export PATH="$HOME/.dotnet:$PATH"
      ;;
    *) echo "Build canceled. Install .NET 10 SDK and run build.command again."; exit 1 ;;
  esac
fi

if [ -x "$HOME/.dotnet/dotnet" ]; then
  export DOTNET_ROOT="$HOME/.dotnet"
  export PATH="$HOME/.dotnet:$PATH"
fi
if ! dotnet --list-sdks | grep -q '^10\.'; then
  echo ".NET 10 SDK is still not visible. Open a new Terminal and run build.command again."
  read -r -p "Press Return to close..."
  exit 1
fi

if [ ! -f "$SOURCE_CACHE_DIR/src/ui/UI.csproj" ] && [ -f "$PREVIOUS_SOURCE_DIR/src/ui/UI.csproj" ]; then
  SOURCE_CACHE_DIR="$PREVIOUS_SOURCE_DIR"
  echo "Reusing the already downloaded Subtitle Edit v5.4.0 source from the v0.2.1 build cache (read-only source layout)..."
fi

if [ ! -f "$SOURCE_CACHE_DIR/src/ui/UI.csproj" ]; then
  echo "Downloading the pinned Subtitle Edit v5.4.0 source..."
  mkdir -p "$BUILD_ROOT/unpack"
  curl -L --fail --retry 3 "https://github.com/SubtitleEdit/subtitleedit/archive/refs/tags/v5.4.0.tar.gz" -o "$ARCHIVE"
  rm -rf "$BUILD_ROOT/unpack"/* "$SOURCE_CACHE_DIR"
  mkdir -p "$(dirname "$SOURCE_CACHE_DIR")"
  tar -xzf "$ARCHIVE" -C "$BUILD_ROOT/unpack"
  EXTRACTED="$BUILD_ROOT/unpack/subtitleedit-5.4.0"
  if [ ! -d "$EXTRACTED/src/ui" ]; then
    EXTRACTED="$(find "$BUILD_ROOT/unpack" -maxdepth 2 -type d -name 'subtitleedit-*' | head -n 1)"
  fi
  if [ -z "${EXTRACTED:-}" ] || [ ! -f "$EXTRACTED/src/ui/UI.csproj" ]; then
    echo "Could not locate the extracted Subtitle Edit source tree."
    exit 1
  fi
  mv "$EXTRACTED" "$SOURCE_CACHE_DIR"
fi

# Build in a version-specific overlay. Only upstream source files/directories are symlinked;
# the new SubtitleSyncCenter project and all its obj/bin files stay in the v0.2.3 cache.
# This avoids deleting or replacing tools/SubtitleSyncCenter from the user's v0.2.1 cache.
rm -rf "$BUILD_SOURCE_DIR"
mkdir -p "$BUILD_SOURCE_DIR"
for ENTRY in "$SOURCE_CACHE_DIR"/* "$SOURCE_CACHE_DIR"/.[!.]*; do
  [ -e "$ENTRY" ] || [ -L "$ENTRY" ] || continue
  NAME="$(basename "$ENTRY")"
  case "$NAME" in
    tools|.git) continue ;;
  esac
  ln -s "$ENTRY" "$BUILD_SOURCE_DIR/$NAME"
done
mkdir -p "$BUILD_SOURCE_DIR/tools"
cp -R "$SCRIPT_DIR/tools/SubtitleSyncCenter" "$BUILD_SOURCE_DIR/tools/"

printf '\nPublishing the standalone macOS ARM64 executable...\n'
rm -rf "$STAGE_DIR"
mkdir -p "$STAGE_DIR"
dotnet publish "$BUILD_SOURCE_DIR/tools/SubtitleSyncCenter/SubtitleSyncCenter.csproj" \
  --configuration Release \
  --runtime osx-arm64 \
  --self-contained true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true \
  --output "$STAGE_DIR"

cp "$SCRIPT_DIR/run.command" "$STAGE_DIR/run.command"
cp "$SCRIPT_DIR/README.md" "$STAGE_DIR/README.md"
cp "$SCRIPT_DIR/NOTICE.txt" "$STAGE_DIR/NOTICE.txt"
chmod +x "$STAGE_DIR/run.command" "$STAGE_DIR/SubtitleSyncCenter"

printf '\nRunning the packaged self-test before installing...\n'
"$STAGE_DIR/SubtitleSyncCenter" --self-test

BACKUP_DIR=""
if [ -d "$OUTPUT_DIR" ]; then
  BACKUP_DIR="$OUTPUT_DIR.backup-$(date -u +%Y%m%dT%H%M%SZ)-$$"
  mv "$OUTPUT_DIR" "$BACKUP_DIR"
fi
if mv "$STAGE_DIR" "$OUTPUT_DIR"; then
  echo "\nBuild and self-test passed."
  echo "Application folder: $OUTPUT_DIR"
  if [ -n "$BACKUP_DIR" ]; then echo "Previous build preserved at: $BACKUP_DIR"; fi
else
  if [ -n "$BACKUP_DIR" ] && [ -d "$BACKUP_DIR" ]; then mv "$BACKUP_DIR" "$OUTPUT_DIR"; fi
  echo "Could not install the new build; previous build was restored when possible."
  exit 1
fi

printf '\nDouble-click run.command to scan a folder and choose one or all matched episodes.\n'
read -r -p "Press Return to close..."
