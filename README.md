# Subtitle Sync Center v0.2.15

**English-only macOS Apple Silicon batch subtitle alignment for video containers and standalone MP3 audio sources** powered by the actual timing classes used by Subtitle Edit 5.5.0.

## v0.2.15 MP3 audio-only timeline synchronization

- Scan standalone `.mp3` files alongside the existing video formats. Pair each source with its external English SRT/ASS/SSA sidecar using the same unique `SxxEyy` episode-key rules; full basenames may differ.
- Treat the decoded MP3 audio timeline as the source timeline, with `00:00.000` as time zero. No video-start offset, silence padding, or video-relative trim is applied to an audio-only source.
- Reuse the existing 16 kHz mono extraction and Parakeet → RoughSync → Canary CTC → SubtitleRetimer pipeline. Original MP3 and subtitle sources remain read-only.
- Block an episode when multiple source files share its episode key, including a video plus an MP3, rather than guessing which timeline to use.
- Record `media`, `mediaType`, `mediaFingerprint`, and `audioOffsetFromMediaTimelineMilliseconds` in the episode report; batch and episode JSON report schema is version 6. The Parakeet cache key now includes source type and the zero-based media timeline semantics.
- Add four deterministic MP3 regression tests. The packaged self-test gate increases from 55 to 59 tests.
- Use isolated v0.2.15 build cache/workspace and `~/Applications/SubtitleSyncCenter-v0.2.15/`; v0.2.14 remains available for rollback.
- **Acceptance boundary:** source code and FFmpeg decode smoke checks are not a Mac release acceptance. Run the native ARM64 build, 59/59 packaged tests, one real MP3/SRT synchronization, and a video regression before considering v0.2.15 accepted.




## v0.2.14 Subtitle Edit 5.5.0 audio-boundary refinement

- Pin the upstream build to Subtitle Edit v5.5.0 in a completely separate source cache, build workspace, archive, staging directory, and installation folder. The v0.2.13 / Subtitle Edit 5.4.0 source cache and installed application are not reused, overwritten, or removed.
- Enable the upstream `SpeechOnset` audio-level boundary refinement in `SubtitleRetimer`. It uses 10 ms audio frames to refine the start toward the sustained sound onset, can move an early start forward from quiet, recovers quiet consonant lead-ins, and uses voicing to avoid extending an end across silence.
- Record whether the start refinement passed Subtitle Sync Center's existing evidence-acceptance gate for each cue, and include the count and configuration in the episode JSON and batch report (schema version 5).
- Preserve Parakeet → RoughSync → Canary CTC, the app-layer weak-speech evidence hold, fallback behavior, split/merge matching, short-alignment review flags, frame snapping, audio/video offset compensation, and the existing 0 ms default final advance.
- Keep clip-based Parakeet start refinement and VAD speech-restart confirmation disabled. The v0.2.14 call does not pass a `SpeechStartRefiner.Context` or VAD restart list, so it adds no repeated ASR subprocesses.
- Add eight deterministic regression self-tests for late/early starts, quiet consonants, clicks, short stop-consonant dips, voice-end pauses, the previous-speech guard, and continuous running speech. The packaged self-test gate is now 55 tests.
- A complete Mac ARM64 Publish and 55/55 packaged self-tests are required before accepting or installing v0.2.14. A same-episode v0.2.13/v0.2.14 A/B remains a separate quality-acceptance step.


## v0.2.13 Filename language-suffix parsing fix

- Parse subtitle language metadata only from a contiguous trailing filename suffix instead of scanning every word after the episode key.
- Prevent ordinary episode-title words such as "It" in "When It Rains" from being mistaken for ISO-639 language tags.
- Preserve explicit `.en`, `.eng`, `.zh-Hant`, `_en-US`, `-English-SDH`, forced, and SDH suffix handling; short language codes require an explicit dot/underscore/hyphen boundary.
- Add an exact regression case for `30 Rock (2005) - S05E02 - When It Rains, It Pours (1080p BluRay x265 Silence).en.srt` and verify that removing `.en` leaves the title word `It` unclassified rather than falsely Italian.
- Increase the packaged self-test gate from 46 to 47; a fresh Mac ARM64 Publish and 47/47 tests are required before accepting the release.

## v0.2.12 End-of-batch result summary

- Print a final episode summary with successful episodes, completed-but-needing-review episodes, failed episodes, skipped existing outputs, preflight-blocked episodes, episodes excluded by the batch limit, cancellations, and pending episodes.
- Separate episode-level failures from cue-level alignment failures. Also show total subtitle cues, changed cues, review cues, and failed alignment cues.
- Show the same partial summary if the user cancels during a batch, preserving the distinction between cancelled and not-yet-started episodes.
- Add a regression test for the summary status classification. The packaged self-test gate is now 46 tests.


## v0.2.11 HeardWord API compatibility fix

- Correct the diagnostic code to use Subtitle Edit 5.4.0's actual `SpeechToTextCheck.HeardWord` properties: `Word`, `StartSeconds`, and `EndSeconds`. The previous `Start` / `End` references prevented the standalone project from compiling.
- This is a compile-compatibility correction; it does not change the alignment algorithm, speech-evidence thresholds, or v0.2.10's default-off final 100 ms advance.
- **Mac acceptance:** v0.2.11 was published on the user's Apple Silicon Mac and passed all 45/45 packaged self-tests before installation. Runtime launch and a fresh real-episode A/B check remain separate acceptance steps.


This is a companion utility, not a replacement implementation of Subtitle Edit's alignment algorithms. It reuses the upstream `RoughSync`, `SubtitleRetimer`, and `SpeechToTextCheck` pipeline and adds folder scanning, conservative media matching, batch orchestration, transcript caching, checkpoint-style reruns, logging, quality flags, and protected output handling.

## Retained improvements from v0.2.1

- **Correct media timeline:** detects the selected audio stream start relative to the primary video stream. A delayed audio stream is padded with silence; an earlier audio stream is trimmed to video time zero. This prevents a silent whole-file offset when the container has non-zero audio/video start-time differences. Missing start-time metadata is surfaced as a warning instead of silently assumed.
- **Encoding/bootstrap parity:** explicitly registers legacy code pages and loads Subtitle Edit user settings before using its subtitle format classes. Unless explicitly overridden on the command line, timing values and the Adjust Start/End switches now inherit the saved Subtitle Edit GUI preferences rather than using separate hard-coded defaults. On macOS these are read from `~/Library/Application Support/Subtitle Edit/Settings.json`; this utility loads them for the run and does not save or modify that file.
- **More accurate reports:** changed-cue counts are calculated after the upstream spacing settlement, and interrupted episodes receive a `cancelled` checkpoint status.
- **Cache safety:** bumped the transcript cache schema and included the relative audio/video start offset in the cache key.

## v0.2.10 Optional final global advance

- The launcher now asks whether to apply a final 100 ms global advance after AI alignment. The safe default is **off (0 ms)**; choose the 100 ms option only when playback confirms a consistent late offset.
- The CLI default is also 0 ms. Explicit `--advance-ms 100` retains the optional 100 ms behavior; `--advance-ms 0` disables it.
- When disabled, the optional final stage does not apply a second frame snap. The ordinary upstream frame-mode snap and cue-spacing settlement still run as before.
- Add a regression test proving disabled final advance preserves the aligned cue timestamps. The packaged self-test gate is now 45 tests.

## v0.2.9 Speech-evidence guard and cue-level diagnostics

- A normal Canary move is held at Subtitle Edit's fallback when multiple weak-evidence signals agree: upstream speech match below 0.35, split/merge-aware token match below 0.35, nearest Parakeet word more than 5 seconds away, and local Canary movement at least 500 ms. The cue remains in the output at its conservative fallback position and is explicitly marked for review.
- The independent token matcher accepts exact one-to-three token splits/merges such as `Kickpuncher` versus `Kick puncher`. It is report-side evidence only: original subtitle text and the upstream aligner inputs are unchanged.
- RoughSync measurements are retained even when the measured offset is below the MaxShift application threshold. Reports distinguish unavailable, measured-but-not-applied, and applied decisions.
- Per-cue reports now separate RoughSync baseline movement, Canary-local movement, final applied movement, transcript distance, and split/merge-aware match ratio.
- Suspicious short alignment candidates are identified for review instead of being silently duration-expanded. JSON report schema is now 4; the offline review page includes the additional evidence columns.
- The existing final 100 ms advance, saved MaxShift setting, minimum gap, and Subtitle Edit upstream alignment classes are unchanged. Four new regressions bring the packaged self-test gate to 44 tests.

## v0.2.8 Fix application install-path variable collision

- The v0.2.7 Mac build successfully compiled the ARM64 UI and companion executable and passed all 40 packaged self-tests. However, the install phase reported `src/ui/bin` as the application folder instead of `~/Applications/SubtitleSyncCenter-v0.2.9/`.
- Root cause: the workspace-isolation loop reused the global `OUTPUT_DIR` variable as its loop variable. The final iteration left it pointing to the UI project's `bin/` directory, so the installer moved the staged application into the build workspace and moved the previous UI output folder to a backup.
- v0.2.8 uses a dedicated `CHECK_DIR` loop variable and a separate `APP_INSTALL_DIR`. Immediately before installation it verifies the exact expected Applications path and refuses any destination inside the temporary build workspace.
- The v0.2.7 ARM64 compile and 40/40 self-test results remain valid. v0.2.8 retains the proven headless Avalonia XAML exclusion and source-cache fallback chain, now including v0.2.7.
- **Validation boundary:** the corrected installation path still requires a complete Mac build run. The expected final path is `~/Applications/SubtitleSyncCenter-v0.2.9/`.

## v0.2.7 Exclude unused desktop Styles.axaml from XAML compilation

- The actual v0.2.6 Mac build still failed with Avalonia `AVLN2000` even after the workspace copy was replaced with a valid empty `<Styles />` document. This confirms that changing the file contents is not a reliable fix for this headless build.
- The upstream desktop application's `ConfigureApplication()` loads `Styles.axaml` as an app-level visual override. Subtitle Sync Center does not launch that desktop application; it references the UI assembly only for subtitle timing/alignment classes.
- v0.2.7 now makes a workspace-local copy of `src/ui/UI.csproj` and adds `<AvaloniaXaml Remove="Styles.axaml" />`. This prevents Avalonia's XAML compiler from processing the unused desktop-only file at all.
- The original `Styles.axaml`, upstream `UI.csproj`, source cache and all other timing/alignment code remain unchanged. The workspace project file is materialized locally; the existing per-project `obj/` and `bin/` isolation is retained.
- **Validation result:** on the Mac, v0.2.7 successfully built `LibSE`, `LibUiLogic`, UI ARM64, and the packaged executable. All 40 self-tests passed. The v0.2.7 installer then exposed a separate install-path variable collision, corrected in v0.2.8.

## v0.2.6 Headless Avalonia styles isolation

- The v0.2.5 Mac ARM64 run confirmed that `LibSE` and `LibUiLogic` build successfully, but the UI build still fails with `AVLN2000` at `src/ui/Styles.axaml` after the BOM-only normalization. The BOM hypothesis was therefore not accepted as the root-cause fix.
- Upstream `src/ui/Program.cs` loads `Styles.axaml` as an app-level visual style override only when the Subtitle Edit Avalonia desktop application starts. Subtitle Sync Center is a console CLI: its entry point loads settings and runs the timing pipeline, but does not initialize the upstream desktop application.
- The v0.2.6 Mac build still failed with `AVLN2000` after replacing only the workspace copy with a minimal empty `Styles` resource. This workaround is superseded by v0.2.7, which excludes the unused XAML item instead of altering its contents.
- Corrects the executable's internal version constant to v0.2.6. Retains isolated `obj/` / `bin/` outputs and the 40-test pre-install gate.
- **Validation boundary:** this is a targeted headless-build workaround, not yet accepted. A real Mac ARM64 Publish and all 40 packaged self-tests must pass before installation.

## v0.2.5 Avalonia Styles.axaml UTF-8 BOM normalization

- v0.2.4 successfully built `LibSE` and `LibUiLogic`; the next UI build failed with Avalonia `AVLN2000` on `src/ui/Styles.axaml`, reporting invalid root-level data at line 1, position 1.
- The pinned Subtitle Edit v5.4.0 source has one `.axaml` file, `src/ui/Styles.axaml`, and its first three bytes are the UTF-8 BOM (`EF BB BF`). The source otherwise begins with the expected `<Styles>` root element.
- v0.2.5 attempted to strip that BOM from a workspace-local copy, but the user's real Mac build still reported the same `AVLN2000`; this disproved the BOM-only fix. The version is retained here as history, not as an accepted build.
- v0.2.5 reuses previously downloaded source from v0.2.4, v0.2.3, or v0.2.1, in that order. The v0.2.4 physical src-directory and local obj/bin isolation is retained.
- **Validation boundary:** v0.2.5 failed on the user's Mac at the same Avalonia XAML error and was not accepted. No packaged self-tests ran.

## v0.2.4 build workspace isolation fix

- Addresses the v0.2.3 Mac Publish failure where `LibSE` reported a successful build but `LibUiLogic` could not find `src/libse/obj/Release/net10.0/ref/libse.dll` (CS0006).
- The previous overlay symlinked the entire upstream `src` directory, so MSBuild intermediates and reference assemblies were still shared with the older source cache. v0.2.4 creates a real local directory tree for `src`, symlinks individual upstream source/resource files, and excludes all existing `bin/` and `obj/` trees.
- The build explicitly creates and verifies local, non-symlink `obj/` and `bin/` directories for `LibSE`, `LibUiLogic`, and `UI`. All reference assemblies and intermediate outputs are therefore generated and consumed inside the same v0.2.4 workspace.
- The upstream Subtitle Edit source cache is read-only from this build's perspective. The script can reuse the v0.2.3 source cache or the original v0.2.1 cache, without cleaning or modifying either one.
- v0.2.4 uses separate cache, workspace, staging, and installation directories. It installs beside earlier versions at `~/Applications/SubtitleSyncCenter-v0.2.4/`.
- **Validation boundary:** this source patch has passed shell/static workspace checks in the development environment, but the macOS ARM64 Publish and all 40 packaged tests must still pass on the user's Mac before v0.2.4 is accepted or installed.

## v0.2.3 build hotfix

- Fixed a compile-time positional-record argument-order bug in subtitle candidate parsing. The constructor now receives `LanguageTag` before the `IsForced` and `IsSdh` flags, matching the declared record signature.
- Strengthened the existing parser regression checks to verify language, non-English, Forced, and SDH fields land in the intended record properties.
- The initial v0.2.3 overlay isolated the companion project but symlinked the entire upstream `src` tree, leaving LibSE/LibUiLogic intermediates in the shared source cache. This incomplete isolation is superseded by the v0.2.4 physical src-directory overlay.
- This environment has no .NET SDK and cannot execute the macOS ARM64 publish; the Mac build must confirm all 40 packaged tests before installation.

## What changed in v0.2.2

- **Batch-first launcher:** scan and preview the matches before processing; choose all matched episodes or the first episode. Episodes run sequentially to keep model memory use predictable.
- **Episode-key subtitle pairing:** ports the general (non-special-mode) matching logic from FRAME Cinema MKV Batch. Videos and external subtitles are independently indexed by exactly one `SxxEyy` key, normalized numerically (`S1E5` → `S01E05`), then paired one-to-one. Their full basenames no longer need to be equal, so `Community.S01E15.1080p.BluRay.x265-GROUP.mp4` can match `Community.S01E15.en.srt` or `S01E15.English.srt`.
- **Separate subtitle folder support:** scans subtitle files recursively in the selected video root by default. If the scan has no processable English match but has episode-keyed videos eligible for retry, the launcher offers a second folder picker and reruns the plan against that folder as the subtitle source. The CLI also accepts `--subtitle-root` to use a dedicated subtitle root instead of the video root.
- **Conservative duplicate handling:** an episode key must be unique on the video side and have one preferred English subtitle candidate. Duplicate video releases or duplicate standard English subtitles with the same key are blocked, never picked by filesystem order. Explicit non-English candidates are not substituted for English; forced/SDH preference and untagged-language warnings remain.
- **Episode/language suffix parsing:** recognizes language labels only in the contiguous trailing metadata suffix, not arbitrary title/release words after the episode key. Short language codes require explicit dot/underscore/hyphen boundaries; the full word `English` is also accepted after spaces. Files without exactly one valid `SxxEyy` key are reported as unpaired. Embedded subtitle streams remain out of scope.

## Existing batch features retained from v0.2.0
- **Audio-track preflight:** prefers an explicitly English-tagged audio stream, including regional English tags, and avoids tracks titled as commentary/audio description when a main English track exists. Multiple English main tracks require review. A single untagged or undetermined-language track is allowed only with a warning; explicit non-English tags are blocked regardless of which language code ffprobe reports. Ambiguous unknown multi-track videos are blocked rather than guessed. An explicit `--audio-stream-index` override is available. The launcher asks for confirmation when language warnings exist.
- **Resume-friendly transcript cache:** Parakeet's word-level SRT transcript is cached under `_SubtitleSync/.cache/parakeet`. A rerun can reuse it after a failure or settings change; unreadable/incomplete cache entries are discarded and regenerated. Extracted WAV audio and original media are never retained in the cache.
- **Safe overwrite:** existing generated outputs are skipped by default. `--overwrite` makes timestamped backups before replacing generated output/report files. Original source subtitles and videos are never modified.
- **Review-oriented reports:** per-episode JSON records proposed and applied cue times, speech match ratios, reading speed, alignment statuses, quality flags, model/cache information, audio selection, and elapsed times. A self-contained offline HTML review page lets you filter flagged cues, search subtitle text/reasons, and compare original, proposed, and applied timestamps. Out-of-order source cues are blocked before alignment because the upstream retimer requires chronological input. Human-review cues are flagged rather than silently forced into place.
- **Live progress and logs:** Parakeet output and Canary batch progress are streamed to the terminal and saved under `_SubtitleSync/Logs/`. The batch report is written before model work and refreshed after each episode, so it remains a useful checkpoint if a run is canceled.
- **Build gate:** the Mac build script runs all 55 packaged self-tests before installing v0.2.13; each version uses its own cache, workspace, and installation directory.

## Alignment pipeline

1. For video containers, FFprobe compares the selected audio stream start time with the primary video stream; FFmpeg pads or trims the extracted audio so time zero matches the first video frame. For standalone MP3 sources, the decoded audio itself defines the timeline from 00:00.000, with no video-offset compensation.
2. CrispASR Parakeet produces word-level English timestamps.
3. Subtitle Edit `RoughSync.Measure/Apply` detects large offset, drift, and edit-version jumps from text anchors.
4. Subtitle Edit `SubtitleRetimer.RetimeAsync(..., heardWords)` invokes Canary CTC in the upstream small-window strategy.
5. Subtitle Edit `SpeechToTextCheck` evidence is used by the original upstream status logic.
6. The GUI's conservative default is preserved: confirmed moves are applied; `LargeMoveUnconfirmed` and `DisputedBySpeech` remain at their fallback positions and are flagged for review.
7. The v0.2.9 app-level evidence gate additionally holds only a confirmed Canary move when upstream speech match and the independent split/merge-aware match are both below 0.35, the nearest Parakeet word is more than 5 seconds away, and the Canary-local movement is at least 500 ms. The held cue stays at its Subtitle Edit fallback and is flagged for human review. Exact one-to-three token split/merge checks (such as `Kickpuncher` / `Kick puncher`) improve diagnostics without changing subtitle text or the upstream aligner input.
8. Suspicious short alignment candidates are flagged for review; no automatic duration expansion is applied. The report separates RoughSync baseline movement, Canary-local movement, and final movement. RoughSync measurements below the application threshold are retained and clearly marked as not applied.
9. Subtitle Edit `SubtitleRetimer.Settle` preserves cue spacing. When Subtitle Edit is in frame mode, the upstream `SubtitleRetimer.SnapToFrames` is also applied at the saved frame rate. The launcher then offers an optional final global advance of 100 ms; it is disabled by default. Only when a non-zero advance is selected does the app re-check spacing after the global move and re-snap in frame mode; at frame rates where 100 ms is not a whole number of frames, the effective advance is rounded to the nearest frame so the final file remains frame-aligned.
10. The app writes a new subtitle and detailed JSON report.

The upstream retimer's default small-window strategy is kept. Parakeet speech-to-text evidence is intentionally always enabled because it is the source for whole-file drift analysis and cue validation. The saved GUI `Isolate Speech` option is checked; processing refuses to start while that option is enabled, rather than silently omitting an active GUI stage. The app does not launch concurrent episode jobs, because that could multiply model memory use and destabilize a Mac with limited RAM.

## Subtitle matching rules

The matching key follows the ordinary folder-pairing workflow in `KimKingv2/Mac-mp4-mkv-subtitle_batch`:

1. Extract exactly one `SxxEyy` identifier from each video and subtitle filename. Case and numeric width are normalized, so `S1E5` and `S01E05` are the same key.
2. Build separate episode indexes and require exactly one video for that key. If two video files share a key, both are blocked as ambiguous.
3. Find subtitle files with the same episode key, then apply this application's English-language suffix rules. Prefer exactly one standard English subtitle over Forced/SDH candidates; otherwise accept a single Forced/SDH candidate with a warning. A single untagged subtitle can be selected only with an explicit language-not-verified warning.
4. If multiple equally preferred English files share an episode key, the episode is blocked. The tool never chooses by folder order or natural sorting.
5. By default subtitles are scanned recursively in the video root. A separately selected launcher folder or `--subtitle-root` replaces that subtitle search root, matching the compression tool's separate video-root/subtitle-root workflow. Files without exactly one valid episode key are not paired.

## Requirements

- macOS on Apple Silicon, running Terminal natively as `arm64`.
- .NET 10 SDK for the first build. The script can install it into `~/.dotnet` without administrator privileges.
- FFmpeg and ffprobe on PATH. Homebrew install: `brew install ffmpeg`.
- CrispASR executable compatible with the Subtitle Edit 5.4.0 GUI workflow.
- Parakeet v3 GGUF model, normally `parakeet-tdt-0.6b-v3-q4_k.gguf`.
- Canary CTC aligner GGUF model, normally `canary-ctc-aligner-q8_0.gguf`.
- Optional Silero VAD model.

The v0.1 Canary model download alone is not enough: Parakeet is the independent speech-to-text source used by the GUI's check stage. The first run may ask you to locate the Parakeet file.

## Build and launch

When using the GitHub project folder directly, you can double-click its top-level `run.command`: if v0.2.13 is already installed, it automatically hands off to `~/Applications/SubtitleSyncCenter-v0.2.13/run.command`. If the installed app is missing, run the project's `build.command` first.

1. Unzip this package.
2. Double-click `build.command`.
3. Accept the per-user .NET 10 SDK installation if needed.
4. The script reuses a verified Subtitle Edit v5.4.0 source tree from the v0.2.12, v0.2.11, v0.2.10, v0.2.9, v0.2.8, v0.2.7, v0.2.6, v0.2.5, v0.2.4, v0.2.3, or v0.2.1 cache when present (otherwise it downloads the pinned source), publishes a self-contained `osx-arm64` build, runs all 47 `--self-test` cases, and installs it to `~/Applications/SubtitleSyncCenter-v0.2.13/`.
5. Double-click the generated `run.command` in that folder. v0.2.13 installs beside earlier versions at `~/Applications/SubtitleSyncCenter-v0.2.13/`; it does not overwrite them.
6. Choose the media folder. Review the match and audio-track preview.
7. Choose all matched episodes or a single episode; then choose how existing generated files and transcript cache should be handled.
8. Select CrispASR, Parakeet and Canary files when they are not auto-detected.

The first test should still be one episode. After checking that the selected audio track is the English track and comparing the result against Subtitle Edit GUI on the same episode, process the full season.

## CLI

Plan only (no model paths required):

```bash
SubtitleSyncCenter --plan-only --root "/path/to/video-season" --subtitle-root "/path/to/English-subtitles"
```

Process all matched episodes:

```bash
SubtitleSyncCenter \
  --root "/path/to/video-season" \
  --subtitle-root "/path/to/English-subtitles" \
  --crispasr "/path/to/crispasr" \
  --parakeet-model "/path/to/parakeet-tdt-0.6b-v3-q4_k.gguf" \
  --aligner-model "/path/to/canary-ctc-aligner-q8_0.gguf" \
  --max-episodes 0
```

Useful options:

- `--max-episodes 1` limits the run to the first matched episode.
- `--audio-stream-index 2` explicitly selects an ffprobe stream index for every episode in the run.
- `--overwrite` backs up existing generated output/report files before replacement.
- `--no-cache` disables Parakeet transcript reuse.
- `--advance-ms 100` optionally advances the final subtitle by 100 ms. The default is `0` (disabled); the graphical launcher asks before enabling the 100 ms shift.
- `--max-shift`, `--min-gap-ms`, `--min-duration-ms`, `--max-duration-ms`, `--optimal-cps`, and `--maximum-cps` are optional overrides. When omitted, the tool uses the corresponding saved Subtitle Edit preferences, including the GUI's Adjust Start/End switches.
- `--self-test` runs pairing, audio-selection, audio-timeline-filter, and natural-sort self-tests without requiring models.

Open each `.review.html` file in a browser for a searchable review table. It works offline and does not upload subtitle text or media anywhere. Use Subtitle Edit for playback and any final manual corrections.

A normal rerun is a safe resume: already-generated output/report pairs are skipped and any Parakeet transcript cache is reused. An incomplete subtitle/JSON/HTML output set is also skipped with an explicit message unless `--overwrite` is chosen. The cache key includes file path, size, modification time, a SHA-256 sample of the first/last portions of the input/model files, selected audio stream, the detected audio/video start offset, language, executable fingerprint, and optional VAD fingerprint. This is a practical cache invalidation fingerprint, not a full cryptographic hash of multi-gigabyte media files.

## Output layout

```text
<season>/
  _SubtitleSync/
    batch-report.json            # updated before and after each episode
    .cache/
      parakeet/                 # word-level SRT cache only
    Logs/
      <episode>-<fingerprint>.log
    _backups/
      <UTC timestamp>-<unique suffix>/  # created only with --overwrite
    <season or disc folders>/
      <subtitle>.synced.srt
      <subtitle>.synced.report.json
      <subtitle>.synced.review.html
```

- Original videos and original subtitles are read-only.
- Temporary 16 kHz audio and per-window audio are deleted after each episode, including on handled cancellation/failure cleanup.
- Parakeet word transcripts are retained only when caching is enabled.
- Generated outputs are not silently replaced.

## Review flags

The report can mark cues for review because of upstream unconfirmed/disputed status, failed alignment, excessive shift, low speech-match ratio, high reading speed, newly introduced cue overlap, invalid timing, or timing beyond the audio duration. These are review hints, not a claim that every flagged cue is wrong or every unflagged cue is perfect.

## Supported inputs and boundaries

- Video: MKV, MP4, M4V, MOV, AVI, WebM, TS, M2TS.
- External text subtitles: SRT, ASS, SSA. Source text encoding is detected through Subtitle Edit's own `LanguageAutoDetect` / `FileUtil` path rather than forcing UTF-8.
- Spoken language and subtitle text: English only.
- Embedded MKV subtitle extraction, PGS/VobSub OCR, Chinese subtitle time mapping, bilingual splitting/merging, and a waveform-based manual review GUI are not included in v0.2.6.
- The app reuses Subtitle Edit's real timing core, including frame snapping when the saved GUI is in frame mode, but it is not the full Subtitle Edit GUI. It does not implement the waveform review, speech isolation, shot-change snapping, or manual drag-and-drop UI.

## Validation status

The 47 packaged self-tests cover conservative subtitle suffix parsing (including title words that collide with language codes), SxxEyy episode-key normalization and one-to-one pairing across different basenames, common subtitle folders, preference for standard English sidecars, ambiguous subtitle/audio matching, unknown language tags, regional English audio, explicit non-English audio tags, positive/negative audio/video offset calculation and FFprobe value parsing, positive/negative audio timeline correction, extreme-offset refusal, frame-mode snapping after global advance, global-advance overlap reconciliation, batch summary status classification, and natural ordering. The v0.2.11 build was successfully published on the user's Mac and passed 45/45 tests. v0.2.12 adds the final batch summary and requires a fresh Mac ARM64 Publish plus 46/46 tests. v0.2.13 adds the subtitle filename language-suffix parsing fix and requires a fresh Mac ARM64 Publish plus 47/47 tests; this review environment does not have the .NET SDK and cannot run that publish. A real one-episode A/B comparison with Subtitle Edit GUI is still required before treating the v0.2.13 release as accepted.

## Upstream and license

- Subtitle Edit v5.4.0: <https://github.com/SubtitleEdit/subtitleedit/tree/v5.4.0>
- Upstream project license: MIT. The build fetches the upstream source and its license file.
- This package does not include Subtitle Edit source, CrispASR binaries, or model weights.
