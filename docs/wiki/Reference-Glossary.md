# Glossary

Words HSM uses, in alphabetical order. The main ones are explained with examples in
[Concepts](Concepts).

| Term | Meaning |
|---|---|
| Access key | Lets a source send data to one product, with permissions to send data, create nodes, create sensors and read data. Can be blocked. |
| Administrator | A user who manages the whole server. A new server has one: `default`. |
| Agent | The HSM Agent: a Windows service that reports the machine it runs on. Not an AI agent. |
| AI agent | An AI assistant that works with HSM through MCP or the management API, with an API token. |
| Alert | A rule on a sensor: conditions on its values, and what happens when they are true. |
| Alert schedule | Working hours: an alert with a schedule fires only inside them. |
| Alert template | One alert definition applied to every matching sensor in the products of a folder. |
| Alias | The old path of a moved sensor. Values sent to it still reach the sensor. |
| API token | Lets a script or an AI agent manage HSM through the management API and MCP, with the rights of the user who created it. Created under **Personal tokens**. |
| Bar | A sensor value that summarises many readings over a period: minimum, maximum, mean, count, first and last value. |
| Chat | Where alert messages go: a Telegram chat, a Slack channel or a Mattermost channel. |
| Collector | A library inside an application that sends its values: HSMDataCollector for .NET, the native collector for C++. |
| Collector session | One WebSocket connection between a collector and the server, instead of separate HTTP requests. |
| Confirmation period | How long an alert's conditions must stay true before it fires. |
| Destination | The chats an alert sends its message to. |
| Dashboard | A page with charts of several sensors. |
| Dry run | A preview of a delete or a move that changes nothing. |
| Dump password | The password of a product under which its secure large files are given out. |
| EMA | Exponential moving average: a smoothed value an alert can watch instead of the raw one. |
| Folder | A group of products, with its chats, users and default settings. Not part of a path. |
| History | All stored values of a sensor. |
| Journal | The record of configuration changes. Many changes can be rolled back from it. |
| Large file value | A big file, such as a crash dump, uploaded by a collector in pieces and kept on the server's disk. |
| Management API | The HTTP API under `/api/v1` for managing HSM, used with an API token. |
| Manager | A role on a product: can change it, its keys and its alerts. |
| MCP | Model Context Protocol: how AI agents use tools. HSM's MCP server is at `/mcp`. |
| Mute | Stops a sensor's messages for a while; its values are still stored. |
| Node | A level of the tree inside a product, created from the paths of values. |
| Path | Where a sensor sits inside its product, levels separated by `/`. |
| Probe | The HSM Linux probe: a service that reports the Debian host it runs on. |
| Product | The root of a sensor tree: usually one application, service or machine. |
| Sealed history | Closed weeks of history rewritten into a compact form. |
| Self-monitoring | The server reporting its own state, in the product HSM Server Monitoring. |
| Sensor | One stream of values of one type, at the end of a path. |
| Sensor API | The HTTP API under `/api/sensors` where sources send values, used with an access key. |
| Silence rule | An alert that fires when a sensor sends nothing for longer than its interval. TTL policy in the API. |
| Source | Anything that sends values: the agent, the probe, a collector, a script. |
| Status | `Ok`, `Error`, `Warning` or `OffTime`, sent with a value or set by an alert. |
| Table sensor | A sensor that stores rows with a fixed set of columns instead of single values. |
| TTL | Time to live: the API's name for a silence rule's interval. |
| Viewer | A role on a product: can see it. |
