# HSM documentation

HSM (Hierarchical Sensor Monitoring) is a monitoring server you run yourself. Your applications and
machines send values to it over HTTPS; HSM keeps the history as a tree of sensors, shows it in a
web UI, and sends a message to Telegram, Slack or Mattermost when a value crosses your rule or stops
arriving. Scripts and AI agents manage it through the REST API or the built-in MCP server.

New here? Read [Concepts](Concepts), then follow [Tutorial: Getting Started](Tutorial-Getting-Started).

## Find your path

| You want to | Start with |
|---|---|
| Understand the words HSM uses | [Concepts](Concepts) |
| Install HSM and try its main features step by step | [Tutorial: Getting Started](Tutorial-Getting-Started) |
| Let an AI agent set HSM up | [Set Up With an AI Agent](Set-Up-With-an-AI-Agent) |

**Run the server** (administrator)

| You want to | Page |
|---|---|
| Install the server | [Install](Install) |
| Find out what is in the **Configuration** menu | [Configuration](Configuration) |
| Make it safe before others can reach it | [Security Checklist](Security-Checklist) |
| Give people access, connect single sign-on | [Users, Roles and SSO](Users-Roles-and-SSO) |
| Move to a new version, or back | [Upgrade and Roll Back](Upgrade-and-Roll-Back) |
| Back up and restore | [Backups and Restore](Backups-and-Restore) |
| Decide how long history is kept, free disk space | [Storage and Retention](Storage-and-Retention) |
| Watch the HSM server itself | [Self-Monitoring](Self-Monitoring) |
| Find out why something does not work | [Troubleshooting](Troubleshooting) |

**Send data** (developer, integrator)

| You want to | Page |
|---|---|
| Pick the right way to send data | [Choose a Source](Choose-a-Source) |
| Make a key for a source, or block one | [Access Keys](Access-Keys) |
| Watch a Windows machine | [Windows Agent](Windows-Agent) |
| Watch a Debian host | [Linux Probe](Linux-Probe) |
| Send values from a .NET application | [.NET Collector Quick Start](DotNet-Collector-Quick-Start), [Sensors](DotNet-Collector-Sensors), [Lifecycle and Diagnostics](DotNet-Collector-Lifecycle-and-Diagnostics) |
| Send values from a C++ application | [C++ Collector](Cpp-Collector) |
| Send rows with several numbers, such as quotes | [Table Sensors](Table-Sensors) |
| Collect crash dumps | [Large Files and Dumps](Large-Files-and-Dumps) |
| Search the log files of your applications in one place (not released yet) | [Product Logs](Product-Logs) |
| Name sensors well, or rename one and keep its history | [Sensor Paths, Moves and Aliases](Sensor-Paths-Moves-and-Aliases) |

**Look at data**

| You want to | Page |
|---|---|
| Find your way in the web UI | [Web UI Tour](Web-UI-Tour) |
| Set up folders and products, move or remove them | [Folders and Products](Folders-and-Products) |
| Put several sensors on one page | [Dashboards](Dashboards) |
| Show sensors in Grafana | [Grafana](Grafana) |
| Take values out as CSV or JSON | [Export History](Export-History) |

**Alerts and notifications**

| You want to | Page |
|---|---|
| Understand when and how an alert fires | [How Alerts Work](How-Alerts-Work) |
| Copy a ready rule for a common case | [Alert Cookbook](Alert-Cookbook) |
| Alert on a value, or on a sensor that went silent | [Value Rules](Value-Rules), [Silence Rules](Silence-Rules) |
| Put the same rule on many sensors | [Alert Templates](Alert-Templates) |
| Silence one sensor while you work on it | [Mute](Mute) |
| Connect Telegram, Slack or Mattermost for the messages | [Chats](Chats) |
| Define working hours, so that alerts stay quiet at night | [Alert Schedules](Alert-Schedules) |

**Automate**

| You want to | Page |
|---|---|
| Connect Claude Code, VS Code or another MCP client | [Connect an MCP Client](Connect-an-MCP-Client) |
| Create, rotate or revoke an API token | [API Tokens](API-Tokens) |
| Call the API from your own code | [Management API Guide](Management-API-Guide), [Management API](Reference-Management-API) |
| Give an AI agent ready tasks | [Agent Recipes](Agent-Recipes) |
| See who changed what, and undo it | [Journal and Rollback](Journal-and-Rollback) |

**Look something up**

| You want | Page |
|---|---|
| Every endpoint where sources send values | [Sensor API](Reference-Sensor-API) |
| Every MCP tool and its parameters | [MCP Tools](Reference-MCP-Tools) |
| Sensor types and statuses | [Sensor Types and Statuses](Reference-Sensor-Types-and-Statuses) |
| What an alert can check, and message variables | [Alert Conditions](Reference-Alert-Conditions) |
| Every server setting and its default | [Server Settings](Reference-Server-Settings) |
| Limits and defaults | [Limits and Defaults](Reference-Limits-and-Defaults) |
| Ports and addresses | [Ports and Endpoints](Reference-Ports-and-Endpoints) |
| Which versions work together | [Version Compatibility](Reference-Version-Compatibility) |
| A word you do not know | [Glossary](Reference-Glossary) |

**For contributors:** how to build HSM, test it and change this wiki is in [Contributing](Contributing).
