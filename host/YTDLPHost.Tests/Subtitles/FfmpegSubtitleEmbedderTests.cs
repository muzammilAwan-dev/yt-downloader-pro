using System.ComponentModel;
using Xunit;
using YTDLPHost.Services;
using YTDLPHost.Subtitles;

namespace YTDLPHost.Tests.Subtitles;

public class FfmpegSubtitleArgsTests
{
    private static SubtitleFile F(string lang) => new(lang, "/t/subtitle." + lang + ".srt");

    [Fact]
    public void An_mp4_gets_every_track_as_mov_text_with_its_language()
    {
        var args = FfmpegSubtitleArgs.TryBuild("/v/movie.mp4", "/v/movie.subtmp.mp4", new[] { F("en"), F("fr"), F("zh-Hans") }, out var reason)!;

        Assert.Null(reason);
        Assert.Equal(new[]
        {
            "-y", "-nostdin", "-hide_banner", "-loglevel", "error",
            "-i", "/v/movie.mp4", "-i", "/t/subtitle.en.srt", "-i", "/t/subtitle.fr.srt", "-i", "/t/subtitle.zh-Hans.srt",
            "-map", "0", "-map", "1:0", "-map", "2:0", "-map", "3:0",
            "-dn", "-ignore_unknown", "-c", "copy", "-c:s", "mov_text",
            "-metadata:s:s:0", "language=eng", "-metadata:s:s:1", "language=fra", "-metadata:s:s:2", "language=zho",
            "/v/movie.subtmp.mp4"
        }, args);
    }

    [Fact]
    public void An_mkv_keeps_the_text_as_srt() =>
        Assert.Contains("srt", FfmpegSubtitleArgs.TryBuild("/v/m.mkv", "/v/m.subtmp.mkv", new[] { F("en") }, out _)!.SkipWhile(a => a != "-c:s").Skip(1).Take(1));

    [Theory]
    [InlineData("/v/clip.webm")]
    [InlineData("/v/song.mp3")]
    [InlineData("/v/noextension")]
    public void Containers_that_cannot_hold_text_subtitles_are_refused_with_a_reason(string video)
    {
        Assert.Null(FfmpegSubtitleArgs.TryBuild(video, video + ".tmp", new[] { F("en") }, out var reason));
        Assert.Contains("cannot hold", reason);
    }

    [Fact]
    public void A_language_ffmpeg_does_not_know_is_added_without_a_language_tag()
    {
        var args = FfmpegSubtitleArgs.TryBuild("/v/m.mp4", "/v/m.subtmp.mp4", new[] { F("xx"), F("en") }, out _)!;

        Assert.DoesNotContain("-metadata:s:s:0", args);
        Assert.Equal("language=eng", args[args.IndexOf("-metadata:s:s:1") + 1]);
    }

    [Theory]
    [InlineData("en", "eng")] [InlineData("en-orig", "eng")] [InlineData("en-US", "eng")] [InlineData("pt-en-US", "por")]
    [InlineData("zh-Hans", "zho")] [InlineData("iw", "heb")] [InlineData("ES", "spa")]
    public void Language_codes_become_three_letter_codes(string lang, string expected) => Assert.Equal(expected, Iso639.ToThreeLetter(lang));

    [Theory]
    [InlineData("xx")] [InlineData("")] [InlineData("live_chat")]
    public void Unknown_codes_give_nothing(string lang) => Assert.Null(Iso639.ToThreeLetter(lang));
}

public class FfmpegSubtitleEmbedderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ytdlp-embed-" + Guid.NewGuid().ToString("N"));
    private readonly string _ffmpeg;
    private readonly string _video;
    private readonly string _srt;

    public FfmpegSubtitleEmbedderTests()
    {
        Directory.CreateDirectory(_dir);
        _ffmpeg = Path.Combine(_dir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        File.WriteAllText(_ffmpeg, "");
        _video = Path.Combine(_dir, "movie.mp4");
        File.WriteAllText(_video, "OLD");
        _srt = Path.Combine(_dir, "subtitle.en.srt");
        File.WriteAllText(_srt, "1\n00:00:01,000 --> 00:00:02,000\nhi\n");
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private FfmpegSubtitleEmbedder Embedder(Func<ToolRun, CancellationToken, Task<ToolResult>> run) =>
        new(new YtDlpEngine(() => new ListerContext(Path.Combine(_dir, "yt-dlp"), _dir, null, "", _dir), run));

    private static readonly SubtitleFile[] One = Array.Empty<SubtitleFile>();

    private SubtitleFile[] Files => new[] { new SubtitleFile("en", _srt) };

    [Fact]
    public async Task On_success_the_new_file_replaces_the_video_and_no_temporary_file_is_left()
    {
        ToolRun? seen = null;
        var e = Embedder((run, _) => { seen = run; File.WriteAllText(run.Arguments[^1], "NEW"); return Task.FromResult(new ToolResult(0, "", "")); });

        var result = await e.EmbedAsync(_video, Files, CancellationToken.None);

        Assert.True(result.Embedded);
        Assert.Equal("NEW", File.ReadAllText(_video));
        Assert.Equal(_ffmpeg, seen!.FileName);
        Assert.DoesNotContain(Directory.GetFiles(_dir), f => f.Contains("subtmp"));
    }

    [Fact]
    public async Task When_ffmpeg_fails_the_video_stays_as_it_was_and_the_subtitles_are_saved_beside_it()
    {
        var e = Embedder((run, _) => { File.WriteAllText(run.Arguments[^1], "HALF"); return Task.FromResult(new ToolResult(1, "", "boom")); });

        var result = await e.EmbedAsync(_video, Files, CancellationToken.None);

        Assert.False(result.Embedded);
        Assert.Equal("OLD", File.ReadAllText(_video));
        Assert.Equal(Path.Combine(_dir, "movie.en.srt"), Assert.Single(result.Sidecars));
        Assert.True(File.Exists(Path.Combine(_dir, "movie.en.srt")));
        Assert.DoesNotContain(Directory.GetFiles(_dir), f => f.Contains("subtmp"));
    }

    [Fact]
    public async Task A_container_that_cannot_hold_subtitles_gets_sidecars_without_running_ffmpeg()
    {
        string webm = Path.Combine(_dir, "clip.webm");
        File.WriteAllText(webm, "OLD");
        bool ran = false;
        var e = Embedder((_, _) => { ran = true; return Task.FromResult(new ToolResult(0, "", "")); });

        var result = await e.EmbedAsync(webm, Files, CancellationToken.None);

        Assert.False(ran);
        Assert.False(result.Embedded);
        Assert.Contains("cannot hold", result.Reason);
        Assert.True(File.Exists(Path.Combine(_dir, "clip.en.srt")));
    }

    [Fact]
    public async Task A_missing_ffmpeg_is_reported_and_the_subtitles_are_kept_beside_the_video()
    {
        var e = Embedder((_, _) => throw new Win32Exception("not found"));

        var result = await e.EmbedAsync(_video, Files, CancellationToken.None);

        Assert.False(result.Embedded);
        Assert.Contains("ffmpeg", result.Reason);
        Assert.Single(result.Sidecars);
    }

    [Fact]
    public async Task Cancelling_leaves_no_temporary_file_and_throws()
    {
        var e = Embedder((run, _) => { File.WriteAllText(run.Arguments[^1], "HALF"); throw new OperationCanceledException(); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => e.EmbedAsync(_video, Files, CancellationToken.None));

        Assert.Equal("OLD", File.ReadAllText(_video));
        Assert.DoesNotContain(Directory.GetFiles(_dir), f => f.Contains("subtmp"));
    }

    [Fact]
    public async Task No_files_means_nothing_to_do()
    {
        var e = Embedder((_, _) => throw new InvalidOperationException("must not run"));

        var result = await e.EmbedAsync(_video, One, CancellationToken.None);

        Assert.False(result.Embedded);
    }
}
