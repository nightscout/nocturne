import { ConnectorWriteBackPause } from "#lib/api/index.js";

const pauseReasons: Record<ConnectorWriteBackPause, string> = {
  [ConnectorWriteBackPause.NeedsApiSecret]:
    "The source refused a write because no API secret is set.",
  [ConnectorWriteBackPause.ApiSecretRefused]: "The source refused the API secret.",
};

export function writeBackPauseReason(pause: ConnectorWriteBackPause): string {
  return pauseReasons[pause];
}

export function writeBackPauseRemedy(): string {
  return "Save the connector settings with the correct API secret to start write-back again.";
}
