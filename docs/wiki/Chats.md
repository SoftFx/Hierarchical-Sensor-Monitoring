# Chats

A chat is where alert messages go: a Telegram chat, a Slack channel or a Mattermost channel. It is not
part of an alert: you connect a chat once, and many alerts can send to it. One HSM chat can carry all
three channels at once. Chats are connected to folders, and an alert can send to a chat of
its product's folder, or to a chat connected to no folder at all.

**Before you start:** an administrator account for the Telegram bot and for webhooks; a folder that
contains the product (**Products → Add folder**).

## Telegram

**Once per server: the bot** (administrator)

1. In Telegram, talk to [@BotFather](https://t.me/BotFather): send `/newbot`, choose a name and a user
   name that ends with `bot`, and copy the token it gives you.
2. In HSM open **Configuration → Settings**, tab **Telegram**. Fill in **Bot name** and **Bot
   token**, turn on **Enable messages** (a new server has it off) and choose **Save**.

Check: **Current Bot Status** on the tab shows `Running`. If it shows `Stopped`, choose **Restart
Telegram Bot**.

**Per chat**

1. On the **Products** page, choose the pencil next to the folder's name, tab **Chats**, and choose
   **Add new chat → Telegram bot invite**.
2. For a direct chat: open the **invitation link** and press **Start**.
3. For a group: create the group in Telegram, add the bot to it, give the bot admin rights, and send
   the message HSM copied to your clipboard into the group.

Check: the chat appears on the folder's **Chats** tab; **Send test Telegram message** delivers a
message.

An AI agent can do the HSM part over the API: `create_chat`, then `create_chat_telegram_invitation`. It can
read the steps for you from the server: `get_chat_setup_guide`.
The invitation is valid for 10 minutes, and a person still has to press **Start** or send the
command in Telegram.

## Slack and Mattermost

1. Create an incoming webhook in Slack or Mattermost for the channel, and copy its URL. The URL is a
   secret: anyone who has it can post to the channel.
2. Open the folder's settings, tab **Chats**, and choose **Add new chat → Slack / Mattermost
   webhook**, or open an existing chat under **Configuration → Chats** and fill in **Slack Webhook
   URL** or **Mattermost Webhook URL**.
3. Choose **Save**.

Check: **Send test Slack message** or **Send test Mattermost message** delivers a message to the
channel. HSM never shows a saved webhook URL again.

## Chat settings

| Setting | Meaning |
|---|---|
| **Enable messages** | Switch the chat's messages off without removing it |
| **Messages delay** | Messages are collected and sent together this often. Default 60 seconds; 0 sends each at once; at most one day |
| Connected folders | The folders whose products can send to this chat. A chat with no folder can be used by every product; only an administrator can change it |

## Sending alerts to a chat

In an alert, choose the chat as its destination. Or make it one of the folder's default chats and
let alerts use the destination **From parent**. See [How Alerts Work](How-Alerts-Work).

## If it fails

| Symptom | What to do |
|---|---|
| The invitation does nothing | The bot must be running. It expires after 10 minutes in the API, sooner in the web UI: make a new one. |
| A test message fails | The test shows the error the messenger returned. For webhooks, check the URL; for Telegram, check that the bot is still in the group. |
| Messages come late | They are collected for the time in **Messages delay**. Lower it on the chat. |
| No messages from one sensor | See [Troubleshooting](Troubleshooting#alerts-and-messages). |

## See also

- [How Alerts Work](How-Alerts-Work)
- [Tutorial: Getting Started](Tutorial-Getting-Started)
