# Alert Cookbook

Ready rules for common cases. Each recipe shows the rule body for the management API
(`POST /api/v1/sensors/<SENSOR_ID>/policies`, or `.../ttl-policies` for silence rules) or MCP
(`create_sensor_policy`, `create_sensor_ttl_policy`); the same rules can be built in the web UI, see
[Value Rules](Value-Rules). Replace `<CHAT_ID>` with an id from `GET /api/v1/chats`.

## A service stopped reporting

Fire when the sensor has sent nothing for 5 minutes. Silence rule:

```json
{
  "interval": "00:05:00",
  "destination": { "mode": "Custom", "chats": ["<CHAT_ID>"] },
  "notification": { "template": "$product $path is silent" }
}
```

When values arrive again, the rule sends that the sensor is back. More: [Silence Rules](Silence-Rules).

## Only during working hours

The same, but quiet at night and at weekends. Create a schedule once (see
[Alert Schedules](Alert-Schedules)), then add its id:

```json
{
  "interval": "00:05:00",
  "scheduleId": "<SCHEDULE_ID>",
  "destination": { "mode": "Custom", "chats": ["<CHAT_ID>"] },
  "notification": { "template": "$product $path is silent" }
}
```

If the sensor is still silent when the working day starts, the rule fires then.

## A value stays too high

Fire when the queue is longer than 100 for 5 minutes in a row, not on a single spike, and remind every
30 minutes until it is fixed:

```json
{
  "conditions": [{ "property": "Value", "operation": "GreaterThan", "target": 100 }],
  "confirmationPeriod": "00:05:00",
  "destination": { "mode": "Custom", "chats": ["<CHAT_ID>"] },
  "notification": { "template": "$product $path: $value orders waiting", "repeat": "ThirtyMinutes" },
  "status": "Error"
}
```

## Any error at all

Fire whenever an error counter is above zero, and show an icon in the tree. The message goes to the
chats of the node above:

```json
{
  "conditions": [{ "property": "Value", "operation": "GreaterThan", "target": 0 }],
  "destination": { "mode": "FromParent" },
  "notification": { "template": "$product $path = $value" },
  "icon": "🔥"
}
```

## A source reports an error

Fire when the status sent with a value turns to `Error`, and send the comment the source attached.
To every chat of the folder:

```json
{
  "conditions": [{ "property": "Status", "operation": "IsChangedToError" }],
  "destination": { "mode": "AllChats" },
  "notification": { "template": "$path is $status: $comment" }
}
```

## The same rule on many machines

Fire when the CPU of any machine of `demo-shop` stays above 90% for 10 minutes, including machines
added later. This is an alert template, not a rule on one sensor: see
[Alert Templates](Alert-Templates), which has the full example.

## A value crosses a limit and comes back

Fire when the free space drops below 10, with a smoothed value so that short dips do not count:

```json
{
  "conditions": [{ "property": "EmaValue", "operation": "LessThan", "target": 10 }],
  "destination": { "mode": "Custom", "chats": ["<CHAT_ID>"] },
  "notification": { "template": "$product $path is low: $value" }
}
```

`EmaValue` needs **EMA statistics** switched on for the sensor (on its page, in edit mode).

## See also

- [How Alerts Work](How-Alerts-Work)
- [Alert Conditions](Reference-Alert-Conditions)
- [Mute](Mute)
