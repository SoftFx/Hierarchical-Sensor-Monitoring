# Journal and Rollback

The journal records every configuration change, whether it was made in the web UI, through the
management API or by an AI agent over MCP: who, when, what, the old and the new value. Changes to
alert rules can be rolled back from it.

## Read the journal

- **Web UI:** **Configuration → Journal** shows all changes, with filters by author, time, kind and
  product. Each sensor, node and product page has its own **Journal** tab.
- **Management API:** `GET /api/v1/journal`, filters `author`, `fromUtc`, `toUtc`, `kind`,
  `productId`, `entityId`; `limit` (at most 200) and `offset`. One record with the before and after
  of its whole change: `GET /api/v1/journal/{recordId}`.
- **MCP:** `list_journal_records`, `get_journal_record`.

A record names the author (`User (<name>)`, or `System` for the server itself), the time, the kind,
the path, the property, the old and the new value, and whether it can be rolled back.

## What is recorded, and what can be undone

| Kind | Records | Can be rolled back |
|---|---|---|
| `sensorDataPolicies` | Value rules of a sensor | yes |
| `sensorTtlPolicies` | Silence rules of a sensor | yes |
| `productTtlPolicies` | Silence rules of a product or node | yes |
| `alertTemplate` | Alert templates | yes |
| `alertSchedule` | Alert schedules | yes |
| `nodeSettings` | Settings of products, nodes and sensors | no |
| `treeCrud` | Products, folders and sensors created, deleted or moved | no |
| `folder` | Folder changes | no |
| `chat` | Chats created, changed or deleted | no |
| `serverSettings` | Telegram bot settings | no |

Secrets never reach the journal: a changed webhook, bot token or dump password is recorded as
"changed", without the value.

## Roll back a change

Rolling back needs an administrator: in the web UI, or a token whose owner is an administrator.

One request, one form save or one MCP call is one change. Rolling back a record undoes the whole
change it belongs to, for example every rule a template put on its sensors.

1. Preview it first:

   ```bash
   curl -s -X POST -H @hsm-auth.header "https://<HSM_DOMAIN>/api/v1/journal/<RECORD_ID>/rollback?dryRun=true"
   ```

   You should see: `"status": "completed"` and each entry as `wouldRestore`, or a conflict.
2. Roll back: the same request without `dryRun`. MCP: `rollback_journal_record`. In the web UI: the
   record's **Rollback**, which shows the preview before it acts.

You should see: each entry as `restored`. The rollback is itself a journal record: rolling that one
back re-applies the change.

## Conflicts

When the configuration changed again after the record, the rollback stops and lists what differs,
so a later change is not overwritten by accident. `force=true` rolls back anyway.

## What a rollback does not do

It restores configuration only. Messages already sent, alerts already fired and sensor history stay
as they are. Deleted sensors and products cannot be restored.

## See also

- [Management API Guide](Management-API-Guide)
- [Agent Recipes](Agent-Recipes)
