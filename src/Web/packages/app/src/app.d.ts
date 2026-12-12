// See https://svelte.dev/docs/kit/types#app
// for information about these interfaces
import { ApiClient, RustValidationIssue, UserDisplayPreferences } from "#lib/api/index.js";
import type { LastSignIn } from "#lib/components/auth/last-sign-in.js";
import type { MintedSession } from "#lib/server/demo-session.js";

export interface ServerSettings {
  name: string;
  version: string;
  head: string;
  apiEnabled: boolean;
  runtimeState: string;
  settings: Record<string, unknown>;
  authorized?: Record<string, unknown>;
}

/** Authenticated user information available in locals */
export interface AuthUser {
  subjectId: string;
  name: string;
  email?: string;
  roles: string[];
  permissions: string[];
  expiresAt?: string;
  /** User's preferred language code (e.g., "en", "fr", "de") */
  preferredLanguage?: string;
  /** Per-user display preferences (units, time format, theme, chart style, etc.) */
  preferences?: UserDisplayPreferences;
  /** The tenant's default glucose units, for a member who has chosen none of their own. */
  defaultGlucoseUnits?: string;
  /** URL to the subject's avatar image */
  avatarUrl?: string;
}

/** The tenant status document, as returned by the API's status endpoint. */
type TenantStatusResponse = Awaited<ReturnType<ApiClient["status"]["getStatus"]>>;

declare global {
  namespace App {
    interface Error {
      message: string;
      details?: string;
      errorId?: string;
      /** The server's structured validation issues, when the rejection carried them. */
      issues?: RustValidationIssue[];
      /** The stable machine code of the problem, when the rejection carried one. */
      code?: string;
      /** The server's messages for each field it refused, keyed as the API names the field. */
      fields?: Record<string, string[]>;
    }
    type TenantStatus = TenantStatusResponse;
    /** How this request's status call settled: its body, or the failure the client threw. */
    type StatusProbe = { ok: true; body: TenantStatusResponse } | { ok: false; error: unknown };
    interface Locals {
      apiClient: ApiClient;
      /** Whether this request arrived on a public share host ({token}.share.{base-domain}). */
      isShareHost: boolean;
      /** Whether this request arrived on the public year-in-review host (wrapped.{base-domain}). */
      isWrappedHost: boolean;
      /** A share or wrapped host: no credential is read, forwarded or rotated on it. */
      isAnonymousHost: boolean;
      /**
       * The tenant owner's presentation for a share or guest viewer, set by the root layout's load,
       * which runs before the page chunk the root classes are written into. Unset where the layout
       * did not run, or the viewer is neither.
       */
      tenantPresentation?: UserDisplayPreferences | null;
      /**
       * The sign-in address for this request, returning to the page it belongs to where that is
       * known. See `signInAddressForRequest`.
       */
      signInAddress: () => string;
      /** Answers a query whose caller is not signed in. See `answerUnauthorizedQuery`. */
      answerUnauthorizedQuery: () => never;
      /** Answers a command or form whose caller is not signed in. See `answerUnauthorizedCommand`. */
      answerUnauthorizedCommand: () => never;
      /**
       * Set-Cookie headers to append verbatim to the outgoing response, for the half of a
       * same-named pair SvelteKit's cookie jar cannot hold. See propagateAuthCookies.
       */
      rawSetCookies: string[];
      /**
       * Memoized tenant status for this request. Read it through getRequestStatus rather than
       * touching it directly.
       */
      statusPromise?: Promise<TenantStatusResponse | null>;
      /**
       * A demo session minted during this request. Its tokens stand in for the session cookies the
       * browser has not yet sent back. See mintDemoSession.
       */
      mintedSession?: MintedSession;
      /**
       * Set when the API could not be reached (or answered 5xx) while resolving the session, so
       * that an unauthenticated request is not known to be signed out.
       */
      sessionUnreadable?: boolean;
      /**
       * Whether this browser held a guest link that has ended, so a refusal answers it as an
       * expired link rather than sending it to sign in. See `authenticateGuestSession`.
       */
      guestLinkExpired?: boolean;
      /** Current authenticated user, or null if not authenticated */
      user: AuthUser | null;
      /** Whether the current request is authenticated */
      isAuthenticated: boolean;
      /**
       * This request's status call, started by the status probe handle. Unset where the probe is
       * skipped or a cached ready answer stood in for it.
       */
      statusProbe?: Promise<StatusProbe>;
      /** Effective permissions (granted scopes) for the current user on the current tenant */
      effectivePermissions?: string[];
      /** Whether the current user may read only the last 24 hours of time-series data */
      limitTo24Hours?: boolean;
      /** Whether the current user is the demo visitor account the demo-subject gate refuses */
      refusedAsDemoSubject?: boolean;
      /**
       * Whether the demo-subject gate also refuses the current user the staff writes (saved views
       * and personal flag rules)
       */
      refusedStaffWritesAsDemoSubject?: boolean;
      /** The demo persona the current user signed in as, null for any other user */
      demoPersona?: string | null;
      /** Whether the current user is a platform administrator */
      isPlatformAdmin: boolean;
      /**
       * Whether the current session is a short-lived platform-admin access grant on a tenant the
       * subject is not a member of (distinct from ordinary membership)
       */
      isPlatformAccessGrant: boolean;
      /**
       * Whether the current session was opened from a sign-in link someone else issued, so it
       * cannot change sign-in methods, credentials or sharing until the person signs in again
       */
      isHandedOffSession?: boolean;
      /** Whether the current session is a guest link session (read-only, no subjectId) */
      isGuestSession?: boolean;
      /** ISO datetime when the guest session expires (only set for guest sessions) */
      guestExpiresAt?: string;
    }

    // Fields any page's data may carry, all optional; each route's own load types the rest.
    interface PageData {
      loading?: boolean;
      loadingMessage?: string;
      error?: string;
      serverSettings?: ServerSettings | null;
      entries?: Entry[];
      treatments?: Treatment[];
      deviceStatus?: DeviceStatus[];
      initialData?: {
        now: number;
        history: number;
        focusHours: number;
      };
      /** Resolved by the root layout from the hint cookie the API writes. */
      lastSignIn?: LastSignIn | null;
      /** The viewer's granted scopes, resolved by the root layout. */
      effectivePermissions?: string[];
      /** Whether the viewer may read only the last 24 hours, resolved by the root layout. */
      limitTo24Hours?: boolean;
      /** Whether the viewer is the demo visitor account, resolved by the root layout. */
      refusedAsDemoSubject?: boolean;
      /** Whether the viewer is also refused the staff writes, resolved by the root layout. */
      refusedStaffWritesAsDemoSubject?: boolean;
      /** The demo persona the viewer signed in as, resolved by the root layout. */
      demoPersona?: string | null;
    }
    // Shallow-routing state. Dialogs key their browser-history entries here
    // (see useDialogHistory) so the back button can dismiss them.
    interface PageState {
      [key: string]: unknown;
    }
    // interface Platform {}
  }
}

declare global {
  /** Safari before 14.1 names the Web Audio context with a prefix. */
  interface Window {
    webkitAudioContext?: typeof AudioContext;
  }

  /** The Audio Session API, in Safari 16.4 and later. */
  interface Navigator {
    audioSession?: { type: string };
  }
}

export {};
