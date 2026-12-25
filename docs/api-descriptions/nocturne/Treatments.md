Insulin, carbohydrates, food, notes, and the states that last for a period of time.

```resources Treatments
```

## Good to know

- A meal is a view, not a stored record. It is built at read time from the carb intake, boluses and foods that share a `correlationId`.
- A state span has a start and an end. A query for a time range returns each span that overlaps the range.
- A span with no end means a different thing for each kind. An illness, a trip, an override, a pump mode or a data exclusion is still in effect until something ends it. An exercise or a pump connection state counts for 24 hours after its start at most, because some sources never send the end. A cancelled temporary target has no end and is never in effect.
- `latestEndMills` is the latest time a span can run to: its end, or 24 hours after the start of an exercise or a pump connection state with no end. It is null when there is no such limit.
- `active=true` returns the spans with no end, except an exercise or a pump connection state after its 24 hours. It also returns cancelled temporary targets: read the `state` to leave them out.
- A legacy Nightscout treatment is stored as one or more of these record types. The Nightscout API reference shows the mapping.
