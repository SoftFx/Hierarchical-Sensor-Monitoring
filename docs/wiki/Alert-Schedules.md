# Alert Schedules

An alert schedule is a set of working hours. It is not part of an alert: an administrator makes a
schedule once, and any number of rules can use it. A rule with a schedule fires only inside its hours,
so a service that is switched off at night does not wake anyone.

## Make a schedule

**In the web UI:** **Alerts → Alert Schedules → Add Schedule**. Give it a name, a time zone, and the
schedule itself as YAML. The form starts with an example.

**Through the management API or MCP** (administrator token): `POST /api/v1/alertSchedules`, or the
MCP tool `create_alert_schedule`:

```json
{
  "name": "Office hours",
  "timezone": "Europe/Berlin",
  "schedule": "daySchedules:\n  - days: [mon, tue, wed, thu, fri]\n    windows:\n      - { start: \"09:00\", end: \"18:00\" }\n"
}
```

The name is unique on the server. The time zone is an IANA name such as `Europe/Berlin` or a Windows
name such as `Eastern Standard Time`.

## The schedule YAML

```yaml
daySchedules:
  - days: [mon, tue, wed, thu, fri]
    windows:
      - { start: "09:00", end: "13:00" }
      - { start: "14:00", end: "18:00" }
  - days: [sat]
    windows:
      - { start: "10:00", end: "14:00" }
disabledDates: ["2026-12-25", "2026-12-26"]
overrides:
  enabledDates: ["2026-12-24"]
  customScheduleDates:
    - date: "2026-12-31"
      windows:
        - { start: "09:00", end: "12:00" }
```

| Key | Meaning |
|---|---|
| `daySchedules` | Required. Each entry has `days` (`mon` … `sun`, or full English names) and `windows`. |
| `windows` | `start` and `end` as `HH:mm`. Windows of one entry must not overlap and last at least a minute. A window to the end of the day ends at `1.00:00`; `24:00` is not accepted. |
| `disabledDates` | Dates (`yyyy-MM-dd`) with no working time at all, such as holidays. |
| `overrides.enabledDates` | Dates that keep their weekday's hours although they are in `disabledDates`. |
| `overrides.customScheduleDates` | Dates with their own `windows`, or with `scheduleType`: the `id` of a `daySchedules` entry, or a day name to borrow that day's hours. |

A date cannot be both in `enabledDates` and in `customScheduleDates`. The server checks the YAML when
you save, and names the problem.

## Use a schedule

- **Web UI:** in a rule, set **schedule is** to the schedule's name.
- **API or MCP:** set `scheduleId` in the rule.
- **Template:** set it in the template's rule, see [Alert Templates](Alert-Templates).

## How a rule behaves outside working hours

- A value rule ignores values whose time falls outside the hours, also when they arrive later.
- A silence rule stays quiet. If the sensor is still silent when the next window opens, it fires
  then.
- The schedule's page lists the sensors whose rules use it.

## Delete a schedule

Rules that use it are detached first, then the schedule is removed. Those rules then work at any
time.

## See also

- [How Alerts Work](How-Alerts-Work)
- [Value Rules](Value-Rules)
- [Silence Rules](Silence-Rules)
