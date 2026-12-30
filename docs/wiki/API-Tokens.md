# API Tokens

An API token lets a script or an AI agent manage HSM through the management API (`/api/v1`) and MCP
(`/mcp`). It acts with all the rights of the user who created it. A token is made in the web UI only,
and shown once.

## Create a token

1. Open the menu under your user name and choose **Personal tokens**.
2. Choose **Create token**. Give it a **Name** — it identifies the token in your list and in the
   monitoring tree, must be unique among your active tokens, and cannot be changed later. Add a
   **Note** if you like (optional, editable), and tick **Read-only** if nothing should change through it.
3. Choose **Create**, then **Copy**. The token starts with `hsm_pat_v1_` and is never shown again.

The name is 1–100 characters and may not contain `/` or `\`, or start with a dot. Names that differ only in
upper and lower case count as the same name. To change a token's name or rights, revoke it and create a new
one.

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

On **Personal tokens**, each token shows its name (with the note under it, when there is one), access,
creation time, last use and status. Hold the pointer over the name to see where the token's usage is
counted in the monitoring tree.

| Action | What it does |
|---|---|
| **Edit note** | Changes the note. The name stays as it is. |
| **Rotate** | Replaces the secret; the token keeps its name, note and rights. Update every client with the new value. |
| **Revoke** | Stops the token at once. Its name is free again and can be used for a new token. |

Tokens never expire. A user may hold 10 live tokens; the limit is a
[server setting](Reference-Server-Settings).

Tokens that existed before names were introduced are called **Token 1**, **Token 2**, … per user, in
the order they were created; what used to be their note is now their note. A name cannot be changed:
when a token needs a better one, revoke it and create a new token.

## Administrators

- **Configuration → Users**, **Revoke API tokens** on a user's row stops all tokens of that user.
- `ApiTokens.Disabled` in the server settings stops creating, editing notes and rotating tokens on
  the whole server; revoking still works.
- Token use is counted in the product **HSM Server Monitoring**, under **API tokens → By owner →
  <login> → <token name>**. A login with characters the tree cannot show as they are is spelled with
  them replaced and a short tag after it; hold the pointer over the token's name to see the exact
  path. Everyone who can read that product sees the logins and the token names.

## See also

- [Management API Guide](Management-API-Guide)
- [Security Checklist](Security-Checklist)
