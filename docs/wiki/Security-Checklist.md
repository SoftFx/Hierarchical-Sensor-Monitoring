# Security Checklist

Do the first item before anyone else can reach the server. The rest keeps the access you hand out
as small as the work needs.

## 1. Change the default password

A new server has the administrator `default` with the password `default`. HSM does not ask you to
change it.

1. Sign in at `https://<HSM_DOMAIN>` as `default` / `default`.
2. Open **Configuration → Users**, edit the user `default` and set a new password of 8 characters or
   more.

Check: signing in with `default` / `default` fails.

## 2. Give people their own accounts

Create a user per person under **Configuration → Users**, and give roles per product or per folder:

| Role | Can |
|---|---|
| Viewer | See the product |
| Manager | Change the product, its access keys and its alerts |
| Administrator | Everything on the server |

Keep the number of administrators small. For single sign-on see
[Users, Roles and SSO](Users-Roles-and-SSO).

**Keep the web UI inside your network or behind single sign-on.** While single sign-on is off, anyone who
can open the web UI can register an account. It has no roles and sees no products, but every signed-in
account can open and change the [dashboards](Dashboards).

## 3. Hand out access keys per source

- One key per source, so that one can be blocked without stopping the others.
- Give a key only the permissions the source needs. An agent or a collector needs to send data and
  to create nodes and sensors; it does not need to read.
- A key that leaks: block or delete it under **Configuration → Access keys**, see [Access Keys](Access-Keys).

## 4. Treat API tokens as passwords

An API token acts with all the rights of the user who created it, over the management API and MCP,
deleting data included.

- Give an AI agent or a script the token of a user who has roles only on the products it needs, not
  an administrator's token.
- Use a read-only token where nothing should change. A read-only token can read through the
  management API, but cannot connect to MCP.
- Never paste a token into a chat, a URL or a command line that is logged. Keep it in a file that
  only its user can read.
- Revoke unused tokens under **Personal tokens** in the user menu. Tokens do not expire on their
  own.

## 5. Keep the transport encrypted

- Prefer a trusted certificate (`letsencrypt-http`, `letsencrypt-dns` or `custom`). With
  `self-signed`, clients must trust Caddy's CA or switch off certificate checks.
- Expose only ports 80 and 443. 80 serves the redirect and certificate issuance.

## 6. Protect the files on the host

| File or folder | Why |
|---|---|
| `.env` | DNS provider tokens and the SSO client secret |
| `Databases`, `DatabasesBackups` | All data and settings |
| `Config` | Server settings and the keys of web sessions |

| `LargeFiles` | Crash dumps, which can contain passwords and customer data |

Restrict them to the account that runs Docker, and include them in your host backups, see
[Backups and Restore](Backups-and-Restore).

## 7. Set a password for crash dumps

When applications send [crash dumps](Large-Files-and-Dumps), set the **dump password** of the product.
Dumps are then given out only as encrypted archives.

## 8. Agent and probe bundles carry a key

A Windows agent or Linux probe bundle contains the product's access key. Download it only to the
machine it is for, and delete the bundle after the installation.

## See also

- [Install](Install)
- [Concepts](Concepts)
- [Connect an MCP Client](Connect-an-MCP-Client)
