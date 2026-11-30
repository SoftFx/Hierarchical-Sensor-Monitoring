# How Alerts Work

An alert is a rule on one sensor. HSM checks it on every new value. When its conditions are true, it
can send a message to chats, show an icon on the sensor and set the sensor's status to `Error`. A
silence rule is checked by time instead: it fires when no value arrives for longer than its interval.

## What a rule is made of

| Part | Meaning | Example |
|---|---|---|
| Conditions | 1 to 10 checks on the new value, joined by AND or OR, checked top to bottom | Value > 500 |
| Confirmation period | The conditions must stay true this long before the rule fires | 5 minutes |
| Message | A template with variables | `$product $path = $value is too slow` |
| Destination | The chats that get the message | the chat `ops-team` |
| Repeat | How often a still-firing rule sends again | every 30 minutes |
| Icon | Shown on the sensor and its nodes while the rule fires | ⚠ |
| Status | `Error` turns the sensor red while the rule fires | Error |
| Schedule | Working hours: outside them the rule stays quiet | weekdays 9–18 |

A rule needs at least one effect: a message, an icon or a status.

## What a condition can check

| Property | Sensor types | Operations |
|---|---|---|
| Status | all | is Ok, is Error, is changed, changed to Ok, changed to Error |
| Comment | all | equal, not equal, contains, starts with, ends with, is changed |
| New data | all | received a new value |
| Value | integer, double, rate, enum, time span, version, string | numbers: `<`, `<=`, `>`, `>=`, `=`, `≠`; text and version: equal, not equal, contains, starts with, ends with |
| Length | string | as for numbers |
| Original size | file | as for numbers |
| Min, Max, Mean, Count, First value, Last value | bar | as for numbers |
| EMA of a value | integer, double, rate, bar | as for numbers: a smoothed value, less jumpy than the raw one |
| Inactivity period | all | no value for the given time: this is the silence rule |

A boolean sensor has no Value condition: watch its status, its comment or new data. The web editor
and the API offer only the properties that fit the sensor type.

## When a rule sends

1. A value arrives and the conditions become true.
2. If a confirmation period is set, HSM waits. If the conditions turn false before it ends, nothing
   is sent.
3. The rule fires: the icon and the status change, and the message goes to the destination.
4. While the conditions stay true, the message is repeated by the rule's repeat setting.
5. When a value makes the conditions false again, the icon and status return.

Messages to one chat are collected and sent together, every 60 seconds by default. The delay is a
setting of the chat.

## Silence rules

A silence rule (TTL in the API) fires when a sensor sends nothing for longer than its interval.
When the sensor sends again, the rule sends an Ok message. A silence rule is set on a sensor; a
product or a node holds an inactivity period that a sensor's silence rule can inherit.

With a schedule, a silence rule stays quiet outside working hours. If the sensor is still silent
when the next working window opens, the rule fires then.

## Where rules come from

| Way | Use it when |
|---|---|
| A rule on one sensor | One sensor needs its own rule. Web UI: open the sensor and choose the pencil next to its name. |
| An alert template | Many sensors need the same rule. A template matches sensors by path in the products of a folder, and applies its rules to each of them, new sensors included. A rule made by a template can only be switched on or off on the sensor. |
| The management API or MCP | A script or an AI agent manages the rules. |

## Destination

| Mode | Sends to |
|---|---|
| Custom | The chats you choose |
| From parent | The chats of the node or product above, up to the folder's default chats |
| All chats | Every chat of the product's folder |
| Empty | Nobody: the rule only changes the icon or status |

A chat can be chosen if it is connected to the product's folder, or connected to no folder at all.
See [Chats](Chats).

## Quieting a sensor

- **Mute** a sensor to stop its messages for a while or until you unmute it. Its values keep
  arriving and are stored.
- **Disable** a rule to keep it without firing.
- Give a rule a **schedule** to keep it quiet outside working hours.

## Message variables

A message is a template: `$product`, `$path` and `$value` are replaced by the product, the sensor's
path and the value. The editor lists every variable it supports.

## See also

- [Value Rules](Value-Rules), [Silence Rules](Silence-Rules), [Alert Templates](Alert-Templates)
- [Alert Schedules](Alert-Schedules), [Mute](Mute), [Alert Cookbook](Alert-Cookbook)
- [Chats](Chats)
- [Tutorial: Getting Started](Tutorial-Getting-Started)
- [Concepts](Concepts)
