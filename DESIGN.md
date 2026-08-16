# Redirepl — Design Document

A high-performance Redis/Valkey command-line client for .NET, in the spirit of `redis-cli`, with
modern interactive UX (PrettyPrompt), first-class RESP3 support, and built-in decoding of
JSON / gzip / zstd / etc. values.

Status: **Phases 1–5 complete** (see §13) — every redis-cli mode in scope. Target: `net10.0`,
single project `Redirepl` (split into projects later only if a reusable protocol library falls out
of it). Sections revised against the as-built code are marked inline.

Verified environment: **Redis 8.10.0**, standalone, RESP3-capable (`HELLO 3` handshake verified),
with the bundled modules (`search`, `vectorset`, `timeseries`, `bf`, `ReJSON`) loaded. Integration
tests run against a `redis:8.10.0` container they start themselves (§12).

---

## 1. Goals and non-goals

### Goals
1. **Familiar**: command-line flags, prompt, output formatting, and interactive behavior match
   `redis-cli` wherever we implement the same feature. A redis-cli user should feel at home.
2. **Great autocomplete**: completion + argument hints + inline docs for every command the
   *connected server* actually supports (Redis 8.x, Valkey 9.x, modules), driven by
   `COMMAND DOCS` with an embedded fallback table.
3. **High performance**: huge keys/values (hundreds of MB) must work without proportional
   allocations; big replies stream to the console or to a file, never materialized as a
   contiguous `byte[]`/`string` unless small.
4. **Value codecs**: display and store values that are JSON, gzip, zstd, zlib/deflate, brotli,
   lz4, base64, hex — as composable decode/encode pipelines (the gap redis-cli has never filled;
   RedisInsight's "decompression + formatter" model validates the approach).
5. **RESP3-native**: talk RESP3 (unlike redis-cli, which defaults to RESP2) and render every
   RESP3 type faithfully. *(D2 supersedes the "automatic RESP2 fallback" this goal originally
   claimed: there is no fallback, deliberately.)*
6. **Valkey-friendly**: everything protocol/metadata-driven so Valkey (and Garnet, and modules)
   work automatically; no hardcoded assumptions that only hold for Redis.

### Non-goals (explicitly out of scope, at least initially)
- Cluster **management** (`--cluster create/reshard/...`). Cluster *following* (`-c`,
  MOVED/ASK redirects) is in scope as a later phase.
- `--rdb`, `--replica`, `--pipe` mass-insert, `--lru-test`, `--intrinsic-latency`, Lua debugger
  (`--ldb`). These are niche modes; add on demand.
- Supporting old Redis (< 7.0) beyond "best effort via RESP2 fallback + embedded command table".
- Windows-only or GUI features. Redirepl is cross-platform console.

---

## 2. Key decisions (with rationale)

### D1. Implement our own RESP3 protocol layer. Do NOT use StackExchange.Redis.

Research verdict (verified Aug 2026):

- **StackExchange.Redis** (v3.1.x, now RESP3-by-default, rewritten on RESPite) is architecturally
  wrong for a CLI: it multiplexes one shared connection, so it **deliberately refuses blocking
  commands** (`BLPOP`, `BRPOP`, …), has no `MONITOR` support, routes RESP3 push/attribute frames
  to internal handlers instead of the caller, hides simple-vs-bulk/verbatim fidelity behind
  `RedisResult`, fully materializes replies (a 300 MB value = 300 MB LOH allocation; leased
  variants never shipped for `Execute`), and v3's `Execute` now *client-side gates* admin
  commands. A CLI must send exactly what the user typed and show exactly what came back.
- **RESPite** (Marc Gravell's RESP core, the engine inside SE.Redis v3) is the only near-fit,
  but its standalone API is self-described *experimental*, its client package is deprecated,
  and its versioning is slaved to SE.Redis. Use it as **reference code**, not a dependency.
- **FreeRedis / NRedisStack / Valkey.Glide / Garnet**: all fail the raw-fidelity or
  raw-modes test (object-mapping clients, module wrappers, native bindings, or server-only).
- RESP is a deliberately trivial protocol: length-prefixed frames, 16 type bytes, CRLF. A
  complete allocation-conscious reader/writer with HELLO negotiation is ~1–2k lines. Owning it
  gives us streaming of giant bulk strings (which **no** existing .NET library offers), MONITOR
  / SUBSCRIBE / blocking commands on a plain single connection, and instant support for any new
  server command or type byte.

Hedge: keep the protocol behind small internal interfaces (`IRespConnection`) so RESPite could be
swapped in if its API ever stabilizes.

### D2. RESP3 only. No RESP2 support.

Connect, send `HELLO 3` (with AUTH/SETNAME folded in). If the server replies `-NOPROTO` or
`ERR unknown command 'HELLO'`, **fail with a clear error**: `redirepl requires RESP3 (Redis 6.0+ /
Valkey); server said: <reply>`. There is no fallback, and no `-2`/`-3` flags.

Why: RESP3's *parser* is a superset of RESP2 (`+ - : $ *` all still exist), so dropping RESP2
barely shrinks the reader — but it meaningfully simplifies everything around it:
- no protocol negotiation state machine or fallback path, no `-2`/`-3` flag semantics;
- pub/sub loses its worst mode: under RESP2 the connection enters a modal "subscribe state"
  where messages are plain arrays indistinguishable from replies (redis-cli sniffs
  `[p|s]message` heads) and most commands are refused; under RESP3 messages are always `>` push
  frames on a normal connection — no sniffing, no modal array disambiguation;
- rendering has one reply shape per command (many commands differ RESP2 vs RESP3), and
  `--json` needs no protocol caveat;
- the integration-test matrix is halved (one protocol, not two).

Cost: servers older than Redis 6.0 (2020) and any redis-compatible proxy/server without `HELLO 3`
are refused. Consistent with the stated goal (target latest Redis; Valkey supports RESP3).

### D3. Command metadata: live `COMMAND DOCS` first, embedded JSON fallback.

Exactly what redis-cli itself does since 7.0: on entering interactive mode, issue `COMMAND DOCS`
(available in Redis ≥ 7.0 **and** Valkey — verified) and build the completion/hint/help model from
the live reply, so module commands and server-specific commands (Valkey 9 extras, vectorset, …)
autocomplete correctly. If that errors, fall back to an **embedded snapshot** of
`redis/src/commands/*.json` (compiled into the binary as one merged, source-generated data file),
then merge in extra names from a plain `COMMAND` reply.

### D4. Value codecs are ordered pipelines: byte transforms + one terminal formatter.

`gzip | zlib | deflate | br | zstd | lz4 | base64 | hex` are stream transforms;
`json | utf8 | hex | raw` are terminal presenters. `auto` sniffs magic bytes
(gzip `1f 8b`, zstd `28 b5 2f fd`, lz4-frame `04 22 4d 18`, zlib `78 ..`, JSON = first
non-ws byte `{[`"digit/tf n`). Same chain grammar is used for decoding output and encoding input.

### D5. Dependencies (minimal, all verified maintained as of Aug 2026)

| Package | Purpose | Notes |
|---|---|---|
| `PrettyPrompt` 6.0.4 | interactive prompt | already referenced; actively maintained |
| `System.IO.Pipelines` | protocol I/O | BCL |
| `ZstdSharp.Port` (0.8.x) | zstd | pure C#, tracks zstd 1.5.7; swap for BCL `ZstandardStream` when we move to .NET 11 — keep behind `ICodec` |
| `K4os.Compression.LZ4` + `.Streams` | lz4 frame | de-facto standard |
| gzip/zlib/deflate/brotli | `System.IO.Compression` | BCL |
| JSON | `System.Text.Json` (`Utf8JsonReader`/`Utf8JsonWriter`) | BCL, span-based |
| `System.CommandLine` **3.0.0-preview.7.26381.103** | argument parsing + dotnet-suggest | ⚠ preview API differs from 2.0 — see §6.1, code MUST follow the verified 3.0 recipes there |

System.CommandLine 3.0's `Argument.CaptureRemainingTokens` reproduces redis-cli's grammar
exactly (verified by compiling and running against the real package — see §6.1), and the
built-in `[suggest]` directive gives shell tab-completion via dotnet-suggest for free.

---

## 3. Architecture

Single project, layered by namespace. Dependency direction is strictly downward.

```
Redirepl/
  Program.cs                  – entry: parse args → pick mode (one-shot | repl | special mode)
  Cli/
    RedireplCommandLine.cs       – redis-cli-compatible flag parser (see §6; "CommandLineOptions"
    RedireplOptions.cs             collides with System.CommandLine type names). Holds a
                                   ConnectionOptions rather than mirroring its seventeen settings,
                                   and holds the live instance, since -c rewrites host/port on a
                                   cluster redirect.
    ExitCodes.cs
  Protocol/                   – the RESP3 layer (no dependencies upward)
    RespConnection.cs         – socket + optional SslStream + PipeReader/PipeWriter, HELLO
    RespWriter.cs             – command → array-of-bulk-strings framing
    RespReader.cs             – incremental RESP2/RESP3 parser (SequenceReader<byte>)
    RespValue.cs              – parsed reply model (see §5)
    RespType.cs               – enum of all wire types; one u8 table drives both directions of
                                the byte↔type mapping
    FrameStack.cs             – the open-aggregate stack the parser and every renderer needs
  Metadata/
    CommandDocs.cs            – COMMAND DOCS reply → CommandInfo model
    EmbeddedCommands.cs       – generated fallback table from redis src/commands/*.json
    CommandInfo.cs            – name, summary, since, group, complexity, args tree
  Codecs/
    ICodec.cs                 – Stream Wrap(Stream, CodecDirection)
    CodecChain.cs             – parse "zstd,json" / "auto", compose, sniff magic bytes
    JsonFormatter.cs          – Utf8JsonReader→Utf8JsonWriter validate+pretty-print
  Rendering/
    IReplyRenderer.cs         – streaming renderer interface
    TtyRenderer.cs            – redis-cli "human" format (see §7.1)
    AttributeSkippingRenderer.cs – element/attribute bookkeeping shared by the three
    RawRenderer.cs                 machine-readable formats below, so the "an attribute must not
    CsvRenderer.cs                 consume an element slot" rule exists once rather than three times
    JsonRenderer.cs
    Escaper.cs                – the one escape loop behind RedisRepr and JsonRepr; the scan for the
                                next byte needing escaping is a vectorised IndexOfAny
    OutputSink.cs             – stdout or file; IBufferWriter<byte>-based, UTF-8 direct
  Repl/
    ReplSession.cs            – prompt loop, connection state, mode switches
    RedireplPromptCallbacks.cs   – PrettyPrompt callbacks (completion/highlight/overloads/keys)
    InputParser.cs            – tokenize per redis-cli quoting rules; repeat prefix; redirection
    History, MetaCommands (:decode, :set, …)
  Modes/
    Subscribe.cs, Monitor.cs, Scan.cs, BigKeys.cs, Stat.cs, Latency.cs, Pipe? (later)
Redirepl.Tests/                  – integration tests (see §12)
```

---

## 4. Protocol layer

### 4.1 Connection

**The transport boundary is `IDuplexPipe`** — everything above it (protocol reader/writer,
renderers, codecs) sees only `PipeReader`/`PipeWriter`, never `Stream`.

- **Plaintext TCP / Unix socket: pure pipes, no Streams at all.** Implement a socket-backed
  `IDuplexPipe` directly (the Kestrel `SocketConnection` / Pipelines.Sockets.Unofficial
  pattern): two pump loops — receive pump `socket.ReceiveAsync(input.Writer.GetMemory())` →
  `Advance`/`FlushAsync`, send pump `output.Reader.ReadAsync()` → `socket.SendAsync` →
  `AdvanceTo`. ~150 lines, gives backpressure both ways and skips `NetworkStream` entirely.
- **TLS: `SslStream` is unavoidable** — .NET has no pipe-native TLS; even Kestrel sandwiches
  it (transport pipe → thin Stream adapter → `SslStream` → back to pipes). For redirepl the
  TLS path is simply `Socket` → `NetworkStream` → `SslStream` → `PipeReader.Create(sslStream)` /
  `PipeWriter.Create(sslStream)`, packaged as another `IDuplexPipe`. Writing our own
  pipe↔stream adapter under SslStream would buy nothing over `NetworkStream` as the base.
  Upper layers can't tell the difference — the Stream is an implementation detail of the TLS
  transport only.
- One connection, request/response, plus an out-of-band push handler — no multiplexing.
- TLS flags map to `SslClientAuthenticationOptions`:
  `--cacert`/`--cacertdir` → custom `RemoteCertificateValidationCallback` over a loaded
  `X509Certificate2Collection`; `--insecure` → validation callback returns true;
  `--cert`/`--key` → `X509Certificate2.CreateFromPemFile`; `--sni` → `TargetHost`.
  `--tls-ciphers`/`--tls-ciphersuites` → `CipherSuitesPolicy` (**PlatformNotSupported on
  Windows** — accept the flags, warn on Windows).
- *(As built in Phase 4.)* Both transports sit behind `IRedireplTransport : IDuplexPipe,
  IAsyncDisposable`, so nothing above the boundary can tell TLS from plaintext.
  `--cacert`/`--cacertdir` install a **custom root trust store**
  (`X509ChainTrustMode.CustomRootTrust`) rather than blanket-approving chain errors, and the
  callback re-checks only `RemoteCertificateChainErrors` — a name mismatch still fails, because
  a custom root answers "who signed this", not "who is this". That distinction is the classic way
  a hand-written validation callback silently disables hostname checking, so it has its own test.
  Two Windows-specific facts, both discovered by testing rather than reading: `CreateFromPemFile`
  yields a certificate whose private key is an ephemeral handle that **SChannel rejects** with
  "the credentials supplied to the package were not recognized" (a message naming no certificate
  at all), so `--cert`/`--key` needs a PKCS#12 export/reload round trip on Windows only; and a
  certificate that fails to load must report the path and the flag, since the framework's
  `CryptographicException` names neither.
- Unix sockets (`-s`): `UnixDomainSocketEndPoint` (works on Windows 10+ too).
- Handshake order: connect → `HELLO 3 [AUTH user pass]` (fatal error if the server lacks
  RESP3, per D2) → `SELECT n` if `-n` → `CLIENT SETNAME` if `--name`.
- **Reconnect policy** (redis-cli parity): lazy — on send/receive failure, mark disconnected
  (`not connected>` prompt), retry connect on next command; on success re-issue SELECT for the
  last db; all other state (MULTI queue, subscriptions) is lost, matching redis-cli.

### 4.2 Reader

Incremental parser over `ReadOnlySequence<byte>` with `SequenceReader<byte>`:

- All 16 type bytes: `+ - : $ *` (RESP2-era, still part of RESP3) and `_ # , ( ! = % | ~ >`.
  Legacy null forms (`$-1`, `*-1`) are treated as protocol errors — a RESP3 server never sends
  them (it sends `_`). Any unknown type byte is a protocol error (report and reconnect).
- **Attributes (`|`)**: parsed as a map, attached as out-of-band metadata to the following
  reply (rendered as a dimmed block before it, like redis-cli), never consumed silently.
  An attribute **does not fill an element slot in the aggregate containing it** — the spec's own
  example is a three-element array holding `:1 :2 |1 +ttl :3600 :3`, where the attribute describes
  the third element. Getting this wrong is not a rendering quirk: the array ends one value early
  and the next frame is misread as the start of the following reply, desynchronising the
  connection. (Fixed in Phase 4; the canned-bytes harness covers it at three chunk sizes, since no
  Redis command emits a nested attribute today.)
- **Pushes (`>`)**: may arrive between replies at any time; dispatched to the session's push
  handler (printed if `--show-pushes`, always consumed).
- **Streaming bulk strings — the core perf feature.** When a `$<len>` / `=<len>` / `!<len>`
  header exceeds a threshold (default 1 MiB), the reader does *not* buffer the body. Instead the
  visitor (§5) receives a **`RespBodyReader` — a bounded `PipeReader`** slicing exactly the next
  N payload bytes out of the connection's input pipe (clamped `ReadAsync`/`AdvanceTo`
  delegation; on `Complete`, any unread remainder plus the trailing CRLF is drained so the
  connection is never poisoned). No Stream subclass:
  - the renderer hot path consumes `ReadOnlySequence<byte>` **zero-copy** straight from pipe
    segments (a `Stream.Read` API would force a copy into a caller buffer);
  - Stream-only consumers (BCL/third-party compression codecs) get one via the built-in
    **`PipeReader.AsStream()`** adapter at the codec boundary — one tiny adapter allocation,
    only paid when a codec chain is actually in play;
  - file sinks use the built-in `PipeReader.CopyToAsync(Stream|PipeWriter)`.
  Known costs of the pipe-based body (accepted): the bounded-slice implementation is subtly
  harder than a bounded Stream (consumed/examined bookkeeping against the parent reader,
  single-consumer discipline), and every compression codec re-enters Stream world anyway via
  `AsStream()` because `GzipStream`/`ZstdSharp`/`LZ4Stream` only compose over Streams — the
  purity win is real only on the no-codec render/copy paths (which are the common ones).
  Peak memory for a 500 MB `GET` is one pipe segment (~64 KB), not 500 MB. Aggregate replies
  containing a streamed element must be consumed in order (natural for a CLI, which renders in
  order).
- Small values (≤ threshold) are copied into pooled buffers (`ArrayPool<byte>`) owned by the
  `RespValue` tree and returned on dispose.

### 4.3 Writer

- Commands always sent as arrays of bulk strings (never inline mode).
- `RespWriter.WriteCommand(scoped args)` writes headers with `Utf8Formatter`, payloads from
  `ReadOnlySpan<byte>` / `Stream` (for `-x`/`-X`/encoded stdin bodies, the length must be known:
  buffer-or-spool stdin first — see §9.4).

---

## 5. Reply model

*(Revised after Phase 1 — the original spec here was a `RespValue : IDisposable` tree with
pooled leaves handed to renderers. That model is **incompatible with §4.2's streaming**: a tree
can't interleave a streamed child body with parent construction, so `MGET big1 big2` would have
forced full buffering. The implementation's push-based visitor is the correct core model and is
now the spec.)*

**The core reply model is a streaming visitor, `IRespVisitor`**
(`Redirepl/Protocol/IRespVisitor.cs`): the `RespReader` pushes events in wire order as bytes
arrive — `OnReplyStart`/`OnReplyEnd`,
`OnScalar(in RespScalar)` for fully-buffered values, balanced `OnAggregateStart(type,
count)`/`OnAggregateEnd` pairs (maps/attributes report *pair* counts), and
`OnStreamedStringAsync(type, length, verbatimEncoding, PipeReader body, ct)` for bulk payloads
over the stream threshold. Scalar/aggregate callbacks are deliberately synchronous (they run
while a `ReadOnlySequence<byte>` borrowed from the pipe is live); the streamed-body callback is
the one async point and runs outside the parse loop. The reader drains any unconsumed body
bytes plus the trailing CRLF, so an abandoning visitor never poisons the connection. Payloads
reach renderers as zero-copy slices of the pipe — no pooled-buffer lifetimes to manage.

```csharp
enum RespType { SimpleString, SimpleError, Integer, BulkString, Array,
                Null, Boolean, Double, BigNumber, BulkError, VerbatimString,
                Map, Attribute, Set, Push }
```

`RespValue` still exists but is demoted to a convenience for **small, internal** replies the
client itself needs to inspect (HELLO, later COMMAND DOCS) — capped at 64 MB, built by a
tree-materializing visitor, not `IDisposable`, never used by renderers.

Full wire-type fidelity is preserved (simple vs bulk string, verbatim encoding prefix, blob vs
simple error) because rendering depends on it.

---

## 6. Command-line surface

Grammar: `redirepl [OPTIONS] [cmd [arg [arg ...]]]`. No command → REPL (or stdin batch mode if
stdin isn't a tty). Phases: **P1** = MVP, **P2** = follow-up, **P3** = later/nice-to-have.

| Flags | Phase | Notes |
|---|---|---|
| `-h`, `-p`, `-s`, `-n`, `-a`, `--user`, `--pass`, `--askpass`, `--no-auth-warning`, `REDISCLI_AUTH` env | P1 | identical semantics to redis-cli; also honor `REDIREPL_AUTH` |
| `-u <uri>` | P1 | `redis://[user][:pass@]host[:port][/db]`, `rediss://` implies TLS, percent-encoding, **no query params** (redis-cli parity) |
| `-2` / `-3` | ✅ P1 | redirepl is RESP3-only (D2): `-3` is an accepted **no-op** (we already do what it asks); `-2` errors with a pointer to redis-cli for RESP2 servers |
| `-x` / `-X <tag>` | P1 | last-arg / tagged-arg from stdin (binary-safe) |
| `-r <n>` / `-i <sec>` | P1 | repeat + interval (`-1` = forever; fractional seconds) |
| `--raw` / `--no-raw` / `-d` / `-D` | P1 | raw is default when stdout is not a tty (`Console.IsOutputRedirected`) |
| `--json` / `--quoted-json` / `--csv` | ✅ P4 | see §7.3; combining them (or either with `--raw`/`--no-raw`) is a usage error, not redis-cli's silent last-flag-wins |
| `-e` | ✅ P1 | exit 1 on server error reply; the error goes to **stderr** and stdout is suppressed for that reply (redis-cli parity, verified) |
| `-t <sec>` | P1 | connect timeout |
| `--show-pushes yes\|no` | ✅ P1 | default yes when stdout is a tty **and `-o` is not given** (a push would corrupt the output file) |
| `-o <file>` | ✅ P1 | **redirepl extension**, see §9 |
| `--decode <chain>`, `--encode <chain>` | ✅ P3 | **redirepl extensions**, see §9 |
| `--tls`, `--sni`, `--cacert`, `--cacertdir`, `--insecure`, `--cert`, `--key`, `--tls-ciphers`, `--tls-ciphersuites` | ✅ P4 | §4.1; any of them implies `--tls`, since a certificate on a plaintext connection can only be a mistake |
| `--name` | ✅ P1 | `CLIENT SETNAME` after the handshake |
| `--quoted-input`, `-4`/`-6`, `--verbose` | P2 | not implemented |
| stdin batch mode (pipe commands, no `-x`) | ✅ P4 | newline-separated commands through the same `ReplSession` the prompt drives |
| `--scan`, `--pattern`, `--quoted-pattern`, `--count` | ✅ P4 | SCAN loop, one key/line; `--json`/`--csv` do not apply (parity) |
| `--stat` | ✅ P4 | redis-cli's column layout exactly, widths read out of its binary |
| `--bigkeys`, `--memkeys`, `--memkeys-samples` | ✅ P5 | fixed summary order, unlike redis-cli's unstable one — see §13 |
| `--latency`, `--latency-history`, `--latency-dist`, `--latency-percentiles`, `--mono` | ✅ P5 | one-shot when stdout isn't a tty (parity, and confirmed) |
| `-c` cluster follow (MOVED/ASK) | ✅ P5 | reconnect to target, `ASKING`, follow up to 16 hops, print `-> Redirected...` at the prompt only |
| `--pipe`, `--rdb`, `--replica`, `--eval`, `--ldb`, `--cluster`, `--hotkeys`, `--keystats`, `--lru-test`, `--intrinsic-latency` | out of scope | print "not supported" pointing at redis-cli |

Environment: `REDIREPL_HISTFILE` (default `~/.redirepl_history`), `REDISCLI_AUTH`/`REDIREPL_AUTH`,
`NO_COLOR` (honored by PrettyPrompt automatically).

### 6.1 Argument parsing: System.CommandLine 3.0.0-preview.7 (⚠ read this before writing code)

We use **`System.CommandLine` 3.0.0-preview.7.26381.103**. **Do not write System.CommandLine
code from memory.** LLMs and most blog posts know the 2.0.0-**beta4** API; the big renames
happened between beta4 and 2.0 GA (Nov 2025), and 3.0 (built from `main`, flows into .NET 11
SDK previews) adds a small delta on top. Code using any of these **will not compile**:
`Option<T>(name, description)` ctors, `AddAlias`, `AddOption`, `IsRequired`, `SetHandler`,
`InvocationContext`, `System.CommandLine.NamingConventionBinder`. Everything below was verified
by inspecting the actual package (`dotnet dnx dotnet-inspect -- member <Type> --package
System.CommandLine@3.0.0-preview.7.26381.103`) and by compiling and running test programs
against it (2026-08-15). When in doubt, re-verify with dotnet-inspect the same way.

Why the preview is required at all: **`Argument.CaptureRemainingTokens` is 3.0-only** — added
in [PR #2783](https://github.com/dotnet/command-line-api/pull/2783) for exactly the
"`dnx <tool>` forwards everything after the first positional" grammar (issue #2760), first
shipped in 3.0.0-preview.5, and verified absent from the 2.0.x servicing branch. Its semantics:
once the parser starts filling the argument, all later tokens are consumed as if `--` had been
inserted — leading options still parse normally; the argument must be the command's last.
Breakage risk is low: the public API diff from 2.0 GA is tiny, the feature has a dedicated test
suite, and an internal 3.0.0-rc.1 build already exists with this surface unchanged.

**Verified 3.0-preview API shapes:**
- `new Option<T>("name", params string[] aliases)`; init-style props: `DefaultValueFactory =
  _ => …`, `Required`, `Arity`, `CustomParser`, `CompletionSources`
  (`List<Func<CompletionContext, IEnumerable<CompletionItem>>>`), `Validators`.
- `new Argument<T>("name")`; props `Arity` (`ArgumentArity.ZeroOrMore` etc.),
  **`CaptureRemainingTokens`**, `Validators`, `CompletionSources`.
- `Command`: `Options`/`Arguments`/`Subcommands` lists, `Add(...)`,
  `SetAction(Action<ParseResult>)` / `SetAction(Func<ParseResult, CancellationToken, Task<int>>)`,
  `Parse(IReadOnlyList<string> args, ParserConfiguration? config = null)`.
- `ParseResult`: `GetValue(optionOrArgumentInstance)` or `GetValue<T>("name")`,
  `GetRequiredValue`, `Errors` (`IReadOnlyList<ParseError>`), `Tokens`, `UnmatchedTokens`,
  `Action`, `Invoke()`/`InvokeAsync()`.
- `ParserConfiguration`: `ResponseFileTokenReplacer`, `EnablePosixBundling`.
  `InvocationConfiguration`: `Output`/`Error` TextWriters, `EnableDefaultExceptionHandler`.
- `RootCommand`: `Directives` (contains `suggest` by default → **dotnet-suggest tab-completion
  works with zero extra code**), built-in `HelpOption` (aliases `--help, -h, /h, -?, /?`) and
  `VersionOption` (`--version`) already in `Options`.

**The redis-cli grammar recipe (all behaviors verified by execution):**

```csharp
var root = new RootCommand("redirepl — Redis CLI");

// 1. redis-cli owns -h for host. Steal it from the built-in help option FIRST:
root.Options.OfType<HelpOption>().Single().Aliases.Remove("-h");

var hostOpt = new Option<string>("-h") { DefaultValueFactory = _ => "127.0.0.1" };
var portOpt = new Option<int>("-p")    { DefaultValueFactory = _ => 6379 };
// ... all other options ...

// 2. Greedy trailing command words — CaptureRemainingTokens is the whole trick:
var cmdArg = new Argument<string[]>("cmd")
{
    Arity = ArgumentArity.ZeroOrMore,
    CaptureRemainingTokens = true,   // stops option parsing at the first positional
};
root.Options.Add(hostOpt); /* ... */ root.Arguments.Add(cmdArg);

// 3. Redis keys/values may start with '@' — kill response-file expansion:
var parserConfig = new ParserConfiguration { ResponseFileTokenReplacer = null };

var result = root.Parse(args, parserConfig);
// 4. ALWAYS check Errors before GetValue — GetValue THROWS on conversion errors:
if (result.Errors.Count > 0) { /* print result.Errors, exit 2 */ }
var cmd = result.GetValue(cmdArg) ?? [];
```

Execution-verified behaviors this gives us:
- `-h myhost -p 6380 GET key` → host/port bound, `cmd = [GET, key]`.
- `GET -h` → `cmd = [GET, -h]` (`-h` captured verbatim, not parsed as an option). Same for
  `LPUSH mylist -5`, trailing `--decode`, and even a literal `--` token — everything after the
  first positional is verbatim. Exactly redis-cli's rule.
- `SET @key value` with `ResponseFileTokenReplacer = null` → `@key` preserved. (With the
  default config it becomes a "Response file not found" error — do not forget this.)
- Caveat: a leading *unknown* option (`redirepl --badopt GET k`) is NOT an error — it becomes
  `cmd[0]`. Add a validator: if `cmd[0]` starts with `-`, report a usage error (redis-cli
  errors on unrecognized options too).
- `--help` parses to `result.Action` = `HelpAction`; `result.Invoke()` runs it. Since redirepl's
  real work needs async + custom plumbing, the recommended pattern is: `Parse(...)`, handle
  `Errors`, then if `result.Action is not null` (help/version/suggest) call `result.Invoke()`
  and exit; otherwise proceed with our own main flow reading `GetValue(...)`.

Additional verified 3.0-preview notes:
- Prefer `Parse(string[] args, ...)` (raw `Main` args); the `Parse(string)` overload applies
  its own `SplitCommandLine` quoting — don't use it for real input.
- `EnablePosixBundling = false` is recommended alongside the response-file disable — bundling
  only affects known single-char aliases, but disabling removes a class of `-xyz` surprises.
- `--` before the first positional acts as the standard separator; once capture has started a
  literal `--` is captured verbatim. Strip a *leading* `--` from the captured words to match
  redis-cli.
- redis-cli's `-v` prints the version: alias `-v` onto the built-in `VersionOption` (don't
  define a competing option — see dotnet/command-line-api#2755).
- Known issues: `OperationCanceledException` escaping an action is swallowed into a bare exit
  code 1 (#2808) — catch it yourself around Ctrl+C paths; Ctrl+C properly cancels the main
  async action's `CancellationToken` (2s `ProcessTerminationTimeout`, exit 130) but hard-kills
  async *pre*-actions (#2836). The library is trimming/AOT-clean, and a NativeAOT
  `RootCommand` crash was fixed in preview.7 specifically (#2812) — do not downgrade to
  preview.5/6.
- Help customization: `HelpBuilder` is internal now; to extend help output, wrap the built-in
  action (`helpOption.Action = new MyHelpAction((HelpAction)helpOption.Action!)` with
  `MyHelpAction : SynchronousCommandLineAction`).

**Shell tab-completion — two systems, both free:**
- **dotnet-suggest (dynamic):** the `suggest` directive ships enabled on `RootCommand`. Users
  with the `dotnet-suggest` global tool + shell shim get completion of redirepl's options
  automatically (apps installed as .NET global tools are discovered automatically; otherwise
  one-time `dotnet-suggest register --command-path <path>`). Dynamic completions (Redis command
  names as the first `cmd` word) plug in via `cmdArg.CompletionSources.Add(ctx => ...)` — worth
  doing since the command table is embedded anyway (P2).
- **`System.CommandLine.StaticCompletions` (new sibling package, first published at
  preview.7):** generates static completion scripts for bash/zsh/pwsh/fish/nushell from the
  command tree (`redirepl completions script bash`), no dotnet-suggest tool needed; mark the `cmd`
  argument `IsDynamic` so the generated script calls back into redirepl (via `[suggest]`) for
  Redis command names only. AOT-safe. Adopt in P2/P3 —
  https://github.com/dotnet/command-line-api/blob/main/src/System.CommandLine.StaticCompletions/README.md

Exit codes: 0 ok; 1 server error with `-e` (or any error in non-interactive mode, parity with
redis-cli which prints to stderr and exits 1); 2 usage error; 3 connection failure.

---

## 7. Output rendering

All renderers are `IRespVisitor` implementations (§5) — they receive wire-order events (scalars
as zero-copy sequences, streamed bodies as bounded `PipeReader`s) and write through `OutputSink`
(an `IBufferWriter<byte>` over stdout or a file handle, UTF-8, no `Console.WriteLine` string
round-trips).

### 7.1 TTY (human) format — byte-for-byte redis-cli parity

- `(integer) 42`, `(double) 3.14`, `(true)`/`(false)`, `(nil)`, `(error) ERR msg`,
  `(big number) 3492890328...`, bulk strings quoted+escaped (`"…"` with `\n`, `\xhh` for
  non-printables — reimplement `sdscatrepr`), **verbatim strings printed raw and unquoted**
  (this is what makes `INFO` pretty under RESP3).
  *(Corrected premise, verified in Phase 1: redis-cli doesn't render big numbers as "unknown
  type" — it **aborts the connection with a protocol error** on big numbers, blob errors, and
  attributes. Redirepl rendering all three properly is a bigger win than originally claimed, and
  there is no redis-cli precedent to be "like" for them.)*
- Arrays: 1-based `N)` numbering, index column width = digits of max index, nested collections
  continue on the same line for element 1, subsequent lines indented by `idxlen + 2`.
- Sets: `1~`, Maps: `1# "key" => "value"` (pairs numbered), empties `(empty array/hash/set)`.
- Attributes: redirepl-defined format (no redis-cli precedent exists, see above) — a dim
  `(attribute)` marker laid out like a map, before the reply it annotates. Pushes render as
  arrays prefixed `(push)`, with continuation lines indented to stay aligned under the marker
  (`IIndentedVisitor`).
- Documented parity gap (accepted): a map value that is itself a single-pair map with a
  multi-line value renders on the `=>` line, where redis-cli moves it to its own line. Exact
  parity would require buffering the entire formatted reply the way redis-cli does — incompatible
  with streaming 500 MB replies. Every other map-value shape matches byte-for-byte
  (`ParityTests`).
- Streamed huge bulk strings in TTY mode: escaping is chunk-safe (stateless byte-wise escape),
  so we stream even to the terminal. Add safety valve `--max-display <bytes>` (default
  unlimited for parity; when set, truncate with `... (N more bytes, use -o file)` notice).

### 7.2 Raw

Bare bytes exactly (status/bulk/verbatim verbatim; integer digits; nil → empty; error → message;
aggregates joined by `-d`, replies by `-D`). This is the binary-safe path: `redirepl GET k > f` and
`redirepl -o f GET k` produce exact value bytes.

### 7.3 CSV and JSON

*(As built in Phase 4. The shapes redis-cli renders are matched byte for byte — 34 cases in the
parity harness — so only the divergences are spelled out here.)*

CSV: `sdscatrepr`-style quoted strings, bare integers/doubles/big numbers, `NULL` for nil,
`true`/`false`, `ERROR,"msg"`, aggregates flattened with no brackets. The comma belongs to the
*sibling boundary*, not to whether an element printed anything, so `[1,[],2]` renders `1,,2` — that
is redis-cli's behaviour and it is load-bearing for column alignment.

JSON (`--json`): map→object (non-string keys stringified), array/set/push→array, nil→`null`,
integers and doubles copied through as the digits the server sent (no round trip through `double`,
which would destroy precision), verbatim/simple/bulk strings→JSON strings. `--quoted-json`
repr-escapes payload bytes first, then JSON-escapes that text, so the result is printable ASCII
whatever the value's bytes were.

**The governing rule is that every reply produces exactly one valid JSON document.** That single
rule settles the five places redis-cli's JSON output breaks down, each of which is therefore a
deliberate, documented deviation rather than an oversight:

| Reply | redis-cli 8.10.0 | redirepl |
|---|---|---|
| `-ERR bad` | `error:"ERR bad"` (not JSON) | `{"error":"ERR bad"}` |
| `,inf` / `,nan` | bare `inf` / `nan` (not JSON) | `"inf"` / `"nan"` |
| `(3492890328…` | `Unknown reply type: 13` | `"3492890328…"` (string, per the numbers note above) |
| `\|1\r\n…` attribute | protocol error, connection aborted | skipped — it is metadata about the reply, and emitting it would put two documents on one line |
| `--quoted-json` of `a"b` | `"a\\"b"` — escapes the backslash `sdscatrepr` emitted but not the quote, so the string ends early and the document does not parse | `"a\\\"b"`, which decodes back to the `sdscatrepr` text |

The rule is enforced, not just asserted: a theory parses the renderer's output with `JsonDocument`
for every frame type including the ones above, and `JsonDocument.Parse` rejects trailing content,
so a skipped attribute that still emitted something would fail there.

Attributes are dropped from **raw** output too, for a different reason: raw is the binary-safe
payload channel, and `redirepl -o file GET k` must produce exactly the value's bytes. They are still
rendered in the human format (§7.1).

---

## 8. Interactive REPL (PrettyPrompt)

### 8.1 Session shell

```csharp
var prompt = new Prompt(historyFile, new RedireplPromptCallbacks(session), configuration: cfg);
while (true) {
    var r = await prompt.ReadLineAsync();
    if (!r.IsSuccess) continue;                       // Ctrl-C at prompt clears line
    await session.ExecuteAsync(r.Text, r.CancellationToken);  // Ctrl-C during execution
}
```

`PromptResult.CancellationToken` is the cancellation story for long commands: on Ctrl-C during
a running command, abandon-and-**reconnect** (a half-read RESP stream can't be safely resumed;
redis-cli behaves the same for blocked commands).

- **Prompt string** (parity): `host:port` (`redis /path/sock` for sockets), `[db]` when db≠0,
  `(TX)` inside MULTI, `> `. Disconnected: `not connected>`.
  Rendered as `FormattedString` with subtle coloring.
  *(Phase 4: the `(subscribed mode)` state listed here originally is unreachable and was dropped.
  §8.3's model returns to the prompt only by dropping the connection, so the session is never
  subscribed while a prompt is drawn.)*
- **Meta-commands** (redirepl-specific, `:`-prefixed so they can't collide with server commands):
  `:decode <chain|off>`, `:encode <chain|off>`, `:set hints on|off`, `:help`. Plus redis-cli
  parity built-ins handled client-side: `HELP [cmd|@group]`, `CLEAR`, `QUIT`/`EXIT`,
  `CONNECT host port`, repeat prefix `5 INCR x`.
- **Per-command suffixes** (parsed by `InputParser`, never sent to server — see §9.3):
  `... | <codec-chain>` and `... > <file>`.
- **Startup hint** (deviation; redis-cli prints nothing before its banner): a dimmed block above
  the `Connected to …` line showing `| <chain>`, `> <file>` and `:decode`, with the codec names
  listed from `CodecRegistry` rather than hardcoded. The suffixes and the `:` commands are the
  two features with no redis-cli equivalent, so nothing a user already knows leads them to try
  either, and the completion list only offers a `:` command to someone who has already typed a
  colon. Interactive only — `BatchRunner` drives `ExecuteLineAsync` directly and never sees it, so
  a piped script's stdout stays payload-only.

### 8.2 PrettyPrompt callbacks

- **`GetCompletionItemsAsync`**: at position 0 → command names (+ meta-commands), from the
  `CommandInfo` table (live COMMAND DOCS). Each `CompletionItem` gets
  `getExtendedDescription` → lazy doc pane: colored syntax line, summary, since, complexity,
  group. Container commands complete two-level (`CLIENT ` → subcommands, from the
  `command|subcommand` docs entries). Argument-position completion for enum-ish tokens
  (`pure-token` / `oneof` argument nodes: `EX`, `NX`, `WITHSCORES`, …) based on the parsed
  argument tree and current token index. Key-position completions optionally via a bounded
  `SCAN ... COUNT 100` (off by default; `:set complete-keys on`) — never `KEYS`.
- **`GetOverloadsAsync`** — the redis-cli "inline hint" equivalent (PrettyPrompt has no ghost
  text; the overload pane is the vehicle): one `OverloadItem` whose signature is the full
  syntax rendered from the argument tree (`SET key value [NX|XX] [GET] [EX seconds|...]`),
  `ArgumentIndex` computed from the caret's token index so the current argument is highlighted.
- The overload pane is the *only* hint left once an argument is being typed, because the
  completion list cannot survive the space that starts one: `CompletionPane` closes itself
  whenever the span `GetSpanToReplaceByCompletionAsync` returns moves to a different token, with
  no callback in between. So `KeyBindings.TriggerOverloadList` — the one binding PrettyPrompt
  leaves empty by default, meaning the pane never opens on its own — is bound to Space in
  `ReplSession`, and the pane takes over exactly where the list gives up. It then re-renders on
  every keystroke until the line is submitted or `GetOverloadsAsync` stops resolving a command.
- Accepted cost of that binding: PrettyPrompt gives the arrow keys to whichever pane is open, so
  while the hint is up, Up/Down cycle overloads (a no-op — redirepl renders one) instead of
  recalling history. Escape closes the pane and hands them back, and `:set hints off` keeps it
  from ever opening. Recall from an empty prompt is unaffected: with no command to resolve there
  is no overload, so the pane is closed.
- **`HighlightCallbackAsync`**: command name green if known / red if unknown, quoted strings
  yellow, numbers cyan, option tokens (matched `pure-token`s) magenta, meta-commands dim.
- **`TransformKeyPressAsync`**: Enter submits unless quotes are unbalanced → insert newline
  (multi-line editing of long commands, a genuine improvement over redis-cli).
- Accepted behavior (Phase 2): Enter also commits the highlighted completion when the list is
  open (PrettyPrompt's default, kept deliberately) — a command typed out in full while the list
  is open takes a second Enter to submit. Documented in README.
- **`GetKeyPressCallbacks`**: `F1` → open `https://redis.io/commands/<cmd>` in browser,
  `Ctrl+D` on empty line → exit. (Pattern lifted from CSharpRepl.)
- History: PrettyPrompt persistent history (base64-per-line, multiline-safe, deduped, capped
  ~500). Note: prefix-filtered Up/Down, no Ctrl-R incremental search — acceptable v1 gap.

### 8.3 Modes that leave the prompt

PrettyPrompt owns the screen while `ReadLineAsync` is pending; nothing else may write. So
`SUBSCRIBE`/`PSUBSCRIBE`/`SSUBSCRIBE` and `MONITOR` **drop out of the prompt into a plain
streaming read-loop** (print frames as they arrive, Ctrl-C to return to the prompt) — exactly
redis-cli's model. Messages are always `>` push frames (RESP3-only, per D2 — no RESP2 modal
subscribe-state or array-sniffing to implement).

*(As built in Phase 4.)* The crux is that these modes **cannot go through the request/response
path at all**: under RESP3 the subscribe confirmation is itself a push frame, so `ExecuteAsync`
routes it to the push handler and then blocks forever waiting for a reply the server will never
send. They send the command and then read with `RespConnection.ReadFrameAsync`, which delivers the
next frame of any kind with no push routing — in these modes every frame *is* the output, so the
`(push)` marker is not applied either. Output is flushed per frame, since a subscriber that only
sees messages once a 64 KB buffer fills is useless.

**Blocking commands need nothing here**, contrary to the original text above. `BLPOP`, `XREAD
BLOCK`, `WAIT` and friends send exactly one reply, so they wait in the ordinary path and Ctrl-C
abandons them like any other command. redirepl therefore has no list of blocking commands to keep up
to date, which a test pins deliberately.

Ctrl-C ends the mode rather than the session, and **drops the connection** rather than sending
`UNSUBSCRIBE`: the interrupt can land mid-frame, and a half-read frame cannot be resumed. That is
the same abandon-and-reconnect policy as an interrupted ordinary command (§8.1), and it
unsubscribes as a side effect.

Pushes that arrive *between* prompt reads (e.g. invalidation messages) are drained and printed
before the next `ReadLineAsync`, so they never surface later in front of an unrelated command's
reply. The drain is non-blocking — `RespReader.TryPeekType` over `PipeReader.TryRead` — so an idle
prompt costs nothing; it can only ever wait on a frame that is already partly buffered, and that
one is by definition mid-flight.

Quoting rules in `InputParser` (parity): double quotes with `\xhh`/`\n`/… escapes, single quotes
literal with `\'`, unquoted whitespace-separated; unbalanced quotes → `Invalid argument(s)`.

---

## 9. Codec pipelines (JSON / gzip / zstd / …) — the flagship feature

### 9.1 Model

A chain = zero or more **byte transforms** + at most one terminal **formatter**:
transforms `gzip zlib deflate br zstd lz4 base64 hex`; formatters `json utf8 hex raw`.
`auto` = sniff magic bytes per stage until nothing matches, then pick `json` if the result
parses as JSON, else `utf8` if valid UTF-8, else `hex` preview. Everything is `Stream`-composable
(`GzipStream`, `ZstdSharp.Decompression­Stream`, `LZ4Stream`, `Base64…`), so **transform-only
decode chains stream** — a multi-MB gzipped value decodes on its way to stdout without
buffering; only `auto` (sniffing), `json`, and `hex` need the whole value.

The JSON formatter (as built in Phase 3, revised from the original spec):
- **Parses with `Utf8JsonReader` but does NOT use `Utf8JsonWriter`.** Probed, not assumed: the
  writer forces a choice redirepl must not make — typed `Write*Value` indents but rewrites content
  (numbers round-trip through `double`, so big/precise numerics are destroyed; every encoder
  escapes astral characters, so an emoji comes back as two backslash-u surrogate escapes
  instead of its UTF-8 bytes), while `WriteRawValue` preserves
  bytes but emits no indentation under either validation mode. Since redirepl exists to show what
  is actually stored, it emits indentation/structure itself and **copies token bytes verbatim**.
  Invalid JSON → error with byte position, from the reader.
- **Formats atomically into memory; declines above 64 MB** (clear message, previous-stage bytes
  shown instead). No temp-file spill, deliberately: the §9.1 failure contract (show the
  previous stage's output on formatter failure) requires knowing the outcome before anything
  reaches stdout, so a streaming/spilling formatter would already have emitted a partial
  document by the time it failed. Pretty-printing >64 MB JSON to a terminal is not a real use
  case; `-o` users can decode without the `json` stage.

Decoding applies to **bulk-string payloads in replies** (scalars and aggregate elements alike —
so `HGETALL | zstd,json` decodes each field value; keys are left alone).

Formatter output (e.g. pretty-printed JSON) is written verbatim — unquoted, multi-line — the
same way TTY mode treats verbatim strings; it does not go through bulk-string quoting/escaping.

**Stage failure in an explicit chain**: print a diagnostic **to stderr**
(`(decode error at stage 'json': invalid start of value at byte 0; showing output of previous
stage)`) and fall back to rendering the output of the **last successful stage** (e.g. for
`zstd,json` on non-JSON content: the decompressed bytes, shown as a normal bulk string —
quoted/escaped on a tty, raw bytes when redirected or with `-o`). Stdout stays payload-only and
the exit code is unaffected: a decode failure is a display concern, not a command failure.
Contrast with `auto`, where stages are sniffed guesses — content that isn't JSON simply selects
`utf8`/`hex` instead, with no error. An explicit chain is a user assertion, so mismatches are
surfaced loudly.

### 9.2 One-shot UX

```bash
redirepl --decode auto GET session:123            # sniff: gzip → json → pretty-printed
redirepl --decode zstd,json GET big:key           # explicit chain
redirepl --decode zstd -o value.json GET big:key  # decode + stream to file, binary-safe
redirepl --encode gzip -x SET key < file.json     # compress stdin before storing
redirepl --encode json -x SET key < file.json     # validate+minify JSON before storing
```

`--decode` sets the display chain for that invocation; `--encode` transforms the stdin-provided
argument (`-x`/`-X`) before it is sent. `-o <file>` is a redirepl extension: stream the (decoded)
reply payload raw to a file regardless of tty (equivalent to `--raw -D "" > file` but explicit,
binary-safe on Windows, and compatible with decode chains).

### 9.3 Interactive UX

```
127.0.0.1:6379> GET session:123 | gzip,json        # per-command decode chain
127.0.0.1:6379> GET big:key | zstd > value.json    # decode + redirect to file
127.0.0.1:6379> GET big:key > dump.bin             # raw bytes to file
127.0.0.1:6379> :decode auto                       # session default (like RedisInsight's setting)
127.0.0.1:6379> SET key !gzip<file.json            # (P2) encode file content as an argument
```

Parsing rule to avoid collisions with legitimate arguments: the trailing `| chain` / `> file`
suffixes are recognized only when `|`/`>` appear as **unquoted standalone tokens** and (for `|`)
every segment names a known codec. Quoted `"|"` or `">"` are always ordinary arguments. Repeat
prefix composes: `5 GET k | json`.

### 9.4 Encoding input

Encode chains run left-to-right on the input bytes (`--encode gzip` = gzip it; `--encode
json,gzip` = validate/minify JSON then gzip). **Encode failures are fatal** (unlike decode
failures, which are display-only): a dedicated `CodecException` surfaces as a clean one-line
message with position info and exit code 1 — deliberately not a broad `InvalidDataException`
catch, so unrelated I/O errors still crash loudly. Because RESP bulk strings are length-prefixed, the
encoded body must be fully produced before send: buffer in pooled memory up to 64 MB, spool to a
temp file above that, then stream to the socket. Same mechanism handles plain `-x` with huge
stdin.

---

## 10. Performance requirements & techniques

Targets (integration-test-enforced where practical):
- `GET` of a 500 MB value with `-o file`: peak managed heap growth < 16 MB; throughput
  network-bound. *(Phase 1 measured: 625 KB allocated reading 100 MB — comfortably met.)*
- `SET` of a 500 MB value via `-x` (piped stdin): peak managed heap growth **< 80 MB** —
  i.e. bounded by §9.4's 64 MiB pooled spill threshold plus pool overhead, NOT proportional
  to the value. *(Resolved contradiction: this target originally said < 16 MB, which is
  arithmetically impossible alongside §9.4's "buffer up to 64 MB before spooling". Ruling:
  §9.4's threshold stays at 64 MiB — spooling medium payloads (8–64 MB values are common) to
  disk on every SET is a worse trade than 64 MB of transient pooled memory in a short-lived
  CLI process; the truly huge direction (GET) already meets the strict bound. Phase 1 measured
  99.4 MB peak working set ≈ 75 MB over baseline: within this target.)*
- Optional future optimization (not required): when stdin is a **seekable** handle
  (`redirepl -x SET k < file` under cmd/bash — note PowerShell has no `<` redirection), the length
  is knowable upfront, so the body can stream straight from the file with zero
  buffering/spooling, restoring the < 16 MB bound for that case.
- 100k-element `LRANGE` render to non-tty stdout: no per-element string allocations
  (UTF-8 all the way; `Encoding` conversions only for TTY escaping which is byte-wise anyway).
- REPL keystroke latency: completion computation < 10 ms on the 240+ command table
  (precomputed sorted arrays; no LINQ in the hot path).

Techniques: System.IO.Pipelines everywhere; `SequenceReader<byte>`; `ArrayPool` leaf buffers with
deterministic disposal; `IBufferWriter<byte>` output sink with 64 KB flush granularity;
`Utf8Parser`/`Utf8Formatter` for numerics; no `string` materialization of values (only command
*names* are interned as strings for metadata lookup); streamed bulk bodies (§4.2); zero
reflection/serializers on the hot path. AOT-friendly by construction (worth publishing
`PublishAot=true` builds eventually; verify PrettyPrompt compatibility, not a v1 gate).

---

## 11. Valkey (and Garnet) support

Everything above is server-neutral by design: RESP3 + `HELLO` negotiation, live `COMMAND DOCS`
(Valkey supports it), no client-side command validation. Specific touches:
- Detect server from `HELLO` reply / `INFO` (`server:redis` vs `server:valkey`,
  `valkey_version`); show it in the startup banner and use the right docs URL for F1
  (`valkey.io/commands/<cmd>` when connected to Valkey).
- Never assume db 0-only in cluster mode (Valkey 9 supports SELECT in cluster).
- Embedded fallback table = Redis 8.x `commands/*.json`; that's fine because the fallback only
  matters for servers too old for COMMAND DOCS, and hints are advisory anyway (unknown typed
  commands are always sent verbatim).

---

## 12. Testing strategy — integration-first

Per project owner preference: integration tests against a real server, not unit-test mocks. xUnit
project `Redirepl.Tests`.

- **The server**: `RedisAvailability` starts one **Testcontainers** `redis:8.10.0` container per
  test run and exposes its mapped host/port; everything else in the suite reads those. The version
  is pinned because the parity suites diff byte-for-byte against redis-cli 8.10.0. What follows
  from owning the server outright:
  - **Nothing to configure.** The container is started with `--enable-debug-command yes`, which is
    what `DEBUG PROTOCOL` needs and is an **immutable startup config**, so it cannot be a
    `CONFIG SET`. `local` does *not* work: a port-mapped client reaches the server from the Docker
    gateway address, not from 127.0.0.1. Enabling `DEBUG` wholesale is acceptable only because the
    server is a throwaway — it includes `SEGFAULT`, `PANIC` and `SLEEP`.
  - **No shared state to defend.** The suite may flush databases freely; nothing it does can reach
    a developer's own data.
  - **Reproducible metadata.** The opt-in `REDIREPL_REGENERATE_COMMANDS=1` snapshot regeneration
    reads `COMMAND DOCS` from the pinned image, so it produces the same `commands.json` on any
    machine. That image bundles `search`, `vectorset`, `timeseries`, `bf` and `ReJSON`, so their
    commands are in scope.
  - **Cleanup is Ryuk's.** xUnit v2 has no assembly-wide teardown hook, so nothing stops the
    container explicitly; the Testcontainers resource reaper removes it when the test process
    exits, however it exits.
  - **Docker is the one hard prerequisite**, and its absence is a skip-with-reason, not a failure.
  - **`redis-cli` on `PATH` is the other**, for the parity suites, and it is deliberately *not*
    containerised: those comparisons pipe stdin and assert raw stdout bytes, and `docker exec`
    supports neither.
- **Isolation**: each test class uses `SELECT 15` and a unique run prefix `t:{guid}:`; collection
  fixture flushes only its own keys (`SCAN MATCH t:{guid}:*` + `UNLINK`) — never `FLUSHALL`. This
  keeps the suites independent of each other, which is what the serialized-but-shared-server
  design needs.
- **Protocol tests** (in-process, `RespConnection` API): round-trip every RESP3 type using
  `DEBUG PROTOCOL <type>`. Corrected facts from Phase 1: the supported type list is
  `string|integer|double|bignum|null|array|set|map|attrib|push|verbatim|true|false` (there is
  **no `err`**, and `push`/`attrib` send that frame *plus* a following real reply). The
  canned-bytes harness `Redirepl.Tests/Infrastructure/RespTestHarness.cs` covers every type offline
  as well, for the frames a server will not produce. Also: huge-value streaming
  (SET 100 MB random, GET asserting content hash and bounded `GC.GetAllocatedBytesForCurrentThread`);
  binary-safety (values containing `\r\n\0` and every byte 0–255).
- **End-to-end CLI tests**: run the published `redirepl` binary as a subprocess with args + piped
  stdin/stdout, assert exact bytes: output-format parity cases (TTY vs redirected, `--json`,
  `--csv`, `-d`/`-D`), `-x`/`-X` round-trips, codec chains (`--encode gzip` then `--decode
  auto`), `-o` binary fidelity, exit codes (`-e`), `-r`/`-i`, URI parsing, pub/sub
  (`SUBSCRIBE` in one process, `PUBLISH` from another, assert streamed messages).
- **CLI grammar tests** (in-process, `root.Parse(...)`): the §6.1 behaviors — option-lookalike
  tokens after the first positional captured verbatim (`GET -h`, `LPUSH l -5`), `@`-prefixed
  keys survive (response files disabled), `-h` binds to host not help, leading-unknown-option
  validator fires, `Errors`-before-`GetValue` discipline.
- **REPL tests** (as built in Phase 2): `RunAsync` takes an optional `IConsole` seam, so a
  `FakeConsole` drives the *real* PrettyPrompt loop — testing the integration, not just
  dispatch (this caught the Enter/completion-commit interaction). Gotcha for future fakes: the
  fake must report `KeyAvailable = false`, or PrettyPrompt treats a key burst as pasted text
  and Enter never submits. Plus direct `RedireplPromptCallbacks` assertions
  (completions/overloads/highlighting) against a live `COMMAND DOCS` load.
- **Input-parser differential tests**: the REPL tokenizer (reimplementation of redis
  `sdssplitargs`, `byte[]` tokens for binary safety) is verified against redis-cli *itself* —
  each quoting/escape case is piped through redis-cli's interactive parser using `ECHO` in raw
  mode and the argument bytes hex-compared (`InputParserParityTests`). Keep this suite
  mandatory for any tokenizer change.
- **Format parity harness** (optional but valuable): if `redis-cli` is available on PATH, run
  the same command through both binaries and diff output for a matrix of replies.
- **Streaming-mode fixtures** (as built in Phase 4, all keep-mandatory): the modes that never exit
  cannot use "run to completion, then assert", so `RedireplProcess.Start` returns a `RedireplStream`
  read a line at a time with a timeout, and `SharedBuffer` is a stream a test can read *while* the
  code under test writes to it — the test has to see the message before it can decide to
  interrupt. Push delivery is tested with real client-side-caching invalidations
  (`CLIENT TRACKING ON`), which is the only reliable way to make the server push to an idle
  connection.
- **Scratch database** (Phase 5): `--bigkeys`/`--memkeys` report on a *whole* database, so they
  cannot share one with the prefix-isolated tests. They own db 14 and flush it before seeding. The
  flush needs no guard in front of it: the container holds nothing but what the suite put there.
- **Stub servers** (Phases 4–5): `StubRespServer` answers scripted RESP3 replies, which is the only
  way to test behaviour a standalone server will not produce — cluster `MOVED`/`ASK` redirects in
  particular. Two of them stand in for two cluster nodes.
- **TLS fixture**: the integration server is plaintext-only, so `TlsRespServer` generates a
  certificate for the run (naming both `localhost` and 127.0.0.1, so name validation is real) and
  speaks just enough RESP3 to answer `HELLO 3` and a command. Note for future work: on Windows a
  certificate must be round-tripped through PKCS#12 before `SslStream` will use it as a server
  credential, and the private key must be exported from the *generating* key — the one that comes
  back out of a PKCS#12 load is a non-exportable CNG handle.
- **Source hygiene**: control characters have twice reached a `.cs` file where an escape was
  intended (a NUL in `ParityTests`, a 0x01 in `ScanAndBatchTests`). Both compile and pass, but git
  then classifies the file as binary and it never shows a readable diff again. Always write the C# escape form, and when in doubt scan the tree for bytes below 0x20 other than tab/CR/LF.

---

## 13. Implementation phases

Each phase ends green on integration tests and runnable end-to-end.

- **Phase 1 — protocol core + one-shot mode. ✅ DONE 2026-08-15.** Socket-backed `IDuplexPipe`
  transport, `HELLO 3` (RESP3-only, clear error otherwise), full reader/writer with the
  `IRespVisitor` streaming model (§5) and `RespBodyReader` bodies, TTY/raw renderers,
  System.CommandLine 3.0 parsing per §6.1 (incl. dotnet-suggest), flags: connection basics
  incl. auth/URI, `-x/-X`, `-r/-i`, `--raw/--no-raw`, `-d/-D`, `-e`, `-t`, `--show-pushes`,
  `-o`, `-3` no-op. 214 tests green (incl. 39 byte-diff parity tests vs redis-cli 8.10.0);
  500 MB SET 2.3 s, 500 MB GET-to-file 0.8 s, 625 KB allocated reading 100 MB.
  Untested: `-s` Unix socket (implemented; local server is TCP-only — cover when a socket
  server is available, e.g. WSL).
- **Phase 2 — REPL. ✅ DONE 2026-08-15.** PrettyPrompt session (`IConsole` test seam), binary-
  safe `sdssplitargs` tokenizer (differential-tested against redis-cli via ECHO), prompt states
  (`[db]`/`(TX)`), history, HELP/HELP @group/CONNECT/CLEAR/repeat-prefix/F1/Ctrl+D, Ctrl+C
  abandon-and-reconnect, COMMAND DOCS → argument tree/subcommands/syntax renderer + 233 KB
  embedded snapshot fallback (regenerate: `REDIREPL_REGENERATE_COMMANDS=1`), completions with docs
  pane + overload hints + highlighting. 341 tests green. Deferred within-phase (per §8.2/§13):
  key-position completion via bounded SCAN; SUBSCRIBE/MONITOR/blocking modes are Phase 4.
  Syntax-renderer defects found by dogfooding over gnarly commands (BITFIELD/SORT block
  keywords, MIGRATE empty-string alternative, required-choice `<>` grouping) — fixed and
  regression-tested.
- **Phase 3 — codecs. ✅ DONE 2026-08-15.** `ICodec` set (gzip/zlib/deflate/br/zstd/lz4/base64/
  hex), chain parser, magic-byte sniffing, byte-verbatim JSON formatter (§9.1 as revised),
  `--decode/--encode` with `CodecException` fatal-encode semantics, REPL `| chain`, `> file`,
  `:decode`. 446 tests green (+1 opt-in skip). Verified by review: gzip+`auto` round-trip with
  emoji and 23-digit numerics preserved verbatim; wrong-chain fallback to previous-stage bytes
  with stderr diagnostic and exit 0; invalid `--encode json` → clean message, exit 1; 1 MB
  random binary zstd round-trip byte-identical via `-o`. Deferred: §9.3's P2 interactive input
  encoding (`SET key !gzip<file.json`) — no stdin argument exists in a REPL session; needs its
  own design thought in Phase 4+.
- **Phase 4 — modes & polish. ✅ DONE 2026-08-15.** SUBSCRIBE/PSUBSCRIBE/SSUBSCRIBE and MONITOR
  read-loop modes (§8.3 as revised) with idle push draining, `--json/--quoted-json/--csv` (§7.3
  as revised), `--scan/--pattern/--quoted-pattern/--count`, stdin batch mode over the same
  `ReplSession` the prompt drives, TLS (§4.1 as revised), `--stat`. 619 tests green (+1 opt-in
  skip), 34 new byte-diff parity cases. Three defects found by building the tests rather than by
  review, all of which would have shipped:
  - a **nested attribute consumed an element slot**, ending its aggregate one value early and
    desynchronising the connection (§4.2) — a protocol bug, not a rendering one;
  - `--cert`/`--key` was **broken on every Windows machine** by SChannel's rejection of ephemeral
    PEM key handles (§4.1);
  - redis-cli's own `--quoted-json` emits invalid JSON for any value containing `"` (§7.3), which
    settled the deviation policy for the whole format.

  Deferred within-phase: `--quoted-input`, `-4`/`-6`, `--verbose`; key-position completion via
  bounded SCAN (`:set complete-keys on`); §9.3's P2 interactive input encoding. `-s` Unix sockets
  remain implemented-but-untested from Phase 1.
- **Phase 5 — the P3 backlog. ✅ DONE 2026-08-15.** `--latency`/`--latency-history`/
  `--latency-dist`/`--latency-percentiles`/`--mono`, `--bigkeys`/`--memkeys`/`--memkeys-samples`,
  and `-c` cluster redirect following. 670 tests green (+1 opt-in skip). `--pipe`, `--rdb`,
  `--replica`, `--ldb` and `--cluster` management stay out of scope per §1; `--quoted-input`,
  `-4`/`-6`, `--verbose`, `--hotkeys` and `--keystats` remain unimplemented.

  Notes worth keeping, all of them things the work turned up rather than things it assumed:
  - redis-cli's formats were recovered from its **binary** (format strings, the `--latency-dist`
    colour palettes, the `--stat` column widths) wherever the mode never terminates and its output
    therefore cannot be captured. The `--latency-dist` legend turned out to be a complete
    specification of its own bucket table, and the recovered colour ramp is green-to-red — not the
    greyscale-into-yellow one the adjacent mono palette suggests.
  - **`--bigkeys` summary order is a deliberate deviation.** redis-cli iterates an internal hash
    table, and the order is not stable between runs on the same data. redirepl fixes it so
    successive runs are diffable; parity is enforced by comparing both binaries' output as line
    *sets*, which still pins every line byte for byte.
  - **A redirect is an error reply**, so under `-c` top-level errors are captured before rendering
    and only replayed once they turn out not to be redirects — reusing the mechanism `-e` already
    needed. Without that, a streaming client prints the `MOVED` before it can act on it.
  - redis-cli follows redirects unboundedly; redirepl stops at 16 hops, because two nodes
    disagreeing about a slot otherwise hang the client rather than reporting anything.
  - Percentiles use a fixed two-tier histogram (1 µs to 100 ms, then 1 ms to a minute) so memory is
    constant however long a session runs — the same trade hdr_histogram makes, without the
    dependency.

Definition of done for redis-cli-parity items: behavior matches the redis-cli docs/source notes
captured in this document (§6–§8), verified by e2e tests; deviations are deliberate and listed in
README ("differences from redis-cli": **RESP3-only** (no RESP2, requires Redis 6+/Valkey), `-o`,
codec pipelines, big-number rendering, multiline editing, overload-pane hints instead of inline
ghost text, dotnet-suggest shell completion).

---

## 14. Reference index

- RESP3 spec: https://redis.io/docs/latest/develop/reference/protocol-spec/
- redis-cli docs: https://redis.io/docs/latest/develop/tools/cli/ · source:
  https://github.com/redis/redis/blob/unstable/src/redis-cli.c
- Command metadata: https://redis.io/docs/latest/commands/command-docs/ ·
  https://github.com/redis/redis/tree/unstable/src/commands ·
  argument model: https://redis.io/docs/latest/develop/reference/command-arguments/
- PrettyPrompt: https://github.com/waf/PrettyPrompt (see `PromptCallbacks`, `CompletionItem`,
  `OverloadItem`, `KeyBindings`; CSharpRepl as the reference consumer)
- Pipelines background: Marc Gravell "Pipe Dreams" pts 1–3
  (https://blog.marcgravell.com/2018/07/pipe-dreams-part-1.html) · RESPite (reference only):
  https://github.com/mgravell/RESPite
- Valkey: https://valkey.io/topics/migration/ · COMMAND DOCS: https://valkey.io/commands/command-docs/
- Codec prior art: RedisInsight decompression+formatters:
  https://redis.io/docs/latest/develop/tools/insight/ · iredis: https://pypi.org/project/iredis/
- Libraries: ZstdSharp https://github.com/oleg-st/ZstdSharp ·
  K4os.LZ4 https://github.com/MiloszKrajewski/K4os.Compression.LZ4
- System.CommandLine: https://github.com/dotnet/command-line-api (3.0 line = main branch;
  verify APIs with `dotnet dnx dotnet-inspect -- member <T> --package System.CommandLine@3.0.0-preview.7.26381.103`) ·
  dotnet-suggest: https://github.com/dotnet/command-line-api/blob/main/docs/dotnet-suggest.md
- Why not StackExchange.Redis: multiplexer/blocking docs
  https://stackexchange.github.io/StackExchange.Redis/PipelinesMultiplexers.html ·
  RESP3 notes https://stackexchange.github.io/StackExchange.Redis/Resp3.html
