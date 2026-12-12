// The rows that only the lost key ring could read go with it: a kept authenticator row would still
// demand a code no one can check, and a kept signing key row would stop every signed peer request.
// Trusted devices go too, as they do when a person removes an authenticator. Stored sign-in
// providers stay enabled: their identities keep counting as a way to sign in, so the tenant never
// reads as one without an owner and first-run setup stays closed.
export const RESET_KEY_RING_SQL =
    'DELETE FROM "DataProtectionKeys"; DELETE FROM totp_credentials; DELETE FROM trusted_devices; DELETE FROM peer_signing_keys';
