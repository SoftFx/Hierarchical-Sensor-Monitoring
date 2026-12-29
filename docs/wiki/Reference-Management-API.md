# Management API reference

Scripts and AI agents manage HSM through the management API at `https://<HSM_DOMAIN>/api/v1`, with an API token in the header `Authorization: Bearer <API_TOKEN>`. The token acts with the rights of its owner; a read-only token can only read. Every operation here is also an MCP tool: see [MCP Tools](Reference-MCP-Tools).

Request and answer bodies are described in full by the server itself: browse `https://<HSM_DOMAIN>/api/swagger`, or read its JSON document (its path contains the server version and is listed in `/api/swagger/index.js`).

A delete or a move answers a preview instead of changing anything when the request carries `X-HSM-Dry-Run: true`. An object the token's owner may not see answers `404`, the same as one that does not exist.

## Contents

- [Access keys](#access-keys)
- [Agent installer](#agent-installer)
- [Alert schedules](#alert-schedules)
- [Alert templates](#alert-templates)
- [Chats](#chats)
- [Folders](#folders)
- [Journal](#journal)
- [Large files](#large-files)
- [Nodes](#nodes)
- [Product policies](#product-policies)
- [Products](#products)
- [Sensor mute](#sensor-mute)
- [Sensor policies](#sensor-policies)
- [Sensors](#sensors)
- [Telegram bot](#telegram-bot)

## Access keys

### `GET /api/v1/products/{productId}/accessKeys`

The product's access keys, ordered by display name then id, paginated. The key id IS the credential and is returned deliberately (web parity — the web UI shows it to users who can see the product's keys). Keys with canSendLogs are listed for administrators only.

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id (any visible node of the tree works — sight is resolved at the node's root product). |
| `page` | query | 1-based page number; clamped into [1, totalPages]. |
| `pageSize` | query | Page size, 1..200 (default 50). |

Answers: `200`, `400`, `401`, `403`, `404`.

### `POST /api/v1/products/{productId}/accessKeys`

Issue an access key on the product — the credential hand-over step of the agent-installation scenario. The write needs the owner's ProductManager role and a read-write token (the web page's gate). The display name follows the web form's rules; permissions default to the agent profile (send data, add nodes, add sensors — no read-back) when omitted. The 201 echo carries the key's GUID — the credential itself, like the read surface exposes it.

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id (any visible node works — the key attaches to that node). |

Body: `CreateAccessKeyRequestDto`.

Answers: `201`, `400`, `401`, `403`, `404`, `409`.

### `DELETE /api/v1/products/{productId}/accessKeys/{keyId}`

Remove one key of the product — the credential stops being accepted on its next presentation. The write needs the owner's ProductManager role and a read-write token.

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id (any visible node works — sight is resolved at the node's root product). |
| `keyId` | path | Key id. |

Answers: `204`, `401`, `403`, `404`, `409`.

### `GET /api/v1/products/{productId}/accessKeys/{keyId}`

One access key of the product by id. An unknown key id, a key of a different product and a server-wide master key all answer the same 404.

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id (any visible node of the tree works — sight is resolved at the node's root product). |
| `keyId` | path | Key id. |

Answers: `200`, `401`, `403`, `404`.

### `PATCH /api/v1/products/{productId}/accessKeys/{keyId}`

Modify one key of the product: rename, re-permission, block or unblock (the kill-switch for a misbehaving agent). Every body field is optional — null means leave unchanged. The write needs the owner's ProductManager role and a read-write token.

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id (any visible node works — sight is resolved at the node's root product). |
| `keyId` | path | Key id. |

Body: `UpdateAccessKeyRequestDto`.

Answers: `200`, `400`, `401`, `403`, `404`, `409`.

## Agent installer

### `GET /api/v1/products/{productId}/agent-installer`

Stream the product's agent-installer bundle: a signed-exe zip for `os=windows`, a .deb tar.gz for `os=linux` — the same bundle the web Downloads page serves, with the product's send-data key embedded in the generated config. A read-only token suffices (the ProductManager owner can already read the key).

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id (any visible node works — sight is resolved at the node's root product). |
| `os` | query | 'windows' or 'linux'. |

Answers: `200`, `400`, `401`, `403`, `404`, `503`.

### `POST /api/v1/products/{productId}/agent-installer/link`

Issue a ONE-TIME short-lived (~10 min) download link for the product's bundle: `{url, expiresAt, fileName, size, sha256}`. The URL needs no Authorization header — the token inside it is the credential, valid for a single download — so an orchestrator can curl the bundle on the target machine without the management bearer. The sha256 pins the EXACT bytes the redemption serves.

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id (any visible node works — sight is resolved at the node's root product). |
| `os` | query | 'windows' or 'linux'. |

Answers: `200`, `400`, `401`, `403`, `404`, `503`.

## Alert schedules

### `GET /api/v1/alertSchedules`

List schedules, paginated, ordered by name then id. Requires the caller-wide gate (the owner is an admin or sees at least one boundary); each schedule's sensors list carries only paths the caller's owner may see.

| Parameter | In | Meaning |
|---|---|---|
| `page` | query | 1-based page number; clamped into [1, totalPages]. |
| `pageSize` | query | Page size, 1..200 (default 50). |

Answers: `200`, `400`, `401`, `403`.

### `POST /api/v1/alertSchedules`

Create a schedule. A client-sent id is ignored (the server generates one — the provider's Save is an upsert by id); the response echoes the STORED schedule with sensor paths filtered to the owner's sight.

Body: `AlertScheduleUpsertDto`.

Answers: `201`, `400`, `401`, `403`, `404`, `422`.

### `DELETE /api/v1/alertSchedules/{id}`

Delete a schedule. Detaches the id from every referencing policy FIRST; on an incomplete detach the schedule survives and the answer is 409 — retrying re-runs the idempotent detach over the survivors.

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Schedule id. |

Answers: `204`, `401`, `403`, `404`, `409`.

### `GET /api/v1/alertSchedules/{id}`

Get one schedule by id (same caller-wide gate as the list).

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Schedule id. |

Answers: `200`, `401`, `403`, `404`.

### `PUT /api/v1/alertSchedules/{id}`

Update an EXISTING schedule (an unknown id answers 404; nothing is created — there is no upsert); the response echoes the stored schedule. The id never travels in the body — the route owns it.

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Schedule id. |

Body: `AlertScheduleUpsertDto`.

Answers: `200`, `400`, `401`, `403`, `404`, `422`.

## Alert templates

### `GET /api/v1/alertTemplates`

List templates, paginated, ordered by name then id. Only templates whose folder is visible to the token's owner are listed — everything else is silently absent, never a per-item 403.

| Parameter | In | Meaning |
|---|---|---|
| `page` | query | 1-based page number; clamped into [1, totalPages]. |
| `pageSize` | query | Page size, 1..200 (default 50). |

Answers: `200`, `400`, `401`.

### `POST /api/v1/alertTemplates`

Create a template. A client-sent id is ignored (the server generates one); the response echoes the STORED template — normalized ids, chat display names.

Body: `AlertTemplateDto`.

Answers: `201`, `400`, `401`, `403`, `404`, `409`.

### `DELETE /api/v1/alertTemplates/{id}`

Delete a template and strip its per-sensor policies.

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Template id. |

Answers: `204`, `401`, `403`, `404`, `409`.

### `GET /api/v1/alertTemplates/{id}`

Get one template by id.

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Template id. |

Answers: `200`, `401`, `403`, `404`.

### `PUT /api/v1/alertTemplates/{id}`

Update an EXISTING template (an unknown id answers 404; nothing is created — there is no upsert). Moving it to another folder requires the owner's write access on BOTH folders; the response echoes the stored template.

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Template id; must equal the body id when the body carries one. |

Body: `AlertTemplateDto`.

Answers: `200`, `400`, `401`, `403`, `404`, `409`.

## Chats

### `GET /api/v1/chats`

List chats visible to the token's owner, paginated, ordered by name then id. Global chats (bound to no folder) and chats bound to a visible folder are listed; everything else is silently absent, never a per-item 403. Requires the caller-wide gate (the owner sees at least one product or folder, or is an admin).

| Parameter | In | Meaning |
|---|---|---|
| `page` | query | 1-based page number; clamped into [1, totalPages]. |
| `pageSize` | query | Page size, 1..200 (default 50). |

Answers: `200`, `400`, `401`, `403`.

### `POST /api/v1/chats`

Create a notification chat — ADMIN tokens only: a chat created with an attacker-supplied webhook URL would exfiltrate every alert sent to it. Optionally with a Slack and/or Mattermost webhook and folder bindings; a Telegram binding is added afterwards by a person's /start against an invitation. The 201 echo is the stored chat — never a webhook URL, only its presence flag — and its nextSteps name what the setup does next (the test message of each webhook carried, a Telegram invitation). A client-sent id is ignored: the id is the server's.

Body: `CreateChatRequestDto`.

Answers: `201`, `400`, `401`, `403`, `409`, `422`.

### `GET /api/v1/chats/setup-guide`

The chat setup guide of one channel: the steps a person performs inside the messenger, as text, and the calls that do HSM's part of the channel. Answered from the same source as the web UI's help modals. The server never acts inside the messengers (ADR docs/adr/0002): a client relays the steps or performs them with its own tools. Requires the caller-wide gate.

| Parameter | In | Meaning |
|---|---|---|
| `channel` | query | The channel: telegram-bot, telegram-chat, slack or mattermost. |

Answers: `200`, `400`, `401`, `403`.

### `DELETE /api/v1/chats/{id}`

Remove a notification chat: the same removal the web UI's list runs. Its id is pruned from every folder it was bound to, and through them from the alert policies of those folders' products; it is also taken out of the default chats of every folder that lists it. References elsewhere are left in place. Every write leaves a journal record. Admin, or the manager of a folder the chat is bound to. With the `X-HSM-Dry-Run: true` header nothing is removed and the 200 body is the preview: how many sensors' alerts reference the chat, the folder bindings the deletion would take with it, and the folders whose default chats list it. Alerts that referenced the chat outside the folders it was bound to keep their reference and deliver nothing from now on — point them at another chat.

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Chat id. |
| `X-HSM-Dry-Run` | header | Preview the write instead of applying it. Strict boolean: "true" (any casing) answers 200 with a preview of everything the write would do and applies nothing; "false" or an absent/empty header performs the real write; any other value is rejected with 400 validation_failed before anything runs. |

Answers: `200`, `204`, `400`, `401`, `403`, `404`, `409`.

### `GET /api/v1/chats/{id}`

Get one chat by id; its folders list is what policy writes validate against.

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Chat id. |

Answers: `200`, `401`, `403`, `404`.

### `PATCH /api/v1/chats/{id}`

Change a notification chat — a partial update: an omitted field does not change. A webhook or the Telegram binding is removed only by its clear flag; an empty webhook value never clears one. `folders` is the complete list of bindings among the folders the token's owner manages (omitted: unchanged). Admin, or the manager of a folder the chat is bound to — a global chat is admin-only. The 200 echo is the stored chat, never a webhook URL; its nextSteps name the test message of each webhook the request set, and the invitation when the Telegram binding was cleared.

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Chat id. |

Body: `UpdateChatRequestDto`.

Answers: `200`, `400`, `401`, `403`, `404`, `409`, `422`.

### `POST /api/v1/chats/{id}/telegram-invitations`

Issue a ONE-SHOT Telegram invitation for the chat: the link (direct) or the group command, its expiry (+10 minutes — the relay through an orchestrator is slower than the web UI's issue-at-the-moment-of-use) and the person's steps — the chat setup guide's own words, with this invitation in place. The binding lands when a person completes /start in Telegram; read the chat's telegramChatId afterwards.

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Chat id. |

Body: `ChatInvitationRequestDto`.

Answers: `200`, `400`, `401`, `403`, `404`, `422`.

### `POST /api/v1/chats/{id}/test-message`

Send a test message to one of the chat's channels and answer the delivery outcome — the web test actions answer OK regardless; here the caller learns whether the message arrived, and nextSteps says what to do with the outcome. Same gate as the web editor: the chat's detail rule.

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Chat id. |

Body: `ChatTestMessageRequestDto`.

Answers: `200`, `400`, `401`, `403`, `404`, `422`.

## Folders

### `GET /api/v1/folders`

List folders visible to the token's owner, paginated, ordered by name then id. Out-of-sight folders are silently absent, never a per-item 403; an owner who sees nothing gets an empty list.

| Parameter | In | Meaning |
|---|---|---|
| `page` | query | 1-based page number; clamped into [1, totalPages]. |
| `pageSize` | query | Page size, 1..200 (default 50). |

Answers: `200`, `400`, `401`.

### `GET /api/v1/folders/{id}`

Get one folder by id — the discovery target for template folderId references.

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Folder id. |

Answers: `200`, `401`, `403`, `404`.

## Journal

### `GET /api/v1/journal`

Journal records of configuration changes visible to the caller, newest first.

| Parameter | In | Meaning |
|---|---|---|
| `author` | query | Author substring filter (case-insensitive). |
| `fromUtc` | query | Recorded at or after (UTC ISO 8601; default now - 30 days). |
| `toUtc` | query | Recorded at or before (UTC ISO 8601). |
| `kind` | query | Entity kind: sensorDataPolicies, sensorTtlPolicies, productTtlPolicies, alertTemplate, alertSchedule, nodeSettings, treeCrud, folder, chat, serverSettings or other. |
| `productId` | query | Only records of this root product. |
| `entityId` | query | Only records keyed by this entity id. |
| `limit` | query | Page size, 1..200 (default 100). |
| `offset` | query | Skip count (default 0). |

Answers: `200`, `401`.

### `GET /api/v1/journal/{recordId}`

One journal record's details: the record plus its undo group's per-entity before/after images (visible entries only). An unknown or invisible record id answers 404. Each entry's fan-out (the per-sensor images of a template write) is a PAGE bounded by default: fanoutOffset/fanoutLimit select it, fanoutTotal says how much there is, the limit is capped at 200.

| Parameter | In | Meaning |
|---|---|---|
| `recordId` | path | Journal record id ("{entityId}:{ticks}:{type}" as returned by the list). |
| `fanoutOffset` | query | Skip this many fan-out images per entry (default 0). |
| `fanoutLimit` | query | Fan-out images per entry (default 10, max 200; a non-positive value means the default). |

Answers: `200`, `401`, `404`.

### `POST /api/v1/journal/{recordId}/rollback`

Roll back a journal record's request (its undo group): compensating writes replayed in reverse order through the same write gates. The token's owner must be an ADMIN (breaking change — Manager tokens can no longer roll back). Refuses with a per-entity diff when an entity changed after the write recorded it, unless forced. Restores configuration only — notifications sent, alerts fired and sensor history are untouched.

| Parameter | In | Meaning |
|---|---|---|
| `recordId` | path | Journal record id. |
| `force` | query | Override content conflicts deliberately. |
| `dryRun` | query | Report conflicts and the restore plan, apply nothing. |

Answers: `200`, `401`, `403`, `404`, `409`.

## Large files

### `GET /api/v1/large-files/{fileId}/archives/{archiveId}`

Download the archive of a large file: a zip with one entry, AES-256 under the product's dump password (open it with 7-Zip or WinRAR; the archiver built into Windows usually cannot). Byte ranges and resumption (If-Range with the ETag) are supported. The answer carries Repr-Digest (SHA-256 of the archive) and X-Hsm-Password-Version. A GET is written to the download log first and refused with 503 when it cannot be; a HEAD is not recorded. 409 when the file is visible but has no archive yet (the message says why); 404 for anything the token's owner may not see, and for an archive replaced by a new password (fetch the description again for the new link).

| Parameter | In | Meaning |
|---|---|---|
| `fileId` | path | Large file id. |
| `archiveId` | path | Archive id from the file's description. |

Answers: `200`, `206`, `401`, `404`, `409`, `503`.

### `HEAD /api/v1/large-files/{fileId}/archives/{archiveId}`

Download the archive of a large file: a zip with one entry, AES-256 under the product's dump password (open it with 7-Zip or WinRAR; the archiver built into Windows usually cannot). Byte ranges and resumption (If-Range with the ETag) are supported. The answer carries Repr-Digest (SHA-256 of the archive) and X-Hsm-Password-Version. A GET is written to the download log first and refused with 503 when it cannot be; a HEAD is not recorded. 409 when the file is visible but has no archive yet (the message says why); 404 for anything the token's owner may not see, and for an archive replaced by a new password (fetch the description again for the new link).

| Parameter | In | Meaning |
|---|---|---|
| `fileId` | path | Large file id. |
| `archiveId` | path | Archive id from the file's description. |

Answers: `200`, `206`, `401`, `404`, `409`, `503`.

### `GET /api/v1/sensors/{sensorId}/large-files/{fileId}`

Describe a large file value of a sensor: name, sizes, state and, once packed, its archive (id, size, SHA-256, password version and the download link). The dump password is never returned. 404 for an unknown file, a file of another sensor, a file still being uploaded, or one the token's owner may not see.

| Parameter | In | Meaning |
|---|---|---|
| `sensorId` | path | Sensor id. |
| `fileId` | path | Large file id (from the sensor's file value). |

Answers: `200`, `401`, `404`.

## Nodes

### `GET /api/v1/nodes/{id}`

Get a node (product or folder) by id: metadata plus its DIRECT children (no recursion). The folders list is paginated (foldersPage/foldersPageSize, name-ordered); the sensors list is capped at 200 with totalSensors carrying the uncapped count — the paginated sensor search with product = this id serves the full sensor list. Folder ids beyond the first page are reachable ONLY here: walk the pages.

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Node id (a root product or a nested folder). |
| `foldersPage` | query | 1-based page of the folders list; clamped into [1, totalPages]. |
| `foldersPageSize` | query | Folders page size, 1..200 (default 200 — the single-request ceiling). |

Answers: `200`, `400`, `401`, `403`, `404`.

## Product policies

### `GET /api/v1/products/{productId}/policies`

The product's data-policy aggregate: every data policy of every sensor in the product's subtree, ordered by sensor path then policy id.

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id. |
| `page` | query | 1-based page number; clamped into [1, totalPages]. |
| `pageSize` | query | Page size, 1..200 (default 50). |

Answers: `200`, `400`, `401`, `403`, `404`.

### `POST /api/v1/products/{productId}/policies`

Not expressible: a product owns no data policies (the aggregate is read-addressed and writes route to the owning sensor). Always answers 422 with the sensor endpoint to use instead.

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id. |

Body: `PolicyDto`.

Answers: `400`, `401`, `403`, `404`, `422`.

### `DELETE /api/v1/products/{productId}/policies/{policyId}`

Remove one data policy of the product's subtree, through the owning sensor's full list.

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id. |
| `policyId` | path | Policy id. |

Answers: `204`, `401`, `403`, `404`, `409`.

### `GET /api/v1/products/{productId}/policies/{policyId}`

One data policy of the product's subtree by id, with its owning sensor.

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id. |
| `policyId` | path | Policy id. |

Answers: `200`, `401`, `403`, `404`.

### `PATCH /api/v1/products/{productId}/policies/{policyId}`

Replace the full content of one data policy found anywhere in the product's subtree; the write is applied atomically on the OWNING sensor's full list. A template-owned policy accepts only the disable toggle — anything else answers 409.

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id. |
| `policyId` | path | Policy id. |

Body: `PolicyDto`.

Answers: `200`, `400`, `401`, `403`, `404`, `409`, `422`.

### `GET /api/v1/products/{productId}/ttl-policies`

The product's own TTL policies, ordered by policy id.

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id. |
| `page` | query | 1-based page number; clamped into [1, totalPages]. |
| `pageSize` | query | Page size, 1..200 (default 50). |

Answers: `200`, `400`, `401`, `403`, `404`.

### `POST /api/v1/products/{productId}/ttl-policies`

Create one TTL policy on the product itself. On a product, `inherit`=true resolves against the product's OWN Inactivity Period setting (bounded — no parent-chain climb).

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id. |

Body: `TtlPolicyDto`.

Answers: `201`, `400`, `401`, `403`, `404`, `409`, `422`.

### `DELETE /api/v1/products/{productId}/ttl-policies/{policyId}`

Remove one TTL policy of the product; every other TTL policy rides through untouched.

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id. |
| `policyId` | path | Policy id. |

Answers: `204`, `401`, `403`, `404`, `409`.

### `GET /api/v1/products/{productId}/ttl-policies/{policyId}`

One TTL policy of the product by id.

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id. |
| `policyId` | path | Policy id. |

Answers: `200`, `401`, `403`, `404`.

### `PATCH /api/v1/products/{productId}/ttl-policies/{policyId}`

Replace one TTL policy of the product; the interval/inherit switch is part of the content.

| Parameter | In | Meaning |
|---|---|---|
| `productId` | path | Product id. |
| `policyId` | path | Policy id. |

Body: `TtlPolicyDto`.

Answers: `200`, `400`, `401`, `403`, `404`, `409`, `422`.

## Products

### `GET /api/v1/products`

List root products visible to the token's owner, paginated, ordered by name then id. Nested folders are not listed here — walk them via the node endpoint or search sensors with the product filter.

| Parameter | In | Meaning |
|---|---|---|
| `page` | query | 1-based page number; clamped into [1, totalPages]. |
| `pageSize` | query | Page size, 1..200 (default 50). |

Answers: `200`, `400`, `401`.

### `POST /api/v1/products`

Create a root product — the first step of the agent-installation scenario. Any live read-write token may create one (the web UI's rule: the creator becomes the product's author); this surface also grants the creator the ProductManager role on the new product, so it is immediately visible and manageable by the creating token. The name follows the web form's rules (required, at most 100 chars of the allowed charset, unique among root products); the product's default access key and the tree-CRUD journal record are created by the same core path the web UI drives.

Body: `CreateProductRequestDto`.

Answers: `201`, `400`, `401`, `403`, `409`.

## Sensor mute

### `DELETE /api/v1/sensors/{sensorId}/mute`

Unmute the sensor: notifications resume and the stored muting period clears. The response echoes the resulting sensor. A sensor that is not muted answers 200 with its unchanged state (idempotent).

| Parameter | In | Meaning |
|---|---|---|
| `sensorId` | path | Sensor id. |

Answers: `200`, `401`, `403`, `404`, `409`.

### `POST /api/v1/sensors/{sensorId}/mute`

Mute the sensor's alert notifications. The body is OPTIONAL: omitted (or a null `endOfMuting`) mutes indefinitely; an instant (UTC ISO 8601, must be in the future) mutes until it — the core's system-initiated sweep auto-unmutes at expiry. The response echoes the resulting sensor.

| Parameter | In | Meaning |
|---|---|---|
| `sensorId` | path | Sensor id. |

Body: `SensorMuteRequestDto`.

Answers: `200`, `400`, `401`, `403`, `404`, `409`, `422`.

## Sensor policies

### `GET /api/v1/sensors/{sensorId}/policies`

The sensor's data policies, ordered by policy id. Every policy is listed — template-owned ones included, with their template linkage.

| Parameter | In | Meaning |
|---|---|---|
| `sensorId` | path | Sensor id. |
| `page` | query | 1-based page number; clamped into [1, totalPages]. |
| `pageSize` | query | Page size, 1..200 (default 50). |

Answers: `200`, `400`, `401`, `403`, `404`.

### `POST /api/v1/sensors/{sensorId}/policies`

Create one data policy; the id is server-generated and every other policy of the sensor rides through untouched. The body fully specifies the policy; a condition property the sensor's type does not offer answers 422, as does a chat not available on the node or an unknown schedule reference.

| Parameter | In | Meaning |
|---|---|---|
| `sensorId` | path | Sensor id. |

Body: `PolicyDto`.

Answers: `201`, `400`, `401`, `403`, `404`, `409`, `422`.

### `DELETE /api/v1/sensors/{sensorId}/policies/{policyId}`

Remove one data policy; every other policy of the sensor rides through untouched.

| Parameter | In | Meaning |
|---|---|---|
| `sensorId` | path | Sensor id. |
| `policyId` | path | Policy id. |

Answers: `204`, `401`, `403`, `404`, `409`.

### `GET /api/v1/sensors/{sensorId}/policies/{policyId}`

One data policy of the sensor by id.

| Parameter | In | Meaning |
|---|---|---|
| `sensorId` | path | Sensor id. |
| `policyId` | path | Policy id. |

Answers: `200`, `401`, `403`, `404`.

### `PATCH /api/v1/sensors/{sensorId}/policies/{policyId}`

Replace the full content of one data policy (the route id wins). A template-owned policy accepts only the disable toggle — anything else answers 409.

| Parameter | In | Meaning |
|---|---|---|
| `sensorId` | path | Sensor id. |
| `policyId` | path | Policy id. |

Body: `PolicyDto`.

Answers: `200`, `400`, `401`, `403`, `404`, `409`, `422`.

### `GET /api/v1/sensors/{sensorId}/ttl-policies`

The sensor's TTL (inactivity) policies, ordered by policy id.

| Parameter | In | Meaning |
|---|---|---|
| `sensorId` | path | Sensor id. |
| `page` | query | 1-based page number; clamped into [1, totalPages]. |
| `pageSize` | query | Page size, 1..200 (default 50). |

Answers: `200`, `400`, `401`, `403`, `404`.

### `POST /api/v1/sensors/{sensorId}/ttl-policies`

Create one TTL policy. The interval is explicit — `interval` (a TimeSpan string) or `inherit`=true, never a null: the server owns the reset-to-parent translation.

| Parameter | In | Meaning |
|---|---|---|
| `sensorId` | path | Sensor id. |

Body: `TtlPolicyDto`.

Answers: `201`, `400`, `401`, `403`, `404`, `409`, `422`.

### `DELETE /api/v1/sensors/{sensorId}/ttl-policies/{policyId}`

Remove one TTL policy; every other TTL policy of the sensor rides through untouched.

| Parameter | In | Meaning |
|---|---|---|
| `sensorId` | path | Sensor id. |
| `policyId` | path | Policy id. |

Answers: `204`, `401`, `403`, `404`, `409`.

### `GET /api/v1/sensors/{sensorId}/ttl-policies/{policyId}`

One TTL policy of the sensor by id.

| Parameter | In | Meaning |
|---|---|---|
| `sensorId` | path | Sensor id. |
| `policyId` | path | Policy id. |

Answers: `200`, `401`, `403`, `404`.

### `PATCH /api/v1/sensors/{sensorId}/ttl-policies/{policyId}`

Replace one TTL policy; the interval/inherit switch is part of the content.

| Parameter | In | Meaning |
|---|---|---|
| `sensorId` | path | Sensor id. |
| `policyId` | path | Policy id. |

Body: `TtlPolicyDto`.

Answers: `200`, `400`, `401`, `403`, `404`, `409`, `422`.

## Sensors

### `GET /api/v1/sensors`

Search sensors, paginated, ordered by full path then id. Without parameters: every sensor visible to the token's owner. With `product`: the subtree of that node (any product or folder id — unknown and invisible ids answer the uniform 404). The search text matches name, description and path (OR).

| Parameter | In | Meaning |
|---|---|---|
| `product` | query | Optional node id (root product or folder) whose whole subtree is searched. |
| `search` | query | Optional search text (see searchMode). |
| `searchMode` | query | How the search text matches: "contains" (default, case-insensitive substring) or "regex" (.NET regular expression, case-insensitive, time-bounded). |
| `type` | query | Optional sensor type name, e.g. "Double" or "IntegerBar". |
| `page` | query | 1-based page number; clamped into [1, totalPages]. |
| `pageSize` | query | Page size, 1..200 (default 50). |

Answers: `200`, `400`, `401`, `404`, `503`.

### `POST /api/v1/sensors/move`

Move sensors to another path, in their product or into another root product: each sensor keeps its id, history, settings and alerts, and its old path becomes an alias that keeps routing values to it. One sensor goes to a full `path`; one or more go into a `node` keeping their names. Not atomic: the 200 body reports every sensor's outcome (a sensor the token's owner cannot see or write is reported there, it does not fail the others). With `onConflict: "merge"` a sensor moving onto a path held by a sensor of the same type absorbs it — IRREVERSIBLE. A dry run (`X-HSM-Dry-Run: true`) answers the prediction per sensor — conflicts, nodes to create, alert templates detached/applied, inherited settings that change — and applies nothing. The header is a strict boolean: "true"/"false" in any casing, or absent, are the only accepted forms — anything else is a 400 validation_failed before anything runs.

| Parameter | In | Meaning |
|---|---|---|
| `X-HSM-Dry-Run` | header | Preview the write instead of applying it. Strict boolean: "true" (any casing) answers 200 with a preview of everything the write would do and applies nothing; "false" or an absent/empty header performs the real write; any other value is rejected with 400 validation_failed before anything runs. |

Body: `SensorMoveRequestDto`.

Answers: `200`, `400`, `401`, `403`, `404`, `422`.

### `DELETE /api/v1/sensors/{id}`

Delete the sensor — IRREVERSIBLY: the cache entry, its attached policies, its mute state, its whole stored history and its undo change-set references are removed (a TreeCrud journal record with the initiator is written; there is no undo). The 204 verifies the cache removal — the persistence-side cleanup (journal record, history wipe, change-set purge) is best-effort inside the core's swallow-only handler and a failure there is logged server-side, the same visibility the web UI's remove-node has. A dry run (the `X-HSM-Dry-Run: true` header) answers 200 with a preview of everything the real write would destroy and applies nothing. The header is a strict boolean: "true"/"false" in any casing, or absent, are the only accepted forms — anything else is a 400 validation_failed before anything runs, so a typo can never turn a preview into the irreversible write.

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Sensor id. |
| `X-HSM-Dry-Run` | header | Preview the write instead of applying it. Strict boolean: "true" (any casing) answers 200 with a preview of everything the write would do and applies nothing; "false" or an absent/empty header performs the real write; any other value is rejected with 400 validation_failed before anything runs. |

Answers: `200`, `204`, `400`, `401`, `403`, `404`, `409`.

### `GET /api/v1/sensors/{id}`

Get one sensor by id: metadata plus its current value — the same shape the search list returns.

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Sensor id. |

Answers: `200`, `401`, `403`, `404`.

### `DELETE /api/v1/sensors/{id}/aliases`

Remove one alias of a moved sensor (an entry of the sensor's `aliases`): values sent to that old path stop landing in the sensor — the next one creates a new sensor there.

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Sensor id. |
| `product` | query | The alias's root product id. |
| `path` | query | The alias's path relative to that product. |

Answers: `204`, `401`, `403`, `404`, `422`.

### `GET /api/v1/sensors/{id}/history`

Read the sensor's history: the NEWEST maxPoints values inside [from, to], oldest first, no aggregation. Timeout markers (OffTime points where the sensor was silent) are included. When the window holds more values than requested, the oldest excess is dropped and `truncated` is set — narrow the window for full resolution. A File sensor whose history is being read by another request answers with `readUnavailable`=true and no points — retry shortly (File response bounds are additionally capped at 100 points). For aggregated (bar) sensors the response may carry one point older than the echoed `from` — the pre-window border value (only in an under-full response: a full one drops the border first, and dropping it alone never sets `truncated` — it is outside the window).

| Parameter | In | Meaning |
|---|---|---|
| `id` | path | Sensor id. |
| `from` | query | Window start, UTC ISO 8601; default: to − 24 hours. |
| `to` | query | Window end, UTC ISO 8601; default: now. |
| `maxPoints` | query | Point limit, 1..10000 (default 1000); non-positive values fall back to the default. |

Answers: `200`, `400`, `401`, `403`, `404`.

## Telegram bot

### `GET /api/v1/telegram-bot`

The status of the Telegram bot credential: the bot name, whether Telegram delivery is enabled, whether a token is stored and whether the bot is running. The token itself is write-only and never returned. Administrators only — a read-only token of an administrator may call it.

Answers: `200`, `401`, `403`.

### `PATCH /api/v1/telegram-bot`

Change the Telegram bot credential — a partial update: an omitted field does not change. A new botToken is checked with Telegram BEFORE anything is saved (a rejected token changes nothing and the running bot keeps running); a passed botName must be the bot Telegram reports for the effective token; only a token change restarts the bot. The 200 body is the resulting status — read its isRunning after a token change — and its nextSteps name the channel to set up next: the guide of binding a chat to the bot. The token is write-only and never echoed. Administrators only.

Body: `UpdateTelegramBotRequestDto`.

Answers: `200`, `400`, `401`, `403`, `409`, `422`.

---

This page is generated by `scripts/wiki-reference.py` from the server and its source code. Edit the script or the code, not this page.
