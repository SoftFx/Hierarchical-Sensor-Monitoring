# Export History

Take the values of a sensor out of HSM: as a CSV file in the browser, or from a script.

## In the browser

Open the sensor, choose the period, then **Actions → Export to CSV**. A table sensor has **Download
CSV** on its page.

## From a script

There are two ways. Take the first when the script works with one product, the second when it should
see what you see.

| | With an access key | With an API token |
|---|---|---|
| Asks for a sensor by | its path in the product | its id |
| Can read | the product of the key | everything its owner can see |
| Answers | CSV or JSON | JSON |

### With an access key

The key needs the permission to read sensor data; a key made for an agent does not have it.

**CSV:**

```bash
curl -s -X POST https://<HSM_DOMAIN>/api/sensors/historyFile -H "Key: <ACCESS_KEY>" -H "Content-Type: application/json" -d '{"path":"orders/queue_length","from":"2026-12-01T00:00:00Z","to":"2026-12-15T00:00:00Z"}' -o queue.csv
```

You should see in `queue.csv`, newest first:

```text
Date,Receiving time,Value,Status,Comment
"15/12/2026 09:11:08","15/12/2026 09:11:22","250","Error","stuck on payment provider"
"15/12/2026 09:11:08","15/12/2026 09:11:22","17","Ok",""
```

**JSON:** the same request to `/api/sensors/history`.

**The last values instead of a period:** leave out `to`, and give a negative `count`. This takes the 100
values before the given time:

```json
{"path":"orders/queue_length","from":"2026-12-15T00:00:00Z","count":-100}
```

**Rows of a table sensor:** `/api/sensors/tableHistory`, see [Table Sensors](Table-Sensors#read-the-rows).

### With an API token

`hsm-auth.header` holds the token, see
[API Tokens](API-Tokens#put-the-token-into-a-header-file).

```bash
curl -s "https://<HSM_DOMAIN>/api/v1/sensors/<SENSOR_ID>/history?from=2026-12-01T00:00:00Z&to=2026-12-15T00:00:00Z&maxPoints=1000" -H @hsm-auth.header
```

The answer has the newest values of the range, oldest first. `"truncated": true` means that there are
more: ask for a shorter range. The id of a sensor is in the address of its page, or ask
`GET /api/v1/sensors?search=queue_length`. An AI agent does the same with `get_sensor_history`.

## Good to know

- All times are UTC. `Date` is the time of the value, `Receiving time` when the server got it.
- In the CSV, dates are day/month/year.
- Values older than the sensor's history period are gone, see
  [Storage and Retention](Storage-and-Retention).
- To copy everything, do not export sensor by sensor: copy the data folder, see
  [Backups and Restore](Backups-and-Restore).

## See also

- [Sensor API](Reference-Sensor-API)
- [Management API Guide](Management-API-Guide)
