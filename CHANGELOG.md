# Changelog

## v0.2.15 MP3 audio-only timeline synchronization

- Scan standalone `.mp3` files alongside the existing video formats. Pair each source with its external English SRT/ASS/SSA sidecar using the same unique `SxxEyy` episode-key rules; full basenames may differ.
- Treat the decoded MP3 audio timeline as the source timeline, with `00:00.000` as time zero. No video-start offset, silence padding, or video-relative trim is applied to an audio-only source.
- Reuse the existing 16 kHz mono extraction and Parakeet → RoughSync → Canary CTC → SubtitleRetimer pipeline. Original MP3 and subtitle sources remain read-only.
- Block an episode when multiple source files share its episode key, including a video plus an MP3, rather than guessing which timeline to use.
- Record `media`, `mediaType`, `mediaFingerprint`, and `audioOffsetFromMediaTimelineMilliseconds` in reports; episode and batch JSON schema is version 6.
- Add four deterministic MP3 regression tests. The packaged self-test gate increases from 55 to 59 tests.
- Use isolated v0.2.15 build cache/workspace and `~/Applications/SubtitleSyncCenter-v0.2.15/`; v0.2.14 remains available for rollback.
- **Acceptance boundary:** complete Mac ARM64 Publish, 59/59 packaged tests, one real MP3/SRT synchronization, and a video regression before accepting v0.2.15.

## v0.2.14 Subtitle Edit 5.5.0 audio-boundary refinement

- Upgrade the pinned upstream timing source from Subtitle Edit v5.4.0 to v5.5.0. Use a new `v0.2.14` source cache, workspace, archive, staging path, and install directory; never reuse or overwrite the v0.2.13 / v5.4.0 source cache or installation.
- Enable upstream `SpeechOnset` in `SubtitleRetimer`: 10 ms audio-level analysis refines early/late cue starts, retains quiet consonant lead-ins, guards against isolated clicks and short stop-consonant closures, and uses voiced-speech evidence to limit end extensions across pauses.
- Keep the upstream optional clip-based Parakeet start-refinement context and VAD speech-restart list explicitly null. No extra clip-transcription or VAD subprocess is enabled.
- Preserve Subtitle Sync Center's weak-speech multi-evidence hold, fallback, split/merge matcher, short-alignment review, RoughSync decision evidence, audio/video stream offset, frame snapping, and 0 ms default final advance.
- Add a per-cue `speechOnsetStartApplied` report field, an accepted-start count, and retiming feature flags to the episode and batch JSON reports; bump report schema from 4 to 5.
- Add eight deterministic SpeechOnset regression tests. The packaged self-test gate increases from 47 to 55.
- **Acceptance boundary:** source changes and static review do not establish a successful Mac build. Run the v0.2.14 ARM64 Publish and confirm 55/55 packaged tests before installing; then compare the same episode against v0.2.13. Runtime quality is not accepted by compilation alone.


## v0.2.13

- Fix subtitle language parsing so ordinary episode-title words after the episode key are not scanned as language tags. For example, the word `It` in `When It Rains` no longer triggers the ISO-639 Italian code `it` when the actual trailing subtitle suffix is `.en`.
- Parse language metadata from the contiguous filename suffix only. Short language codes require an explicit dot, underscore, or hyphen boundary; the full word `English` remains accepted when separated by spaces. Preserve regional tags and Forced/SDH suffixes.
- Add a regression test using the exact 30 Rock S05E02 filename, plus an untagged variant proving that `It` is not misclassified. The packaged self-test gate increases from 46 to 47.
- Isolate build cache/workspace/install paths as v0.2.13 and reuse the v0.2.12 Subtitle Edit source cache when available. Mac ARM64 Publish and 47/47 packaged self-tests are required before release acceptance.

## v0.2.12

- Print an end-of-batch summary: successful episodes (split into clean and completed-with-review), failed episodes, skipped existing outputs, preflight-blocked episodes, not-selected episodes, cancelled episodes, and pending episodes.
- Include cue-level totals for loaded subtitle lines, changed timing lines, review lines, and aligner-failed lines. Explicitly distinguish cue-level failures from episode-level failures.
- Print the same partial summary when cancellation interrupts a batch.
- Add a batch-status counting regression test; the packaged self-test gate increases from 45 to 46.
- Upgrade to an isolated v0.2.12 cache/workspace/install directory; reuse the accepted v0.2.11 Subtitle Edit source cache. Project-root launcher now hands off to the installed v0.2.12 app.

## v0.2.11

- Allow the repository/project-root `run.command` to detect the installed `~/Applications/SubtitleSyncCenter-v0.2.11/` package and hand off to its launcher. The installed app's own launcher still runs its adjacent executable directly; no rebuild is required to use this updated source-tree entry point.
- Fix all diagnostic accesses to Subtitle Edit 5.4.0 `SpeechToTextCheck.HeardWord` timestamps, using `StartSeconds` and `EndSeconds` instead of nonexistent `Start` and `End` members.
- Isolate the corrected build workspace and installation directory as v0.2.11; reuse the verified v0.2.10 Subtitle Edit source cache when available.
- Retain the 45 self-test gate. Mac ARM64 Publish and 45/45 self-tests must pass before this release is accepted.


## v0.2.10

- Replace the unconditional final 100 ms advance with an explicit launcher choice after the normal alignment settings. The safe default is disabled (0 ms); the user may opt into a 100 ms global advance when playback demonstrates a consistent late offset.
- Change the CLI default for `--advance-ms` from 100 to 0. Explicit `--advance-ms 100` remains supported.
- When the optional advance is disabled, skip the extra post-advance frame snap so the final stage preserves the timestamps produced by the ordinary alignment/settlement/frame-snap pipeline.
- Add a regression test ensuring a disabled final advance does not change already-aligned timestamps. The packaged self-test gate increases from 44 to 45.
- Keep the final advance recorded in each JSON report so the chosen mode remains auditable.


## v0.2.9

- Add a conservative app-layer evidence gate: a normal Canary move is held at the Subtitle Edit fallback when the upstream speech match is below 0.35, the split/merge-aware transcript check is also below 0.35, the nearest Parakeet word is more than 5 seconds away, and the local Canary move is at least 500 ms. The cue is explicitly flagged for human review; this does not change Subtitle Edit's upstream status thresholds.
- Add split/merge-aware report-side token matching for exact one-to-three token concatenations (for example, `Kickpuncher` / `Kick puncher`). It improves evidence interpretation without changing displayed subtitle text or injecting synthetic words into the upstream aligner.
- Preserve RoughSync measurements when they do not cross the MaxShift apply threshold. Reports now distinguish unavailable measurements, measured-but-not-applied offsets, and offsets actually applied.
- Add per-cue RoughSync baseline deltas, Canary-local deltas, final deltas, nearest Parakeet-word distance, and split/merge-aware speech-match ratio.
- Add conservative short-alignment candidate flags for suspicious duration collapses (proposed duration at most 480 ms and at most 55% of a baseline cue at least 800 ms long). These are review-only; the app does not force-expand cue durations.
- Bump JSON report schema to 4 and expand the offline review table with the new evidence columns. Keep the 100 ms final advance, saved MaxShift, and 24 ms minimum-gap defaults unchanged.
- Add four regression tests. A complete Mac ARM64 build and 44/44 packaged self-tests are required before accepting the release.


## v0.2.8

- Fix the v0.2.7 installer path collision. The workspace verification loop previously reused `OUTPUT_DIR` as its loop variable; after the final UI-project iteration, the variable pointed to `src/ui/bin`, so the staged application was installed inside the temporary build workspace instead of Applications.
- Rename the loop variable to `CHECK_DIR` and use a dedicated `APP_INSTALL_DIR` for the application destination.
- Add a pre-install safety guard that checks the exact expected path `~/Applications/SubtitleSyncCenter-v0.2.8/` and refuses to move the application anywhere inside the build workspace.
- Preserve v0.2.7's successful ARM64 compile and 40/40 self-test gate, headless Avalonia XAML exclusion, isolated MSBuild directories, and source-cache reuse. Add v0.2.7 to the cache fallback chain.
- Mac ARM64 Publish, 40/40 self-tests, and correct installation-path confirmation remain required for v0.2.8 acceptance.

## v0.2.7

- The v0.2.6 real Mac build still failed with Avalonia `AVLN2000` after replacing the workspace Styles.axaml contents. Stop modifying the file payload; exclude the desktop-only XAML item from Avalonia compilation instead.
- Create a workspace-local copy of upstream `src/ui/UI.csproj` and add `<AvaloniaXaml Remove="Styles.axaml" />`. The headless CLI references Subtitle Edit's timing classes but never invokes the desktop app's `ConfigureApplication()`, which is the only upstream code path that loads this app-level style override.
- Keep upstream `UI.csproj`, `Styles.axaml`, the source cache, and all alignment/timing source files unchanged. Preserve the isolated `obj/` / `bin/` build outputs.
- Reuse source caches from v0.2.6, v0.2.5, v0.2.4, v0.2.3, or v0.2.1; install separately to `~/Applications/SubtitleSyncCenter-v0.2.7/`.
- Mac ARM64 Publish and all 40 packaged self-tests remain unverified until the new build is run on the Mac.

## v0.2.6

- The Mac ARM64 build still failed with `AVLN2000` after the workspace copy was replaced with a minimal valid Avalonia `Styles` resource. This content-substitution approach is superseded by v0.2.7's project-level XAML item exclusion.
- Rationale: v0.2.5's real Mac build still failed with AVLN2000 after BOM normalization. Upstream loads `Styles.axaml` only when the desktop Avalonia application starts; this console CLI does not start that application and does not use its app-level visual styles.
- Preserve the original Subtitle Edit timing/alignment source, isolated `obj/` / `bin/` outputs, and all 40 self-tests as the pre-install gate.
- Corrected the program's internal version string to 0.2.6. The real Mac ARM64 run rejected this build; 40/40 tests were not reached.

## v0.2.5

- Normalize the UTF-8 BOM from Subtitle Edit v5.4.0 `src/ui/Styles.axaml` in a workspace-local copy before Avalonia compilation; validate UTF-8 and the `<Styles>` root, and leave the reusable source-cache file unchanged.
- Reuse the existing source cache from v0.2.4, v0.2.3, or v0.2.1 while retaining v0.2.4's real src-directory and local obj/bin isolation.
- Mac ARM64 Publish and 40/40 packaged self-tests remain required for acceptance.



## v0.2.4

- Rebuilt the upstream Subtitle Edit `src/` overlay as real workspace directories with individual source/resource file symlinks, excluding all cached `bin/` and `obj/` folders.
- Added pre-publish guards that verify `LibSE`, `LibUiLogic`, and `UI` each have local, non-symlink project, `obj/`, and `bin/` paths. This targets the v0.2.3 `LibUiLogic` CS0006 missing `LibSE` reference assembly failure.
- Reuses a previously downloaded v5.4.0 source tree from the v0.2.3 or v0.2.1 cache without cleaning or writing into that cache; v0.2.4 cache, workspace, staging, and app paths are version-isolated.
- Mac ARM64 Publish and 40/40 packaged self-tests remain required for acceptance; this source patch has not yet been executed on the user's Mac.


## v0.2.3

- Fixed the `ParsedSubtitleCandidate` constructor call argument order that caused CS1503 errors in v0.2.2.
- Strengthened candidate parsing tests for English, Forced, and SDH metadata field positions.
- Isolated the companion project build workspace from the existing v0.2.1 source-cache tool folder. The upstream Subtitle Edit 5.4.0 source remains reusable without overwriting the earlier companion project.
- 40 self-tests remain the build gate; Mac compile and execution are still required.


## v0.2.2

- Replaced full video-basename subtitle matching with the ordinary `SxxEyy` one-to-one episode index used by FRAME Cinema MKV Batch's folder-pairing workflow.
- Canonicalizes season/episode numbers and rejects missing, repeated, malformed or ambiguous episode identifiers.
- Searches subtitle files recursively in the selected media folder; when no English match is found, launcher offers a separate subtitle-root picker. Added `--subtitle-root` for CLI use.
- Keeps English/non-English suffix validation, forced/SDH handling and conservative duplicate blocking after the episode-key match.
- Added ten regression self-tests for episode-key extraction/normalization, different basenames, separators, other-language candidates, duplicate subtitles, unique untagged subtitles and safe separate-root retry prompting.


## v0.2.1

- Fixed a critical timeline issue: detect audio/video stream start-time differences and preserve them in the extracted WAV by padding delayed audio or trimming audio that begins before the video timeline.
- Include the detected offset in reports and Parakeet cache keys; invalidate older transcript cache entries.
- Register legacy code-page encodings and load Subtitle Edit settings before using its subtitle format APIs. Inherit the GUI's saved max-shift, minimum gap, display-duration, CPS, Adjust Start/End and frame-mode preferences unless a CLI override is supplied. Reuse the upstream frame-snapping method when the GUI is in frame mode. Refuse to process while the GUI's unsupported Isolate Speech stage is enabled; reject implausibly large A/V offsets during preflight and keep child-process pipes draining if log writes fail.
- Reconcile the cue gaps again after the final global advance so clamping at time zero cannot create a new overlap; in frame mode, snap again after the advance so the saved file remains frame-aligned. Added tests for these cases, for calculating A/V start offsets and for tolerant FFprobe start-time parsing.
- Count changed cues after timing settlement and record the interrupted episode as `cancelled` in the batch checkpoint.
- Added audio-offset, extreme-offset, and frame-snapping self-tests and unique backup folder names. Bumped JSON report schema to 3 to record the inherited alignment switches; made temporary subtitle writes clean up on failure.

## v0.2.0

- Added preflight scan, conservative English subtitle/audio pairing, and sequential full-batch mode.
- Added Parakeet transcript cache with model/input fingerprinting, atomic writes, resumable batch checkpoints, and safe output backups.
- Added per-cue JSON diagnostics plus an offline HTML review page with filters and search.
- Added audio language safeguards, natural ordering, subtitle encoding detection through Subtitle Edit core, and 20 local self-tests.
- Reused the official Subtitle Edit v5.4.0 timing pipeline without reimplementing its alignment algorithms.
