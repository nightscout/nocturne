/**
 * The message under `key`, or undefined for a key that is not the record's own.
 *
 * Look a message up each time it is shown. A copy of the record made while its module loads is made
 * before the translations load, and stays empty or shows `[i18n-404:n]` for good.
 */
export function ownMessage(
  messages: Readonly<Record<string, string>>,
  key: string | null | undefined
): string | undefined {
  return key != null && Object.hasOwn(messages, key) ? messages[key] : undefined;
}
