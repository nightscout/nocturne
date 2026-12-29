import { Card, CardText, Fields, Field, Actions, Button } from "chat";
import {
  AlertConditionType,
  AlertPayloadKind,
  AlertRuleSeverity,
  StateSpanCategory,
  type ChatActiveAlert,
} from "@nocturne/api-client";
import type { AlertPayload, AlertRecipient } from "../types.js";
import { formatRate, readingText, timeAgo } from "../lib/format.js";
import { UNKNOWN_DISPLAY, clockTime, type ReaderClock } from "../lib/reader-display.js";
import { encodeActionValue } from "../lib/action-value.js";
import { SEVERITY_TITLES, isKnownSeverity } from "../lib/severity.js";
import { CARD_TEXT, ruleNoticeText } from "../lib/alert-card-text.js";
import { UNKNOWN_RECIPIENT, forecastOffText } from "../lib/missing-setting-text.js";
import { describeHeldFacts } from "../lib/held-facts.js";
import { describeMetBy } from "../lib/met-by.js";
import { withoutMentions } from "../lib/mentions.js";

/**
 * The condition kinds that fire on readings stopping, so a payload of one with no glucose value is
 * an alert about having no reading rather than a reading the card failed to get.
 */
const NO_READING_KINDS: ReadonlySet<string> = new Set<AlertConditionType>([
  AlertConditionType.SignalLoss,
  AlertConditionType.Staleness,
]);

function openStateNotice(state: AlertPayload["openState"]) {
  switch (state?.category) {
    case StateSpanCategory.Exercise:
      return state.ruleCannotAlert ? "openExerciseSilent" : "openExercise";
    case StateSpanCategory.PumpConnectivity:
      return state.ruleCannotAlert ? "openPumpConnectionSilent" : "openPumpConnection";
    default:
      return "unevaluable";
  }
}

export function AlertCard(props: { payload: AlertPayload; recipient?: AlertRecipient }) {
  const { recipient = UNKNOWN_RECIPIENT } = props;
  const payload = {
    ...props.payload,
    ruleName: withoutMentions(props.payload.ruleName),
    subjectName: withoutMentions(props.payload.subjectName),
  };
  const display = recipient.display ?? UNKNOWN_DISPLAY;
  const { unit } = display;
  if (payload.kind === AlertPayloadKind.Unevaluable) {
    return UnevaluableCard({ payload, text: ruleNoticeText("unevaluable", recipient) });
  }
  if (payload.kind === AlertPayloadKind.PartlyUnevaluable) {
    return UnevaluableCard({ payload, text: ruleNoticeText("partlyUnevaluable", recipient) });
  }
  if (payload.kind === AlertPayloadKind.RepeatUnevaluable) {
    return UnevaluableCard({ payload, text: ruleNoticeText("repeatUnevaluable", recipient) });
  }
  if (payload.kind === AlertPayloadKind.NoLevelZeroChannel) {
    return UnevaluableCard({ payload, text: ruleNoticeText("noLevelZeroChannel", recipient) });
  }
  if (payload.kind === AlertPayloadKind.OpenState) {
    return UnevaluableCard({
      payload,
      text: ruleNoticeText(openStateNotice(payload.openState), recipient),
    });
  }
  if (payload.kind === AlertPayloadKind.ForecastOff) {
    return UnevaluableCard({ payload, text: forecastOffText(payload.missingSetting, recipient) });
  }
  if (payload.kind === AlertPayloadKind.Held || payload.kind === AlertPayloadKind.HeldClosed) {
    return HeldCard({ payload, closed: payload.kind === AlertPayloadKind.HeldClosed });
  }
  const noReading =
    payload.glucoseValue == null &&
    payload.alertType != null &&
    NO_READING_KINDS.has(payload.alertType);
  const value =
    payload.glucoseValue != null
      ? readingText(
          {
            mgdl: payload.glucoseValue,
            direction: payload.trend,
            outsideSensorRange: payload.outsideSensorRange,
          },
          unit
        )
      : "N/A";
  const text = noReading
    ? `There is no glucose reading for ${payload.subjectName}.`
    : `${payload.subjectName} is ${value}`;
  const readAt = noReading ? null : clockTime(payload.readingTimestamp, display);
  const target = encodeActionValue({
    tenantId: payload.tenantId,
    excursionId: payload.excursionId,
  });

  const severity = isKnownSeverity(payload.severity) ? payload.severity : undefined;
  const titlePrefix = severity ? SEVERITY_TITLES[severity] : "Alert";

  return (
    <Card title={`${titlePrefix}: ${payload.ruleName}`}>
      <CardText style={severity === AlertRuleSeverity.Critical ? "bold" : "plain"}>{text}</CardText>
      <Fields>
        {readAt && <Field label="Time" value={readAt} />}
        {payload.trendRate != null && (
          <Field label="Rate" value={formatRate(payload.trendRate, unit)} />
        )}
        {describeMetBy(payload.metBy, unit).map((met) => (
          <Field key={met.key} label={met.label} value={met.value} />
        ))}
      </Fields>
      <Actions>
        <Button id="ack_alert" value={target} style="primary">
          Acknowledge
        </Button>
      </Actions>
    </Card>
  );
}

function UnevaluableCard(props: { payload: AlertPayload; text: string }) {
  const { payload, text } = props;
  const severity = isKnownSeverity(payload.severity) ? payload.severity : undefined;
  const titlePrefix = severity ? SEVERITY_TITLES[severity] : "Alert";

  return (
    <Card title={`${titlePrefix}: ${payload.ruleName}`}>
      <CardText>{text}</CardText>
    </Card>
  );
}

function HeldCard(props: { payload: AlertPayload; closed: boolean }) {
  const { payload, closed } = props;
  const severity = isKnownSeverity(payload.severity) ? payload.severity : undefined;
  const titlePrefix = severity ? SEVERITY_TITLES[severity] : "Alert";
  const text = closed ? CARD_TEXT.heldClosed : CARD_TEXT.held;

  return (
    <Card title={`${titlePrefix}: ${payload.ruleName}`}>
      <CardText>{text}</CardText>
      <Fields>
        {describeHeldFacts(payload.heldFacts).map((fact) => (
          <Field key={fact.label} label={fact.label} value={fact.value} />
        ))}
      </Fields>
    </Card>
  );
}

/**
 * Posted in the thread once Acknowledge is tapped. The alert card is left standing rather than
 * edited: an `ActionEvent` carries the message id but none of the card's content, so an edit would
 * have to replace the reading, trend, subject and timestamp with this summary.
 */
export function AcknowledgedCard(props: { title?: string; detail: string }) {
  return (
    <Card title={props.title ?? "Alert acknowledged"}>
      <CardText>{props.detail}</CardText>
    </Card>
  );
}

function status(excursion: ChatActiveAlert, clock: ReaderClock): string {
  if (excursion.acknowledgedAt) return "Acknowledged";
  const snoozedUntil = clockTime(excursion.snoozedUntil, clock);
  return snoozedUntil ? `Snoozed until ${snoozedUntil}` : "Firing";
}

export function ActiveAlertsCard(props: { excursions: ChatActiveAlert[]; clock: ReaderClock }) {
  return (
    <Card title="Active alerts">
      <Fields>
        {props.excursions.map((excursion) => (
          <Field
            key={excursion.id}
            label={withoutMentions(excursion.ruleName ?? "Alert")}
            value={`${status(excursion, props.clock)}, started ${
              excursion.startedAt
                ? timeAgo(new Date(excursion.startedAt).getTime())
                : "at an unknown time"
            }`}
          />
        ))}
      </Fields>
    </Card>
  );
}
