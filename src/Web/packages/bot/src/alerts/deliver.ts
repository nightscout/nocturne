import type { Chat } from "chat";
import { ChatSendFailure } from "@nocturne/api-client";
import type { BotApiClient, ChatAlertDispatch, ChatRelayNoticeDispatch } from "../types.js";
import { relayNoticeText } from "./relay-notice.js";
import { AlertCard } from "../cards/alert.js";
import { withAlertAccent } from "../lib/severity.js";
import { UNKNOWN_RECIPIENT } from "../lib/missing-setting-text.js";
import { UNKNOWN_DISPLAY } from "../lib/reader-display.js";
import { withAlertSend } from "../lib/alert-send.js";
import { RelayDiscordError } from "../adapters/relay-discord.js";
import { createLogger } from "../lib/logger.js";
import { reportOutcome, type OutcomeReport } from "../lib/alert-report.js";
import { fitFailureError } from "../lib/error-message.js";
import { sendFailureOf, unsentFailureOf } from "../lib/send-failure.js";
import { sendFailureText } from "../lib/unaddressed.js";
import {
  WINDOW_CLOSED_REASON,
  WhatsAppWindow,
  isWindowClosedError,
  type EarlyFailure,
  type SentAlert,
} from "../whatsapp/window.js";
import { alertTemplateMessage } from "../whatsapp/alert-template.js";
import { NocturneWhatsAppAdapter } from "../adapters/nocturne-whatsapp.js";
import { channelTarget } from "../platforms/registry.js";

const logger = createLogger();

const unitOf = ({ recipient = UNKNOWN_RECIPIENT }: ChatAlertDispatch) =>
  (recipient.display ?? UNKNOWN_DISPLAY).unit;

type OnOutcome = (report: OutcomeReport) => void;

/**
 * Delivers alerts through an initialised bot. Given one that is not, a WhatsApp send skips the
 * stored route and goes to the number on the thread.
 */
export class AlertDeliveryHandler {
  constructor(
    private bot: Chat,
    private api: BotApiClient
  ) {}

  /** The thread or channel an alert goes to; see {@link channelTarget}. */
  private async target(channelType: string, destination: string) {
    const target = channelTarget(channelType);
    if (!target) {
      throw new Error(`No chat adapter delivers '${channelType}'`);
    }
    const adapterName = target.platform.name;

    if (target.kind === "channel") {
      return this.bot.channel(`${adapterName}:${destination}`);
    }

    const adapter = this.bot.getAdapter(adapterName);
    if (!adapter?.openDM) {
      throw new Error(`Adapter '${adapterName}' cannot open a direct message`);
    }
    return this.bot.thread(await adapter.openDM(destination));
  }

  /**
   * Sends the alert and records its outcome. Once the platform took the message, no error reports
   * the delivery failed: it is in the chat. `onOutcome` gets the report as soon as the outcome is
   * known, before it is made.
   */
  async deliver(event: ChatAlertDispatch, onOutcome?: OnOutcome): Promise<void> {
    const { deliveryId, channelType, destination, payload, recipient } = event;
    const window = channelType === "whatsapp_dm" ? new WhatsAppWindow(this.bot.getState()) : null;
    let threadId: string | undefined;
    let sentAt: number;
    let sentId: string | undefined;
    let posting = false;

    try {
      const target = await this.target(channelType, destination);
      threadId = target.id;

      if (window && (await this.knownClosed(window, threadId))) {
        await this.sendTemplateOrFail(event, window, threadId, undefined, onOutcome);
        return;
      }

      sentAt = Date.now();
      const card = AlertCard({ payload, recipient });
      posting = true;
      const sent = await withAlertSend(() =>
        withAlertAccent(payload.severity, () => target.post(card))
      );
      sentId = sent?.id;
    } catch (err) {
      const text = sendFailureText(err, { destination, threadId });
      logger.error(`Alert delivery failed for ${deliveryId}: ${text.log}`);
      if (window && threadId && isWindowClosedError(err)) {
        await window
          .recordClosed(threadId, Date.now())
          .catch((e: unknown) => logger.error("Failed to record a closed WhatsApp window:", e));
        await this.sendTemplateOrFail(event, window, threadId, undefined, onOutcome);
        return;
      }
      await this.fail(
        deliveryId,
        text.reason,
        posting ? sendFailureOf(err) : unsentFailureOf(err),
        undefined,
        onOutcome,
        err instanceof RelayDiscordError ? err : undefined
      );
      return;
    }

    if (window && sentId) {
      const template = this.whatsapp()?.alertTemplate;
      const unit = unitOf(event);
      const early = await this.rememberSent(window, sentId, {
        deliveryId,
        tenantSlug: event.tenantSlug,
        threadId,
        sentAt,
        ...(template && alertTemplateMessage(template, payload, unit)
          ? { fallback: true, unit }
          : {}),
      });
      if (early) {
        await window
          .forgetSent(sentId)
          .catch((e: unknown) => logger.error("Failed to forget a WhatsApp alert:", e));
        if (!early.windowClosed) {
          await this.fail(deliveryId, early.reason, early.failure, sentId, onOutcome);
          return;
        }
        await window
          .recordClosed(threadId, sentAt)
          .catch((e: unknown) => logger.error("Failed to record a closed WhatsApp window:", e));
        await this.sendTemplateOrFail(event, window, threadId, sentId, onOutcome);
        return;
      }
    }

    logger.info(`Alert delivered via ${channelType} for ${deliveryId}`);
    await this.recordDelivered(deliveryId, sentId, onOutcome, window);
  }

  /**
   * Remembers a sent alert for a later failed status, and gives the failure Meta already reported
   * for it.
   */
  private rememberSent(
    window: WhatsAppWindow,
    messageId: string,
    alert: SentAlert
  ): Promise<EarlyFailure | null> {
    return window
      .rememberSent(messageId, alert)
      .then(() => window.takeEarlyFailure(messageId))
      .catch((e: unknown) => {
        logger.error("Failed to remember a sent WhatsApp alert:", e);
        return null;
      });
  }

  /**
   * `cardWindow`: the message is a WhatsApp card, which a template can replace while this is
   * retried.
   */
  private async recordDelivered(
    deliveryId: string,
    platformMessageId: string | undefined,
    onOutcome?: OnOutcome,
    cardWindow?: WhatsAppWindow | null
  ): Promise<void> {
    const report: OutcomeReport = async () => {
      if (
        cardWindow &&
        platformMessageId &&
        (await cardWindow.isFallbackClaimed(platformMessageId).catch(() => false))
      )
        return;
      await this.api.alerts.markDelivered(deliveryId, { platformMessageId });
    };
    onOutcome?.(report);
    await reportOutcome(report).catch((e: unknown) =>
      logger.error(`Failed to record alert ${deliveryId} as delivered:`, e)
    );
  }

  /**
   * Posts a relay notice as plain text, with no card and no action, and records its outcome on the
   * delivery it names.
   */
  async deliverNotice(event: ChatRelayNoticeDispatch, onOutcome?: OnOutcome): Promise<void> {
    let posting = false;
    let threadId: string | undefined;
    let sentId: string | undefined;
    try {
      const target = await this.target(event.channelType, event.destination);
      threadId = target.id;
      posting = true;
      sentId = (await target.post(relayNoticeText(event)))?.id;
    } catch (err) {
      const text = sendFailureText(err, { destination: event.destination, threadId });
      logger.error(`Relay notice ${event.deliveryId} failed: ${text.log}`);
      const failure = posting ? sendFailureOf(err) : unsentFailureOf(err);
      await this.fail(event.deliveryId, text.reason, failure, undefined, onOutcome);
      return;
    }
    await this.recordDelivered(event.deliveryId, sentId, onOutcome);
  }

  /**
   * Whether the window is known to be closed. A state that cannot be read leaves the window
   * unknown, and the alert is sent.
   */
  private async knownClosed(window: WhatsAppWindow, threadId: string): Promise<boolean> {
    try {
      return await window.isClosed(threadId, Date.now());
    } catch (err) {
      logger.error("Could not read the WhatsApp window; sending the alert:", err);
      return false;
    }
  }

  private whatsapp(): NocturneWhatsAppAdapter | null {
    const adapter = this.bot.getAdapter("whatsapp");
    return adapter instanceof NocturneWhatsAppAdapter ? adapter : null;
  }

  /**
   * Sends the alert as the configured template, which Meta delivers outside the window, or records
   * the delivery failed for the window when no template is configured. `failedCardId` names a card
   * Meta already failed for the window, so the failure carries it, and the template is sent only
   * under the claim on that card (see {@link WhatsAppWindow.claimFallback}). A template Meta refuses
   * fails the delivery with Meta's reason. Nothing here throws once the template is sent, so the
   * caller's error handling cannot send it again or fail a delivery that went out.
   */
  private async sendTemplateOrFail(
    event: ChatAlertDispatch,
    window: WhatsAppWindow,
    threadId: string,
    failedCardId?: string,
    onOutcome?: OnOutcome
  ): Promise<void> {
    const adapter = this.whatsapp();
    const message = adapter?.alertTemplate
      ? alertTemplateMessage(adapter.alertTemplate, event.payload, unitOf(event))
      : null;
    if (!adapter || !message) {
      await this.fail(
        event.deliveryId,
        WINDOW_CLOSED_REASON,
        ChatSendFailure.Refused,
        failedCardId,
        onOutcome
      );
      return;
    }
    if (failedCardId !== undefined) {
      const claimed = await window.claimFallback(failedCardId).catch((e: unknown) => {
        logger.error("Failed to claim the WhatsApp alert template:", e);
        return null;
      });
      if (claimed === false) return;
      if (claimed === null) {
        await this.fail(
          event.deliveryId,
          WINDOW_CLOSED_REASON,
          ChatSendFailure.Refused,
          failedCardId,
          onOutcome
        );
        return;
      }
    }

    const sentAt = Date.now();
    let sentId: string;
    try {
      sentId = (await adapter.sendTemplate(threadId, message)).id;
    } catch (err) {
      const text = sendFailureText(err, { destination: event.destination, threadId });
      logger.error(`The alert template failed for ${event.deliveryId}: ${text.log}`);
      await this.fail(event.deliveryId, text.reason, sendFailureOf(err), failedCardId, onOutcome);
      return;
    }
    const early = await this.rememberSent(window, sentId, {
      deliveryId: event.deliveryId,
      tenantSlug: event.tenantSlug,
      threadId,
      sentAt,
    });
    if (early) {
      await this.fail(event.deliveryId, early.reason, early.failure, sentId, onOutcome);
      return;
    }
    logger.info(`Alert delivered via whatsapp_dm as the template ${message.name}`);
    await this.recordDelivered(event.deliveryId, sentId, onOutcome);
  }

  /**
   * `failure` says whether the API may send the alert again; an absent one is unknown to it.
   * `relay`: Nocturne Relay refused the send. Its code goes to the API, and a refusal that is the
   * relay's fault, not its destination's, makes the alert fall back.
   */
  private async fail(
    deliveryId: string,
    error: string,
    failure: ChatSendFailure | undefined,
    platformMessageId?: string,
    onOutcome?: OnOutcome,
    relay?: RelayDiscordError
  ): Promise<void> {
    const report: OutcomeReport = () =>
      this.api.alerts.markFailed(deliveryId, {
        error: fitFailureError(error),
        failure,
        platformMessageId,
        ...(relay ? { relayError: relay.code } : {}),
        ...(relay?.relayFault ? { relayFault: true } : {}),
      });
    onOutcome?.(report);
    await reportOutcome(report).catch((e: unknown) =>
      logger.error("Failed to report delivery failure:", e)
    );
  }
}
