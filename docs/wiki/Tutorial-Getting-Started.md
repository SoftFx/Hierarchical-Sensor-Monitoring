# Tutorial: Getting Started

This tutorial walks through the main features of HSM in order: you install the server, send values,
read their history, get a Telegram message when a value is too high and when a sensor goes silent,
mute a sensor, and connect an AI agent. Each step builds on the one before.

**Before you start:** a host for the server (see [Install](Install) for what it needs), `curl`, and
a Telegram account.

## 1. Install the server

Choose one way. Both end with a running server and your own administrator password.

- **Let your AI agent do it.** Paste this to any agent that can read web pages and run commands:

  ```text
  Set up HSM monitoring for me: https://github.com/SoftFx/Hierarchical-Sensor-Monitoring
  Follow https://raw.githubusercontent.com/SoftFx/Hierarchical-Sensor-Monitoring/master/AGENT-SETUP.md
  Ask me what you need before you change anything.
  ```

  The agent asks you for the host name and the certificate mode, installs the server, and stops
  when you need to change the default password.

- **Do it by hand.** Follow [Install](Install), then the first item of the
  [Security Checklist](Security-Checklist).

You should see: `200` from

```bash
curl -s -o /dev/null -w "%{http_code}\n" https://<HSM_DOMAIN>/api/sensors/testConnection
```

and the web UI at `https://<HSM_DOMAIN>` lets you in with your new password, not with `default`.

## 2. Create a product and copy its key

A product holds the sensors of one application or machine; an access key lets a source send to it.
See [Concepts](Concepts).

On the **Products** page, choose **Add product** and name it `tutorial`. Open
**Configuration → Access keys** and choose **copy** next to the `DefaultKey` of `tutorial`.

## 3. Send values

```bash
curl -s -o /dev/null -w "%{http_code}\n" -X POST https://<HSM_DOMAIN>/api/sensors/double -H "Key: <ACCESS_KEY>" -H "Content-Type: application/json" -d '{"path":"room/temperature","value":21.5}'
curl -s -o /dev/null -w "%{http_code}\n" -X POST https://<HSM_DOMAIN>/api/sensors/string -H "Key: <ACCESS_KEY>" -H "Content-Type: application/json" -d '{"path":"room/last_event","value":"window opened"}'
```

You should see: `200` twice. On the **Home** page the product `tutorial` has the node `room` with
the sensors `temperature` and `last_event`. The path you sent became the tree.

## 4. Read the history

Send a few more temperatures, for example 22, 23.5 and 22.8, with the first command. Then open the
sensor `room/temperature` on the **Home** page.

You should see: the values on the **Graph** tab, and each value with its time on the **Table** tab.

## 5. Connect a real source (optional)

`curl` stands in for a real source in this tutorial. When you want real data, pick a source in
[Choose a Source](Choose-a-Source): the Windows agent or the Linux probe for a machine, a collector
library for your own application. You can come back to this later.

## 6. Connect a Telegram chat

Messages go to chats, and chats are connected to folders.

1. In Telegram, talk to [@BotFather](https://t.me/BotFather): send `/newbot`, choose a name and a
   user name that ends with `bot`, and copy the token it gives you.
2. In HSM open **Configuration → Settings**, tab **Telegram**. Fill in the bot name and the token,
   turn on sending messages and choose **Save**.
3. On the **Products** page choose **Add folder**, name it `tutorial`, and add the product
   `tutorial` to it.
4. Choose the pencil next to the folder's name to open its settings, tab **Chats**, and choose
   **Add new chat → Telegram bot invite**. Open the **invitation link** and press **Start** in
   Telegram.

You should see: the chat on the folder's **Chats** tab; **Send test Telegram message** delivers a
message to you. Slack and Mattermost work the same way: see [Chats](Chats).

## 7. Create an API token

The next steps use the management API: they are exact, and they are what a script or an AI agent
would do. You can also make the same changes on the sensor's page in the web UI.

Open the menu under your user name, choose **Personal tokens**, create a token, and save it in a file
`hsm-auth.header` as one line:

```text
Authorization: Bearer <API_TOKEN>
```

Then find the ids of the sensor and the chat:

```bash
curl -s -H @hsm-auth.header "https://<HSM_DOMAIN>/api/v1/sensors?search=temperature"
curl -s -H @hsm-auth.header https://<HSM_DOMAIN>/api/v1/chats
```

## 8. Get a message when a value is too high

Create a rule: when the temperature is above 30, send a message and mark the sensor as an error.

```bash
curl -s -X POST -H @hsm-auth.header -H "Content-Type: application/json" https://<HSM_DOMAIN>/api/v1/sensors/<SENSOR_ID>/policies -d '{"conditions":[{"property":"Value","operation":"GreaterThan","target":30}],"destination":{"mode":"Custom","chats":["<CHAT_ID>"]},"notification":{"template":"$product $path = $value"},"status":"Error"}'
```

Now send 35 with the command from step 3.

You should see: the sensor turns red, and within about a minute a Telegram message with the product,
the path and the value. A chat collects messages for 60 seconds by default and sends them together.
Send 22 again, and the sensor turns back to normal.

## 9. Get a message when a sensor goes silent

A silence rule fires when a sensor sends nothing for longer than its interval.

```bash
curl -s -X POST -H @hsm-auth.header -H "Content-Type: application/json" https://<HSM_DOMAIN>/api/v1/sensors/<SENSOR_ID>/ttl-policies -d '{"interval":"00:01:00","destination":{"mode":"Custom","chats":["<CHAT_ID>"]},"notification":{"template":"$product $path is silent"}}'
```

Send nothing for two minutes.

You should see: a Telegram message that the sensor is silent, and in the sensor's history a line
`#Timeout` that marks when it went silent. Send a value again, and a message tells you it is back.

## 10. Mute a sensor

Muting stops a sensor's messages while you work on it; its values are still stored.

```bash
curl -s -o /dev/null -w "%{http_code}\n" -X POST -H @hsm-auth.header https://<HSM_DOMAIN>/api/v1/sensors/<SENSOR_ID>/mute
curl -s -o /dev/null -w "%{http_code}\n" -X DELETE -H @hsm-auth.header https://<HSM_DOMAIN>/api/v1/sensors/<SENSOR_ID>/mute
```

The first command mutes the sensor until you unmute it; the second unmutes it. To mute until a
moment, send `{"until":"<UTC time, ISO 8601>"}` with the first one.

## 11. Let an AI agent work with HSM

The token from step 7 also connects an AI agent through MCP. Follow
[Connect an MCP Client](Connect-an-MCP-Client), then ask the agent: "What happened to the
`tutorial` product today?" It reads the sensors and their history, and can change rules for you.

## Clean up

The silence rule keeps reporting the sensor as silent once you stop sending. When you are done:

- delete the product `tutorial` on the **Products** page, and the folder `tutorial` if you do not need
  it;
- delete `hsm-auth.header`, and revoke the token under **Personal tokens** if you no longer need it.

## What next

- [How Alerts Work](How-Alerts-Work): conditions, confirmation, repeats, schedules, templates.
- [Choose a Source](Choose-a-Source): send real data.
- [Troubleshooting](Troubleshooting): when something does not work.
