import { Card, Fields, Field } from "chat";
import type { SensorGlucose } from "@nocturne/api-client";
import { readingText, timeAgo } from "../lib/format.js";

export function GlucoseCard(props: {
  reading: SensorGlucose;
  unit?: "mg/dL" | "mmol/L";
}) {
  const { reading, unit = "mg/dL" } = props;
  const value = reading.mgdl != null ? readingText({ ...reading, mgdl: reading.mgdl }, unit) : "N/A";

  return (
    <Card title="Glucose Reading">
      <Fields>
        <Field label="BG" value={value} />
        <Field label="Updated" value={reading.mills != null ? timeAgo(reading.mills) : "N/A"} />
      </Fields>
    </Card>
  );
}
