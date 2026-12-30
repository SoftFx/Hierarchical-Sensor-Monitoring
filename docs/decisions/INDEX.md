# Architecture Decision Records

> Owner: shared | Last reviewed: 2026-09-16 | Canonical: yes

Use ADRs for durable decisions that future maintainers will ask about.

## Rules

- File name: `NNN-short-kebab-title.md`.
- Status: `Accepted`, `Superseded by ADR-NNN`, or `Deprecated`.
- Update this index whenever an ADR is added or superseded.
- Keep ADRs about decisions, not implementation changelogs.

## Records

| ADR | Status | Title | Date |
|---|---|---|---|
| 0001 | Accepted | [Remove user-facing node-level alert creation on non-leaf nodes](0001-node-level-alert-removal.md) | 2026-06-22 |
| 0002 | Superseded by ADR-0005 | [The API token operation catalog is append-only; renames and removals require a migration](0002-api-token-operation-catalog-append-only.md) | 2026-09-01 |
| 0003 | Accepted | [HsmApiToken is an isolated, non-default scheme behind a fail-closed /api/v1 area](0003-hsm-api-token-scheme-isolation.md) | 2026-09-01 |
| 0004 | Superseded by ADR-0005 | [No-expiration API tokens are the issuance default](0004-no-expiration-tokens-default.md) | 2026-09-09 |
| 0005 | Accepted | [An API token is an eternal owner mirror with a read-only flag](0005-api-token-owner-mirror.md) | 2026-09-10 |
| 0006 | Superseded by ADR-0028 | [Token usage sensors are keyed by owner login + token EntityId](0006-token-usage-sensors-keyed-by-owner-and-entityid.md) | 2026-09-16 |
| 0007 | Accepted | [Distribute Caddy with DNS challenge modules as a pinned image](0007-bundled-dns-caddy-image.md) | 2026-09-24 |
| 0008 | Superseded by ADR-0015 | [VictoriaLogs for HSM server log storage in the docker-compose deployment](0008-victorialogs-log-storage.md) | 2026-09-28 |
| 0009 | Accepted | [Bar StdDev is sent by the native collector only (exception to rules #9/#10)](0009-bar-stddev-native-only.md) | 2026-10-07 |
| 0010 | Undo journal of change sets, not staged transactions | #1570 — REST/MCP configuration writes journal before/after images; rollback replays compensating writes with content-based conflict detection |
| 0011 | Accepted | [Static NLog file names with size-based rotation bound the Logs/ disk](0011-nlog-static-filenames-bounded-archives.md) | 2026-10-23 |
| 0012 | Superseded by ADR-0015 | [VictoriaLogs read path is the HSM admin session at /logs/](0012-victorialogs-hsm-admin-read-path.md) | 2026-10-20 |
| 0013 | Accepted | [One journal — Change Sets absorbed into the Journal, single write path, admin-only rollback](0013-unified-configuration-journal.md) | 2026-10-27 |
| 0014 | Accepted | [One port — 443 serves everything; the sensor/site port split is retired](0014-single-port-443.md) | 2026-10-29 |
| 0015 | Accepted | [Retire the VictoriaLogs log-storage stack](0015-retire-victorialogs-log-storage.md) | 2026-11-02 |
| 0016 | Accepted | [Expected MCP tool failures are not operator errors](0016-expected-mcp-tool-failures-not-operator-errors.md) | 2026-11-04 |
| 0017 | Accepted | [Collectors hold a persistent session with the server over WebSocket on 443](0017-collector-session-websocket.md) | 2026-11-10 |
| 0018 | Accepted | [A moved sensor keeps its id; its old path becomes an alias](0018-sensor-move-keeps-id.md) | 2026-11-12 |
| 0019 | Accepted | [The collector session is the collectors' default transport](0019-collector-session-default.md) | 2026-11-13 |
| 0020 | Accepted | [Sensor history of closed weeks is sealed into chunks with a codec of our own, on top of LevelDB](0020-sealed-sensor-history.md) | 2026-11-19 |
| 0021 | Accepted | [Table sensors: collectors send simple blocks, the server packs them into batches in LevelDB](0021-table-sensors.md) | 2026-11-24 |
| 0022 | Accepted | [Large file values: pieces on a file connection, files on the server's disk, given out as a zip, a secure file's under the product's dump password](0022-large-file-values.md) | 2026-11-25 |
| 0023 | Accepted | [A value the server already holds is a no-op when it comes again](0023-repeated-values-are-a-no-op.md) | 2026-11-27 |
| 0024 | Accepted | [A LevelDB database refuses writes after a failed write until its write-ahead log is rolled](0024-leveldb-refuses-writes-after-a-failed-write.md) | 2026-11-28 |
| 0025 | Accepted | [The web principal is the stored user object — resolve by shape, never off Identity.Name](0025-web-principal-is-the-stored-user-resolve-by-shape.md) | 2026-12-03 |
| 0026 | Accepted | [Product logs: HSM configures Vector on the hosts, which send straight to VictoriaLogs; a log belongs to a product by name](0026-product-logs-vector-and-victorialogs-set-up-by-hsm.md) | 2026-12-04 |
| 0027 | Accepted | [The column coders and the table batch codec come from the ColPack package](0027-column-codec-from-the-colpack-package.md) | 2026-12-05 |
| 0028 | Accepted | [The token usage tree is keyed by owner login + token name; the name is permanent and unique per owner](0028-token-usage-tree-keyed-by-token-name.md) | 2026-12-30 |
| _template | Template | [ADR template](_TEMPLATE.md) | — |
