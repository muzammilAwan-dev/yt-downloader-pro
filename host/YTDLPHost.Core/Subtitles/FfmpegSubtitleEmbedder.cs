using YTDLPHost.Services;

namespace YTDLPHost.Subtitles
{
    /// <param name="Embedded">The tracks are inside the video file now.</param>
    /// <param name="Sidecars">When not embedded: the subtitle files that were saved next to the video instead.</param>
    /// <param name="Reason">When not embedded: why, in plain words.</param>
    public sealed record EmbedResult(bool Embedded, IReadOnlyList<string> Sidecars, string? Reason);

    public interface ISubtitleEmbedder
    {
        /// <summary>Puts the tracks into the finished video. If that is not possible the files are saved next to it instead; the video itself is never lost.</summary>
        Task<EmbedResult> EmbedAsync(string videoPath, IReadOnlyList<SubtitleFile> files, CancellationToken cancellationToken);
    }

    /// <summary>Pure: the ffmpeg arguments for adding subtitle tracks to a video, and the language codes ffmpeg wants.</summary>
    public static class FfmpegSubtitleArgs
    {
        /// <returns>null when the container cannot hold text subtitles (webm, audio files, ...); <paramref name="reason"/> then says so.</returns>
        public static List<string>? TryBuild(string videoPath, string outputPath, IReadOnlyList<SubtitleFile> files, out string? reason)
        {
            reason = null;
            string codec;
            switch (Path.GetExtension(videoPath).ToLowerInvariant())
            {
                case ".mp4": case ".m4v": case ".mov": codec = "mov_text"; break;
                case ".mkv": codec = "srt"; break;
                default:
                    reason = "This file type cannot hold subtitles.";
                    return null;
            }
            if (files.Count == 0) { reason = "There are no subtitles to add."; return null; }

            var args = new List<string> { "-y", "-nostdin", "-hide_banner", "-loglevel", "error", "-i", videoPath };
            foreach (var f in files) { args.Add("-i"); args.Add(f.Path); }

            args.AddRange(new[] { "-map", "0" });
            for (int i = 0; i < files.Count; i++) { args.Add("-map"); args.Add($"{i + 1}:0"); }

            args.AddRange(new[] { "-dn", "-ignore_unknown", "-c", "copy", "-c:s", codec });
            for (int i = 0; i < files.Count; i++)
            {
                string? iso = Iso639.ToThreeLetter(files[i].Lang);
                if (iso == null) continue;
                args.Add($"-metadata:s:s:{i}");
                args.Add("language=" + iso);
            }
            args.Add(outputPath);
            return args;
        }
    }

    public static class Iso639
    {
        // ISO 639-2/T codes for the languages YouTube offers; ffmpeg's mp4 and mkv writers want three letters ("eng"), not "en".
        private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
        {
            ["aa"]="aar",["af"]="afr",["am"]="amh",["ar"]="ara",["az"]="aze",["be"]="bel",["bg"]="bul",["bn"]="ben",["bs"]="bos",["ca"]="cat",["ceb"]="ceb",["co"]="cos",
            ["cs"]="ces",["cy"]="cym",["da"]="dan",["de"]="deu",["el"]="ell",["en"]="eng",["eo"]="epo",["es"]="spa",["et"]="est",["eu"]="eus",["fa"]="fas",["fi"]="fin",
            ["fil"]="fil",["fr"]="fra",["fy"]="fry",["ga"]="gle",["gd"]="gla",["gl"]="glg",["gu"]="guj",["ha"]="hau",["haw"]="haw",["he"]="heb",["hi"]="hin",["hr"]="hrv",
            ["ht"]="hat",["hu"]="hun",["hy"]="hye",["id"]="ind",["ig"]="ibo",["is"]="isl",["it"]="ita",["iw"]="heb",["ja"]="jpn",["jv"]="jav",["ka"]="kat",["kk"]="kaz",
            ["km"]="khm",["kn"]="kan",["ko"]="kor",["ku"]="kur",["ky"]="kir",["la"]="lat",["lb"]="ltz",["lo"]="lao",["lt"]="lit",["lv"]="lav",["mg"]="mlg",["mi"]="mri",
            ["mk"]="mkd",["ml"]="mal",["mn"]="mon",["mr"]="mar",["ms"]="msa",["mt"]="mlt",["my"]="mya",["nb"]="nob",["ne"]="nep",["nl"]="nld",["no"]="nor",["ny"]="nya",
            ["pa"]="pan",["pl"]="pol",["ps"]="pus",["pt"]="por",["ro"]="ron",["ru"]="rus",["sd"]="snd",["si"]="sin",["sk"]="slk",["sl"]="slv",["sm"]="smo",["sn"]="sna",
            ["so"]="som",["sq"]="sqi",["sr"]="srp",["st"]="sot",["su"]="sun",["sv"]="swe",["sw"]="swa",["ta"]="tam",["te"]="tel",["tg"]="tgk",["th"]="tha",["tk"]="tuk",
            ["tr"]="tur",["tt"]="tat",["ug"]="uig",["uk"]="ukr",["ur"]="urd",["uz"]="uzb",["vi"]="vie",["xh"]="xho",["yi"]="yid",["yo"]="yor",["zh"]="zho",["zu"]="zul"
        };

        /// <summary>"en", "en-US", "en-orig", "zh-Hans" -> "eng", "eng", "eng", "zho"; a language this table does not know -> null (the track is added without a language tag).</summary>
        public static string? ToThreeLetter(string lang)
        {
            int dash = lang.IndexOfAny(new[] { '-', '_' });
            string baseCode = dash < 0 ? lang : lang[..dash];
            return Map.TryGetValue(baseCode, out var three) ? three : null;
        }
    }

    public sealed class FfmpegSubtitleEmbedder : ISubtitleEmbedder
    {
        private readonly YtDlpEngine _engine;

        public FfmpegSubtitleEmbedder(YtDlpEngine engine) => _engine = engine;

        public async Task<EmbedResult> EmbedAsync(string videoPath, IReadOnlyList<SubtitleFile> files, CancellationToken cancellationToken)
        {
            if (files.Count == 0) return new EmbedResult(false, Array.Empty<string>(), "There are no subtitles to add.");

            string folder = Path.GetDirectoryName(videoPath)!;
            string temp = Path.Combine(folder, Path.GetFileNameWithoutExtension(videoPath) + ".subtmp" + Path.GetExtension(videoPath));

            var args = FfmpegSubtitleArgs.TryBuild(videoPath, temp, files, out string? why);
            if (args == null) return Sidecars(videoPath, files, why);

            try
            {
                var result = await _engine.Runner(new ToolRun(_engine.FfmpegExecutable(), args), cancellationToken).ConfigureAwait(false);
                if (result.ExitCode != 0 || !File.Exists(temp))
                {
                    AppLogger.Log($"[SUBS] ffmpeg could not add the subtitles (exit {result.ExitCode}): {Tail(result.StdErr)}");
                    return Sidecars(videoPath, files, "The subtitles could not be added to the video.");
                }

                try { File.Move(temp, videoPath, overwrite: true); }
                catch (IOException)
                {
                    return Sidecars(videoPath, files, "The video is open in another program.");
                }
                return new EmbedResult(true, Array.Empty<string>(), null);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return Sidecars(videoPath, files, "ffmpeg is not available.");
            }
            finally
            {
                if (File.Exists(temp)) { try { File.Delete(temp); } catch { /* left behind only if something holds it */ } }
            }
        }

        /// <summary>Copies the subtitle files next to the video, named after it: movie.mp4 + en -> movie.en.srt (players pick these up on their own).</summary>
        private static EmbedResult Sidecars(string videoPath, IReadOnlyList<SubtitleFile> files, string? reason)
        {
            string stem = Path.Combine(Path.GetDirectoryName(videoPath)!, Path.GetFileNameWithoutExtension(videoPath));
            var saved = new List<string>();
            foreach (var f in files)
            {
                string target = $"{stem}.{f.Lang}{Path.GetExtension(f.Path)}";
                try { File.Copy(f.Path, target, overwrite: true); saved.Add(target); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLogger.Log($"[SUBS] Could not save {f.Lang} next to the video: {ex.Message}"); }
            }
            return new EmbedResult(false, saved, reason);
        }

        private static string Tail(string text) => text.Length <= 400 ? text.Trim() : text[^400..].Trim();
    }
}
