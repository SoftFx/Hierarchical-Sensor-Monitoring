# Tutorial: First Alert

For: anyone new to HSM · Applies to: server 3.46+ · Time: about 30 minutes

You will install HSM, send a temperature value from the command line, and get a Telegram message
when the temperature goes above 30.

**Before you start:** a host with Docker Compose 2.23.1 or newer, free ports 80 and 443, a host name
that points to the host, `curl`, and a Telegram account.

## 1. Install the server

Follow [Install](Install) up to its check.

You should see: `200` from `https://<HSM_DOMAIN>/api/sensors/testConnection`.

## 2. Secure it

Sign in at `https://<HSM_DOMAIN>` as `default` / `default`. Open **Configuration → Users**, edit the
user `default` and set a new password of 8 characters or more.

You should see: signing out and in again works only with the new password.

## 3. Create a product and copy its key

On the **Products** page, choose **Add product** and name it `tutorial`. Open
**Configuration → Access keys** and choose **copy** next to the `DefaultKey` of `tutorial`.

## 4. Send a value

```bash
curl -s -o /dev/null -w "%{http_code}\n" -X POST https://<HSM_DOMAIN>/api/sensors/double -H "Key: <ACCESS_KEY>" -H "Content-Type: application/json" -d '{"path":"room/temperature","value":21.5}'
```

You should see: `200`. On the **Home** page the product `tutorial` now has the node `room` and the
sensor `temperature` with the value 21.5.

## 5. Set up the Telegram bot

1. In Telegram, talk to [@BotFather](https://t.me/BotFather): send `/newbot`, choose a name and a
   user name that ends with `bot`, and copy the token it gives you.
2. In HSM open **Configuration → Settings**, tab **Telegram**. Fill in the bot name and the token,
   turn on sending messages and choose **Save**.

## 6. Connect your Telegram chat

1. On the **Products** page choose **Add folder**, name it `tutorial`, and add the product
   `tutorial` to it.
2. Choose the pencil next to the folder's name to open its settings, tab **Chats**, and choose
   **Add new chat → Telegram bot invite**.
3. Open the **invitation link** and press **Start** in Telegram.

You should see: the chat on the folder's **Chats** tab. **Send test Telegram message** delivers a
message to you.

## 7. Add the alert

The simplest way is the web UI: open the sensor `room/temperature`, choose the pencil next to its
name, and add an alert: **Value > 30**, send a notification to your chat.

The same with the management API, which is also what an AI agent would do:

1. Open the menu under your user name, choose **Personal tokens**, create a token, and save it in a
   file `hsm-auth.header` as one line: `Authorization: Bearer <API_TOKEN>`.
2. Find the ids of the sensor and the chat:

   ```bash
   curl -s -H @hsm-auth.header "https://<HSM_DOMAIN>/api/v1/sensors?search=temperature"
   curl -s -H @hsm-auth.header https://<HSM_DOMAIN>/api/v1/chats
   ```

3. Create the rule:

   ```bash
   curl -s -X POST -H @hsm-auth.header -H "Content-Type: application/json" https://<HSM_DOMAIN>/api/v1/sensors/<SENSOR_ID>/policies -d '{"conditions":[{"property":"Value","operation":"GreaterThan","target":30}],"destination":{"mode":"Custom","chats":["<CHAT_ID>"]},"notification":{"template":"$product $path = $value"},"status":"Error"}'
   ```

You should see: the rule under **Alerts** on the sensor page.

## 8. Make it fire

```bash
curl -s -o /dev/null -w "%{http_code}\n" -X POST https://<HSM_DOMAIN>/api/sensors/double -H "Key: <ACCESS_KEY>" -H "Content-Type: application/json" -d '{"path":"room/temperature","value":35}'
```

You should see: the sensor turns red, and within about a minute a Telegram message with the product,
the path and the value. A chat collects messages for 60 seconds by default and sends them together.

## Clean up

Delete `hsm-auth.header`, and revoke the token under **Personal tokens** if you do not need it.

## What next

- [How Alerts Work](How-Alerts-Work): conditions, silence rules, repeats, schedules.
- [Choose a Source](Choose-a-Source): send real data instead of `curl`.
- [Connect an MCP Client](Connect-an-MCP-Client): let an AI agent do steps 3 to 7.
