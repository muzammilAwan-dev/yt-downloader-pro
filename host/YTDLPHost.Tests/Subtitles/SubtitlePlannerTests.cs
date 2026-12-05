using Xunit;
using YTDLPHost.Subtitles;

namespace YTDLPHost.Tests.Subtitles;

/// <summary>How a choice of tracks becomes yt-dlp runs (docs/SUBTITLES.md): unrestricted tracks together, every translated track alone and after a pause.</summary>
public class SubtitlePlannerTests
{
    private const string Template = "/tmp/v/video.%(ext)s";

    private static SubtitleSelection Up(string l) => new(l, SubtitleKind.Uploaded);
    private static SubtitleSelection Auto(string l) => new(l, SubtitleKind.AutoOriginal);
    private static SubtitleSelection Tr(string l) => new(l, SubtitleKind.AutoTranslated);

    [Fact]
    public void Nothing_chosen_means_no_runs() => Assert.Empty(SubtitlePlanner.Plan(Array.Empty<SubtitleSelection>(), Template));

    [Fact]
    public void Uploaded_and_original_tracks_share_one_run_without_any_sleep()
    {
        var steps = SubtitlePlanner.Plan(new[] { Up("en"), Up("fr"), Auto("en-orig") }, Template);

        var step = Assert.Single(steps);
        Assert.False(step.Translated);
        Assert.Equal(0, step.PauseBeforeSeconds);
        Assert.Equal(new[]
        {
            "--skip-download", "--no-playlist", "--write-subs", "--write-auto-subs", "--sub-langs", "en,fr,en-orig",
            "--sub-format", "vtt/best", "--convert-subs", "srt", "-o", "subtitle:" + Template
        }, step.Arguments);
    }

    [Fact]
    public void Only_uploaded_tracks_do_not_ask_for_machine_captions()
    {
        var args = SubtitlePlanner.Plan(new[] { Up("en") }, Template).Single().Arguments;

        Assert.Contains("--write-subs", args);
        Assert.DoesNotContain("--write-auto-subs", args);
    }

    [Fact]
    public void Only_a_machine_original_does_not_ask_for_uploaded_ones()
    {
        var args = SubtitlePlanner.Plan(new[] { Auto("en-orig") }, Template).Single().Arguments;

        Assert.Contains("--write-auto-subs", args);
        Assert.DoesNotContain("--write-subs", args);
    }

    [Fact]
    public void Every_translated_track_gets_its_own_run_that_sleeps_before_it_downloads()
    {
        var steps = SubtitlePlanner.Plan(new[] { Up("en"), Tr("de"), Tr("fr") }, Template);

        Assert.Equal(3, steps.Count);
        Assert.False(steps[0].Translated);
        Assert.All(steps.Skip(1), s => Assert.True(s.Translated));
        Assert.Equal(new[] { 0, SubtitlePlanner.PauseBetweenRunsSeconds, SubtitlePlanner.PauseBetweenRunsSeconds }, steps.Select(s => s.PauseBeforeSeconds));

        var de = steps[1].Arguments.ToList();
        Assert.Equal("de", de[de.IndexOf("--sub-langs") + 1]);
        Assert.Equal("61", de[de.IndexOf("--sleep-subtitles") + 1]);
        Assert.Contains("--write-auto-subs", de);
        Assert.DoesNotContain("--write-subs", de);
        Assert.DoesNotContain("--sleep-subtitles", steps[0].Arguments);
    }

    [Fact]
    public void A_lone_translated_track_starts_at_once()
    {
        var step = Assert.Single(SubtitlePlanner.Plan(new[] { Tr("de") }, Template));

        Assert.Equal(0, step.PauseBeforeSeconds);
    }

    [Fact]
    public void A_language_chosen_twice_and_invalid_codes_are_dropped()
    {
        var steps = SubtitlePlanner.Plan(new[] { Up("en"), Auto("EN"), Up("en.*"), Up("-evil"), Up("a b") }, Template);

        Assert.Equal(new[] { "en" }, Assert.Single(steps).Tracks.Select(t => t.Lang));
    }

    [Fact]
    public void The_number_of_tracks_is_capped()
    {
        var many = Enumerable.Range(0, 100).Select(i => Up("l" + i));

        var steps = SubtitlePlanner.Plan(many, Template);

        Assert.Equal(SubtitlePlanner.MaxSelected, Assert.Single(steps).Tracks.Count);
    }
}
