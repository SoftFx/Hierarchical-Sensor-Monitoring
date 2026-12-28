# Grafana

Grafana can read the history of sensors from HSM through its plugin **JSON**. Use it when your team
already has dashboards there; for HSM alone the built-in [Dashboards](Dashboards) need no setup.

**Before you start:** Grafana with the plugin
[JSON](https://grafana.com/grafana/plugins/simpod-json-datasource/) (`simpod-json-datasource`), and
access from Grafana to `https://<HSM_DOMAIN>`.

## Connect

1. **Choose the sensors.** In the tree, open the context menu of a product, node or sensor and choose
   **Enable Grafana**. Only these can be read. The ready-made sensors of the agent and the collectors
   have it on from the start.
2. **Create an access key** for Grafana in that product, with the permission to read sensor data,
   see [Access Keys](Access-Keys#make-a-key). One key serves one product: the data source lists and reads
   the sensors of that product only. Add one data source per product.
3. **In Grafana add a data source** of the type **JSON**:
   - **URL:** `https://<HSM_DOMAIN>/grafana/JsonDatasource`
   - **Custom HTTP headers:** name `Key`, value `<ACCESS_KEY>`
4. **Save & test.** You should see that the data source works.

The same test without Grafana:

```bash
curl -s https://<HSM_DOMAIN>/grafana/JsonDatasource -H "Key: <ACCESS_KEY>"
```

You should see: `true`.

## Make a panel

In a panel with this data source choose:

| Field | Choose |
|---|---|
| **Metric** | The product |
| **Sensor** | The sensor. The list has only sensors with Grafana enabled. |
| **Type** | `Datapoints` for a graph, `Table` for a table with status and comment |

Bar sensors offer only `Table`.

A query returns at most as many points as the panel asks for, starting at the beginning of the range.
When the end of a long range is missing, raise **Max data points** or choose a shorter range.

## What Grafana cannot read

Files and [table sensors](Table-Sensors). Statuses and alerts stay in HSM: use HSM's own
[alerts](How-Alerts-Work) rather than Grafana's, since HSM also notices when a sensor falls silent.

## If it fails

| Symptom | What to do |
|---|---|
| The test fails with "Key is invalid" | The header must be called `Key`, and the key must exist and not be blocked. |
| The test fails with "AccessKey doesn't have CanReadSensorData" | [Give the key the permission to read](Access-Keys#block-change-or-remove-a-key). |
| "The chosen product is not the product of the key", "The chosen sensor is not in the product of the key" | The key belongs to another product. Choose the product and the sensor again, or use a key of that product. |
| A certificate error | Add the server's certificate in the data source's TLS settings. |
| The sensor is not in the list | Choose **Enable Grafana** on it. |
| "No data" | There are no values in the range, or the type does not fit the sensor. Try `Table`. |

## See also

- [Export History](Export-History)
- [Dashboards](Dashboards)
