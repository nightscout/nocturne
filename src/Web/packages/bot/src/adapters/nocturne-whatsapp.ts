import { WhatsAppAdapter } from "@chat-adapter/whatsapp";
import type { WebhookOptions } from "chat";
import { ChatSendFailure } from "@nocturne/api-client";
import { isRefusal } from "../lib/alert-report.js";
import { fitFailureError } from "../lib/error-message.js";
import { metaFailureOf, sendFailureOf } from "../lib/send-failure.js";
import { sendFailureText } from "../lib/unaddressed.js";
import { UNKNOWN_DISPLAY } from "../lib/reader-display.js";
import { getScopedApiFactory } from "../lib/request-context.js";
import { parseAlertPayload } from "../alerts/parse-dispatch.js";
import {
  alertTemplateMessage,
  readTemplatePayload,
  type AlertTemplate,
} from "../whatsapp/alert-template.js";
import {
  WINDOW_CLOSED_ERROR_CODE,
  WINDOW_CLOSED_REASON,
  WhatsAppWindow,
  isRefusedUnsent,
  type SentAlert,
} from "../whatsapp/window.js";

interface StatusError {
  code?: number;
  title?: string;
}

/** A `statuses` entry of Meta's `messages` webhook. The adapter's own type leaves out `errors`. */
interface StatusUpdate {
  id: string;
  status: string;
  errors: StatusError[];
}

function field(value: unknown, key: string): unknown {
  return typeof value === "object" && value !== null ? Reflect.get(value, key) : undefined;
}

function list(value: unknown): unknown[] {
  return Array.isArray(value) ? value : [];
}

function statusError(value: unknown): StatusError {
  const code = field(value, "code");
  const title = field(value, "title") ?? field(value, "message");
  return {
    code: typeof code === "number" ? code : undefined,
    title: typeof title === "string" ? title : undefined,
  };
}

/**
 * The message types a user sends; reactions and system notices do not open the customer service
 * window.
 */
const WINDOW_OPENING_TYPES = new Set([
  "text",
  "image",
  "document",
  "audio",
  "video",
  "sticker",
  "location",
  "contacts",
  "interactive",
  "button",
]);

function statusUpdates(body: string): StatusUpdate[] {
  let parsed: unknown;
  try {
    parsed = JSON.parse(body);
  } catch {
    return [];
  }
  return list(field(parsed, "entry"))
    .flatMap((entry) => list(field(entry, "changes")))
    .filter((change) => field(change, "field") === "messages")
    .flatMap((change) => list(field(field(change, "value"), "statuses")))
    .flatMap((status) => {
      const id = field(status, "id");
      const state = field(status, "status");
      return typeof id === "string" && typeof state === "string"
        ? [{ id, status: state, errors: list(field(status, "errors")).map(statusError) }]
        : [];
    });
}

/**
 * How long, from the bot's first try, a failure the API keeps refusing for a reason that can pass
 * is asked for again. Meta retries a webhook for days, and the messages in a batch are deduplicated
 * for ten minutes only, so past this the batch's commands and button replies would run again with
 * every retry.
 */
const REPORT_RETRY_MS = 60 * 60 * 1000;

function failureReason(errors: StatusError[]): string {
  if (errors.some((e) => e.code === WINDOW_CLOSED_ERROR_CODE)) return WINDOW_CLOSED_REASON;
  const first = errors[0];
  const detail = first?.title ?? "no reason given";
  return `WhatsApp did not deliver the alert: ${detail}${first?.code ? ` (error ${first.code})` : ""}.`;
}

/**
 * The WhatsApp adapter, plus what alert delivery needs to know about the customer service window.
 *
 * Every message a user sends is recorded in {@link WhatsAppWindow}, so delivery can tell an open
 * window from a closed one before sending. Meta accepts a send outside the window and fails it
 * afterwards in a `failed` status, which the stock adapter drops: here a failed status for an alert
 * message marks that alert's delivery failed. The API keeps the failure if the bot's own report of
 * the send lands after it. With an alert template configured, a card Meta fails for the window is
 * sent again as the template instead.
 */
export class NocturneWhatsAppAdapter extends WhatsAppAdapter {
  /** The approved template an alert is sent as outside the window, or null when none is configured. */
  readonly alertTemplate: AlertTemplate | null;

  constructor(
    config: ConstructorParameters<typeof WhatsAppAdapter>[0] & {
      alertTemplate?: AlertTemplate | null;
    }
  ) {
    const { alertTemplate, ...adapterConfig } = config;
    super(adapterConfig);
    this.alertTemplate = alertTemplate ?? null;
    // The stock adapter keeps every message of a thread in the bot's state, which must hold no
    // health data (see purgeThreadHistory). Its type fixes the flag to true, so it is set here.
    Reflect.set(this, "persistThreadHistory", false);
  }

  override async handleWebhook(request: Request, options?: WebhookOptions): Promise<Response> {
    const body = request.method === "POST" ? await request.clone().text() : null;
    const response = await super.handleWebhook(request, options);
    // Only a 2xx response means the signature was verified; anything else may be forged. A failure
    // left unreported answers 500, so Meta delivers the whole batch again: the messages in it are
    // deduplicated for ten minutes, a button reply in it runs again.
    if (body !== null && response.ok && !(await this.reportStatuses(body))) {
      return new Response("A failed alert could not be reported", { status: 500 });
    }
    return response;
  }

  protected override async resolve(
    ...args: Parameters<WhatsAppAdapter["resolve"]>
  ): ReturnType<WhatsAppAdapter["resolve"]> {
    const identity = await super.resolve(...args);
    const [inbound, , phoneNumberId] = args;
    const window = this.window();
    if (identity && window && WINDOW_OPENING_TYPES.has(inbound.type)) {
      const sentAt = Number.parseInt(inbound.timestamp, 10) * 1000;
      const threadId = this.encodeThreadId({ phoneNumberId, userWaId: identity.userId });
      await window
        .recordInbound(threadId, Number.isFinite(sentAt) ? sentAt : Date.now())
        .catch((error: unknown) =>
          this.logger.warn("Failed to record a WhatsApp message time", { error })
        );
    }
    return identity;
  }

  /**
   * A template's quick reply comes back as its payload alone. A payload the bot wrote carries the
   * action and value of a card button, so the reply runs that button's handler.
   */
  protected override handleButtonResponse(
    ...args: Parameters<WhatsAppAdapter["handleButtonResponse"]>
  ): ReturnType<WhatsAppAdapter["handleButtonResponse"]> {
    const [inbound, ...rest] = args;
    const action = inbound.button ? readTemplatePayload(inbound.button.payload) : null;
    if (!inbound.button || !action) return super.handleButtonResponse(...args);
    return super.handleButtonResponse(
      { ...inbound, button: { ...inbound.button, payload: action.actionId, text: action.value } },
      ...rest
    );
  }

  /**
   * A thread names the user as their identity reads on an incoming message: a phone number as a
   * bare `wa_id`. A destination typed in E.164 drops its `+` here, so both reach the same thread.
   */
  override async openDM(userId: string): Promise<string> {
    return super.openDM(userId.replace(/^\+/, ""));
  }

  /**
   * Where the user is reachable now: the stored route when Meta reported a changed number or a
   * business-scoped ID, else the thread's. The stock adapter logs a failed read of the route and
   * sends to the thread's number, which may now belong to someone else, so the read is made here
   * and a failure refuses the send.
   *
   * Meta prepends the business number's country code to a `to` without a leading `+`, so a bare
   * `wa_id` from another country reaches a different number. Every phone number goes out with one.
   */
  protected override async recipient(
    ...args: Parameters<WhatsAppAdapter["recipient"]>
  ): ReturnType<WhatsAppAdapter["recipient"]> {
    const recipient = (await this.storedRecipient(...args)) ?? (await super.recipient(...args));
    return recipient.to && /^\d+$/.test(recipient.to)
      ? { ...recipient, to: `+${recipient.to}` }
      : recipient;
  }

  /**
   * The recipient the stored route names, or null when none is stored. Throws when the route cannot
   * be read. With no stored route, `super.recipient` reads the route again for the business-scoped
   * ID fallback, because the upstream pattern that tells an ID from a number is not exported.
   */
  private async storedRecipient(
    ...args: Parameters<WhatsAppAdapter["recipient"]>
  ): Promise<Awaited<ReturnType<WhatsAppAdapter["recipient"]>> | null> {
    if (!this.chat)
      throw new Error("The WhatsApp adapter holds no bot state to read the recipient's route from");
    const { phoneNumberId, userWaId } = this.outboundThread(...args);
    const route = await this.chat
      .getState()
      .get<{ bsuid?: string; parent?: string; phone?: string }>(
        this["key"]("route", phoneNumberId, userWaId)
      );
    const recipient = route?.bsuid ?? route?.parent;
    if (!route?.phone && !recipient) return null;
    return { ...(route?.phone ? { to: route.phone } : {}), ...(recipient ? { recipient } : {}) };
  }

  private window(): WhatsAppWindow | null {
    return this.chat ? new WhatsAppWindow(this.chat.getState()) : null;
  }

  /**
   * Whether the bot first tried to report this status over {@link REPORT_RETRY_MS} ago. Unknown is
   * no.
   */
  private async pastRetrying(window: WhatsAppWindow, messageId: string): Promise<boolean> {
    const now = Date.now();
    try {
      return now - (await window.firstReportAttempt(messageId, now)) > REPORT_RETRY_MS;
    } catch (error) {
      this.logger.warn("Failed to read when a WhatsApp status was first reported", {
        error,
      });
      return false;
    }
  }

  /** False when a failed alert could not be reported and should be delivered again. */
  private async reportStatuses(body: string): Promise<boolean> {
    const window = this.window();
    if (!window) return true;

    let reported = true;
    for (const status of statusUpdates(body)) {
      let alert: SentAlert | null = null;
      try {
        if (status.status === "delivered" || status.status === "read") {
          await window.forgetSent(status.id);
          continue;
        }
        if (status.status !== "failed") continue;

        const windowClosed = status.errors.some((e) => e.code === WINDOW_CLOSED_ERROR_CODE);
        alert = await window.sentAlert(status.id);
        if (!alert) {
          await window.rememberEarlyFailure(status.id, {
            reason: failureReason(status.errors),
            failure: metaFailureOf(status.errors.map((e) => e.code)),
            windowClosed,
          });
          alert = await window.sentAlert(status.id);
          if (!alert) continue;
        }
        if (windowClosed) {
          await window.recordClosed(alert.threadId, alert.sentAt);
          if (alert.fallback && this.alertTemplate) {
            await this.sendFallback(window, alert, this.alertTemplate, status.id);
            await window.forgetSent(status.id).catch((e: unknown) =>
              this.logger.warn("Failed to forget a WhatsApp alert", {
                deliveryId: alert?.deliveryId,
                error: e,
              })
            );
            continue;
          }
        }
        await getScopedApiFactory()(alert.tenantSlug).alerts.markFailed(alert.deliveryId, {
          error: fitFailureError(failureReason(status.errors)),
          platformMessageId: status.id,
          failure: metaFailureOf(status.errors.map((e) => e.code)),
        });
        await window.forgetSent(status.id);
      } catch (error) {
        this.logger.error("Failed to report a WhatsApp alert's status", {
          deliveryId: alert?.deliveryId,
          error,
        });
        if (status.status !== "failed") continue;
        // No retry can land a report the API refused itself (the delivery or its tenant is gone),
        // and one refused for over an hour is given up.
        if (!isRefusal(error) && !(await this.pastRetrying(window, status.id))) reported = false;
        else
          await window.forgetSent(status.id).catch((e: unknown) =>
            this.logger.warn("Failed to forget a WhatsApp alert", {
              deliveryId: alert?.deliveryId,
              error: e,
            })
          );
      }
    }
    return reported;
  }

  /**
   * Sends a card Meta failed for the window again as the template, built from the delivery's
   * payload as the API holds it, and records it on the same delivery. Only under the claim on the
   * card (see {@link WhatsAppWindow.claimFallback}). A template Meta refuses marks the delivery
   * failed with Meta's reason. Once the template is sent nothing here throws, so a retry of the
   * webhook cannot send it twice.
   */
  private async sendFallback(
    window: WhatsAppWindow,
    card: SentAlert,
    template: AlertTemplate,
    cardId: string
  ) {
    const alerts = getScopedApiFactory()(card.tenantSlug).alerts;
    const payload = parseAlertPayload(await alerts.getDeliveryPayload(card.deliveryId));
    const message = payload
      ? alertTemplateMessage(template, payload, card.unit ?? UNKNOWN_DISPLAY.unit)
      : null;
    if (!message) {
      await alerts.markFailed(card.deliveryId, {
        error: WINDOW_CLOSED_REASON,
        platformMessageId: cardId,
        failure: ChatSendFailure.Refused,
      });
      return;
    }
    if (!(await window.claimFallback(cardId))) return;

    const sentAt = Date.now();
    let sentId: string;
    try {
      sentId = (await this.sendTemplate(card.threadId, message)).id;
    } catch (error) {
      const text = sendFailureText(error, { threadId: card.threadId });
      this.logger.error("The WhatsApp alert template failed", {
        deliveryId: card.deliveryId,
        error: text.log,
      });
      // After a refusal nothing went out, so a retry that the report below may need is free to
      // send it. Any other error can follow a template that went out: the claim is kept.
      if (isRefusedUnsent(error)) {
        await window.releaseFallback(cardId).catch((e: unknown) =>
          this.logger.warn("Failed to release a WhatsApp template claim", {
            deliveryId: card.deliveryId,
            error: e,
          })
        );
      }
      await alerts.markFailed(card.deliveryId, {
        error: fitFailureError(text.reason),
        platformMessageId: cardId,
        failure: sendFailureOf(error),
      });
      return;
    }
    const early = await window
      .rememberSent(sentId, {
        deliveryId: card.deliveryId,
        tenantSlug: card.tenantSlug,
        threadId: card.threadId,
        sentAt,
      })
      .then(() => window.takeEarlyFailure(sentId))
      .catch((error: unknown) => {
        this.logger.error("Failed to remember a sent WhatsApp alert", {
          deliveryId: card.deliveryId,
          error,
        });
        return null;
      });
    const recorded = early
      ? alerts.markFailed(card.deliveryId, {
          error: fitFailureError(early.reason),
          platformMessageId: sentId,
          failure: early.failure,
        })
      : alerts.markDelivered(card.deliveryId, { platformMessageId: sentId });
    await recorded.catch((error: unknown) =>
      this.logger.error("Failed to record a WhatsApp alert template's outcome", {
        deliveryId: card.deliveryId,
        error,
      })
    );
  }
}
