# Access Keys

An access key lets a source send data to one product. Every product gets a first key, `DefaultKey`, with
all permissions. Give each source a key of its own, so that you can block one without stopping the others.

A key is not a user and cannot manage HSM. For scripts and AI agents that change something, use an
[API token](API-Tokens).

## Find and copy a key

**Configuration → Access keys** lists the keys of all products you have a role on. Choose **copy** next to
the key. The same list for one product is in the product's settings, section **Access keys**.

The list also shows when a key was last used and from which address. Use it to find keys nobody needs, or
to check that a new source has connected.

**Everyone with a role on a product, a Viewer too, can see and copy its keys.** Keys with `canSendLogs` are the
exception: only administrators see them.

## Make a key

You need to be a Manager of the product.

1. **Products**, the product's settings, section **Access keys**, **Add key**.
2. Give it the name of the source, for example `billing-server-1`.
3. Choose **Expiration**: unlimited, or 1 day, 1 month or 1 year. It cannot be changed later.
4. Tick the permissions and choose **Save**.

| Permission | Allows | Needed by |
|---|---|---|
| `CanSendSensorData` | Send values to sensors that exist | every source |
| `CanAddSensors` | Create a sensor by sending to a new path | sources that create their sensors; collectors, the agent, the probe |
| `CanAddNodes` | Create the levels of the tree above a new sensor | the same |
| `CanReadSensorData` | Read the history | [Grafana](Grafana), [exports](Export-History) with a key |

A key that has only `CanSendSensorData` cannot add anything to the tree by mistake: a value for an unknown
path is refused with `406` and the name of the missing permission. It cannot read either: the history and
[Grafana](Grafana) answer the same way.

Through the management API it is `POST /api/v1/products/<PRODUCT_ID>/accessKeys`, in MCP the tool
`create_access_key`.

An administrator can also start in **Configuration → Access keys** with **Add key**, and choose the product
there.

## Block, change or remove a key

In the menu at the end of the key's row:

| Action | What happens |
|---|---|
| **Block** | The server refuses the key at once: `AccessKey is blocked`. **Unblock** brings it back. |
| **Edit** | Change the name and the permissions |
| **Remove** | The key is gone for good. The sensors and their history stay. |

**When a key has leaked:** make a new key, put it into the source, check that the source sends with it, then
block the old one. Remove it when nothing is missing. For a log key follow the order in
[Product Logs](Product-Logs) instead.

## Keys for "All products" do not work

The server refuses a key made for **All products** everywhere: for sending, for reading and for Grafana.
**Configuration → Access keys → Add key** no longer offers it. A key of this kind made earlier stays in
that list as **Unusable**; only administrators see it. Remove it and use a key of the product.

## If it fails

The server answers `406` and names the reason:

| Answer | What to do |
|---|---|
| `Key is invalid` | The key has a typo, was removed, or belongs to another server |
| `AccessKey is blocked` | Unblock it, or use another key |
| `AccessKey expired` | Make a new key |
| `AccessKey doesn't have CanAddSensors` | Add the permission, or create the sensor with another key first |
| `AccessKey doesn't have CanReadSensorData` | [Grafana](Grafana) and a history read need it. Add the permission to the key. |
| `Master key is invalid for this request because product is not specified` | The key was made for **All products**. Use a key of the product. |

## See also

- [Choose a Source](Choose-a-Source)
- [Security Checklist](Security-Checklist)
