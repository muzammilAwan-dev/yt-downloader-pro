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

        private readonly Func<ListerContext> _context;
        private readonly Func<ToolRun, CancellationToken, Task<ToolResult>> _run;
        private readonly TimeSpan _timeout;

        public YtDlpSubtitleLister(Func<ListerContext> context, Func<ToolRun, CancellationToken, Task<ToolResult>>? run = null, TimeSpan? timeout = null)
        {
            _context = context;
            _run = run ?? ToolProcess.RunAsync;
            _timeout = timeout ?? DefaultTimeout;
        }

        public static YtDlpSubtitleLister ForThisComputer(EngineAssets? assets = null, ToolSearch? search = null)
        {
            assets ??= EngineCatalog.ForCurrentPlatformOrDefault();
            search ??= ToolSearch.ForThisComputer();
            return new YtDlpSubtitleLister(() =>
            {
                var tools = EngineTools.Resolve(AppPaths.Current, assets, search);
                return new ListerContext(tools.YtDlpPath, tools.FfmpegLocation, tools.DenoPath, AppSettings.Load().YoutubePlayerClients ?? "", AppPaths.Current.TempDir);
            });
        }

        public async Task<SubtitleListing> ListAsync(string url, DownloadAuth? auth, CancellationToken cancellationToken)
        {
            var ctx = _context();
            if (!File.Exists(ctx.YtDlpPath))
                throw new SubtitleListException("The download engine is not installed yet. Open YT Downloader Pro once so it can finish its setup.");

            string? cookieFile = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(auth?.Cookies))
                {
                    cookieFile = Path.Combine(ctx.TempDir, $"ytdlp_subs_cookies_{Guid.NewGuid():N}.txt");
                    PrivateFile.WriteAllText(cookieFile, auth!.Cookies!);
                }

                var invocation = YtDlpCommandBuilder.Build(ListArguments(url, auth), new YtDlpEnvironment(
                    ctx.FfmpegLocation,
                    ctx.DenoPath != null && File.Exists(ctx.DenoPath) ? ctx.DenoPath : null,
                    "0",
                    ctx.YoutubePlayerClients,
                    cookieFile));

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_timeout);

                ToolResult result;
                try
                {
                    result = await _run(new ToolRun(ctx.YtDlpPath, invocation.Arguments), timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new SubtitleListException("YouTube took too long to answer. Try again in a moment.");
                }

                if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
                    throw new SubtitleListException(Explain(result));

                try { return SubtitleCatalog.Parse(result.StdOut); }
                catch (FormatException ex) { throw new SubtitleListException("The video information could not be read.", ex); }
            }
            finally
            {
                if (cookieFile != null) { try { File.Delete(cookieFile); } catch { /* the temp folder is cleaned on start */ } }
            }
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
