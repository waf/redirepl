# redic

A Redis/Valkey command-line client for .NET 10, in the spirit of `redis-cli`, with first-class
RESP3 support, streaming of huge values, and (from Phase 3) built-in decoding of JSON / gzip /
zstd values.

See [DESIGN.md](DESIGN.md) for the full design and rationale.

## Status

**Phase 1 complete** — protocol core and one-shot mode.

| Phase | Scope | State |
|---|---|---|
| 1 | RESP3 protocol layer, streaming bodies, TTY/raw renderers, one-shot CLI | **done** |
| 2 | Interactive REPL (PrettyPrompt), `COMMAND DOCS` metadata, completions, TLS | not started |
| 3 | Codec pipelines (`--decode`/`--encode`, `\| chain`, `> file`) | not started |
| 4 | SUBSCRIBE/MONITOR modes, `--json`/`--csv`, `--scan`, stdin batch mode | not started |

Running `redic` with no command currently reports that the REPL arrives in Phase 2.

### Implemented flags

`-h` `-p` `-s` `-n` `-a` `--user` `--pass` `--askpass` `--no-auth-warning` `-u` `--name`
`-x` `-X` `-r` `-i` `--raw` `--no-raw` `-d` `-D` `-e` `-t` `--show-pushes` `-o` `-3` `--help` `--version`

`REDIC_AUTH` and `REDISCLI_AUTH` are honoured for the password.

## Build and test

```bash
dotnet build
dotnet test          # needs a Redis/Valkey server on 127.0.0.1:6379
```

Integration tests run against a real server (`REDIC_TEST_HOST`, `REDIC_TEST_PORT`,
`REDIC_TEST_DB`, default `127.0.0.1:6379` db 15). Each test class uses a unique `t:{guid}:` key
prefix and deletes only its own keys — never `FLUSHALL`. When no server is reachable, the
server-dependent tests skip with a message instead of failing.

If `redis-cli` is on `PATH`, the parity suite additionally runs every reply shape through both
binaries and diffs the exact stdout bytes and exit codes.

### Enabling `DEBUG PROTOCOL`

`DebugProtocolTests` round-trips every RESP3 type through the server's own canonical encoder, which
is a stronger check than hand-written wire bytes. `DEBUG` is a protected command, so it needs an
immutable startup config — add this to `redis.conf` and restart:

```
enable-debug-command local
```

`local` permits `DEBUG` only from 127.0.0.1/::1/Unix sockets; don't use `yes` on a shared host,
since `DEBUG` includes `SEGFAULT`, `PANIC` and `SLEEP`. Without it those tests skip with the
instruction; every other test still runs, because the parser suite drives canned wire bytes through
an in-memory pipe (`Redic.Tests/Infrastructure/RespTestHarness.cs`) and covers frames the server
never emits either way.

## Differences from redis-cli

These are deliberate. Everything else in the human and raw output formats is byte-for-byte
identical to redis-cli 8.10.0, enforced by the parity tests.

**RESP3 only.** redic sends `HELLO 3` and fails with a clear message if the server cannot speak
it; there is no RESP2 fallback and no `-2`/`-3` protocol switch (`-3` is accepted as a no-op).
Requires Redis 6.0+ or Valkey. Use `redis-cli` for older servers.

**Three frame types redis-cli cannot render.** Its bundled hiredis aborts the connection with a
protocol error on big numbers (`(`), blob errors (`!`) and attributes (`|`). redic renders them:

| Frame | redis-cli 8.10.0 | redic |
|---|---|---|
| `(3492890328...` | `Unknown reply type: 13` | `(big number) 3492890328...` |
| `!21\r\nSYNTAX invalid syntax` | `Protocol error, got "!" as reply type byte` | `(error) SYNTAX invalid syntax` |
| `\|1\r\n...` | `Protocol error, got "\|" as reply type byte` | dimmed `(attribute) …` block before the reply |

**Pushes are marked.** RESP3 push frames are rendered with a `(push) ` prefix and their
continuation lines are indented to stay aligned under it. redis-cli prints them as bare arrays,
which makes an invalidation message indistinguishable from a command's own reply. Pushes default
to shown on a terminal and hidden when output is redirected or `-o` is used, so they can never
corrupt a payload.

**`-o <file>`** is a redic extension: stream the reply payload to a file, binary-safe regardless of
tty. It implies `--raw -D ""`, so the file holds exactly the value bytes.

**Auth failures are fatal.** `AUTH` is folded into the `HELLO 3` handshake, so bad credentials fail
the connection. redis-cli sends `AUTH` separately, prints `AUTH failed: …` and carries on with an
unauthenticated connection.

### Known gap

A map value that is itself a *single-pair map whose own value spans several lines* is rendered on
the `=> ` line where redis-cli would move it to its own line. redic decides this from the reply's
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
