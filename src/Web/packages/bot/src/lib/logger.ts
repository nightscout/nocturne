import winston from "winston";
import { unaddressedFields } from "./unaddressed-log.js";

let instance: winston.Logger | null = null;

/**
 * Every line goes through it, whoever writes it: no log names where a message goes. A line it
 * cannot read is not written as it came, and does not throw into the code that logs a failure.
 */
const withoutAddresses = winston.format((info) => {
  try {
    return Object.assign(info, unaddressedFields(info));
  } catch {
    const { level } = info;
    return { level, message: "A log line could not be read", [Symbol.for("level")]: level };
  }
});

export function createLogger(): winston.Logger {
  if (instance) return instance;

  const isDev = process.env.NODE_ENV !== "production";
  instance = winston.createLogger({
    level: process.env.LOG_LEVEL ?? "info",
    format: winston.format.combine(
      winston.format.errors({ stack: true }),
      withoutAddresses(),
      winston.format.timestamp(),
      isDev ? winston.format.simple() : winston.format.json()
    ),
    transports: [new winston.transports.Console()],
  });

  return instance;
}
