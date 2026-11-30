# HSM documentation

For: everyone · Applies to: server 3.46+

HSM (Hierarchical Sensor Monitoring) is a monitoring server you run yourself. Your applications and
machines send values to it over HTTPS; HSM keeps the history as a tree of sensors, shows it in a
web UI, and sends a message to Telegram, Slack or Mattermost when a value crosses your rule or stops
arriving. Scripts and AI agents manage it through the REST API or the built-in MCP server.

New here? Read [Concepts](Concepts), then follow [Tutorial: First Alert](Tutorial-First-Alert).

## Find your path

| You want to | Start with |
|---|---|
| Understand the words HSM uses | [Concepts](Concepts) |
| Get from nothing to a first alert | [Tutorial: First Alert](Tutorial-First-Alert) |
| Let an AI agent set HSM up | [AGENT-SETUP.md](https://raw.githubusercontent.com/SoftFx/Hierarchical-Sensor-Monitoring/master/AGENT-SETUP.md) |

**Run the server** (administrator)

| You want to | Page |
|---|---|
| Install the server | [Install](Install) |
| Make it safe before others can reach it | [Security Checklist](Security-Checklist) |
| Find out why something does not work | [Troubleshooting](Troubleshooting) |

**Send data** (developer, integrator)

| You want to | Page |
|---|---|
| Pick the right way to send data | [Choose a Source](Choose-a-Source) |
| Watch a Windows machine | [Windows Agent](Windows-Agent) |
| Watch a Debian host | [Linux Probe](Linux-Probe) |
| Send values from a .NET application | [.NET Collector Quick Start](DotNet-Collector-Quick-Start) |

**Get alerts**

| You want to | Page |
|---|---|
| Understand when and how an alert fires | [How Alerts Work](How-Alerts-Work) |
| Receive alerts in Telegram, Slack or Mattermost | [Chats](Chats) |

**Automate**

| You want to | Page |
|---|---|
| Connect Claude Code, VS Code or another MCP client | [Connect an MCP Client](Connect-an-MCP-Client) |
| Call the API from your own code | `https://<HSM_DOMAIN>/api/swagger` on your server |

## How these pages are written

- Every page answers one question, and the answer comes first.
- Every step says what you should see, and every task ends with a check.
- `<HSM_DOMAIN>`, `<ACCESS_KEY>` and similar words in angle brackets are placeholders: replace them
  with your own values.
- Steps marked **USER** must be done by a person, not by an AI agent.
- Each page states the server version it was checked against.
