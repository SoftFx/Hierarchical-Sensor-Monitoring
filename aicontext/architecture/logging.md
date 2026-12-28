# Logging And Diagnostics

> Owner: shared | Last reviewed: 2026-12-07 | Canonical: yes

## Goals

Logs should help diagnose collector, server, storage, alerting, notification,
and integration issues without leaking sensitive data or flooding production
logs.

## Levels

- `Trace`/`Debug`: verbose diagnostics, queue internals, per-item details.
- `Info`: lifecycle events, startup/shutdown, important successful operations.
- `Warn`: expected refusals, transient failures, degraded but recoverable states,
  a client aborting a request mid-flight. A refusal the sender caused and is
  answered with is logged here, never at `Error`, and rate-limited, since a
  sender that got it wrong repeats it on every cycle: a value of another type
  than its sensor (one line per sensor, then on every 1000th, #1991) and a
  refused registration, the table sensors' (one line per product and path,
  then on every 1000th; bounded at about 1024 pairs counted at a time — a
  pair not refused for 24 hours frees its slot, and the pairs past the cap
  join one shared counter whose every rate-limited line carries the refusal
  and the product that reached it as a sample, #2009).
- `Error`: unexpected failures, lost work, failed delivery, storage exceptions.
  An expected client refusal the caller already receives (e.g. an MCP tool's
  validation/not-found `McpException`, or the SDK argument-binder's
  `ArgumentException` for bad tool arguments) is not an operator error: the
  MCP SDK logs both at ERROR, and `src/server/HSMServer/nlog.config` filters
  exactly those entries (either type, from
  `ModelContextProtocol.Server.McpServer`) out of `HSM-error-log.txt` while
  they still land in `HSM-all-log.txt` (#1613, ADR-0016). The same holds for
  a client dropping the connection before the response finishes (a polling
  MCP client abandoning its `POST /mcp`, surfacing as
  `TaskCanceledException` from the transport):
  `src/server/HSMServer/Middleware/LoggingExceptionMiddleware.cs` logs a
  client abort — an `OperationCanceledException` caught while
  `HttpContext.RequestAborted` is cancelled, a
  `ConnectionAbortedException` (the transport reporting the dead connection
  before the token fires), or an `IOException` of the request-body read
  (the transport's own `ConnectionResetException`, rethrown top-level or
  wrapped; Kestrel's HTTP/2 stream reset, `The client reset the request
  stream.`; or one caught while the token is cancelled; see
  `ClientAbortDetection`) — at WARN; an internal cancellation (token
  intact) and every other exception type — including every other
  `IOException` with the request token intact, e.g. a failing disk — stay at
  ERROR (#1632, #1648, ADR-0016).

## Required Context

Include stable context where useful:

- sensor path, module, environment, or dashboard id;
- operation name;
- retry/backoff count;
- alert/notification target type, with secrets redacted;
- exception type and message for unexpected failures.

## Sensitive Data

Do not log raw:

- access keys, tokens, passwords, private URLs with credentials;
- Telegram/email credentials;
- large payloads, files, or full serialized sensor histories.

Prefer redaction, hashes, counts, and short summaries.

The MCP SDK writes whole JSON-RPC messages (tool arguments and results) at
Trace and Debug. `AddHsmMcpServer` floors every `ModelContextProtocol`
category at Information by wrapping the application's `ILoggerFactory`
(`src/server/HSMServer/Mcp/McpLogFloor.cs`, #2043), so no `Logging:LogLevel`
entry or provider level in configuration can turn that logging back on.

## Anti-Spam

- Avoid unbounded logs inside polling, retry, queue, and per-sensor loops.
- Group repeated identical failures when they can occur at high volume.
- Keep one representative exception and a count/period summary.

## Server Log Files And Retention

The server's own logs are the File targets of `src/server/HSMServer/nlog.config`
(`errorfile`, `allfile`, `aspfile`). Their names and layout are fixed, because
log shippers read `Logs/HSM-all-log.txt` and `Logs/Archives/HSM-all-log*.zip`:
each target writes a static file and rotates it daily and at 100 MB into
`Logs/Archives/`, where NLog 6 names the archive `<name>_yyyy-MM-dd_NN.zip`
(the legacy `{#}` of `archiveFileName` is replaced by that suffix; the content
is plain text). See `aicontext/architecture/docker.md` and ADR-0011 for the
static-name contract.

Two limits bound the archives of each target, and NLog applies both itself
whenever it opens the target's file (the first write after a start and every
rotation), removing only that target's archives:

- the count: `maxArchiveFiles="60"` in `nlog.config`, the cap for a log storm
  together with the 100 MB split;
- the age: `Logs:RetentionDays` (environment `Logs__RetentionDays`), default
  7, `0` = no limit by days. `LogsConfig` (`ServerConfiguration/Sections`)
  binds the settings file's value and the environment's separately: the
  environment wins, and the resave of `appsettings.json` keeps the file's own
  value. A negative value or one that is not a whole number throws at startup,
  like the other settings. `Program` sets it on every File target as NLog's
  `MaxArchiveDays` right after loading `nlog.config`, before the first write,
  and again on every configuration NLog activates later (`autoReload`) —
  `src/server/HSMServer/Logging/LogArchiveRetention.cs`. The start log line
  names the value, its source and the targets.

`Logs__Console=true` (environment only, off by default, on in the shipped compose
files, where "HSM Server template" of product logs reads it) also writes the general
log to the container output, from Info up: one JSON object a line with `time`,
`level`, `logger`, `message`, `exception` and `trace_id`, redacted like the
files. It is for a log shipper that reads containers. The target `console` and
its rule are in `nlog.config`; the files are written either way. Docker keeps
this output, so the container needs a log size limit
(`aicontext/architecture/docker.md`).

NLog ages an archive by the calendar day of its creation time (on Linux,
without a birth time, .NET reports the older of the change and modification
times) and removes it when it is more than `RetentionDays` days old. A target
that is not written for a while (the error log on a quiet server) keeps its
archives until its next write. Files of other names in `Logs/` — the dated
`HSM-*-log-YYYY-MM-DD.txt` files of the pre-ADR-0011 scheme — are never
removed by the server.

Under the delivery principle of ADR-0026, set `Logs:RetentionDays` equal to
the retention of the log store HSM's logs are shipped to; keep 7 when none is
set up. `NlogConfigTests.FileTargetsApplyBothTheAgeAndTheCountLimitToTheirArchives`
drives the real targets in a test folder and shows that NLog applies both
limits to these names; `LogsConfigTests` covers the setting.
