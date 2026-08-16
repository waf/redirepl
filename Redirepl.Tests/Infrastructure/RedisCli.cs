using System.Diagnostics;
using System.Text;

namespace Redirepl.Tests.Infrastructure;

/// <summary>
/// Locates and runs the real <c>redis-cli</c>, which the parity suites use as the reference
/// implementation (DESIGN.md §12).
/// </summary>
public static class RedisCli
{
    private static readonly Lazy<string?> Located = new(Locate, LazyThreadSafetyMode.ExecutionAndPublication);

    public static string? Path => Located.Value;

    /// <summary>Null when redis-cli is usable, otherwise the reason to skip.</summary>
    public static string? SkipReason => Path is null
        ? "redis-cli is not on PATH; it is the reference implementation these comparisons need."
        : null;

    public static async Task<RedireplResult> RunAsync(string[] args, string? stdin = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path ?? throw new InvalidOperationException("redis-cli is not on PATH."),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,

            // Without this the child's stdin is written in the console's OEM codepage, so a
            // non-ASCII character reaches redis-cli as a single legacy byte instead of UTF-8.
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };

        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(startInfo)!;
        var stdout = new MemoryStream();
        Task copyOut = process.StandardOutput.BaseStream.CopyToAsync(stdout);
        Task<string> stderr = process.StandardError.ReadToEndAsync();

        if (stdin is not null)
        {
            await process.StandardInput.WriteAsync(stdin);
        }

        process.StandardInput.Close();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(timeout.Token);
        await copyOut;

        return new RedireplResult(stdout.ToArray(), await stderr, process.ExitCode);
    }

    private static string? Locate()
    {
        string name = OperatingSystem.IsWindows() ? "redis-cli.exe" : "redis-cli";
        string? pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (pathVariable is null)
        {
            return null;
        }

        foreach (string directory in pathVariable.Split(System.IO.Path.PathSeparator))
        {
            if (directory.Length == 0)
            {
                continue;
            }

            string candidate = System.IO.Path.Combine(directory, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
