using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;

namespace Redirepl.Benchmarks;

/// <summary>
/// Shared BenchmarkDotNet configuration.
/// </summary>
/// <remarks>
/// Built on <see cref="DefaultConfig"/> rather than a bare <see cref="ManualConfig"/>, which starts
/// with no loggers, no columns and no validators — a run against one prints its progress nowhere
/// and its results nowhere.
/// <para>
/// Allocations matter more than nanoseconds for most of what is measured here. The REPL's input
/// path runs several times per keystroke, so what it allocates is the number worth watching; the
/// render path's whole design goal is that a huge reply is never resident, which only a byte count
/// can confirm.
/// </para>
/// </remarks>
internal static class BenchmarkConfig
{
    public static IConfig Create() =>
        // DefaultConfig already brings the GitHub markdown exporter; adding it again is a warning.
        ManualConfig.Create(DefaultConfig.Instance)
            .AddDiagnoser(MemoryDiagnoser.Default)

            // One table for the whole run rather than one per class, which is what makes the
            // server round trips readable next to the in-memory numbers.
            .WithOptions(ConfigOptions.JoinSummary);
}
