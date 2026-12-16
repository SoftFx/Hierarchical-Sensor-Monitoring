# Limits and defaults reference

The numbers you are most likely to meet. Limits marked *setting* can be changed in
`Config/appsettings.json`: see [Server Settings](Reference-Server-Settings).

## Data

| What | Limit or default |
|---|---|
| History of a new product | Kept 3 months by default; changed per product or folder |
| History read through the management API | Up to 10,000 points per request, 1,000 by default; 100 for file sensors |
| History read through MCP | Up to 2,000 points per call, 200 by default |
| Large file value | Up to 64 GiB (*setting*); 4 uploads at once (*setting*) |
| Table sensor | Up to 64 columns with the time (*setting*, at most 255); one read returns up to 1,000,000 rows, or 100,000 as CSV or JSON (*setting*) |

## Alerts and chats

| What | Limit or default |
|---|---|
| Conditions in one rule | 1 to 10 |
| Chats in one rule's destination | 1 to 20 |
| Silence rule interval | At least 1 minute |
| Message aggregation of a chat | 60 seconds by default; 0 sends at once; at most one day |
| Telegram invitation | Valid 10 minutes from the management API or MCP, 2 minutes from the web UI |

## Names

| What | Limit |
|---|---|
| Product, chat, access key name | 1 to 100 characters, unique (products among products, keys within a product, chats on the server) |

## Credentials

| What | Limit or default |
|---|---|
| Dump password | 16 characters or more |
| API tokens per user | 10 live tokens (*setting*) |
| API token lifetime | No expiry: revoke tokens you do not use |
| Installer link | One download, within about 10 minutes |

## Lists in the management API and MCP

| What | Limit or default |
|---|---|
| Page size of a list | 1 to 200; 50 by default in the management API |
| Sensor search through MCP | Up to 200 per page, 20 by default |

## Connections

| What | Limit or default |
|---|---|
| Collector sessions | 1,000 on the server, 20 per client address (*setting*) |
| Session heartbeat | 30 seconds; a session silent for three intervals is closed (*setting*) |

## The .NET collector

| What | Default |
|---|---|
| Send period | Every 15 seconds |
| Values in one package | 1,000 |
| Queue | 20,000 values per queue; values beyond it are dropped and counted |

## Server housekeeping

| What | Default |
|---|---|
| Backups of the settings databases | Every hour, kept 10 days (*setting*) |

## See also

- [Server Settings](Reference-Server-Settings)
- [Ports and Endpoints](Reference-Ports-and-Endpoints)
