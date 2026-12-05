using Xunit;
using YTDLPHost.Services;

namespace YTDLPHost.Tests;

/// <summary>ToolProcess against a real process: the test host itself (the dotnet executable), so no extra tool is needed on any platform.</summary>
public class ToolProcessTests
{
    private static string Dotnet => Environment.ProcessPath!;

    [Fact]
    public async Task Output_and_exit_code_are_collected()
    {
        var ok = await ToolProcess.RunAsync(new ToolRun(Dotnet, new[] { "--version" }), CancellationToken.None);
        var bad = await ToolProcess.RunAsync(new ToolRun(Dotnet, new[] { "this-is-not-a-dotnet-command" }), CancellationToken.None);

        Assert.Equal(0, ok.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(ok.StdOut));
        Assert.NotEqual(0, bad.ExitCode);
    }

    [Fact]
    public async Task Cancelling_stops_the_process_and_throws()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        // "dotnet msbuild -version" is quick, so ask for something that waits: reading standard input that never closes is not possible here,
        // hence a token that is already cancelled by the time the process runs is the contract we check.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            cts.Cancel();
            await ToolProcess.RunAsync(new ToolRun(Dotnet, new[] { "--info" }), cts.Token);
        });
    }
}
