using YTDLPHost.Models;
using YTDLPHost.Services;

namespace YTDLPHost.Subtitles
{
    public sealed record SubtitleServices(ISubtitleDownloader Downloader, ISubtitleEmbedder Embedder, Func<string> TempRoot);

    /// <summary>
    /// Wraps the real runner. For a download that carries subtitle choices it runs the subtitle job BESIDE the video (a second yt-dlp process),
    /// and when the video is done adds the tracks that arrived with ffmpeg. A subtitle problem can never fail or delay the video itself: at worst
    /// the finished card says which tracks are missing. Every other download passes straight through. The queue and the card see one runner
    /// and one item: there is no second progress line.
    /// </summary>
    public sealed class SubtitleAwareRunner : IDownloadRunner
    {
        public const string Adding = "Adding subtitles...";

        private readonly IDownloadRunner _inner;
        private readonly SubtitleServices _services;
        private CancellationTokenSource? _cts;
        private string _videoPath = "";

        public SubtitleAwareRunner(IDownloadRunner inner, SubtitleServices services)
        {
            _inner = inner;
            _services = services;
            _inner.OnProgressUpdate += (s, e) => OnProgressUpdate?.Invoke(this, e);
            _inner.OnDownloadError += (s, e) => OnDownloadError?.Invoke(this, e);
            _inner.OnInfoExtracted += (s, e) => OnInfoExtracted?.Invoke(this, e);
            _inner.OnDownloadComplete += (s, e) =>
            {
                _videoPath = e.FilePath ?? "";
                OnDownloadComplete?.Invoke(this, e);
            };
        }

        public event EventHandler<ProgressEventArgs>? OnProgressUpdate;
        public event EventHandler<CompleteEventArgs>? OnDownloadComplete;
        public event EventHandler<DownloadErrorEventArgs>? OnDownloadError;
        public event EventHandler<ExtractedInfoEventArgs>? OnInfoExtracted;

        public async Task ExecuteAsync(DownloadTask task)
        {
            var tracks = task.SubtitleTracks;
            if (tracks == null || tracks.Count == 0 || string.IsNullOrWhiteSpace(task.SubtitleUrl))
            {
                await _inner.ExecuteAsync(task).ConfigureAwait(false);
                return;
            }

            using var cts = new CancellationTokenSource();
            _cts = cts;
            string workDirectory = Path.Combine(_services.TempRoot(), "subs_" + task.Id.ToString("N"));
            string url = task.SubtitleUrl;
            string? cookies = string.IsNullOrWhiteSpace(task.CookiePayload) ? null : task.CookiePayload;
            string? userAgent = UserAgentOf(task.Command);

            // Starts now, not after the video: that is the whole point (the video usually takes longer than the subtitles).
            var subtitles = Task.Run(() => _services.Downloader.DownloadAsync(url, cookies, userAgent, tracks, workDirectory, cts.Token));

            try
            {
                await _inner.ExecuteAsync(task).ConfigureAwait(false);

                if (task.Status != DownloadStatus.Completed || cts.IsCancellationRequested)
                {
                    cts.Cancel();               // paused, cancelled or failed: the subtitles are not wanted any more
                    await Settle(subtitles).ConfigureAwait(false);
                    return;
                }

                string baseNote = task.ResultNote;
                task.ResultNote = Join(baseNote, Adding);
                RaiseChanged(task);

                string note;
                try { note = await FinishAsync(task, subtitles, cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { task.ResultNote = baseNote; RaiseChanged(task); return; }

                task.ResultNote = Join(baseNote, note);
                task.AppendLog("[SUBS] " + note);
                RaiseChanged(task);
            }
            finally
            {
                _cts = null;
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
                await Settle(subtitles).ConfigureAwait(false);
                try { if (Directory.Exists(workDirectory)) Directory.Delete(workDirectory, true); }
                catch (Exception ex) { AppLogger.Log($"[SUBS] Could not remove the temporary subtitle folder: {ex.Message}"); }
            }
        }

        public void Cancel()
        {
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
            _inner.Cancel();
        }

        public void Dispose() => _inner.Dispose();

        private async Task<string> FinishAsync(DownloadTask task, Task<SubtitleOutcome> subtitles, CancellationToken cancellationToken)
        {
            SubtitleOutcome outcome;
            try { outcome = await subtitles.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Log($"[SUBS] The subtitle job failed unexpectedly: {ex.Message}");
                return SubtitleSummary.Describe(new SubtitleOutcome(Array.Empty<SubtitleFile>(), task.SubtitleTracks!.Select(t => new SubtitleFailure(t.Lang, "The subtitles could not be downloaded.")).ToList()), null);
            }

            string video = File.Exists(_videoPath) ? _videoPath : File.Exists(task.OutputPath) ? task.OutputPath : "";
            if (outcome.Files.Count == 0) return SubtitleSummary.Describe(outcome, null);
            if (video.Length == 0)
                return SubtitleSummary.Describe(outcome, new EmbedResult(false, Array.Empty<string>(), "The video file was not found."));

            EmbedResult embed = await _services.Embedder.EmbedAsync(video, outcome.Files, cancellationToken).ConfigureAwait(false);
            return SubtitleSummary.Describe(outcome, embed);
        }

        private static async Task Settle(Task<SubtitleOutcome> subtitles)
        {
            try { await subtitles.ConfigureAwait(false); }
            catch (Exception) { /* cancelled, or already reported through the outcome */ }
        }

        private void RaiseChanged(DownloadTask task) =>
            OnProgressUpdate?.Invoke(this, new ProgressEventArgs(task.Id, task.Progress, task.Speed, task.Eta));

        private static string Join(string a, string b) => string.IsNullOrEmpty(a) ? b : a + " · " + b;

        private static string? UserAgentOf(string command)
        {
            var tokens = CommandTokenizer.Tokenize(command ?? "");
            if (tokens == null) return null;
            int i = tokens.IndexOf("--user-agent");
            return i >= 0 && i + 1 < tokens.Count ? tokens[i + 1] : null;
        }
    }

    /// <summary>The one line the finished card shows about subtitles (pure, so the wording is tested).</summary>
    public static class SubtitleSummary
    {
        public static string Describe(SubtitleOutcome outcome, EmbedResult? embed)
        {
            string missing = Failures(outcome.Failures);

            if (outcome.Files.Count == 0)
                return "Subtitles failed" + (missing.Length > 0 ? ": " + missing : ".");

            string langs = string.Join(", ", outcome.Files.Select(f => f.Lang));
            string line;
            if (embed == null || embed.Embedded) line = "Subtitles added: " + langs;
            else if (embed.Sidecars.Count > 0) line = $"Subtitles saved next to the video: {langs}" + (embed.Reason != null ? $" ({embed.Reason.TrimEnd('.')})" : "");
            else line = "Subtitles could not be added" + (embed.Reason != null ? $" ({embed.Reason.TrimEnd('.')})" : "");

            return missing.Length > 0 ? line + " · not available: " + missing : line;
        }

        /// <summary>"de, fr: YouTube is limiting subtitle requests right now; es: YouTube refused this track."</summary>
        private static string Failures(IReadOnlyList<SubtitleFailure> failures) =>
            string.Join("; ", failures.GroupBy(f => f.Reason).Select(g => $"{string.Join(", ", g.Select(f => f.Lang))}: {g.Key.TrimEnd('.')}"));
    }
}
