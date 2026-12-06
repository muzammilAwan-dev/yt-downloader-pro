using YTDLPHost.Models;
using YTDLPHost.Native;
using YTDLPHost.Services;

namespace YTDLPHost.Subtitles
{
    /// <summary>What the lister needs to know about this computer; a function so an ffmpeg installed meanwhile is found, as for downloads.</summary>
    public sealed record ListerContext(string YtDlpPath, string FfmpegLocation, string? DenoPath, string YoutubePlayerClients, string TempDir);

    /// <summary>
    /// Production <see cref="ISubtitleLister"/>: one <c>yt-dlp -J --skip-download</c> run per question, with the same engine flags
    /// (ffmpeg, deno, cookies) a download would get, so YouTube sees the same client in both.
    /// </summary>
    public sealed class YtDlpSubtitleLister : ISubtitleLister
    {
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(90);

        private readonly YtDlpEngine _engine;
        private readonly TimeSpan _timeout;

        public YtDlpSubtitleLister(YtDlpEngine engine, TimeSpan? timeout = null)
        {
            _engine = engine;
            _timeout = timeout ?? DefaultTimeout;
        }

        public YtDlpSubtitleLister(Func<ListerContext> context, Func<ToolRun, CancellationToken, Task<ToolResult>>? run = null, TimeSpan? timeout = null)
            : this(new YtDlpEngine(context, run), timeout) { }

        public static YtDlpSubtitleLister ForThisComputer(EngineAssets? assets = null, ToolSearch? search = null) =>
            new(YtDlpEngine.ForThisComputer(assets, search));

        public async Task<SubtitleListing> ListAsync(string url, DownloadAuth? auth, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_timeout);

            ToolResult result;
            try
            {
                result = await _engine.RunYtDlpAsync(ListArguments(url, auth), auth?.Cookies, timeout.Token).ConfigureAwait(false);
            }
            catch (EngineNotInstalledException ex) { throw new SubtitleListException(ex.Message); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SubtitleListException("YouTube took too long to answer. Try again in a moment.");
            }

            if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
                throw new SubtitleListException(Explain(result));

            try { return SubtitleCatalog.Parse(result.StdOut); }
            catch (FormatException ex) { throw new SubtitleListException("The video information could not be read.", ex); }
        }

        /// <summary>The arguments of the listing run, before the engine's own flags are added. Public so the tests can pin them.</summary>
        public static IReadOnlyList<string> ListArguments(string url, DownloadAuth? auth)
        {
            var args = new List<string> { "-J", "--no-playlist", "--skip-download", "--ignore-no-formats-error" };
            if (!string.IsNullOrWhiteSpace(auth?.UserAgent)) { args.Add("--user-agent"); args.Add(auth!.UserAgent!); }
            args.Add(url);
            return args;
        }

        private static string Explain(ToolResult result)
        {
            string? line = result.StdErr.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase));
            if (line == null) return "yt-dlp could not read this video.";
            line = line["ERROR:".Length..].Trim();
            return line.Length <= 200 ? "yt-dlp could not read this video: " + line : "yt-dlp could not read this video: " + line[..200] + "...";
        }
    }
}
