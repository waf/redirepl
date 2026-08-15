using Redic.Cli;
using Redic.Rendering;

namespace Redic.Modes;

/// <summary>Where and how a mode writes its output — shared by every entry point (DESIGN.md §7).</summary>
internal static class OutputTarget
{
    public static OutputSink CreateSink(RedicOptions options) => options.OutputFile is { } file
        ? new OutputSink(new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read), ownsStream: true)
        : new OutputSink(Console.OpenStandardOutput());

    public static bool UseColors(OutputFormat format) =>
        format == OutputFormat.Tty &&
        !Console.IsOutputRedirected &&
        Environment.GetEnvironmentVariable("NO_COLOR") is null;
}
