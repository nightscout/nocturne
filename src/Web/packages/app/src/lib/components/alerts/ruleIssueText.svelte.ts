export function wholeNumberBetweenMessage(min: number, max: number): string {
  return `Enter a whole number from ${min} to ${max}.`;
}

export function wholeNumberOfMinutesMessage(): string {
  return "Enter a whole number of minutes.";
}

export function deviceKindMissingMessage(): string {
  return "The Device channel has no device kind selected. Choose a kind or remove the channel.";
}
