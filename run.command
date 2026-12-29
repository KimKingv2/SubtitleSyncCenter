#!/bin/bash
set -euo pipefail

APP_DIR="$(cd "$(dirname "$0")" && pwd)"
export PATH="/opt/homebrew/bin:/opt/homebrew/sbin:/usr/local/bin:/usr/local/sbin:$HOME/.dotnet:$PATH"
BIN="$APP_DIR/SubtitleSyncCenter"
INSTALLED_APP_DIR="$HOME/Applications/SubtitleSyncCenter-v0.2.15"

pause_and_exit() {
  local code="$1"
  echo
  read -r -p "Press Return to close..."
  exit "$code"
}

choose_folder() {
  local prompt="${1:-Choose the folder containing video or MP3 audio sources}"
  osascript - "$prompt" <<'APPLESCRIPT' 2>/dev/null || true
on run argv
  set promptText to item 1 of argv
  set pickedFolder to choose folder with prompt promptText
  return POSIX path of pickedFolder
end run
APPLESCRIPT
}

choose_file() {
  local prompt="$1"
  osascript - "$prompt" <<'APPLESCRIPT' 2>/dev/null || true
on run argv
  set promptText to item 1 of argv
  set pickedFile to choose file with prompt promptText
  return POSIX path of pickedFile
end run
APPLESCRIPT
}

find_first_model() {
  local pattern="$1"
  find "$HOME/Library/Application Support" "$HOME/.cache" "$HOME/Library/Caches" \
    -type f -name "$pattern" -print -quit 2>/dev/null || true
}

if [ ! -x "$BIN" ]; then
  INSTALLED_BIN="$INSTALLED_APP_DIR/SubtitleSyncCenter"
  INSTALLED_RUN="$INSTALLED_APP_DIR/run.command"
  if [ -x "$INSTALLED_BIN" ] && [ -x "$INSTALLED_RUN" ]; then
    echo "Source-project launcher detected. Handing off to the installed v0.2.15 application..."
    exec "$INSTALLED_RUN" "$@"
  fi

  echo "SubtitleSyncCenter executable was not found beside this launcher."
  echo "Installed v0.2.15 was not found at: $INSTALLED_APP_DIR"
  echo "Run build.command from the project folder first."
  pause_and_exit 1
fi

ROOT="$(choose_folder 'Choose the folder containing video or MP3 audio sources')"
if [ -z "$ROOT" ]; then echo "Canceled."; exit 0; fi

printf '\nScanning video/MP3 media sources, pairing English subtitles by SxxEyy, and checking audio tracks...\n\n'
SUBTITLE_ROOT=""
PLAN_STATUS=0
PLAN="$("$BIN" --plan-only --root "$ROOT" 2>&1)" || PLAN_STATUS=$?
printf '%s\n' "$PLAN"
MATCHED="$(printf '%s\n' "$PLAN" | sed -nE 's/^PLAN_MATCHED=([0-9]+)$/\1/p' | tail -n 1)"
WARNINGS="$(printf '%s\n' "$PLAN" | sed -nE 's/^PLAN_WARNINGS=([0-9]+)$/\1/p' | tail -n 1)"
NO_SUBTITLE_MATCH="$(printf '%s\n' "$PLAN" | sed -nE 's/^PLAN_NO_SUBTITLE_MATCH=([0-9]+)$/\1/p' | tail -n 1)"
CAN_RETRY="$(printf '%s\n' "$PLAN" | sed -nE 's/^PLAN_CAN_RETRY_SUBTITLE_ROOT=([0-9]+)$/\1/p' | tail -n 1)"

if [ "${MATCHED:-0}" -eq 0 ] && [ "${CAN_RETRY:-0}" -gt 0 ]; then
  echo
  echo "No processable English subtitle was matched. A separate subtitle folder can be selected and indexed by SxxEyy."
  SUBTITLE_ROOT="$(choose_folder 'Choose the separate folder containing external English subtitles (SxxEyy matching)')"
  if [ -n "$SUBTITLE_ROOT" ]; then
    printf '\nRetrying the one-to-one episode-key scan using the selected subtitle folder...\n\n'
    PLAN_STATUS=0
    PLAN="$("$BIN" --plan-only --root "$ROOT" --subtitle-root "$SUBTITLE_ROOT" 2>&1)" || PLAN_STATUS=$?
    printf '%s\n' "$PLAN"
    MATCHED="$(printf '%s\n' "$PLAN" | sed -nE 's/^PLAN_MATCHED=([0-9]+)$/\1/p' | tail -n 1)"
    WARNINGS="$(printf '%s\n' "$PLAN" | sed -nE 's/^PLAN_WARNINGS=([0-9]+)$/\1/p' | tail -n 1)"
    NO_SUBTITLE_MATCH="$(printf '%s\n' "$PLAN" | sed -nE 's/^PLAN_NO_SUBTITLE_MATCH=([0-9]+)$/\1/p' | tail -n 1)"
    CAN_RETRY="$(printf '%s\n' "$PLAN" | sed -nE 's/^PLAN_CAN_RETRY_SUBTITLE_ROOT=([0-9]+)$/\1/p' | tail -n 1)"
  fi
fi

if [ -z "${MATCHED:-}" ] || [ "$MATCHED" -eq 0 ]; then
  echo "No processable English subtitle/audio pair was found. Original files were not modified."
  pause_and_exit 3
fi

if [ -n "$WARNINGS" ] && [ "$WARNINGS" -gt 0 ]; then
  WARNING_CHOICE="$(osascript - "$WARNINGS" <<'APPLESCRIPT' 2>/dev/null || true
on run argv
  set warningCount to item 1 of argv
  set result to display dialog (warningCount & " matched episode(s) have preflight warnings. Review the scan output above. Some subtitle/audio language tags may be missing, forced/SDH sidecars may not contain full dialogue, or a video source's audio/video start offset may be unknown and assumed to be 0 ms. Standalone MP3 files use their decoded audio timeline from 00:00.000. Continue anyway?") with title "Review matching warnings" buttons {"Cancel", "Continue"} default button "Cancel" with icon caution
  return button returned of result
end run
APPLESCRIPT
)"
  if [ "$WARNING_CHOICE" != "Continue" ]; then echo "Canceled before processing."; pause_and_exit 0; fi
fi

CHOICE="$(osascript - "$MATCHED" <<'APPLESCRIPT' 2>/dev/null || true
on run argv
  set matchedCount to item 1 of argv
  set choices to {"All matched episodes (" & matchedCount & ")", "First matched episode only", "Cancel"}
  set picked to choose from list choices with title "Subtitle Sync Center" with prompt "Choose the batch size. All episodes are processed sequentially to keep memory use stable." default items {item 1 of choices}
  if picked is false then return "Cancel"
  return item 1 of picked
end run
APPLESCRIPT
)"
case "$CHOICE" in
  "All matched episodes"*) MAX_EPISODES=0 ;;
  "First matched episode only") MAX_EPISODES=1 ;;
  *) echo "Canceled."; exit 0 ;;
esac

OVERWRITE_CHOICE="$(osascript <<'APPLESCRIPT' 2>/dev/null || true
set choices to {"Skip existing outputs (recommended)", "Back up and replace existing outputs"}
set picked to choose from list choices with title "Existing outputs" with prompt "How should existing generated subtitles be handled?" default items {item 1 of choices}
if picked is false then return "Skip"
return item 1 of picked
APPLESCRIPT
)"

CACHE_CHOICE="$(osascript <<'APPLESCRIPT' 2>/dev/null || true
set choices to {"Reuse Parakeet transcript cache (recommended)", "Disable transcript cache"}
set picked to choose from list choices with title "Resume and cache" with prompt "Only word-level transcript SRT files are cached. Extracted audio and original media are never retained." default items {item 1 of choices}
if picked is false then return "Reuse"
return item 1 of picked
APPLESCRIPT
)"

ADVANCE_CHOICE="$(osascript <<'APPLESCRIPT' 2>/dev/null || true
set picked to display dialog "AI 字幕校正完成後，是否還要將整份字幕整體提前 0.1 秒？預設不提前；只有在實際播放確認字幕普遍偏晚時才建議開啟。" with title "整體時間微調" buttons {"不整體提前", "整體提前 0.1 秒"} default button "不整體提前"
return button returned of picked
APPLESCRIPT
)"
ADVANCE_MS=0
if [ "$ADVANCE_CHOICE" = "整体提前 0.1 秒" ] || [ "$ADVANCE_CHOICE" = "整體提前 0.1 秒" ]; then
  ADVANCE_MS=100
fi
if [ "$ADVANCE_MS" -eq 100 ]; then
  echo "Final global advance: 100 ms earlier."
else
  echo "Final global advance: disabled (0 ms)."
fi

CRISP="$(find "$HOME/Library/Application Support" "$HOME/.cache" -type f \( -name 'crispasr' -o -name 'crispasr-*' \) -perm -111 -print -quit 2>/dev/null || true)"
if [ -z "$CRISP" ]; then CRISP="$(choose_file "Choose the CrispASR executable used by Subtitle Edit")"; fi
if [ -z "$CRISP" ] || [ ! -x "$CRISP" ]; then echo "CrispASR executable was not selected or is not executable."; pause_and_exit 1; fi

PARAKEET="$(find_first_model 'parakeet-tdt-0.6b-v3-q4_k.gguf')"
if [ -z "$PARAKEET" ]; then PARAKEET="$(choose_file "Choose the Parakeet v3 GGUF speech-to-text model")"; fi
if [ -z "$PARAKEET" ] || [ ! -f "$PARAKEET" ]; then echo "Parakeet model was not selected."; pause_and_exit 1; fi

CANARY="$(find_first_model 'canary-ctc-aligner-q8_0.gguf')"
if [ -z "$CANARY" ]; then CANARY="$(choose_file "Choose the Canary CTC aligner GGUF model")"; fi
if [ -z "$CANARY" ] || [ ! -f "$CANARY" ]; then echo "Canary CTC model was not selected."; pause_and_exit 1; fi

VAD="$(find_first_model 'ggml-silero-v*.bin')"
if [ -z "$VAD" ]; then VAD="$(find_first_model 'ggml-silero-vad.bin')"; fi

ARGS=(
  --root "$ROOT"
  --crispasr "$CRISP"
  --parakeet-model "$PARAKEET"
  --aligner-model "$CANARY"
  --language en
  --advance-ms "$ADVANCE_MS"
  --max-episodes "$MAX_EPISODES"
)
if [ -n "$SUBTITLE_ROOT" ]; then ARGS+=(--subtitle-root "$SUBTITLE_ROOT"); fi
if [ -n "$VAD" ]; then ARGS+=(--vad-model "$VAD"); fi
if [[ "$OVERWRITE_CHOICE" == "Back up and replace existing outputs"* ]]; then ARGS+=(--overwrite); fi
if [[ "$CACHE_CHOICE" == "Disable transcript cache"* ]]; then ARGS+=(--no-cache); fi

printf '\nStarting Subtitle Sync Center v0.2.15...\n\n'
if "$BIN" "${ARGS[@]}"; then
  STATUS=0
else
  STATUS=$?
fi
open "$ROOT/_SubtitleSync" 2>/dev/null || true
pause_and_exit "$STATUS"
