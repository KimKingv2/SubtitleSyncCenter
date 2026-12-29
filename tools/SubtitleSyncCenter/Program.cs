using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nikse.SubtitleEdit.Core.Common;
using Nikse.SubtitleEdit.Core.SubtitleFormats;
using Nikse.SubtitleEdit.Features.Files.ImportPlainText;
using Nikse.SubtitleEdit.Features.Tools.ImproveTimeCodes;

namespace SubtitleSyncCenter;

internal static class Program
{
    private const string Version = "0.2.15";
    private const string UpstreamVersion = "5.5.0";
    private const bool EnableSpeechOnsetAudioLevelRefinement = true;

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".m4v", ".mov", ".avi", ".webm", ".ts", ".m2ts" };
    private static readonly HashSet<string> MediaSourceExtensions = new(VideoExtensions, StringComparer.OrdinalIgnoreCase)
        { ".mp3" };
    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".srt", ".ass", ".ssa" };
    private static readonly HashSet<string> EnglishTags = new(StringComparer.OrdinalIgnoreCase)
        { "en", "eng", "english", "en-us", "en-gb", "en-ca", "en-au", "en-nz", "en-ie", "en-uk" };
    private static readonly HashSet<string> NonEnglishTags = new(StringComparer.OrdinalIgnoreCase)
        { "zh", "chi", "zho", "chs", "cht", "zh-hant", "zh-hans", "zh-cn", "zh-tw", "ja", "jpn", "de", "ger", "deu", "fr", "fre", "fra", "es", "spa", "ko", "kor", "it", "ita", "ru", "rus", "pt", "por" };
    private static readonly HashSet<string> UnknownLanguageTags = new(StringComparer.OrdinalIgnoreCase)
        { "und", "unknown", "undefined", "zxx", "xx" };
    private static readonly HashSet<string> DescriptiveSuffixes = new(StringComparer.OrdinalIgnoreCase)
        { "forced", "sdh", "cc", "hi" };

    // Ported from FRAME Cinema MKV Batch's standard episode-matching logic:
    // each media/subtitle filename must contain exactly one unambiguous SxxEyy key.
    private static readonly Regex EpisodePattern = new(
        @"(?i)(?<![A-Z0-9])S(?<season>\d{1,2})[ ._-]*E(?<episode>\d{1,3})(?![A-Z0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex EpisodeSuffixTokenPattern = new(
        @"(?i)[A-Z0-9]+(?:[-_][A-Z0-9]+)*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private sealed record Config(
        string Root,
        string? CrispAsr,
        string? ParakeetModel,
        string? AlignerModel,
        string? VadModel,
        string Language,
        double MaxShiftSeconds,
        int AdvanceMilliseconds,
        int MinGapMilliseconds,
        int MinDurationMilliseconds,
        int MaxDurationMilliseconds,
        double OptimalCharactersPerSecond,
        double MaximumCharactersPerSecond,
        bool AdjustStart,
        bool AdjustEnd,
        int MaxEpisodes,
        int? AudioStreamIndex,
        bool PlanOnly,
        bool NoCache,
        bool Overwrite,
        bool SelfTest)
    {
        public string? SubtitleRoot { get; init; }
    }

    private sealed record EpisodeFileIndex(Dictionary<string, List<string>> ByEpisode,
        List<string> Untagged);

    private sealed record BatchPlan(List<EpisodePlan> Episodes, EpisodeFileIndex SubtitleIndex);

    private sealed record SubtitleMatch(
        string? Path,
        string Reason,
        string? LanguageTag,
        bool IsForced,
        bool IsSdh);

    private sealed record AudioTrack(
        int Index,
        string? Language,
        string? Title,
        string? Codec,
        int? Channels,
        bool IsDefault,
        double? StartTimeSeconds = null);

    private sealed record MediaProbe(List<AudioTrack> AudioTracks, double? VideoStartTimeSeconds);

    private sealed record AudioDecision(
        AudioTrack? Track,
        string Method,
        string? Warning,
        string? Error);

    private sealed record EpisodePlan(
        string Media,
        string? Subtitle,
        string MatchReason,
        string? SubtitleLanguageTag,
        bool SubtitleForced,
        bool SubtitleSdh,
        AudioTrack? Audio,
        string AudioSelection,
        string? AudioWarning,
        string? BlockedReason)
    {
        public double? AudioOffsetSeconds { get; init; }
        public string MediaType => Program.GetMediaSourceType(Media);
        public bool CanProcess => Subtitle != null && Audio != null && BlockedReason == null;
    }

    private sealed record EpisodeReport(
        string Media,
        string? Subtitle,
        string? Output,
        string Status,
        string? Message,
        int SubtitleLines,
        int ChangedLines,
        int ReviewLines,
        int FailedLines,
        int? AudioStreamIndex,
        string? AudioStreamLanguage,
        string? AudioStreamTitle,
        string? AudioSelection,
        string? AudioWarning,
        int SpeechWords,
        int RoughSyncAnchorLines,
        double? FirstRoughOffsetMilliseconds,
        double? LastRoughOffsetMilliseconds,
        double? MaxRoughOffsetMilliseconds,
        int GlobalAdvanceMilliseconds,
        bool ParakeetCacheHit,
        double TranscriptionSeconds,
        double AlignmentSeconds,
        double TotalSeconds,
        string? ReportFile,
        string? ReviewHtmlFile,
        string? LogFile)
    {
        public double? AudioOffsetFromMediaTimelineMilliseconds { get; init; }
        public string MediaType => Program.GetMediaSourceType(Media);
        public bool? RoughSyncMeasured { get; init; }
        public bool? RoughSyncApplied { get; init; }
        public string? RoughSyncDecision { get; init; }
        public int? WeakSpeechEvidenceHeldLines { get; init; }
        public int? ShortAlignmentCandidates { get; init; }
        public int? SpeechOnsetStartAppliedLines { get; init; }
    }

    private sealed record EpisodeStatusCounts(
        int Completed,
        int CompletedWithReview,
        int Failed,
        int Skipped,
        int Blocked,
        int NotSelected,
        int Cancelled,
        int Pending)
    {
        public int Successful => Completed + CompletedWithReview;
    }

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
    private sealed record SpeechResult(List<SpeechToTextCheck.HeardWord> Words, bool CacheHit, double Seconds, string CacheKey);
    private sealed record CueQuality(string[] ReviewReasons, double? CharactersPerSecond, double StartSeconds, double EndSeconds)
    {
        public double? NormalizedSpeechMatchRatio { get; init; }
        public double? NearestSpeechDistanceSeconds { get; init; }
        public double? RoughSyncStartDeltaMilliseconds { get; init; }
        public double? RoughSyncEndDeltaMilliseconds { get; init; }
        public double? CanaryStartDeltaMilliseconds { get; init; }
        public double? CanaryEndDeltaMilliseconds { get; init; }
        public bool HeldForWeakSpeechEvidence { get; init; }
        public bool ShortAlignmentCandidate { get; init; }
        public bool SpeechOnsetStartApplied { get; init; }
    }

    private sealed class InlineProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }

    private static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            // Subtitle Edit's desktop entry point registers legacy code pages before any
            // subtitle-format or encoding detection work. A standalone CLI must do the same.
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

            if (args.Length == 0 || args.Contains("--help", StringComparer.OrdinalIgnoreCase) || args.Contains("-h"))
            {
                PrintHelp();
                return 0;
            }

            // Load the same persisted defaults the GUI uses before resolving any timing options.
            // This also bridges Se settings into LibSE for subtitle parsing and serialization.
            Nikse.SubtitleEdit.Logic.Config.Se.LoadSettings();

            var config = ParseConfig(args);
            if (config.SelfTest)
                return RunSelfTests();

            return await RunBatchAsync(config, cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("\nCancelled. Original media and subtitle files were not modified.");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("\nERROR: " + ex.Message);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine($"Subtitle Sync Center v{Version} | English edition | Subtitle Edit {UpstreamVersion} timing pipeline");
        Console.WriteLine();
        Console.WriteLine("Required for processing:");
        Console.WriteLine("  --root <folder>                 Folder containing video or MP3 audio sources (subtitles may be here too)");
        Console.WriteLine("  --subtitle-root <folder>        Optional separate folder containing external subtitles");
        Console.WriteLine("  Matching uses one unique SxxEyy episode key per media source and subtitle, not full filename equality.");
        Console.WriteLine("  --crispasr <path>               CrispASR executable");
        Console.WriteLine("  --parakeet-model <path>         Parakeet v3 GGUF speech-to-text model");
        Console.WriteLine("  --aligner-model <path>          Canary CTC aligner GGUF");
        Console.WriteLine();
        Console.WriteLine("Planning:");
        Console.WriteLine("  --plan-only                     Scan and show matches without processing");
        Console.WriteLine("  --max-episodes 0                Process all matched episodes (default: 0)");
        Console.WriteLine("  --max-episodes 1                Process only the first matched episode");
        Console.WriteLine("  --audio-stream-index <index>    Explicit ffprobe stream index override for every episode");
        Console.WriteLine();
        Console.WriteLine("Safety and recovery:");
        Console.WriteLine("  --overwrite                     Back up an existing generated output before replacing it");
        Console.WriteLine("  --no-cache                      Do not reuse or save Parakeet word-transcript cache");
        Console.WriteLine("  Existing outputs are skipped by default; rerunning is safe and acts as resume.");
        Console.WriteLine("  Parakeet word SRTs are cached; extracted audio and original media are not cached.");
        Console.WriteLine();
        Console.WriteLine("Timing options:");
        Console.WriteLine("  --language en                   English only (default: en)");
        Console.WriteLine("  --max-shift <seconds>           Per-line correction limit (default: Subtitle Edit setting)");
        Console.WriteLine("  --advance-ms 100                Optional final global advance of 100ms (default: 0 / disabled)");
        Console.WriteLine("  --min-gap-ms <ms>               Minimum gap (default: Subtitle Edit setting)");
        Console.WriteLine("  --min-duration-ms <ms>          Minimum display duration (default: Subtitle Edit setting)");
        Console.WriteLine("  --max-duration-ms <ms>          Maximum display duration (default: Subtitle Edit setting; 0 disables)");
        Console.WriteLine("  --optimal-cps <cps>              Comfortable reading speed (default: Subtitle Edit setting)");
        Console.WriteLine("  --maximum-cps <cps>              Maximum reading speed (default: Subtitle Edit setting)");
        Console.WriteLine("  Adjust Start/End and frame-mode snapping follow saved Subtitle Edit preferences. A non-zero final advance is rounded to a whole frame in frame mode when needed.");
        Console.WriteLine("  Processing stops if the GUI's unsupported Isolate Speech option is enabled.");
        Console.WriteLine("  --vad-model <path>              Optional Silero VAD model");
        Console.WriteLine("  --self-test                     Run local matching, audio-timeline, and timing self-tests");
        Console.WriteLine();
        Console.WriteLine("Supported sources: video containers and standalone .mp3 audio files. Original media/subtitles are read-only.");
    }

    private static Config ParseConfig(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var flagOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "--plan-only", "--no-cache", "--overwrite", "--self-test" };
        var valueOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "--root", "--subtitle-root", "--crispasr", "--parakeet-model", "--aligner-model", "--vad-model",
            "--language", "--max-shift", "--advance-ms", "--min-gap-ms", "--min-duration-ms",
            "--max-duration-ms", "--optimal-cps", "--maximum-cps", "--max-episodes", "--audio-stream-index",
        };

        for (var i = 0; i < args.Length; i++)
        {
            var key = args[i];
            if (flagOptions.Contains(key))
            {
                flags.Add(key);
                continue;
            }
            if (!valueOptions.Contains(key))
                throw new ArgumentException($"Unknown option: {key}. Run with --help.");
            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Missing value for {key}.");
            values[key] = args[++i];
        }

        string Required(string key)
        {
            if (!values.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
                throw new ArgumentException($"Missing required option {key}. Run with --help.");
            return Path.GetFullPath(value);
        }
        string Get(string key, string fallback) => values.TryGetValue(key, out var value) ? value : fallback;
        double GetDouble(string key, double fallback) =>
            double.TryParse(Get(key, fallback.ToString(CultureInfo.InvariantCulture)), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                ? number : throw new ArgumentException($"Invalid number for {key}.");
        int GetInt(string key, int fallback) =>
            int.TryParse(Get(key, fallback.ToString(CultureInfo.InvariantCulture)), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var number)
                ? number : throw new ArgumentException($"Invalid integer for {key}.");

        var isSelfTest = flags.Contains("--self-test");
        var planOnly = flags.Contains("--plan-only");
        if (isSelfTest)
        {
            return new Config("", null, null, null, null, "en", 0.5, 0, 24, 1000, 8000, 15, 25,
                true, true, 0, null, false, true, false, true);
        }

        var root = Required("--root");
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        var subtitleRoot = values.TryGetValue("--subtitle-root", out var subtitleRootValue) && !string.IsNullOrWhiteSpace(subtitleRootValue)
            ? Path.GetFullPath(subtitleRootValue) : null;
        if (subtitleRoot != null && !Directory.Exists(subtitleRoot))
            throw new DirectoryNotFoundException("Subtitle root does not exist: " + subtitleRoot);
        var crisp = values.TryGetValue("--crispasr", out var crispValue) ? Path.GetFullPath(crispValue) : null;
        var parakeet = values.TryGetValue("--parakeet-model", out var parakeetValue) ? Path.GetFullPath(parakeetValue) : null;
        var aligner = values.TryGetValue("--aligner-model", out var alignerValue) ? Path.GetFullPath(alignerValue) : null;
        var vad = values.TryGetValue("--vad-model", out var vadValue) && !string.IsNullOrWhiteSpace(vadValue)
            ? Path.GetFullPath(vadValue) : null;
        var language = Get("--language", "en").Trim().ToLowerInvariant();
        var seTiming = Nikse.SubtitleEdit.Logic.Config.Se.Settings.Tools.ImproveTimeCodes;
        var seGeneral = Nikse.SubtitleEdit.Logic.Config.Se.Settings.General;
        if (!planOnly && seTiming.IsolateSpeech)
        {
            throw new InvalidOperationException("Subtitle Edit's saved 'Isolate Speech' option is enabled, but this release does not include that preprocessing stage. Turn it off in Subtitle Edit > Tools > Improve Time Codes before running this batch tool; continuing without it would not match the GUI workflow.");
        }
        var maxShift = GetDouble("--max-shift", Math.Clamp(seTiming.MaxShiftSeconds, 0.1, 10.0));
        var advance = GetInt("--advance-ms", 0);
        var minGap = GetInt("--min-gap-ms", seGeneral.MinimumBetweenLines.GetMilliseconds());
        var minDuration = GetInt("--min-duration-ms", seGeneral.SubtitleMinimumDisplayMilliseconds);
        var maxDuration = GetInt("--max-duration-ms", seGeneral.SubtitleMaximumDisplayMilliseconds);
        var optimalCps = GetDouble("--optimal-cps", seGeneral.SubtitleOptimalCharactersPerSeconds);
        var maximumCps = GetDouble("--maximum-cps", seGeneral.SubtitleMaximumCharactersPerSeconds);
        var maxEpisodes = GetInt("--max-episodes", 0);
        int? audioIndex = values.TryGetValue("--audio-stream-index", out var audioValue)
            ? int.Parse(audioValue, CultureInfo.InvariantCulture) : null;

        if (!planOnly)
        {
            if (crisp == null || !File.Exists(crisp)) throw new FileNotFoundException("CrispASR executable not found. Use --crispasr.", crisp);
            if (parakeet == null || !File.Exists(parakeet)) throw new FileNotFoundException("Parakeet model not found. Use --parakeet-model.", parakeet);
            if (aligner == null || !File.Exists(aligner)) throw new FileNotFoundException("Canary CTC model not found. Use --aligner-model.", aligner);
            if (vad != null && !File.Exists(vad)) throw new FileNotFoundException("VAD model not found.", vad);
        }
        if (language != "en") throw new ArgumentException("This release is intentionally English-only. Use --language en.");
        if (maxShift is < 0.1 or > 10) throw new ArgumentOutOfRangeException(nameof(maxShift), "Max shift must be between 0.1 and 10 seconds.");
        if (advance is < -5000 or > 5000) throw new ArgumentOutOfRangeException(nameof(advance), "Advance must be between -5000 and +5000 ms.");
        if (minGap is < 0 or > 1000) throw new ArgumentOutOfRangeException(nameof(minGap));
        if (minDuration < 0 || maxDuration < 0 || (maxDuration > 0 && minDuration > maxDuration))
            throw new ArgumentException("Invalid subtitle duration limits.");
        if (optimalCps <= 0 || maximumCps <= 0 || optimalCps > maximumCps)
            throw new ArgumentException("CPS values must be positive and optimal CPS must not exceed maximum CPS.");
        if (maxEpisodes < 0) throw new ArgumentOutOfRangeException(nameof(maxEpisodes));
        if (audioIndex < 0) throw new ArgumentOutOfRangeException(nameof(audioIndex));

        return new Config(root, crisp, parakeet, aligner, vad, language, maxShift, advance, minGap,
            minDuration, maxDuration, optimalCps, maximumCps, seTiming.AdjustStart, seTiming.AdjustEnd,
            maxEpisodes, audioIndex, planOnly, flags.Contains("--no-cache"), flags.Contains("--overwrite"), false)
        {
            SubtitleRoot = subtitleRoot,
        };
    }

    private static async Task<int> RunBatchAsync(Config config, CancellationToken cancellationToken)
    {
        var ffprobe = FindOnPath("ffprobe") ?? throw new FileNotFoundException("ffprobe not found on PATH. Install FFmpeg with Homebrew: brew install ffmpeg");
        var batchPlan = await BuildPlanAsync(config, ffprobe, cancellationToken);
        var plan = batchPlan.Episodes;
        PrintPlan(plan, batchPlan.SubtitleIndex);

        var processable = plan.Where(p => p.CanProcess).ToList();
        if (config.PlanOnly)
            return processable.Count == 0 ? 3 : 0;
        if (processable.Count == 0)
        {
            Console.WriteLine("No processable English subtitle/audio pairs were found.");
            return 3;
        }

        var ffmpeg = FindOnPath("ffmpeg") ?? throw new FileNotFoundException("ffmpeg not found on PATH. Install it with Homebrew: brew install ffmpeg");
        var outputRoot = Path.Combine(config.Root, "_SubtitleSync");
        Directory.CreateDirectory(outputRoot);
        var cacheRoot = Path.Combine(outputRoot, ".cache", "parakeet");
        if (!config.NoCache) Directory.CreateDirectory(cacheRoot);

        var workLimit = config.MaxEpisodes == 0 ? processable.Count : Math.Min(config.MaxEpisodes, processable.Count);
        Console.WriteLine();
        Console.WriteLine($"Matched {processable.Count} processable episode(s); this run will process {workLimit}.");
        Console.WriteLine("Mode: sequential processing to keep model memory use predictable.");
        Console.WriteLine($"Parakeet cache: {(config.NoCache ? "disabled" : cacheRoot)}");
        Console.WriteLine($"Output: {outputRoot}");
        Console.WriteLine("Original mediaFiles/subtitles: read-only.");
        Console.WriteLine();

        var selectedPaths = processable.Take(workLimit).Select(item => item.Media)
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var reports = new List<EpisodeReport>();
        foreach (var item in plan)
        {
            if (!item.CanProcess)
                reports.Add(CreatePlanSkipReport(item, config.AdvanceMilliseconds));
            else if (selectedPaths.Contains(item.Media))
                reports.Add(CreateSkipReport(item.Media, item.Subtitle, "pending", "Queued; this episode has not started yet.",
                    item.Audio, item.AudioSelection, item.AudioWarning, config.AdvanceMilliseconds, item.AudioOffsetSeconds));
            else
                reports.Add(CreateSkipReport(item.Media, item.Subtitle, "not_selected",
                    "Not included in this run's episode limit.", item.Audio, item.AudioSelection,
                    item.AudioWarning, config.AdvanceMilliseconds, item.AudioOffsetSeconds));
        }
        var reportSlots = reports.Select((report, index) => (report.Media, index))
            .ToDictionary(item => item.Media, item => item.index,
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        // Persist the full plan before starting model work. Each completed episode replaces
        // its pending checkpoint so cancellation/crashes leave an honest partial batch report.
        WriteBatchReport(outputRoot, reports, workLimit, processable.Count, config);
        for (var index = 0; index < workLimit; index++)
        {
            var episode = processable[index];
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                Console.WriteLine($"[{index + 1}/{workLimit}] {Path.GetFileName(episode.Media)}");
                var report = await ProcessEpisodeAsync(config, ffmpeg, ffprobe, outputRoot, cacheRoot, episode, cancellationToken);
                reports[reportSlots[episode.Media]] = report;
                WriteBatchReport(outputRoot, reports, workLimit, processable.Count, config);
                Console.WriteLine($"  {report.Status}: changed {report.ChangedLines}, review {report.ReviewLines}, failed {report.FailedLines}");
                if (report.Output != null) Console.WriteLine("  Output: " + report.Output);
                if (report.ReportFile != null) Console.WriteLine("  JSON report: " + report.ReportFile);
                if (report.ReviewHtmlFile != null) Console.WriteLine("  HTML review: " + report.ReviewHtmlFile);
                if (report.LogFile != null) Console.WriteLine("  Log: " + report.LogFile);
            }
            catch (OperationCanceledException)
            {
                reports[reportSlots[episode.Media]] = CreateSkipReport(episode.Media, episode.Subtitle, "cancelled",
                    "Processing was interrupted. A rerun can reuse a completed Parakeet transcript cache.",
                    episode.Audio, episode.AudioSelection, episode.AudioWarning, config.AdvanceMilliseconds, episode.AudioOffsetSeconds);
                WriteBatchReport(outputRoot, reports, workLimit, processable.Count, config);
                PrintBatchSummary(reports, workLimit, processable.Count, interrupted: true);
                throw;
            }
            catch (Exception ex)
            {
                reports[reportSlots[episode.Media]] = CreateErrorReport(episode, ex, config.AdvanceMilliseconds);
                WriteBatchReport(outputRoot, reports, workLimit, processable.Count, config);
                Console.WriteLine("  ERROR: " + ex.Message);
            }
            Console.WriteLine();
        }

        WriteBatchReport(outputRoot, reports, workLimit, processable.Count, config);
        PrintBatchSummary(reports, workLimit, processable.Count);
        Console.WriteLine("Batch report: " + Path.Combine(outputRoot, "batch-report.json"));
        Console.WriteLine("Original media and subtitle files were not modified.");
        return reports.Any(r => r.Status == "error") ? 4 : 0;
    }

    private static async Task<BatchPlan> BuildPlanAsync(Config config, string ffprobe, CancellationToken cancellationToken)
    {
        var outputRoot = Path.Combine(config.Root, "_SubtitleSync");
        var pathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var mediaFiles = EnumerateFilesSafely(config.Root)
            .Where(IsSupportedMediaSource)
            .Where(path => !IsUnderDirectory(path, outputRoot))
            .OrderBy(path => path, NaturalPathComparer.Instance)
            .ToList();

        var plans = new List<EpisodePlan>();
        if (mediaFiles.Count == 0)
            return new BatchPlan(plans, BuildEpisodeFileIndex(Array.Empty<string>()));

        // Match the compression tool's general workflow: when a separate subtitle root
        // is supplied, it becomes the subtitle index source; otherwise search the media root.
        var subtitleSearchRoot = Path.GetFullPath(config.SubtitleRoot ?? config.Root);
        var subtitleFiles = EnumerateFilesSafely(subtitleSearchRoot)
            .Where(path => SubtitleExtensions.Contains(Path.GetExtension(path)))
            .Distinct(pathComparer)
            .ToList();
        var subtitleIndex = BuildEpisodeFileIndex(subtitleFiles);

        var mediaSourceEpisodeKeys = BuildEpisodeKeyGroups(mediaFiles);

        foreach (var media in mediaFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var episodeKey = GetEpisodeKey(media);
            if (episodeKey == null)
            {
                plans.Add(new EpisodePlan(media, null, "", null, false, false, null, "none", null,
                    "Media source filename must contain exactly one unambiguous SxxEyy episode key; this file was not matched."));
                continue;
            }
            if (mediaSourceEpisodeKeys.TryGetValue(episodeKey, out var sameEpisodeMedia) && sameEpisodeMedia.Count != 1)
            {
                plans.Add(new EpisodePlan(media, null, "", null, false, false, null, "none", null,
                    $"Multiple media files share episode key {episodeKey}; refusing one-to-one subtitle matching: {string.Join("; ", sameEpisodeMedia.Select(Path.GetFileName))}"));
                continue;
            }

            var match = FindEnglishSidecar(media, subtitleIndex);
            if (match.Path == null)
            {
                plans.Add(new EpisodePlan(media, null, match.Reason, match.LanguageTag, match.IsForced, match.IsSdh,
                    null, "none", null, match.Reason));
                continue;
            }

            try
            {
                var mediaProbe = await ProbeAudioStreamsAsync(ffprobe, media, cancellationToken);
                var decision = SelectAudioStream(mediaProbe.AudioTracks, config.AudioStreamIndex);
                var audioOffset = ResolveAudioOffset(media, decision.Track?.StartTimeSeconds,
                    mediaProbe.VideoStartTimeSeconds);
                var warning = decision.Warning;
                var blockedReason = decision.Error;
                if (decision.Track != null && audioOffset == null && !IsMp3AudioSource(media))
                    warning = JoinWarnings(warning, "FFprobe could not determine both the video and selected audio start times. A 0 ms offset will be assumed; verify this file carefully.");
                if (audioOffset is { } detectedOffset && Math.Abs(detectedOffset) > 3600)
                    blockedReason = $"Audio/media start offset is unusually large ({detectedOffset:0.###} seconds). Refusing to apply it automatically.";
                plans.Add(new EpisodePlan(media, match.Path, match.Reason, match.LanguageTag, match.IsForced,
                    match.IsSdh, decision.Track, decision.Method, warning, blockedReason)
                {
                    AudioOffsetSeconds = audioOffset,
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                plans.Add(new EpisodePlan(media, match.Path, match.Reason, match.LanguageTag, match.IsForced,
                    match.IsSdh, null, "probe-error", null, "Could not inspect audio streams: " + ex.Message));
            }
        }
        return new BatchPlan(plans, subtitleIndex);
    }

    private static void PrintPlan(IReadOnlyList<EpisodePlan> plan, EpisodeFileIndex subtitleIndex)
    {
        Console.WriteLine($"Subtitle Sync Center v{Version} | scan plan");
        Console.WriteLine("Subtitle matching: unique SxxEyy episode-key pairing (compression-tool general mode); full basenames may differ.");
        Console.WriteLine();
        Console.WriteLine($"Subtitle files indexed: {subtitleIndex.ByEpisode.Values.Sum(files => files.Count)}; without a unique SxxEyy key: {subtitleIndex.Untagged.Count}");
        foreach (var item in subtitleIndex.Untagged.Take(20))
            Console.WriteLine($"[UNMATCHED SUBTITLE] {Path.GetFileName(item)}: filename has no unique SxxEyy episode key.");
        if (subtitleIndex.Untagged.Count > 20)
            Console.WriteLine($"[UNMATCHED SUBTITLE] ... plus {subtitleIndex.Untagged.Count - 20} more.");

        if (plan.Count == 0)
        {
            Console.WriteLine("No supported video or MP3 audio files found.");
            Console.WriteLine("PLAN_MATCHED=0");
            Console.WriteLine("PLAN_WARNINGS=0");
            Console.WriteLine("PLAN_NO_SUBTITLE_MATCH=0");
            Console.WriteLine("PLAN_CAN_RETRY_SUBTITLE_ROOT=0");
            return;
        }

        foreach (var item in plan)
        {
            if (item.CanProcess)
            {
                var audio = item.Audio!;
                Console.WriteLine($"[MATCH] {Path.GetFileName(item.Media)} ({item.MediaType})");
                Console.WriteLine($"        Subtitle: {Path.GetFileName(item.Subtitle!)} ({item.MatchReason})");
                Console.WriteLine($"        Audio: stream #{audio.Index}, language={audio.Language ?? "unknown"}, title={audio.Title ?? "untitled"}, selection={item.AudioSelection}");
                if (item.MediaType == "mp3")
                    Console.WriteLine("        Timeline: MP3 audio starts at 00:00.000; no video offset is applied.");
                else
                    Console.WriteLine(item.AudioOffsetSeconds is { } offset
                        ? $"        Audio/video start offset: {offset * 1000.0:+0.0;-0.0;0.0} ms"
                        : "        Audio/video start offset: unknown (0 ms fallback; verify this episode)");
                if (item.AudioWarning != null) Console.WriteLine("        AUDIO WARNING: " + item.AudioWarning);
                if (item.MatchReason.Contains("not verified", StringComparison.OrdinalIgnoreCase))
                    Console.WriteLine("        SUBTITLE WARNING: language suffix is missing; verify that the sidecar text is English.");
                if (item.SubtitleForced || item.SubtitleSdh)
                    Console.WriteLine("        SUBTITLE WARNING: this is a forced/SDH subtitle; verify that it contains full dialogue.");
            }
            else if (IsBlockedPlanItem(item))
            {
                Console.WriteLine($"[BLOCKED] {Path.GetFileName(item.Media)}");
                if (item.Subtitle != null) Console.WriteLine($"          Subtitle: {Path.GetFileName(item.Subtitle)}");
                Console.WriteLine("          Reason: " + item.BlockedReason);
            }
            else
            {
                Console.WriteLine($"[SKIP] {Path.GetFileName(item.Media)}: {item.BlockedReason ?? item.MatchReason}");
            }
        }

        var matched = plan.Count(item => item.CanProcess);
        var blocked = plan.Count(IsBlockedPlanItem);
        var skipped = plan.Count - matched - blocked;
        var warnings = plan.Count(item => item.CanProcess &&
            (item.AudioWarning != null || item.SubtitleForced || item.SubtitleSdh ||
             item.MatchReason.Contains("not verified", StringComparison.OrdinalIgnoreCase)));
        Console.WriteLine();
        Console.WriteLine($"Media sources: {plan.Count}; processable: {matched}; blocked: {blocked}; no subtitle match: {skipped}; warnings: {warnings}");
        var canRetryWithSeparateSubtitleRoot = plan.Count(CanRetryWithSeparateSubtitleRoot);
        Console.WriteLine($"PLAN_MATCHED={matched}");
        Console.WriteLine($"PLAN_WARNINGS={warnings}");
        Console.WriteLine($"PLAN_NO_SUBTITLE_MATCH={skipped}");
        Console.WriteLine($"PLAN_CAN_RETRY_SUBTITLE_ROOT={canRetryWithSeparateSubtitleRoot}");
    }

    private static bool CanRetryWithSeparateSubtitleRoot(EpisodePlan item) =>
        item.Subtitle == null && GetEpisodeKey(item.Media) != null &&
        (item.BlockedReason ?? string.Empty).StartsWith(
            "No matching external SRT/ASS/SSA sidecar was found", StringComparison.OrdinalIgnoreCase);

    private static bool IsBlockedPlanItem(EpisodePlan item) =>
        !item.CanProcess && item.BlockedReason != null &&
        !item.BlockedReason.StartsWith("No matching external", StringComparison.OrdinalIgnoreCase);

    private static EpisodeReport CreatePlanSkipReport(EpisodePlan item, int advance) =>
        CreateSkipReport(item.Media, item.Subtitle, "blocked", item.BlockedReason ?? item.MatchReason,
            item.Audio, item.AudioSelection, item.AudioWarning, advance, item.AudioOffsetSeconds);

    private static EpisodeReport CreateSkipReport(string media, string? subtitle, string status, string message,
        AudioTrack? audio, string? audioSelection, string? audioWarning, int advance, double? audioOffsetSeconds = null) =>
        new(media, subtitle, null, status, message, 0, 0, 0, 0, audio?.Index, audio?.Language,
            audio?.Title, audioSelection, audioWarning, 0, 0, null, null, null, advance,
            false, 0, 0, 0, null, null, null)
        {
            AudioOffsetFromMediaTimelineMilliseconds = audioOffsetSeconds is { } offset ? Math.Round(offset * 1000.0, 3) : null,
        };

    private static EpisodeReport CreateErrorReport(EpisodePlan episode, Exception exception, int advance) =>
        new(episode.Media, episode.Subtitle, null, "error", exception.Message, 0, 0, 0, 0,
            episode.Audio?.Index, episode.Audio?.Language, episode.Audio?.Title, episode.AudioSelection,
            episode.AudioWarning, 0, 0, null, null, null, advance, false, 0, 0, 0, null, null, null)
        {
            AudioOffsetFromMediaTimelineMilliseconds = episode.AudioOffsetSeconds is { } offset ? Math.Round(offset * 1000.0, 3) : null,
        };

    private static async Task<EpisodeReport> ProcessEpisodeAsync(Config config, string ffmpeg, string ffprobe,
        string outputRoot, string cacheRoot, EpisodePlan episode, CancellationToken cancellationToken)
    {
        var media = episode.Media;
        var subtitlePath = episode.Subtitle ?? throw new InvalidOperationException("Missing subtitle path.");
        var audioTrack = episode.Audio ?? throw new InvalidOperationException("Missing selected audio stream.");
        var relativeDirectory = Path.GetRelativePath(config.Root, Path.GetDirectoryName(media)!);
        var destinationDirectory = relativeDirectory == "." ? outputRoot : Path.Combine(outputRoot, relativeDirectory);
        Directory.CreateDirectory(destinationDirectory);
        var subtitleExtension = Path.GetExtension(subtitlePath);
        var subtitleStem = Path.GetFileNameWithoutExtension(subtitlePath);
        var output = Path.Combine(destinationDirectory, subtitleStem + ".synced" + subtitleExtension);
        var reportPath = Path.ChangeExtension(output, ".report.json");
        var outputExists = File.Exists(output);
        var reportExists = File.Exists(reportPath);
        var reviewHtmlPath = Path.ChangeExtension(output, ".review.html");
        var reviewHtmlExists = File.Exists(reviewHtmlPath);
        if ((outputExists || reportExists || reviewHtmlExists) && !config.Overwrite)
        {
            var message = outputExists && reportExists && reviewHtmlExists
                ? "Generated subtitle, JSON report and HTML review already exist. Use --overwrite to back them up and replace them."
                : "An incomplete generated-output set exists (subtitle, JSON report or HTML review is missing). Use --overwrite to back up existing file(s) and rebuild the set.";
            return CreateSkipReport(media, subtitlePath, "skipped", message,
                audioTrack, episode.AudioSelection, episode.AudioWarning, config.AdvanceMilliseconds, episode.AudioOffsetSeconds);
        }

        var (subtitle, format) = LoadSubtitle(subtitlePath);
        if (subtitle.Paragraphs.Count == 0) throw new InvalidDataException("Subtitle contains no readable cues.");
        var originalLines = subtitle.Paragraphs.Select(paragraph => new SubtitleRetimer.Line(
            paragraph.IsComment ? string.Empty : paragraph.Text ?? string.Empty,
            paragraph.StartTime.TotalSeconds,
            paragraph.EndTime.TotalSeconds)).ToArray();
        for (var i = 0; i < originalLines.Length; i++)
        {
            if (!double.IsFinite(originalLines[i].StartSeconds) || !double.IsFinite(originalLines[i].EndSeconds) ||
                originalLines[i].StartSeconds < 0 || originalLines[i].EndSeconds <= originalLines[i].StartSeconds)
                throw new InvalidDataException($"Invalid timing in source subtitle at cue {i + 1}. No output was written.");
            if (i > 0 && originalLines[i].StartSeconds + 0.001 < originalLines[i - 1].StartSeconds)
                throw new InvalidDataException($"Subtitle cues are not sorted by start time at cue {i + 1}. Sort the subtitle first; the upstream retimer expects chronological input.");
        }

        var cacheKey = BuildParakeetCacheKey(media, audioTrack.Index, episode.AudioOffsetSeconds, config);
        var cacheFile = Path.Combine(cacheRoot, cacheKey + ".srt");
        var work = Path.Combine(Path.GetTempPath(), "subtitle-sync-center-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var logDirectory = Path.Combine(outputRoot, "Logs");
        Directory.CreateDirectory(logDirectory);
        var logPath = Path.Combine(logDirectory, SafeFileName(Path.GetFileNameWithoutExtension(media)) + "-" + cacheKey[..10] + ".log");
        using var logWriter = new StreamWriter(logPath, append: true, new UTF8Encoding(false)) { AutoFlush = true };
        var logLock = new object();
        void Log(string message)
        {
            var line = $"[{DateTimeOffset.Now:HH:mm:ss}] {message}";
            lock (logLock)
            {
                Console.WriteLine("  " + message);
                logWriter.WriteLine(line);
            }
        }

        var totalTimer = Stopwatch.StartNew();
        try
        {
            Log("Loading subtitle and probing selected audio source...");
            Log($"Audio stream #{audioTrack.Index}: language={audioTrack.Language ?? "unknown"}, title={audioTrack.Title ?? "untitled"}, selection={episode.AudioSelection}");
            if (episode.AudioWarning != null) Log("AUDIO WARNING: " + episode.AudioWarning);
            if (IsMp3AudioSource(media))
                Log("MP3 audio-only source: decoded audio timeline begins at 0 ms; no video offset compensation is applied.");
            else if (episode.AudioOffsetSeconds is { } knownOffset)
                Log($"Audio/video start offset: {knownOffset * 1000.0:+0.0;-0.0;0.0} ms (audio relative to first video stream).");
            else
                Log("AUDIO TIMELINE WARNING: video/audio stream start offset is unknown; assuming 0 ms.");

            var wave = Path.Combine(work, "audio-16k-mono.wav");
            Log("Extracting 16 kHz mono audio on the selected source timeline...");
            var extractionArgs = new List<string>
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-i", media,
                "-map", "0:" + audioTrack.Index.ToString(CultureInfo.InvariantCulture),
                "-vn", "-ac", "1", "-ar", "16000",
            };
            var offsetFilter = BuildAudioOffsetFilter(episode.AudioOffsetSeconds);
            if (offsetFilter != null) extractionArgs.AddRange(new[] { "-af", offsetFilter });
            extractionArgs.AddRange(new[] { "-c:a", "pcm_s16le", wave });
            await RunCheckedAsync(ffmpeg, extractionArgs, cancellationToken, Log);
            var durationText = await RunCaptureAsync(ffprobe, new[] { "-v", "error", "-show_entries", "format=duration",
                "-of", "default=noprint_wrappers=1:nokey=1", wave }, cancellationToken);
            if (!double.TryParse(durationText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var audioDuration) || audioDuration <= 0)
                throw new InvalidDataException("Could not determine extracted audio duration.");

            Log("Speech-to-text: Parakeet (English)...");
            var speech = await TranscribeWordsAsync(config, wave, work, cacheFile, cacheKey, cancellationToken, Log);
            Log($"Speech words: {speech.Words.Count}; cache: {(speech.CacheHit ? "hit" : "miss")}; elapsed: {speech.Seconds:0.0}s");
            if (speech.Words.Count < 10)
                throw new InvalidDataException("Speech-to-text returned too few words. Refusing to write a potentially bad sync.");

            var options = new SubtitleRetimer.Options
            {
                MaxShiftSeconds = config.MaxShiftSeconds,
                AdjustStart = config.AdjustStart,
                AdjustEnd = config.AdjustEnd,
                MinDurationSeconds = config.MinDurationMilliseconds / 1000.0,
                MaxDurationSeconds = config.MaxDurationMilliseconds / 1000.0,
                ReadingCharsPerSecond = config.OptimalCharactersPerSecond,
                MaxCharsPerSecond = config.MaximumCharactersPerSecond,
                MinGapSeconds = config.MinGapMilliseconds / 1000.0,
                RefineStartsWithAudioLevel = EnableSpeechOnsetAudioLevelRefinement,
            };

            Log("Measuring whole-file drift and edit jumps (RoughSync)...");
            IReadOnlyList<SubtitleRetimer.Line> syncedLines = originalLines;
            // Keep the measurement even when it does not cross the apply threshold.
            // A measured-but-not-applied offset is useful evidence and must not be reported as null.
            RoughSync.Result? roughSyncMeasurement = RoughSync.Measure(originalLines, speech.Words);
            var roughSyncApplied = roughSyncMeasurement != null &&
                                   roughSyncMeasurement.MaxAbsOffset > options.MaxShiftSeconds;
            var roughSyncDecision = roughSyncMeasurement == null
                ? "unavailable-insufficient-anchors"
                : roughSyncApplied
                    ? "applied-max-offset-exceeded-threshold"
                    : "measured-below-max-shift-threshold";
            if (roughSyncApplied)
                syncedLines = RoughSync.Apply(originalLines, roughSyncMeasurement!);

            if (roughSyncMeasurement == null)
                Log("RoughSync measurement unavailable (insufficient usable speech anchors).");
            else
                Log($"RoughSync measured: anchors={roughSyncMeasurement.AnchorLines}, spoken={roughSyncMeasurement.SpokenLines}, maxAbsOffset={roughSyncMeasurement.MaxAbsOffset * 1000.0:0} ms, threshold={options.MaxShiftSeconds:0.###} s, decision={roughSyncDecision}.");

            Log($"Audio-boundary refinement: SpeechOnset={(options.RefineStartsWithAudioLevel ? "enabled" : "disabled")}; clip-based Parakeet refinement=disabled; VAD restart confirmation=disabled.");
            Log("Forced alignment: Canary CTC...");
            using var audio = new FfmpegWindowAudioSource(ffmpeg, wave, audioDuration, work);
            var runner = new CrispAlignerRunner(config.CrispAsr!, config.AlignerModel!, Log);
            var alignmentTimer = Stopwatch.StartNew();
            var progress = new InlineProgress<SubtitleRetimer.Progress>(value =>
                Log($"Canary batch {value.BatchIndex}/{value.BatchCount} ({value.Percent:0}%)"));
            // Keep optional clip transcription and VAD restart confirmation disabled.
            // SpeechOnset uses the existing WAV and adds no ASR subprocesses.
            var results = (await new SubtitleRetimer(runner, audio, options)
                .RetimeAsync(syncedLines, progress, cancellationToken, speech.Words,
                    startRefiner: null, speechRestarts: null)).ToArray();
            alignmentTimer.Stop();

            if (results.Length != originalLines.Length)
                throw new InvalidDataException("The aligner returned a different number of subtitle cues. No output was written.");
            if (roughSyncApplied)
                RoughSync.Merge(originalLines, syncedLines, results);

            var diagnosticSpeechWords = speech.Words
                .OrderBy(word => word.StartSeconds)
                .ThenBy(word => word.EndSeconds)
                .ToArray();
            var normalizedSpeechMatchRatios = new double?[results.Length];
            var nearestSpeechDistances = new double?[results.Length];
            var heldForWeakSpeechEvidence = new bool[results.Length];
            var shortAlignmentCandidates = new bool[results.Length];
            var speechOnsetStartApplied = new bool[results.Length];
            var placements = new SubtitleRetimer.Placement[results.Length];
            var failed = 0;
            var weakSpeechEvidenceHeldLines = 0;
            var shortAlignmentCandidateCount = 0;

            for (var i = 0; i < results.Length; i++)
            {
                var result = results[i];
                var isMove = SubtitleRetimer.IsMove(result.Status);
                var isUnconfirmed = SubtitleRetimer.IsUnconfirmed(result.Status);
                normalizedSpeechMatchRatios[i] = GetNormalizedSpeechMatchRatio(
                    originalLines[i].Text, diagnosticSpeechWords, result.StartSeconds, result.EndSeconds);
                nearestSpeechDistances[i] = GetNearestSpeechDistanceSeconds(
                    diagnosticSpeechWords, result.StartSeconds, result.EndSeconds);

                var canaryLocalMoveSeconds = Math.Max(
                    Math.Abs(result.StartSeconds - syncedLines[i].StartSeconds),
                    Math.Abs(result.EndSeconds - syncedLines[i].EndSeconds));
                var weakEvidenceHold = ShouldHoldWeakSpeechMove(
                    result.HeardRatio,
                    normalizedSpeechMatchRatios[i],
                    nearestSpeechDistances[i],
                    canaryLocalMoveSeconds,
                    isMove,
                    isUnconfirmed);
                heldForWeakSpeechEvidence[i] = weakEvidenceHold;

                var baselineDuration = syncedLines[i].EndSeconds - syncedLines[i].StartSeconds;
                var proposedDuration = result.EndSeconds - result.StartSeconds;
                var shortCandidate = IsShortAlignmentCandidate(baselineDuration, proposedDuration, isMove);
                shortAlignmentCandidates[i] = shortCandidate;

                if (weakEvidenceHold)
                {
                    weakSpeechEvidenceHeldLines++;
                    Log($"[WEAK SPEECH EVIDENCE] Cue {i + 1}: held Canary move; HeardRatio={result.HeardRatio:0.000}, split/merge ratio={normalizedSpeechMatchRatios[i]:0.000}, nearest transcript word={nearestSpeechDistances[i]:0.00}s, local move={canaryLocalMoveSeconds:0.000}s. Kept the upstream fallback for review.");
                }
                if (shortCandidate)
                {
                    shortAlignmentCandidateCount++;
                    Log($"[SHORT ALIGNMENT CANDIDATE] Cue {i + 1}: baseline={baselineDuration:0.000}s, proposed={proposedDuration:0.000}s. Review this cue; no automatic duration expansion was applied.");
                }

                var apply = isMove && !isUnconfirmed && !weakEvidenceHold;
                if (apply)
                {
                    placements[i] = new SubtitleRetimer.Placement(result.StartSeconds, result.EndSeconds, true);
                    speechOnsetStartApplied[i] = result.StartFromAudioLevel;
                }
                else
                {
                    var fallback = result.Fallback ?? (originalLines[i].StartSeconds, originalLines[i].EndSeconds);
                    placements[i] = new SubtitleRetimer.Placement(fallback.StartSeconds, fallback.EndSeconds, false);
                }
                if (result.Status == SubtitleRetimer.LineStatus.Failed) failed++;
            }

            var speechOnsetStartAppliedLines = speechOnsetStartApplied.Count(value => value);
            Log($"SpeechOnset starts accepted by existing evidence gate: {speechOnsetStartAppliedLines}/{results.Length} cues.");

            SubtitleRetimer.Settle(originalLines, placements, options.MinGapSeconds);
            if (Nikse.SubtitleEdit.Logic.Config.Se.Settings.General.UseFrameMode)
            {
                SubtitleRetimer.SnapToFrames(originalLines, placements,
                    Nikse.SubtitleEdit.Logic.Config.Se.Settings.General.CurrentFrameRate, options.MinGapSeconds);
            }
            var changed = placements.Select((placement, index) =>
                Math.Abs(placement.StartSeconds - originalLines[index].StartSeconds) >= 0.0005 ||
                Math.Abs(placement.EndSeconds - originalLines[index].EndSeconds) >= 0.0005).Count(isChanged => isChanged);
            var finalPlacements = ApplyFinalAdvanceAndReconcile(
                originalLines,
                placements,
                config.AdvanceMilliseconds,
                Nikse.SubtitleEdit.Logic.Config.Se.Settings.General.UseFrameMode,
                Nikse.SubtitleEdit.Logic.Config.Se.Settings.General.CurrentFrameRate,
                options.MinGapSeconds);
            var actualStarts = new double[finalPlacements.Length];
            var actualEnds = new double[finalPlacements.Length];
            for (var i = 0; i < subtitle.Paragraphs.Count && i < finalPlacements.Length; i++)
            {
                var start = finalPlacements[i].StartSeconds;
                var end = finalPlacements[i].EndSeconds;
                actualStarts[i] = start;
                actualEnds[i] = end;
                subtitle.Paragraphs[i].StartTime.TotalMilliseconds = Math.Round(start * 1000.0);
                subtitle.Paragraphs[i].EndTime.TotalMilliseconds = Math.Round(end * 1000.0);
            }

            var cueQuality = new CueQuality[results.Length];
            var review = 0;
            var overlapIssues = 0;
            var cpsIssues = 0;
            var outOfRangeIssues = 0;
            for (var i = 0; i < results.Length; i++)
            {
                var reasons = new List<string>();
                if (SubtitleRetimer.IsUnconfirmed(results[i].Status)) reasons.Add(results[i].Status.ToString());
                if (results[i].Status == SubtitleRetimer.LineStatus.Failed) reasons.Add("AlignerFailed");
                if (results[i].Status == SubtitleRetimer.LineStatus.ShiftTooLarge) reasons.Add("ShiftTooLarge");
                if (results[i].HeardRatio is < 0.35 && (normalizedSpeechMatchRatios[i] ?? 0) < 0.35 &&
                    SubtitleRetimer.IsMove(results[i].Status))
                    reasons.Add("LowSpeechMatch");
                if (heldForWeakSpeechEvidence[i]) reasons.Add("WeakSpeechEvidenceMove");
                if (shortAlignmentCandidates[i]) reasons.Add("ShortAlignmentCandidate");

                var text = HtmlUtil.RemoveHtmlTags(originalLines[i].Text, true);
                var duration = Math.Max(0.001, actualEnds[i] - actualStarts[i]);
                var cps = text.Length / duration;
                if (text.Length > 0 && cps > config.MaximumCharactersPerSecond + 0.1)
                {
                    reasons.Add("HighReadingSpeed");
                    cpsIssues++;
                }
                if (actualStarts[i] < 0 || actualEnds[i] <= actualStarts[i])
                {
                    reasons.Add("InvalidOutputTiming");
                }
                if (actualEnds[i] > audioDuration + 0.5)
                {
                    reasons.Add("BeyondAudioDuration");
                    outOfRangeIssues++;
                }
                if (i > 0 && originalLines[i].StartSeconds >= originalLines[i - 1].EndSeconds - 0.01 &&
                    actualStarts[i] < actualEnds[i - 1] - 0.01)
                {
                    reasons.Add("NewCueOverlap");
                    overlapIssues++;
                }

                if (reasons.Count > 0) review++;
                cueQuality[i] = new CueQuality(reasons.Distinct().ToArray(),
                    text.Length == 0 ? null : Math.Round(cps, 2), actualStarts[i], actualEnds[i])
                {
                    NormalizedSpeechMatchRatio = normalizedSpeechMatchRatios[i] is { } ratio
                        ? Math.Round(ratio, 3) : null,
                    NearestSpeechDistanceSeconds = nearestSpeechDistances[i] is { } gap
                        ? Math.Round(gap, 3) : null,
                    RoughSyncStartDeltaMilliseconds = Math.Round(
                        (syncedLines[i].StartSeconds - originalLines[i].StartSeconds) * 1000.0, 3),
                    RoughSyncEndDeltaMilliseconds = Math.Round(
                        (syncedLines[i].EndSeconds - originalLines[i].EndSeconds) * 1000.0, 3),
                    CanaryStartDeltaMilliseconds = Math.Round(
                        (results[i].StartSeconds - syncedLines[i].StartSeconds) * 1000.0, 3),
                    CanaryEndDeltaMilliseconds = Math.Round(
                        (results[i].EndSeconds - syncedLines[i].EndSeconds) * 1000.0, 3),
                    HeldForWeakSpeechEvidence = heldForWeakSpeechEvidence[i],
                    ShortAlignmentCandidate = shortAlignmentCandidates[i],
                    SpeechOnsetStartApplied = speechOnsetStartApplied[i],
                };
            }

            if (config.Overwrite && (File.Exists(output) || File.Exists(reportPath) || File.Exists(reviewHtmlPath)))
                BackupExistingOutputs(outputRoot, output, reportPath, reviewHtmlPath);
            SaveNewSubtitle(subtitle, format, output, overwrite: config.Overwrite);

            var reportData = new
            {
                schemaVersion = 6,
                application = $"Subtitle Sync Center v{Version}",
                engine = $"Subtitle Edit {UpstreamVersion} GUI timing classes",
                generatedAtUtc = DateTimeOffset.UtcNow,
                media,
                mediaType = GetMediaSourceType(media),
                mediaFingerprint = GetFileFingerprint(media),
                subtitle = subtitlePath,
                subtitleFingerprint = GetFileFingerprint(subtitlePath),
                output,
                reviewHtml = reviewHtmlPath,
                language = config.Language,
                audio = new
                {
                    streamIndex = audioTrack.Index,
                    language = audioTrack.Language,
                    title = audioTrack.Title,
                    codec = audioTrack.Codec,
                    channels = audioTrack.Channels,
                    audioOffsetFromMediaTimelineMilliseconds = episode.AudioOffsetSeconds is { } offsetSeconds
                        ? Math.Round(offsetSeconds * 1000.0, 3) : (double?)null,
                    selectedBy = episode.AudioSelection,
                    warning = episode.AudioWarning,
                },
                speechToText = new
                {
                    engine = "CrispASR Parakeet",
                    model = config.ParakeetModel,
                    wordCount = speech.Words.Count,
                    cacheHit = speech.CacheHit,
                    cacheKey = speech.CacheKey,
                    elapsedSeconds = Math.Round(speech.Seconds, 2),
                    cacheNote = "Only the word-level transcript is cached. Extracted audio and original media are not retained.",
                },
                roughSync = new
                {
                    measured = roughSyncMeasurement != null,
                    applied = roughSyncApplied,
                    decision = roughSyncDecision,
                    maxShiftThresholdSeconds = options.MaxShiftSeconds,
                    anchorLines = roughSyncMeasurement?.AnchorLines ?? 0,
                    spokenLines = roughSyncMeasurement?.SpokenLines ?? 0,
                    firstOffsetMilliseconds = roughSyncMeasurement == null
                        ? (double?)null : Math.Round(roughSyncMeasurement.Offsets.FirstOrDefault() * 1000),
                    lastOffsetMilliseconds = roughSyncMeasurement == null
                        ? (double?)null : Math.Round(roughSyncMeasurement.Offsets.LastOrDefault() * 1000),
                    maxAbsoluteOffsetMilliseconds = roughSyncMeasurement == null
                        ? (double?)null : Math.Round(roughSyncMeasurement.MaxAbsOffset * 1000),
                },
                retiming = new
                {
                    speechOnsetAudioLevelRefinement = options.RefineStartsWithAudioLevel,
                    speechStartClipRefinement = false,
                    vadLateStartConfirmation = false,
                },
                speechOnsetStartAppliedLines,
                alignment = new
                {
                    engine = "CrispASR Canary CTC align-only",
                    elapsedSeconds = Math.Round(alignmentTimer.Elapsed.TotalSeconds, 2),
                    batchPolicy = "Subtitle Edit SubtitleRetimer defaults (8 lines / 45 seconds / 4-second gap split)",
                },
                changedLines = changed,
                reviewLines = review,
                failedLines = failed,
                quality = new
                {
                    overlapIssues,
                    highReadingSpeedIssues = cpsIssues,
                    beyondAudioDurationIssues = outOfRangeIssues,
                    unconfirmedOrDisputed = results.Count(r => SubtitleRetimer.IsUnconfirmed(r.Status)),
                    shiftTooLarge = results.Count(r => r.Status == SubtitleRetimer.LineStatus.ShiftTooLarge),
                    weakSpeechEvidenceHeldLines,
                    shortAlignmentCandidates = shortAlignmentCandidateCount,
                SpeechOnsetStartAppliedLines = speechOnsetStartAppliedLines,
                    splitMergeAwareSpeechCheck = "Report-side token sequence comparison; allows exact 1-to-3 token split/merge matches and does not alter displayed subtitle text.",
                },
                settings = new
                {
                    maxShiftSeconds = config.MaxShiftSeconds,
                    adjustStart = config.AdjustStart,
                    adjustEnd = config.AdjustEnd,
                    frameMode = Nikse.SubtitleEdit.Logic.Config.Se.Settings.General.UseFrameMode,
                    frameRate = Nikse.SubtitleEdit.Logic.Config.Se.Settings.General.CurrentFrameRate,
                    minGapMilliseconds = config.MinGapMilliseconds,
                    minDurationMilliseconds = config.MinDurationMilliseconds,
                    maxDurationMilliseconds = config.MaxDurationMilliseconds,
                    optimalCharactersPerSecond = config.OptimalCharactersPerSecond,
                    maximumCharactersPerSecond = config.MaximumCharactersPerSecond,
                    finalGlobalAdvanceMilliseconds = config.AdvanceMilliseconds,
                },
                totalElapsedSeconds = Math.Round(totalTimer.Elapsed.TotalSeconds, 2),
                cues = results.Select((result, index) => new
                {
                    line = index + 1,
                    text = HtmlUtil.RemoveHtmlTags(originalLines[index].Text, true),
                    status = result.Status.ToString(),
                    heardRatio = result.HeardRatio,
                    originalStart = originalLines[index].StartSeconds,
                    originalEnd = originalLines[index].EndSeconds,
                    proposedStart = result.StartSeconds,
                    proposedEnd = result.EndSeconds,
                    appliedStart = cueQuality[index].StartSeconds,
                    appliedEnd = cueQuality[index].EndSeconds,
                    defaultApply = SubtitleRetimer.IsMove(result.Status) &&
                                   !SubtitleRetimer.IsUnconfirmed(result.Status) &&
                                   !cueQuality[index].HeldForWeakSpeechEvidence,
                    normalizedSpeechMatchRatio = cueQuality[index].NormalizedSpeechMatchRatio,
                    nearestSpeechWordDistanceSeconds = cueQuality[index].NearestSpeechDistanceSeconds,
                    roughSyncBaselineStartDeltaMilliseconds = cueQuality[index].RoughSyncStartDeltaMilliseconds,
                    roughSyncBaselineEndDeltaMilliseconds = cueQuality[index].RoughSyncEndDeltaMilliseconds,
                    canaryLocalStartDeltaMilliseconds = cueQuality[index].CanaryStartDeltaMilliseconds,
                    canaryLocalEndDeltaMilliseconds = cueQuality[index].CanaryEndDeltaMilliseconds,
                    finalStartDeltaMilliseconds = Math.Round((cueQuality[index].StartSeconds - originalLines[index].StartSeconds) * 1000.0, 3),
                    finalEndDeltaMilliseconds = Math.Round((cueQuality[index].EndSeconds - originalLines[index].EndSeconds) * 1000.0, 3),
                    heldForWeakSpeechEvidence = cueQuality[index].HeldForWeakSpeechEvidence,
                    shortAlignmentCandidate = cueQuality[index].ShortAlignmentCandidate,
                    charactersPerSecond = cueQuality[index].CharactersPerSecond,
                    reviewReasons = cueQuality[index].ReviewReasons,
                }).ToArray(),
            };
            // Alignment is complete and the subtitle has been written. Finish both report files
            // even if Ctrl+C arrived during the final file-write window, avoiding a lone output.
            await WriteReviewHtmlAtomicAsync(reviewHtmlPath, media, reportData, CancellationToken.None);
            await WriteJsonAtomicAsync(reportPath, reportData, CancellationToken.None);

            totalTimer.Stop();
            Log($"Finished in {totalTimer.Elapsed.TotalSeconds:0.0}s. Changed={changed}, review={review}, failed={failed}.");
            return new EpisodeReport(media, subtitlePath, output, review > 0 ? "completed_with_review" : "completed", null,
                subtitle.Paragraphs.Count, changed, review, failed, audioTrack.Index, audioTrack.Language,
                audioTrack.Title, episode.AudioSelection, episode.AudioWarning, speech.Words.Count,
                roughSyncMeasurement?.AnchorLines ?? 0,
                roughSyncMeasurement == null ? null : Math.Round(roughSyncMeasurement.Offsets.FirstOrDefault() * 1000),
                roughSyncMeasurement == null ? null : Math.Round(roughSyncMeasurement.Offsets.LastOrDefault() * 1000),
                roughSyncMeasurement == null ? null : Math.Round(roughSyncMeasurement.MaxAbsOffset * 1000),
                config.AdvanceMilliseconds, speech.CacheHit, speech.Seconds,
                Math.Round(alignmentTimer.Elapsed.TotalSeconds, 2), Math.Round(totalTimer.Elapsed.TotalSeconds, 2),
                reportPath, reviewHtmlPath, logPath)
            {
                AudioOffsetFromMediaTimelineMilliseconds = episode.AudioOffsetSeconds is { } offset ? Math.Round(offset * 1000.0, 3) : null,
                RoughSyncMeasured = roughSyncMeasurement != null,
                RoughSyncApplied = roughSyncApplied,
                RoughSyncDecision = roughSyncDecision,
                WeakSpeechEvidenceHeldLines = weakSpeechEvidenceHeldLines,
                ShortAlignmentCandidates = shortAlignmentCandidateCount,
                SpeechOnsetStartAppliedLines = speechOnsetStartAppliedLines,
            };
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<SpeechResult> TranscribeWordsAsync(Config config, string wave, string work,
        string cacheFile, string cacheKey, CancellationToken cancellationToken, Action<string> log)
    {
        var timer = Stopwatch.StartNew();
        var outputBase = Path.Combine(work, "parakeet-words");
        var outputSrt = outputBase + ".srt";
        List<SpeechToTextCheck.HeardWord>? words = null;
        var cacheHit = false;

        if (!config.NoCache && File.Exists(cacheFile))
        {
            try
            {
                File.Copy(cacheFile, outputSrt, overwrite: true);
                words = LoadWordTranscript(outputSrt);
                if (words.Count >= 10)
                {
                    cacheHit = true;
                    log("Reusing cached Parakeet word transcript.");
                }
                else
                {
                    log("Cached Parakeet transcript was empty or incomplete; rebuilding it.");
                    words = null;
                    File.Delete(cacheFile);
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or FormatException or ArgumentException)
            {
                log("Cached Parakeet transcript could not be read; rebuilding it: " + exception.Message);
                words = null;
                try { File.Delete(cacheFile); } catch (IOException) { }
            }
        }

        if (words == null)
        {
            var args = new List<string>
            {
                "--backend", "parakeet", "-l", config.Language,
                "-m", config.ParakeetModel!,
            };
            if (config.VadModel != null)
            {
                args.Add("--vad");
                args.Add("--vad-model");
                args.Add(config.VadModel);
            }
            args.AddRange(new[] { "-f", wave, "--output-srt", "-of", outputBase, "-ml", "1", "-sow", "--print-progress" });
            await RunCheckedAsync(config.CrispAsr!, args, cancellationToken, log);
            if (!File.Exists(outputSrt) || new FileInfo(outputSrt).Length == 0)
                throw new InvalidDataException("CrispASR completed without producing its word-level SRT.");

            words = LoadWordTranscript(outputSrt);
            if (words.Count < 10)
                throw new InvalidDataException("Speech-to-text returned too few words. The transcript was not cached and no subtitle output will be written.");

            if (!config.NoCache)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
                await CopyFileAtomicAsync(outputSrt, cacheFile, cancellationToken);
            }
        }

        timer.Stop();
        return new SpeechResult(words!, cacheHit, timer.Elapsed.TotalSeconds, cacheKey);
    }

    private static List<SpeechToTextCheck.HeardWord> LoadWordTranscript(string outputSrt)
    {
        var heardSubtitle = new Subtitle();
        new SubRip().LoadSubtitle(heardSubtitle, File.ReadAllLines(outputSrt, Encoding.UTF8).ToList(), outputSrt);
        var words = new List<SpeechToTextCheck.HeardWord>();
        foreach (var paragraph in heardSubtitle.Paragraphs)
        {
            var parts = HtmlUtil.RemoveHtmlTags(paragraph.Text ?? string.Empty, true)
                .Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            var start = paragraph.StartTime.TotalSeconds;
            var duration = Math.Max(0, paragraph.EndTime.TotalSeconds - start);
            var totalChars = parts.Sum(part => Math.Max(1, part.Length));
            foreach (var part in parts)
            {
                var length = totalChars > 0 ? duration * Math.Max(1, part.Length) / totalChars : duration / parts.Length;
                words.Add(new SpeechToTextCheck.HeardWord(part, start, start + length));
                start += length;
            }
        }
        return words;
    }

    private static SubtitleMatch FindEnglishSidecar(string media)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(media)) ?? Environment.CurrentDirectory;
        var files = EnumerateFilesSafely(folder)
            .Where(path => SubtitleExtensions.Contains(Path.GetExtension(path)));
        return FindEnglishSidecar(media, BuildEpisodeFileIndex(files));
    }

    private static SubtitleMatch FindEnglishSidecar(string media, EpisodeFileIndex subtitleIndex)
    {
        var episodeKey = GetEpisodeKey(media);
        if (episodeKey == null)
            return new SubtitleMatch(null, "media filename does not contain exactly one unambiguous SxxEyy episode key.", null, false, false);
        if (!subtitleIndex.ByEpisode.TryGetValue(episodeKey, out var matchedPaths) || matchedPaths.Count == 0)
            return new SubtitleMatch(null,
                $"No matching external SRT/ASS/SSA sidecar was found for episode key {episodeKey}. Embedded tracks are not included in this release.",
                null, false, false);

        var candidates = matchedPaths
            .Select(ParseSubtitleCandidate)
            .OrderBy(candidate => candidate.Path, NaturalPathComparer.Instance)
            .ToList();

        var english = candidates.Where(candidate => candidate.IsEnglish).ToList();
        if (english.Count > 0)
        {
            var standard = english.Where(candidate => !candidate.IsForced && !candidate.IsSdh).ToList();
            var preferred = standard.Count > 0 ? standard : english;
            if (preferred.Count == 1)
            {
                var chosen = preferred[0];
                var type = chosen.IsForced ? "English forced" : chosen.IsSdh ? "English SDH" : "English sidecar";
                return new SubtitleMatch(chosen.Path,
                    $"Matched by unique episode key {episodeKey}; {type}.",
                    chosen.LanguageTag, chosen.IsForced, chosen.IsSdh);
            }
            return new SubtitleMatch(null,
                $"Multiple equally preferred English subtitle files share episode key {episodeKey}. Refusing to guess: {string.Join("; ", preferred.Select(item => Path.GetFileName(item.Path)))}",
                null, false, false);
        }

        var untagged = candidates.Where(candidate => !candidate.IsNonEnglish && candidate.LanguageTag == null).ToList();
        if (candidates.Count == 1 && untagged.Count == 1)
        {
            var chosen = untagged[0];
            return new SubtitleMatch(chosen.Path,
                $"Matched by unique episode key {episodeKey}; unique untagged sidecar (language not verified).",
                null, false, false);
        }
        if (candidates.Any(candidate => candidate.IsNonEnglish))
            return new SubtitleMatch(null,
                $"Subtitles for episode key {episodeKey} were found, but none is verified as English. This release aligns English text to English speech.",
                null, false, false);
        return new SubtitleMatch(null,
            $"Multiple untagged subtitle candidates share episode key {episodeKey}; refusing to guess.",
            null, false, false);
    }

    private static Dictionary<string, List<string>> BuildEpisodeKeyGroups(IEnumerable<string> paths)
    {
        return paths
            .Select(path => (Path: path, Key: GetEpisodeKey(path)))
            .Where(item => item.Key != null)
            .GroupBy(item => item.Key!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Path).ToList(), StringComparer.OrdinalIgnoreCase);
    }

    private static EpisodeFileIndex BuildEpisodeFileIndex(IEnumerable<string> paths)
    {
        var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var untagged = new List<string>();
        var pathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var path in paths.Distinct(pathComparer))
        {
            var key = GetEpisodeKey(path);
            if (key == null)
            {
                untagged.Add(path);
                continue;
            }
            if (!index.TryGetValue(key, out var files))
            {
                files = new List<string>();
                index[key] = files;
            }
            files.Add(path);
        }
        return new EpisodeFileIndex(index, untagged);
    }

    // Same semantics as FRAME Cinema MKV Batch's generic episode_key(): one and only
    // one SxxEyy token, canonicalized numerically (S1E5 == S01E05). Reject malformed
    // concatenated episode tokens instead of silently picking the first one.
    private static string? GetEpisodeKey(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var matches = EpisodePattern.Matches(stem);
        if (matches.Count != 1) return null;
        var match = matches[0];
        var tail = stem[(match.Index + match.Length)..];
        if (Regex.IsMatch(tail, @"(?i)^[ ._-]*E\d{1,3}(?!\d)", RegexOptions.CultureInvariant))
            return null;
        if (!int.TryParse(match.Groups["season"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var season) ||
            !int.TryParse(match.Groups["episode"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var episode))
            return null;
        return $"S{season:00}E{episode:00}";
    }

    private static IEnumerable<string> EnumerateFilesSafely(string root)
    {
        var comparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var pending = new Stack<string>();
        var visited = new HashSet<string>(comparer);
        pending.Push(Path.GetFullPath(root));
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            string full;
            try { full = Path.GetFullPath(current); }
            catch { continue; }
            if (!visited.Add(full)) continue;
            if (string.Equals(Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                "_SubtitleSync", StringComparison.OrdinalIgnoreCase))
                continue;

            string[] files;
            try { files = Directory.GetFiles(full); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var file in files) yield return file;

            string[] directories;
            try { directories = Directory.GetDirectories(full); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var directory in directories)
            {
                try
                {
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                pending.Push(directory);
            }
        }
    }

    private sealed record ParsedSubtitleCandidate(string Path, string BaseStem, bool IsEnglish,
        bool IsNonEnglish, string? LanguageTag, bool IsForced, bool IsSdh);

    private static ParsedSubtitleCandidate ParseSubtitleCandidate(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        // Keep BaseStem for the legacy self-test/diagnostic field, but derive language
        // metadata from tokens after the episode key so spaces/underscores/hyphens work too.
        var parts = stem.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var end = parts.Length;
        var legacyForced = false;
        var legacySdh = false;
        var legacyLanguageDetected = false;
        while (end > 0)
        {
            var token = parts[end - 1];
            if (DescriptiveSuffixes.Contains(token))
            {
                legacyForced |= token.Equals("forced", StringComparison.OrdinalIgnoreCase);
                legacySdh |= token.Equals("sdh", StringComparison.OrdinalIgnoreCase) || token.Equals("cc", StringComparison.OrdinalIgnoreCase) || token.Equals("hi", StringComparison.OrdinalIgnoreCase);
                end--;
                continue;
            }
            if (!legacyLanguageDetected && (IsEnglishLanguage(token) || IsNonEnglishTag(token)))
            {
                legacyLanguageDetected = true;
                end--;
                continue;
            }
            break;
        }
        var baseStem = string.Join(".", parts.Take(end));

        var episodeMatch = EpisodePattern.Match(stem);
        var suffix = episodeMatch.Success ? stem[(episodeMatch.Index + episodeMatch.Length)..] : string.Empty;
        // Only inspect a contiguous metadata suffix at the very end of the filename.
        // Scanning every token after SxxEyy misclassifies ordinary episode-title words:
        // "It" in "When It Rains" is also the ISO-639 code "it" (Italian).
        // Short language codes therefore require an explicit dot/underscore/hyphen boundary;
        // the full word "English" is also accepted after spaces.
        var suffixTokens = EpisodeSuffixTokenPattern.Matches(suffix).Cast<Match>().ToList();
        var trailingMetadata = new List<(string Value, bool ExplicitSeparator)>();
        foreach (var suffixToken in suffixTokens)
        {
            var value = suffixToken.Value;
            var explicitSeparator = suffixToken.Index > 0 &&
                suffix[suffixToken.Index - 1] is '.' or '_' or '-';

            if (IsEnglishLanguage(value) || IsNonEnglishTag(value))
            {
                trailingMetadata.Add((value, explicitSeparator));
                continue;
            }

            var compoundParts = value.Split(new[] { '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
            // Split compounds only when every remaining component is a recognized descriptive suffix
            // (e.g. English-SDH or eng-forced), never arbitrary episode-title text.
            if (compoundParts.Length > 1 &&
                compoundParts.Skip(1).All(part => DescriptiveSuffixes.Contains(part)))
            {
                foreach (var part in compoundParts)
                    trailingMetadata.Add((part, explicitSeparator));
            }
            else
            {
                trailingMetadata.Add((value, explicitSeparator));
            }
        }

        var englishTags = new List<string>();
        var nonEnglishTags = new List<string>();
        var isForced = legacyForced;
        var isSdh = legacySdh;
        for (var i = trailingMetadata.Count - 1; i >= 0; i--)
        {
            var (token, explicitSeparator) = trailingMetadata[i];
            if (token.Equals("forced", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("sdh", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("cc", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("hi", StringComparison.OrdinalIgnoreCase))
            {
                if (!explicitSeparator) break;
                isForced |= token.Equals("forced", StringComparison.OrdinalIgnoreCase);
                isSdh |= token.Equals("sdh", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("cc", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("hi", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (IsEnglishLanguage(token) &&
                (explicitSeparator || token.Equals("English", StringComparison.OrdinalIgnoreCase)))
            {
                englishTags.Add(token);
                continue;
            }

            if (IsNonEnglishTag(token) && explicitSeparator)
            {
                nonEnglishTags.Add(token);
                continue;
            }

            // The first ordinary title/release token ends the metadata suffix.
            break;
        }

        string? languageTag = null;
        if (englishTags.Count > 0 && nonEnglishTags.Count == 0)
            languageTag = englishTags[0];
        else if (nonEnglishTags.Count > 0)
            languageTag = nonEnglishTags[0];

        return new ParsedSubtitleCandidate(path, baseStem,
            englishTags.Count > 0 && nonEnglishTags.Count == 0,
            nonEnglishTags.Count > 0 || (englishTags.Count > 0 && nonEnglishTags.Count > 0),
            languageTag, isForced, isSdh);
    }

    private static async Task<MediaProbe> ProbeAudioStreamsAsync(string ffprobe, string media, CancellationToken cancellationToken)
    {
        // Probe all streams in one pass. Audio PTS can start later or earlier than media PTS;
        // ffmpeg's ordinary WAV extraction resets the audio stream to zero, which would silently
        // shift every Parakeet/Canary timestamp. We retain the relative stream start offset.
        var json = await RunCaptureAsync(ffprobe, new[] { "-v", "error", "-show_entries",
            "stream=index,codec_type,codec_name,channels,start_time:stream_tags=language,title:stream_disposition=default,attached_pic",
            "-of", "json", media }, cancellationToken);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("streams", out var streamArray))
            throw new InvalidDataException("ffprobe returned no stream list.");

        var tracks = new List<AudioTrack>();
        var videoCandidates = new List<(int Index, double? StartTime, bool IsDefault)>();
        foreach (var stream in streamArray.EnumerateArray())
        {
            var index = stream.GetProperty("index").GetInt32();
            var codecType = stream.TryGetProperty("codec_type", out var typeElement) ? typeElement.GetString() : null;
            double? startTime = null;
            if (stream.TryGetProperty("start_time", out var startElement) &&
                TryReadFiniteNumber(startElement, out var parsedStart))
                startTime = parsedStart;

            var disposition = stream.TryGetProperty("disposition", out var dispositionElement)
                ? dispositionElement : default;
            var isDefault = disposition.ValueKind == JsonValueKind.Object &&
                disposition.TryGetProperty("default", out var defaultElement) && defaultElement.GetInt32() == 1;

            if (string.Equals(codecType, "media", StringComparison.OrdinalIgnoreCase))
            {
                var isAttachedPicture = disposition.ValueKind == JsonValueKind.Object &&
                    disposition.TryGetProperty("attached_pic", out var attachedElement) && attachedElement.GetInt32() == 1;
                if (!isAttachedPicture) videoCandidates.Add((index, startTime, isDefault));
                continue;
            }
            if (!string.Equals(codecType, "audio", StringComparison.OrdinalIgnoreCase)) continue;

            var tags = stream.TryGetProperty("tags", out var tagsElement) ? tagsElement : default;
            var language = tags.ValueKind == JsonValueKind.Object && tags.TryGetProperty("language", out var languageElement)
                ? languageElement.GetString() : null;
            var title = tags.ValueKind == JsonValueKind.Object && tags.TryGetProperty("title", out var titleElement)
                ? titleElement.GetString() : null;
            var codec = stream.TryGetProperty("codec_name", out var codecElement) ? codecElement.GetString() : null;
            int? channels = stream.TryGetProperty("channels", out var channelsElement) ? channelsElement.GetInt32() : null;
            tracks.Add(new AudioTrack(index, language, title, codec, channels, isDefault, startTime));
        }

        if (tracks.Count == 0) throw new InvalidDataException("Media source contains no audio stream.");
        var primaryVideo = videoCandidates.OrderByDescending(candidate => candidate.IsDefault)
            .ThenBy(candidate => candidate.Index).FirstOrDefault();
        double? videoStartTime = videoCandidates.Count == 0 ? null : primaryVideo.StartTime;
        return new MediaProbe(tracks, videoStartTime);
    }

    private static double? CalculateAudioOffset(double? audioStartSeconds, double? videoStartSeconds)
    {
        if (audioStartSeconds is not { } audioStart || videoStartSeconds is not { } videoStart ||
            !double.IsFinite(audioStart) || !double.IsFinite(videoStart))
            return null;
        return audioStart - videoStart;
    }

    private static double? ResolveAudioOffset(string mediaPath, double? audioStartSeconds, double? videoStartSeconds) =>
        IsMp3AudioSource(mediaPath) ? 0.0 : CalculateAudioOffset(audioStartSeconds, videoStartSeconds);

    private static bool IsMp3AudioSource(string path) =>
        string.Equals(Path.GetExtension(path), ".mp3", StringComparison.OrdinalIgnoreCase);

    private static bool IsSupportedMediaSource(string path) =>
        MediaSourceExtensions.Contains(Path.GetExtension(path));

    private static string GetMediaSourceType(string path) =>
        IsMp3AudioSource(path) ? "mp3" : "video";

    private static bool TryReadFiniteNumber(JsonElement element, out double value)
    {
        value = 0;
        if (element.ValueKind == JsonValueKind.Number)
            return element.TryGetDouble(out value) && double.IsFinite(value);
        if (element.ValueKind == JsonValueKind.String)
            return double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
        return false;
    }

    private const double WeakSpeechMatchThreshold = 0.35;
    private const double WeakSpeechDistanceSeconds = 5.0;
    private const double WeakSpeechMinimumMoveSeconds = 0.5;
    private const double SpeechMatchContextSeconds = 1.5;
    private const double ShortAlignmentSeconds = 0.48;
    private const double ShortAlignmentBaselineMinimumSeconds = 0.8;
    private const double ShortAlignmentDurationRatio = 0.55;

    private static string[] TokenizeSpeechText(string text)
    {
        var plainText = HtmlUtil.RemoveHtmlTags(text ?? string.Empty, true);
        return Regex.Matches(plainText, @"[\p{L}\p{N}]+(?:['’][\p{L}\p{N}]+)*")
            .Cast<Match>()
            .Select(match => NormalizeSpeechToken(match.Value))
            .Where(token => token.Length > 0)
            .ToArray();
    }

    private static string NormalizeSpeechToken(string value)
    {
        var normalized = value.Normalize(NormalizationForm.FormKD);
        var builder = new StringBuilder(normalized.Length);
        foreach (var character in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsLetterOrDigit(character))
                builder.Append(char.ToLowerInvariant(character));
        }
        return builder.ToString();
    }

    // Sequence matching accepts exact concatenations of 1-3 subtitle tokens and
    // 1-3 transcript tokens. This catches forms such as "Kickpuncher" / "Kick puncher"
    // without loosening the upstream fuzzy-match threshold or rewriting subtitle text.
    private static double CalculateFlexibleTokenMatchRatio(
        IReadOnlyList<string> subtitleTokens,
        IReadOnlyList<string> transcriptTokens)
    {
        if (subtitleTokens.Count == 0)
            return 0;

        var matched = new int[subtitleTokens.Count + 1, transcriptTokens.Count + 1];
        for (var i = 0; i <= subtitleTokens.Count; i++)
        {
            for (var j = 0; j <= transcriptTokens.Count; j++)
            {
                if (i > 0)
                    matched[i, j] = Math.Max(matched[i, j], matched[i - 1, j]);
                if (j > 0)
                    matched[i, j] = Math.Max(matched[i, j], matched[i, j - 1]);

                for (var subtitleCount = 1; subtitleCount <= 3 && subtitleCount <= i; subtitleCount++)
                {
                    var subtitleCombined = string.Concat(
                        subtitleTokens.Skip(i - subtitleCount).Take(subtitleCount));
                    for (var transcriptCount = 1; transcriptCount <= 3 && transcriptCount <= j; transcriptCount++)
                    {
                        var transcriptCombined = string.Concat(
                            transcriptTokens.Skip(j - transcriptCount).Take(transcriptCount));
                        if (subtitleCombined == transcriptCombined)
                        {
                            matched[i, j] = Math.Max(matched[i, j],
                                matched[i - subtitleCount, j - transcriptCount] + subtitleCount);
                        }
                    }
                }
            }
        }

        return Math.Clamp(matched[subtitleTokens.Count, transcriptTokens.Count] /
            (double)subtitleTokens.Count, 0, 1);
    }

    private static double? GetNormalizedSpeechMatchRatio(
        string subtitleText,
        IReadOnlyList<SpeechToTextCheck.HeardWord> words,
        double proposedStart,
        double proposedEnd)
    {
        var subtitleTokens = TokenizeSpeechText(subtitleText);
        if (subtitleTokens.Length == 0 || !double.IsFinite(proposedStart) ||
            !double.IsFinite(proposedEnd) || proposedEnd <= proposedStart)
            return null;

        var windowStart = Math.Max(0, proposedStart - SpeechMatchContextSeconds);
        var windowEnd = proposedEnd + SpeechMatchContextSeconds;
        var transcriptTokens = words
            .Where(word => word.EndSeconds >= windowStart && word.StartSeconds <= windowEnd)
            .Select(word => NormalizeSpeechToken(word.Word))
            .Where(token => token.Length > 0)
            .ToArray();

        return CalculateFlexibleTokenMatchRatio(subtitleTokens, transcriptTokens);
    }

    // The input is sorted by start/end. Binary search finds the first token whose
    // end reaches the cue; only that token and its immediate predecessor can be nearest.
    private static double? GetNearestSpeechDistanceSeconds(
        IReadOnlyList<SpeechToTextCheck.HeardWord> words,
        double cueStart,
        double cueEnd)
    {
        if (words.Count == 0 || !double.IsFinite(cueStart) ||
            !double.IsFinite(cueEnd) || cueEnd <= cueStart)
            return null;

        var low = 0;
        var high = words.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (words[middle].EndSeconds < cueStart)
                low = middle + 1;
            else
                high = middle;
        }

        var nearest = double.PositiveInfinity;
        if (low < words.Count)
        {
            var next = words[low];
            nearest = next.StartSeconds <= cueEnd ? 0 : Math.Max(0, next.StartSeconds - cueEnd);
        }
        if (low > 0)
        {
            var previous = words[low - 1];
            nearest = Math.Min(nearest, Math.Max(0, cueStart - previous.EndSeconds));
        }

        return double.IsFinite(nearest) ? nearest : null;
    }

    private static bool ShouldHoldWeakSpeechMove(
        double? upstreamHeardRatio,
        double? normalizedMatchRatio,
        double? nearestSpeechDistanceSeconds,
        double canaryLocalMoveSeconds,
        bool isMove,
        bool isUnconfirmed)
    {
        return isMove && !isUnconfirmed &&
               upstreamHeardRatio is { } heardRatio && heardRatio < WeakSpeechMatchThreshold &&
               (normalizedMatchRatio ?? 0) < WeakSpeechMatchThreshold &&
               nearestSpeechDistanceSeconds is { } distance && distance > WeakSpeechDistanceSeconds &&
               canaryLocalMoveSeconds >= WeakSpeechMinimumMoveSeconds;
    }

    private static bool IsShortAlignmentCandidate(
        double baselineDurationSeconds,
        double proposedDurationSeconds,
        bool isMove)
    {
        return isMove &&
               baselineDurationSeconds >= ShortAlignmentBaselineMinimumSeconds &&
               proposedDurationSeconds > 0 &&
               proposedDurationSeconds <= ShortAlignmentSeconds &&
               proposedDurationSeconds <= baselineDurationSeconds * ShortAlignmentDurationRatio;
    }

    private static SubtitleRetimer.Placement[] ApplyFinalAdvanceAndReconcile(
        IReadOnlyList<SubtitleRetimer.Line> original,
        IReadOnlyList<SubtitleRetimer.Placement> aligned,
        int advanceMilliseconds,
        bool frameMode,
        double frameRate,
        double minGapSeconds)
    {
        if (original.Count != aligned.Count)
            throw new ArgumentException("Original and aligned cue counts must match.");

        var advanceSeconds = advanceMilliseconds / 1000.0;
        var placements = aligned.Select(placement =>
        {
            var start = Math.Max(0, placement.StartSeconds - advanceSeconds);
            var end = Math.Max(start + 0.05, placement.EndSeconds - advanceSeconds);
            // The final global move applies to every cue, so every cue may give way if
            // clamping at time zero creates a new overlap at the beginning of the file.
            return new SubtitleRetimer.Placement(start, end, advanceMilliseconds != 0 || placement.CanMove);
        }).ToArray();

        if (advanceMilliseconds != 0)
            SubtitleRetimer.Settle(original, placements, minGapSeconds);

        // Frame mode must remain frame-aligned after a requested non-zero global advance too.
        // At non-integral frame shifts (e.g. 100 ms at 23.976 fps), the effective advance
        // is necessarily rounded to the nearest frame rather than leaving every cue off-grid.
        // When advance is disabled, do not perform a second snap here: the normal upstream
        // frame-mode snap has already run before this optional final stage.
        if (frameMode && advanceMilliseconds != 0)
            SubtitleRetimer.SnapToFrames(original, placements, frameRate, minGapSeconds);

        return placements;
    }

    private static string? BuildAudioOffsetFilter(double? offsetSeconds)
    {
        if (offsetSeconds == null || !double.IsFinite(offsetSeconds.Value) || Math.Abs(offsetSeconds.Value) < 0.0005)
            return null;
        var offset = offsetSeconds.Value;
        if (Math.Abs(offset) > 3600)
            throw new InvalidDataException($"Audio/media stream start offset is unusually large ({offset:0.###} seconds). Refusing to apply it automatically.");
        if (offset > 0)
        {
            // adelay uses milliseconds by default. The WAV now begins at the media timeline zero.
            var delayMilliseconds = (long)Math.Round(offset * 1000.0, MidpointRounding.AwayFromZero);
            return delayMilliseconds <= 0 ? null : $"adelay={delayMilliseconds}:all=1";
        }

        // An audio stream that starts before the picture must lose that leading interval so its
        // remaining samples are timed from the first media frame. asetpts re-bases the trimmed WAV.
        return $"atrim=start={Math.Abs(offset).ToString("0.######", CultureInfo.InvariantCulture)},asetpts=PTS-STARTPTS";
    }

    private static string? JoinWarnings(string? first, string second) =>
        string.IsNullOrWhiteSpace(first) ? second : first + " " + second;

    private static AudioDecision SelectAudioStream(IReadOnlyList<AudioTrack> tracks, int? overrideIndex)
    {
        if (overrideIndex.HasValue)
        {
            var explicitTrack = tracks.FirstOrDefault(track => track.Index == overrideIndex.Value);
            return explicitTrack == null
                ? new AudioDecision(null, "explicit-override", null, $"Audio stream index {overrideIndex.Value} does not exist in this media.")
                : new AudioDecision(explicitTrack, "explicit-override", "Audio stream was explicitly selected by command line; verify that it contains English speech.", null);
        }

        var english = tracks.Where(track => IsEnglishLanguage(track.Language)).ToList();
        if (english.Count > 0)
        {
            var nonCommentary = english.Where(track => !IsCommentaryAudio(track.Title)).ToList();
            var candidates = nonCommentary.Count > 0 ? nonCommentary : english;
            var chosen = candidates.FirstOrDefault(track => track.IsDefault) ?? candidates[0];
            var warning = nonCommentary.Count == 0
                ? "The only English-tagged audio tracks appear to be commentary or audio description; verify the selected stream."
                : candidates.Count > 1
                    ? "Multiple English-tagged main audio tracks exist; the default track (or first match) was selected. Verify the audio content."
                    : null;
            return new AudioDecision(chosen, "english-language-tag", warning, null);
        }

        var unknown = tracks.Where(track => IsUnknownLanguage(track.Language)).ToList();
        if (tracks.Count == 1)
        {
            var only = tracks[0];
            if (IsKnownNonEnglish(only.Language))
                return new AudioDecision(null, "single-track-non-english", null, $"The only audio stream is tagged '{only.Language}', not English.");
            return new AudioDecision(only, "single-audio-track", IsUnknownLanguage(only.Language) ? "Only one audio track exists but its language metadata is unknown; confirm it is English." : null, null);
        }

        if (unknown.Count == 1)
            return new AudioDecision(unknown[0], "only-unlabelled-track", "No English language tag was found. The only unlabelled audio track was selected; verify that it is English.", null);

        var defaultTrack = tracks.FirstOrDefault(track => track.IsDefault);
        if (defaultTrack != null && !IsKnownNonEnglish(defaultTrack.Language) && !IsUnknownLanguage(defaultTrack.Language))
            return new AudioDecision(defaultTrack, "default-track-fallback", "No English-tagged track was found. The container default track was selected; verify that it contains English speech.", null);

        return new AudioDecision(null, "no-verified-english-track", null,
            "No English-tagged audio track is available, and there is no safe unambiguous fallback. Tag the English track or rerun with --audio-stream-index.");
    }

    private static bool IsEnglishLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return false;
        var normalized = language.Trim().Replace('_', '-');
        return EnglishTags.Contains(normalized) || normalized.StartsWith("en-", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNonEnglishTag(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return false;
        var normalized = language.Trim().Replace('_', '-');
        if (NonEnglishTags.Contains(normalized)) return true;
        var primary = normalized.Split('-', 2)[0];
        return NonEnglishTags.Contains(primary);
    }

    // ffprobe may return any ISO-639 language code, not just the curated set used to
    // recognize subtitle filename suffixes. For audio safety, every explicit non-English,
    // non-unknown language tag is treated as non-English rather than silently accepted.
    private static bool IsKnownNonEnglish(string? language) =>
        !string.IsNullOrWhiteSpace(language) && !IsEnglishLanguage(language) && !IsUnknownLanguage(language);

    private static bool IsCommentaryAudio(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        return title.Contains("commentary", StringComparison.OrdinalIgnoreCase) ||
            title.Contains("audio description", StringComparison.OrdinalIgnoreCase) ||
            title.Contains("descriptive", StringComparison.OrdinalIgnoreCase) ||
            title.Contains("director's", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUnknownLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return true;
        var normalized = language.Trim().Replace('_', '-');
        if (UnknownLanguageTags.Contains(normalized)) return true;
        var primary = normalized.Split('-', 2)[0];
        return UnknownLanguageTags.Contains(primary);
    }

    private static string BuildParakeetCacheKey(string media, int audioStreamIndex, double? audioOffsetSeconds, Config config)
    {
        var input = string.Join("\n", new[]
        {
            "cache-schema-4-media-source-timeline",
            GetMediaSourceType(media),
            GetFileFingerprint(media),
            audioStreamIndex.ToString(CultureInfo.InvariantCulture),
            audioOffsetSeconds?.ToString("0.000000", CultureInfo.InvariantCulture) ?? "unknown-audio-offset",
            config.Language,
            GetFileFingerprint(config.ParakeetModel!),
            GetFileFingerprint(config.CrispAsr!),
            config.VadModel == null ? "no-vad" : GetFileFingerprint(config.VadModel),
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }

    private static string GetFileFingerprint(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return Path.GetFullPath(path) + "|missing";

        const int sampleBytes = 1024 * 1024;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[sampleBytes];
        var firstLength = (int)Math.Min(sampleBytes, info.Length);
        stream.ReadExactly(buffer.AsSpan(0, firstLength));
        hash.AppendData(buffer, 0, firstLength);
        if (info.Length > sampleBytes)
        {
            var tailStart = info.Length > sampleBytes * 2L ? info.Length - sampleBytes : sampleBytes;
            var tailLength = (int)Math.Min(sampleBytes, info.Length - tailStart);
            stream.Seek(tailStart, SeekOrigin.Begin);
            stream.ReadExactly(buffer.AsSpan(0, tailLength));
            hash.AppendData(buffer, 0, tailLength);
        }
        var sampleHash = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        return string.Join("|", Path.GetFullPath(path), info.Length.ToString(CultureInfo.InvariantCulture),
            info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture), sampleHash);
    }

    private static (Subtitle Subtitle, SubtitleFormat Format) LoadSubtitle(string path)
    {
        SubtitleFormat format = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".srt" => new SubRip(),
            ".ass" => new AdvancedSubStationAlpha(),
            ".ssa" => new SubStationAlpha(),
            var extension => throw new NotSupportedException("Unsupported subtitle format: " + extension),
        };
        var subtitle = new Subtitle();
        // Match Subtitle Edit's own text-loading path so legacy ANSI/UTF-16 subtitle files
        // are decoded with the same language/code-page detection instead of being forced to UTF-8.
        var sourceEncoding = LanguageAutoDetect.GetEncodingFromFile(path);
        var lines = FileUtil.ReadAllLinesShared(path, sourceEncoding).ToList();
        format.LoadSubtitle(subtitle, lines, path);
        return (subtitle, format);
    }

    private static void SaveNewSubtitle(Subtitle subtitle, SubtitleFormat format, string output, bool overwrite)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var text = format.ToText(subtitle, Path.GetFileNameWithoutExtension(output));
        var temp = output + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            File.Move(temp, output, overwrite: overwrite);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static void BackupExistingOutputs(string outputRoot, string output, string reportPath, string reviewHtmlPath)
    {
        var candidates = new[] { output, reportPath, reviewHtmlPath }.Where(File.Exists).ToList();
        if (candidates.Count == 0) return;
        var backupStamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8];
        var backupRoot = Path.Combine(outputRoot, "_backups", backupStamp);
        Directory.CreateDirectory(backupRoot);
        foreach (var existing in candidates)
        {
            var relative = Path.GetRelativePath(outputRoot, existing);
            var backup = Path.Combine(backupRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            File.Copy(existing, backup, overwrite: false);
        }
    }

    private static async Task WriteReviewHtmlAtomicAsync<T>(string path, string media, T reportData,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(new
        {
            episode = Path.GetFileName(media),
            mediaType = GetMediaSourceType(media),
            sourceMedia = media,
            report = reportData,
        }, JsonOptions);
        var encodedPayload = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
        var template = """
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>Subtitle Sync Review</title>
              <style>
                :root { color-scheme: dark; font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif; background: #11131a; color: #ececf2; }
                body { margin: 0; padding: 28px; }
                main { max-width: 1500px; margin: 0 auto; }
                h1 { margin: 0 0 8px; font-size: 25px; font-weight: 650; }
                .muted { color: #9a9eae; font-size: 13px; overflow-wrap: anywhere; }
                .summary { display: flex; flex-wrap: wrap; gap: 10px; margin: 22px 0; }
                .metric { background: #1b1e29; border: 1px solid #303444; border-radius: 10px; padding: 12px 16px; min-width: 115px; }
                .metric strong { display: block; font-size: 20px; font-variant-numeric: tabular-nums; }
                .metric span { color: #a8adbd; font-size: 12px; }
                .toolbar { display: flex; flex-wrap: wrap; gap: 10px; align-items: center; margin: 18px 0; }
                input, select { background: #1b1e29; color: #f3f3f7; border: 1px solid #42485b; border-radius: 8px; padding: 10px 12px; font: inherit; }
                input { min-width: min(360px, 100%); flex: 1; }
                .table-wrap { overflow: auto; border: 1px solid #303444; border-radius: 12px; background: #171a23; }
                table { width: 100%; border-collapse: collapse; min-width: 1150px; font-size: 13px; }
                th { position: sticky; top: 0; background: #222635; color: #c6cad6; text-align: left; font-weight: 600; white-space: nowrap; }
                th, td { padding: 11px 12px; border-bottom: 1px solid #2d3241; vertical-align: top; }
                td.time, td.number { white-space: nowrap; font-variant-numeric: tabular-nums; }
                td.caption { min-width: 240px; max-width: 440px; white-space: pre-wrap; overflow-wrap: anywhere; }
                tr.review { background: rgba(161, 112, 48, .10); }
                .status { display: inline-block; border: 1px solid #41485b; border-radius: 20px; padding: 3px 8px; white-space: nowrap; font-size: 11px; }
                .status.flagged { border-color: #9a713a; color: #f1c780; }
                .reason { color: #e8c17d; min-width: 150px; }
                .empty { padding: 28px; text-align: center; color: #a8adbd; }
                footer { color: #8f95a8; font-size: 12px; margin-top: 18px; line-height: 1.6; }
                @media (max-width: 700px) { body { padding: 16px; } h1 { font-size: 21px; } }
              </style>
            </head>
            <body>
            <main>
              <h1 id="title">Subtitle Sync Review</h1>
              <div class="muted" id="source"></div>
              <section class="summary" id="summary"></section>
              <div class="toolbar">
                <select id="filter" aria-label="Filter cues">
                  <option value="review">Needs review</option>
                  <option value="all">All cues</option>
                  <option value="changed">Changed / aligned cues</option>
                </select>
                <input id="search" type="search" placeholder="Search subtitle text, status or review reason…" aria-label="Search cues">
              </div>
              <div class="table-wrap">
                <table>
                  <thead><tr><th>#</th><th>Subtitle text</th><th>Status</th><th>Speech match</th><th>Split/merge match</th><th>Nearest speech</th><th>RoughSync Δ</th><th>Canary Δ</th><th>Original</th><th>Proposed</th><th>Applied</th><th>CPS</th><th>Review reason</th></tr></thead>
                  <tbody id="rows"></tbody>
                </table>
                <div class="empty" id="empty" hidden>No cues match this filter.</div>
              </div>
              <footer>Review aid generated locally by Subtitle Sync Center. Proposed and applied times are shown separately. Use Subtitle Edit to listen, inspect and make any manual correction before publishing. A cue without a review flag is not guaranteed to be perfect.</footer>
            </main>
            <script>
            const encodedPayload = "__PAYLOAD__";
            const bytes = Uint8Array.from(atob(encodedPayload), c => c.charCodeAt(0));
            const payload = JSON.parse(new TextDecoder().decode(bytes));
            const data = payload.report;
            const cues = data.cues || [];
            const byId = id => document.getElementById(id);
            const formatTime = seconds => {
              if (seconds === null || seconds === undefined || !Number.isFinite(Number(seconds))) return "—";
              const ms = Math.max(0, Math.round(Number(seconds) * 1000));
              const h = Math.floor(ms / 3600000);
              const m = Math.floor((ms % 3600000) / 60000);
              const s = Math.floor((ms % 60000) / 1000);
              const milli = ms % 1000;
              return String(h).padStart(2, "0") + ":" + String(m).padStart(2, "0") + ":" + String(s).padStart(2, "0") + "." + String(milli).padStart(3, "0");
            };
            const formatRatio = value => value === null || value === undefined ? "—" : (Number(value) * 100).toFixed(0) + "%";
            const formatDelta = value => value === null || value === undefined ? "—" :
              (Number(value) > 0 ? "+" : "") + Number(value).toFixed(0) + " ms";
            const formatDistance = value => value === null || value === undefined ? "—" :
              Number(value).toFixed(2) + " s";
            const addMetric = (label, value) => {
              const box = document.createElement("div"); box.className = "metric";
              const strong = document.createElement("strong"); strong.textContent = String(value);
              const span = document.createElement("span"); span.textContent = label;
              box.append(strong, span); byId("summary").append(box);
            };
            byId("title").textContent = payload.episode;
            byId("source").textContent = "Source media (" + payload.mediaType + "): " + payload.sourceMedia;
            const flagged = cues.filter(c => (c.reviewReasons || []).length > 0).length;
            addMetric("Total cues", cues.length);
            addMetric("Changed cues", data.changedLines ?? 0);
            addMetric("Needs review", flagged);
            addMetric("Aligner failed", data.failedLines ?? 0);
            const cell = (row, className, value) => {
              const td = document.createElement("td"); if (className) td.className = className;
              td.textContent = value === null || value === undefined || value === "" ? "—" : String(value);
              row.append(td); return td;
            };
            function render() {
              const filter = byId("filter").value;
              const query = byId("search").value.trim().toLocaleLowerCase();
              const visible = cues.filter(c => {
                const reasons = c.reviewReasons || [];
                if (filter === "review" && reasons.length === 0) return false;
                if (filter === "changed" && !c.defaultApply) return false;
                const haystack = [c.text, c.status, ...reasons].join(" ").toLocaleLowerCase();
                return !query || haystack.includes(query);
              });
              const body = byId("rows"); body.replaceChildren();
              for (const cue of visible) {
                const tr = document.createElement("tr");
                if ((cue.reviewReasons || []).length) tr.className = "review";
                cell(tr, "number", cue.line);
                cell(tr, "caption", cue.text);
                const status = cell(tr, "", "");
                const badge = document.createElement("span");
                badge.className = "status" + ((cue.reviewReasons || []).length ? " flagged" : "");
                badge.textContent = cue.status; status.append(badge);
                cell(tr, "number", formatRatio(cue.heardRatio));
                cell(tr, "number", formatRatio(cue.normalizedSpeechMatchRatio));
                cell(tr, "number", formatDistance(cue.nearestSpeechWordDistanceSeconds));
                cell(tr, "number", formatDelta(cue.roughSyncBaselineStartDeltaMilliseconds));
                cell(tr, "number", formatDelta(cue.canaryLocalStartDeltaMilliseconds));
                cell(tr, "time", formatTime(cue.originalStart) + " → " + formatTime(cue.originalEnd));
                cell(tr, "time", formatTime(cue.proposedStart) + " → " + formatTime(cue.proposedEnd));
                cell(tr, "time", formatTime(cue.appliedStart) + " → " + formatTime(cue.appliedEnd));
                cell(tr, "number", cue.charactersPerSecond == null ? "—" : Number(cue.charactersPerSecond).toFixed(1));
                cell(tr, "reason", (cue.reviewReasons || []).join(", "));
                body.append(tr);
              }
              byId("empty").hidden = visible.length !== 0;
            }
            byId("filter").addEventListener("change", render);
            byId("search").addEventListener("input", render);
            byId("filter").value = "review";
            render();
            </script>
            </body>
            </html>
            """;
        var html = template.Replace("__PAYLOAD__", encodedPayload, StringComparison.Ordinal);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temp, html, new UTF8Encoding(false), cancellationToken);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static async Task WriteJsonAtomicAsync<T>(string path, T data, CancellationToken cancellationToken)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(data, JsonOptions), new UTF8Encoding(false), cancellationToken);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static async Task CopyFileAtomicAsync(string source, string destination, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = destination + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true))
                await input.CopyToAsync(output, cancellationToken);
            File.Move(temp, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static void WriteBatchReport(string outputRoot, List<EpisodeReport> reports, int processedLimit,
        int processableCount, Config config)
    {
        var path = Path.Combine(outputRoot, "batch-report.json");
        var data = new
        {
            schemaVersion = 6,
            application = $"Subtitle Sync Center v{Version}",
            basedOn = $"Subtitle Edit {UpstreamVersion} Improve Time Codes GUI algorithms",
            generatedAtUtc = DateTimeOffset.UtcNow,
            run = new
            {
                processableEpisodes = processableCount,
                episodeLimit = processedLimit,
                advanceMilliseconds = config.AdvanceMilliseconds,
                maxShiftSeconds = config.MaxShiftSeconds,
                adjustStart = config.AdjustStart,
                adjustEnd = config.AdjustEnd,
                frameMode = Nikse.SubtitleEdit.Logic.Config.Se.Settings.General.UseFrameMode,
                frameRate = Nikse.SubtitleEdit.Logic.Config.Se.Settings.General.CurrentFrameRate,
                minGapMilliseconds = config.MinGapMilliseconds,
                minDurationMilliseconds = config.MinDurationMilliseconds,
                maxDurationMilliseconds = config.MaxDurationMilliseconds,
                optimalCharactersPerSecond = config.OptimalCharactersPerSecond,
                maximumCharactersPerSecond = config.MaximumCharactersPerSecond,
                overwrite = config.Overwrite,
                cacheEnabled = !config.NoCache,
                subtitleRoot = config.SubtitleRoot ?? config.Root,
                mediaSources = "Video containers plus standalone MP3 files; each source must have one unique SxxEyy key. Cross-type duplicate episode sources are blocked.",
            subtitleMatching = "unique SxxEyy episode-key matching; full basenames may differ",
            },
            note = "Original media/subtitles are read-only. Existing generated outputs are skipped unless --overwrite is used; overwritten outputs are backed up. Only Parakeet word-level SRT transcripts are cached.",
            episodes = reports,
        };
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(data, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static EpisodeStatusCounts CountEpisodeStatuses(IEnumerable<string> statuses)
    {
        var values = statuses.ToArray();
        int Count(string status) => values.Count(value =>
            string.Equals(value, status, StringComparison.OrdinalIgnoreCase));

        return new EpisodeStatusCounts(
            Count("completed"),
            Count("completed_with_review"),
            Count("error"),
            Count("skipped"),
            Count("blocked"),
            Count("not_selected"),
            Count("cancelled"),
            Count("pending"));
    }

    private static void PrintBatchSummary(
        IReadOnlyCollection<EpisodeReport> reports,
        int selectedEpisodes,
        int processableEpisodes,
        bool interrupted = false)
    {
        var counts = CountEpisodeStatuses(reports.Select(report => report.Status));
        var attempted = counts.Successful + counts.Failed + counts.Skipped + counts.Cancelled;
        var totalCues = reports.Sum(report => report.SubtitleLines);
        var changedCues = reports.Sum(report => report.ChangedLines);
        var reviewCues = reports.Sum(report => report.ReviewLines);
        var failedCues = reports.Sum(report => report.FailedLines);

        Console.WriteLine();
        Console.WriteLine("============== 批次結果總結 ==============");
        Console.WriteLine($"本次選取：{selectedEpisodes} / {processableEpisodes} 集可處理影片");
        Console.WriteLine($"成功：{counts.Successful} 集（無待複核 {counts.Completed}，完成但需複核 {counts.CompletedWithReview}）");
        Console.WriteLine($"失敗：{counts.Failed} 集");
        Console.WriteLine($"跳過：{counts.Skipped} 集（已有輸出）");
        Console.WriteLine($"預檢封鎖：{counts.Blocked} 集");
        Console.WriteLine($"未選入本次批次：{counts.NotSelected} 集");
        if (counts.Cancelled > 0 || counts.Pending > 0 || interrupted)
        {
            Console.WriteLine($"已取消：{counts.Cancelled} 集；尚未開始：{counts.Pending} 集");
        }
        Console.WriteLine($"本次已結束／中斷：{attempted} / {selectedEpisodes} 集");
        Console.WriteLine($"字幕行統計：載入 {totalCues}，時間有變更 {changedCues}，需人工複核 {reviewCues}，對齊失敗 {failedCues}");
        if (reviewCues > 0 || failedCues > 0)
            Console.WriteLine("注意：需人工複核與單行對齊失敗是字幕行級統計，不等於整集處理失敗，兩者可能重疊。");
        if (interrupted)
            Console.WriteLine("批次因取消而中斷；尚未開始的集數會保留在 batch-report.json，之後可重新執行。");
        Console.WriteLine("==========================================");
    }

    private static bool IsUnderDirectory(string file, string directory)
    {
        var fullFile = Path.GetFullPath(file).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullDirectory = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        // Default macOS APFS volumes are case-insensitive even though .NET's path comparer
        // is ordinal. Do not recurse into generated output just because its folder casing differs.
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return fullFile.StartsWith(fullDirectory, comparison);
    }

    private static string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var folders = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Concat(new[] { "/opt/homebrew/bin", "/usr/local/bin", "/opt/homebrew/sbin", "/usr/local/sbin" })
            .Distinct(StringComparer.Ordinal);
        foreach (var folder in folders)
        {
            var candidate = Path.Combine(folder.Trim('"'), name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static async Task RunCheckedAsync(string executable, IEnumerable<string> arguments,
        CancellationToken cancellationToken, Action<string>? log = null)
    {
        var result = await RunProcessAsync(executable, arguments, cancellationToken, log);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(executable)} failed (exit {result.ExitCode}): {Tail(result.StandardError)}");
    }

    private static async Task<string> RunCaptureAsync(string executable, IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var result = await RunProcessAsync(executable, arguments, cancellationToken);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(executable)} failed (exit {result.ExitCode}): {Tail(result.StandardError)}");
        return result.StandardOutput;
    }

    private static async Task<ProcessResult> RunProcessAsync(string executable, IEnumerable<string> arguments,
        CancellationToken cancellationToken, Action<string>? onOutput = null)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start " + executable);
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var stdoutTask = DrainLinesAsync(process.StandardOutput, stdout, onOutput);
        var stderrTask = DrainLinesAsync(process.StandardError, stderr, onOutput);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await Task.WhenAll(stdoutTask, stderrTask);
            throw;
        }
        await Task.WhenAll(stdoutTask, stderrTask);
        return new ProcessResult(process.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private static async Task DrainLinesAsync(StreamReader reader, StringBuilder buffer, Action<string>? callback)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            lock (buffer)
            {
                if (buffer.Length < 65536)
                    buffer.AppendLine(line.Length > 4000 ? line[..4000] + "…" : line);
            }
            try { callback?.Invoke(line); }
            catch (IOException) { /* A log disk error must not stop draining the child-process pipe. */ }
            catch (UnauthorizedAccessException) { /* Logging is best-effort; keep the child process flowing. */ }
        }
    }

    private static string Tail(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "(no diagnostic output)";
        var lines = value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(" | ", lines.TakeLast(8));
    }

    private static string SafeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var safe = new string(value.Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(safe) ? "episode" : safe;
    }

    private static int RunSelfTests()
    {
        var tests = new List<(string Name, Action Test)>
        {
            ("Split/merged transcript tokens are recognized without changing subtitle text", TestSplitMergeSpeechMatch),
            ("Nearest transcript-word distance is measured against cue timing", TestNearestSpeechDistance),
            ("Weak speech evidence holds only large unconfirmed-by-ASR moves", TestWeakSpeechEvidenceGate),
            ("Suspicious short alignments are flagged without forcing duration changes", TestShortAlignmentCandidate),
            ("SpeechOnset restores a late start", TestSpeechOnsetLateStart),
            ("SpeechOnset moves an early start forward", TestSpeechOnsetEarlyStart),
            ("SpeechOnset keeps a quiet consonant lead-in", TestSpeechOnsetQuietLeadIn),
            ("SpeechOnset ignores an isolated click", TestSpeechOnsetIgnoresClick),
            ("SpeechOnset bridges a short stop-consonant dip", TestSpeechOnsetShortDip),
            ("SpeechOnset voice-end respects pauses", TestSpeechOnsetVoiceEnd),
            ("SpeechOnset respects the previous-speech boundary", TestSpeechOnsetPreviousSpeechGuard),
            ("SpeechOnset leaves continuous speech unchanged", TestSpeechOnsetContinuousSpeechGuard),
            ("English locale suffix", () => AssertCandidate("Show.S01E01.en-US.srt", "Show.S01E01", true, false, false, false, "en-US")),
            ("Regional English locale suffix", () => AssertCandidate("Show.S01E01.en-AU.srt", "Show.S01E01", true, false, false, false, "en-AU")),
            ("English SDH suffix", () => AssertCandidate("Show.S01E02.eng.sdh.srt", "Show.S01E02", true, false, false, true, "eng")),
            ("Forced English suffix", () => AssertCandidate("Show.S01E03.en.forced.srt", "Show.S01E03", true, false, true, false, "en")),
            ("Hearing-impaired suffix", () => AssertCandidate("Show.S01E03.en.hi.srt", "Show.S01E03", true, false, false, true, "en")),
            ("Non-English locale suffix", () => AssertCandidate("Show.S01E04.zh-Hant.srt", "Show.S01E04", false, true, false, false, "zh-Hant")),
            ("Standard English sidecar is preferred over forced and SDH", TestPreferStandardEnglishSidecar),
            ("Common subtitle subfolders are searched", TestCommonSubtitleFolder),
            ("Episode key is extracted from a full release filename", TestEpisodeKeyFromReleaseFilename),
            ("Episode key normalizes season and episode numbers", TestEpisodeKeyNormalization),
            ("Duplicate media episode keys are detected", TestDuplicateVideoEpisodeKeys),
            ("Multiple or malformed episode identifiers are rejected", TestAmbiguousEpisodeKeyRejected),
            ("Different media and subtitle basenames match by episode key", TestDifferentBasenamesMatchByEpisodeKey),
            ("Subtitle language suffix after spaces or underscores is recognized", TestEpisodeKeyLanguageSuffixSeparators),
            ("Episode-title words that resemble language codes do not override a trailing English tag", TestTitleWordsDoNotOverrideTrailingEnglishTag),
            ("Non-English sidecar does not block a unique English episode match", TestEnglishChosenAmongEpisodeCandidates),
            ("Duplicate English sidecars with the same episode key are blocked", TestDuplicateEpisodeSubtitleCandidates),
            ("Untagged subtitles match only when unique for an episode", TestUniqueUntaggedEpisodeSubtitle),
            ("Separate subtitle-root retry is offered only when no sidecar exists", TestSeparateSubtitleRootRetry),
            ("Multiple standard English sidecars are blocked", TestAmbiguousEnglishSidecars),
            ("A unique untagged sidecar is explicitly marked unverified", TestUniqueUntaggedSidecar),
            ("A non-English sidecar is not selected", TestNonEnglishSidecarBlocked),
            ("English audio wins over default non-English", TestEnglishAudioSelection),
            ("Main English audio is preferred over commentary", TestMainEnglishAudioPreferred),
            ("Multiple English main tracks require review", TestMultipleEnglishTracksWarn),
            ("Regional English audio tags are accepted", TestRegionalEnglishAudioSelection),
            ("Single unlabelled audio track is explicitly warned", TestSingleUnknownAudioSelection),
            ("Undetermined audio language is explicitly warned", TestUndeterminedAudioLanguage),
            ("Ambiguous unlabelled audio tracks are blocked", TestAmbiguousAudioSelection),
            ("Known non-English-only track is blocked", TestNonEnglishOnlyAudioSelection),
            ("Video containers and MP3 are supported media source types", TestMediaSourceClassification),
            ("MP3 uses its own decoded audio timeline from zero", TestMp3AudioTimelineStartsAtZero),
            ("MP3 media files pair with English sidecar subtitles by episode key", TestMp3PairsWithEnglishSidecar),
            ("Video and MP3 sources with the same episode key are blocked as duplicates", TestCrossTypeDuplicateMediaEpisodeKeys),
            ("Audio/video offset uses the selected audio start minus video start", TestAudioOffsetCalculation),
            ("FFprobe numeric and string start-time fields are parsed", TestFiniteNumberParsing),
            ("Missing audio/media start time remains unknown", TestUnknownAudioOffset),
            ("Positive audio start offset is preserved with silence", TestPositiveAudioOffsetFilter),
            ("Negative audio start offset is trimmed to media zero", TestNegativeAudioOffsetFilter),
            ("Zero or unknown audio offset needs no filter", TestNoAudioOffsetFilter),
            ("Extreme audio offsets are refused", TestExtremeAudioOffsetRefused),
            ("Subtitle Edit frame-mode snapping is preserved", TestFrameSnapping),
            ("Global advance does not leave a new overlap at time zero", TestGlobalAdvanceOverlap),
            ("Global advance remains frame-aligned in frame mode", TestGlobalAdvanceFrameMode),
            ("Disabled global advance preserves aligned timestamps", TestGlobalAdvanceDisabled),
            ("Batch summary separates successful, failed, skipped and review episodes", TestBatchSummaryCounts),
            ("Natural episode ordering", TestNaturalSort),
        };

        Console.WriteLine($"Subtitle Sync Center v{Version} self-test");
        var failures = 0;
        foreach (var test in tests)
        {
            try
            {
                test.Test();
                Console.WriteLine("PASS  " + test.Name);
            }
            catch (Exception exception)
            {
                failures++;
                Console.WriteLine("FAIL  " + test.Name + ": " + exception.Message);
            }
        }
        Console.WriteLine($"\n{tests.Count - failures}/{tests.Count} tests passed.");
        return failures == 0 ? 0 : 10;
    }

    private static void AssertCandidate(string fileName, string expectedBase, bool english, bool nonEnglish,
        bool forced, bool sdh, string? languageTag)
    {
        var candidate = ParseSubtitleCandidate(fileName);
        var baseName = expectedBase;
        if (!candidate.BaseStem.Equals(baseName, StringComparison.Ordinal)) throw new InvalidOperationException($"Expected base '{baseName}', got '{candidate.BaseStem}'.");
        if (candidate.IsEnglish != english || candidate.IsNonEnglish != nonEnglish ||
            candidate.IsForced != forced || candidate.IsSdh != sdh)
            throw new InvalidOperationException("Language/forced/SDH flags do not match expected values.");
        if (languageTag != null && !string.Equals(candidate.LanguageTag, languageTag, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Expected language tag '{languageTag}', got '{candidate.LanguageTag}'.");
    }

    private static void WithTemporaryDirectory(Action<string> action)
    {
        var folder = Path.Combine(Path.GetTempPath(), "subtitle-sync-center-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try { action(folder); }
        finally
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void CreateSidecars(string folder, params string[] names)
    {
        foreach (var name in names)
            File.WriteAllText(Path.Combine(folder, name), "1\n00:00:01,000 --> 00:00:02,000\nTest\n", Encoding.UTF8);
    }

    private static void TestEpisodeKeyFromReleaseFilename()
    {
        var key = GetEpisodeKey("Community.S01E15.1080p.BluRay.x265-GROUP.mp4");
        if (key != "S01E15") throw new InvalidOperationException($"Expected S01E15, got {key ?? "null"}.");
    }

    private static void TestEpisodeKeyNormalization()
    {
        if (GetEpisodeKey("Show.S1E5.mkv") != "S01E05" || GetEpisodeKey("Show.S01_E015.en.srt") != "S01E15")
            throw new InvalidOperationException("Episode identifiers were not normalized consistently.");
    }

    private static void TestDuplicateVideoEpisodeKeys()
    {
        var index = BuildEpisodeKeyGroups(new[]
        {
            "Videos/Show.S01E05.1080p.WEB-DL.mkv",
            "Alternate/Show.S01E05.2160p.BluRay.mkv",
        });
        if (!index.TryGetValue("S01E05", out var matches) || matches.Count != 2)
            throw new InvalidOperationException("Duplicate releases for one episode were not kept together for safe blocking.");
    }

    private static void TestAmbiguousEpisodeKeyRejected()
    {
        if (GetEpisodeKey("Show.S01E01.S01E02.mkv") != null || GetEpisodeKey("Show.S01E01E02.mkv") != null ||
            GetEpisodeKey("Show.1080p.mkv") != null)
            throw new InvalidOperationException("An ambiguous/missing episode identifier was accepted.");
    }

    private static void TestDifferentBasenamesMatchByEpisodeKey()
    {
        WithTemporaryDirectory(folder =>
        {
            var videoFolder = Path.Combine(folder, "Videos");
            var subtitleFolder = Path.Combine(folder, "English");
            Directory.CreateDirectory(videoFolder);
            Directory.CreateDirectory(subtitleFolder);
            var media = Path.Combine(videoFolder, "Community.S01E15.1080p.BluRay.x265-GROUP.mp4");
            var subtitle = Path.Combine(subtitleFolder, "Community.S01E15.en.srt");
            File.WriteAllBytes(media, Array.Empty<byte>());
            File.WriteAllText(subtitle, "1\n00:00:01,000 --> 00:00:02,000\nHello\n", Encoding.UTF8);
            var index = BuildEpisodeFileIndex(new[] { subtitle });
            var match = FindEnglishSidecar(media, index);
            if (match.Path != subtitle || !match.Reason.Contains("S01E15", StringComparison.Ordinal))
                throw new InvalidOperationException("Different basenames with the same episode key did not match.");
        });
    }

    private static void TestEpisodeKeyLanguageSuffixSeparators()
    {
        var candidate = ParseSubtitleCandidate("Community.S01E15 English.srt");
        if (!candidate.IsEnglish || candidate.IsNonEnglish || candidate.LanguageTag != "English" ||
            candidate.IsForced || candidate.IsSdh)
            throw new InvalidOperationException("English subtitle metadata fields were not parsed into their declared positions.");
        candidate = ParseSubtitleCandidate("Community.S01E15_en-US.srt");
        if (!candidate.IsEnglish || candidate.LanguageTag != "en-US")
            throw new InvalidOperationException("A regional English suffix separated by an underscore was not recognized.");
        candidate = ParseSubtitleCandidate("Community.S01E15-English-SDH.srt");
        if (!candidate.IsEnglish || candidate.IsNonEnglish || candidate.LanguageTag != "English" ||
            candidate.IsForced || !candidate.IsSdh)
            throw new InvalidOperationException("A hyphen-separated English SDH suffix was not classified into the correct metadata fields.");
        candidate = ParseSubtitleCandidate("Community.S01E15.en.forced.srt");
        if (!candidate.IsEnglish || candidate.IsNonEnglish || candidate.LanguageTag != "en" ||
            !candidate.IsForced || candidate.IsSdh)
            throw new InvalidOperationException("Forced English metadata fields were not parsed correctly.");
    }

    private static void TestTitleWordsDoNotOverrideTrailingEnglishTag()
    {
        const string basename = "30 Rock (2005) - S05E02 - When It Rains, It Pours (1080p BluRay x265 Silence)";
        var untagged = ParseSubtitleCandidate(basename + ".srt");
        if (untagged.IsNonEnglish || untagged.LanguageTag != null)
            throw new InvalidOperationException("The episode-title word It was incorrectly treated as an Italian language tag.");

        WithTemporaryDirectory(folder =>
        {
            var media = Path.Combine(folder, basename + ".mkv");
            var subtitle = Path.Combine(folder, basename + ".en.srt");
            File.WriteAllBytes(media, Array.Empty<byte>());
            CreateSidecars(folder, Path.GetFileName(subtitle));
            var match = FindEnglishSidecar(media);
            if (match.Path != subtitle || match.LanguageTag != "en")
                throw new InvalidOperationException("The exact 30 Rock S05E02 English sidecar was not selected.");
        });
    }
    private static void TestEnglishChosenAmongEpisodeCandidates()
    {
        WithTemporaryDirectory(folder =>
        {
            var english = Path.Combine(folder, "Community.S01E15.en.srt");
            var chinese = Path.Combine(folder, "Community.S01E15.zh-Hant.srt");
            File.WriteAllText(english, "", Encoding.UTF8);
            File.WriteAllText(chinese, "", Encoding.UTF8);
            var index = BuildEpisodeFileIndex(new[] { chinese, english });
            var match = FindEnglishSidecar(Path.Combine(folder, "Community.S01E15.1080p.mkv"), index);
            if (match.Path != english)
                throw new InvalidOperationException("The unique English subtitle was not selected from the episode candidates.");
        });
    }

    private static void TestDuplicateEpisodeSubtitleCandidates()
    {
        WithTemporaryDirectory(folder =>
        {
            var first = Path.Combine(folder, "Community.S01E15.en.srt");
            var second = Path.Combine(folder, "Alt.Release.S01E15.eng.srt");
            File.WriteAllText(first, "", Encoding.UTF8);
            File.WriteAllText(second, "", Encoding.UTF8);
            var index = BuildEpisodeFileIndex(new[] { first, second });
            var match = FindEnglishSidecar(Path.Combine(folder, "Community.S01E15.mp4"), index);
            if (match.Path != null || !match.Reason.Contains("Multiple", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Duplicate standard English episode candidates must be blocked.");
        });
    }

    private static void TestUniqueUntaggedEpisodeSubtitle()
    {
        WithTemporaryDirectory(folder =>
        {
            var subtitle = Path.Combine(folder, "Community.S01E15.srt");
            File.WriteAllText(subtitle, "", Encoding.UTF8);
            var index = BuildEpisodeFileIndex(new[] { subtitle });
            var match = FindEnglishSidecar(Path.Combine(folder, "Community.S01E15.1080p.mp4"), index);
            if (match.Path != subtitle || !match.Reason.Contains("not verified", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unique untagged episode subtitle should be selected with a warning.");
        });
    }

    private static void TestSeparateSubtitleRootRetry()
    {
        var missing = new EpisodePlan("Show.S01E01.1080p.mkv", null, "", null, false, false,
            null, "none", null, "No matching external SRT/ASS/SSA sidecar was found for episode key S01E01.");
        var ambiguous = new EpisodePlan("Show.S01E01.1080p.mkv", null, "", null, false, false,
            null, "none", null, "Multiple equally preferred English subtitle files share episode key S01E01.");
        var nonEnglish = new EpisodePlan("Show.S01E01.1080p.mkv", null, "", null, false, false,
            null, "none", null, "Subtitles for episode key S01E01 were found, but none is verified as English.");
        var unkeyed = new EpisodePlan("Show.mkv", null, "", null, false, false,
            null, "none", null, "No matching external SRT/ASS/SSA sidecar was found.");
        if (!CanRetryWithSeparateSubtitleRoot(missing) || CanRetryWithSeparateSubtitleRoot(ambiguous) ||
            CanRetryWithSeparateSubtitleRoot(nonEnglish) || CanRetryWithSeparateSubtitleRoot(unkeyed))
            throw new InvalidOperationException("Separate-root retry must be offered only for a valid episode with no indexed sidecar.");
    }

    private static void TestPreferStandardEnglishSidecar()
    {
        WithTemporaryDirectory(folder =>
        {
            CreateSidecars(folder, "Show.S01E01.en.srt", "Show.S01E01.eng.sdh.srt", "Show.S01E01.en.forced.srt");
            var match = FindEnglishSidecar(Path.Combine(folder, "Show.S01E01.mkv"));
            if (Path.GetFileName(match.Path) != "Show.S01E01.en.srt")
                throw new InvalidOperationException("The ordinary English sidecar was not preferred.");
        });
    }

    private static void TestCommonSubtitleFolder()
    {
        WithTemporaryDirectory(folder =>
        {
            var subtitleFolder = Path.Combine(folder, "Subs");
            Directory.CreateDirectory(subtitleFolder);
            CreateSidecars(subtitleFolder, "Show.S01E02.en.srt");
            var match = FindEnglishSidecar(Path.Combine(folder, "Show.S01E02.mkv"));
            if (match.Path == null || !match.Path.StartsWith(subtitleFolder, StringComparison.Ordinal))
                throw new InvalidOperationException("A matching English sidecar in a common subtitle subfolder was not found.");
        });
    }

    private static void TestAmbiguousEnglishSidecars()
    {
        WithTemporaryDirectory(folder =>
        {
            CreateSidecars(folder, "Show.S01E02.en.srt", "Show.S01E02.eng.srt");
            var match = FindEnglishSidecar(Path.Combine(folder, "Show.S01E02.mkv"));
            if (match.Path != null || !match.Reason.Contains("Multiple", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Ambiguous English sidecars must not be guessed.");
        });
    }

    private static void TestUniqueUntaggedSidecar()
    {
        WithTemporaryDirectory(folder =>
        {
            CreateSidecars(folder, "Show.S01E03.srt");
            var match = FindEnglishSidecar(Path.Combine(folder, "Show.S01E03.mkv"));
            if (Path.GetFileName(match.Path) != "Show.S01E03.srt" ||
                !match.Reason.Contains("not verified", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unique untagged sidecar must be selected only with an explicit warning.");
        });
    }

    private static void TestNonEnglishSidecarBlocked()
    {
        WithTemporaryDirectory(folder =>
        {
            CreateSidecars(folder, "Show.S01E04.zh-Hant.srt");
            var match = FindEnglishSidecar(Path.Combine(folder, "Show.S01E04.mkv"));
            if (match.Path != null)
                throw new InvalidOperationException("A non-English sidecar must not be selected for English alignment.");
        });
    }

    private static void TestMainEnglishAudioPreferred()
    {
        var tracks = new[]
        {
            new AudioTrack(0, "eng", "English Commentary", "aac", 2, true),
            new AudioTrack(1, "eng", "English Main", "aac", 6, false),
        };
        var decision = SelectAudioStream(tracks, null);
        if (decision.Track?.Index != 1 || decision.Warning != null)
            throw new InvalidOperationException("Main English audio was not preferred over commentary.");
    }

    private static void TestMultipleEnglishTracksWarn()
    {
        var tracks = new[]
        {
            new AudioTrack(0, "eng", "English Main", "aac", 2, true),
            new AudioTrack(1, "eng", "English Alternate", "ac3", 6, false),
        };
        var decision = SelectAudioStream(tracks, null);
        if (decision.Track?.Index != 0 || decision.Warning == null)
            throw new InvalidOperationException("Multiple English main tracks must be marked for review.");
    }

    private static void TestRegionalEnglishAudioSelection()
    {
        var decision = SelectAudioStream(new[] { new AudioTrack(4, "en-AU", "English", "aac", 2, true) }, null);
        if (decision.Track?.Index != 4 || decision.Warning != null)
            throw new InvalidOperationException("A regional English audio language tag was not recognized.");
    }

    private static void TestEnglishAudioSelection()
    {
        var tracks = new[]
        {
            new AudioTrack(1, "jpn", "Japanese", "aac", 2, true),
            new AudioTrack(2, "eng", "English", "aac", 2, false),
        };
        var decision = SelectAudioStream(tracks, null);
        if (decision.Track?.Index != 2 || decision.Method != "english-language-tag")
            throw new InvalidOperationException("English stream was not selected.");
    }

    private static void TestSingleUnknownAudioSelection()
    {
        var decision = SelectAudioStream(new[] { new AudioTrack(0, null, null, "aac", 2, true) }, null);
        if (decision.Track?.Index != 0 || decision.Warning == null)
            throw new InvalidOperationException("Single unknown stream must be selected with a warning.");
    }

    private static void TestUndeterminedAudioLanguage()
    {
        var decisions = new[] { "und", "und-US", "zxx" }
            .Select(tag => SelectAudioStream(new[] { new AudioTrack(0, tag, "Track 1", "aac", 2, true) }, null))
            .ToArray();
        if (decisions.Any(decision => decision.Track?.Index != 0 || decision.Warning == null))
            throw new InvalidOperationException("Undetermined language tags must be treated as unknown and warned.");
    }

    private static void TestAmbiguousAudioSelection()
    {
        var tracks = new[]
        {
            new AudioTrack(0, null, null, "aac", 2, false),
            new AudioTrack(1, null, null, "ac3", 6, false),
        };
        var decision = SelectAudioStream(tracks, null);
        if (decision.Track != null || decision.Error == null)
            throw new InvalidOperationException("Ambiguous unknown streams must be blocked.");
    }

    private static void TestNonEnglishOnlyAudioSelection()
    {
        foreach (var tag in new[] { "jpn", "nld", "nl", "sv" })
        {
            var decision = SelectAudioStream(new[] { new AudioTrack(0, tag, "Track 1", "aac", 2, true) }, null);
            if (decision.Track != null || decision.Error == null)
                throw new InvalidOperationException($"A known non-English-only track ({tag}) must be blocked.");
        }
    }

    private static void TestMediaSourceClassification()
    {
        if (!IsSupportedMediaSource("Show.S01E01.mkv") ||
            !IsSupportedMediaSource("Show.S01E01.MP3") ||
            IsSupportedMediaSource("Show.S01E01.m4a") ||
            GetMediaSourceType("Show.S01E01.MP3") != "mp3" ||
            GetMediaSourceType("Show.S01E01.mkv") != "video")
            throw new InvalidOperationException("Supported video/MP3 source classification is incorrect.");
    }

    private static void TestMp3AudioTimelineStartsAtZero()
    {
        if (ResolveAudioOffset("Show.S01E01.mp3", null, null) != 0.0 ||
            ResolveAudioOffset("Show.S01E01.mp3", 0.125, null) != 0.0 ||
            ResolveAudioOffset("Show.S01E01.mkv", 1.5, 0.0) != 1.5 ||
            ResolveAudioOffset("Show.S01E01.mkv", null, 0.0) != null)
            throw new InvalidOperationException("MP3 must use its own zero-based timeline while video sources preserve A/V start offsets.");
    }

    private static void TestMp3PairsWithEnglishSidecar()
    {
        WithTemporaryDirectory(folder =>
        {
            var media = Path.Combine(folder, "Show.S01E01.mp3");
            var subtitle = Path.Combine(folder, "Show.S01E01.en.srt");
            File.WriteAllBytes(media, Array.Empty<byte>());
            File.WriteAllText(subtitle, "1\n00:00:01,000 --> 00:00:02,000\nHello\n", Encoding.UTF8);
            var match = FindEnglishSidecar(media, BuildEpisodeFileIndex(new[] { subtitle }));
            if (match.Path != subtitle || match.LanguageTag != "en")
                throw new InvalidOperationException("An MP3 audio-only source did not match its English sidecar by episode key.");
        });
    }

    private static void TestCrossTypeDuplicateMediaEpisodeKeys()
    {
        var index = BuildEpisodeKeyGroups(new[]
        {
            "Audio/Show.S01E01.mp3",
            "Video/Show.S01E01.mkv",
        });
        if (!index.TryGetValue("S01E01", out var matches) || matches.Count != 2)
            throw new InvalidOperationException("A video and MP3 source sharing one episode key must be detected as ambiguous.");
    }

    private static void TestAudioOffsetCalculation()
    {
        if (CalculateAudioOffset(1.5, 0.0) != 1.5 || CalculateAudioOffset(0.0, 1.5) != -1.5)
            throw new InvalidOperationException("Audio/video start offset must be audio start minus video start.");
    }

    private static void TestFiniteNumberParsing()
    {
        using var document = JsonDocument.Parse("[1.25, \"-0.75\", \"N/A\"]");
        if (!TryReadFiniteNumber(document.RootElement[0], out var numeric) || Math.Abs(numeric - 1.25) > 0.000001 ||
            !TryReadFiniteNumber(document.RootElement[1], out var textual) || Math.Abs(textual + 0.75) > 0.000001 ||
            TryReadFiniteNumber(document.RootElement[2], out _))
            throw new InvalidOperationException("FFprobe start-time fields should accept finite JSON numbers or strings only.");
    }

    private static void TestUnknownAudioOffset()
    {
        if (CalculateAudioOffset(null, 0) != null || CalculateAudioOffset(0, null) != null ||
            CalculateAudioOffset(double.NaN, 0) != null || CalculateAudioOffset(0, double.PositiveInfinity) != null)
            throw new InvalidOperationException("Missing or non-finite stream start times must remain unknown.");
    }

    private static void TestPositiveAudioOffsetFilter()
    {
        var filter = BuildAudioOffsetFilter(1.25);
        if (filter != "adelay=1250:all=1")
            throw new InvalidOperationException("Positive audio offset was not converted to an exact millisecond delay.");
    }

    private static void TestNegativeAudioOffsetFilter()
    {
        var filter = BuildAudioOffsetFilter(-1.25);
        if (filter != "atrim=start=1.25,asetpts=PTS-STARTPTS")
            throw new InvalidOperationException("Negative audio offset was not trimmed and re-based.");
    }

    private static void TestNoAudioOffsetFilter()
    {
        if (BuildAudioOffsetFilter(null) != null || BuildAudioOffsetFilter(0) != null || BuildAudioOffsetFilter(0.0001) != null)
            throw new InvalidOperationException("Zero or unknown audio offsets should not add an audio filter.");
    }


    private static void TestSplitMergeSpeechMatch()
    {
        var subtitleOne = TokenizeSpeechText("Kickpuncher!");
        var transcriptTwo = TokenizeSpeechText("Kick puncher");
        var subtitleTwo = TokenizeSpeechText("Red shoe");
        var transcriptOne = TokenizeSpeechText("Redshoe.");
        if (CalculateFlexibleTokenMatchRatio(subtitleOne, transcriptTwo) < 0.999 ||
            CalculateFlexibleTokenMatchRatio(subtitleTwo, transcriptOne) < 0.999)
            throw new InvalidOperationException("Exact one-to-two and two-to-one token splits were not recognized.");

        var mismatch = CalculateFlexibleTokenMatchRatio(
            TokenizeSpeechText("Professor Hot Stuff"), TokenizeSpeechText("Completely different words"));
        if (mismatch > 0.34)
            throw new InvalidOperationException("Unrelated speech text received an unexpectedly high split/merge match ratio.");
    }

    private static void TestNearestSpeechDistance()
    {
        var words = new[]
        {
            new SpeechToTextCheck.HeardWord("hello", 1.0, 1.2),
            new SpeechToTextCheck.HeardWord("world", 2.0, 2.2),
        };
        var overlapping = GetNearestSpeechDistanceSeconds(words, 1.1, 1.4);
        var separated = GetNearestSpeechDistanceSeconds(words, 3.0, 3.2);
        if (overlapping is null || Math.Abs(overlapping.Value) > 0.0001 ||
            separated is null || Math.Abs(separated.Value - 0.8) > 0.0001)
            throw new InvalidOperationException("Nearest transcript-word distance is incorrect.");
    }

    private static void TestWeakSpeechEvidenceGate()
    {
        if (!ShouldHoldWeakSpeechMove(0.0, 0.0, 6.0, 0.75, true, false))
            throw new InvalidOperationException("A large move without nearby transcript evidence was not held.");
        if (ShouldHoldWeakSpeechMove(0.0, 0.9, 6.0, 0.75, true, false) ||
            ShouldHoldWeakSpeechMove(0.0, 0.0, 1.0, 0.75, true, false) ||
            ShouldHoldWeakSpeechMove(0.0, 0.0, 6.0, 0.25, true, false) ||
            ShouldHoldWeakSpeechMove(0.0, 0.0, 6.0, 0.75, false, false) ||
            ShouldHoldWeakSpeechMove(0.0, 0.0, 6.0, 0.75, true, true))
            throw new InvalidOperationException("The weak-evidence hold activated without all required conditions.");
    }

    private static void TestShortAlignmentCandidate()
    {
        if (!IsShortAlignmentCandidate(1.0, 0.4, true) ||
            IsShortAlignmentCandidate(0.6, 0.4, true) ||
            IsShortAlignmentCandidate(1.0, 0.7, true) ||
            IsShortAlignmentCandidate(1.0, 0.4, false))
            throw new InvalidOperationException("Short-alignment candidate detection did not respect its conservative limits.");
    }


    private static float[] MakeSpeechOnsetSamples(double seconds, params (double Start, double End, double Amplitude)[] sounds)
    {
        const int sampleRate = 16000;
        var random = new Random(1);
        var samples = new float[(int)(seconds * sampleRate)];
        for (var i = 0; i < samples.Length; i++)
        {
            var t = i / (double)sampleRate;
            var value = (random.NextDouble() - 0.5) * 0.004;
            foreach (var (start, end, amplitude) in sounds)
                if (t >= start && t < end) value += amplitude * Math.Sin(2 * Math.PI * 180 * t);
            samples[i] = (float)value;
        }
        return samples;
    }

    private static void AssertSpeechOnsetRange(double? value, double minimum, double maximum, string message)
    {
        if (value is not { } actual || actual < minimum || actual > maximum)
            throw new InvalidOperationException($"{message} Expected {minimum:0.000}-{maximum:0.000}s; got {value?.ToString("0.000", CultureInfo.InvariantCulture) ?? "null"}.");
    }

    private static void TestSpeechOnsetLateStart()
    {
        var levels = SpeechOnset.FromSamples(MakeSpeechOnsetSamples(4, (1.80, 3.0, 0.1)), 16000);
        AssertSpeechOnsetRange(SpeechOnset.Find(levels, 1.92, 0), 1.77, 1.81, "Late start was not restored.");
    }

    private static void TestSpeechOnsetEarlyStart()
    {
        var levels = SpeechOnset.FromSamples(MakeSpeechOnsetSamples(4, (1.80, 3.0, 0.1)), 16000);
        AssertSpeechOnsetRange(SpeechOnset.Find(levels, 1.72, 0), 1.77, 1.81, "Early start was not moved forward.");
    }

    private static void TestSpeechOnsetQuietLeadIn()
    {
        var levels = SpeechOnset.FromSamples(MakeSpeechOnsetSamples(4, (1.72, 1.80, 0.008), (1.80, 3.0, 0.1)), 16000);
        AssertSpeechOnsetRange(SpeechOnset.Find(levels, 1.92, 0), 1.70, 1.73, "Quiet consonant lead-in was not recovered.");
    }

    private static void TestSpeechOnsetIgnoresClick()
    {
        var levels = SpeechOnset.FromSamples(MakeSpeechOnsetSamples(4, (1.80, 1.81, 0.1), (1.88, 3.0, 0.1)), 16000);
        AssertSpeechOnsetRange(SpeechOnset.Find(levels, 1.82, 0), 1.86, 1.88, "An isolated click was mistaken for speech.");
    }

    private static void TestSpeechOnsetShortDip()
    {
        var levels = SpeechOnset.FromSamples(MakeSpeechOnsetSamples(4, (1.70, 1.85, 0.1), (1.86, 3.0, 0.1)), 16000);
        AssertSpeechOnsetRange(SpeechOnset.Find(levels, 1.95, 0), 1.67, 1.71, "A short stop-consonant closure was mistaken for a new onset.");
    }

    private static void TestSpeechOnsetVoiceEnd()
    {
        var levels = SpeechOnset.FromSamples(MakeSpeechOnsetSamples(6, (3.2, 3.45, 0.1), (4.53, 5.5, 0.1)), 16000);
        AssertSpeechOnsetRange(SpeechOnset.VoiceEnd(levels, 3.3, 4.62), 3.42, 3.5, "Voice end did not follow the speech.");
        if (SpeechOnset.VoiceEnd(levels, 4.0, 4.62) != 4.0)
            throw new InvalidOperationException("Voice-end detection crossed a pause.");
    }

    private static void TestSpeechOnsetPreviousSpeechGuard()
    {
        var levels = SpeechOnset.FromSamples(MakeSpeechOnsetSamples(4, (1.80, 3.0, 0.1)), 16000);
        if (SpeechOnset.Find(levels, 1.92, 1.85) != null)
            throw new InvalidOperationException("SpeechOnset crossed the previous speech boundary.");
    }

    private static void TestSpeechOnsetContinuousSpeechGuard()
    {
        var levels = SpeechOnset.FromSamples(MakeSpeechOnsetSamples(4, (0.5, 3.0, 0.1)), 16000);
        if (SpeechOnset.Find(levels, 1.9, 0) != null)
            throw new InvalidOperationException("SpeechOnset changed continuous running speech.");
    }

    private static void TestFrameSnapping()
    {
        var original = new[] { new SubtitleRetimer.Line("Test", 1.0, 2.0) };
        var placements = new[] { new SubtitleRetimer.Placement(1.03, 2.04, true) };
        SubtitleRetimer.SnapToFrames(original, placements, 25.0, 0.024);
        if (Math.Abs(placements[0].StartSeconds * 25.0 - Math.Round(placements[0].StartSeconds * 25.0)) > 0.0001 ||
            Math.Abs(placements[0].EndSeconds * 25.0 - Math.Round(placements[0].EndSeconds * 25.0)) > 0.0001)
            throw new InvalidOperationException("Moved cues were not snapped to whole frames in frame mode.");
    }


    private static void TestGlobalAdvanceOverlap()
    {
        var original = new[]
        {
            new SubtitleRetimer.Line("A", 0.05, 0.08),
            new SubtitleRetimer.Line("B", 0.09, 0.50),
        };
        var aligned = new[]
        {
            new SubtitleRetimer.Placement(0.05, 0.08, false),
            new SubtitleRetimer.Placement(0.09, 0.50, false),
        };
        var final = ApplyFinalAdvanceAndReconcile(original, aligned, 100, false, 25.0, 0.024);
        if (final[1].StartSeconds < final[0].EndSeconds + 0.023)
            throw new InvalidOperationException("The global advance created an overlap at the beginning of the subtitle.");
    }

    private static void TestGlobalAdvanceFrameMode()
    {
        var original = new[]
        {
            new SubtitleRetimer.Line("A", 1.0, 1.8),
            new SubtitleRetimer.Line("B", 2.0, 2.8),
        };
        var aligned = new[]
        {
            new SubtitleRetimer.Placement(1.0, 1.8, false),
            new SubtitleRetimer.Placement(2.0, 2.8, false),
        };
        var final = ApplyFinalAdvanceAndReconcile(original, aligned, 100, true, 25.0, 0.024);
        foreach (var cue in final)
        {
            if (Math.Abs(cue.StartSeconds * 25.0 - Math.Round(cue.StartSeconds * 25.0)) > 0.0001 ||
                Math.Abs(cue.EndSeconds * 25.0 - Math.Round(cue.EndSeconds * 25.0)) > 0.0001)
                throw new InvalidOperationException("The final global advance left a cue off the frame grid.");
        }
    }

    private static void TestGlobalAdvanceDisabled()
    {
        var original = new[]
        {
            new SubtitleRetimer.Line("A", 1.0, 1.8),
            new SubtitleRetimer.Line("B", 2.0, 2.8),
        };
        var aligned = new[]
        {
            new SubtitleRetimer.Placement(1.03, 1.77, true),
            new SubtitleRetimer.Placement(2.02, 2.83, true),
        };

        var final = ApplyFinalAdvanceAndReconcile(original, aligned, 0, false, 25.0, 0.024);
        for (var i = 0; i < aligned.Length; i++)
        {
            if (Math.Abs(final[i].StartSeconds - aligned[i].StartSeconds) > 0.000001 ||
                Math.Abs(final[i].EndSeconds - aligned[i].EndSeconds) > 0.000001)
                throw new InvalidOperationException("A disabled final advance changed an AI-aligned cue timestamp.");
        }

        var frameMode = ApplyFinalAdvanceAndReconcile(original, aligned, 0, true, 25.0, 0.024);
        for (var i = 0; i < aligned.Length; i++)
        {
            if (Math.Abs(frameMode[i].StartSeconds - aligned[i].StartSeconds) > 0.000001 ||
                Math.Abs(frameMode[i].EndSeconds - aligned[i].EndSeconds) > 0.000001)
                throw new InvalidOperationException("A disabled final advance performed an extra frame snap.");
        }
    }

    private static void TestExtremeAudioOffsetRefused()
    {
        try
        {
            _ = BuildAudioOffsetFilter(3600.1);
            throw new InvalidOperationException("An extreme audio/media start offset should be refused.");
        }
        catch (InvalidDataException)
        {
            // Expected.
        }
    }

    private static void TestBatchSummaryCounts()
    {
        var counts = CountEpisodeStatuses(new[]
        {
            "completed",
            "completed_with_review",
            "error",
            "skipped",
            "blocked",
            "not_selected",
            "cancelled",
            "pending",
        });

        if (counts.Successful != 2 || counts.Completed != 1 || counts.CompletedWithReview != 1 ||
            counts.Failed != 1 || counts.Skipped != 1 || counts.Blocked != 1 ||
            counts.NotSelected != 1 || counts.Cancelled != 1 || counts.Pending != 1)
        {
            throw new InvalidOperationException("Batch episode statuses were not counted into the correct summary categories.");
        }
    }

    private static void TestNaturalSort()
    {
        var values = new[] { "S01E10", "S01E2", "S01E1" }.OrderBy(value => value, NaturalPathComparer.Instance).ToArray();
        if (!values.SequenceEqual(new[] { "S01E1", "S01E2", "S01E10" }))
            throw new InvalidOperationException("Natural sorting failed.");
    }

    private sealed class NaturalPathComparer : IComparer<string>
    {
        public static NaturalPathComparer Instance { get; } = new();

        public int Compare(string? left, string? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left == null) return -1;
            if (right == null) return 1;
            var i = 0;
            var j = 0;
            while (i < left.Length && j < right.Length)
            {
                if (char.IsDigit(left[i]) && char.IsDigit(right[j]))
                {
                    var iStart = i;
                    var jStart = j;
                    while (i < left.Length && char.IsDigit(left[i])) i++;
                    while (j < right.Length && char.IsDigit(right[j])) j++;
                    var leftDigits = left[iStart..i].TrimStart('0');
                    var rightDigits = right[jStart..j].TrimStart('0');
                    var lengthCompare = leftDigits.Length.CompareTo(rightDigits.Length);
                    if (lengthCompare != 0) return lengthCompare;
                    var numberCompare = string.Compare(leftDigits, rightDigits, StringComparison.Ordinal);
                    if (numberCompare != 0) return numberCompare;
                    var zeroCompare = (i - iStart).CompareTo(j - jStart);
                    if (zeroCompare != 0) return zeroCompare;
                }
                else
                {
                    var compare = char.ToUpperInvariant(left[i]).CompareTo(char.ToUpperInvariant(right[j]));
                    if (compare != 0) return compare;
                    i++;
                    j++;
                }
            }
            return (left.Length - i).CompareTo(right.Length - j);
        }
    }
}

/// <summary>Thin CrispASR adapter using Subtitle Edit 5.5.0 GUI-compatible align-only arguments.</summary>
internal sealed class CrispAlignerRunner : IForcedAlignmentRunner
{
    private readonly string _executable;
    private readonly string _model;
    private readonly Action<string> _log;

    public CrispAlignerRunner(string executable, string model, Action<string> log)
    {
        _executable = executable;
        _model = model;
        _log = log;
    }

    public async Task<string> AlignAsync(string audioFileName, string textFileName, CancellationToken cancellationToken)
    {
        var output = Path.ChangeExtension(audioFileName, ".aligned.srt");
        if (File.Exists(output)) File.Delete(output);
        var arguments = new[]
        {
            "--align-only", "-am", _model, "-f", audioFileName,
            "--text-file", textFileName, "--align-granularity", "segment",
            "--align-output", output, "--no-prints",
        };

        var result = await ProcessInvoker.RunAsync(_executable, arguments, cancellationToken, _log);
        if (result.ExitCode != 0 || !File.Exists(output))
            throw new InvalidOperationException("CrispASR forced alignment failed (exit " + result.ExitCode + "): " +
                (string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError));
        return await File.ReadAllTextAsync(output, cancellationToken);
    }
}

internal static class ProcessInvoker
{
    public sealed record Result(int ExitCode, string StandardOutput, string StandardError);

    public static async Task<Result> RunAsync(string executable, IEnumerable<string> arguments,
        CancellationToken cancellationToken, Action<string>? log = null)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start " + executable);
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var stdoutTask = DrainAsync(process.StandardOutput, stdout, log);
        var stderrTask = DrainAsync(process.StandardError, stderr, log);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await Task.WhenAll(stdoutTask, stderrTask);
            throw;
        }
        await Task.WhenAll(stdoutTask, stderrTask);
        return new Result(process.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private static async Task DrainAsync(StreamReader reader, StringBuilder buffer, Action<string>? log)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            lock (buffer)
            {
                if (buffer.Length < 65536)
                    buffer.AppendLine(line.Length > 4000 ? line[..4000] + "…" : line);
            }
            try { log?.Invoke(line); }
            catch (IOException) { /* Do not let a log write failure leave child pipes undrained. */ }
            catch (UnauthorizedAccessException) { /* Logging is best-effort. */ }
        }
    }
}
