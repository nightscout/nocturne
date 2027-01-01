<script lang="ts">
  // CareLink browser-based sign-in (manual-paste OAuth).
  // Medtronic's Auth0 only allows the com.medtronic.carepartner:/sso custom-scheme redirect and
  // headless login is CAPTCHA-blocked, so the user authenticates in their own browser and pastes the
  // resulting code back. The server exchanges it (PKCE) for a refresh token, which it stores as the
  // connector secret once the person confirms the account.
  import {
    start as startCareLinkConnect,
    complete as completeCareLinkConnect,
    confirm as confirmCareLinkConnect,
    desktopToken as mintDesktopLinkCode,
  } from "#lib/api/generated/careLinkConnects.generated.remote.js";
  import { CareLinkRegion } from "#lib/constants/carelink-regions.js";
  import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
  import {
    Card,
    CardContent,
    CardHeader,
    CardTitle,
    CardDescription,
  } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Textarea } from "#lib/components/ui/textarea/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import CheckCircle2 from "@lucide/svelte/icons/circle-check";
  import Copy from "@lucide/svelte/icons/copy";
  import Download from "@lucide/svelte/icons/download";
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import KeyRound from "@lucide/svelte/icons/key-round";
  import Monitor from "@lucide/svelte/icons/monitor";
  import { createCopyFeedback } from "#lib/hooks/copy-feedback.svelte.js";
  import { minutesText } from "#lib/utils/count-phrases.svelte.js";

  // Stable rolling release that always holds the current installers (see desktop-release.yml).
  const DESKTOP_DOWNLOAD_URL =
    "https://github.com/nightscout/nocturne/releases/tag/companion-latest";

  // The custom-scheme URL the user must copy from the redirect (matches the server-side parser).
  const REDIRECT_PREFIX = "com.medtronic.carepartner:/sso";

  /**
   * Pull the authorization code out of whatever the user pastes — a bare code, the full redirect
   * URL, or a URL with extra query params/whitespace. Mirrors the server's extraction.
   */
  function extractCode(input: string): string | null {
    const trimmed = input.trim();
    if (!trimmed) return null;
    const m = trimmed.match(/[?&]code=([^&\s]+)/);
    if (m) return decodeURIComponent(m[1]);
    // Allow a bare code paste (no URL), but reject anything that still looks like a URL/garbage.
    if (/^[A-Za-z0-9._~-]+$/.test(trimmed)) return trimmed;
    return null;
  }

  let {
    onConnected,
    onReturn,
  }: {
    // Called after the confirmed account is stored, with what the server stored for it.
    onConnected?: (info: {
      server: CareLinkRegion;
      username?: string | null;
      country?: string | null;
      /** The person typed the name, because CareLink gave none. */
      typed?: boolean;
    }) => void;
    // Called when the person comes back to this page after they made a desktop link code. The app
    // stores the account without this page.
    onReturn?: () => void;
  } = $props();

  type Phase = "idle" | "awaiting-code" | "confirming" | "done";

  let region = $state<CareLinkRegion>(CareLinkRegion.Eu);
  let phase = $state<Phase>("idle");
  let flowState = $state<string | null>(null);
  let codeInput = $state("");
  let busy = $state(false);
  let error = $state<string | null>(null);
  /** The account CareLink named, or null when the person must type the name. */
  let signedInUsername = $state<string | null>(null);
  let typedUsername = $state("");
  let connectedUsername = $state<string | null>(null);
  const username = $derived(signedInUsername ?? typedUsername.trim());

  /** The longest account name the server accepts. */
  const MAX_USERNAME_LENGTH = 256;

  // The first release of the desktop app that asks the person to confirm the account.
  const OLDEST_DESKTOP_VERSION = "0.2.0";

  // Resilient to the user pasting the whole redirect URL, a bare code, or extra junk.
  const detectedCode = $derived(extractCode(codeInput));

  async function beginConnect() {
    busy = true;
    error = null;
    try {
      const res = await startCareLinkConnect({ server: region });
      if (!res.authorizeUrl || !res.state) {
        error = "Could not start CareLink sign-in. Try again.";
        return;
      }
      flowState = res.state;
      phase = "awaiting-code";
      // Open Medtronic's login in a new tab; the user signs in + solves the captcha there.
      window.open(res.authorizeUrl, "_blank", "noopener");
    } catch (e) {
      error = describeSubmitError(e, "Could not start CareLink sign-in.");
    } finally {
      busy = false;
    }
  }

  async function finishConnect() {
    if (!flowState || !detectedCode) return;
    busy = true;
    error = null;
    try {
      const res = await completeCareLinkConnect({
        code: detectedCode,
        state: flowState,
      });
      if (!res.confirmationRequired) {
        error = "Sign-in could not be completed. Try again.";
        return;
      }
      signedInUsername = res.username ?? null;
      typedUsername = "";
      phase = "confirming";
    } catch (e) {
      error = describeSubmitError(e, "Could not complete CareLink sign-in.");
    } finally {
      busy = false;
    }
  }

  function finish(res: { username?: string | null; country?: string | null }) {
    connectedUsername = res.username ?? null;
    phase = "done";
    onConnected?.({
      server: region,
      username: res.username,
      country: res.country,
      ...(signedInUsername ? {} : { typed: true }),
    });
  }

  async function acceptAccount() {
    if (!flowState || !username) return;
    busy = true;
    error = null;
    try {
      finish(
        await confirmCareLinkConnect({
          state: flowState,
          useAccount: true,
          username: signedInUsername ? undefined : username,
        })
      );
    } catch (e) {
      if (errorStatus(e) === 400) {
        reset();
        error = "The sign-in expired. Connect CareLink again.";
      } else {
        error = describeSubmitError(e, "Could not store the CareLink account.");
      }
    } finally {
      busy = false;
    }
  }

  async function refuseAccount() {
    if (!flowState) return;
    busy = true;
    error = null;
    try {
      const res = await confirmCareLinkConnect({ state: flowState, useAccount: false });
      // An earlier Yes whose answer was lost has already stored the account.
      if (res.connected) finish(res);
      else reset();
    } catch {
      // The server drops an unanswered sign-in by itself.
      reset();
    } finally {
      busy = false;
    }
  }

  function reset() {
    phase = "idle";
    flowState = null;
    codeInput = "";
    signedInUsername = null;
    typedUsername = "";
    error = null;
  }

  // Desktop-app handoff: a short-lived link code the user pastes into the companion app,
  // which then runs the CareLink sign-in in its own window and captures the code itself.
  const copy = createCopyFeedback();
  let desktopLinkCode = $state<string | null>(null);
  let desktopExpiresMinutes = $state(10);

  async function generateDesktopLinkCode() {
    busy = true;
    error = null;
    try {
      const res = await mintDesktopLinkCode();
      desktopLinkCode = res.linkCode ?? null;
      desktopExpiresMinutes = Math.max(1, Math.round((res.expiresInSeconds ?? 600) / 60));
    } catch (e) {
      error = describeSubmitError(e, "Could not create a link code.");
    } finally {
      busy = false;
    }
  }

  async function copyDesktopLinkCode() {
    if (!desktopLinkCode) return;
    await copy.copy(desktopLinkCode);
  }
</script>

<svelte:window onfocus={() => desktopLinkCode && onReturn?.()} />

<Card>
  <CardHeader>
    <CardTitle class="flex items-center gap-2">
      <KeyRound class="h-4 w-4" />
      Connect your CareLink account
    </CardTitle>
    <CardDescription>
      Sign in to Medtronic CareLink in your browser. Your password is never sent to Nocturne.
      Nocturne stores only a revocable access token.
    </CardDescription>
  </CardHeader>
  <CardContent class="space-y-4">
    <p class="text-xs text-muted-foreground" data-testid="carelink-empty-level">
      If the pump battery or the reservoir is empty, Nocturne does not show 0, but the last level
      before it and the time of that level.
    </p>
    {#if error}
      <p class="text-sm text-destructive" role="alert">{error}</p>
    {/if}

    {#if phase === "idle"}
      <div class="space-y-2">
        <Label>Region</Label>
        <div class="flex gap-2">
          <Button
            variant={region === CareLinkRegion.Eu ? "default" : "outline"}
            aria-pressed={region === CareLinkRegion.Eu}
            size="sm"
            onclick={() => (region = CareLinkRegion.Eu)}
            disabled={busy}
          >
            EU / outside-US
          </Button>
          <Button
            variant={region === CareLinkRegion.Us ? "default" : "outline"}
            aria-pressed={region === CareLinkRegion.Us}
            size="sm"
            onclick={() => (region = CareLinkRegion.Us)}
            disabled={busy}
          >
            US
          </Button>
        </div>
        <p class="text-xs text-muted-foreground">
          Australia, NZ, Europe and most of the world use EU. Choose US only for a US CareLink
          account.
        </p>
      </div>
      <Button onclick={beginConnect} disabled={busy}>
        <ExternalLink class="h-4 w-4 mr-2" />
        {busy ? "Opening…" : "Connect CareLink"}
      </Button>

      <div class="rounded-md border p-3 space-y-2">
        <p class="flex items-center gap-2 text-sm font-medium">
          <Monitor class="h-4 w-4" />
          Using the Nocturne desktop app?
        </p>
        <p class="text-xs text-muted-foreground">
          The desktop app opens the CareLink sign-in in its own window and captures the code
          automatically. You do not need developer tools. Generate a link code and open it in the
          app.
        </p>
        <p class="text-xs text-muted-foreground">
          You need version {OLDEST_DESKTOP_VERSION} or later of the desktop app.
        </p>
        <a
          href={DESKTOP_DOWNLOAD_URL}
          target="_blank"
          rel="noopener noreferrer"
          class="inline-flex items-center gap-1 text-xs font-medium text-primary hover:underline"
        >
          <Download class="h-3.5 w-3.5" />
          Download the desktop app
        </a>
        {#if !desktopLinkCode}
          <Button variant="outline" size="sm" onclick={generateDesktopLinkCode} disabled={busy}>
            {busy ? "Generating…" : "Generate link code"}
          </Button>
        {:else}
          <div class="rounded bg-muted px-2 py-1 font-mono text-xs break-all">
            {desktopLinkCode}
          </div>
          <div class="flex flex-wrap items-center gap-2">
            <Button size="sm" href={desktopLinkCode}>
              <Monitor class="h-3.5 w-3.5 mr-1" />
              Open in the desktop app
            </Button>
            <Button variant="outline" size="sm" onclick={copyDesktopLinkCode}>
              <Copy class="h-3.5 w-3.5 mr-1" />
              {copy.isCopied() ? "Copied" : "Copy"}
            </Button>
            <span class="text-xs text-muted-foreground">
              Expires in {minutesText(desktopExpiresMinutes)}.
            </span>
          </div>
          <p class="text-xs text-muted-foreground">
            If nothing opens, the app is not installed yet. Copy the code and paste it into the app
            instead.
          </p>
        {/if}
      </div>
    {/if}

    {#if phase === "awaiting-code"}
      <ol class="text-sm text-muted-foreground space-y-2 list-decimal list-inside">
        <li>In the CareLink tab that opened, sign in and solve the captcha.</li>
        <li>
          When you finish, the page does not visibly move. It redirects to a link that your browser
          cannot open. You need to copy that link. Open developer tools first:
          <span class="font-medium text-foreground">
            press <kbd class="px-1 rounded border bg-muted">F12</kbd>
          </span>, go to the <span class="font-medium text-foreground">Network</span> tab, and
          select <span class="font-medium text-foreground">Preserve log</span> before signing in.
        </li>
        <li>
          After signing in, find the request whose URL starts with:
          <div class="mt-1 rounded bg-muted px-2 py-1 font-mono text-xs break-all text-foreground">
            {REDIRECT_PREFIX}?code=…
          </div>
          Open its context menu →
          <span class="font-medium text-foreground">Copy → Copy URL</span>.
        </li>
        <li>Paste the whole thing below. You do not need to trim it.</li>
      </ol>

      <div class="space-y-2">
        <Label for="carelink-code">Paste the copied link (or just the code)</Label>
        <Textarea
          id="carelink-code"
          bind:value={codeInput}
          rows={3}
          class="font-mono break-all"
          placeholder="{REDIRECT_PREFIX}?code=…&state=…"
          disabled={busy}
        />
        {#if codeInput.trim() && detectedCode}
          <p class="flex items-center gap-1 text-xs text-success">
            <CheckCircle2 class="h-3.5 w-3.5" /> Authorization code detected.
          </p>
        {:else if codeInput.trim()}
          <p class="text-xs text-destructive">
            No <code>code=</code> found in that text. Copy the full
            <code>{REDIRECT_PREFIX}?code=…</code> link from the Network tab.
          </p>
        {/if}
      </div>

      <div class="flex gap-2">
        <Button onclick={finishConnect} disabled={busy || !detectedCode}>
          {busy ? "Finishing…" : "Finish connecting"}
        </Button>
        <Button variant="ghost" onclick={reset} disabled={busy}>Start over</Button>
      </div>
    {/if}

    {#if phase === "confirming"}
      <form
        class="space-y-4"
        onsubmit={(event) => {
          event.preventDefault();
          acceptAccount();
        }}
      >
        <!-- The button that held the focus is gone, so the question takes it and is read out. -->
        <div
          class="space-y-1 text-sm outline-none"
          tabindex="-1"
          {@attach (node: HTMLElement) => node.focus()}
        >
          {#if signedInUsername}
            <p class="font-medium wrap-anywhere">You signed in as {signedInUsername}. Use it?</p>
          {:else}
            <p class="font-medium">Which account did you use?</p>
            <p class="text-muted-foreground">
              Nocturne could not read the account name. Enter the name that you signed in with.
            </p>
          {/if}
          <p class="text-muted-foreground">
            This site does not use the account until you confirm it. You have 10 minutes.
          </p>
        </div>
        {#if !signedInUsername}
          <div class="space-y-2">
            <Label for="carelink-username">CareLink account name</Label>
            <Input
              id="carelink-username"
              bind:value={typedUsername}
              maxlength={MAX_USERNAME_LENGTH}
              autocomplete="off"
              autocapitalize="none"
              spellcheck={false}
              disabled={busy}
            />
          </div>
        {/if}
        <div class="flex gap-2">
          <Button type="submit" disabled={busy || !username}>
            {busy ? "Saving…" : "Yes, use this account"}
          </Button>
          <Button variant="outline" onclick={refuseAccount} disabled={busy}>No</Button>
        </div>
      </form>
    {/if}

    {#if phase === "done"}
      <div class="flex items-start gap-2 text-sm">
        <CheckCircle2 class="h-5 w-5 text-success shrink-0" />
        <div>
          <p class="font-medium">CareLink connected.</p>
          <p class="text-muted-foreground">
            {connectedUsername ? `Signed in as ${connectedUsername}. ` : ""}Your refresh token is
            stored. Syncing uses it automatically.
          </p>
        </div>
      </div>
      <Button variant="outline" size="sm" onclick={reset}>Reconnect</Button>
    {/if}
  </CardContent>
</Card>
