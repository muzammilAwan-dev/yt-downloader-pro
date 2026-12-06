using System.Text.Json;
using Xunit;
using YTDLPHost.Models;
using YTDLPHost.Subtitles;

namespace YTDLPHost.Tests.Subtitles;

/// <summary>The subtitle choice is saved with the history, so a download that is resumed after a restart still gets its subtitles. History uses System.Text.Json.</summary>
public class DownloadTaskHistoryTests
{
    [Fact]
    public void The_subtitle_choice_survives_a_save_and_load()
    {
        var task = new DownloadTask
        {
            SubtitleUrl = "https://www.youtube.com/watch?v=abcdefghijk",
            SubtitleTracks = new List<SubtitleSelection> { new("en", SubtitleKind.Uploaded), new("de", SubtitleKind.AutoTranslated) },
            CookiePayload = "SECRET-COOKIES"
        };

        string json = JsonSerializer.Serialize(new List<DownloadTask> { task }, new JsonSerializerOptions { WriteIndented = true });
        var back = JsonSerializer.Deserialize<List<DownloadTask>>(json)!.Single();

        Assert.Equal(task.SubtitleUrl, back.SubtitleUrl);
        Assert.Equal(new[] { ("en", SubtitleKind.Uploaded), ("de", SubtitleKind.AutoTranslated) }, back.SubtitleTracks!.Select(t => (t.Lang, t.Kind)));
        Assert.DoesNotContain("SECRET-COOKIES", json);   // the choice is saved, the login never is
    }

    [Fact]
    public void An_old_history_without_the_choice_still_loads()
    {
        var back = JsonSerializer.Deserialize<List<DownloadTask>>("[{\"Title\":\"x\"}]")!.Single();

        Assert.Null(back.SubtitleTracks);
        Assert.Equal("", back.SubtitleUrl);
    }
}
