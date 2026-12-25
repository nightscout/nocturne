import { Card, Fields, Field } from "chat";
import type { V4GlucoseReading } from "@nocturne/api-client";
import { readingText, timeAgo } from "../lib/format.js";

export function GlucoseCard(props: { reading: V4GlucoseReading; unit?: "mg/dL" | "mmol/L" }) {
  const { reading, unit = "mg/dL" } = props;
  const value = reading.sgv != null ? readingText({ ...reading, mgdl: reading.sgv }, unit) : "N/A";

  return (
    <Card title="Glucose Reading">
      <Fields>
        <Field label="BG" value={value} />
        <Field label="Updated" value={reading.mills != null ? timeAgo(reading.mills) : "N/A"} />
      </Fields>
    </Card>
  );
}
