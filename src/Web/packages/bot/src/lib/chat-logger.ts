import type { Logger } from "chat";
import { createLogger } from "./logger.js";

/**
 * The bot's log for the chat library and its adapters, which write to the console themselves when
 * they get none. Their debug lines stay out at every level: many hold what people write.
 */
export function createChatLogger(prefix: string): Logger {
  const write =
    (level: "info" | "warn" | "error") =>
    (message: string, ...details: unknown[]) => {
      const [first, ...rest] = details;
      const fields =
        rest.length === 0 && typeof first === "object" && !(first instanceof Error)
          ? first
          : details.length > 0 && { details };
      createLogger()[level](`[${prefix}] ${message}`, { ...fields });
    };
  return {
    child: (name) => createChatLogger(`${prefix} ${name}`),
    debug: () => {},
    info: write("info"),
    warn: write("warn"),
    error: write("error"),
  };
}
