import type { Chat, SlashCommandEvent } from "chat";
import { GlucoseCard } from "../cards/glucose.js";
import { createLogger } from "../lib/logger.js";
import { settled } from "../lib/settled.js";
import { getApi } from "../lib/request-context.js";
import { linkDisplay } from "../lib/link-display.js";
import { requireLink } from "../lib/require-link.js";

const logger = createLogger();

export function registerGlucoseCommands(bot: Chat) {
  const handleBg = async (event: SlashCommandEvent) => {
    await requireLink(event, async (link) => {
      try {
        const result = await getApi().sensorGlucose.getLatestAsLinkedMember(link.id, {
          platform: event.adapter.name,
          platformUserId: event.user.userId,
        });

        if (!result.permitted) {
          await event.channel.postEphemeral(
            event.user,
            `You do not have permission to see the glucose of ${link.displayName}.`,
            { fallbackToDM: true }
          );
          return;
        }

        if (!result.data) {
          await event.channel.post(`There is no current glucose value for ${link.displayName}.`);
          return;
        }

        const { unit } = await linkDisplay(link, event);
        const card = GlucoseCard({ reading: result.data, unit });
        await event.channel.post(card);
      } catch (err) {
        logger.error("Error handling /bg command:", err);
        await event.channel.post("Failed to fetch glucose data. Please try again.");
      }
    });
  };

  bot.onSlashCommand("/bg", settled("/bg", handleBg));
  bot.onSlashCommand("/glucose", settled("/glucose", handleBg));
}
