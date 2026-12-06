using Xunit;
using YTDLPHost.Services;
using YTDLPHost.Subtitles;

namespace YTDLPHost.Tests.Subtitles;

/// <summary>The subtitle job: which yt-dlp runs it makes, what it retries, what it reports. yt-dlp is replaced by a script that writes the files it would write.</summary>
public class SubtitleDownloaderTests : IDisposable
{
    private const string Url = "https://www.youtube.com/watch?v=abcdefghijk";
    private const string Err429 = "ERROR: Unable to download video subtitles for 'x': HTTP Error 429: Too Many Requests";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ytdlp-subs-" + Guid.NewGuid().ToString("N"));
    private readonly string _work;
    private readonly string _ytdlp;
    private readonly List<ToolRun> _runs = new();
    private readonly List<TimeSpan> _delays = new();

    public SubtitleDownloaderTests()
    {
        Directory.CreateDirectory(_dir);
        _work = Path.Combine(_dir, "work");
        _ytdlp = Path.Combine(_dir, "yt-dlp-fake");
        File.WriteAllText(_ytdlp, "");
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static SubtitleSelection Up(string l) => new(l, SubtitleKind.Uploaded);
    private static SubtitleSelection Auto(string l) => new(l, SubtitleKind.AutoOriginal);
    private static SubtitleSelection Tr(string l) => new(l, SubtitleKind.AutoTranslated);

    private static string[] LangsOf(ToolRun run)
    {
        var a = run.Arguments.ToList();
        return a[a.IndexOf("--sub-langs") + 1].Split(',');
    }

    private static string FolderOf(ToolRun run)
    {
        var a = run.Arguments.ToList();
        string template = a[a.IndexOf("-o") + 1]["subtitle:".Length..];
        return Path.GetDirectoryName(template)!;
    }

    private static void Write(ToolRun run, string lang, string ext = "srt") =>
        File.WriteAllText(Path.Combine(FolderOf(run), $"subtitle.{lang}.{ext}"), "1\n00:00:01,000 --> 00:00:02,000\nhi\n");

    /// <param name="script">gets the 0-based run number and the run; writes the files "yt-dlp" would write and returns its result</param>
    private YtDlpSubtitleDownloader Downloader(Func<int, ToolRun, ToolResult> script, TimeSpan? timeout = null, string? ytdlp = null)
    {
        var engine = new YtDlpEngine(() => new ListerContext(ytdlp ?? _ytdlp, "/opt/ffmpeg", null, "", _dir), (run, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            _runs.Add(run);
            return Task.FromResult(script(_runs.Count - 1, run));
        });
        return new YtDlpSubtitleDownloader(engine, (d, _) => { _delays.Add(d); return Task.CompletedTask; }, timeout);
    }

    private static ToolResult Ok() => new(0, "", "");
    private static ToolResult Fail(string err = Err429) => new(1, "", err + "\n");

    [Fact]
    public async Task Creator_and_original_tracks_come_in_one_run_for_the_video_page()
    {
        var d = Downloader((i, run) => { foreach (var l in LangsOf(run)) Write(run, l); return Ok(); });

        var outcome = await d.DownloadAsync(Url, null, "UA/1", new[] { Up("en"), Up("fr"), Auto("en-orig") }, _work, CancellationToken.None);

        Assert.Equal(new[] { "en", "fr", "en-orig" }, outcome.Files.Select(f => f.Lang));
        Assert.Empty(outcome.Failures);
        var run = Assert.Single(_runs);
        Assert.Contains(Url, run.Arguments);
        Assert.Contains("--skip-download", run.Arguments);
        Assert.Contains("UA/1", run.Arguments);
        Assert.Empty(_delays);
    }

    [Fact]
    public async Task A_rate_limited_translated_track_is_asked_again_once_after_a_wait_and_then_arrives()
    {
        var d = Downloader((i, run) => { if (i == 1) Write(run, "de"); return i == 0 ? Fail() : Ok(); });

        var outcome = await d.DownloadAsync(Url, null, null, new[] { Tr("de") }, _work, CancellationToken.None);

        Assert.Equal("de", Assert.Single(outcome.Files).Lang);
        Assert.Empty(outcome.Failures);
        Assert.Equal(2, _runs.Count);
        Assert.Equal(new[] { YtDlpSubtitleDownloader.RetryDelay }, _delays);
        Assert.Contains("--sleep-subtitles", _runs[1].Arguments);   // the retry waits inside yt-dlp as well
    }

    [Fact]
    public async Task When_one_track_of_a_group_fails_the_missing_ones_are_asked_for_one_by_one()
    {
        // yt-dlp stops at the first failing track: en arrives, then the run dies.
        var d = Downloader((i, run) =>
        {
            var langs = LangsOf(run);
            if (i == 0) { Write(run, "en"); return Fail(); }
            if (langs.Single() == "fr") { Write(run, "fr"); return Ok(); }
            return Fail();                                  // en-orig never comes
        });

        var outcome = await d.DownloadAsync(Url, null, null, new[] { Up("en"), Up("fr"), Auto("en-orig") }, _work, CancellationToken.None);

        Assert.Equal(new[] { "en", "fr" }, outcome.Files.Select(f => f.Lang));
        var failure = Assert.Single(outcome.Failures);
        Assert.Equal("en-orig", failure.Lang);
        Assert.Equal("YouTube is limiting subtitle requests right now.", failure.Reason);
        Assert.Equal(3, _runs.Count);
        Assert.Equal(new[] { "fr" }, LangsOf(_runs[1]));
        Assert.Equal(new[] { "en-orig" }, LangsOf(_runs[2]));
    }

    [Fact]
    public async Task A_track_that_never_comes_is_reported_in_plain_words()
    {
        var d = Downloader((_, _) => Fail("ERROR: something strange"));

        var outcome = await d.DownloadAsync(Url, null, null, new[] { Up("xx") }, _work, CancellationToken.None);

        Assert.Empty(outcome.Files);
        Assert.Equal("YouTube refused this track.", Assert.Single(outcome.Failures).Reason);
        Assert.Equal(2, _runs.Count);   // the first run and one retry, no more
    }

    [Fact]
    public async Task A_run_that_says_nothing_but_leaves_no_file_is_a_failure_too()
    {
        var d = Downloader((_, _) => Ok());

        var outcome = await d.DownloadAsync(Url, null, null, new[] { Up("en") }, _work, CancellationToken.None);

        Assert.Equal("YouTube did not provide this track.", Assert.Single(outcome.Failures).Reason);
    }

    [Fact]
    public async Task Translated_tracks_each_get_their_own_run_with_a_short_pause_between_runs()
    {
        var d = Downloader((i, run) => { foreach (var l in LangsOf(run)) Write(run, l); return Ok(); });

        var outcome = await d.DownloadAsync(Url, null, null, new[] { Up("en"), Tr("de"), Tr("fr") }, _work, CancellationToken.None);

        Assert.Equal(3, outcome.Files.Count);
        Assert.Equal(3, _runs.Count);
        Assert.Equal(new[] { "en" }, LangsOf(_runs[0]));
        Assert.Equal(new[] { "de" }, LangsOf(_runs[1]));
        Assert.Equal(new[] { "fr" }, LangsOf(_runs[2]));
        Assert.Equal(new[] { TimeSpan.FromSeconds(SubtitlePlanner.PauseBetweenRunsSeconds), TimeSpan.FromSeconds(SubtitlePlanner.PauseBetweenRunsSeconds) }, _delays);
    }

    [Fact]
    public async Task A_converted_srt_wins_over_a_leftover_vtt()
    {
        var d = Downloader((_, run) => { Write(run, "en", "vtt"); Write(run, "en", "srt"); return Ok(); });

        var outcome = await d.DownloadAsync(Url, null, null, new[] { Up("en") }, _work, CancellationToken.None);

        Assert.EndsWith("subtitle.en.srt", Assert.Single(outcome.Files).Path);
    }

    [Fact]
    public async Task A_vtt_alone_is_accepted_when_the_conversion_did_not_happen()
    {
        var d = Downloader((_, run) => { Write(run, "en", "vtt"); return Ok(); });

        var outcome = await d.DownloadAsync(Url, null, null, new[] { Up("en") }, _work, CancellationToken.None);

        Assert.EndsWith("subtitle.en.vtt", Assert.Single(outcome.Files).Path);
    }

    [Fact]
    public async Task Files_that_are_not_subtitles_are_ignored()
    {
        var d = Downloader((_, run) => { File.WriteAllText(Path.Combine(FolderOf(run), "subtitle.fr.srt"), "x"); File.WriteAllText(Path.Combine(FolderOf(run), "notes.txt"), "x"); return Ok(); });

        var outcome = await d.DownloadAsync(Url, null, null, new[] { Up("en") }, _work, CancellationToken.None);

        Assert.Empty(outcome.Files);   // fr was not asked for
    }

    [Fact]
    public async Task A_missing_engine_fails_every_track_without_throwing()
    {
        var d = Downloader((_, _) => Ok(), ytdlp: Path.Combine(_dir, "nope"));

        var outcome = await d.DownloadAsync(Url, null, null, new[] { Up("en"), Tr("de") }, _work, CancellationToken.None);

        Assert.Empty(outcome.Files);
        Assert.Equal(new[] { "en", "de" }, outcome.Failures.Select(f => f.Lang));
        Assert.All(outcome.Failures, f => Assert.Equal(YtDlpEngine.NotInstalledMessage, f.Reason));
    }

    [Fact]
    public async Task A_run_that_hangs_is_cut_off_and_counted_as_a_failure()
    {
        var engine = new YtDlpEngine(() => new ListerContext(_ytdlp, "/opt/ffmpeg", null, "", _dir), async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Ok();
        });
        var d = new YtDlpSubtitleDownloader(engine, (_, _) => Task.CompletedTask, TimeSpan.FromMilliseconds(40));

        var outcome = await d.DownloadAsync(Url, null, null, new[] { Up("en") }, _work, CancellationToken.None);

        Assert.Equal("The subtitle download took too long.", Assert.Single(outcome.Failures).Reason);
    }

    [Fact]
    public async Task Cancelling_stops_the_job_and_throws()
    {
        using var cts = new CancellationTokenSource();
        var engine = new YtDlpEngine(() => new ListerContext(_ytdlp, "/opt/ffmpeg", null, "", _dir), async (_, ct) =>
        {
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            return Ok();
        });
        var d = new YtDlpSubtitleDownloader(engine, (_, _) => Task.CompletedTask);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => d.DownloadAsync(Url, null, null, new[] { Up("en") }, _work, cts.Token));
    }

    [Fact]
    public async Task Cookies_are_handed_to_the_run_and_removed_afterwards()
    {
        string? cookiePath = null;
        var d = Downloader((_, run) =>
        {
            var a = run.Arguments.ToList();
            cookiePath = a[a.IndexOf("--cookies") + 1];
            Assert.True(File.Exists(cookiePath));
            Write(run, "en");
            return Ok();
        });

        await d.DownloadAsync(Url, "# Netscape HTTP Cookie File", null, new[] { Up("en") }, _work, CancellationToken.None);

        Assert.False(File.Exists(cookiePath));
    }
}
