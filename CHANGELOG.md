# Changelog

The release workflow reads the section matching the pushed tag out of this file and uses it as the
GitHub release notes, so a `## Release <version>` heading has to exist before `publish-release.ps1`
will tag anything.

## Release 0.1.0

Initial release.

redirepl is a Redis/Valkey command-line client that accepts `redis-cli`'s flags and reproduces its
output byte for byte, verified against `redis-cli` 8.10.0 by a differential test suite.

- **Interactive prompt** with completion for command names, container subcommands and keyword
  arguments, a syntax pane that describes the argument under the caret, and syntax highlighting
  that marks an unknown command before you press Enter. The command table comes from the connected
  server's `COMMAND DOCS`, so module and Valkey commands complete without a redirepl update.
- **Decoding and encoding of values.** `--decode`/`--encode` chain the byte transforms
  `gzip zlib deflate br zstd lz4 base64 hex` and the formatters `json utf8 hex raw`, at the command
  line or per-reply at the prompt. `auto` sniffs the compression format.
- **Bounded memory.** Replies stream through a bounded `PipeReader` rather than being buffered, so
  a `GET` of a 48 MiB value allocates roughly 314 KB.
- **`redis-cli` modes**: one-shot commands, `--scan`, `--stat`, `--latency`/`--latency-history`/
  `--latency-dist`, `--bigkeys`, `--memkeys`, `-c` cluster redirects, `SUBSCRIBE` and `MONITOR`,
  plus `--json`, `--quoted-json`, `--csv`, `--no-raw` and `--raw` output, and TLS.
- **Native binaries** for win-x64, linux-x64, linux-arm64 and osx-arm64, published with
  `PublishAot`. Roughly 9 MB, no runtime to install, and a startup time of about 14 ms.

Deliberate departures from `redis-cli`, each documented in DESIGN.md with its reasoning: there is
no RESP2 mode; `-o <file>` writes the reply to a file; big numbers, blob errors and attributes are
rendered rather than rejected. `--pipe`, `--rdb`, `--replica`, the Lua debugger and cluster
management are not supported.
