# Tests: Product logs: the log catalog

> Owner: server | Last reviewed: 2026-12-05 | Canonical: yes
> Scope: the test matrix of `feature.md` in this folder (#2042).

---

| Area | Test class | What it pins |
|---|---|---|
| Builder | `src/tests/HSMServer.Core.Tests/ProductLogs/LogCatalogBuilderTests.cs` | One store per class and tenant with only that tenant's names (a former tenant included); a tenant the store does not write in has none; an existing store at its query address, else its read address, under its own login, with its headers and retention; the bundled store `via: none` through the store's own addresses and `via: gate` at HSM's address with vmui through the read gate's, another store keeping its own; the store off; the class precedence of declared logs; the conventional root, unnamed containers and disabled sources declare nothing; declared and observed merged, another product's lines never counted, unsafe names counted not shown; each store's observed state (read, cut off, impossible, never read); the fields (regex groups, set, rename, convert; dynamic parsers; the store's own name field; the field filter); unreadable rows give a partial answer; an address with a user part never shown; no write address, login, secret, path, mask or rule text; the guide's ids and version |
| Contract | `LogCatalogBuilderTests.TheStandardCatalog_MatchesTheGoldenFile`, `TheReadGate_KeepsTheContract` | The golden answer `tests/contracts/product-logs/log-catalog.json`; the read gate's addresses over the bundled store give exactly the same JSON properties |
| Surface | `src/tests/HSMServer.Core.Tests/Controllers/LogCatalogApiControllerTests.cs` | Over a real database, cache, log model and token evaluator: the controller's attributes; a viewer lists only the visible products in use, ordered by name; an unknown and an invisible product answer the same 404, only the invisible one a security event; a read-only token reads; one product by id when its logs are not in use; an empty page with the guide; paging clamps; the observed logs from the inventory; no secret in any answer; the MCP tool's paging echo and tool error |
| MCP | `src/tests/HSMServer.Core.Tests/Mcp/HsmMcpServerRegistrationTests.cs`, `HsmMcpWireTests.cs` | `get_log_catalog` registered with an object output schema; called over the wire it answers the guide as structured content |
| Swagger | `src/tests/HSMServer.Core.Tests/Swagger/ManagementApiSwaggerTests.cs` | The documented responses 400, 401, 403, 404, 500 |
| Shared pieces | `LogsQlFilterTests.cs`, `LogClassRoutesTests.cs`, `NamedGroupsOfTests.cs` in `src/tests/HSMServer.Core.Tests/ProductLogs/` | The name filter and its quoting; the class precedence; the named groups of a regex |
| Store | `src/tests/HSMServer.Core.Tests/LogStore/` (`VictoriaLogsClientTests`, `LogStoreConfigTests`, `LogStreamInventoryTests`) | The streams request and its Go-quoted fields; `QueryUrl` and `UiUrl`; the inventory |

Not covered: a real VictoriaLogs answering `/select/logsql/streams` (the client is tested against recorded shapes); the hosted service's schedule (only `RefreshOnceAsync`'s failure path is code of its own).
