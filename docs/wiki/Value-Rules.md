# Value Rules

A value rule watches the values of one sensor: when its conditions are true, it sends a message,
shows an icon, or marks the sensor as an error. This page shows how to make one in the web UI and
through the management API. How rules behave: [How Alerts Work](How-Alerts-Work).

**Before you start:** the sensor exists (it appears after its first value), and you are a Manager of
its product. To send messages, a chat is connected to the product's folder: see [Chats](Chats).

## In the web UI

1. Open the sensor on the **Home** page and choose the pencil next to its name.
2. Under **Alerts**, choose **Add**. A new rule appears; it starts as an inactivity rule.
3. In **If**, choose the property, for example **Value**, then the operation and the value to compare
   with. **Add new condition** (the plus at the end of the line) adds another condition, joined by
   **and** or **or**.
4. In **then**, choose what happens:
   - **send notification**: edit the message, and choose the chats after **to**;
   - **show icon**: pick the icon;
   - **set Error status**.

   The plus at the end of the line adds another action.
5. Optional: **schedule** limits the rule to working hours (see [Alert Schedules](Alert-Schedules)),
   and the calendar icon next to the chats sets how often a firing rule repeats its message.
6. Choose **Save**.

Check: the rule appears under **Alerts** on the sensor's page as a sentence, for example
"If Value > 100 then send notification … to ops-team".

## Through the management API or MCP

`POST /api/v1/sensors/{id}/policies`, or the MCP tool `create_sensor_policy`, with the same parts:

```json
{
  "conditions": [{ "property": "Value", "operation": "GreaterThan", "target": 100 }],
  "confirmationPeriod": "00:05:00",
  "destination": { "mode": "Custom", "chats": ["<CHAT_ID>"] },
  "notification": { "template": "$product $path: $value orders waiting", "repeat": "ThirtyMinutes" },
  "status": "Error",
  "icon": "⚠"
}
```

| Field | Meaning |
|---|---|
| `conditions` | 1 to 10. `combination` (`And` or `Or`) joins a condition to the one before it. |
| `confirmationPeriod` | The conditions must stay true this long before the rule fires. Omit to fire at once. |
| `destination.mode` | `Custom` (the `chats` you list), `FromParent`, `AllChats` (every chat of the folder) or `Empty`. |
| `notification.template` | The message; variables such as `$value` are listed in [Alert Conditions](Reference-Alert-Conditions). |
| `notification.repeat` | How often a firing rule sends again: `Immediately` (default), `FiveMinutes`, `TenMinutes`, `FifteenMinutes`, `ThirtyMinutes`, `Hourly`, `Daily`, `Weekly`. |
| `status` | `Error` marks the sensor red while the rule fires. |
| `icon` | Shown on the sensor and its nodes while the rule fires. |
| `scheduleId` | Working hours, from [Alert Schedules](Alert-Schedules). |
| `isDisabled` | Keep the rule without firing. |

A rule needs at least one of `notification`, `status` and `icon`. Which properties and operations a
sensor type allows: [Alert Conditions](Reference-Alert-Conditions).

To change a rule, list them with `GET /api/v1/sensors/{id}/policies` (MCP: `list_sensor_policies`),
then `PATCH` the one you want with its full new content, or `DELETE` it.

## Rules made by a template

A rule that an [alert template](Alert-Templates) made can only be switched on or off on the sensor.
Change it in the template.

## See also

- [How Alerts Work](How-Alerts-Work)
- [Alert Cookbook](Alert-Cookbook)
- [Silence Rules](Silence-Rules)
