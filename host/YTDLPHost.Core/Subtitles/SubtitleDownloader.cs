using System.Text.RegularExpressions;
using YTDLPHost.Services;

namespace YTDLPHost.Subtitles
{
    public sealed record SubtitleFile(string Lang, string Path);

    /// <param name="Reason">Plain words for the user ("YouTube is limiting subtitle requests"), never a stack trace or a path.</param>
    public sealed record SubtitleFailure(string Lang, string Reason);

    public sealed record SubtitleOutcome(IReadOnlyList<SubtitleFile> Files, IReadOnlyList<SubtitleFailure> Failures);

    public interface ISubtitleDownloader
    {
        /// <summary>Downloads the chosen tracks as .srt files into <paramref name="workDirectory"/>. Never throws for a failed track: it is listed in the outcome.</summary>
        /// <exception cref="OperationCanceledException">Cancelled; the yt-dlp run has been stopped.</exception>
        Task<SubtitleOutcome> DownloadAsync(string url, string? cookies, string? userAgent, IReadOnlyList<SubtitleSelection> selection, string workDirectory, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Runs the <see cref="SubtitlePlanner"/>'s steps with yt-dlp. A step that does not deliver every track is repeated ONCE with each missing track on its
    /// own, because yt-dlp stops at the first track that fails and ignores --retries for subtitles (docs/SUBTITLES.md). Whatever still fails is reported.
    /// </summary>
    public sealed class YtDlpSubtitleDownloader : ISubtitleDownloader
    {
        public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);
        public static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(5);
        public const string FilePrefix = "subtitle";

        private static readonly Regex SubtitleFileName = new(@"^subtitle\.(?<lang>[A-Za-z0-9][A-Za-z0-9_-]{0,31})\.(?<ext>srt|vtt)$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private readonly YtDlpEngine _engine;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly TimeSpan _runTimeout;

        public YtDlpSubtitleDownloader(YtDlpEngine engine, Func<TimeSpan, CancellationToken, Task>? delay = null, TimeSpan? runTimeout = null)
        {
            _engine = engine;
            _delay = delay ?? Task.Delay;
            _runTimeout = runTimeout ?? RunTimeout;
        }

        public async Task<SubtitleOutcome> DownloadAsync(string url, string? cookies, string? userAgent, IReadOnlyList<SubtitleSelection> selection, string workDirectory, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(workDirectory);
            string template = Path.Combine(workDirectory, FilePrefix + ".%(ext)s");
            var steps = SubtitlePlanner.Plan(selection, template);

            var failures = new List<SubtitleFailure>();
            try
            {
                foreach (var step in steps)
                {
                    if (step.PauseBeforeSeconds > 0) await _delay(TimeSpan.FromSeconds(step.PauseBeforeSeconds), cancellationToken).ConfigureAwait(false);

                    var result = await RunAsync(step, url, cookies, userAgent, cancellationToken).ConfigureAwait(false);
                    var missing = Missing(step.Tracks, workDirectory);
                    if (missing.Count == 0) continue;

                    // Something is missing: wait a moment, then ask for each missing track alone.
                    await _delay(RetryDelay, cancellationToken).ConfigureAwait(false);
                    ToolResult last = result;
                    foreach (var track in missing)
                    {
                        var single = SubtitlePlanner.Plan(new[] { track }, template).Single();
                        last = await RunAsync(single, url, cookies, userAgent, cancellationToken).ConfigureAwait(false);
                        if (Missing(single.Tracks, workDirectory).Count > 0) failures.Add(new SubtitleFailure(track.Lang, Explain(last)));
                    }
                }
            }
            catch (EngineNotInstalledException ex)
            {
                foreach (var s in steps.SelectMany(s => s.Tracks)) failures.Add(new SubtitleFailure(s.Lang, ex.Message));
            }

            var files = Found(steps.SelectMany(s => s.Tracks), workDirectory);
            // A track can only be a failure if no file turned up for it (a retry may have delivered a track the first run reported missing).
            failures = failures.Where(f => files.All(file => !file.Lang.Equals(f.Lang, StringComparison.OrdinalIgnoreCase))).ToList();
            return new SubtitleOutcome(files, failures);
        }

        private async Task<ToolResult> RunAsync(SubtitleStep step, string url, string? cookies, string? userAgent, CancellationToken cancellationToken)
        {
            var args = new List<string>(step.Arguments);
            if (!string.IsNullOrWhiteSpace(userAgent)) { args.Add("--user-agent"); args.Add(userAgent!); }
            args.Add(url);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_runTimeout);
            try
            {
                return await _engine.RunYtDlpAsync(args, cookies, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new ToolResult(-1, "", "ERROR: timed out");
            }
        }

        private static List<SubtitleSelection> Missing(IReadOnlyList<SubtitleSelection> tracks, string directory)
        {
            var found = Found(tracks, directory);
            return tracks.Where(t => found.All(f => !f.Lang.Equals(t.Lang, StringComparison.OrdinalIgnoreCase))).ToList();
        }

        /// <summary>The subtitle files yt-dlp left in the folder, one per wanted language; .srt wins over .vtt.</summary>
        private static List<SubtitleFile> Found(IEnumerable<SubtitleSelection> wanted, string directory)
        {
            var byLang = new Dictionary<string, (string Path, bool Srt)>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(directory))
            {
                foreach (var path in Directory.EnumerateFiles(directory))
                {
                    var m = SubtitleFileName.Match(System.IO.Path.GetFileName(path));
                    if (!m.Success) continue;
                    string lang = m.Groups["lang"].Value;
                    bool srt = m.Groups["ext"].Value.Equals("srt", StringComparison.OrdinalIgnoreCase);
                    if (!byLang.TryGetValue(lang, out var existing) || (srt && !existing.Srt)) byLang[lang] = (path, srt);
                }
            }

            var files = new List<SubtitleFile>();
            foreach (var w in wanted.DistinctBy(t => t.Lang, StringComparer.OrdinalIgnoreCase))
                if (byLang.TryGetValue(w.Lang, out var hit)) files.Add(new SubtitleFile(w.Lang, hit.Path));
            return files;
        }

        /// <summary>The reason in the user's words, from yt-dlp's last ERROR line.</summary>
        internal static string Explain(ToolResult result)
        {
            string? line = result.StdErr.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase));
            if (line == null) return "YouTube did not provide this track.";
            if (line.Contains("429", StringComparison.Ordinal) || line.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase))
                return "YouTube is limiting subtitle requests right now.";
            if (line.Contains("timed out", StringComparison.OrdinalIgnoreCase)) return "The subtitle download took too long.";
            return "YouTube refused this track.";
        }
    }
}
