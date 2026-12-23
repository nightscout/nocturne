/**
 * Authentication Remote Functions
 *
 * Server-side functions for handling authentication using SvelteKit's remote functions. These use
 * Zod for validation and the API client for backend communication.
 *
 * Password-based auth has been removed in favor of passkey authentication. Passkey WebAuthn
 * ceremony functions are in the generated remote functions (passkeys.generated.remote.ts). The
 * WebAuthn browser API calls (startRegistration/startAuthentication) run client-side in the
 * components.
 */

import { z } from "zod";
import { query, command, form, getRequestEvent } from "$app/server";
import { invalid, redirect } from "@sveltejs/kit";

import type { OidcProviderInfo } from "@nocturne/api-client";
import { logout } from "#lib/api/generated/oidcs.generated.remote.js";
import { recoveryVerify } from "#lib/api/generated/passkeys.generated.remote.js";
import { login } from "#lib/api/generated/totps.generated.remote.js";
import { clearAuthCookies } from "#lib/config/auth-cookies.js";
import { errorStatus } from "#lib/forms/submit-error.js";
import { rateLimitedError } from "#lib/forms/submit-messages.svelte.js";
import { recoveryEnrolmentAddress } from "#lib/navigation/recovery-enrolment.js";
import { classifyRecoveryError, type RecoveryFailure } from "./recovery-error";
import { classifyAuthenticatorError, type AuthenticatorFailure } from "./authenticator-error";

const RECOVERY_FAILURE_MESSAGES: Record<RecoveryFailure, () => string> = {
  // The API deliberately doesn't say which of the two was wrong.
  rejected: () => "That username and recovery code don't match.",
  "rate-limited": rateLimitedError,
};

const AUTHENTICATOR_FAILURE_MESSAGES: Record<AuthenticatorFailure, () => string> = {
  "not-a-member": () =>
    "Your account isn't a member here. Go back to sign in, or request membership.",
  "rate-limited": rateLimitedError,
  rejected: () =>
    "The code was not accepted. Type the current code from your app. If this does not work, go back and sign in again.",
};

// ============================================================================
// Helper Functions
// ============================================================================

/** Safely call API and handle connection errors */
async function safeApiCall<T>(fn: () => Promise<T>, fallback?: T): Promise<T | null> {
  try {
    return await fn();
  } catch (error) {
    // Log error but don't expose details to client
    console.error("API call failed:", error);

    // Check for specific error types
    if (error instanceof Error) {
      // Connection refused or network error
      if (error.message.includes("ECONNREFUSED") || error.message.includes("fetch failed")) {
        console.error("Cannot connect to API server");
      }
    }

    if (fallback !== undefined) {
      return fallback;
    }

    return null;
  }
}

// ============================================================================
// Query Functions
// ============================================================================

/** Get OIDC provider configuration Returns enabled OIDC providers for external authentication */
export const getOidcProviders = query(async () => {
  const result = await safeApiCall(async () => {
    const providers = await getRequestEvent().locals.apiClient.oidc.getProviders();
    return {
      enabled: providers && providers.length > 0,
      providers: providers ?? [],
    };
  });

  // Return safe defaults if API is unavailable
  const providers: OidcProviderInfo[] = [];
  return result ?? { enabled: false, providers };
});

/**
 * Get current authentication state Used to check if user is already logged in. `unreadable` is set
 * when the API could not be asked, so "not signed in" is then not an answer.
 */
export const getAuthState = query(async () => {
  const event = getRequestEvent();
  if (!event) {
    return { isAuthenticated: false, unreadable: true, user: null };
  }

  return {
    isAuthenticated: event.locals.isAuthenticated ?? false,
    unreadable: event.locals.sessionUnreadable === true,
    user: event.locals.user ?? null,
  };
});

/**
 * Get current session info Used by client-side store to check authentication state. `unavailable`
 * is set when the API could not answer, so an error is never read as "signed out".
 */
export const getSessionInfo = query(async () => {
  const event = getRequestEvent();
  if (!event) {
    return { isAuthenticated: false, unavailable: true, user: null };
  }

  try {
    const session = await event.locals.apiClient.oidc.getSession();
    return {
      isAuthenticated: session?.isAuthenticated ?? false,
      unavailable: false,
      subjectId: session?.subjectId,
      name: session?.name,
      email: session?.email,
      avatarUrl: session?.avatarUrl,
      roles: session?.roles ?? [],
      permissions: session?.permissions ?? [],
      expiresAt: session?.expiresAt,
    };
  } catch (error) {
    console.error("Failed to get session:", error);
    return { isAuthenticated: false, unavailable: true, user: null };
  }
});

/** Get available OIDC providers */
export const getProvidersInfo = query(async () => {
  try {
    const providers = await getRequestEvent().locals.apiClient.oidc.getProviders();
    return {
      providers:
        providers?.map((p) => ({
          id: p.id,
          name: p.name,
          icon: p.icon,
          buttonColor: p.buttonColor,
          buttonForegroundColor: p.buttonForegroundColor,
          isNocturneRelay: p.isNocturneRelay,
          upstream: p.upstream,
          besideDirect: p.besideDirect,
          admitsOnlyKnownAccounts: p.admitsOnlyKnownAccounts,
        })) ?? [],
    };
  } catch (error) {
    console.error("Failed to get providers:", error);
    return { providers: [] };
  }
});

/**
 * Refresh the current session tokens. `refused` is true only when the API refused the refresh token
 * (401); any other failure (an outage, a timeout) leaves it false. A refusal alone does not say the
 * session is gone: another tab can have rotated the token first.
 */
export const refreshSession = command(async () => {
  const event = getRequestEvent();
  if (!event) {
    return { success: false as const, refused: false };
  }

  try {
    const result = await event.locals.apiClient.oidc.refresh();

    // Cookie propagation is handled automatically by propagateAuthCookies
    // (configured via responseCookies in the API client factory). The API's
    // Set-Cookie headers include the correct Domain attribute (e.g.
    // ".nocturne.run") so cookies update in-place rather than creating
    // duplicate domain-scoped cookies that lead to stale/revoked tokens
    // being sent on subsequent requests.

    return {
      success: true as const,
      expiresAt: result.expiresAt,
    };
  } catch (error) {
    console.error("Failed to refresh session:", error);
    return { success: false as const, refused: errorStatus(error) === 401 };
  }
});

/** Logout and clear session cookies */
export const logoutSession = command(z.string().optional(), async (_providerId) => {
  const event = getRequestEvent();
  if (!event) {
    return { success: false };
  }

  try {
    await logout();

    clearAuthCookies(event.cookies);

    return { success: true };
  } catch (error) {
    console.error("Failed to logout:", error);

    // Still clear cookies even if backend call fails
    clearAuthCookies(event.cookies);

    return { success: true };
  }
});

// ============================================================================
// Form Functions
// ============================================================================

/** Recovery-code sign-in fields. */
const recoveryCodeSchema = z.object({
  username: z.string().trim().min(1, "Enter your username"),
  code: z.string().trim().min(1, "Enter your code"),
});

/**
 * Authenticator-code fields. The account is named by the step-up token the passkey step returned,
 * not by the person signing in, because the code alone is not a sign-in method.
 */
const authenticatorSchema = z.object({
  stepUpToken: z.string().min(1),
  code: z
    .string()
    .trim()
    .regex(/^\d{6}$/, "Enter the 6-digit code from your authenticator app"),
  trustDevice: z.boolean().optional(),
});

/**
 * Sign in with a recovery code.
 *
 * Verified on the server, so it works with JavaScript disabled: a plain post is redirected to the
 * enrolment page, and a rejected code comes back as a field-level issue on the re-rendered page. An
 * enhanced submit gets the address back instead, because the sign-in form moves on only while it is
 * still on screen (see `lateSignIn`).
 *
 * A spent code buys a recovery session, which authorizes one enrolment and no session, so the
 * destination is the enrolment page and not the page the visitor asked for: that one needs a
 * session, which the new sign-in method gets them.
 */
export const signInWithRecoveryCode = form(recoveryCodeSchema, async (data, issue) => {
  let failure: RecoveryFailure | null = null;
  try {
    const result = await recoveryVerify({
      username: data.username,
      code: data.code,
    });
    if (result?.success !== true) failure = "rejected";
  } catch (err) {
    failure = classifyRecoveryError(err);
    // This line logs the status only. The generated call logs a failure it does not map (a 5xx or a
    // transport failure) with the API's response, which for this endpoint is a ProblemDetails with no
    // request echo, so neither the username nor the code reaches the log.
    console.error("Recovery code sign-in failed with status:", errorStatus(err) ?? "none");
  }

  if (failure) invalid(issue.code(RECOVERY_FAILURE_MESSAGES[failure]()));

  const enrolment = recoveryEnrolmentAddress(data.username);
  if (!getRequestEvent().isRemoteRequest) redirect(303, enrolment);
  return { enrolment };
});

/**
 * Finish signing in with a code from an authenticator app, after the passkey step returned a
 * step-up token. It does not redirect: the sign-in form moves on only while it is still on screen
 * (see `lateSignIn`). Answers the member's first recovery codes when this sign-in issued them, and
 * none otherwise.
 */
export const signInWithAuthenticator = form(authenticatorSchema, async (data, issue) => {
  let failure: AuthenticatorFailure = "rejected";
  try {
    const result = await login({
      stepUpToken: data.stepUpToken,
      code: data.code,
      trustDevice: data.trustDevice === true,
      showsRecoveryCodes: true,
    });
    if (result?.success === true) return { recoveryCodes: result.recoveryCodes ?? [] };
  } catch (err) {
    failure = classifyAuthenticatorError(err);
    console.error("Authenticator sign-in failed with status:", errorStatus(err) ?? "none");
  }

  invalid(issue.code(AUTHENTICATOR_FAILURE_MESSAGES[failure]()));
});

/**
 * Validates the session a passkey sign-in has just opened, after the passkey completion endpoint
 * answered. Takes no input: the browser already holds the auth cookies, set by that endpoint's
 * Set-Cookie headers with the correct Domain attribute. Reading the session here lets
 * propagateAuthCookies forward any rotated tokens with the same domain, so a stale or revoked token
 * does not linger on the parent domain. Answers whether the session is authenticated.
 */
export const setAuthCookies = command(async () => {
  const event = getRequestEvent();
  if (!event) {
    return { success: false };
  }

  try {
    const session = await event.locals.apiClient.oidc.getSession();
    return { success: session?.isAuthenticated ?? false };
  } catch {
    // A session that will not validate is the answer, not an error to report:
    // the caller's next step is to sign in either way.
    return { success: false };
  }
});
