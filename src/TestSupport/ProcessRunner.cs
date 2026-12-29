using System.Diagnostics;
using System.Text;

namespace TestSupport;

public sealed record CommandOutput(int ExitCode, string StdOut, string StdErr)
{
    public bool Succeeded => ExitCode == 0;
}

public static class ProcessRunner
{
    public static async Task<CommandOutput> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null,
        string? stdInText = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardInput = stdInText is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            psi.WorkingDirectory = workingDirectory;
        }

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                psi.Environment[key] = value;
            }
        }

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start '{fileName}'.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout.HasValue)
        {
            timeoutCts.CancelAfter(timeout.Value);
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        if (stdInText is not null)
        {
            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(stdInText);
            await process.StandardInput.BaseStream.WriteAsync(bytes, timeoutCts.Token).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
            process.StandardInput.BaseStream.Close();
        }

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            throw new TimeoutException(
                $"Command '{fileName} {string.Join(' ', arguments)}' timed out after {timeout?.TotalSeconds:0.#}s.");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return new CommandOutput(process.ExitCode, stdout, stderr);
    }

    public static async Task<CommandOutput> EnsureSuccessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null,
        string? stdInText = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var output = await RunAsync(
            fileName,
            arguments,
            workingDirectory,
            environment,
            stdInText,
            timeout,
            cancellationToken).ConfigureAwait(false);

        if (!output.Succeeded)
        {
            throw new InvalidOperationException(
                $"Command failed (exit {output.ExitCode}): {fileName} {string.Join(' ', arguments)}\n" +
                $"STDOUT:\n{output.StdOut}\nSTDERR:\n{output.StdErr}");
        }

        return output;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
