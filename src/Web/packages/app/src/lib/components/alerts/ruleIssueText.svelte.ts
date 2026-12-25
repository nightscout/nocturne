export function wholeNumberBetweenMessage(min: number, max: number): string {
  return `Enter a whole number from ${min} to ${max}.`;
}

export function wholeNumberOfMinutesMessage(): string {
  return "Enter a whole number of minutes.";
}

export function channelAddressNotSentMessage(): string {
  return "This page does not have the addresses of the channels. Load the page again, then make your change.";
}

export function deviceKindMissingMessage(): string {
  return "The Device channel has no device kind selected. Choose a kind or remove the channel.";
}
