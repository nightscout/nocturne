import { NotificationUrgency } from "#lib/api/index.js";

/** How loud an urgency is drawn; "none" is a run that has reached no step. */
export type AlertLevel = "none" | "info" | "warn" | "hazard" | "urgent";

/** The classes one level is drawn with, in each place a level shows. */
export interface SeverityStyle {
  /** Coloured text. */
  text: string;
  /** A solid fill, as a bar or dot. */
  fill: string;
  /** Tinted text, background and border, as a card or row. */
  tint: string;
  /** Border and background only, for a card whose text keeps its own colour. */
  card: string;
  /** A solid fill with its own foreground text, as a count badge. */
  solid: string;
}

/** The one place the severity classes are spelled per level. */
export const SEVERITY_STYLES: Record<AlertLevel, SeverityStyle> = {
  none: {
    text: "",
    fill: "bg-muted-foreground/40 forced-colors:bg-system-text",
    tint: "text-muted-foreground bg-muted/50 border-border",
    card: "border-border",
    solid: "bg-muted text-muted-foreground",
  },
  info: {
    text: "text-severity-info",
    fill: "bg-severity-info",
    tint: "text-severity-info bg-severity-info/10 border-severity-info/20",
    card: "border-severity-info bg-severity-info/10",
    solid: "bg-severity-info text-severity-info-foreground",
  },
  warn: {
    text: "text-severity-warn",
    fill: "bg-severity-warn",
    tint: "text-severity-warn bg-severity-warn/10 border-severity-warn/20",
    card: "border-severity-warn bg-severity-warn/10",
    solid: "bg-severity-warn text-severity-warn-foreground",
  },
  hazard: {
    text: "text-severity-hazard",
    fill: "bg-severity-hazard",
    tint: "text-severity-hazard bg-severity-hazard/10 border-severity-hazard/20",
    card: "border-severity-hazard bg-severity-hazard/10",
    solid: "bg-severity-hazard text-severity-hazard-foreground",
  },
  urgent: {
    text: "text-severity-urgent",
    fill: "bg-severity-urgent",
    tint: "text-severity-urgent bg-severity-urgent/10 border-severity-urgent/20",
    card: "border-severity-urgent bg-severity-urgent/10",
    solid: "bg-severity-urgent text-severity-urgent-foreground",
  },
};

const LEVELS: Record<NotificationUrgency, AlertLevel> = {
  [NotificationUrgency.Info]: "info",
  [NotificationUrgency.Warn]: "warn",
  [NotificationUrgency.Hazard]: "hazard",
  [NotificationUrgency.Urgent]: "urgent",
};

/** The level an urgency is drawn at; no urgency, as a run before its first step, is "none". */
export function alertLevel(urgency: NotificationUrgency | null | undefined): AlertLevel {
  return (urgency && LEVELS[urgency]) || "none";
}

/** The level an urgency is drawn at where Info stays neutral, so only a warning or worse stands out. */
export function loudLevel(urgency: NotificationUrgency | null | undefined): AlertLevel {
  const level = alertLevel(urgency);
  return level === "info" ? "none" : level;
}

/** The classes an urgency is drawn with; no urgency gets the neutral style. */
export function severityStyle(urgency: NotificationUrgency | null | undefined): SeverityStyle {
  return SEVERITY_STYLES[alertLevel(urgency)];
}
