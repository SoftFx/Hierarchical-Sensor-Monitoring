# Dashboards

A dashboard shows charts of several sensors on one page. Each chart is a panel. You can add sensors to
a panel one by one, or by a path pattern that also picks up sensors created later.

## Who sees what

- **Administrators** create, change and delete dashboards, and see every dashboard whole.
- **Everyone else** can open the dashboards that have at least one sensor of a product they have a
  role for. Each panel shows only those sensors, and a panel without any of them is not shown to them.
- **An account without a role** sees no dashboard.

## Create a dashboard

1. As an administrator open **Dashboards** and choose **Add dashboard**. Give it a name, and choose the
   period it shows: 30 minutes to 30 days.
2. Choose **Add panel**.
3. Open the panel's settings. Drag sensors from the tree on the left onto the chart.
4. Name the panel, then **Save**.
5. Back on the dashboard choose **Edit** to move and resize panels, or to lay them out with one, two
   or three in a row. **Save**.

You should see the panels with the history of the period. New values are added while the page is open.

To delete a dashboard, an administrator chooses **Remove** in its menu in the list.

## What fits on one panel

Sensors on one panel must have the same type, and the same unit if they have one. The first sensor
decides. A panel takes up to 100 lines.

For each sensor you choose:

| Field | Meaning |
|---|---|
| **Label** | The name in the legend |
| **Property** | What is drawn. For a bar sensor: the bar, or its minimum, mean, maximum, count. With EMA statistics on: the smoothed value. |
| **Shape** | How points are connected |
| the colored square | The color of the line |

For the panel: the range of the Y axis or **Autoscale**; **Aggregate values**; whether labels show the
product's name.

## Add sensors by a pattern

Use it for "the same sensor on every machine".

1. In the panel's settings choose **Templates → Add**.
2. **with path:** the pattern. `*` stands for anything, a name in braces for one part that you can use
   in the label:

   ```text
   {product}/.computer/*/Free space on {disk} disk
   ```

3. **From folder:** limit it to some folders, or leave all.
4. **Label:** for example `{product} {disk}`.
5. **Apply & Enable**. You see the sensors that match; confirm.

From then on every new sensor that matches is added by itself. Patterns work as in
[Alert Templates](Alert-Templates).

## If it fails

| Symptom | What to do |
|---|---|
| "Can't plot using ... sensor type" | The panel already has sensors of another type. Use another panel. |
| A sensor cannot be added | Texts, files, versions and tables cannot be drawn together with numbers; a table has a chart on its own page. |
| The template matches nothing | The path starts with the product's name. Copy a real path with **Copy path** in the tree and replace parts of it. |

## See also

- [Grafana](Grafana)
- [Web UI Tour](Web-UI-Tour)
