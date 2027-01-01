/**
 * The addresses of the chat platforms that hold a token: a Discord webhook or interaction, a Slack
 * webhook or response, and every call to Telegram. Who reads the token can act as the bot, or
 * answer in its place. The id before a Discord token can be any text: it is a setting, and Discord
 * refuses every answer when it is wrong. An address without a token can so run on into the next
 * one, whose own name is then no token, and the Discord pattern goes last.
 */
const TOKEN_IN_PATH = [
  /(\/(?:actions|app|commands|services)\/[TE][A-Z0-9]{5,}\/\w+\/)[^\s/?#"'`<>(),;]+/g,
  /(\/)bot\d+(?::|%3a)[^\s/?#"'`<>(),;]+/gi,
  /(\/(?:webhooks|interactions)\/[^/"'`<>(),;]*\/)(?!(?:webhooks|interactions)\/)[^\s/?#"'`<>(),;]+/gi,
];

/** `text` with the token of each platform address in it replaced. The rest of an address stays. */
export const withoutPlatformTokens = (text: string): string =>
  TOKEN_IN_PATH.reduce((shown, address) => shown.replace(address, "$1{token}"), text);
