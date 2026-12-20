#!/bin/bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
export PATH="$HOME/.dotnet:/opt/homebrew/bin:/opt/homebrew/sbin:/usr/local/bin:/usr/local/sbin:$PATH"
BUILD_ROOT="$HOME/Library/Caches/SubtitleSyncCenter-build-v0.2.13"
SOURCE_CACHE_DIR="$BUILD_ROOT/source-cache/SubtitleEdit-5.4.0"
PREVIOUS_V0_2_12_SOURCE_DIR="$HOME/Library/Caches/SubtitleSyncCenter-build-v0.2.12/source-cache/SubtitleEdit-5.4.0"
PREVIOUS_V0_2_11_SOURCE_DIR="$HOME/Library/Caches/SubtitleSyncCenter-build-v0.2.11/source-cache/SubtitleEdit-5.4.0"
PREVIOUS_V0_2_10_SOURCE_DIR="$HOME/Library/Caches/SubtitleSyncCenter-build-v0.2.10/source-cache/SubtitleEdit-5.4.0"
PREVIOUS_V0_2_9_SOURCE_DIR="$HOME/Library/Caches/SubtitleSyncCenter-build-v0.2.9/source-cache/SubtitleEdit-5.4.0"
PREVIOUS_V0_2_8_SOURCE_DIR="$HOME/Library/Caches/SubtitleSyncCenter-build-v0.2.8/source-cache/SubtitleEdit-5.4.0"
PREVIOUS_V0_2_7_SOURCE_DIR="$HOME/Library/Caches/SubtitleSyncCenter-build-v0.2.7/source-cache/SubtitleEdit-5.4.0"
PREVIOUS_V0_2_6_SOURCE_DIR="$HOME/Library/Caches/SubtitleSyncCenter-build-v0.2.6/source-cache/SubtitleEdit-5.4.0"
PREVIOUS_V0_2_5_SOURCE_DIR="$HOME/Library/Caches/SubtitleSyncCenter-build-v0.2.5/source-cache/SubtitleEdit-5.4.0"
PREVIOUS_V0_2_4_SOURCE_DIR="$HOME/Library/Caches/SubtitleSyncCenter-build-v0.2.4/source-cache/SubtitleEdit-5.4.0"
PREVIOUS_V0_2_3_SOURCE_DIR="$HOME/Library/Caches/SubtitleSyncCenter-build-v0.2.3/source-cache/SubtitleEdit-5.4.0"
PREVIOUS_V0_2_1_SOURCE_DIR="$HOME/Library/Caches/SubtitleSyncCenter-build-v0.2.1/SubtitleEdit-5.4.0"
BUILD_SOURCE_DIR="$BUILD_ROOT/build-work/SubtitleEdit-5.4.0"
ARCHIVE="$BUILD_ROOT/subtitleedit-v5.4.0.tar.gz"
APP_INSTALL_DIR="$HOME/Applications/SubtitleSyncCenter-v0.2.13"
STAGE_DIR=""

printf '\nSubtitle Sync Center v0.2.13 | macOS Apple Silicon\n'
printf 'This headless build excludes the unused desktop Styles.axaml from Avalonia XAML compilation.\n\n'

if [ "$(uname -m)" != "arm64" ]; then
  echo "This package targets native Apple Silicon (arm64). Open Terminal natively, not through Rosetta."
  read -r -p "Press Return to close..."
  exit 1
fi

mkdir -p "$BUILD_ROOT/source-cache" "$BUILD_ROOT/build-work" "$HOME/Applications"
STAGE_DIR="$(mktemp -d "$HOME/Applications/.SubtitleSyncCenter-v0.2.13-stage.XXXXXX")"
cleanup() { if [ -n "$STAGE_DIR" ]; then rm -rf "$STAGE_DIR"; fi; }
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

if [ ! -f "$SOURCE_CACHE_DIR/src/ui/UI.csproj" ]; then
  for CANDIDATE_SOURCE_DIR in "$PREVIOUS_V0_2_12_SOURCE_DIR" "$PREVIOUS_V0_2_11_SOURCE_DIR" "$PREVIOUS_V0_2_10_SOURCE_DIR" "$PREVIOUS_V0_2_9_SOURCE_DIR" "$PREVIOUS_V0_2_8_SOURCE_DIR" "$PREVIOUS_V0_2_7_SOURCE_DIR" "$PREVIOUS_V0_2_6_SOURCE_DIR" "$PREVIOUS_V0_2_5_SOURCE_DIR" "$PREVIOUS_V0_2_4_SOURCE_DIR" "$PREVIOUS_V0_2_3_SOURCE_DIR" "$PREVIOUS_V0_2_1_SOURCE_DIR"; do
    if [ -f "$CANDIDATE_SOURCE_DIR/src/ui/UI.csproj" ]; then
      SOURCE_CACHE_DIR="$CANDIDATE_SOURCE_DIR"
      echo "Reusing the already downloaded Subtitle Edit v5.4.0 source from an earlier build cache (read-only source tree)..."
      break
    fi
  done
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

# Build in a version-specific overlay. Keep the upstream source cache read-only:
# mirror the src directory structure locally, symlink individual source/resource files,
# and deliberately omit every upstream bin/obj directory. MSBuild must create its own
# reference assemblies and intermediate outputs inside this v0.2.13 workspace. This avoids
# the v0.2.3 CS0006 failure caused by reusing intermediate-output paths through a src symlink.
# The user's v0.2.1/v0.2.3 source caches and installed applications are never cleaned or replaced.
rm -rf "$BUILD_SOURCE_DIR"
mkdir -p "$BUILD_SOURCE_DIR" "$BUILD_SOURCE_DIR/src"

for ENTRY in "$SOURCE_CACHE_DIR"/* "$SOURCE_CACHE_DIR"/.[!.]*; do
  [ -e "$ENTRY" ] || [ -L "$ENTRY" ] || continue
  NAME="$(basename "$ENTRY")"
  case "$NAME" in
    tools|src|.git) continue ;;
  esac
  ln -s "$ENTRY" "$BUILD_SOURCE_DIR/$NAME"
done

# Create real directories under src, excluding any cached MSBuild bin/obj trees.
(
  cd "$SOURCE_CACHE_DIR/src"
  find . \( -name obj -o -name bin \) -prune -o -type d -print
) | while IFS= read -r RELATIVE_PATH; do
  RELATIVE_PATH="${RELATIVE_PATH#./}"
  [ -n "$RELATIVE_PATH" ] || continue
  mkdir -p "$BUILD_SOURCE_DIR/src/$RELATIVE_PATH"
done

# Link source and resource files individually. No upstream directory, bin, or obj
# directory is linked into the build workspace.
(
  cd "$SOURCE_CACHE_DIR/src"
  find . \( -name obj -o -name bin \) -prune -o \( -type f -o -type l \) -print
) | while IFS= read -r RELATIVE_PATH; do
  RELATIVE_PATH="${RELATIVE_PATH#./}"
  [ -n "$RELATIVE_PATH" ] || continue
  ln -s "$SOURCE_CACHE_DIR/src/$RELATIVE_PATH" "$BUILD_SOURCE_DIR/src/$RELATIVE_PATH"
done
# Subtitle Sync Center is a headless CLI. It references the upstream UI assembly
# for Subtitle Edit's timing classes, but never runs the desktop application's
# ConfigureApplication() method. Styles.axaml is loaded only by that desktop app.
# Exclude this one unused AvaloniaXaml item in a workspace-local UI.csproj copy.
# Keep the upstream Styles.axaml and every other source/resource file unchanged.
UI_CSPROJ_SOURCE="$SOURCE_CACHE_DIR/src/ui/UI.csproj"
UI_CSPROJ="$BUILD_SOURCE_DIR/src/ui/UI.csproj"
UI_CSPROJ_TEMP="$BUILD_SOURCE_DIR/src/ui/.UI.csproj.headless-$$"
if [ ! -f "$UI_CSPROJ_SOURCE" ] || [ ! -f "$UI_CSPROJ" ]; then
  echo "Missing pinned upstream UI.csproj in the source cache or build workspace."
  exit 1
fi
python3 - "$UI_CSPROJ_SOURCE" "$UI_CSPROJ_TEMP" <<'PY'
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

source = Path(sys.argv[1])
target = Path(sys.argv[2])
raw = source.read_bytes()

try:
    project = raw.decode("utf-8-sig")
except UnicodeDecodeError as exc:
    raise SystemExit(f"UI.csproj is not valid UTF-8: {exc}")

needle = '<AvaloniaXaml Remove="Assets\\Themes\\**" />'
if project.count(needle) != 1:
    raise SystemExit(
        "Could not uniquely locate the upstream AvaloniaXaml exclusion group in UI.csproj."
    )

exclusion = '<AvaloniaXaml Remove="Styles.axaml" />'
if exclusion in project:
    raise SystemExit("Unexpected pre-existing Styles.axaml exclusion in upstream UI.csproj.")

project = project.replace(
    needle,
    needle + '\n\t  ' + exclusion,
    1,
)

try:
    root = ET.fromstring(project)
except ET.ParseError as exc:
    raise SystemExit(f"Workspace UI.csproj would not be valid XML: {exc}")

if root.tag != "Project" or project.count(exclusion) != 1:
    raise SystemExit("Workspace UI.csproj failed the headless XAML exclusion check.")

target.write_bytes(project.encode("utf-8"))
PY

# Replace only the workspace UI.csproj symlink with its patched local copy.
rm -f "$UI_CSPROJ"
mv "$UI_CSPROJ_TEMP" "$UI_CSPROJ"
if [ -L "$UI_CSPROJ" ] || [ ! -f "$UI_CSPROJ" ]; then
  echo "Headless UI.csproj isolation failed: workspace project file is not local."
  exit 1
fi
if ! grep -Fq '<AvaloniaXaml Remove="Styles.axaml" />' "$UI_CSPROJ"; then
  echo "Headless UI.csproj is missing the Styles.axaml AvaloniaXaml exclusion."
  exit 1
fi
if ! cmp -s "$SOURCE_CACHE_DIR/src/ui/Styles.axaml" "$BUILD_SOURCE_DIR/src/ui/Styles.axaml"; then
  echo "The build workspace Styles.axaml differs from the pinned source cache; refusing to continue."
  exit 1
fi
printf 'Headless Avalonia project verified; Styles.axaml remains byte-identical and is excluded from XAML compilation.\n'


# These are the projects in the build reference chain: UI -> LibUiLogic -> LibSE.
# Explicitly create local intermediate/output folders and fail before MSBuild if any
# project directory or obj/bin folder has accidentally become a symlink.
for PROJECT_DIR in src/libse src/libuilogic src/ui; do
  case "$PROJECT_DIR" in
    src/libse) PROJECT_FILE="LibSE.csproj" ;;
    src/libuilogic) PROJECT_FILE="LibUiLogic.csproj" ;;
    src/ui) PROJECT_FILE="UI.csproj" ;;
  esac
  if [ ! -f "$BUILD_SOURCE_DIR/$PROJECT_DIR/$PROJECT_FILE" ]; then
    echo "Missing upstream project file in isolated workspace: $PROJECT_DIR/$PROJECT_FILE"
    exit 1
  fi
  mkdir -p "$BUILD_SOURCE_DIR/$PROJECT_DIR/obj" "$BUILD_SOURCE_DIR/$PROJECT_DIR/bin"
  for CHECK_DIR in "$BUILD_SOURCE_DIR/$PROJECT_DIR" "$BUILD_SOURCE_DIR/$PROJECT_DIR/obj" "$BUILD_SOURCE_DIR/$PROJECT_DIR/bin"; do
    if [ -L "$CHECK_DIR" ]; then
      echo "Workspace isolation check failed: $CHECK_DIR is a symlink."
      exit 1
    fi
  done
done

mkdir -p "$BUILD_SOURCE_DIR/tools"
cp -R "$SCRIPT_DIR/tools/SubtitleSyncCenter" "$BUILD_SOURCE_DIR/tools/"

printf '\nPublishing the standalone macOS ARM64 executable...\n'
# STAGE_DIR was created uniquely with mktemp near the start of this build.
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

# Never install into the build workspace. This guard protects the source tree from
# accidental path-variable reuse before the staged executable is moved.
EXPECTED_INSTALL_DIR="$HOME/Applications/SubtitleSyncCenter-v0.2.13"
if [ "$APP_INSTALL_DIR" != "$EXPECTED_INSTALL_DIR" ]; then
  echo "Unsafe install destination: $APP_INSTALL_DIR"
  exit 1
fi
case "$APP_INSTALL_DIR/" in
  "$BUILD_SOURCE_DIR"/*)
    echo "Refusing to install the application inside the temporary build workspace."
    exit 1
    ;;
esac

BACKUP_DIR=""
if [ -d "$APP_INSTALL_DIR" ]; then
  BACKUP_DIR="$APP_INSTALL_DIR.backup-$(date -u +%Y%m%dT%H%M%SZ)-$$"
  mv "$APP_INSTALL_DIR" "$BACKUP_DIR"
fi
if mv "$STAGE_DIR" "$APP_INSTALL_DIR"; then
  echo "\nBuild and self-test passed."
  echo "Application folder: $APP_INSTALL_DIR"
  if [ -n "$BACKUP_DIR" ]; then echo "Previous build preserved at: $BACKUP_DIR"; fi
else
  if [ -n "$BACKUP_DIR" ] && [ -d "$BACKUP_DIR" ]; then mv "$BACKUP_DIR" "$APP_INSTALL_DIR"; fi
  echo "Could not install the new build; previous build was restored when possible."
  exit 1
fi

printf '\nDouble-click run.command to scan a folder and choose one or all matched episodes.\n'
read -r -p "Press Return to close..."
