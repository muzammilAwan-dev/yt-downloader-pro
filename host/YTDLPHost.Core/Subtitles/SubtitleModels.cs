using System.Text.RegularExpressions;

namespace YTDLPHost.Subtitles
{
    /// <summary>
    /// The three kinds of YouTube subtitle track, which behave very differently (see docs/SUBTITLES.md):
    /// Uploaded = made by the creator, AutoOriginal = machine captions in the video's own language (yt-dlp calls them "xx-orig"),
    /// AutoTranslated = machine captions machine-translated into another language (YouTube answers these with HTTP 429 unless it is given ~a minute).
    /// </summary>
    public enum SubtitleKind { Uploaded, AutoOriginal, AutoTranslated }

    public static class SubtitleKinds
    {
        /// <summary>The names used on the wire between the extension and the host.</summary>
        public static string ToWire(SubtitleKind kind) => kind switch
        {
            SubtitleKind.Uploaded => "uploaded",
            SubtitleKind.AutoOriginal => "auto",
            _ => "translated"
        };

        public static bool TryParseWire(string? text, out SubtitleKind kind)
        {
            switch (text)
            {
                case "uploaded": kind = SubtitleKind.Uploaded; return true;
                case "auto": kind = SubtitleKind.AutoOriginal; return true;
                case "translated": kind = SubtitleKind.AutoTranslated; return true;
                default: kind = default; return false;
            }
        }
    }

    /// <summary>One track a video offers. <see cref="Lang"/> is the exact yt-dlp subtitle key ("en", "en-orig", "zh-Hans", "pt-en-US").</summary>
    public sealed record SubtitleTrack(string Lang, SubtitleKind Kind, string Name);

    /// <summary>A track the user picked.</summary>
    public sealed record SubtitleSelection(string Lang, SubtitleKind Kind);

    /// <param name="VideoLanguage">The video's own language when yt-dlp knows it.</param>
    /// <param name="Default">The track to tick for the user, or null when the video has none worth ticking.</param>
    public sealed record SubtitleListing(string? VideoLanguage, IReadOnlyList<SubtitleTrack> Tracks, SubtitleTrack? Default);

    public static class SubtitleLang
    {
        // A yt-dlp subtitle key is used inside --sub-langs, where each entry is a regular expression: only plain codes are allowed through.
        private static readonly Regex Pattern = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,31}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static bool IsValid(string? lang) => lang != null && Pattern.IsMatch(lang);

        /// <summary>True when both codes name the same language, ignoring the region or script ("en" = "en-US", "zh-Hans" = "zh").</summary>
        public static bool SameLanguage(string? a, string? b) =>
            !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) &&
            string.Equals(Base(a), Base(b), StringComparison.OrdinalIgnoreCase);

        private static string Base(string code)
        {
            int dash = code.IndexOfAny(new[] { '-', '_' });
            return dash < 0 ? code : code[..dash];
        }
    }
}
