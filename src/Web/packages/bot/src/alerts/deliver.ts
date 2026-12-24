import type { Chat } from "chat";
import type { BotApiClient, ChatAlertDispatch } from "../types.js";
import { AlertCard } from "../cards/alert.js";
import { withAlertAccent } from "../lib/severity.js";
import { withAlertSend } from "../lib/alert-send.js";
import { RelayDiscordError } from "../adapters/relay-discord.js";
import { createLogger } from "../lib/logger.js";
import { reportOutcome } from "../lib/alert-report.js";
import { errorMessage, fitFailureError } from "../lib/error-message.js";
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

/**
 * Delivers alerts through an initialised bot. Given one that is not, a WhatsApp send skips the
 * stored route and goes to the number on the thread.
 */
export class AlertDeliveryHandler {
  constructor(
    private bot: Chat,
    private api: BotApiClient,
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
   * Sends the alert and records its outcome. Once the platform took the message, no error reports the
   * delivery failed: it is in the chat. `onTaken` is called at that point.
   */
  async deliver(event: ChatAlertDispatch, onTaken?: () => void): Promise<void> {
    const { deliveryId, channelType, destination, payload, recipient } = event;
    const window = channelType === "whatsapp_dm" ? new WhatsAppWindow(this.bot.getState()) : null;
    let threadId: string | undefined;
    let sentAt: number;
    let sentId: string | undefined;

    try {
      const target = await this.target(channelType, destination);
      threadId = target.id;

      if (window && (await this.knownClosed(window, threadId))) {
        await this.sendTemplateOrFail(event, window, threadId, undefined, onTaken);
        return;
      }

      sentAt = Date.now();
      const card = AlertCard({ payload, recipient });
      const sent = await withAlertSend(() => withAlertAccent(payload.severity, () => target.post(card)));
      sentId = sent?.id;
    } catch (err) {
      logger.error(`Alert delivery failed for ${deliveryId}:`, err);
      if (window && threadId && isWindowClosedError(err)) {
        await window
          .recordClosed(threadId, Date.now())
          .catch((e: unknown) => logger.error("Failed to record a closed WhatsApp window:", e));
        await this.sendTemplateOrFail(event, window, threadId, undefined, onTaken);
        return;
      }
      await this.fail(deliveryId, errorMessage(err), undefined, err instanceof RelayDiscordError ? err : undefined);
      return;
    }

    if (window && sentId) {
      const template = this.whatsapp()?.alertTemplate;
      const early = await this.rememberSent(window, sentId, {
        deliveryId,
        tenantSlug: event.tenantSlug,
        threadId,
        sentAt,
        ...(template && alertTemplateMessage(template, payload) ? { fallback: true } : {}),
      });
      if (early) {
        await window
          .forgetSent(sentId)
          .catch((e: unknown) => logger.error("Failed to forget a WhatsApp alert:", e));
        if (!early.windowClosed) {
          await this.fail(deliveryId, early.reason, sentId);
          return;
        }
        await window
          .recordClosed(threadId, sentAt)
          .catch((e: unknown) => logger.error("Failed to record a closed WhatsApp window:", e));
        await this.sendTemplateOrFail(event, window, threadId, sentId, onTaken);
        return;
      }
    }

    onTaken?.();
    logger.info(`Alert delivered via ${channelType} to ${destination}`);
    await this.recordDelivered(deliveryId, sentId);
  }

  /** Remembers a sent alert for a later failed status, and gives the failure Meta already reported for it. */
  private rememberSent(window: WhatsAppWindow, messageId: string, alert: SentAlert): Promise<EarlyFailure | null> {
    return window
      .rememberSent(messageId, alert)
      .then(() => window.takeEarlyFailure(messageId))
      .catch((e: unknown) => {
        logger.error("Failed to remember a sent WhatsApp alert:", e);
        return null;
      });
  }

  private async recordDelivered(deliveryId: string, platformMessageId: string | undefined): Promise<void> {
    await reportOutcome(() => this.api.alerts.markDelivered(deliveryId, { platformMessageId })).catch((e: unknown) =>
      logger.error(`Failed to record alert ${deliveryId} as delivered:`, e),
    );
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
    onTaken?: () => void,
  ): Promise<void> {
    const adapter = this.whatsapp();
    const message = adapter?.alertTemplate ? alertTemplateMessage(adapter.alertTemplate, event.payload) : null;
    if (!adapter || !message) {
      await this.fail(event.deliveryId, WINDOW_CLOSED_REASON, failedCardId);
      return;
    }
    if (failedCardId !== undefined) {
      const claimed = await window.claimFallback(failedCardId).catch((e: unknown) => {
        logger.error("Failed to claim the WhatsApp alert template:", e);
        return null;
      });
      if (claimed === false) return;
      if (claimed === null) {
        await this.fail(event.deliveryId, WINDOW_CLOSED_REASON, failedCardId);
        return;
      }
    }

    const sentAt = Date.now();
    let sentId: string;
    try {
      sentId = (await adapter.sendTemplate(threadId, message)).id;
    } catch (err) {
      logger.error(`The alert template failed for ${event.deliveryId}:`, err);
      await this.fail(event.deliveryId, errorMessage(err), failedCardId);
      return;
    }
    const early = await this.rememberSent(window, sentId, {
      deliveryId: event.deliveryId,
      tenantSlug: event.tenantSlug,
      threadId,
      sentAt,
    });
    if (early) {
      await this.fail(event.deliveryId, early.reason, sentId);
      return;
    }
    onTaken?.();
    logger.info(`Alert delivered via whatsapp_dm as the template ${message.name}`);
    await this.recordDelivered(event.deliveryId, sentId);
  }

  /**
   * `relay`: Nocturne Relay refused the send. Its code goes to the API, and a refusal that is the
   * relay's fault, not its destination's, makes the alert fall back.
   */
  private async fail(deliveryId: string, error: string, platformMessageId?: string, relay?: RelayDiscordError): Promise<void> {
    await reportOutcome(() =>
      this.api.alerts.markFailed(deliveryId, {
        error: fitFailureError(error),
        platformMessageId,
        ...(relay ? { relayError: relay.code } : {}),
        ...(relay?.relayFault ? { relayFault: true } : {}),
      }),
    ).catch((e: unknown) => logger.error("Failed to report delivery failure:", e));
  }
}
