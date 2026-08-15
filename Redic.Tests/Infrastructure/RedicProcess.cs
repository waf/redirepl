using System.Diagnostics;
using System.Text;

namespace Redic.Tests.Infrastructure;

/// <summary>Runs the built <c>redic</c> binary as a subprocess and captures its exact output bytes.</summary>
public static class RedicProcess
{
    private static readonly Lazy<string> Executable = new(LocateExecutable);

    public static string Path => Executable.Value;

    public static async Task<RedicResult> RunAsync(string[] args, byte[]? stdin = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };

        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {Path}.");

        var stdout = new MemoryStream();
        Task copyOut = process.StandardOutput.BaseStream.CopyToAsync(stdout);
        Task<string> stderr = process.StandardError.ReadToEndAsync();

        if (stdin is { Length: > 0 })
        {
            await process.StandardInput.BaseStream.WriteAsync(stdin);
        }

        await process.StandardInput.BaseStream.FlushAsync();
        process.StandardInput.Close();

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(timeout.Token);
        await copyOut;

        return new RedicResult(stdout.ToArray(), await stderr, process.ExitCode);
    }

    /// <summary>
    /// Starts redic and leaves it running, for the modes that never exit on their own
    /// (SUBSCRIBE, MONITOR).
    /// </summary>
    public static RedicStream Start(string[] args)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return new RedicStream(Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {Path}."));
    }

    private static string LocateExecutable()
    {
        string name = OperatingSystem.IsWindows() ? "redic.exe" : "redic";

        // The referenced Exe project's apphost lands next to the test assembly.
        string local = System.IO.Path.Combine(AppContext.BaseDirectory, name);
        if (File.Exists(local))
        {
            return local;
        }

        throw new FileNotFoundException(
            $"Could not find the redic executable at {local}. Build the solution first.");
    }
}

public sealed record RedicResult(byte[] StdoutBytes, string Stderr, int ExitCode)
{
    public string Stdout => Encoding.UTF8.GetString(StdoutBytes);
}

/// <summary>
/// A running redic whose stdout is read a line at a time — the streaming modes only ever end when
/// the test kills them, so the usual "wait for exit, then assert" shape does not apply.
/// </summary>
public sealed class RedicStream(Process process) : IDisposable
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Reads the next line, failing the test rather than hanging if none arrives.</summary>
    public async Task<string> ReadLineAsync(TimeSpan? timeout = null)
    {
        using var expiry = new CancellationTokenSource(timeout ?? DefaultTimeout);
        try
        {
            return await process.StandardOutput.ReadLineAsync(expiry.Token)
                ?? throw new InvalidOperationException("redic closed its output.");
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException(
                $"redic wrote no further output within {(timeout ?? DefaultTimeout).TotalSeconds:0.#}s.");
        }
    }

    public async Task<string[]> ReadLinesAsync(int count, TimeSpan? timeout = null)
    {
        var lines = new string[count];
        for (int i = 0; i < count; i++)
        {
            lines[i] = await ReadLineAsync(timeout);
        }

        return lines;
    }

    public void Dispose()
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }

        process.Dispose();
    }
}
