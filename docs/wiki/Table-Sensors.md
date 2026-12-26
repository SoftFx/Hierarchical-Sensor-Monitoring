# Table Sensors

A table sensor stores rows: the time, then up to 63 numeric columns. Use it when several numbers
belong together and arrive often, such as the bid and ask of a quote, or the fields of a measurement.
It takes thousands of rows per second where ordinary sensors would need one value per column.

| | Ordinary sensors | A table sensor |
|---|---|---|
| One reading holds | one value | a row of numbers, whole or fractional; a cell may be empty |
| Alerts | yes | no, but you can watch the flow of rows, see below |
| Dashboards, Grafana | yes | no |
| Sent by | any source | the .NET or C++ collector over its WebSocket connection |

## Create one and add rows

```csharp
using HSMDataCollector.Core;
using HSMDataCollector.Options;
using HSMDataCollector.PublicInterface;

var options = new TableSensorOptions
{
    Description = "EURUSD quotes",
    KeepHistory = TimeSpan.FromDays(90),
};
options.Columns.Add(TableColumn.Double("bid"));
options.Columns.Add(TableColumn.Double("ask"));

ITableSensor quotes = collector.CreateTableSensor("quotes/EURUSD", options);

await collector.Start();
quotes.AddRow(DateTime.UtcNow, 1.0841, 1.0842);
```

- The time is always the first column, named `time`. Add the others with `TableColumn.Double` and
  `TableColumn.Int64`.
- `AddRow` can be called from any thread. Many rows at once: `AddRows`.
- **The columns cannot be changed later.** Other columns need another path.
- The collector sends all rows of all tables together every 10 seconds (`TableTickPeriod`).

In C++ the same is `collector.CreateTableSensor(path, options)`, see [C++ Collector](Cpp-Collector).

## Check

Open the sensor on **Home**. You should see the chart, and the rows on the tab **Table**. The line
**Table schema** lists the columns.

In code, `quotes.State` is `Registered` when the server has accepted the table, and
`quotes.RowsDropped` stays 0.

## Read the rows

**In the web UI:** choose the range and the columns. **Download CSV** takes the rows of the range.

**With an access key** that may read (`canReadSensorData`):

```bash
curl -s -X POST https://<HSM_DOMAIN>/api/sensors/tableHistory -H "Key: <ACCESS_KEY>" -H "Content-Type: application/json" -d '{"path":"quotes/EURUSD","from":"2026-12-15T00:00:00Z","to":"2026-12-16T00:00:00Z","format":1}'
```

`format` is 0 for JSON, 1 for CSV. One answer holds up to 100,000 rows. When there are more, the header
`X-Hsm-Truncated` is `true`, and `X-Hsm-Next-From` is the `from` of the next request.

## Get an alert when the rows stop

A table sensor has no alerts. Instead, the server counts what arrives, in ordinary sensors of the same
product:

| Sensor | Tells |
|---|---|
| `.tables/<path of the table>/Rows` | Rows of this table in the last 5 minutes |
| `.tables/Rows` | Rows of all tables of the product in the last minute |
| `.tables/Delivery lag` | How late the rows arrive, in seconds |
| `.tables/Tables refused` | Tables the server did not accept |

They are silent while no rows arrive. So put a [silence rule](Silence-Rules) on `Rows` to learn that
the feed has stopped, and a value rule on `Delivery lag` to learn that it is late.

## If it fails

| Symptom | What to do |
|---|---|
| `State` is `Unavailable` | Read `StateReason`. Most often the collector uses plain HTTP requests: tables need the WebSocket connection. |
| `State` is `Refused` | The path already holds another kind of sensor, or a table with other columns. Use another path. |
| `AddRow` throws `ArgumentException` | The number of cells is not the number of columns, or a fractional number goes to an `Int64` column. |
| `RowsDropped` grows | The server was unreachable for too long, and the memory limit was reached (`MaxTableBacklogBytes`, 64 MB). |

## See also

- [Sensor Types and Statuses](Reference-Sensor-Types-and-Statuses)
- [Limits and Defaults](Reference-Limits-and-Defaults)
