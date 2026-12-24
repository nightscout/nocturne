import { form, getRequestEvent } from "$app/server";
import { invalid, redirect } from "@sveltejs/kit";
import { z } from "zod";
import { rateLimitedError } from "#lib/forms/submit-messages.svelte.js";
import {
  guestCodeMissing,
  guestCodeRejected,
  guestCodeUnchecked,
} from "#lib/api/sign-in-messages.svelte.js";
import { safeReturnUrl } from "#lib/navigation/safe-return-url.js";
import { withWelcome } from "#lib/components/members/welcome.js";
import { classifyActivationError, type ActivationFailure } from "./guest-activation-error";

const FAILURE_MESSAGES: Record<ActivationFailure, () => string> = {
  rejected: guestCodeRejected,
  "rate-limited": rateLimitedError,
  unavailable: guestCodeUnchecked,
};

/**
 * Redeem a guest code and start the 48-hour read-only session.
 *
 * The session cookie is set by the API and forwarded to the browser by propagateAuthCookies.
 */
export const activateGuestCode = form(
  z.object({
    code: z
      .string()
      .trim()
      .min(1, { error: () => guestCodeMissing() }),
    returnUrl: z.string().optional(),
  }),
  async (data, issue) => {
    const { apiClient } = getRequestEvent().locals;

    let failure: ActivationFailure | null = null;

    try {
      await apiClient.guestLink.activateGuestLink({ code: data.code });
    } catch (err) {
      failure = classifyActivationError(err);
      // Never log the code itself — it grants access to health data.
      if (failure === "unavailable") {
        console.error("Guest link activation could not be completed");
      }
    }

    if (failure) invalid(issue.code(FAILURE_MESSAGES[failure]()));

    redirect(303, withWelcome(safeReturnUrl(data.returnUrl)));
  }
);
