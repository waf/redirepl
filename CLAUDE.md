# CLAUDE.md

redirepl is a Redis/Valkey command-line client for .NET 10.

**DESIGN.md is the specification.** Read the relevant section before changing behaviour — it
records not just what the code does but why, including every deliberate deviation from redis-cli
and the reasoning behind each one. README.md is the user-facing summary. This file is only about
working in the repo.

## Build and test

```bash
dotnet build Redirepl.slnx
dotnet test Redirepl.slnx                                          # ~55s, needs Docker
dotnet test Redirepl.slnx --filter "FullyQualifiedName~ParityTests"
```

`-v q` keeps the output to pass/fail counts, which is what you want most of the time. It does *not*
print assertion messages — for those, re-run the single test at `-v n`:

```bash
dotnet test Redirepl.slnx --filter "FullyQualifiedName~My_failing_test" -v n
```

The built binary lands at `Redirepl/bin/Debug/net10.0/redirepl.exe`, which is what to reach for when
smoke-testing by hand or diffing against `redis-cli`. Note that `Redirepl.Tests` gets its own copy
next to the test assembly; `RedireplProcess` uses that one, so a test run always exercises a freshly
built binary.

### Benchmarks

```bash
dotnet run -c Release --project Redirepl.Benchmarks                          # everything, ~20 min
dotnet run -c Release --project Redirepl.Benchmarks -- --filter '*Escaping*'
dotnet run -c Release --project Redirepl.Benchmarks -- --no-server           # skip Docker
dotnet run -c Release --project Redirepl.Benchmarks -- --job dry --filter '*'  # ~30s, validates only
```

`--job dry` runs one iteration of everything. It measures nothing, but it catches a broken
`[GlobalSetup]` or a harness bug in half a minute instead of twenty — run it after touching a
benchmark, before running the real thing.

The entry point starts one Testcontainers Redis and publishes its endpoint through the process
environment, which BenchmarkDotNet's per-class child processes inherit. That is deliberately *not*
done through the BenchmarkDotNet job: a `--job short` on the command line replaces the configured
job and would take the endpoint with it.

`MemoryDiagnoser` is on for everything, and for the REPL benchmarks the allocation column is the
point — `ReplInputBenchmarks.Keystroke` is the honest unit, since PrettyPrompt runs all four
callbacks for a single key press.

**Watch for benchmarks that measure a cache instead of the work.** `RedireplPromptCallbacks`
memoizes the tokens of the line it last saw, and BenchmarkDotNet invokes a method thousands of
times with the same arguments — so a fixed input string measures a permanent cache hit. That
overstated the tokenization memo's saving as ~74% until the benchmark was changed to rotate through
distinct lines; the real figure is ~50%. `ReplInputBenchmarks` throws from `[GlobalSetup]` if its
rotation stops producing distinct lines, so the trap cannot come back silently.

Results land in `BenchmarkDotNet.Artifacts/results/`, and `SourceAdjacentMarkdownExporter` also
writes each class's table to `Redirepl.Benchmarks/<ClassName>.md`, beside its `.cs`. That is why
the config does *not* set `ConfigOptions.JoinSummary` — joining merges every class into one
summary, and a per-class report cannot be cut back out of it.

**Timings below ~100 µs are not reproducible on this hardware to better than ~20%**, even in the
laptop's performance mode, and even averaged over three launches (tried; did not help — see
`RenderingBenchmarks`). Within a single run the standard deviation is under 1%, so BenchmarkDotNet
is measuring fine; it is the per-process starting state that differs. Anything at 290 µs and above
reproduces within a couple of percent. Treat the short rows as shape, compare the long ones, and
gate on the Allocated column, which has stayed bit-identical through every timing swing observed.

Those per-class reports **are committed**, so a reader can see what a benchmark last measured
without running it. Two consequences: a real run shows up as a diff, which is intended; and the
exporter refuses to write during a `--job dry` run, because one iteration with no error bars looks
exactly as authoritative as a real measurement once it is in the repo. Each report is dated, since
the standing risk of checking numbers in is that they go stale quietly.

`BenchmarkDotNet.Artifacts/` stays gitignored — that is the full csv/html/log output of every run.

The test project has `InternalsVisibleTo`, so `internal` types are directly testable — prefer that
over widening visibility for a test.

### Publishing

`PublishAot` is on, so `dotnet publish` produces a single ~9MB native binary and needs a native
toolchain — the MSVC linker on Windows, `clang` and `zlib1g-dev` on Linux. The RID is inferred from
the host, so pass `-r` only to cross-target; output is per-platform either way.

```bash
dotnet publish Redirepl/Redirepl.csproj -c Release
```

`dotnet build` and `dotnet test` are unaffected; they still produce and exercise the ordinary
managed binary. What the AOT setting changes for everyday work is that the trim and AOT analysers
now run on every build, so an unannotated `JsonSerializer` call fails to compile rather than
throwing on a user's machine. Use `-p:TrimmerSingleWarn=false` when publishing to see per-callsite
warnings from dependencies instead of one line per assembly.

To exercise the suite against the native binary, publish it and copy it over the test project's
copy — `RedireplProcess` will pick it up. Two things it will *not* cover: the REPL tests drive
`ReplSession` in-process through `FakeConsole`, so PrettyPrompt and the `EmbeddedCommands` snapshot
stay on the JIT, and the never-terminating modes aren't tested at all.

**If the link step fails, it is `vswhere.exe`, not your code.** When it isn't on `PATH` the SDK
splices `'vswhere.exe' is not recognized` into the linker command line and reports
`error MSB3073 … exited with code 123`, which names `link.exe` and points nowhere near the cause.
Either publish from a Developer PowerShell or prepend the installer directory:

```bash
PATH="/c/Program Files (x86)/Microsoft Visual Studio/Installer:$PATH"
```

### Releasing

Bump `<Version>` in `Redirepl.csproj`, add a matching `## Release <version>` section to
`CHANGELOG.md`, commit, then run `./publish-release.ps1`. It refuses to tag if the tree is dirty,
if `main` is behind the remote, if the changelog section is missing or if the tag already exists —
all of which are much cheaper to catch before the tag is pushed than after.

The tag triggers `.github/workflows/release.yml`, which builds a native binary per RID (win-x64,
linux-x64, linux-arm64, osx-arm64 — one job each, because AOT cannot cross-compile) and creates the
GitHub release with the archives attached. The release notes are the changelog section, so that
file is the single source of truth for what a release says.

There is no NuGet package: the deliverable is a native binary, not a `dotnet tool`.

### What the tests need

| Dependency | Used by | Absent → |
|---|---|---|
| Docker | most of the suite | skip with a message |
| `redis-cli` on `PATH` | the parity suites | skip |

There is nothing to install or configure: `RedisAvailability` starts one Testcontainers
`redis:8.10.0` container per test run and everything reads its mapped host/port from there. The
version is pinned to the one the parity suites diff against; the container is started with
`--enable-debug-command yes` so `DebugProtocolTests` needs no `redis.conf` edit. Cleanup is the
Testcontainers resource reaper's job, since xUnit v2 has no assembly-wide teardown. DESIGN.md §12
has the rest, including why `redis-cli` itself is *not* containerised.

The suite owns the whole server, so it flushes freely and needs no guard before doing so. It keeps
db 15 for the prefix-isolated tests and db 14 for `--bigkeys` / `--memkeys`, which report on a
whole database and so cannot share one.

Skips are deliberate and load-bearing: a test that silently returns early would report green while
comparing nothing. Use the existing attributes (`RedisFact`, `RedisTheory`, `RedisCliFact`, …)
rather than an early `return`. **A run that reports more than 1 skip means something is
misconfigured** — the one expected skip is the opt-in `REDIREPL_REGENERATE_COMMANDS=1` snapshot
regeneration.

Tests are serialized (`DisableTestParallelization`), because they share one server and some measure
process-wide allocations. Anything that leaves state behind must clean up after itself.

### CI

`.github/workflows/main.yml` builds every PR on Linux and Windows but runs the suite only on Linux.
`windows-latest` has Docker without Linux containers, so Testcontainers cannot start the server
there and every server-backed test would skip — a green run that verified nothing. Windows still
compiles, which is what catches a platform-specific build break.

CI gets `redis-cli` by `docker cp`-ing it out of the same `redis:8.10.0` image the tests pin, not
from `apt`, whose `redis-tools` is a different version and would fail the parity suites on version
drift rather than on a real difference. The binary is dynamically linked but needs only libc,
libssl, libz and libzstd, all present on the runner image (checked on `ubuntu:24.04`).

The last step asserts the skip count is at most 1, which is the invariant above enforced. It
derives the count as `total - executed` from the TRX: **the `notExecuted` attribute is always 0**
with this xunit adapter, so reading it would let an entirely-skipped run pass — exactly the
failure the step exists to catch.

## Finding your way around

DESIGN.md §3 has the namespace layout. In practice:

| To change… | Start at |
|---|---|
| wire parsing | `Protocol/RespReader.cs` — one resumable state machine, `ParseSync` is the core |
| what a reply looks like | the `IRespVisitor` implementations in `Rendering/` |
| a command-line flag | `Cli/RedireplCommandLine.cs` (bind) + `Cli/RedireplOptions.cs` (carry) |
| a whole new mode | `Modes/` + a `RedireplMode` enum value + the switch in `Program.cs` |
| the prompt, or anything interactive | `Repl/ReplSession.cs` |
| how a value is decoded | `Codecs/` |

Two things are easy to miss when adding a renderer:

- **attributes** (`|` frames) are metadata, not data. TTY renders them; raw, JSON and CSV skip
  them, and skipping means *not* consuming an element slot in the parent either.
- **streamed bodies** arrive through `OnStreamedStringAsync` as a bounded `PipeReader`, so any
  escaping must be byte-wise and stateless — it will be applied one pipe segment at a time.
  `RendererTests` has a test asserting streamed and buffered output are identical; keep it.

## How this codebase settles questions

The rule throughout: **verify against redis-cli 8.10.0, don't recall.** Guessing at its output has
been wrong more often than right — the `--latency-dist` colour ramp, the `--stat` column widths and
redis-cli's own `--quoted-json` escaping were all different from what looked obvious. Three
techniques, in order of preference:

1. **Run both and diff.** For anything that terminates. `ParityTests` does this automatically;
   ad hoc, `diff <(redirepl …) <(redis-cli -3 …)` (redis-cli defaults to RESP2, so pass `-3`).
2. **Capture it once** and pin the bytes in a test, for output that is stable but awkward to
   generate — `--bigkeys` was done this way.
3. **Read the format strings out of the binary**, for modes that never terminate. Their output
   cannot be captured at all: redis-cli block-buffers when piped and `timeout` cannot flush a
   native Windows process, so you get nothing. This works well:

   ```bash
   P=/c/ProgramData/chocolatey/lib/redis/tools/redis-cli.exe
   grep -a -o -E "Reading messages[^\x00]{0,60}" "$P"     # locate a known nearby string first
   python - "$P" <<'PY'
   import sys, re
   data = open(sys.argv[1], 'rb').read()
   i = data.find(b'ANCHOR')
   print(*[s.decode() for s in re.findall(rb'[\x20-\x7e]{3,90}', data[i-500:i+500])], sep='\n')
   PY
   ```

   C literals appear in source order, which makes the field widths and their order readable
   straight off. Numeric constants can be recovered the same way by searching for their packed
   `int32` bytes — that is how the `--latency-dist` palettes were found.

When redirepl deviates, it is because redis-cli is wrong or unstable, and the deviation goes in
DESIGN.md and README.md with the evidence. Don't add an undocumented one.

## Gotchas that have already cost time

**Control characters leak into source files.** A raw NUL, a `0x01` and two `ESC` bytes have each
reached a `.cs` file where an escape sequence was meant. They compile and the tests pass, but git
then classifies the file as binary and it never shows a readable diff again. Write control bytes as
`(byte)0x1b` in a byte array, or as a C# `\uXXXX` escape typed as literal source text — never as
the character itself. Check before committing:

```bash
grep -rlP '[\x00-\x08\x0B\x0C\x0E-\x1F]' --include='*.cs' --include='*.md' \
     --exclude-dir=bin --exclude-dir=obj .     # silent = clean
```

**PowerShell is the default shell, and it has no heredocs and no `<` redirection.** Use the Bash
tool for multi-line commit messages and for `cmd < file`. A PowerShell parse error aborts the whole
block, including the `dotnet build` you put at the front of it — which is how a stale binary gets
tested twice.

**`System.CommandLine` is a 3.0 *preview*.** Its API differs from every blog post and from the
2.0-beta4 shape models tend to produce. DESIGN.md §6.1 has the verified recipes; follow them rather
than writing from memory, and re-verify with `dotnet-inspect` if unsure.

**Windows TLS is not Linux TLS.** `SslStream` rejects the ephemeral private key
`X509Certificate2.CreateFromPemFile` produces, with an error that mentions no certificate at all.
See `TlsDuplexPipe.LoadClientCertificate`.

The divergence runs the other way too, and only CI sees it: Windows' chain engine will treat a
`CA:TRUE` certificate as an issuer even when its key usage omits `keyCertSign`, and OpenSSL will
not. `TlsRespServer`'s certificate is its own trust root, so it needs that flag or every `--cacert`
test passes on Windows and fails on Linux. When a TLS test fails on one platform only, suspect the
certificate the fixture generates before the code under test.

## Conventions

- **Comments explain why, not what.** The bar: would a reader wonder why this isn't the obvious
  thing? If yes, say so — ideally naming the constraint or the bug that forced it. Existing
  comments cite DESIGN.md sections; keep that.
- **Test names are sentences.** `A_nested_attribute_does_not_consume_an_element_of_its_aggregate`,
  not `TestAttributes`. When a test guards against a specific past bug, say so in the body.
- **Integration over unit tests** (project owner's stated preference). Reach for the real server,
  the real binary and the real `redis-cli`; use canned wire bytes (`RespTestHarness`) only for
  frames a live server won't produce, and stubs (`StubRespServer`, `TlsRespServer`) only for
  behaviour it can't be made to produce.
- **Commits** are one logical change with a body explaining the reasoning and calling out anything
  surprising that was found along the way. End with the `Co-Authored-By` trailer.
- Don't merge to `main` or push without being asked.
