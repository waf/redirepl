# redirepl

A Redis/Valkey command-line client for .NET 10, in the spirit of `redis-cli`, with first-class
RESP3 support, streaming of huge values, and (from Phase 3) built-in decoding of JSON / gzip /
zstd values.

See [DESIGN.md](DESIGN.md) for the full design and rationale.

## Status

**Phases 1–5 complete** — every redis-cli mode that is in scope, plus redirepl's own extensions.

| Phase | Scope | State |
|---|---|---|
| 1 | RESP3 protocol layer, streaming bodies, TTY/raw renderers, one-shot CLI | **done** |
| 2 | Interactive REPL, `COMMAND DOCS` metadata + embedded fallback, completions | **done** |
| 3 | Codec pipelines (`--decode`/`--encode`, `\| chain`, `> file`, `:decode`) | **done** |
| 4 | SUBSCRIBE/MONITOR, `--json`/`--csv`, `--scan`, `--stat`, batch mode, TLS | **done** |
| 5 | `--latency*`, `--bigkeys`/`--memkeys`, `-c` cluster redirects | **done** |

Out of scope, by design: `--pipe`, `--rdb`, `--replica`, `--lru-test`, `--intrinsic-latency`, the
Lua debugger (`--ldb`) and cluster *management* (`--cluster create/reshard/…`). Use `redis-cli` for
those. Still unimplemented from redis-cli's surface: `--quoted-input`, `-4`/`-6`, `--verbose`,
`--hotkeys` and `--keystats`.

### Codecs

The gap redis-cli never filled: values that are compressed or JSON display as themselves.

```bash
redirepl --decode auto GET session:123          # sniff gzip/zstd/lz4/zlib, then pretty-print JSON
redirepl --decode zstd,json GET big:key         # explicit chain
redirepl --decode gzip -o value.bin GET big:key # decode straight to a file
redirepl --encode gzip -x SET key < file.json   # compress before storing
redirepl --encode json -x SET key < file.json   # validate and minify before storing
```

In the REPL, a chain or a redirect can be appended to any command:

```
127.0.0.1:6379> GET session:123 | gzip,json     # decode this reply
127.0.0.1:6379> GET big:key | zstd > value.json # decode and write to a file
127.0.0.1:6379> :decode auto                    # session default
```

Transforms are `gzip zlib deflate br zstd lz4 base64 hex`; terminal formatters are
`json utf8 hex raw`. `hex` is both, so position decides: last means "show me hex", earlier means
"decode hex text". A trailing `| …` is only treated as a chain when every segment names a codec, so
`SET k "|"` and `LPUSH l | somekey` still work as ordinary arguments.

Decoding applies to bulk-string values anywhere in a reply — `HGETALL | zstd,json` decodes each
field value — but never to map keys. A transform-only chain composes as a pure stream, so a value
too large to buffer is decoded on its way to the terminal.

**Failure semantics.** An explicit chain is an assertion, so a stage that fails prints a diagnostic
to **stderr**, shows the output of the last stage that worked, and leaves the exit code alone — a
decode failure is a display concern, not a command failure. `auto` never reports an error, because
each of its stages was a guess. An `--encode` failure is the opposite: fatal, because storing bytes
the user did not ask for is worse than refusing.

### The REPL

Run `redirepl` with no command to get an interactive prompt:

- **Completion** of command names, container subcommands (`CLIENT ` → `LIST`, `GETNAME`, …) and
  keyword arguments (`SET k v ` → `NX`, `EX`, `KEEPTTL`, …), with a documentation pane showing
  syntax, summary, version and complexity. Driven by the connected server's `COMMAND DOCS`, so
  module and Valkey-specific commands complete without a redirepl release.
- **Hints**: the space after a command opens a pane showing its full syntax, with the argument
  under the caret highlighted and described. It stays up for the rest of the line, which is where
  the completion list leaves off — that closes as soon as an argument is started. Escape dismisses
  it; `:set hints off` keeps it closed for the session.
- **Highlighting**: known commands green, unknown red, quoted strings yellow, numbers cyan,
  recognised keywords magenta.
- **Keys**: Enter commits the highlighted completion when the list is open (Tab does too), and
  submits the line otherwise — so a command typed out in full takes a second Enter. Ctrl+Space
  opens the list on demand. Up and Down belong to whichever pane is open, so recalling history
  from a half-typed line takes an Escape first.
- **Multi-line editing**: an unbalanced quote makes Enter insert a newline instead of submitting,
  so a long value can span lines. Shift+Enter always inserts a newline.
- **Client-side commands**: `HELP <command>`, `HELP @<group>`, `CONNECT`, `CLEAR`, `QUIT`/`EXIT`,
  and a `5 INCR x` repeat prefix.
- **F1** opens the current command's documentation (redis.io, or valkey.io when connected to Valkey).
- **Ctrl+D** on an empty line exits; **Ctrl+C** clears the line, or abandons a running command.
- History persists to `REDIREPL_HISTFILE` (default `~/.redirepl_history`).

`SUBSCRIBE`, `PSUBSCRIBE`, `SSUBSCRIBE` and `MONITOR` leave the prompt for a plain streaming
read-loop — PrettyPrompt owns the screen while it is reading a line, so nothing else may write
there. Messages print as they arrive; **Ctrl+C** returns to the prompt. Because a Ctrl+C can land
in the middle of a frame and a half-read reply cannot be resumed, the connection is dropped and
re-established on the next command, which also unsubscribes. Blocking commands (`BLPOP`,
`XREAD BLOCK`, `WAIT`, …) need no special handling: they send one reply, so they simply wait, and
Ctrl+C abandons them the same way.

Push frames that arrive while the prompt is idle — client-side-caching invalidations, or messages
for a channel subscribed to earlier — are printed just before the next prompt is drawn, rather than
surfacing later in front of an unrelated command's reply.

Not yet implemented from the REPL design: key-position completion via a bounded `SCAN`
(`:set complete-keys on`).

### Scripts on stdin

With no command and a redirected stdin, redirepl reads commands one per line — the same session
the prompt drives, so quoting, the repeat prefix, `HELP`/`QUIT` and the codec suffixes all behave
identically:

```bash
printf 'SET k v\nGET k | json\n' | redirepl
redirepl --csv < commands.txt
```

Output defaults to raw, since stdout is not a terminal. Following redis-cli, an error does not stop
the script or change the exit code, even with `-e`: that flag governs the one-shot path, where a
single command's outcome *is* the program's outcome. Input is decoded as UTF-8, so arbitrary bytes
need the `\xHH` escapes the tokenizer already understands — the same constraint the prompt has.

### TLS

```bash
redirepl --tls --cacert ca.pem -h redis.internal
redirepl -u rediss://redis.internal:6380/2
redirepl --cacert ca.pem --sni redis.internal -h 10.0.0.7   # connect by address, validate by name
redirepl --tls --cert client.pem --key client.key           # mutual TLS
```

Any TLS flag implies `--tls`, since handing a certificate to a plaintext connection can only be a
mistake — and a silent one. `--cacert`/`--cacertdir` replace the machine trust store rather than
adding to it, so a private CA works without installing anything; they answer "who signed this", not
"who is this", so a name mismatch still fails unless `--sni` names the right host or `--insecure`
turns validation off entirely. Certificate paths are checked before the connection is attempted.

`--tls-ciphers` and `--tls-ciphersuites` are accepted everywhere but only take effect on Linux and
macOS: .NET's `CipherSuitesPolicy` is not supported on Windows, where redirepl warns and continues
rather than failing a command line that works elsewhere.

### Clusters

```bash
redirepl -c -h node1 GET user:1        # follows MOVED/ASK to whichever node owns the slot
```

`-c` follows redirects and stays on the node that answered, sending `ASKING` first when the
redirect was an `ASK`. The notice — `-> Redirected to slot [1234] located at host:port` — is
printed only at the prompt, so a script's stdout stays payload-only; the prompt also moves to the
new node.

Unlike redis-cli, redirepl gives up after 16 hops rather than following redirects forever: two nodes
that disagree about a slot would otherwise ping-pong the client indefinitely, and a hang is a worse
way to learn that than an error. Cluster *management* (`--cluster create/reshard/…`) remains out of
scope.

### Finding big keys

```bash
redirepl --bigkeys                    # biggest key of each type, plus per-type totals
redirepl --memkeys                    # the same, measured with MEMORY USAGE
redirepl --memkeys-samples 5          # implies --memkeys
```

Both scan the whole keyspace with `SCAN` and report the largest key per type. The scan is
pipelined — a full batch of `TYPE`s is written before any reply is read, then a full batch of size
commands — so it stays usable on a large keyspace.

One deliberate deviation: redis-cli prints the summary blocks in the iteration order of an internal
hash table, which is not stable — the same server with the same keys gives `lists, hashs, streams,
strings, sets, zsets` in one run and `sets, hashs, lists, streams, strings, zsets` in another.
redirepl uses a fixed order, so successive runs can be diffed against each other. Every line is
otherwise byte-identical, enforced by comparing both binaries' output as line sets.

### Measuring latency

```bash
redirepl --latency                              # updates one line in place on a terminal
redirepl --latency --csv -i 0.5                 # samples for 0.5 s, prints one line, exits
redirepl --latency-history -i 5                 # one summary line per 5-second window
redirepl --latency-percentiles 50,99,99.99
redirepl --latency-dist                         # coloured distribution chart (--mono for greyscale)
```

Latency is the round-trip time of `PING`, sampled every 10 ms and reported in milliseconds to
three decimals. The surprising-but-faithful bit is that plain `--latency` with a **redirected**
stdout samples for one interval, prints a single line and exits, so it is usable in a script rather
than something you have to kill; `--latency-history` keeps going either way.

Percentiles come from a fixed two-tier histogram (1 µs buckets to 100 ms, 1 ms beyond), so memory
is constant however long it runs. Labels read back exactly as typed — `--latency-percentiles 99.90`
reports `p99.90`, not `p99.9`.

### Watching a server

```bash
redirepl --stat            # a line per second
redirepl --stat -i 0.2
```

```
------- data ------ --------------------- load -------------------- - child -
keys       mem      clients blocked requests            connections
31         1.66M    1       0       22600 (+0)          4429
```

redis-cli's layout, down to the column widths, so the output stays greppable by anything that
already parses it.

### Listing keys

```bash
redirepl --scan                                  # every key, one per line
redirepl --scan --pattern 'user:*' --count 500
redirepl --scan --quoted-pattern '"key:\x00*"'   # a pattern containing bytes no shell can pass
```

`--scan` walks the keyspace with `SCAN`, never `KEYS`. Keys print bare, or `sdscatrepr`-quoted
under `--no-raw`; `--json` and `--csv` do not apply, matching redis-cli.

### Implemented flags

`-h` `-p` `-s` `-n` `-a` `--user` `--pass` `--askpass` `--no-auth-warning` `-u` `--name`
`-x` `-X` `-r` `-i` `--raw` `--no-raw` `--json` `--quoted-json` `--csv` `-d` `-D` `-e` `-t`
`--show-pushes` `-o` `--decode` `--encode` `--scan` `--pattern` `--quoted-pattern` `--count`
`--stat` `--latency` `--latency-history` `--latency-dist` `--latency-percentiles` `--mono`
`--bigkeys` `--memkeys` `--memkeys-samples` `-c`
`--tls` `--sni` `--cacert` `--cacertdir` `--insecure` `--cert` `--key` `--tls-ciphers`
`--tls-ciphersuites` `-3` `--help` `--version`

`REDIREPL_AUTH` and `REDISCLI_AUTH` are honoured for the password.

## Build and test

```bash
dotnet build
dotnet test          # needs Docker
```

Integration tests run against a real server, started for them: [Testcontainers][] brings up a
`redis:8.10.0` container once per test run and the suite talks to its mapped port. Nothing needs to
be installed or configured locally beyond Docker, and no server of yours is ever touched. When
Docker is unusable the server-dependent tests skip with the reason instead of failing.

The container is started with `--enable-debug-command yes`, so `DebugProtocolTests` can round-trip
every RESP3 type through the server's own canonical encoder — a stronger check than hand-written
wire bytes. (`DEBUG` includes `SEGFAULT`, `PANIC` and `SLEEP`, so enabling it is only reasonable
because the server is a throwaway; `local` would not work anyway, since a port-mapped client
reaches the server from the Docker gateway address rather than 127.0.0.1.)

Each test class uses a unique `t:{guid}:` key prefix in db 15 and deletes only its own keys — never
`FLUSHALL`. `--bigkeys` and `--memkeys` report on a *whole* database, so they cannot share one with
the prefix-isolated tests; they own db 14 and flush it before seeding.

If `redis-cli` is on `PATH`, the parity suite additionally runs every reply shape through both
binaries and diffs the exact stdout bytes and exit codes. It is the one thing the container cannot
supply: the comparisons pipe stdin and assert raw output bytes, neither of which survives a
`docker exec`.

[Testcontainers]: https://dotnet.testcontainers.org/

## Differences from redis-cli

These are deliberate. Everything else in the human and raw output formats is byte-for-byte
identical to redis-cli 8.10.0, enforced by the parity tests.

**RESP3 only.** redirepl sends `HELLO 3` and fails with a clear message if the server cannot speak
it; there is no RESP2 fallback and no `-2`/`-3` protocol switch (`-3` is accepted as a no-op).
Requires Redis 6.0+ or Valkey. Use `redis-cli` for older servers.

**Three frame types redis-cli cannot render.** Its bundled hiredis aborts the connection with a
protocol error on big numbers (`(`), blob errors (`!`) and attributes (`|`). redirepl renders them:

| Frame | redis-cli 8.10.0 | redirepl |
|---|---|---|
| `(3492890328...` | `Unknown reply type: 13` | `(big number) 3492890328...` |
| `!21\r\nSYNTAX invalid syntax` | `Protocol error, got "!" as reply type byte` | `(error) SYNTAX invalid syntax` |
| `\|1\r\n...` | `Protocol error, got "\|" as reply type byte` | dimmed `(attribute) …` block before the reply |

**Pushes are marked.** RESP3 push frames are rendered with a `(push) ` prefix and their
continuation lines are indented to stay aligned under it. redis-cli prints them as bare arrays,
which makes an invalidation message indistinguishable from a command's own reply. Pushes default
to shown on a terminal and hidden when output is redirected or `-o` is used, so they can never
corrupt a payload.

**`-o <file>`** is a redirepl extension: stream the reply payload to a file, binary-safe regardless
of tty. It implies `--raw -D ""`, so the file holds exactly the value bytes.

**Auth failures are fatal.** `AUTH` is folded into the `HELLO 3` handshake, so bad credentials fail
the connection. redis-cli sends `AUTH` separately, prints `AUTH failed: …` and carries on with an
unauthenticated connection.

### `--json` always emits one valid JSON document

Every reply shape redis-cli renders as JSON, redirepl renders identically — checked byte for byte
by the parity suite. The differences are the four shapes where redis-cli's output is not JSON at
all:

| Reply | redis-cli 8.10.0 | redirepl |
|---|---|---|
| `-ERR bad` | `error:"ERR bad"` | `{"error":"ERR bad"}` |
| `,inf` / `,nan` | `inf` / `nan` | `"inf"` / `"nan"` |
| `(3492890328...` | `Unknown reply type: 13` | `"3492890328..."` |
| `\|1\r\n…` (attribute) | protocol error, connection aborted | skipped as the metadata it is |

`--quoted-json` is affected too: given the value `a"b`, redis-cli emits `"a\\"b"`, escaping the
backslash that `sdscatrepr` put in front of the quote but not the quote itself, so the string ends
early and the document does not parse. redirepl escapes both, and the result decodes back to the
`sdscatrepr` text — which is the guarantee the format exists to provide.

Combining `--json`, `--quoted-json`, `--csv`, `--raw` or `--no-raw` is a usage error rather than
"last flag wins": they select mutually exclusive formats. `--json --quoted-json` is the exception,
since `--quoted-json` is defined as "same as `--json`, but…".

Attributes are dropped from `--raw` output for the same reason they are dropped from JSON and CSV:
raw is the binary-safe payload channel, and `redirepl -o file GET k` must produce exactly the
value's bytes. They are still rendered in the human format.

### JSON formatting is bounded, not spilled

DESIGN.md §9.1 anticipated the JSON formatter reading through a spill-to-temp-file buffer above
64 MB. It instead formats atomically into memory and declines above that size, falling back to raw
with a diagnostic. Spilling buys nothing once the fallback is required: showing the previous
stage's bytes means the outcome has to be known *before* anything reaches stdout, so a streaming
formatter would already have emitted a partial document. Pretty-printing 64 MB of JSON to a
terminal is not a real use case; decoding a value that large still streams, it just is not
re-indented.

### Known gap

A map value that is itself a *single-pair map whose own value spans several lines* is rendered on
the `=> ` line where redis-cli would move it to its own line. redirepl decides this from the reply's
declared element counts as it streams; redis-cli buffers the entire formatted reply and re-measures
it, which is incompatible with streaming a 500 MB value. Every other map-value layout — including
nested single-element arrays, sets, and multi-pair maps — matches exactly and is covered by tests.

## Performance

Measured on the reference setup (Redis 8.10.0 over loopback):

| Operation | Result |
|---|---|
| `SET` a 500 MB value via `-x` | 2.3 s |
| `GET` a 500 MB value to a file with `-o` | 0.8 s (~625 MB/s) |
| Peak working set for that `GET` | 33 MB, of which ~25 MB is the .NET runtime baseline |
| Managed allocations to read a 100 MB value | 625 KB |

Values above 1 MiB are never materialised: the parser hands the renderer a bounded `PipeReader`
sliced out of the connection's input pipe, so memory stays proportional to a pipe segment rather
than to the value.
