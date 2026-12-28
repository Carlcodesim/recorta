using System.Collections.Concurrent;
using System.Diagnostics;

namespace Recorta.Services;

public static class ProcessRunner
{
    public static async Task<(int ExitCode, string StdOut, string[] ErrorTail)> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        Func<string, Task>? onStdOutLine = null,
        CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stderr = new ConcurrentQueue<string>();
        var stdOutBuilder = new System.Text.StringBuilder();

        process.Start();
        try { process.StandardInput.Close(); } catch { }

        using var reg = cancellationToken.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });

        var readErr = Task.Run(async () =>
        {
            string? line;
            while ((line = await process.StandardError.ReadLineAsync()) is not null)
            {
                stderr.Enqueue(line);
                while (stderr.Count > 40) stderr.TryDequeue(out _);
            }
        }, CancellationToken.None);

        var readOut = Task.Run(async () =>
        {
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync()) is not null)
            {
                if (onStdOutLine is not null)
                {
                    await onStdOutLine(line);
                }
                else
                {
                    stdOutBuilder.AppendLine(line);
                }
            }
        }, CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(readErr, readOut);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            throw;
        }

        var tail = stderr
            .Where(l => !l.TrimStart().StartsWith("frame=", StringComparison.OrdinalIgnoreCase))
            .TakeLast(5)
            .ToArray();

        return (process.ExitCode, stdOutBuilder.ToString(), tail);
    }
}
