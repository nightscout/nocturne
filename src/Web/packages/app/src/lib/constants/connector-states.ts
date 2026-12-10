export const ConnectorState = {
  Syncing: "Syncing",
  BackingOff: "BackingOff",
  Error: "Error",
  Configured: "Configured",
  Stalled: "Stalled",
  Disabled: "Disabled",
  Offline: "Offline",
} as const;

export const ConnectorReachability = {
  Unreachable: "Unreachable",
} as const;
