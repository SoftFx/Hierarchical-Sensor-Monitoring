# Web UI Tour

Where to find what in the web UI. The menu has five parts; what you see in each depends on your role.

| Menu | What is there |
|---|---|
| **Home** | The tree of sensors, their history and their alerts |
| **Dashboards** | Charts of several sensors together, see [Dashboards](Dashboards) |
| **Products** | Folders and products, their settings, members and keys, see [Folders and Products](Folders-and-Products) |
| **Alerts** | [Templates](Alert-Templates) and [schedules](Alert-Schedules) |
| **Configuration** | Access keys, users, chats, settings, journal, downloads of the agents, and the API page, see [Configuration](Configuration) |
| Your name | **Personal tokens** for AI agents and scripts, and **Logout** |

## The tree

The color of the circle is the state. A node and a product show the worst state below them.

| Circle | Meaning |
|---|---|
| green | Ok |
| red | Error |
| gray | OffTime: not working now, and that is expected |
| empty | No values yet |

An icon next to the name, such as ⚠, was put there by an alert that is firing. A crossed-out red bell
means that an alert below has no chat to send to.

To find something, type a part of its name into the search field. When a sensor is missing from the tree,
look at the filters first.

### Filters

The red number on the button **Filters** says how many are on. Two are on from the start: **Empty sensors** and
**Icons**.

| Group | What it does |
|---|---|
| **Update tree interval** | How often the tree is refreshed, 5 to 90 seconds |
| **Status** | Only sensors that are **Ok**, **Error** or **OffTime**. Nothing ticked: all. |
| **Visibility** | **Empty sensors**: also show those without values. **Sensors count**, **Errors count**: numbers next to the names. **Icons**: the icons of alerts. |
| **Integrations** | Only sensors that [Grafana](Grafana) may read |
| **Alerts** | **Without chats**: only sensors with an alert that has nowhere to send |
| **Sensor state** | Only [muted](Mute) sensors |
| **Sort By** | By name, or the latest update first |

Filters of different groups work together: **Error** and **Muted sensors** show muted sensors with an error.
Choose **Apply**. The filters are kept for your user.

### The menu of an item

Right-click a folder, product, node or sensor. Without the Manager role you see only the
first three rows.

| Item | Where | What it does |
|---|---|---|
| **Access keys** | product | Its keys, see [Access Keys](Access-Keys) |
| **Copy name**, **Copy path** | product; node, sensor | Copies it, for example for a path pattern |
| **Export** | product | A CSV file with the path, type and description of every sensor. For values see [Export History](Export-History). |
| **Mute ... for...**, **Unmute** | product, node, sensor | Stops alerts for a time, see [Mute](Mute) |
| **Edit** | folder, product | Opens the settings, see [Folders and Products](Folders-and-Products) |
| **Move sensor...** | sensor | To another path or product, see [Sensor Paths, Moves and Aliases](Sensor-Paths-Moves-and-Aliases) |
| **Remove ...** | product, node, sensor | Deletes it with everything below it and all history. Cannot be undone. |
| **Edit last value** | sensor | Corrects a value by hand, see below |
| **Enable Grafana**, **Disable Grafana** | all | Lets [Grafana](Grafana) read the sensors, or stops it |
| **Alerts → Export**, **Import** | folder, product, node | Copies alerts through a file, see below |
| **Add alert template...** | sensor, administrators | Starts an [alert template](Alert-Templates) from this sensor |

To act on several items at once, hold Ctrl and choose them, then right-click one. You can mute, move or remove
them together. **Edit policies** sets one time of silence, **Time to sensor(s) live**, for all of them: see
[Silence Rules](Silence-Rules).

### Correct a value by hand

**Edit last value** is for a wrong value, or for an error that has been dealt with but whose sensor sends
rarely. Choose the new status and value and write a comment; the comment is required. With **Change last** the
last value is replaced; without it a new value is added. The change is written to the journal. Files and bars
let you change only the status and the comment. The product needs an active access key that may send data.

### Copy alerts through a file

**Alerts → Export** saves the value rules of the sensors below into a JSON file. **Alerts → Import** on another
product or node puts them on the sensors that have the same path there. HSM lists the paths it did not find.
A file exported from a folder names its products and goes back to the products with these names. Silence rules
are not in the file.

**An import replaces the value rules of every sensor named in the file.** To keep one rule on many sensors,
[alert templates](Alert-Templates) are the better tool: a file is copied once and does not follow changes.

## The page of a product or node

| Tab | Shows |
|---|---|
| **Grid** | The nodes and sensors below as colored tiles |
| **List** | The same with the latest values |
| **Chart** | Charts of the sensors below |
| **Journal** | Who changed what |

## The page of a sensor

From top to bottom:

1. **The path** and the state. The pencil opens the settings.
2. **The description and the alerts.** The small arrow below opens more:

   | Field | Meaning |
   |---|---|
   | **Sensor type**, **Creation date** | Cannot be changed |
   | **Aggregate values** | Store a value that repeats the last one only once, see [Storage and Retention](Storage-and-Retention) |
   | **EMA statistics** | Also compute a smoothed value, for [alerts](How-Alerts-Work) and charts |
   | **Cleanup** | How long history is kept, and when a silent sensor is removed |
   | **Database memory usage** | **Calculate** shows how much space the sensor takes |

3. **The history.** Choose the period, then read it as **Graph** or **Table**. **Journal** has the
   changes of this sensor. A sensor with files has the tab **Files**.

Useful on the graph:

- By default you see the last 300 values. Choose a period to see more. For a bar sensor **Bars count** sets
  into how many bars the period is divided.
- Drag over the graph to zoom in; a double click zooms out.
- The bands behind the line show when the application was running. They come from its `Service alive`
  sensor.
- **Actions → Export to CSV** takes the values of the chosen period, see
  [Export History](Export-History).

## Share a link

The address of a page leads to the same product or sensor, and messages in chats contain it. Whoever
opens it must sign in and have a role on the product.

## See also

- [Concepts](Concepts)
- [Users, Roles and SSO](Users-Roles-and-SSO)
