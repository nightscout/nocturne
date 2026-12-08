// The rows that only the lost key ring could read go with it: a kept authenticator row would still
// demand a code no one can check, and a kept signing key row would stop every signed peer request.
// Trusted devices go too, as they do when a person removes an authenticator. A stored provider keeps
// its row but is turned off, since its client secret cannot be read; config-synced rows hold no secret.
export const RESET_KEY_RING_SQL =
    'DELETE FROM "DataProtectionKeys"; DELETE FROM totp_credentials; DELETE FROM trusted_devices; DELETE FROM peer_signing_keys; UPDATE oidc_providers SET is_enabled = false WHERE client_secret_encrypted IS NOT NULL';
