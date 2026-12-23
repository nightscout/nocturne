/** The sentences the sign-in and access remote functions send to the page; see `remote-messages`. */

export function usernameMissing(): string {
  return "Enter your username.";
}

export function recoveryCodeMissing(): string {
  return "Enter your code.";
}

export function authenticatorCodeInvalid(): string {
  return "Enter the 6-digit code from your authenticator app.";
}

/** Does not say which of the two was wrong, as the API does not. */
export function recoveryCodeRejected(): string {
  return "This username and recovery code do not match.";
}

export function notAMember(): string {
  return "Your account is not a member here. Go back to sign in, or request membership.";
}

export function authenticatorCodeRejected(): string {
  return "The code was not accepted. Type the current code from your app. If this does not work, go back and sign in again.";
}

export function guestCodeMissing(): string {
  return "Enter the code that you got.";
}

export function guestCodeRejected(): string {
  return "This code did not work. It expired, a person used it, or you typed it differently. Ask the person who shared it for a new code.";
}

export function guestCodeUnchecked(): string {
  return "Could not check this code. Wait a moment and try again.";
}

export function deviceCodeMissing(): string {
  return "Enter the code from your device.";
}

export function deviceCodeInvalid(): string {
  return "This device code is not valid, or it expired. Check the code and try again.";
}

export function appNotLoaded(): string {
  return "Could not load the details of this app.";
}

export function authorizationInvalid(): string {
  return "The authorization request is not valid.";
}

export function authorizationUnexpected(status: number): string {
  return `The authorization server sent an unexpected response (status ${status}).`;
}

export function discordNotSetUp(): string {
  return "Discord sign-in is not configured on this server.";
}

export function instanceNotFound(): string {
  return "Could not tell which Nocturne instance this address belongs to.";
}

export function instanceNameInvalid(): string {
  return "Enter a valid instance name. Use only letters, digits and hyphens.";
}

export function baseDomainMissing(): string {
  // @wc-include
  return "The server has no BASE_DOMAIN setting. Ask the operator of the server to set it.";
}

export function discordLinkIncomplete(): string {
  return "The answer from Discord is not complete. Start the link again.";
}

export function discordLinkExpired(): string {
  return "This Discord link is not valid, or it expired. Start the link again.";
}

export function discordCredentialsMissing(): string {
  return "Discord sign-in is not configured. Set the Discord credentials in Platform > Administration > Integrations (or DISCORD_APPLICATION_ID and DISCORD_CLIENT_SECRET), and set BASE_DOMAIN.";
}

export function discordRefused(): string {
  return "Discord did not complete the sign-in. Start the link again.";
}

export function discordLinkNotMade(): string {
  return "Could not link your Discord account. Start the link again.";
}
