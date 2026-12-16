# Sensor Paths, Moves and Aliases

A sensor is identified by its path, and the path comes from the source. Choose paths that stay true
for years; when one has to change, **move** the sensor instead of starting a new one, and the history,
the settings and the alerts move with it.

## Choose good paths

A path is up to 10 parts separated by `/`. The last part is the sensor's name:

```text
web-01/orders/queue_length
```

- **Go from large to small:** machine, module, part, value.
- **Put only lasting things into a path.** A version, a date, a process id or an order number creates a
  new sensor each time. Put those into the comment of the value.
- **Use the same structure everywhere.** Then one [alert template](Alert-Templates) covers
  `*/orders/queue_length` on all machines.
- **Let the collector build the beginning.** With `ComputerName` and `Module` set, your code only says
  `queue_length`.
- Capital letters matter: `CPU` and `cpu` are two sensors. `.computer`, `.module` and `.tables` are
  used by HSM itself.

## Move a sensor

In the tree, open the context menu of the sensor and choose **Move sensor...**. Enter the new path,
choose **Preview** to see what will happen, then **Move**. To move several at once, select them
first. You need to be a Manager of both products when you move to another one.

- History, settings, alerts and journal move with the sensor. Its id stays the same, so dashboards and
  links keep working.
- Settings taken **From parent** now come from the new parent, and alert templates are applied by the
  new path. The preview lists both.
- **The old path becomes an alias**: sources that still send to the old path reach the moved sensor.
  You can update them later.
- Only sensors can be moved, not nodes. Select all sensors of the node; an empty node disappears by
  itself. Table sensors cannot be moved.

To undo a move, move the sensor back.

**Over the API** it is `POST /api/v1/sensors/move`, with an
[API token](API-Tokens#put-the-token-into-a-header-file); in MCP the tool `move_sensors`. Make a dry run
first; in the REST API the header `X-HSM-Dry-Run` asks for one. A field `dryRun` in the body is ignored,
and the sensor would really move.

```bash
curl -s -X POST https://<HSM_DOMAIN>/api/v1/sensors/move -H "X-HSM-Dry-Run: true" -H @hsm-auth.header -H "Content-Type: application/json" -d '{"sensors":["<SENSOR_ID>"],"product":"<PRODUCT_ID>","path":"web-01/orders/queue_length"}'
```

You should see what the move would do for each sensor: its new path, the nodes it creates, the alert
templates and the settings that change. Send the same request without the header to do it.

## When the new path is already taken

Often a new version of the application has already created a sensor on the new path. Then tick the box
about merging in the dialog (`"onConflict":"merge"` in the API): the moved sensor takes over the other
one's history, and the other one is removed with its settings. Both must have the same type. **A merge
cannot be undone.**

## Let the application move its own sensors

When you rename a sensor in code, name its old path there too. At the next start the collector asks
the server to move it, on every installation:

```csharp
var queue = collector.CreateIntSensor("orders/queue_length", new InstantSensorOptions
{
    PreviousPaths = new() { "web-01/shop/queue" },
});
```

Write the old path in full, as the tree shows it inside the product, with the computer and module names
in front. Leave it in the code until every installation has been updated.

When a sensor already exists on the new path, the old one is merged into it, unless both received
values in the same period: then nothing happens, and you merge them by hand.

## Aliases

The page of a moved sensor lists its aliases. An alias disappears by itself when nothing has come
through it for as long as the sensor's **Remove sensor after inactivity** says; with **Never** it stays
until you remove it there.

When you remove an alias that is still used, the next value creates a new sensor on the old path.

## If it fails

| Symptom | What to do |
|---|---|
| A sensor reappears on its old path | The alias was removed or has expired while a source still sends there. Update the source, then move with merge. |
| The outcome is `conflict` | The new path is taken. Merge, or choose another path. |
| A sensor you moved back moves again | The application still lists that path in `PreviousPaths`. |

## See also

- [Concepts](Concepts)
- [Alert Templates](Alert-Templates)
