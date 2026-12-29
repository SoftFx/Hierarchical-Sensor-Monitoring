# MCP tools reference

HSM's MCP server at `https://<HSM_DOMAIN>/mcp` offers 50 tools. They act with the rights of the API token's owner; a read-only token cannot connect. How to connect a client: [Connect an MCP Client](Connect-an-MCP-Client). Each tool has a management API twin: [Management API](Reference-Management-API).

The list your client receives from the server is authoritative; it may be newer than this page.

## Contents

- [Sensor tree and data](#sensor-tree-and-data): `find_sensors`, `get_large_file`, `get_node`, `get_sensor`, `get_sensor_history`, `list_products`
- [Folders](#folders): `get_folder`, `list_folders`
- [Products, access keys and installers](#products-access-keys-and-installers): `create_access_key`, `create_product`, `delete_access_key`, `get_agent_installer`, `list_access_keys`, `update_access_key`
- [Alerts on a sensor](#alerts-on-a-sensor): `create_sensor_policy`, `create_sensor_ttl_policy`, `delete_sensor_policy`, `delete_sensor_ttl_policy`, `list_sensor_policies`, `list_sensor_ttl_policies`, `update_sensor_policy`, `update_sensor_ttl_policy`
- [Alert templates](#alert-templates): `create_alert_template`, `delete_alert_template`, `get_alert_template`, `list_alert_templates`, `update_alert_template`
- [Alert schedules](#alert-schedules): `create_alert_schedule`, `delete_alert_schedule`, `get_alert_schedule`, `list_alert_schedules`, `update_alert_schedule`
- [Mute](#mute): `mute_sensor`, `unmute_sensor`
- [Chats and the Telegram bot](#chats-and-the-telegram-bot): `create_chat`, `create_chat_telegram_invitation`, `delete_chat`, `get_chat`, `get_chat_setup_guide`, `get_telegram_bot`, `list_chats`, `send_chat_test_message`, `update_chat`, `update_telegram_bot`
- [Tree upkeep](#tree-upkeep): `delete_sensor`, `move_sensors`, `remove_sensor_alias`
- [Journal](#journal): `get_journal_record`, `list_journal_records`, `rollback_journal_record`

## Sensor tree and data

### `find_sensors`

*Reads only.* Searches sensors visible to the token's owner — the workhorse for 'analyze network problems in product X': pass search='network' (or a regex) and productId to scope to one product's subtree. Returns compact summaries ordered by path; get_sensor on an id embeds the current value. The search text matches name, description and path (OR). Prefer narrowing (search/type/productId); `page` walks the result set when the matches cannot be partitioned (uniform names) — get_node's own sensors list caps at 200 without paging.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `search` | string |  | Optional search text (see searchMode). |
| `searchMode` | string |  | How the search text matches: 'contains' (default, case-insensitive substring) or 'regex' (.NET regular expression, case-insensitive, time-bounded). |
| `productId` | uuid |  | Optional node id (root product or folder) whose whole subtree is searched. |
| `type` | string |  | Optional sensor type name, e.g. 'Double' or 'IntegerBar'. |
| `limit` | integer |  | Maximum sensors to return (1..200, default 20); the result echoes the effective limit, the served page and totalPages alongside totalFound. |
| `page` | integer |  | 1-based page when totalFound exceeds the limit — the last resort when matches cannot be narrowed further; clamped to the last page. |

### `get_large_file`

*Reads only.* Describes a large file value of a sensor (a dump or another big file the collector uploaded): name, extension, original size, source time, secure, state ('verified' = kept, not downloadable yet; 'packed' = downloadable), buildState and notReadyReason, and once packed its archive: id, size, sha256 (hex), passwordVersion, passwordSetUtc and downloadUrl. The file's bytes never go through MCP: GET downloadUrl with the same 'Authorization: Bearer' token (byte ranges and resume with If-Range are supported; the answer's Repr-Digest is the archive's SHA-256). With secure=true the archive is a zip encrypted with AES-256 under the product's dump password, which no API or tool returns: ask the operator for the password of the version the download reports (X-Hsm-Password-Version); a new password re-encrypts the archive under a new id, so an old downloadUrl answers 404: call this tool again. With secure=false the archive is the same zip without encryption: it opens without a password, passwordVersion and passwordSetUtc are absent and the download carries no X-Hsm-Password-Version. Unknown files, files of another sensor and files the token's owner may not see answer the same error.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `sensorId` | uuid | yes | Sensor id the file value belongs to. |
| `fileId` | uuid | yes | Large file id (from the sensor's file value). |

### `get_node`

*Reads only.* Gets one tree node (a root product or a nested folder) by id: metadata plus its DIRECT children. The folders list is paginated (foldersPage, page size 200) so folder ids beyond the first page stay reachable; the sensors list is capped at 200 with totalSensors — use find_sensors with productId for the full list. Unknown and invisible ids answer the same error.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `nodeId` | uuid | yes | Node id (a root product or a nested folder). |
| `foldersPage` | integer |  | 1-based page of the folders list; clamped into [1, totalPages]. |

### `get_sensor`

*Reads only.* Gets one sensor by id: metadata plus its current value (lastValue) — the only tool that embeds the value. Unknown and invisible ids answer the same error.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `sensorId` | uuid | yes | Sensor id (from find_sensors or a node listing). |

### `get_sensor_history`

*Reads only.* Reads the sensor's history: the NEWEST maxPoints values inside [from, to], oldest first, no aggregation. When the window holds more values than requested, truncated is set — narrow the window for full resolution. A File sensor whose history another request is reading answers readUnavailable=true with no points: retry shortly. Use after find_sensors/get_sensor to analyze a value timeline.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `sensorId` | uuid | yes | Sensor id. |
| `from` | date-time |  | Window start, UTC ISO 8601; default: to − 24 hours. |
| `to` | date-time |  | Window end, UTC ISO 8601; default: now. |
| `maxPoints` | integer |  | Point limit, 1..2000 (default 200 — the result feeds the model's context; 100 for File sensors). The REST twin allows up to 10000; the MCP ceiling is tighter by design. |

### `list_products`

*Reads only.* Lists the root products visible to the token's owner — the discovery entry point of the sensor tree. Nested folders are not listed here; use get_node or find_sensors. Products have no narrowing dimension, so `page` walks beyond the limit.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `limit` | integer |  | Maximum products to return (1..200, default 20); the result echoes the effective limit, the served page and totalPages alongside totalFound. |
| `page` | integer |  | 1-based page when totalFound exceeds the limit; clamped to the last page. |

## Folders

### `get_folder`

*Reads only.* Gets one access-grouping folder by id — the products the caller can see; bound chats, default-chats routing and retention defaults answer only an admin or the folder's manager (null otherwise). Unknown and invisible ids answer the same error.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `folderId` | uuid | yes | Folder id. |

### `list_folders`

*Reads only.* Lists access-grouping folders visible to the token's owner, ordered by name — the valid folderId values for alert templates (NOT the tree's nested products; get_node serves those). Each folder carries the products the caller can see (a folder role never grants product sight); bound chats, default-chats routing and retention defaults are null unless the owner is an admin or the folder's manager. Folders have no narrowing dimension, so `page` walks beyond the limit.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `limit` | integer |  | Maximum folders to return (1..200, default 20); the result echoes the effective limit, the served page and totalPages alongside totalFound. |
| `page` | integer |  | 1-based page when totalFound exceeds the limit; clamped to the last page. |

## Products, access keys and installers

### `create_access_key`

*Changes data.* Issues an access key on a product — the credential hand-over step of installing an HSM agent (the response's key id IS the credential). The write needs the token owner's ProductManager role. Permissions default to the agent profile ('canSendSensorData', 'canAddNodes', 'canAddSensors') when omitted; at least one when given. The display name: 1..100 chars, no control/bidi characters, unique among the product's keys. The response echoes the created key.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `productId` | uuid | yes | Product id to issue the key on (any visible node works — the key attaches to that node). |
| `displayName` | string | yes | The new key's display name: 1..100 characters, unique among the product's keys. |
| `permissions` | array of string |  | The key's permission names ('canSendSensorData', 'canAddNodes', 'canAddSensors', 'canReadSensorData'); at least one. Omitted = the agent profile (send data, add nodes, add sensors). |

### `create_product`

*Changes data.* Creates a root product — the container an HSM agent's access key belongs to; the first step of installing an agent. Any read-write token may create one; the token's owner becomes the product's author and gets the ProductManager role on it (the product is immediately visible and manageable by the creator), and the product is created with a default full-permission access key. The name must be 1..100 characters of '0-9 a-z A-Z space .,_-=#:;%&*()', unique among root products (the response echoes the created product).

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `name` | string | yes | Product name: 1..100 characters of '0-9a-zA-Z .,_-=#:;%&*()', unique among root products. Surrounding whitespace is trimmed. |

### `delete_access_key`

*Changes data.* Removes one key of a product — the credential stops being accepted on its next presentation. The write needs the token owner's ProductManager role.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `productId` | uuid | yes | Product id the key belongs to. |
| `keyId` | uuid | yes | Key id (from list_access_keys). |

### `get_agent_installer`

*Changes data.* Issues a ONE-TIME short-lived (~10 min) download link for a product's HSM agent installer bundle ('windows' zip with the signed exe, or 'linux' tar.gz with the .deb probe). The bundle embeds the product's existing send-data access key in its generated config — it never creates one (a product without a usable key answers a field-keyed error; create_access_key fixes it). A key with canSendLogs is embedded for administrators only; for a manager another key is taken. The returned url works WITHOUT an Authorization header (the token inside it is the single-use credential): fetch it on the target machine, verify the bytes against sha256, unpack, run the install script. Requires the token owner's ProductManager role and a READ-WRITE token (/mcp is POST-only; read-only tokens cannot reach any tool).

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `productId` | uuid | yes | Product id the bundle is for (any visible node works — sight is resolved at the node's root product). |
| `os` | string | yes | The target machine's OS: 'windows' or 'linux'. |

### `list_access_keys`

*Reads only.* Lists one product's access keys (the credentials HSM agents send in the 'Key' header), ordered by display name then id. The key id IS the credential itself — exposed deliberately (web parity). Keys with canSendLogs are listed for administrators only. Server-wide master keys never appear. An item's lastUseTime/lastIp answer 'has the installed agent connected'. Unknown/invisible product ids answer a tool error (indistinguishable).

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `productId` | uuid | yes | Product id whose keys to list (any visible node works — sight is resolved at the node's root product). |
| `limit` | integer |  | Maximum keys to return (1..200, default 20); the result echoes the effective limit, the served page and totalPages alongside totalFound. |
| `page` | integer |  | 1-based page when totalFound exceeds the limit; clamped to the last page. |

### `update_access_key`

*Changes data, safe to repeat.* Modifies one key of a product: rename, re-permission, block or unblock (the kill-switch for a misbehaving agent — its key is refused, the data keeps flowing elsewhere). Every argument is optional — omit what stays unchanged. Unblocking a key whose expiration has passed lands on 'expired'. The write needs the token owner's ProductManager role. The response echoes the updated key.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `productId` | uuid | yes | Product id the key belongs to. |
| `keyId` | uuid | yes | Key id (from list_access_keys). |
| `displayName` | string |  | Optional new display name (same rules as on create). |
| `permissions` | array of string |  | Optional new permission names (at least one when given). |
| `state` | string |  | Optional new state: 'active' (unblock) or 'blocked'. |

## Alerts on a sensor

### `create_sensor_policy`

*Changes data.* Creates one data policy (alert) on a sensor — conditions, destination chats, notification schedule. The policy id is server-generated; the response's `value` echoes the STORED policy. The write merges into one atomic full-list sensor update: every other policy of the sensor rides through untouched. Fails with 422-class errors (condition-vs-type, chat availability, schedule references) and 409 for template-owned conflicts.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `sensorId` | uuid | yes | Sensor id. |
| `policy` | object | yes | The policy content — conditions, destination, notification, icon/status settings. Use list_chats to discover valid destination chat ids. |
| `dryRun` | boolean |  | Validate and report the affected entities WITHOUT applying anything (the answer carries `preview` instead of `value`). |

### `create_sensor_ttl_policy`

*Changes data.* Creates one TTL (inactivity) policy on a sensor: an explicit interval or inherit:true (the reset-to-parent switch) — never both, never neither.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `sensorId` | uuid | yes | Sensor id. |
| `policy` | object | yes | The TTL policy — `interval` (TimeSpan string) or `inherit: true`. |
| `dryRun` | boolean |  | Validate and report the affected entities WITHOUT applying anything (the answer carries `preview` instead of `value`). |

### `delete_sensor_policy`

*Changes data.* Removes one data policy; every other policy of the sensor rides through untouched.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `sensorId` | uuid | yes | Sensor id. |
| `policyId` | uuid | yes | Policy id. |
| `dryRun` | boolean |  | Validate and report the affected entities WITHOUT applying anything (the answer carries `preview` instead of `value`). |

### `delete_sensor_ttl_policy`

*Changes data.* Removes one TTL (inactivity) policy; every other policy of the sensor rides through untouched.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `sensorId` | uuid | yes | Sensor id. |
| `policyId` | uuid | yes | TTL policy id. |
| `dryRun` | boolean |  | Validate and report the affected entities WITHOUT applying anything (the answer carries `preview` instead of `value`). |

### `list_sensor_policies`

*Reads only.* Lists one sensor's data policies (alerts), ordered by policy id — every policy is listed, template-owned ones included with their template linkage. This is the id source for update_sensor_policy and delete_sensor_policy: policies created earlier (via REST, the Web UI, a template apply or a previous MCP session) are otherwise unreachable.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `sensorId` | uuid | yes | Sensor id. |
| `limit` | integer |  | Maximum policies to return (1..200, default 20); the result echoes the effective limit, the served page and totalPages alongside totalFound. |
| `page` | integer |  | 1-based page when totalFound exceeds the limit; clamped to the last page. |

### `list_sensor_ttl_policies`

*Reads only.* Lists one sensor's TTL (inactivity) policies, ordered by policy id — the id source for update_sensor_ttl_policy and delete_sensor_ttl_policy.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `sensorId` | uuid | yes | Sensor id. |
| `limit` | integer |  | Maximum policies to return (1..200, default 20); the result echoes the effective limit, the served page and totalPages alongside totalFound. |
| `page` | integer |  | 1-based page when totalFound exceeds the limit; clamped to the last page. |

### `update_sensor_policy`

*Changes data, safe to repeat.* Replaces one data policy's content (full replace at item granularity; the id stays). Template-owned policies accept only the isDisabled toggle — anything else fails with a conflict. The response's `value` echoes the stored policy.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `sensorId` | uuid | yes | Sensor id. |
| `policyId` | uuid | yes | Policy id to replace. |
| `policy` | object | yes | The new policy content. |
| `dryRun` | boolean |  | Validate and report the affected entities WITHOUT applying anything (the answer carries `preview` instead of `value`). |

### `update_sensor_ttl_policy`

*Changes data, safe to repeat.* Replaces one TTL policy's content (full replace at item granularity; the id stays).

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `sensorId` | uuid | yes | Sensor id. |
| `policyId` | uuid | yes | TTL policy id to replace. |
| `policy` | object | yes | The new TTL policy content. |
| `dryRun` | boolean |  | Validate and report the affected entities WITHOUT applying anything (the answer carries `preview` instead of `value`). |

## Alert templates

### `create_alert_template`

*Changes data.* Creates an alert template and applies its policies to every matching sensor tree-wide. The template id is server-generated; the response's `value` echoes the STORED template (normalized ids, canonical chat names). Requires the owner's write access at the target folder; use list_folders to discover valid folderId values and list_chats for destination chat ids. The echo carries `warnings` when some matching sensors rejected individual policies at apply time — the save persisted, but each warned alert was not created on its sensor (check the sensor types against the conditions) — or when a path pattern matched NO sensors (a dead pattern; check it against the `paths` matching rules).

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `template` | object | yes | The template — name (globally unique), folderId, sensor type, path patterns, policies and TTL entries. |
| `dryRun` | boolean |  | Validate and report the affected entities WITHOUT applying anything (the answer carries `preview` instead of `value`). |

### `delete_alert_template`

*Changes data.* Deletes an alert template and strips its per-sensor policies tree-wide. Requires the owner's write access at the template's folder.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `templateId` | uuid | yes | Template id. |
| `dryRun` | boolean |  | Validate and report the affected entities WITHOUT applying anything (the answer carries `preview` instead of `value`). |

### `get_alert_template`

*Reads only.* Gets one alert template by id. Unknown and invisible ids answer the same error.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `templateId` | uuid | yes | Template id. |

### `list_alert_templates`

*Reads only.* Lists alert templates visible to the token's owner, ordered by name. A template carries path patterns, policies (conditions) and destinations — enough to understand what alerts exist for which sensors. Templates have no narrowing dimension, so `page` walks beyond the limit.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `limit` | integer |  | Maximum templates to return (1..200, default 20); the result echoes the effective limit, the served page and totalPages alongside totalFound. |
| `page` | integer |  | 1-based page when totalFound exceeds the limit; clamped to the last page. |

### `update_alert_template`

*Changes data, safe to repeat.* Updates an EXISTING alert template; an unknown id answers not-found — nothing is created (the route id is the identity; there is no upsert). Moving it to another folder requires the owner's write access on BOTH folders. Re-applies policies to matching sensors; the response's `value` echoes the stored template, carrying `warnings` when some matching sensors rejected individual policies at apply time (the save persisted; each warned alert was not created on its sensor) or when a path pattern matched NO sensors (a dead pattern; check it against the `paths` matching rules).

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `templateId` | uuid | yes | Template id. |
| `template` | object | yes | The new template content; the body id, when carried, must equal templateId. |
| `dryRun` | boolean |  | Validate and report the affected entities WITHOUT applying anything (the answer carries `preview` instead of `value`). |

## Alert schedules

### `create_alert_schedule`

*Changes data.* Creates an alert schedule (working-time window). The id is server-generated; the response's `value` echoes the stored schedule. Requires an ADMIN owner and a read-write token (the Global boundary is admin-only). Name must be globally unique; the YAML body must satisfy the parser's window rules; the timezone is a validated system timezone id (IANA or Windows).

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `schedule` | object | yes | The schedule — name, timezone, schedule (YAML). |
| `dryRun` | boolean |  | Validate and report the affected entities WITHOUT applying anything (the answer carries `preview` instead of `value`). |

### `delete_alert_schedule`

*Changes data.* Deletes an alert schedule after detaching it from every referencing policy; on an incomplete detach the schedule survives and the error says so (delete again to retry). Requires an ADMIN owner and a read-write token.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `scheduleId` | uuid | yes | Schedule id. |
| `dryRun` | boolean |  | Validate and report the affected entities WITHOUT applying anything (the answer carries `preview` instead of `value`). |

### `get_alert_schedule`

*Reads only.* Gets one alert schedule by id (same caller-wide gate as the list); its sensor list carries only paths the token's owner may see.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `scheduleId` | uuid | yes | Schedule id. |

### `list_alert_schedules`

*Reads only.* Lists alert schedules (working-time windows that gate template policies), ordered by name; each schedule's sensor list carries only paths the token's owner may see. Schedules have no narrowing dimension, so `page` walks beyond the limit.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `limit` | integer |  | Maximum schedules to return (1..200, default 20); the result echoes the effective limit, the served page and totalPages alongside totalFound. |
| `page` | integer |  | 1-based page when totalFound exceeds the limit; clamped to the last page. |

### `update_alert_schedule`

*Changes data, safe to repeat.* Updates an EXISTING alert schedule; an unknown id answers not-found — nothing is created. The response's `value` echoes the stored schedule. Requires an ADMIN owner and a read-write token.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `scheduleId` | uuid | yes | Schedule id. |
| `schedule` | object | yes | The new schedule content — name, timezone, schedule (YAML). |
| `dryRun` | boolean |  | Validate and report the affected entities WITHOUT applying anything (the answer carries `preview` instead of `value`). |

## Mute

### `mute_sensor`

*Changes data, safe to repeat.* Mutes a sensor's alert notifications — the sensor's data keeps flowing, only notifications are suppressed. Omit endOfMuting to mute indefinitely (never auto-unmutes); pass a UTC ISO 8601 instant (in the future) to mute until it — the server auto-unmutes at expiry. The response echoes the resulting sensor (state, endOfMuting). Fails on a Blocked sensor and on an unknown/invisible sensor id.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `sensorId` | uuid | yes | Sensor id. |
| `endOfMuting` | date-time |  | Optional UTC ISO 8601 instant to mute until (must be in the future); omitted or null = mute indefinitely. |

### `unmute_sensor`

*Changes data, safe to repeat.* Lifts a sensor's mute: alert notifications resume and the stored muting period clears. The response echoes the resulting sensor; a sensor that is not muted answers with its unchanged state (idempotent). Fails on a Blocked sensor and on an unknown/invisible sensor id.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `sensorId` | uuid | yes | Sensor id. |

## Chats and the Telegram bot

### `create_chat`

*Changes data.* Creates a notification chat — ADMIN tokens only: a chat created with an attacker-supplied webhook would exfiltrate every alert sent to it. Optionally with a Slack and/or Mattermost webhook and folder bindings; a Telegram binding is added afterwards by a person's /start against an invitation (create_chat_telegram_invitation). Webhook URLs are write-only: the response answers hasSlackWebhook/hasMattermostWebhook, never the URL. The response echoes the created chat, and its `nextSteps` name what the setup does next. The steps inside Slack or Mattermost that produce a webhook URL: get_chat_setup_guide(channel: "slack" or "mattermost").

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `name` | string | yes | Display name: 1..100 characters, unique per server ignoring case, without control or bidirectional-override characters. |
| `description` | string |  | Optional free-form description. |
| `sendMessages` | boolean |  | Whether the chat receives messages; true when omitted. |
| `messagesAggregationTimeSec` | integer |  | Delay in seconds that messages of one sensor are aggregated for before sending: 0 sends every message at once, at most 86400 (a day); 60 when omitted. |
| `slackWebhookUrl` | string |  | Optional Slack incoming-webhook URL (absolute http or https) — write-only, never echoed. |
| `mattermostWebhookUrl` | string |  | Optional Mattermost incoming-webhook URL (absolute http or https) — write-only, never echoed. |
| `folders` | array of uuid |  | Optional ids of the folders to bind the chat to; each must be a folder the token's owner manages. Omitted: a global chat, usable from every folder. |

### `create_chat_telegram_invitation`

*Changes data.* Issues a ONE-SHOT Telegram invitation for a chat, valid 10 minutes: the link for a direct chat or the /start@bot command for a group, plus the steps a PERSON performs inside Telegram — the orchestrator cannot press Start itself. The binding lands when that person completes it; read get_chat's telegramChatId afterwards. Requires the Telegram bot to be running — update_telegram_bot with the bot token starts it; a bot whose token is stored but which is not running needs the web Configuration page's Restart. The steps beforehand: get_chat_setup_guide(channel: "telegram-chat").

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `chatId` | uuid | yes | Chat id. |
| `kind` | string | yes | The invitation kind: "direct" (a link to open and press Start) or "group" (a command to post into the group after adding the bot with admin rights). |

### `delete_chat`

*Changes data.* Removes a notification chat — the same removal the web UI's list runs. Its id is pruned from every folder it was bound to, and through them from the alert policies of those folders' products; it is also taken out of the default chats of every folder that lists it. References elsewhere are left in place (senders skip a chat that no longer exists). The write leaves a journal record. Needs an admin token, or the manager of a folder the chat is bound to. Use dryRun first to learn how many sensors' alerts reference the chat and which folder bindings and default-chat references the deletion would take with it.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `chatId` | uuid | yes | Chat id. |
| `dryRun` | boolean |  | Preview the deletion — how many sensors' alerts reference the chat and which folder bindings and default-chat references it would take with it — WITHOUT removing anything; the answer carries `preview` instead of `value`. |

### `get_chat`

*Reads only.* Gets one notification chat by id (same caller-wide gate as the list). Unknown and invisible ids answer the same error.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `chatId` | uuid | yes | Chat id. |

### `get_chat_setup_guide`

*Reads only.* Answers the chat setup guide of one channel: the steps a PERSON performs inside the messenger, with this server's bot name filled in, and the calls that do HSM's part. The web UI's help modals' own text for Slack, Mattermost and Telegram chats; the server never acts inside the messengers, so relay `steps` to the person or do them with your own tools. "telegram-bot" creates the bot in BotFather, "telegram-chat" binds a direct chat or a group, "slack" and "mattermost" create an incoming webhook. Read it before update_telegram_bot, create_chat, update_chat or create_chat_telegram_invitation.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `channel` | string | yes | The channel the guide answers for: "telegram-bot", "telegram-chat", "slack" or "mattermost". |

### `get_telegram_bot`

*Reads only.* Gets the status of the Telegram bot — the first server-settings tool: the bot's username (invitation links are built from it), whether Telegram delivery is enabled, whether a bot token is stored and whether the bot is running. ADMIN tokens only. The bot token itself is a secret and never returned: `hasBotToken` says whether one is stored. `isRunning: false` with a token stored means the bot is stopped — the web Configuration page's Restart button starts it; here only a token change does. The steps of creating a bot and handing over its token: get_chat_setup_guide(channel: "telegram-bot").

### `list_chats`

*Reads only.* Lists notification chats visible to the token's owner, ordered by name — the valid destination chat ids for alert policies and templates. A chat with an empty `folders` list is global (usable everywhere); a chat bound to folders is usable only from the folders listed (invisible folders are omitted). Webhook URLs are secrets and never exposed, only hasSlackWebhook/hasMattermostWebhook flags; Telegram/author detail fields are null unless the owner is an admin or a manager of a bound folder. Chats have no narrowing dimension, so `page` walks beyond the limit.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `limit` | integer |  | Maximum chats to return (1..200, default 20); the result echoes the effective limit, the served page and totalPages alongside totalFound. |
| `page` | integer |  | 1-based page when totalFound exceeds the limit; clamped to the last page. |

### `send_chat_test_message`

*Changes data.* Sends a test message to one of a chat's channels and answers the delivery outcome: `delivered`, or the error text the channel reported (never a response body) — the proof that a webhook or a Telegram binding works. The channel must be one the chat carries (see get_chat's flags). The answer's `nextSteps` names what to do with the outcome. The steps to make a webhook anew: get_chat_setup_guide(channel: "slack" or "mattermost").

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `chatId` | uuid | yes | Chat id. |
| `channel` | string | yes | The delivery channel to test: "telegram", "slack" or "mattermost". |

### `update_chat`

*Changes data, safe to repeat.* Changes a notification chat — every argument is optional, an omitted one stays unchanged. A webhook or the Telegram binding is removed only by its clear flag; an empty webhook value changes nothing. `folders` is the complete list of bindings among the folders the token's owner manages: a managed binding not listed is removed, a binding to a folder the owner cannot manage stays, a new binding needs a folder the owner manages; omitted: the bindings stay as they are. Only an administrator can make a chat global (leave it with no folders). Needs an admin token, or the manager of a folder the chat is bound to. Webhook URLs are write-only. The response echoes the stored chat, and its `nextSteps` name the test to send. The steps that produce a new webhook URL: get_chat_setup_guide(channel: "slack" or "mattermost").

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `chatId` | uuid | yes | Chat id. |
| `name` | string |  | Optional new display name (the rules of create_chat apply; the chat's own name in another letter case is allowed). |
| `description` | string |  | Optional new description; an empty string clears it. |
| `sendMessages` | boolean |  | Whether the chat receives messages. |
| `messagesAggregationTimeSec` | integer |  | Delay in seconds that messages of one sensor are aggregated for before sending: 0 sends every message at once, at most 86400 (a day). |
| `slackWebhookUrl` | string |  | Optional new Slack incoming-webhook URL (absolute http or https) — write-only, never echoed. |
| `mattermostWebhookUrl` | string |  | Optional new Mattermost incoming-webhook URL (absolute http or https) — write-only, never echoed. |
| `clearSlackWebhook` | boolean |  | Remove the Slack webhook. |
| `clearMattermostWebhook` | boolean |  | Remove the Mattermost webhook. |
| `clearTelegramBinding` | boolean |  | Remove the Telegram binding (a new one is bound only by a person's /start against an invitation). |
| `folders` | array of uuid |  | Optional complete list of the folders to bind the chat to — see the tool description; omitted: unchanged. A folder the chat is already bound to may be listed whatever your role there is. Only an administrator can leave the chat with no folders (a chat without folders is global). |

### `update_telegram_bot`

*Changes data, safe to repeat.* Saves and applies a change of the Telegram bot credential in one call — ADMIN tokens only; every argument optional, an omitted one stays unchanged. A new `botToken` is checked with Telegram BEFORE anything is saved: a rejected token changes nothing and the running bot keeps running. A token change is the only update that restarts the bot (`botName` and `isEnabled` are read live). The token is write-only: never returned, never logged. Read `isRunning` of the answer after a token change: false there means the token was saved but the bot did not start — a stored token that does not start the bot needs the web Configuration page's Restart, for nothing here restarts without a token change. The answer's `nextSteps` name the channel to set up next; the steps of creating the bot and its token are get_chat_setup_guide(channel: "telegram-bot").

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `botName` | string |  | Optional new bot username. Must match the bot Telegram reports for the effective token — the new botToken when supplied, otherwise the stored one — ignoring letter case (surrounding spaces are trimmed). After a botToken change the stored name must match too: a name of another bot is refused unless the right one is passed. An empty value is refused. |
| `botToken` | string |  | Optional new bot token from BotFather — write-only: never returned, never logged. Telegram is asked to accept it BEFORE anything is saved; a rejected token changes nothing. A token change is the only update that restarts the bot. An empty value is refused (omit the field to keep the stored token). |
| `isEnabled` | boolean |  | Whether the bot may send messages (the web page's "Enable messages"). Read live: switching it needs no restart of the bot. |

## Tree upkeep

### `delete_sensor`

*Changes data.* Deletes a sensor IRREVERSIBLY: its cache entry, attached data and TTL policies, mute state, its WHOLE stored history and its undo references are removed (a journal record with the initiator is kept; there is no undo). Success confirms the in-memory removal — the on-disk history wipe is best-effort and server-logged. Use dryRun first to preview everything the deletion would destroy. Fails on an unknown/invisible sensor id and for read-only tokens.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `sensorId` | uuid | yes | Sensor id. |
| `dryRun` | boolean |  | Preview everything the deletion would destroy (the sensor, its policies, its history size — computed by a full on-disk history scan, costly on sensors with millions of values) WITHOUT deleting anything — the answer carries `preview` instead of `value`. |

### `move_sensors`

*Changes data.* Moves sensors to another path, in their product or into another root product. Each sensor keeps its id, its WHOLE history, settings, alerts and journal; its old path becomes an alias (listed by get_sensor) that keeps routing values from not-yet-updated collectors to it. Give `path` to move ONE sensor to a full new path (the last segment renames it), or `node` to move one or more sensors into a node keeping their names; missing nodes are created. Not atomic: every sensor reports its own outcome. With onConflict=`merge`, a sensor moving onto a path held by a sensor of the same type absorbs that sensor's history and the other sensor is removed — IRREVERSIBLE. Use dryRun first: it predicts each outcome, the nodes to create, alert templates detached/applied and inherited settings that change.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `sensorIds` | array of uuid | yes | Ids of the sensors to move, 1..100. With `path`, exactly one. |
| `product` | uuid | yes | Id of the destination ROOT product. |
| `path` | string |  | Full new path of ONE sensor relative to the product, e.g. `demo/system/CPU`. Exactly one of `path` and `node`. |
| `node` | string |  | Destination node path relative to the product, e.g. `demo/system`; sensors keep their names. Empty string = directly under the product. Exactly one of `path` and `node`. |
| `onConflict` | string |  | `fail` (default): a sensor whose destination is taken is not moved. `merge`: it absorbs the sensor there (same type only; IRREVERSIBLE). |
| `dryRun` | boolean |  | Predict the move without applying anything — the answer carries `preview` instead of `value`. |

### `remove_sensor_alias`

*Changes data.* Removes one alias of a moved sensor (an entry of get_sensor's `aliases`): values sent to that old path stop landing in the sensor, and the next one creates a new sensor there. Aliases also expire on their own after the sensor's SelfDestroy interval without arrivals. Fails on an unknown/invisible sensor, an alias the sensor does not have, and for read-only tokens.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `sensorId` | uuid | yes | Sensor id. |
| `product` | uuid | yes | The alias's root product id (`aliases[].productId`). |
| `path` | string | yes | The alias's path relative to that product (`aliases[].path`). |

## Journal

### `get_journal_record`

*Reads only.* One journal record's details: the record plus its undo group's per-entity before/after images (policy lists as JSON rows, template and schedule bodies) for the entries visible to the token's owner. An unknown or invisible record id answers the uniform not-found error. Each entry's fan-out (the per-sensor images of a template write) is a PAGE bounded by default: fanoutOffset/fanoutLimit select it (limit capped at 200), fanoutTotal says how much there is — a template over hundreds of sensors stays readable within the output limit.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `recordId` | string | yes | Journal record id (the `id` field of list_journal_records rows). |
| `fanoutOffset` | integer |  | Skip this many fan-out images per entry (default 0). |
| `fanoutLimit` | integer |  | Fan-out images per entry: default 10, max 200 (a non-positive value means the default). |

### `list_journal_records`

*Reads only.* Lists journal records of configuration changes touching entities visible to the token's owner, newest first. Every write of a single request (one tool call, one HTTP request, one form save) shares one undo group. Filter by author, time range, entity kind (sensorDataPolicies, sensorTtlPolicies, productTtlPolicies, alertTemplate, alertSchedule, nodeSettings, treeCrud, folder, chat, serverSettings, other), root product or entity id. Page with limit/offset; a short or empty page is the end of the stream.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `author` | string |  | Author substring filter (case-insensitive). |
| `fromUtc` | date-time |  | Recorded at or after, UTC ISO 8601 (default now - 30 days). |
| `toUtc` | date-time |  | Recorded at or before, UTC ISO 8601. |
| `kind` | string |  | Entity kind filter: sensorDataPolicies, sensorTtlPolicies, productTtlPolicies, alertTemplate, alertSchedule, nodeSettings, treeCrud, folder, chat, serverSettings or other. |
| `productId` | uuid |  | Only records of this root product id. |
| `entityId` | uuid |  | Only records keyed by this entity id (sensor, product, folder, template, schedule, chat). |
| `limit` | integer |  | Page size, 1..200 (default 50). |
| `offset` | integer |  | Skip count (default 0). |

### `rollback_journal_record`

*Changes data.* Rolls back a journal record's request (its undo group): compensating writes replayed in reverse order through the same write gates — every write of the SAME request is undone together. Requires an ADMIN token owner (Manager tokens are denied). Refuses with a per-entity diff when an entity changed after the write recorded it, unless force is set. dryRun reports conflicts and the restore plan without applying anything. The rollback itself is journaled — its record is the redo handle. Restores configuration only: notifications sent, alerts fired and sensor history are untouched.

| Parameter | Type | Required | Meaning |
|---|---|---|---|
| `recordId` | string | yes | Journal record id to roll back (the `id` field of list_journal_records rows). |
| `force` | boolean |  | Override content conflicts deliberately — the intervening changes are clobbered by the recorded before-images. |
| `dryRun` | boolean |  | Report conflicts and the restore plan WITHOUT applying anything. |

---

This page is generated by `scripts/wiki-reference.py` from the server and its source code. Edit the script or the code, not this page.
