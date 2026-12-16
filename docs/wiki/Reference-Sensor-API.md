# Sensor API reference

Sources send values to HSM through the Sensor API. Every request goes to `https://<HSM_DOMAIN>/api/sensors/<endpoint>` with the access key of a product in the `Key` header; `ClientName` is an optional header that names the source in the server's logs. Bodies are JSON.

| Answer | Meaning |
|---|---|
| `200` | Accepted. From `/list` also when some values were refused: the answer then names them, as an object with the path and the reason. An empty object means that all were accepted. |
| `400` | The body is not valid. |
| `406` | Refused; the answer names the reason. The key is wrong, blocked or lacks a permission, or the path holds a sensor of another type. |

See [Choose a Source](Choose-a-Source) for examples.

## Fields of a value

| Field | Type | Meaning |
|---|---|---|
| `path` | string | Where the value goes, inside the key's product: levels separated by `/`. A new path creates the sensor. |
| `value` | depends on the endpoint | The value. |
| `time` | date-time | When the value was taken, UTC. Default: when the server received it. |
| `status` | integer | `0` OffTime, `1` Ok, `2` Warning, `3` Error. Default `1`. See [Sensor Types and Statuses](Reference-Sensor-Types-and-Statuses). |
| `comment` | string | Optional text stored with the value. |
| `type` | integer | Only in `/list`: the sensor type of each item, see [Sensor Types and Statuses](Reference-Sensor-Types-and-Statuses). |

The deprecated `key` field may still be sent in the body; prefer the `Key` header.

## Endpoints

### `POST /api/sensors/addOrUpdate`

Add new sensor with selected properties or update sensor meta info

| Field | Type |
|---|---|
| `path` | string |
| `alerts` | array of AlertUpdateRequest |
| `ttlAlerts` | array of AlertUpdateRequest |
| `ttlAlert` | AlertUpdateRequest |
| `sensorType` | integer |
| `description` | string |
| `keepHistory` | integer |
| `selfDestroy` | integer |
| `ttLs` | array of integer |
| `statistics` | integer |
| `isSingletonSensor` | boolean |
| `aggregateData` | boolean |
| `enableGrafana` | boolean |
| `originalUnit` | integer |
| `displayUnit` | integer |
| `defaultAlertsOptions` | integer |
| `isForceUpdate` | boolean |
| `enumOptions` | array of EnumOption |
| `previousPaths` | array of string |
| `tableColumns` | array of TableColumnRequest |

### `POST /api/sensors/bool`

Receives value of bool sensor

| Field | Type |
|---|---|
| `path` | string |
| `comment` | string |
| `time` | date-time |
| `status` | integer |
| `value` | boolean |

### `POST /api/sensors/commands`

List of sensor commands

Body: a JSON array of values, each with its numeric `type`.

### `POST /api/sensors/double`

Receives value of double sensor

| Field | Type |
|---|---|
| `path` | string |
| `comment` | string |
| `time` | date-time |
| `status` | integer |
| `value` | number |

### `POST /api/sensors/doubleBar`

Receives value of double bar sensor

| Field | Type |
|---|---|
| `path` | string |
| `comment` | string |
| `time` | date-time |
| `status` | integer |
| `openTime` | date-time |
| `closeTime` | date-time |
| `count` | integer |
| `min` | number |
| `max` | number |
| `mean` | number |
| `firstValue` | number |
| `lastValue` | number |
| `stdDev` | number |

### `POST /api/sensors/enum`

Receives value of enum sensor

| Field | Type |
|---|---|
| `path` | string |
| `comment` | string |
| `time` | date-time |
| `status` | integer |
| `value` | integer |

### `POST /api/sensors/file`

Receives the value of file sensor, where the file contents are presented as byte array.

| Field | Type |
|---|---|
| `path` | string |
| `comment` | string |
| `time` | date-time |
| `status` | integer |
| `value` | array of integer |
| `extension` | string |
| `name` | string |

### `POST /api/sensors/history`

Get history [from, to] or [from - count] for some sensor. A large file value of a File sensor is described (LargeFile: file id, name, extension, size, secure, state) and its content is never part of the answer.

| Field | Type |
|---|---|
| `path` | string |
| `from` | date-time |
| `to` | date-time |
| `count` | integer |
| `options` | integer |

### `POST /api/sensors/historyFile`

Get file (csv or txt) history [from, to] or [from - count] for some sensor. A large file value has an empty content column and its description in a last "Large file" column.

| Field | Type |
|---|---|
| `path` | string |
| `from` | date-time |
| `to` | date-time |
| `count` | integer |
| `options` | integer |
| `fileName` | string |
| `extension` | string |
| `isZipArchive` | boolean |

### `POST /api/sensors/int`

Receives value of int sensor

| Field | Type |
|---|---|
| `path` | string |
| `comment` | string |
| `time` | date-time |
| `status` | integer |
| `value` | integer |

### `POST /api/sensors/intBar`

Receives value of integer bar sensor

| Field | Type |
|---|---|
| `path` | string |
| `comment` | string |
| `time` | date-time |
| `status` | integer |
| `openTime` | date-time |
| `closeTime` | date-time |
| `count` | integer |
| `min` | integer |
| `max` | integer |
| `mean` | integer |
| `firstValue` | integer |
| `lastValue` | integer |
| `stdDev` | number |

### `POST /api/sensors/list`

Accepts data in SensorValueBase format. Converts data to a typed format and saves it to the database. The key must be unique and stored in the header.

Body: a JSON array of values, each with its numeric `type`.

### `POST /api/sensors/rate`

Receives value of rate sensor

| Field | Type |
|---|---|
| `path` | string |
| `comment` | string |
| `time` | date-time |
| `status` | integer |
| `value` | number |

### `POST /api/sensors/string`

Receives value of string sensor

| Field | Type |
|---|---|
| `path` | string |
| `comment` | string |
| `time` | date-time |
| `status` | integer |
| `value` | string |

### `POST /api/sensors/tableHistory`

The rows of a table sensor in [From, To): JSON, CSV or a sequence of table blocks, cut at a row limit and at a time boundary. The headers X-Hsm-Row-Count, X-Hsm-Truncated, X-Hsm-Next-From (where the next page starts) and X-Hsm-Blocks-Failed describe the answer. The contract: aicontext/features/api/wire-contract/feature.md.

| Field | Type |
|---|---|
| `path` | string |
| `from` | date-time |
| `to` | date-time |
| `maxRows` | integer |
| `format` | integer |
| `maxBlockFormatVersion` | integer |

### `GET /api/sensors/testConnection`

The dual-purpose pre-flight; the Key header decides which half is being probed. A KEYLESS call is the liveness probe: the Docker healthcheck, docker-compose and CI call this route without credentials and must keep getting a constant 200 — answering 406 here marked every deployed container unhealthy and kept Caddy from starting (review); it still carries the server marker, which is not authentication. A KEYED call is the auth check: the send-permission filter answers the key's own 406 reason when the key is unusable (expired, blocked, read-only/), so a collector can tell "server up, key bad" from "cannot reach".

### `POST /api/sensors/timespan`

Receives value of timespan sensor

| Field | Type |
|---|---|
| `path` | string |
| `comment` | string |
| `time` | date-time |
| `status` | integer |
| `value` | string |

### `POST /api/sensors/version`

Receives value of version sensor

| Field | Type |
|---|---|
| `path` | string |
| `comment` | string |
| `time` | date-time |
| `status` | integer |
| `value` | string |

---

This page is generated by `scripts/wiki-reference.py` from the server and its source code. Edit the script or the code, not this page.
