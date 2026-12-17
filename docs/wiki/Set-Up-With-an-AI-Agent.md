# Set Up With an AI Agent

An AI agent that can run commands can install HSM and connect your first machine or application. You
decide, enter the secrets yourself, and confirm the result. To do it by hand instead, follow the
[tutorial](Tutorial-Getting-Started).

**Before you start:**

- an AI agent that can read web pages and run commands, such as Claude Code;
- a host with Docker and Docker Compose 2.23.1 or newer. If Docker is missing, the agent helps you
  install it. The agent needs shell access to the host, or you run its commands there;
- a host name for the server, such as `hsm.example.com`, that points to the host. For a test, a name
  inside your network or an IP address is enough: say that it is a test;
- an account in Telegram, Slack or Mattermost, where the alerts should go.

## Start

Give the agent this text:

```text
Set up HSM monitoring for me: https://github.com/SoftFx/Hierarchical-Sensor-Monitoring
Follow https://raw.githubusercontent.com/SoftFx/Hierarchical-Sensor-Monitoring/master/AGENT-SETUP.md
Ask me what you need before you change anything.
```

## Who does what

| Step | The agent | You |
|---|---|---|
| 1. Plan | Asks where the server runs, and how it gets its certificate or that it is a test | Answer |
| 2. Server | Checks the host, writes `.env`, starts the containers, checks the address | Run the commands that need your `sudo` password; write the DNS token into `.env`, if one is needed |
| 3. Password | Waits | Sign in as `default` / `default` and **change the password at once** |
| 4. Token | Starts a small helper that asks you for the token | Create the token under **Personal tokens** and paste it into the helper, not into the chat |
| 5. First value | Creates a product and an access key, sends a value, reads it back | |
| 6. Sources | Asks what to monitor, installs the agent on a machine, or adds the collector to your application | Allow the download and the installation |
| 7. Alerts | Asks where alerts go, creates the chat and the rules, sends a test message | Create the Telegram bot or the webhook, accept the invitation, confirm that the message arrived |
| 8. Report | Lists what it created, what it checked and how to undo it | Read it |

## Keep the secrets out of the chat

The agent needs a token to work, but it does not need to see it. Never paste a password, a token or a
webhook address into the conversation. If the agent asks for it, tell it to use the helper
`ask-secret`, as its instructions say: the helper hides what you type and saves it in a file only you
can read.

## Check

Ask the agent to show the sensors it has connected, then look yourself:

- the sensors are in the tree on **Home** and have fresh values;
- the test message is in your chat;
- **Configuration → Journal** shows what the agent created, under your name.

## Afterwards

The same agent can look after HSM later: explain an alert, add rules, find out which machine is
silent. Connect it with [MCP](Connect-an-MCP-Client), and see what to ask in
[Agent Recipes](Agent-Recipes).

- A token has all the rights of its owner. For daily work create a user with a role only on the
  products it needs, and a token of that user.
- When you are done, revoke the token under **Personal tokens**.

## If it fails

| Symptom | What to do |
|---|---|
| The agent cannot open the address with the instructions | Download `AGENT-SETUP.md` and give it the file. |
| The helper's window has closed before you pasted the token | Ask the agent to start it again. |
| The agent says that a check failed | It should show you the exact output. Compare it with [Troubleshooting](Troubleshooting). |

## See also

- [Tutorial: Getting Started](Tutorial-Getting-Started)
- [API Tokens](API-Tokens)
