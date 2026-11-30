# Alert Templates

An alert template defines rules once and puts them on every matching sensor of a folder's
products, including sensors that appear later. Use it when many sensors need the same rule, such as
"CPU above 90%" on every machine.

**Before you start:** the products are in a folder (**Products → Add folder**), and you may change
that folder. Chats for the messages are connected to the folder: see [Chats](Chats).

## What a template is made of

| Part | Meaning |
|---|---|
| Folder | The template works on the products of this folder only. |
| Type | The sensor type it matches, or **Any**. Table sensors have no alerts. |
| Paths | One or more patterns of full sensor paths, product name first, such as `demo-shop/*/cpu`. |
| Alerts | Value rules and silence rules, built as in [Value Rules](Value-Rules). |
| Name | Unique on the server. |

## Path patterns

A pattern is compared with the sensor's whole path, from the product name to the sensor name.

| Pattern | Matches | Does not match |
|---|---|---|
| `demo-shop/*/cpu` | `demo-shop/web-01/cpu`, `demo-shop/web-02/cpu` | `demo-shop/eu/web-01/cpu` |
| `demo-shop/web-*/cpu` | `demo-shop/web-01/cpu` | `demo-shop/db-01/cpu` |
| `*/*/cpu` | a `cpu` sensor one node below any product of the folder | `cpu` at other depths |

`*` stands for any characters within one level: it never crosses `/`. There is no pattern for "any
depth": write one pattern per depth. Keep to letters, digits, `-`, `_` and `*` in patterns; a `.`
matches any character.

## In the web UI

1. **Alerts → Alert Templates → Add Template**, or right-click a sensor in the tree and choose
   **Add alert template...**.
2. Choose the **Folder** and the **Type**, add one or more paths with **Add path**, and a **Name**.
3. Under **Alerts**, choose **Add** and build the rule.
4. Choose **Create**.

Check: the **Affected Sensors** column of **Alert Templates** shows how many sensors got the rules.

## Through the management API or MCP

`POST /api/v1/alertTemplates`, or the MCP tool `create_alert_template`. The template's body uses
numbers for its enums; MCP clients get the full table in the tool's description, the management API
in `/api/swagger`. Example: double sensors called `cpu` one level below the product `demo-shop`;
alert when the value stays above 90 for 10 minutes:

```json
{
  "name": "CPU high",
  "folderId": "<FOLDER_ID>",
  "sensorType": 2,
  "paths": ["demo-shop/*/cpu"],
  "policies": [{
    "conditions": [{ "property": 20, "operation": 2, "target": { "type": 0, "value": "90" } }],
    "confirmationPeriod": 6000000000,
    "destination": { "chats": { "<CHAT_ID>": "ops-team" } },
    "template": "$product $path = $value",
    "sensorStatus": 1
  }],
  "ttlPolicies": [],
  "ttls": []
}
```

Here `property` 20 is Value, `operation` 2 is greater than, `sensorType` 2 is Double,
`sensorStatus` 1 is Error, and `confirmationPeriod` is in 100-nanosecond ticks (6,000,000,000 is 10
minutes). `GET /api/v1/folders` gives the folder id, `GET /api/v1/chats` the chat id.

The answer lists `warnings` when a pattern matched no sensor, or a sensor refused a rule.

## Changing and deleting

- Changing a template changes its rules on every matching sensor.
- On a sensor, a rule from a template can only be switched on or off.
- Deleting a template removes its rules from all sensors.

## See also

- [Value Rules](Value-Rules)
- [Silence Rules](Silence-Rules)
- [Alert Conditions](Reference-Alert-Conditions)
