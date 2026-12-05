# Tests: Product logs: the server model and rules

> Owner: server | Last reviewed: 2026-12-05 | Canonical: yes
> Scope: the test matrix of `feature.md` in this folder (#2037).

---

| Area | Test class | What it pins |
|---|---|---|
| Stored rows | `src/tests/HSMDatabase.LevelDB.Tests/EnvironmentDBTests/ProductLogsRowsTests.cs` | Each row kind reads back as written and is removed; a row that cannot be read, or is not the row of its key, is reported by its key; the rows are not taken for sensors |
| Model | `src/tests/HSMServer.Core.Tests/ProductLogs/ProductLogsServiceTests.cs` | One namespace of product names and log names (add, create and rename refused; a product create and a name claim of one name: exactly one wins); malformed names; a rename keeps the old name, also one made while the model did not run, and renaming back is allowed; a folder move keeps the old tenant; a deleted product's names stay reserved until released, a product without logs frees its name; folder tenant locked by logs in use; a rule that sets a stamped field is refused and the previous rules stay; a stale revision is a conflict; a database refusal changes nothing; a Windows channel in two sources in effect; folder source checks; a type in use cannot be deleted; journal records (`productLogs`) and the product row untouched; store names attached by equality only; the rule set of a product holds the masking of all types and only its own type, and is refused while a row it comes from is unreadable |
| Generator | `src/tests/HSMServer.Core.Tests/ProductLogs/LogVrlGeneratorTests.cs` | Component chain and inputs (`mask`, `mask_failed`, `parse`, `restamp`, `route`); masking first; escaped literals; globs; a line the masking fails on goes on with the marker and never with its text; such a line is not parsed; the class router |
| Generator in Vector | `src/tests/HSMServer.Core.Tests/ProductLogs/LogVrlGeneratorVectorTests.cs` | The generated transforms pass Vector 0.63's own unit tests (`vector test`; needs `HSM_VECTOR_TESTS=1` and a `vector` binary): masking, parsing, the stamped fields kept, class routes, the masking-failed marker (a line inserted at `hsm_logs_mask_failed`); a configuration with no rules at all runs too |
| Management surface | `src/tests/HSMServer.Core.Tests/Controllers/ProductLogsApiControllerTests.cs` | Every controller action is in the authorization table; a non-administrator gets 403 on every action and nothing changes; a read-only administrator token reads everything and gets 403 on every write; admission before the body; string kinds round-trip; item-indexed 422 keys; 409/404 outcomes; folder tenant; 204 delete; host rules carry the masking first; MCP tools render the same service and turn a refusal into a tool error; the hourly listing (no-op unconfigured, attaches equal names, a failure keeps the last listing); the registrations resolve with an unconfigured store |
| Key permission | `src/tests/HSMServer.Core.Tests/Controllers/AccessKeysApiControllerTests.cs` | `canSendLogs` granted and removed by administrators only; a manager's re-permission keeps the key's bit; not in `FullPermissions` |
| MCP registration | `src/tests/HSMServer.Core.Tests/Mcp/HsmMcpServerRegistrationTests.cs` | The 20 product-logs tools are registered and their output schemas are objects |

Not covered: the web access-key form's keep-the-bit path; a real store for the hourly listing (step 1).
