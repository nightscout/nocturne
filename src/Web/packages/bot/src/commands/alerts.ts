import type { Chat } from "chat";
import { AcknowledgedCard, ActiveAlertsCard } from "../cards/alert.js";
import { createLogger } from "../lib/logger.js";
import { settled } from "../lib/settled.js";
import { getApi } from "../lib/request-context.js";
import { requireLink, requireLinkForAction } from "../lib/require-link.js";
import { audienceDisplay } from "../lib/link-display.js";
import { decodeActionValue } from "../lib/action-value.js";
import type { AcknowledgementResult } from "../types.js";

const logger = createLogger();

const failed = (action: string) => `Failed to ${action}. Please try again.`;

/**
 * What the thread is told about an acknowledgement. A mute is named as one: the tapping user
 * stopped the alert only for themselves, so nobody reading the thread may take it as handled. An
 * acknowledgement credits whoever the API recorded, which is not the tapping user when it was
 * already acknowledged.
 */
function confirmation(
  result: AcknowledgementResult,
  tappedBy: string,
  wholeTenant: boolean
): { title: string; detail: string } {
  switch (result.outcome) {
    case "acknowledged": {
      if (result.alreadyAcknowledged) {
        const by = result.acknowledgedBy
          ? wholeTenant
            ? `, most recently by ${result.acknowledgedBy}`
            : ` by ${result.acknowledgedBy}`
          : "";
        return {
          title: "Already acknowledged",
          detail: wholeTenant
            ? `All alerts were already acknowledged for everyone${by}.`
            : `This alert was already acknowledged for everyone${by}.`,
        };
      }
      const by = result.acknowledgedBy ?? tappedBy;
      return {
        title: "Alert acknowledged",
        detail: wholeTenant
          ? `All alerts acknowledged for everyone by ${by}.`
          : `Acknowledged for everyone by ${by}. Any other active alerts are untouched.`,
      };
    }
    case "muted":
      return {
        title: wholeTenant ? "Alerts muted for you" : "Alert muted for you",
        detail: `Muted for ${tappedBy} only. Everyone else is still alerted, because acknowledging for everyone needs permission to manage alerts.`,
      };
    case "closed":
      return {
        title: "Nothing to acknowledge",
        detail: wholeTenant ? "There are no active alerts." : "This alert has already ended.",
      };
  }
}

export function registerAlertCommands(bot: Chat) {
  bot.onAction(
    "ack_alert",
    settled("ack_alert", async (event) => {
      await requireLinkForAction(event, async (link) => {
        const { excursionId, unreadableExcursion } = decodeActionValue(event.value);
        if (unreadableExcursion) {
          await event.thread?.postEphemeral(
            event.user,
            "Couldn't tell which alert this button is for. Nothing was acknowledged.",
            { fallbackToDM: true }
          );
          return;
        }

        const acknowledgedBy = event.user.fullName ?? "Unknown";
        let result: AcknowledgementResult;

        try {
          // A value that names no excursion at all addresses the whole tenant.
          result = await getApi().alerts.acknowledgeAsLinkedMember(link.id, {
            platform: event.adapter.name,
            platformUserId: event.user.userId,
            excursionId: excursionId ?? undefined,
            acknowledgedBy,
          });
        } catch (err) {
          logger.error("Error acknowledging alert:", err);
          await event.thread?.postEphemeral(event.user, failed("acknowledge"), {
            fallbackToDM: true,
          });
          return;
        }

        // The acknowledge has landed, so a confirmation that cannot be posted is
        // not a failure to report back as one.
        try {
          await event.thread?.post(
            AcknowledgedCard(confirmation(result, acknowledgedBy, !excursionId))
          );
        } catch (err) {
          logger.error("Acknowledged, but could not confirm in the thread:", err);
        }
      });
    })
  );

  bot.onSlashCommand(
    "/alerts",
    settled("/alerts", async (event) => {
      await requireLink(event, async (link) => {
        try {
          const result = await getApi().alerts.getActiveAsLinkedMember(link.id, {
            platform: event.adapter.name,
            platformUserId: event.user.userId,
          });

          if (!result.permitted) {
            await event.channel.postEphemeral(
              event.user,
              `You do not have permission to see the alerts of ${link.displayName}.`,
              { fallbackToDM: true }
            );
            return;
          }

          const excursions = result.data;
          if (!excursions.length) {
            await event.channel.post(`No active alerts for ${link.displayName}.`);
            return;
          }

          const clock = await audienceDisplay(link, event);
          await event.channel.post(ActiveAlertsCard({ excursions, clock }));
        } catch (err) {
          logger.error("Error handling /alerts command:", err);
          await event.channel.post(failed("fetch alerts"));
        }
      });
    })
  );
}
