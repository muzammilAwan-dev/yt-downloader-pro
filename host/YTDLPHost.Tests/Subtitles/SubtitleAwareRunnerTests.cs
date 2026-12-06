using Xunit;
using YTDLPHost.Models;
using YTDLPHost.Services;
using YTDLPHost.Subtitles;

namespace YTDLPHost.Tests.Subtitles;

/// <summary>The wrapper that runs the subtitle job beside the video: ordering, what the card says, and the promise that a subtitle problem never costs the video.</summary>
public class SubtitleAwareRunnerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ytdlp-aware-" + Guid.NewGuid().ToString("N"));
    private readonly string _video;

    public SubtitleAwareRunnerTests()
    {
        Directory.CreateDirectory(_dir);
        _video = Path.Combine(_dir, "movie.mp4");
        File.WriteAllText(_video, "VIDEO");
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    // ------------------------------------------------------------------ fakes

    private sealed class FakeInner : IDownloadRunner
    {
        public Func<DownloadTask, Task> OnExecute { get; set; } = _ => Task.CompletedTask;
        public bool Cancelled { get; private set; }
#pragma warning disable CS0067 // part of the interface; these fakes raise only what a test needs
        public event EventHandler<ProgressEventArgs>? OnProgressUpdate;
        public event EventHandler<CompleteEventArgs>? OnDownloadComplete;
        public event EventHandler<DownloadErrorEventArgs>? OnDownloadError;
        public event EventHandler<ExtractedInfoEventArgs>? OnInfoExtracted;
#pragma warning restore CS0067
        public void RaiseComplete(DownloadTask t, string path) => OnDownloadComplete?.Invoke(this, new CompleteEventArgs(t.Id, path, "title"));
        public Task ExecuteAsync(DownloadTask task) => OnExecute(task);
        public void Cancel() => Cancelled = true;
        public void Dispose() { }
    }

    private sealed class FakeDownloader : ISubtitleDownloader
    {
        public Func<CancellationToken, string, Task<SubtitleOutcome>> OnDownload { get; set; } = (_, _) => Task.FromResult(new SubtitleOutcome(Array.Empty<SubtitleFile>(), Array.Empty<SubtitleFailure>()));
        public int Calls;
        public string? CookiesSeen, UserAgentSeen, UrlSeen;
        public CancellationToken Token;

        public Task<SubtitleOutcome> DownloadAsync(string url, string? cookies, string? userAgent, IReadOnlyList<SubtitleSelection> selection, string workDirectory, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            UrlSeen = url; CookiesSeen = cookies; UserAgentSeen = userAgent; Token = ct;
            return OnDownload(ct, workDirectory);
        }
    }

    private sealed class FakeEmbedder : ISubtitleEmbedder
    {
        public Func<string, IReadOnlyList<SubtitleFile>, Task<EmbedResult>> OnEmbed { get; set; } = (_, _) => Task.FromResult(new EmbedResult(true, Array.Empty<string>(), null));
        public int Calls; public string? VideoSeen;
        public Task<EmbedResult> EmbedAsync(string videoPath, IReadOnlyList<SubtitleFile> files, CancellationToken ct) { Interlocked.Increment(ref Calls); VideoSeen = videoPath; return OnEmbed(videoPath, files); }
    }

    private static SubtitleOutcome Outcome(string[] ok, params (string Lang, string Reason)[] failed) =>
        new(ok.Select(l => new SubtitleFile(l, "/t/subtitle." + l + ".srt")).ToList(), failed.Select(f => new SubtitleFailure(f.Lang, f.Reason)).ToList());

    private DownloadTask Task_(bool withTracks = true) => new()
    {
        Command = "yt-dlp --user-agent \"UA/9\" https://www.youtube.com/watch?v=abcdefghijk",
        CookiePayload = "# Netscape HTTP Cookie File",
        SubtitleUrl = withTracks ? "https://www.youtube.com/watch?v=abcdefghijk" : "",
        SubtitleTracks = withTracks ? new List<SubtitleSelection> { new("en", SubtitleKind.Uploaded) } : null
    };

    private (SubtitleAwareRunner Runner, FakeInner Inner, FakeDownloader Dl, FakeEmbedder Em) Build()
    {
        var inner = new FakeInner();
        var dl = new FakeDownloader();
        var em = new FakeEmbedder();
        var runner = new SubtitleAwareRunner(inner, new SubtitleServices(dl, em, () => _dir));
        return (runner, inner, dl, em);
    }

    private static Task Finish(FakeInner inner, DownloadTask t, string path)
    {
        t.Status = DownloadStatus.Completed;
        t.OutputPath = path;
        inner.RaiseComplete(t, path);
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ tests

    [Fact]
    public async Task A_download_without_subtitle_choices_passes_straight_through()
    {
        var (runner, inner, dl, em) = Build();
        var t = Task_(withTracks: false);
        inner.OnExecute = task => Finish(inner, task, _video);

        await runner.ExecuteAsync(t);

        Assert.Equal(0, dl.Calls);
        Assert.Equal(0, em.Calls);
        Assert.Equal("", t.ResultNote);
    }

    [Fact]
    public async Task The_subtitle_job_starts_while_the_video_is_still_downloading()
    {
        var (runner, inner, dl, em) = Build();
        var t = Task_();
        var subtitleStarted = new TaskCompletionSource();
        dl.OnDownload = (_, _) => { subtitleStarted.SetResult(); return Task.FromResult(Outcome(new[] { "en" })); };
        inner.OnExecute = async task =>
        {
            // the video cannot finish before the subtitle job has started: if the wrapper waited for the video first, this would never complete
            await subtitleStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Finish(inner, task, _video);
        };

        await runner.ExecuteAsync(t);

        Assert.Equal("Subtitles added: en", t.ResultNote);
        Assert.Equal(_video, em.VideoSeen);
        Assert.Equal("https://www.youtube.com/watch?v=abcdefghijk", dl.UrlSeen);
        Assert.Equal("# Netscape HTTP Cookie File", dl.CookiesSeen);
        Assert.Equal("UA/9", dl.UserAgentSeen);
    }

    [Fact]
    public async Task Missing_tracks_are_named_with_their_reason_on_the_one_line_of_the_card()
    {
        var (runner, inner, dl, _) = Build();
        var t = Task_();
        t.ResultNote = "1 saved";
        dl.OnDownload = (_, _) => Task.FromResult(Outcome(new[] { "en" }, ("de", "YouTube is limiting subtitle requests right now."), ("fr", "YouTube is limiting subtitle requests right now.")));
        inner.OnExecute = task => Finish(inner, task, _video);

        await runner.ExecuteAsync(t);

        Assert.Equal("1 saved · Subtitles added: en · not available: de, fr: YouTube is limiting subtitle requests right now", t.ResultNote);
        Assert.Equal(DownloadStatus.Completed, t.Status);   // a subtitle problem never turns the video into a failure
    }

    [Fact]
    public async Task When_no_track_arrives_the_video_stays_completed_and_the_card_says_so()
    {
        var (runner, inner, dl, em) = Build();
        var t = Task_();
        dl.OnDownload = (_, _) => Task.FromResult(Outcome(Array.Empty<string>(), ("en", "YouTube refused this track.")));
        inner.OnExecute = task => Finish(inner, task, _video);

        await runner.ExecuteAsync(t);

        Assert.Equal("Subtitles failed: en: YouTube refused this track", t.ResultNote);
        Assert.Equal(0, em.Calls);
        Assert.Equal(DownloadStatus.Completed, t.Status);
    }

    [Fact]
    public async Task A_job_that_blows_up_is_reported_like_any_other_failure_and_the_video_is_untouched()
    {
        var (runner, inner, dl, em) = Build();
        var t = Task_();
        dl.OnDownload = (_, _) => throw new InvalidOperationException(@"C:\secret\path");
        inner.OnExecute = task => Finish(inner, task, _video);

        await runner.ExecuteAsync(t);

        Assert.Equal("Subtitles failed: en: The subtitles could not be downloaded", t.ResultNote);
        Assert.DoesNotContain("secret", t.ResultNote);
        Assert.Equal(0, em.Calls);
    }

    [Fact]
    public async Task When_the_tracks_cannot_be_put_into_the_video_the_card_says_where_they_went()
    {
        var (runner, inner, dl, em) = Build();
        var t = Task_();
        dl.OnDownload = (_, _) => Task.FromResult(Outcome(new[] { "en" }));
        em.OnEmbed = (_, _) => Task.FromResult(new EmbedResult(false, new[] { "/v/movie.en.srt" }, "The video is open in another program."));
        inner.OnExecute = task => Finish(inner, task, _video);

        await runner.ExecuteAsync(t);

        Assert.Equal("Subtitles saved next to the video: en (The video is open in another program)", t.ResultNote);
    }

    [Fact]
    public async Task A_failed_video_cancels_the_subtitle_job_and_embeds_nothing()
    {
        var (runner, inner, dl, em) = Build();
        var t = Task_();
        var running = new TaskCompletionSource();
        dl.OnDownload = async (ct, _) => { running.SetResult(); await Task.Delay(Timeout.Infinite, ct); return Outcome(Array.Empty<string>()); };
        inner.OnExecute = async task => { await running.Task; task.Status = DownloadStatus.Error; };

        await runner.ExecuteAsync(t);

        Assert.True(dl.Token.IsCancellationRequested);
        Assert.Equal(0, em.Calls);
        Assert.Equal("", t.ResultNote);
    }

    [Fact]
    public async Task Cancel_stops_both_the_video_and_the_subtitle_job()
    {
        var (runner, inner, dl, _) = Build();
        var t = Task_();
        var running = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        dl.OnDownload = async (ct, _) => { running.SetResult(); await Task.Delay(Timeout.Infinite, ct); return Outcome(Array.Empty<string>()); };
        inner.OnExecute = async _ => await release.Task;

        var execution = runner.ExecuteAsync(t);
        await running.Task;
        runner.Cancel();
        release.SetResult();
        await execution;

        Assert.True(inner.Cancelled);
        Assert.True(dl.Token.IsCancellationRequested);
        Assert.Equal("", t.ResultNote);
    }

    [Fact]
    public async Task Cancelling_while_the_tracks_are_being_added_restores_the_note_and_keeps_the_video()
    {
        var (runner, inner, dl, em) = Build();
        var t = Task_();
        var inEmbed = new TaskCompletionSource();
        dl.OnDownload = (_, _) => Task.FromResult(Outcome(new[] { "en" }));
        em.OnEmbed = async (_, _) => { inEmbed.SetResult(); await Task.Delay(Timeout.Infinite, dl.Token); return new EmbedResult(true, Array.Empty<string>(), null); };
        inner.OnExecute = task => Finish(inner, task, _video);

        var execution = runner.ExecuteAsync(t);
        await inEmbed.Task;
        Assert.Equal(SubtitleAwareRunner.Adding, t.ResultNote);
        runner.Cancel();
        await execution;

        Assert.Equal("", t.ResultNote);
        Assert.Equal("VIDEO", File.ReadAllText(_video));
    }

    [Fact]
    public async Task The_temporary_subtitle_folder_is_removed_in_every_case()
    {
        var (runner, inner, dl, _) = Build();
        var t = Task_();
        string? work = null;
        dl.OnDownload = (_, dir) => { work = dir; Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, "subtitle.en.srt"), "x"); return Task.FromResult(Outcome(new[] { "en" })); };
        inner.OnExecute = task => Finish(inner, task, _video);

        await runner.ExecuteAsync(t);

        Assert.NotNull(work);
        Assert.False(Directory.Exists(work));
    }

    [Fact]
    public async Task The_wrapper_forwards_the_runner_events_so_the_queue_sees_one_runner()
    {
        var (runner, inner, _, _) = Build();
        var t = Task_(withTracks: false);
        var seen = new List<string>();
        runner.OnDownloadComplete += (_, e) => seen.Add(e.FilePath);
        inner.OnExecute = task => Finish(inner, task, _video);

        await runner.ExecuteAsync(t);

        Assert.Equal(new[] { _video }, seen);
    }

    [Fact]
    public async Task The_summary_wording()
    {
        Assert.Equal("Subtitles added: en, fr", SubtitleSummary.Describe(Outcome(new[] { "en", "fr" }), new EmbedResult(true, Array.Empty<string>(), null)));
        Assert.Equal("Subtitles failed.", SubtitleSummary.Describe(Outcome(Array.Empty<string>()), null));
        Assert.Equal("Subtitles could not be added (ffmpeg is not available)", SubtitleSummary.Describe(Outcome(new[] { "en" }), new EmbedResult(false, Array.Empty<string>(), "ffmpeg is not available.")));
        await Task.CompletedTask;
    }
}
