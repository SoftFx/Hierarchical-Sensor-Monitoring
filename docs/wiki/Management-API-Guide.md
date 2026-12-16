# Management API Guide

The management API at `https://<HSM_DOMAIN>/api/v1` does what the web UI does for products, keys,
sensors, alerts, chats and the journal, for scripts and AI agents. This page explains how it
behaves; every endpoint is listed in [Management API](Reference-Management-API).

**Before you start:** an [API token](API-Tokens) in the file `hsm-auth.header`, see
[Put the token into a header file](API-Tokens#put-the-token-into-a-header-file). Try it:

```bash
curl -s -H @hsm-auth.header https://<HSM_DOMAIN>/api/v1/products
```

You should see: a JSON page of products.

## Requests

- Bodies are JSON (`Content-Type: application/json`). Field names are camelCase.
- Ids are GUIDs. Find them with list and search requests: `GET /api/v1/products`,
  `GET /api/v1/sensors?search=<text>`, `GET /api/v1/chats`, `GET /api/v1/folders`.
- Enumerations are written as names, such as `"operation": "GreaterThan"`. Alert templates are the
  exception: their body uses numbers, listed in `/api/swagger`.
- A rule is written whole: `PATCH` of a rule replaces its content, so send all of it.

## Lists

Lists answer a page:

```json
{ "items": [ ... ], "page": 1, "pageSize": 50, "totalCount": 1, "totalPages": 1 }
```

`page` starts at 1; `pageSize` is 1 to 200, 50 by default. The journal is the exception: it answers a
plain array and takes `limit` (at most 200) and `offset`.

## Errors

Every error has the same shape:

```json
{ "error": "validation_failed", "message": "The request is invalid.", "details": { "name": ["New product name is required."] } }
```

| Status | `error` | Meaning |
|---|---|---|
| `400` | `validation_failed` | The request is malformed; `details` names each field. |
| `401` | `unauthorized` | No token, or not a valid one. |
| `403` | `forbidden` | The token is read-only, or its owner may see the object but not change it. |
| `404` | `not_found` | The object does not exist, or the owner may not see it: both answer the same. |
| `409` | | The change conflicts with the current state; the message says how. |
| `422` | `unprocessable_entity` | The request is well-formed but not allowed, such as a condition the sensor type does not offer; `details` names the field. |

## Preview before you change

Deleting a sensor, deleting a chat and moving sensors answer a preview instead of changing anything
when the request carries:

```text
X-HSM-Dry-Run: true
```

The preview lists what would be removed or changed. Many writes of alerts take the same header. It must
be the header: a field `dryRun` in the body is ignored, and the change is made.

## Undo

Changes to alert rules, silence rules, templates and schedules are recorded in the journal and can be
rolled back, by an administrator. See [Journal and Rollback](Journal-and-Rollback). Deleted sensors
and products cannot be restored.

## The reference and MCP

- `https://<HSM_DOMAIN>/api/swagger` describes every request and answer body.
- Every operation is also an MCP tool with the same rules: [MCP Tools](Reference-MCP-Tools).

## See also

- [API Tokens](API-Tokens)
- [Agent Recipes](Agent-Recipes)
