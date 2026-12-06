using YTDLPHost.Models;
using YTDLPHost.Services;

namespace YTDLPHost.Subtitles
{
    public sealed class EngineNotInstalledException : Exception
    {
        public EngineNotInstalledException() : base(YtDlpEngine.NotInstalledMessage) { }
    }

    /// <summary>
    /// One place that knows how to run the downloaded yt-dlp for the host's OWN runs (listing, subtitles): the engine flags every download gets
    /// (ffmpeg, deno, cookies) and a private cookie file that exists only while the run lasts.
    /// </summary>
    public sealed class YtDlpEngine
    {
        public const string NotInstalledMessage = "The download engine is not installed yet. Open YT Downloader Pro once so it can finish its setup.";

        private readonly Func<ListerContext> _context;
        private readonly Func<ToolRun, CancellationToken, Task<ToolResult>> _run;

        public YtDlpEngine(Func<ListerContext> context, Func<ToolRun, CancellationToken, Task<ToolResult>>? run = null)
        {
            _context = context;
            _run = run ?? ToolProcess.RunAsync;
        }

        /// <summary>Nothing is looked up until a run starts, so an engine installed (or an ffmpeg found) meanwhile is picked up, as for downloads.</summary>
        public static YtDlpEngine ForThisComputer(EngineAssets? assets = null, ToolSearch? search = null)
        {
            assets ??= EngineCatalog.ForCurrentPlatformOrDefault();
            search ??= ToolSearch.ForThisComputer();
            return new YtDlpEngine(() =>
            {
                var tools = EngineTools.Resolve(AppPaths.Current, assets, search);
                return new ListerContext(tools.YtDlpPath, tools.FfmpegLocation, tools.DenoPath, AppSettings.Load().YoutubePlayerClients ?? "", AppPaths.Current.TempDir);
            });
        }

        public ListerContext Context => _context();

        /// <exception cref="EngineNotInstalledException">There is no yt-dlp to run.</exception>
        public async Task<ToolResult> RunYtDlpAsync(IReadOnlyList<string> arguments, string? cookies, CancellationToken cancellationToken)
        {
            var ctx = _context();
            if (!File.Exists(ctx.YtDlpPath)) throw new EngineNotInstalledException();

            string? cookieFile = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(cookies))
                {
                    Directory.CreateDirectory(ctx.TempDir);
                    cookieFile = Path.Combine(ctx.TempDir, $"ytdlp_subs_cookies_{Guid.NewGuid():N}.txt");
                    PrivateFile.WriteAllText(cookieFile, cookies!);
                }

                var invocation = YtDlpCommandBuilder.Build(arguments, new YtDlpEnvironment(
                    ctx.FfmpegLocation,
                    ctx.DenoPath != null && File.Exists(ctx.DenoPath) ? ctx.DenoPath : null,
                    "0",
                    ctx.YoutubePlayerClients,
                    cookieFile));

                return await _run(new ToolRun(ctx.YtDlpPath, invocation.Arguments), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (cookieFile != null) { try { File.Delete(cookieFile); } catch { /* the temp folder is cleaned on start */ } }
            }
        }

        /// <summary>The ffmpeg program itself (the engine setting may be a folder, as for --ffmpeg-location).</summary>
        public string FfmpegExecutable()
        {
            string location = _context().FfmpegLocation;
            if (File.Exists(location)) return location;
            return Path.Combine(location, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        }

        public Func<ToolRun, CancellationToken, Task<ToolResult>> Runner => _run;
    }
}
