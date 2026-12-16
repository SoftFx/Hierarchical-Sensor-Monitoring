# Mute

Muting a sensor stops its alert messages for a while; its values keep arriving and are stored. Use
it while you work on a service, or for a sensor that is known to be noisy.

## In the web UI

1. On the **Home** page, right-click the sensor in the tree and choose **Mute sensor for...**.
2. Pick how long: from 5 minutes to 2 days 12 hours, **Forever**, or **Custom** days, hours and
   minutes. The dialog shows until when.
3. Choose **OK**.

For a muted sensor, the same menu offers **Unmute sensor**.

## Through the management API or MCP

```bash
curl -s -X POST -H @hsm-auth.header -H "Content-Type: application/json" https://<HSM_DOMAIN>/api/v1/sensors/<SENSOR_ID>/mute -d '{"until":"2026-12-01T08:00:00Z"}'
curl -s -X DELETE -H @hsm-auth.header https://<HSM_DOMAIN>/api/v1/sensors/<SENSOR_ID>/mute
```

Without a body, the first command mutes until you unmute. `until` is a UTC time in the future. MCP:
`mute_sensor`, `unmute_sensor`.

Check: the sensor's `state` is `Muted` in `GET /api/v1/sensors/<SENSOR_ID>`, and `Available` again
after the unmute.

## Other ways to keep a sensor quiet

| You want | Use |
|---|---|
| No messages from one rule, ever | Disable the rule (`isDisabled`) |
| No messages at night or on weekends | An [alert schedule](Alert-Schedules) |
| Fewer repeated messages | The rule's repeat setting, see [Value Rules](Value-Rules) |
| Fewer messages in a chat | The chat's **Messages delay**, see [Chats](Chats) |

## See also

- [How Alerts Work](How-Alerts-Work)
