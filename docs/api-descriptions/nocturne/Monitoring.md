Alerts, in-app notifications and trackers.

```resources Monitoring
```

## Good to know

- Rules are evaluated on the server each time a glucose reading arrives. A client does not need to evaluate rules.
- A tracker counts time since an event, or until one: a cannula change, a sensor expiry, an appointment.
- A phone that sounds for another person can ask `GET /api/v4/follow` every few minutes. The answer holds the readings, the open alerts and the last check-in of an uploading phone, and says if the rules or the Do Not Disturb windows changed. It does not say if the recurring Do Not Disturb schedule changed: read `GET /api/v4/tenant-alert-settings` for that. Each part says if it was read. A part that was not read has no value.
- An alert can also be pushed in real time. See **Real-time updates** in the guides.
