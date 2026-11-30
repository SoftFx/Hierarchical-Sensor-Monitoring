# Silence Rules

A silence rule fires when a sensor sends nothing for longer than its interval: the service stopped,
the machine is off, the network is down. When values arrive again, it sends that the sensor is back.
In the API a silence rule is a TTL policy, and its interval is the TTL.

**Before you start:** the sensor exists, and you are a Manager of its product. To send messages, a
chat is connected to the product's folder: see [Chats](Chats).

## In the web UI

1. Open the sensor on the **Home** page and choose the pencil next to its name.
2. Under **Alerts**, choose **Add**. A new rule starts as **Inactivity Period**: this is the silence
   rule.
3. Choose the interval: from 1 minute to 1 month, **Custom**, or **From parent** to use the interval
   set above the sensor.
4. In **then**, choose what happens, as for a value rule: send a notification, show an icon, set the
   Error status.
5. Choose **Save**.

## Through the management API or MCP

`POST /api/v1/sensors/{id}/ttl-policies`, or the MCP tool `create_sensor_ttl_policy`:

```json
{
  "interval": "00:05:00",
  "destination": { "mode": "Custom", "chats": ["<CHAT_ID>"] },
  "notification": { "template": "$product $path is silent" }
}
```

| Field | Meaning |
|---|---|
| `interval` | How long without a value, at least 1 minute (`hh:mm:ss`, or `d.hh:mm:ss`). |
| `inherit` | `true` instead of `interval`: use the inactivity period set on the node or product above. |
| `destination`, `notification`, `status`, `icon`, `scheduleId` | As for a [value rule](Value-Rules). |

## What you see when it fires

- The message goes to the destination; it repeats by the rule's repeat setting.
- The sensor's history gets a line `#Timeout` that marks when it went silent.
- With `status` `Error`, the sensor is marked as an error while the rule fires.

## With working hours

Give the rule an [alert schedule](Alert-Schedules). Outside working hours it stays quiet; if the
sensor is still silent when the next window opens, it fires then. A sensor that goes quiet at the end
of the working day by design does not raise an alert overnight.

## Inherited intervals

Each sensor needs its own silence rule: a rule on a product or a node does not watch the sensors
below it. What can be inherited is the interval:

- a product or a node holds an **Inactivity Period** (on its page, in edit mode), and a folder holds
  **Time to sensors live** (folder settings, tab **Settings**);
- a sensor's silence rule set to **From parent** (`inherit: true` in the API) takes its interval from
  the nearest of these above it.

To put a silence rule on many sensors at once, including ones added later, use an
[alert template](Alert-Templates) with a silence rule.

## See also

- [How Alerts Work](How-Alerts-Work)
- [Alert Cookbook](Alert-Cookbook)
- [Alert Templates](Alert-Templates): silence rules for many sensors at once
