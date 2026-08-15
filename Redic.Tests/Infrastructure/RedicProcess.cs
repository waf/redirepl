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
