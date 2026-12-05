using System.Text.Json;
using System.Text.RegularExpressions;

namespace YTDLPHost.Subtitles
{
    /// <summary>
    /// Reads the subtitle tracks out of yt-dlp's video information (<c>yt-dlp -J</c>) and sorts them into the three kinds.
    /// Pure: no process, no file, no network.
    /// </summary>
    public static class SubtitleCatalog
    {
        public const int MaxTracks = 300;
        private const int MaxNameChars = 80;

        // YouTube marks a machine-translated track with tlang=<target language> in the track's URL; the original-language track has none.
        private static readonly Regex TranslatedUrl = new(@"[?&]tlang=", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <exception cref="FormatException">The text is not the video information of one video.</exception>
        public static SubtitleListing Parse(string json)
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 }); }
            catch (JsonException ex) { throw new FormatException("yt-dlp did not return readable video information.", ex); }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw new FormatException("yt-dlp did not return video information.");

                string? language = ReadString(root, "language");
                var tracks = new List<SubtitleTrack>();
                var uploadedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var (key, entries) in Properties(root, "subtitles"))
                {
                    if (!Usable(key)) continue;
                    tracks.Add(new SubtitleTrack(key, SubtitleKind.Uploaded, NameOf(entries, key)));
                    uploadedKeys.Add(key);
                }

                var auto = Properties(root, "automatic_captions").ToList();
                var autoKeys = new HashSet<string>(auto.Select(p => p.Key), StringComparer.OrdinalIgnoreCase);
                foreach (var (key, entries) in auto)
                {
                    // yt-dlp prefers an uploaded track of the same name, so a machine track under that name is never what a download gets.
                    if (!Usable(key) || uploadedKeys.Contains(key)) continue;

                    SubtitleKind kind;
                    if (key.EndsWith("-orig", StringComparison.OrdinalIgnoreCase))
                    {
                        kind = SubtitleKind.AutoOriginal;
                    }
                    else
                    {
                        // No URL to look at means we cannot prove it is the original: treat it as translated (slow but safe), never the reverse.
                        string? url = FirstUrl(entries);
                        kind = url != null && !TranslatedUrl.IsMatch(url) ? SubtitleKind.AutoOriginal : SubtitleKind.AutoTranslated;

                        // The original shows up twice ("en" and "en-orig"): keep the "-orig" one, it is the name yt-dlp documents.
                        if (kind == SubtitleKind.AutoOriginal && autoKeys.Contains(key + "-orig")) continue;
                    }
                    tracks.Add(new SubtitleTrack(key, kind, NameOf(entries, key)));
                }

                var sorted = tracks
                    .OrderBy(t => t.Kind)
                    .ThenBy(t => t.Lang, StringComparer.OrdinalIgnoreCase)
                    .Take(MaxTracks)
                    .ToList();

                return new SubtitleListing(language, sorted, ChooseDefault(language, sorted));
            }
        }

        /// <summary>
        /// What to tick for the user: the creator's track in the video's language; else the machine captions in the video's language;
        /// else the first creator track. A translated track is never the default.
        /// </summary>
        public static SubtitleTrack? ChooseDefault(string? videoLanguage, IReadOnlyList<SubtitleTrack> tracks)
        {
            var uploaded = tracks.Where(t => t.Kind == SubtitleKind.Uploaded).ToList();
            if (videoLanguage != null)
            {
                var exact = uploaded.FirstOrDefault(t => string.Equals(t.Lang, videoLanguage, StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;
                var sameLanguage = uploaded.FirstOrDefault(t => SubtitleLang.SameLanguage(t.Lang, videoLanguage));
                if (sameLanguage != null) return sameLanguage;
            }
            return tracks.FirstOrDefault(t => t.Kind == SubtitleKind.AutoOriginal) ?? uploaded.FirstOrDefault();
        }

        private static bool Usable(string key) => SubtitleLang.IsValid(key) && !key.Equals("live_chat", StringComparison.OrdinalIgnoreCase);

        private static IEnumerable<(string Key, JsonElement Entries)> Properties(JsonElement root, string name)
        {
            if (!root.TryGetProperty(name, out var obj) || obj.ValueKind != JsonValueKind.Object) yield break;
            foreach (var p in obj.EnumerateObject()) yield return (p.Name, p.Value);
        }

        private static string? ReadString(JsonElement element, string name) =>
            element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
                ? v.GetString() : null;

        private static string? FirstUrl(JsonElement entries) => FirstString(entries, "url");

        private static string NameOf(JsonElement entries, string fallback)
        {
            string name = FirstString(entries, "name") ?? fallback;
            name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (name.Length == 0) name = fallback;
            return name.Length <= MaxNameChars ? name : name[..MaxNameChars];
        }

        private static string? FirstString(JsonElement entries, string property)
        {
            if (entries.ValueKind != JsonValueKind.Array) return null;
            foreach (var entry in entries.EnumerateArray())
                if (entry.ValueKind == JsonValueKind.Object) { var s = ReadString(entry, property); if (s != null) return s; }
            return null;
        }
    }
}
