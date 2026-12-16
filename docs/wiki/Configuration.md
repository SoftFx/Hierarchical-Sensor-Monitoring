# Configuration

The **Configuration** menu holds everything that is not about a single sensor: who may use HSM, where
data may come from, and how the server itself works. This page says what each item is for and links to
the page with the details.

## What is in the menu

| Item | What it is for | Who sees it |
|---|---|---|
| **Access keys** | The keys that sources send data with, see [Access Keys](Access-Keys) | everyone, for the products they have a role on |
| **Users** | Accounts of people, see [Users, Roles and SSO](Users-Roles-and-SSO) | administrators |
| **Chats** | Telegram, Slack and Mattermost chats for alert messages, see [Chats](Chats) | administrators |
| **Settings** | The server's own settings, see below | administrators |
| **Journal** | Who changed what and when, see [Journal and Rollback](Journal-and-Rollback) | everyone, for what they may see |
| **Downloads** | Ready bundles of the [Windows agent](Windows-Agent) and the [Linux probe](Linux-Probe) | administrators |
| **API** | Opens the description of the APIs of this server, `/api/swagger` | everyone |

Alert templates and alert schedules are not here, but in the menu **Alerts**. The settings of one product
are on the **Products** page, see [Folders and Products](Folders-and-Products).

## Settings

**Configuration → Settings** has six tabs. Each tab has its own **Save**.

| Tab | What you set there | Takes effect |
|---|---|---|
| **Server** | The port and the certificate the server listens with | after a restart |
| **Backup** | Automatic backups and copies to an SFTP server; **Backup** and **Restore** by hand | at once, **Periodicity** after a restart |
| **Self monitoring** | The product in which the server reports its own state | at once |
| **Telegram** | The bot that sends messages | at once |
| **Database** | Nothing to save: shows the sizes, and has buttons for maintenance | |
| **Agent** | What goes into downloaded bundles of the agent and the probe | for bundles downloaded from then on |

### Server

| Field | Meaning |
|---|---|
| **Port** | The HTTPS port of the server inside its container, 443 |
| **Name** and **Key** of the certificate | The file in the `Config` folder and its password |

With the standard installation Caddy stands in front of the server and takes care of the certificate people
see. Leave this tab as it is: a wrong port or certificate here makes the server unreachable. How to choose a
certificate is in [Install](Install).

### Backup

| Field | Meaning |
|---|---|
| **Enable backup** | Make backups by itself, on by default |
| **Periodicity** | Every how many hours, 1 by default |
| **Storage time** | After how many days a backup is deleted, 10 by default |
| **Enable sftp** and the fields below | Also copy each backup to an SFTP server. **Check Connection** tries it. |

Sensor history is not in these backups. What is, and how to restore, is in
[Backups and Restore](Backups-and-Restore).

### Self monitoring

| Field | Meaning |
|---|---|
| **Enable self monitoring** | Report the server's own state to the product **HSM Server Monitoring** |
| **Period of collecting database statistics** | Every how many days to measure how much space each sensor takes |
| **Top heaviest sensors count** | How many of the largest sensors to name |

What to watch there is in [Self-Monitoring](Self-Monitoring).

### Telegram

**Enable messages**, **Bot name** and **Bot token**. **Current Bot Status** shows whether the bot runs;
**Restart Telegram Bot** starts it again after a new token. Step by step in [Chats](Chats).

### Database

The size of the whole database and of the table sensors in it, and three buttons:

| Button | What it does |
|---|---|
| **Compact** | Gives the space of deleted values back to the disk |
| **Export** | Writes all values of the chosen week to a CSV file inside the container. Fetch it with `docker cp hsm-server:/app/Export .` For the history of one sensor use [Export History](Export-History). |
| **Unseal** | Turns a sealed week back into its original form |

When to use them is in [Storage and Retention](Storage-and-Retention).

### Agent

| Field | Meaning |
|---|---|
| **Agent connection URL** | The address the agents will send to, such as `https://<HSM_DOMAIN>`. Set it when machines reach the server under another address than you do. Empty: the address you download from. |
| **Allow untrusted server certificate** | Bundles accept a self-signed certificate |
| **Report top processes by CPU** | The agent and the probe also report the busiest programs |

Agents that are already installed keep the settings they came with.

## Settings that are not in the web UI

Single sign-on, limits, sealed history and others are only in the file `Config/appsettings.json`:
[Server Settings](Reference-Server-Settings) lists every key. Stop the server before you edit the file.

## See also

- [Security Checklist](Security-Checklist)
- [Web UI Tour](Web-UI-Tour)
