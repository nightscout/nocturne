/** Remote functions for OAuth device authorization and consent flows */
import { getRequestEvent, query, form } from "$app/server";
import { z } from "zod";
import { error, invalid, redirect } from "@sveltejs/kit";
import { deviceApprove } from "#lib/api/generated/oAuths.generated.remote.js";
import {
  deviceAnswerRetryMessage,
  deviceCodeRetryMessage,
} from "#lib/components/auth/redeem-retry.svelte.js";
import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
import {
  appNotLoaded,
  authorizationInvalid,
  authorizationUnexpected,
  deviceCodeInvalid,
  deviceCodeMissing,
} from "#lib/api/sign-in-messages.svelte.js";
import { getOriginalHost, getOriginalProto } from "#lib/server/request-host.js";

/**
 * Whether `err` is the body of a declared OAuth error, which the generated client throws as it is. It
 * has no status, so {@link deviceCodeRetryMessage} would read the refusal as an outage.
 */
function isOAuthRefusal(err: unknown): boolean {
  return !!err && typeof err === "object" && "error" in err && typeof err.error === "string";
}

async function fetchDeviceInfo(userCode: string) {
  const { apiClient } = getRequestEvent().locals;
  try {
    return await apiClient.oAuth.getDeviceInfo(userCode);
  } catch (err) {
    console.error("Error looking up device code:", err);
    if (isOAuthRefusal(err)) throw error(400, deviceCodeInvalid());
    throw err;
  }
}

// ============================================================================
// Query Functions
// ============================================================================

/** Get device code info for the device authorization page */
export const getDeviceInfo = query(
  z.object({
    userCode: z.string().min(1),
  }),
  async ({ userCode }) => {
    try {
      return await fetchDeviceInfo(userCode);
    } catch (err) {
      const unchecked = deviceCodeRetryMessage(err);
      if (unchecked) throw error(errorStatus(err) ?? 503, unchecked);
      throw error(400, deviceCodeInvalid());
    }
  }
);

/** Get client info for the consent page */
export const getClientInfo = query(
  z.object({
    clientId: z.string().min(1),
    scope: z.string(),
  }),
  async ({ clientId, scope }) => {
    const { locals } = getRequestEvent();
    const { apiClient } = locals;

    try {
      return await apiClient.oAuth.getClientInfo(clientId, scope);
    } catch (err) {
      console.error("Error fetching client info:", err);
      throw error(400, appNotLoaded());
    }
  }
);

// ============================================================================
// Device Flow Form Functions
// ============================================================================

const deviceLookupSchema = z.object({
  user_code: z.string().min(1, { error: () => deviceCodeMissing() }),
});

/** Form handler to look up a device code */
export const lookupDeviceForm = form(deviceLookupSchema, async (data, issue) => {
  try {
    return { deviceInfo: await fetchDeviceInfo(data.user_code) };
  } catch (err) {
    invalid(issue.user_code(deviceCodeRetryMessage(err) ?? deviceCodeInvalid()));
  }
});

const deviceApproveSchema = z.object({
  user_code: z.string().min(1, { error: () => deviceCodeMissing() }),
});

function describeUndecided(err: unknown): string {
  return deviceAnswerRetryMessage(err) ?? describeSubmitError(err, deviceCodeInvalid());
}

/** Form handler to approve a device authorization request */
export const approveDeviceForm = form(deviceApproveSchema, async (data, issue) => {
  try {
    await deviceApprove({ user_code: data.user_code, approved: true });
    return { success: true };
  } catch (err) {
    console.error("Error approving device:", err);
    invalid(issue.user_code(describeUndecided(err)));
  }
});

/** Form handler to deny a device authorization request */
export const denyDeviceForm = form(deviceApproveSchema, async (data, issue) => {
  try {
    await deviceApprove({ user_code: data.user_code, approved: false });
    return { denied: true };
  } catch (err) {
    console.error("Error denying device:", err);
    invalid(issue.user_code(describeUndecided(err)));
  }
});

// ============================================================================
// Consent Flow Form Function
// ============================================================================

const consentSchema = z.object({
  client_id: z.string().min(1),
  redirect_uri: z.string().min(1),
  scope: z.string().min(1),
  state: z.string().optional(),
  code_challenge: z.string().min(1),
  approved: z.string(),
  limit_to_24_hours: z.string().optional(),
});

/** Form handler for OAuth consent approval/denial Returns the redirect URL from the API response */
export const consentForm = form(consentSchema, async (data, issue) => {
  const event = getRequestEvent();
  if (!event) {
    throw new Error("Request event not available");
  }

  const { locals } = event;
  const { apiClient } = locals;

  // Build URL-encoded body for the OAuth authorize endpoint
  const body = new URLSearchParams();
  body.set("client_id", data.client_id);
  body.set("redirect_uri", data.redirect_uri);
  body.set("scope", data.scope);
  body.set("state", data.state ?? "");
  body.set("code_challenge", data.code_challenge);
  body.set("approved", data.approved);
  if (data.limit_to_24_hours) {
    body.set("limit_to_24_hours", data.limit_to_24_hours);
  }

  // Forward the client-facing host and scheme (tenant resolution, and the origins the API builds
  // its redirects from) and the Cookie (authentication), since the API is a different origin from
  // the incoming request
  const headers: Record<string, string> = {
    "Content-Type": "application/x-www-form-urlencoded",
    "X-Forwarded-Proto": getOriginalProto(event.request),
  };
  const consentHost = getOriginalHost(event.request);
  if (consentHost) {
    headers["X-Forwarded-Host"] = consentHost;
  }
  const consentCookie = event.request.headers.get("cookie");
  if (consentCookie) {
    headers["Cookie"] = consentCookie;
  }

  // Use fetch with redirect: "manual" to capture the redirect URL
  const response = await event.fetch(`${apiClient.baseUrl}/api/oauth/authorize`, {
    method: "POST",
    headers,
    body: body.toString(),
    redirect: "manual",
  });

  // The backend returns a 302 redirect
  if (response.status === 302 || response.status === 301) {
    const location = response.headers.get("Location");
    if (location) {
      throw redirect(302, location, { external: true });
    }
  }

  if (response.status === 400) {
    const errorBody = await response.json().catch(() => null);
    invalid(issue.client_id(errorBody?.errorDescription ?? authorizationInvalid()));
    return;
  }

  if (response.status === 401) event.locals.answerUnauthorizedCommand();

  throw error(502, authorizationUnexpected(response.status));
});
