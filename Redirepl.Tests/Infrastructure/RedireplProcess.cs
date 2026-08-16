using System.Diagnostics;
using System.Text;

namespace Redirepl.Tests.Infrastructure;

/// <summary>Runs the built <c>redirepl</c> binary as a subprocess and captures its exact output bytes.</summary>
public static class RedireplProcess
{
    private static readonly Lazy<string> Executable = new(LocateExecutable);

    public static string Path => Executable.Value;

    public static async Task<RedireplResult> RunAsync(string[] args, byte[]? stdin = null)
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

        return new RedireplResult(stdout.ToArray(), await stderr, process.ExitCode);
    }

    /// <summary>
    /// Starts redirepl and leaves it running, for the modes that never exit on their own
    /// (SUBSCRIBE, MONITOR).
    /// </summary>
    public static RedireplStream Start(string[] args)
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

        return new RedireplStream(Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {Path}."));
    }

    private static string LocateExecutable()
    {
        string name = OperatingSystem.IsWindows() ? "redirepl.exe" : "redirepl";

        // The referenced Exe project's apphost lands next to the test assembly.
        string local = System.IO.Path.Combine(AppContext.BaseDirectory, name);
        if (File.Exists(local))
        {
            return local;
        }

        throw new FileNotFoundException(
            $"Could not find the redirepl executable at {local}. Build the solution first.");
    }
}

public sealed record RedireplResult(byte[] StdoutBytes, string Stderr, int ExitCode)
{
    public string Stdout => Encoding.UTF8.GetString(StdoutBytes);
}

/// <summary>
/// A running redirepl whose stdout is read a line at a time — the streaming modes only ever end when
/// the test kills them, so the usual "wait for exit, then assert" shape does not apply.
/// </summary>
public sealed class RedireplStream(Process process) : IDisposable
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Reads the next line, failing the test rather than hanging if none arrives.</summary>
    public async Task<string> ReadLineAsync(TimeSpan? timeout = null)
    {
        using var expiry = new CancellationTokenSource(timeout ?? DefaultTimeout);
        try
        {
            return await process.StandardOutput.ReadLineAsync(expiry.Token)
                ?? throw new InvalidOperationException("redirepl closed its output.");
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException(
                $"redirepl wrote no further output within {(timeout ?? DefaultTimeout).TotalSeconds:0.#}s.");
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
