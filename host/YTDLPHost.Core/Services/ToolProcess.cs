using System.Diagnostics;
using System.Text;

namespace YTDLPHost.Services
{
    public sealed record ToolRun(string FileName, IReadOnlyList<string> Arguments, string? WorkingDirectory = null);

    public sealed record ToolResult(int ExitCode, string StdOut, string StdErr);

    /// <summary>Runs one short-lived command line tool and collects its output. Arguments go through ArgumentList: nothing is re-split or re-quoted.</summary>
    public static class ToolProcess
    {
        private const int MaxCapturedChars = 24 * 1024 * 1024;   // a runaway tool must not fill the host's memory

        /// <exception cref="OperationCanceledException">The token was cancelled; the process (and its children) has been killed.</exception>
        public static async Task<ToolResult> RunAsync(ToolRun run, CancellationToken cancellationToken)
        {
            var psi = new ProcessStartInfo
            {
                FileName = run.FileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = YtDlpRunner.AnsiCodePageEncoding(),
                StandardErrorEncoding = YtDlpRunner.AnsiCodePageEncoding()
            };
            if (run.WorkingDirectory != null) psi.WorkingDirectory = run.WorkingDirectory;
            foreach (var a in run.Arguments) psi.ArgumentList.Add(a);

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            using var process = new Process { StartInfo = psi };
            process.OutputDataReceived += (_, e) => Append(stdout, e.Data);
            process.ErrorDataReceived += (_, e) => Append(stderr, e.Data);

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using (cancellationToken.Register(() => Kill(process)))
            {
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();

            process.WaitForExit();   // flushes the asynchronous output readers
            return new ToolResult(process.ExitCode, Snapshot(stdout), Snapshot(stderr));
        }

        private static void Append(StringBuilder sb, string? line)
        {
            if (line == null) return;
            lock (sb) { if (sb.Length < MaxCapturedChars) sb.AppendLine(line); }
        }

        private static string Snapshot(StringBuilder sb) { lock (sb) return sb.ToString(); }

        private static void Kill(Process process)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* already gone */ }
        }
    }
}
