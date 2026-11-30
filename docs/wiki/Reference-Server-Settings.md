# Server settings reference

The server keeps its settings in `Config/appsettings.json` next to `docker-compose.yml`. It writes every key with its default on the first start and checks the values at startup: a wrong value stops the start with a message that names the key, except in Oidc, where it switches single sign-on off. Change a setting with the server stopped, or on the Configuration → Settings page for the settings it offers.

Secrets passed through `.env` (DNS tokens, the SSO client secret) never appear in this file.

## Contents

- [ServerCertificate](#servercertificate)
- [BackupDatabase](#backupdatabase)
- [Telegram](#telegram)
- [Kestrel](#kestrel)
- [MonitoringOptions](#monitoringoptions)
- [Agent](#agent)
- [ApiTokens](#apitokens)
- [CollectorSessions](#collectorsessions)
- [HistorySealing](#historysealing)
- [HistoryCompaction](#historycompaction)
- [TableSensors](#tablesensors)
- [LargeFileArchives](#largefilearchives)
- [LargeFiles](#largefiles)
- [Oidc](#oidc)

## ServerCertificate

The certificate HSM itself serves. Used when HSM is exposed directly (docker-compose.direct.yml); behind the bundled Caddy, clients see Caddy's certificate.

| Key | Default | Meaning |
|---|---|---|
| `Name` | empty | File name of a .pfx certificate in the Config folder. Empty: the bundled self-signed certificate. |
| `Key` | empty | Password of that .pfx file. |

## BackupDatabase

Backups of the server's settings databases (folders, products, sensors, users, keys, dashboards) into DatabasesBackups, optionally copied to SFTP.

| Key | Default | Meaning |
|---|---|---|
| `IsEnabled` | `true` | Make backups. |
| `PeriodHours` | `1` | Hours between backups. Read at startup. |
| `StoragePeriodDays` | `10` | Backups older than this many days are deleted. |
| `SftpConnectionConfig.IsEnabled` | `false` | Also copy backups to an SFTP server. |
| `SftpConnectionConfig.Address` | empty | SFTP server address. |
| `SftpConnectionConfig.Port` | empty | SFTP server port. |
| `SftpConnectionConfig.Username` | empty | SFTP user name. |
| `SftpConnectionConfig.Password` | empty | SFTP password, when a password is used. |
| `SftpConnectionConfig.PrivateKeyFileName` | empty | File name of the SSH private key, when a key is used. |
| `SftpConnectionConfig.PrivateKey` | empty | The SSH private key itself, when a key is used. |
| `SftpConnectionConfig.RootPath` | empty | Folder on the SFTP server that receives the backups. |

## Telegram

The Telegram bot. Usually set on the Telegram tab of Configuration → Settings or through the management API.

| Key | Default | Meaning |
|---|---|---|
| `BotName` | empty | The bot's user name, as given by BotFather. |
| `BotToken` | empty | The bot's token from BotFather. A secret. |
| `IsRunning` | `false` | Send messages through the bot. |

## Kestrel

The server's own listener inside the container.

| Key | Default | Meaning |
|---|---|---|
| `Port` | `443` | The single HTTPS port inside the container: web UI, Sensor API, management API and MCP. |

## MonitoringOptions

Self-monitoring: the server reports its own state in the product HSM Server Monitoring.

| Key | Default | Meaning |
|---|---|---|
| `DatabaseStatisticsPeriodDays` | `1` | Days between computations of the database statistics sensors. |
| `TopHeaviestSensorsCount` | `10` | How many of the largest sensors the database statistics list. |
| `IsMonitoringEnabled` | `true` | Report the server's own state in HSM Server Monitoring. |

## Agent

Windows agent and Linux probe bundles downloaded from this server. Also on the Agent tab of Configuration → Settings.

| Key | Default | Meaning |
|---|---|---|
| `ExternalConnectionUrl` | empty | Agent connection URL: the address written into downloaded bundles. Empty: the address the bundle was downloaded from. |
| `AllowUntrustedCertificate` | `false` | Write allowUntrustedCertificate into new bundles, so agents accept a self-signed server certificate. |
| `EnableTopCpuProcesses` | `false` | New bundles report the top processes by CPU once a minute. |
| `AutoUpdateEnabled` | `false` | Let installed agents update themselves to the version this server offers. |

## ApiTokens

Personal API tokens for the management API and MCP.

| Key | Default | Meaning |
|---|---|---|
| `Disabled` | `false` | Emergency switch: no API token can be created, renamed or rotated. Revoking still works. |
| `MaxTokensPerUser` | `10` | Live tokens one user may hold. |
| `TokenRecordRetention` | `"30.00:00:00"` | How long records of revoked tokens are kept (d.hh:mm:ss). |
| `SecurityEventRetention` | `"30.00:00:00"` | How long token security events are kept (d.hh:mm:ss). |
| `InvalidAttemptRateLimit` | `60` | Invalid token attempts per minute before they are throttled. |

## CollectorSessions

Collector sessions: the WebSocket connections of the Windows agent, the Linux probe and collectors set to the session transport. Read at startup.

| Key | Default | Meaning |
|---|---|---|
| `MaxSessions` | `1000` | Sessions the server accepts at once. |
| `MaxSessionsPerAddress` | `20` | Sessions one client address may hold; more answer 429. |
| `HeartbeatSeconds` | `30` | Heartbeat interval. A session without any frame for three intervals is closed. 5..3600. |
| `MaxFrameBytes` | `4194304` | Largest frame of a session. |
| `MaxTableFrameBytes` | `4194304` | Largest frame of a table connection. 0 turns table connections off. |
| `MaxTableBytesInFlight` | `268435456` | Memory all table connections together may hold for frames waiting to be stored. |
| `MaxFileFrameBytes` | `4194304` | Largest frame of a file connection: one piece of a large file. |

## HistorySealing

Sealing: closed weeks of history are rewritten into a compact form. Off by default.

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Seal closed weeks. |
| `SealAfterDays` | `7` | Days after a week closes before it is sealed. 1..3650. |
| `KeepSourceRowsWeeks` | `4` | Weeks the original rows stay after a verified seal. 1..520. |
| `WorkingHoursStartUtc` | `"00:00"` | Start of the daily UTC window for sealing (HH:mm). Equal start and end: all day. |
| `WorkingHoursEndUtc` | `"00:00"` | End of that window (HH:mm). |
| `FoldMinRows` | `10000` | A sealed week with this many late rows is folded at the next pass. |
| `FoldQuietHours` | `24` | Fewer late rows are folded once their number has not changed for this long. |

## HistoryCompaction

Compaction of the history databases. Off by default.

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Compact history databases. |
| `WorkingHoursStartUtc` | `"00:00"` | Start of the daily UTC window for compaction (HH:mm). Equal start and end: all day. |
| `WorkingHoursEndUtc` | `"00:00"` | End of that window (HH:mm). |

## TableSensors

Table sensors: storage, reads and limits.

| Key | Default | Meaning |
|---|---|---|
| `MaxDecompressedBytes` | `67108864` | Largest block of rows, decompressed. |
| `MaxTables` | `65536` | Most tables in one block. |
| `MaxRows` | `8388608` | Most rows in one block. At most 16,777,216. |
| `MaxColumnsPerTable` | `64` | Most columns of one table. At most 255. |
| `MaxTableIdLength` | `1024` | Longest table id. |
| `MaxReadRows` | `1000000` | Most rows one read in blocks returns. |
| `MinFreeDiskMb` | `1024` | New rows are refused while the disk has less free space. 0 turns the check off. |
| `MaxConcurrentPuts` | `4` | Blocks stored at once. |
| `MaxTextReadRows` | `100000` | Most rows one read as CSV or JSON returns. |
| `MaxConcurrentReads` | `2` | Reads at once, shared by the API and the web UI. |
| `MaxOpenBatchDatabases` | `32` | Week databases of merged rows kept open at once. |
| `DeleteMergedBlocksAfterHours` | `24` | Hours after a merge before the merged blocks are deleted. |
| `MergeMemoryBudgetMb` | `256` | Memory one merge may use. |
| `MaxChartScanRows` | `10000000` | Rows a chart reads before it answers with the part it read. |
| `MaxDownloadRows` | `10000000` | Most rows one CSV download writes. |
| `FeedProductPeriodMinutes` | `1` | Period of a product's table feed sensors. 1..1440. |
| `FeedTablePeriodMinutes` | `5` | Period of each table sensor's Rows sensor; a multiple of the above. |
| `FeedTableSensors` | `true` | Create a Rows sensor for each table sensor. |
| `MoveSecondsPerPass` | `10` | Time per pass for moving rows after a table sensor's period changes. 1..3600. |
| `MoveMegabytesPerPass` | `256` | Data per pass for that move, in MB. |

## LargeFileArchives

Archives of large file values (such as crash dumps) handed out for download.

| Key | Default | Meaning |
|---|---|---|
| `DeflateLevel` | `1` | Compression of new archives, 0..9. 0: none. |
| `PasswordRetentionDays` | `30` | How long a replaced dump password stays readable after its last archive was re-encrypted. |
| `DownloadLogWindowMinutes` | `10` | Requests of one caller for one archive within this window count as one download. |
| `DownloadLogRetentionDays` | `365` | Download records older than this are removed. |
| `DownloadLogMaxCallers` | `10000` | Download windows kept in memory. |

## LargeFiles

Large file values: uploads and their storage.

| Key | Default | Meaning |
|---|---|---|
| `Folder` | `"LargeFiles"` | Where large files are stored; relative to the server's folder, or absolute. With Docker Compose, use HSM_LARGE_FILES in .env instead. |
| `MaxFileSizeBytes` | `68719476736` | Largest large file. |
| `MaxUploadsInProgress` | `4` | Uploads at once. 1..1024. |
| `MinFreeDiskMb` | `10240` | Free disk space a new upload must leave, besides what running uploads reserve. |
| `AbandonedUploadDays` | `7` | An unfinished upload is removed this many days after its last piece. |
| `LeaseTimeoutSeconds` | `180` | An upload without a new piece for this long is no longer in progress. |
| `MaxUploadingPartsPerProduct` | `16` | Unfinished uploads one product may hold. |

## Oidc

Single sign-on with OpenID Connect. The client secret is never in this file: set HSM_OIDC_CLIENT_SECRET in .env.

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Offer sign-in through the identity provider. |
| `Authority` | empty | The provider's issuer URL (https). |
| `ClientId` | empty | The client id of HSM at the provider. |
| `Scopes` | `"openid profile"` | Requested scopes, space-separated; must contain openid. |
| `UsernameClaim` | `"preferred_username"` | The claim that holds the HSM user name. |
| `GroupsClaim` | `"groups"` | The claim that lists the user's groups. |
| `AdminGroup` | empty | Members of this group are administrators. Empty: SSO grants no administrator rights. |
| `AutoCreateUsers` | `true` | Create an HSM user on the first SSO sign-in. New users get no roles. |
| `DisplayName` | `"SSO"` | The label of the sign-in button. |
| `SessionLifetime` | `"12:00:00"` | How long an SSO sign-in lasts (hh:mm:ss), 5 minutes to 30 days. |

---

This page is generated by `scripts/wiki-reference.py` from the server and its source code. Edit the script or the code, not this page.
