// What the open settings page asks the feeder, over the Pebble app's page-to-PebbleKit JS messages.

var MessageType = Object.freeze({
  // Sign in to `serverUrl`, the address in the page's field, and allow `features`, the ones that are
  // turned on in the page.
  SignIn: 'SignIn',
  Status: 'Status'
});

// Answers with the sign-in's state at once: the Pebble app gives up on a reply after 30 seconds,
// and the first request to a new server waits for the person to allow it.
function answer(feeder, message) {
  switch (message && message.type) {
    case MessageType.SignIn:
      feeder.signIn(message.serverUrl, message.features);
      return feeder.signInStatus();
    case MessageType.Status:
      feeder.retrySignIn();
      return feeder.signInStatus();
    default:
      return { error: 'unknown message' };
  }
}

module.exports = { MessageType: MessageType, answer: answer };
