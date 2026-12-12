// Apple has one issuer and names its own scopes; the Apple logo on a black button is what its
// sign-in button guidelines ask for. The name is a brand, kept out of the translation catalog so
// the dialog can tell whether the admin changed it.
export const APPLE_PRESET = {
  // @wc-ignore
  name: "Apple",
  issuerUrl: "https://appleid.apple.com",
  scopes: "openid name email",
  icon: "apple",
  buttonColor: "#000000",
} as const;
