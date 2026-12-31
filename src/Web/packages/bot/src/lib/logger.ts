import winston from "winston";
import { unaddressedFields } from "./unaddressed-log.js";

let instance: winston.Logger | null = null;

/** Every line goes through it, whoever writes it: no log names where a message goes. */
const withoutAddresses = winston.format((info) => Object.assign(info, unaddressedFields(info)));

export function createLogger(): winston.Logger {
  if (instance) return instance;

  const isDev = process.env.NODE_ENV !== "production";
  instance = winston.createLogger({
    level: process.env.LOG_LEVEL ?? "info",
    format: isDev
      ? winston.format.combine(
          withoutAddresses(),
          winston.format.timestamp(),
          winston.format.simple()
        )
      : winston.format.combine(
          winston.format.errors({ stack: true }),
          withoutAddresses(),
          winston.format.timestamp(),
          winston.format.json()
        ),
    transports: [new winston.transports.Console()],
  });

  return instance;
}
