# API Tokens

An API token lets a script or an AI agent manage HSM through the management API (`/api/v1`) and MCP
(`/mcp`). It acts with all the rights of the user who created it. A token is made in the web UI only,
and shown once.

## Create a token

1. Open the menu under your user name and choose **Personal tokens**.
2. Choose **Create token**. Give it a **Note** that says what it is for (optional), and tick
   **Read-only** if nothing should change through it.
3. Choose **Create**, then **Copy**. The token starts with `hsm_pat_v1_` and is never shown again.

The dialog also shows how to use the token with the management API and with MCP.

## Use a token

Send it in a header with every request:

```text
Authorization: Bearer <API_TOKEN>
```

Keep it out of command lines, URLs and chats. For most MCP clients use an environment variable, see
[Connect an MCP Client](Connect-an-MCP-Client). For curl and scripts use a header file.

## Put the token into a header file

The helper `ask-secret` asks for the token without showing it, checks it with your server, and saves
it in a file that only you can read. All examples in this wiki use that file.

Linux, macOS:

```bash
curl -fsSO https://raw.githubusercontent.com/SoftFx/Hierarchical-Sensor-Monitoring/master/scripts/ask-secret.sh
bash ask-secret.sh token --server https://<HSM_DOMAIN> --out-file hsm-auth.header
```

Windows PowerShell:

```powershell
curl.exe -fsSO https://raw.githubusercontent.com/SoftFx/Hierarchical-Sensor-Monitoring/master/scripts/ask-secret.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File ask-secret.ps1 -Kind token -Server https://<HSM_DOMAIN> -OutFile hsm-auth.header
```

Check:

```bash
curl -s -H @hsm-auth.header https://<HSM_DOMAIN>/api/v1/products
```

You should see: a JSON page of products. The helper does not save into a Git repository, so that the
token cannot be committed. For a server with a self-signed certificate add `--skip-certificate-check`
(`-SkipCertificateCheck` in PowerShell), and `-k` to curl. Delete the file when you are done. Without the
helper, write one line into the file yourself: `Authorization: Bearer <API_TOKEN>`.

## What a token can do

| Token | Management API | MCP |
|---|---|---|
| Read/write | Everything its owner can do | Everything its owner can do |
| Read-only | Read everything its owner can read; every write answers `403` | Cannot connect |

Rights are checked on every request against the owner as they are now: when the owner loses a role,
the token loses it at once. Creating chats and schedules, setting the Telegram bot and rolling back
the journal need an administrator as the owner.

For an AI agent or a script, create a user with roles only on the products it needs, and use that
user's token, not an administrator's.

## Manage your tokens

On **Personal tokens**, each token shows its note, access, creation time, last use and status.

| Action | What it does |
|---|---|
| **Edit note** | Renames the token. |
| **Rotate** | Replaces the secret; the token keeps its note and rights. Update every client with the new value. |
| **Revoke** | Stops the token at once. |

Tokens never expire. A user may hold 10 live tokens; the limit is a
[server setting](Reference-Server-Settings).

## Administrators

- **Configuration → Users**, **Revoke API tokens** on a user's row stops all tokens of that user.
- `ApiTokens.Disabled` in the server settings stops creating, renaming and rotating tokens on the
  whole server; revoking still works.
- Token use is counted in the product **HSM Server Monitoring**, under **API tokens**.

## See also

- [Management API Guide](Management-API-Guide)
- [Security Checklist](Security-Checklist)
