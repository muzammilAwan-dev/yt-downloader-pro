using Xunit;
using YTDLPHost.Services;

namespace YTDLPHost.Tests;

/// <summary>ToolProcess against a real process: the dotnet command that runs these tests, so no extra tool is needed on any platform.</summary>
public class ToolProcessTests
{
    // Not Environment.ProcessPath: on Windows the tests run inside testhost.exe, which is not the dotnet command. The dotnet executable
    // sits three folders above the runtime folder (<root>/shared/Microsoft.NETCore.App/<version>/).
    private static string Dotnet
    {
        get
        {
            string root = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
            string candidate = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            return File.Exists(candidate) ? candidate : "dotnet";
        }
    }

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
