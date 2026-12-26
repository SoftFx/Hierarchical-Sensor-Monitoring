# Agent Recipes

Things to ask an AI agent connected to HSM, and what it does for each. The agent needs an API token:
see [Connect an MCP Client](Connect-an-MCP-Client). It works the same over the management API when
MCP is not available.

The agent can do what the token's owner can. Tell it what it may change, and ask it to preview
deletions and moves first.

## Find out what happened

> What happened to `demo-shop` last night? Look at the sensors in error and their history between
> 22:00 and 06:00 UTC.

1. `list_products`, then `find_sensors` with the product to see the sensors and their status.
2. `get_sensor` for the current value of each sensor in error.
3. `get_sensor_history` with `from` and `to` for the timeline. Points with `OffTime` mark when a
   sensor was silent.
4. `list_journal_records` for configuration changes in the same hours.

## Set up monitoring for a new machine

> Create a product `web-03`, give it an access key for the agent, and get me a Windows installer
> link.

1. `create_product`.
2. `create_access_key` with a display name; without permissions it gets what an agent needs.
3. `get_agent_installer` with `os` = `windows` (or `linux`): a link that works once, for about 10
   minutes, with the file's `sha256`.
4. A person runs the installer on the machine, see [Windows Agent](Windows-Agent) or
   [Linux Probe](Linux-Probe). The agent then checks with `list_access_keys` that the key was used,
   and with `find_sensors` that the machine's sensors arrived.

## Add alerts to a product

> Alert `ops-team` when any `cpu` sensor of `demo-shop` stays above 90 for 10 minutes, and when any
> sensor of `demo-shop/services` is silent for 5 minutes.

1. `list_folders` and `list_chats` for the folder and chat ids.
2. `create_alert_template` for the CPU rule, path `demo-shop/*/cpu`, see
   [Alert Templates](Alert-Templates).
3. For the silence rules: one template with a silence rule, or `create_sensor_ttl_policy` on each
   sensor found with `find_sensors`.
4. `send_chat_test_message` to check that the chat receives messages.

## Quiet a noisy sensor

> `demo-shop/api/errors` is noisy while we deploy. Mute it until 14:00 UTC.

`mute_sensor` with `until`; `unmute_sensor` when done. See [Mute](Mute).

## Clean up the tree

> Move `demo-shop/web-01/cpu` to `demo-shop/servers/web-01/cpu`. Show me the preview first.

1. `move_sensors` with `dryRun` true: the agent shows what moves, which nodes are created and which
   template rules change.
2. After you agree, the same call without `dryRun`. The old path becomes an alias, so the source keeps
   sending to it.

Deleting works the same way with `delete_sensor`; deleted history cannot be restored.

## Undo a change

> Yesterday someone changed the alerts of `demo-shop/orders/queue_length`. Show me what changed and
> undo it.

1. `list_journal_records` with the sensor's id or the product, then `get_journal_record` for the
   before and after.
2. `rollback_journal_record` with `dryRun` true, then without. It needs an administrator's token. See
   [Journal and Rollback](Journal-and-Rollback).

## See also

- [MCP Tools](Reference-MCP-Tools)
- [Management API Guide](Management-API-Guide)
