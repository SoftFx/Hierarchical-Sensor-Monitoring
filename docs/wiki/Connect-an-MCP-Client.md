# Connect an MCP Client

For: anyone using an AI agent with HSM · Applies to: server 3.46+

HSM has a built-in MCP server at `https://<HSM_DOMAIN>/mcp` (Streamable HTTP). An MCP client
connects to it with an API token in the `Authorization` header. The agent can then read the sensor
tree and history and manage alerts, chats and keys with the rights of the token's owner.

**Before you start:**

- a read/write API token. **USER**: open the menu under your user name, choose **Personal tokens**
  and create one. It is shown once. A read-only token cannot connect to MCP.
- the client's machine trusts the server's certificate. MCP clients usually refuse a self-signed
  one; on such a server use the management API with `curl -k` instead.

Choose the token's owner with care: the agent can do everything that user can, deleting data
included. A user with roles only on the products the agent needs is safer than an administrator.

## Claude Code

Read the token into an environment variable without echoing it, so it stays out of the shell
history:

```bash
read -rs HSM_API_TOKEN && export HSM_API_TOKEN
claude mcp add --transport http hsm https://<HSM_DOMAIN>/mcp --header "Authorization: Bearer $HSM_API_TOKEN"
```

Claude Code stores the header it is given, so the token ends up in its configuration. To keep it
out of every file, use the project file below instead.

## A project file: Claude Code and VS Code

Claude Code and GitHub Copilot in VS Code both read `.mcp.json` in the root of a project. The token
comes from the environment variable `HSM_API_TOKEN` of the user who runs the client:

```json
{
  "mcpServers": {
    "hsm": {
      "type": "http",
      "url": "https://<HSM_DOMAIN>/mcp",
      "headers": { "Authorization": "Bearer ${HSM_API_TOKEN}" }
    }
  }
}
```

The file holds no secret and can be committed. Never commit a file with the token itself.

## Other clients

Any client that supports remote MCP servers over Streamable HTTP needs two things: the URL
`https://<HSM_DOMAIN>/mcp` and the header `Authorization: Bearer <API_TOKEN>`. Where the
configuration lives depends on the client; see its documentation.

## Check

Ask the agent to list your HSM products. It calls `list_products`.

You should see: your products, or an empty list on a new server.

## What the agent can do

| Area | Tools |
|---|---|
| Read the tree and data | `list_products`, `get_node`, `find_sensors`, `get_sensor`, `get_sensor_history`, `get_large_file`, `list_folders`, `get_folder` |
| Products and keys | `create_product`, `list_access_keys`, `create_access_key`, `update_access_key`, `delete_access_key` |
| Install sources | `get_agent_installer` |
| Alerts on a sensor | `list_sensor_policies`, `create_sensor_policy`, `update_sensor_policy`, `delete_sensor_policy`, and the same for `sensor_ttl_policy` |
| Alert templates and schedules | `list_`, `get_`, `create_`, `update_`, `delete_alert_template` and `..._alert_schedule` |
| Mute | `mute_sensor`, `unmute_sensor` |
| Chats and the Telegram bot | `list_chats`, `get_chat`, `create_chat`, `update_chat`, `delete_chat`, `send_chat_test_message`, `create_chat_telegram_invitation`, `get_telegram_bot`, `update_telegram_bot` |
| Tree upkeep | `move_sensors`, `remove_sensor_alias`, `delete_sensor` |
| Journal | `list_journal_records`, `get_journal_record`, `rollback_journal_record` |

The list your client receives from the server is the authoritative one. Deleting and moving offer a
dry run that shows what would change.

## The same without MCP

Every tool has a management API twin under `https://<HSM_DOMAIN>/api/v1`, with the same token. The
reference is at `https://<HSM_DOMAIN>/api/swagger`.

## If it fails

| Symptom | What to do |
|---|---|
| `401` | The token is missing or revoked, or the header is not `Authorization: Bearer <API_TOKEN>`. |
| `403` with a valid token | The token is read-only. Create a read/write one. |
| A certificate error | The client does not trust the server's certificate. |
| The agent cannot see a product | The token's owner has no role on it. |

## See also

- [Security Checklist](Security-Checklist)
- [Concepts](Concepts)
