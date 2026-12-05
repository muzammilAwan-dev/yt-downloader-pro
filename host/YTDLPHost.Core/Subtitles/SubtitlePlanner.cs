namespace YTDLPHost.Subtitles
{
    /// <summary>One yt-dlp run that fetches subtitles. <see cref="Arguments"/> hold everything except the URL and the engine's own flags.</summary>
    public sealed record SubtitleStep(IReadOnlyList<SubtitleSelection> Tracks, bool Translated, int PauseBeforeSeconds, IReadOnlyList<string> Arguments);

    /// <summary>
    /// Turns the user's choice into yt-dlp runs. The rules come from how YouTube treats the three kinds (docs/SUBTITLES.md):
    ///  * creator tracks and original machine captions are not rate limited, so all of them go in ONE run (one extraction);
    ///  * every translated track gets its OWN run, so one refusal cannot abort the others, and it waits ~a minute (--sleep-subtitles) first.
    /// Pure: no process, no file.
    /// </summary>
    public static class SubtitlePlanner
    {
        public const int MaxSelected = 40;
        /// <summary>YouTube's own maintainers report that fewer than 60 s still gets HTTP 429 for translated tracks.</summary>
        public const int TranslatedSleepSeconds = 61;
        public const int PauseBetweenRunsSeconds = 2;

        /// <param name="outputTemplate">yt-dlp output template for the subtitle files, for example "C:\temp\abc\video.%(ext)s". yt-dlp adds ".&lt;lang&gt;" itself.</param>
        public static IReadOnlyList<SubtitleStep> Plan(IEnumerable<SubtitleSelection> selection, string outputTemplate)
        {
            var chosen = selection
                .Where(s => SubtitleLang.IsValid(s.Lang))
                .DistinctBy(s => s.Lang, StringComparer.OrdinalIgnoreCase)   // two tracks of one name would write the same file
                .Take(MaxSelected)
                .ToList();

            var steps = new List<SubtitleStep>();

            var direct = chosen.Where(s => s.Kind != SubtitleKind.AutoTranslated).ToList();
            if (direct.Count > 0)
                steps.Add(new SubtitleStep(direct, false, 0, Arguments(direct, false, outputTemplate)));

            foreach (var translated in chosen.Where(s => s.Kind == SubtitleKind.AutoTranslated))
            {
                var one = new List<SubtitleSelection> { translated };
                steps.Add(new SubtitleStep(one, true, steps.Count == 0 ? 0 : PauseBetweenRunsSeconds, Arguments(one, true, outputTemplate)));
            }

            return steps;
        }

        private static IReadOnlyList<string> Arguments(IReadOnlyList<SubtitleSelection> tracks, bool translated, string outputTemplate)
        {
            var args = new List<string> { "--skip-download", "--no-playlist" };

            // Creator tracks live under --write-subs, machine tracks (original or translated) under --write-auto-subs.
            if (tracks.Any(t => t.Kind == SubtitleKind.Uploaded)) args.Add("--write-subs");
            if (tracks.Any(t => t.Kind != SubtitleKind.Uploaded)) args.Add("--write-auto-subs");

            args.Add("--sub-langs");
            args.Add(string.Join(',', tracks.Select(t => t.Lang)));

            // srt is what every player and ffmpeg's mov_text/srt muxing handle; "vtt/best" lets yt-dlp fall back if a track has no vtt.
            args.Add("--sub-format"); args.Add("vtt/best");
            args.Add("--convert-subs"); args.Add("srt");

            if (translated) { args.Add("--sleep-subtitles"); args.Add(TranslatedSleepSeconds.ToString()); }

            args.Add("-o"); args.Add("subtitle:" + outputTemplate);
            return args;
        }
    }
}
