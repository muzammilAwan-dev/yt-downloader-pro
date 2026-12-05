using Xunit;
using YTDLPHost.Subtitles;

namespace YTDLPHost.Tests.Subtitles;

/// <summary>Sorting a video's subtitle tracks into uploaded / original machine / translated machine, and choosing the one to tick.</summary>
public class SubtitleCatalogTests
{
    private const string Orig = "https://www.youtube.com/api/timedtext?v=abc&lang={0}&kind=asr&fmt=vtt";
    private const string Translated = "https://www.youtube.com/api/timedtext?v=abc&lang={0}&kind=asr&tlang={1}&fmt=vtt";
    private const string Manual = "https://www.youtube.com/api/timedtext?v=abc&lang={0}&fmt=vtt";

    private static string Track(string url, string? name = null) =>
        name == null ? $"[{{\"ext\":\"vtt\",\"url\":\"{url}\"}}]" : $"[{{\"ext\":\"vtt\",\"url\":\"{url}\",\"name\":\"{name}\"}}]";

    private static string Video(string? language, string subtitles = "", string auto = "") =>
        "{" + (language == null ? "" : $"\"language\":\"{language}\",") + $"\"id\":\"abc\",\"subtitles\":{{{subtitles}}},\"automatic_captions\":{{{auto}}}}}";

    private static SubtitleTrack Find(SubtitleListing l, string lang) => Assert.Single(l.Tracks, t => t.Lang == lang);

    [Fact]
    public void A_spanish_video_with_only_machine_captions_offers_the_original_and_the_translations_apart()
    {
        var listing = SubtitleCatalog.Parse(Video("es", auto:
            $"\"es-orig\":{Track(string.Format(Orig, "es"))}," +
            $"\"es\":{Track(string.Format(Orig, "es"))}," +
            $"\"en\":{Track(string.Format(Translated, "es", "en"))}," +
            $"\"fr\":{Track(string.Format(Translated, "es", "fr"))}"));

        Assert.Equal(SubtitleKind.AutoOriginal, Find(listing, "es-orig").Kind);
        Assert.DoesNotContain(listing.Tracks, t => t.Lang == "es");              // the duplicate of es-orig is dropped
        Assert.Equal(SubtitleKind.AutoTranslated, Find(listing, "en").Kind);    // plain "en" on a Spanish video is a TRANSLATION: the 429 trap
        Assert.Equal(SubtitleKind.AutoTranslated, Find(listing, "fr").Kind);
        Assert.Equal("es-orig", listing.Default!.Lang);
    }

    [Fact]
    public void Uploaded_tracks_come_first_and_the_one_in_the_video_language_is_the_default()
    {
        var listing = SubtitleCatalog.Parse(Video("en",
            subtitles: $"\"fr\":{Track(string.Format(Manual, "fr"), "French")},\"en\":{Track(string.Format(Manual, "en"), "English")}",
            auto: $"\"en-orig\":{Track(string.Format(Orig, "en"))},\"de\":{Track(string.Format(Translated, "en", "de"))}"));

        Assert.Equal(new[] { "en", "fr", "en-orig", "de" }, listing.Tracks.Select(t => t.Lang));
        Assert.Equal(new[] { SubtitleKind.Uploaded, SubtitleKind.Uploaded, SubtitleKind.AutoOriginal, SubtitleKind.AutoTranslated }, listing.Tracks.Select(t => t.Kind));
        Assert.Equal("en", listing.Default!.Lang);
        Assert.Equal("English", Find(listing, "en").Name);
    }

    [Fact]
    public void A_regional_uploaded_track_counts_as_the_video_language()
    {
        var listing = SubtitleCatalog.Parse(Video("en", subtitles: $"\"en-GB\":{Track(string.Format(Manual, "en-GB"))},\"es\":{Track(string.Format(Manual, "es"))}"));

        Assert.Equal("en-GB", listing.Default!.Lang);
    }

    [Fact]
    public void Without_an_uploaded_track_in_the_video_language_the_machine_original_is_ticked_before_another_languages_upload()
    {
        var listing = SubtitleCatalog.Parse(Video("en",
            subtitles: $"\"es\":{Track(string.Format(Manual, "es"))}",
            auto: $"\"en-orig\":{Track(string.Format(Orig, "en"))}"));

        Assert.Equal("en-orig", listing.Default!.Lang);
    }

    [Fact]
    public void When_the_video_language_is_unknown_the_first_uploaded_track_is_the_default_and_nothing_translated_ever_is()
    {
        var withUpload = SubtitleCatalog.Parse(Video(null, subtitles: $"\"ja\":{Track(string.Format(Manual, "ja"))}"));
        var onlyTranslated = SubtitleCatalog.Parse(Video(null, auto: $"\"de\":{Track(string.Format(Translated, "en", "de"))}"));

        Assert.Equal("ja", withUpload.Default!.Lang);
        Assert.Null(onlyTranslated.Default);
    }

    [Fact]
    public void A_machine_track_with_the_name_of_an_uploaded_one_is_not_listed_twice()
    {
        var listing = SubtitleCatalog.Parse(Video("en",
            subtitles: $"\"en\":{Track(string.Format(Manual, "en"))}",
            auto: $"\"en\":{Track(string.Format(Orig, "en"))}"));

        Assert.Equal(SubtitleKind.Uploaded, Assert.Single(listing.Tracks).Kind);
    }

    [Fact]
    public void A_track_without_a_url_is_treated_as_translated_never_as_original()
    {
        var listing = SubtitleCatalog.Parse(Video("en", auto: "\"de\":[{\"ext\":\"vtt\"}]"));

        Assert.Equal(SubtitleKind.AutoTranslated, Find(listing, "de").Kind);
    }

    [Fact]
    public void Live_chat_and_keys_that_are_not_language_codes_are_ignored()
    {
        var listing = SubtitleCatalog.Parse(Video("en",
            subtitles: $"\"live_chat\":{Track("https://x/y")},\"en.*\":{Track("https://x/y")},\"all\":{Track(string.Format(Manual, "all"))}"));

        Assert.Equal(new[] { "all" }, listing.Tracks.Select(t => t.Lang));   // "all" is a harmless plain word; "en.*" would be a regex and is refused
    }

    [Fact]
    public void Names_lose_control_characters_and_are_cut()
    {
        var listing = SubtitleCatalog.Parse(Video("en", subtitles: $"\"en\":[{{\"url\":\"https://x/y\",\"name\":\"Eng\\u0007lish{new string('x', 200)}\"}}]"));

        var name = Find(listing, "en").Name;
        Assert.StartsWith("English", name);
        Assert.Equal(80, name.Length);
    }

    [Fact]
    public void A_video_without_any_subtitles_gives_an_empty_listing()
    {
        var listing = SubtitleCatalog.Parse("{\"id\":\"abc\"}");

        Assert.Empty(listing.Tracks);
        Assert.Null(listing.Default);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2,3]")]
    public void Anything_that_is_not_one_video_is_refused(string text) =>
        Assert.Throws<FormatException>(() => SubtitleCatalog.Parse(text));
}
