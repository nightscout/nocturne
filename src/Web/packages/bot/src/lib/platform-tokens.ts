/**
 * The addresses of the chat platforms that hold a token: a Discord webhook or interaction, a Slack
 * webhook or response, and every call to Telegram. Who reads the token can act as the bot, or
 * answer in its place.
 */
const TOKEN_IN_PATH = [
  /(\/(?:webhooks|interactions)\/\d+\/)[^\s/?#"'`<>()]+/gi,
  /(\/(?:actions|app|commands|services)\/[TE][A-Z0-9]+\/\w+\/)[^\s/?#"'`<>()]+/g,
  /(\/)bot\d+(?::|%3a)[^\s/?#"'`<>()]+/gi,
];

/** `text` with the token of each platform address in it replaced. The rest of an address stays. */
export const withoutPlatformTokens = (text: string): string =>
  TOKEN_IN_PATH.reduce((shown, address) => shown.replace(address, "$1{token}"), text);
