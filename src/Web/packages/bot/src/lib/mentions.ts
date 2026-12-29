/**
 * `name` as it reads, with a zero-width space after each character a platform starts a mention
 * with.
 */
export const withoutMentions = (name: string): string => name.replace(/[@<]/g, "$&\u200B");
