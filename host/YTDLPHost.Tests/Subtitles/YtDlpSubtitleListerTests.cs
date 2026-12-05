using Xunit;
using YTDLPHost.Native;
using YTDLPHost.Services;
using YTDLPHost.Subtitles;

namespace YTDLPHost.Tests.Subtitles;

/// <summary>The production lister, with a fake process: what it asks yt-dlp, what it hands over, what it cleans up.</summary>
public class YtDlpSubtitleListerTests : IDisposable
{
    private const string Url = "https://www.youtube.com/watch?v=abcdefghijk";
    private const string Video = "{\"language\":\"en\",\"subtitles\":{\"en\":[{\"url\":\"https://x/y\",\"name\":\"English\"}]},\"automatic_captions\":{}}";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ytdlp-lister-" + Guid.NewGuid().ToString("N"));
    private readonly string _ytdlp;

    public YtDlpSubtitleListerTests()
    {
        Directory.CreateDirectory(_dir);
        _ytdlp = Path.Combine(_dir, "yt-dlp-fake");
        File.WriteAllText(_ytdlp, "");
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private YtDlpSubtitleLister Lister(Func<ToolRun, CancellationToken, Task<ToolResult>> run, TimeSpan? timeout = null, string? ytdlp = null) =>
        new(() => new ListerContext(ytdlp ?? _ytdlp, "/opt/ffmpeg", null, "", _dir), run, timeout);

    [Fact]
    public async Task It_asks_for_the_video_information_only_and_returns_the_tracks()
    {
        ToolRun? seen = null;
        var lister = Lister((run, _) => { seen = run; return Task.FromResult(new ToolResult(0, Video, "")); });

        var listing = await lister.ListAsync(Url, null, CancellationToken.None);

        Assert.Equal("en", Assert.Single(listing.Tracks).Lang);
        Assert.Equal(_ytdlp, seen!.FileName);
        Assert.Contains("-J", seen.Arguments);
        Assert.Contains("--skip-download", seen.Arguments);
        Assert.Contains("--no-playlist", seen.Arguments);
        Assert.Contains(Url, seen.Arguments);
        Assert.Contains("--ffmpeg-location", seen.Arguments);   // the engine flags every download gets
    }

    [Fact]
    public async Task Cookies_exist_only_while_the_run_lasts_and_the_user_agent_is_passed_on()
    {
        string? cookiePath = null; string? cookieText = null; ToolRun? seen = null;
        var lister = Lister((run, _) =>
        {
            seen = run;
            var args = run.Arguments.ToList();
            cookiePath = args[args.IndexOf("--cookies") + 1];
            cookieText = File.ReadAllText(cookiePath);
            return Task.FromResult(new ToolResult(0, Video, ""));
        });

        await lister.ListAsync(Url, new DownloadAuth("# Netscape HTTP Cookie File", "UA/1.0"), CancellationToken.None);

        Assert.Equal("# Netscape HTTP Cookie File", cookieText);
        Assert.False(File.Exists(cookiePath));
        Assert.Equal("UA/1.0", seen!.Arguments[seen.Arguments.ToList().IndexOf("--user-agent") + 1]);
    }

    [Fact]
    public async Task Without_login_there_is_no_cookie_flag()
    {
        ToolRun? seen = null;
        var lister = Lister((run, _) => { seen = run; return Task.FromResult(new ToolResult(0, Video, "")); });

        await lister.ListAsync(Url, new DownloadAuth(null, null), CancellationToken.None);

        Assert.DoesNotContain("--cookies", seen!.Arguments);
        Assert.DoesNotContain("--user-agent", seen.Arguments);
    }

    [Fact]
    public async Task A_failed_run_reports_yt_dlps_own_error_line()
    {
        var lister = Lister((_, _) => Task.FromResult(new ToolResult(1, "", "WARNING: x\nERROR: [youtube] abcdefghijk: Video unavailable\n")));

        var ex = await Assert.ThrowsAsync<SubtitleListException>(() => lister.ListAsync(Url, null, CancellationToken.None));

        Assert.Contains("Video unavailable", ex.Message);
    }

    [Fact]
    public async Task Output_that_is_not_video_information_is_a_clean_error()
    {
        var lister = Lister((_, _) => Task.FromResult(new ToolResult(0, "garbage", "")));

        await Assert.ThrowsAsync<SubtitleListException>(() => lister.ListAsync(Url, null, CancellationToken.None));
    }

    [Fact]
    public async Task A_missing_engine_says_so_before_anything_is_started()
    {
        bool ran = false;
        var lister = Lister((_, _) => { ran = true; return Task.FromResult(new ToolResult(0, Video, "")); }, ytdlp: Path.Combine(_dir, "nope"));

        var ex = await Assert.ThrowsAsync<SubtitleListException>(() => lister.ListAsync(Url, null, CancellationToken.None));

        Assert.False(ran);
        Assert.Contains("not installed", ex.Message);
    }

    [Fact]
    public async Task A_run_that_takes_too_long_is_cut_off_with_a_clear_message()
    {
        var lister = Lister(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new ToolResult(0, "", ""); }, TimeSpan.FromMilliseconds(50));

        var ex = await Assert.ThrowsAsync<SubtitleListException>(() => lister.ListAsync(Url, null, CancellationToken.None));

        Assert.Contains("too long", ex.Message);
    }

    [Fact]
    public async Task Cancelling_from_outside_is_a_cancellation_not_an_error()
    {
        using var cts = new CancellationTokenSource();
        var lister = Lister(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new ToolResult(0, "", ""); });

        var task = lister.ListAsync(Url, null, cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public void The_argument_list_overload_of_the_builder_does_not_change_the_list_it_is_given()
    {
        var tokens = new List<string> { "-J", Url };

        var invocation = YtDlpCommandBuilder.Build(tokens, new YtDlpEnvironment("/opt/ffmpeg", null, "0", "", null));

        Assert.Equal(new[] { "-J", Url }, tokens);
        Assert.Contains("--ffmpeg-location", invocation.Arguments);
    }
}
