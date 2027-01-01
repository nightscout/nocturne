<script lang="ts">
  import { invoke } from "@tauri-apps/api/core";
  import { listen } from "@tauri-apps/api/event";
  import { onMount } from "svelte";
  import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@nocturne/ui/ui/card";
  import { Button } from "@nocturne/ui/ui/button";
  import { Input } from "@nocturne/ui/ui/input";
  import { Textarea } from "@nocturne/ui/ui/textarea";
  import { Label } from "@nocturne/ui/ui/label";
  import { Alert, AlertDescription } from "@nocturne/ui/ui/alert";
  import CheckCircle2 from "@lucide/svelte/icons/circle-check";
  import KeyRound from "@lucide/svelte/icons/key-round";
  import Link2 from "@lucide/svelte/icons/link-2";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import RotateCcw from "@lucide/svelte/icons/rotate-ccw";
  import { commandErrorMessage, commandErrorStatus } from "#lib/command-error.js";

  type LinkInfo = { serverUrl: string };
  type CompleteResponse = {
    success: boolean;
    confirmationRequired: boolean;
    username?: string | null;
    country?: string | null;
  };

  type ConfirmResponse = { connected: boolean; username?: string | null };

  type Phase = "link" | "ready" | "signing-in" | "completing" | "confirming" | "done";

  let phase = $state<Phase>("link");
  let linkCodeInput = $state("");
  let serverUrl = $state<string | null>(null);
  let region = $state<"EU" | "US">("EU");
  let busy = $state(false);
  let error = $state<string | null>(null);
  /** The account CareLink named, or null when the person must type the name. */
  let signedInUsername = $state<string | null>(null);
  let typedUsername = $state("");
  let connectedUsername = $state<string | null>(null);
  const username = $derived(signedInUsername ?? typedUsername.trim());
  /** Server address of a link opened from the browser, held until the user confirms it. */
  let pendingServer = $state<string | null>(null);

  function describeError(e: unknown): string {
    if (commandErrorStatus(e) === 401) {
      return "The link code has expired. Generate a fresh one in Nocturne and link again.";
    }
    return commandErrorMessage(e) ?? "Something went wrong.";
  }

  /** A 401 means the short-lived link token is dead — go back to the link step. */
  function handleApiError(e: unknown) {
    error = describeError(e);
    if (commandErrorStatus(e) === 401) {
      phase = "link";
      serverUrl = null;
    }
  }

  async function linkServer() {
    busy = true;
    error = null;
    try {
      const info = await invoke<LinkInfo>("link", { linkCode: linkCodeInput });
      serverUrl = info.serverUrl;
      phase = "ready";
      linkCodeInput = "";
      pendingServer = null;
    } catch (e) {
      error = describeError(e);
    } finally {
      busy = false;
    }
  }

  async function acceptPendingLink() {
    busy = true;
    error = null;
    try {
      const info = await invoke<LinkInfo>("confirm_pending_link");
      serverUrl = info.serverUrl;
      phase = "ready";
    } catch (e) {
      error = describeError(e);
    } finally {
      pendingServer = null;
      busy = false;
    }
  }

  async function rejectPendingLink() {
    pendingServer = null;
    await invoke("discard_pending_link");
  }

  async function startConnect() {
    busy = true;
    error = null;
    try {
      await invoke("start_connect", { region });
      phase = "signing-in";
    } catch (e) {
      handleApiError(e);
    } finally {
      busy = false;
    }
  }

  async function completeConnect(code: string) {
    phase = "completing";
    // A link opened now would replace the site this sign-in belongs to.
    busy = true;
    error = null;
    try {
      const res = await invoke<CompleteResponse>("complete_connect", { code });
      if (res.confirmationRequired) {
        signedInUsername = res.username ?? null;
        typedUsername = "";
        phase = "confirming";
        return;
      }
      // A server older than the confirmation has already stored the account.
      if (!res.success) {
        error = "Sign-in could not be completed. Please try again.";
        phase = "ready";
        return;
      }
      connectedUsername = res.username ?? null;
      phase = "done";
    } catch (e) {
      const expired = commandErrorStatus(e) === 401;
      handleApiError(e);
      if (!expired) phase = "ready";
    } finally {
      busy = false;
    }
  }

  async function acceptAccount() {
    if (!username) return;
    busy = true;
    error = null;
    try {
      const res = await invoke<ConfirmResponse>("confirm_connect", {
        useAccount: true,
        username: signedInUsername ? null : username,
      });
      connectedUsername = res.username ?? null;
      phase = "done";
    } catch (e) {
      if (commandErrorStatus(e) === 400) {
        error = "The sign-in expired. Connect CareLink again.";
        phase = "ready";
      } else {
        // A 401 returns to the link step. Any other failure keeps the question.
        handleApiError(e);
      }
    } finally {
      busy = false;
    }
  }

  async function refuseAccount() {
    busy = true;
    error = null;
    try {
      const res = await invoke<ConfirmResponse>("confirm_connect", {
        useAccount: false,
        username: null,
      });
      // An earlier Yes whose answer was lost has already stored the account.
      connectedUsername = res.username ?? null;
      phase = res.connected ? "done" : "ready";
    } catch {
      // The server drops an unanswered sign-in by itself.
      phase = "ready";
    } finally {
      busy = false;
    }
  }

  async function cancelSignIn() {
    await invoke("cancel_login");
    phase = "ready";
  }

  function startOver() {
    phase = "link";
    serverUrl = null;
    error = null;
    connectedUsername = null;
  }

  onMount(() => {
    // A link opened while the app was closed is already waiting by the time this mounts.
    invoke<string | null>("pending_link_server")
      .then((server) => {
        if (server) pendingServer = server;
      })
      .catch(() => {});
    const unlistenPending = listen<string>("link-code-received", (event) => {
      pendingServer = event.payload;
      error = null;
    });
    const unlistenRejected = listen<string>("link-code-rejected", (event) => {
      error = event.payload;
    });
    const unlistenCode = listen<string>("carelink-code", (event) => {
      completeConnect(event.payload);
    });
    const unlistenClosed = listen("carelink-login-closed", () => {
      // Fires after a capture too (we close the window) — only react while still waiting.
      if (phase === "signing-in") {
        phase = "ready";
        error = "The sign-in window was closed before finishing.";
      }
    });
    return () => {
      unlistenPending.then((fn) => fn());
      unlistenRejected.then((fn) => fn());
      unlistenCode.then((fn) => fn());
      unlistenClosed.then((fn) => fn());
    };
  });
</script>

{#if error}
  <Alert variant="destructive">
    <AlertDescription>{error}</AlertDescription>
  </Alert>
{/if}

{#if pendingServer}
  <Card>
    <CardHeader>
      <CardTitle class="flex items-center gap-2">
        <Link2 class="h-4 w-4" /> Link this app?
      </CardTitle>
      <CardDescription>
        A link code was opened from your browser. Check the address below — only continue if it is
        your own Nocturne site.
      </CardDescription>
    </CardHeader>
    <CardContent class="space-y-3">
      <div class="bg-muted rounded px-2 py-1 font-mono text-xs break-all">{pendingServer}</div>
      <div class="flex items-center gap-2">
        <Button onclick={acceptPendingLink} disabled={busy}>
          {busy ? "Linking…" : "Link this site"}
        </Button>
        <Button variant="ghost" size="sm" onclick={rejectPendingLink} disabled={busy}>
          Cancel
        </Button>
      </div>
    </CardContent>
  </Card>
{/if}

{#if phase === "link"}
  <Card>
    <CardHeader>
      <CardTitle class="flex items-center gap-2">
        <Link2 class="h-4 w-4" /> Link your Nocturne site
      </CardTitle>
      <CardDescription>
        In Nocturne, open Connectors → CareLink and choose “Generate link code”, then paste it here.
        The code is valid for 10 minutes.
      </CardDescription>
    </CardHeader>
    <CardContent class="space-y-3">
      <Label for="link-code">Link code</Label>
      <Textarea
        id="link-code"
        bind:value={linkCodeInput}
        rows={3}
        class="font-mono break-all"
        placeholder="nocturne-connect://link?server=…&token=…"
        disabled={busy}
      />
      <Button onclick={linkServer} disabled={busy || !linkCodeInput.trim()}>
        {busy ? "Linking…" : "Link"}
      </Button>
    </CardContent>
  </Card>
{/if}

{#if phase === "ready"}
  <Card>
    <CardHeader>
      <CardTitle class="flex items-center gap-2">
        <KeyRound class="h-4 w-4" /> Connect your CareLink account
      </CardTitle>
      <CardDescription>
        A CareLink sign-in window will open. Sign in and solve the captcha there — this app captures
        the result automatically. Your password never leaves Medtronic's page.
      </CardDescription>
    </CardHeader>
    <CardContent class="space-y-4">
      <p class="text-muted-foreground text-sm">
        Linked to <span class="text-foreground font-mono">{serverUrl}</span>
      </p>
      <div class="space-y-2">
        <Label>Region</Label>
        <div class="flex gap-2">
          <Button
            variant={region === "EU" ? "default" : "outline"}
            aria-pressed={region === "EU"}
            size="sm"
            onclick={() => (region = "EU")}
            disabled={busy}
          >
            EU / Outside-US
          </Button>
          <Button
            variant={region === "US" ? "default" : "outline"}
            aria-pressed={region === "US"}
            size="sm"
            onclick={() => (region = "US")}
            disabled={busy}
          >
            US
          </Button>
        </div>
        <p class="text-muted-foreground text-xs">
          Australia, NZ, Europe and most of the world use EU. Choose US only for a US CareLink
          account.
        </p>
      </div>
      <div class="flex items-center gap-2">
        <Button onclick={startConnect} disabled={busy}>
          {busy ? "Starting…" : "Connect CareLink"}
        </Button>
        <Button variant="ghost" size="sm" onclick={startOver}>Use a different site</Button>
      </div>
    </CardContent>
  </Card>
{/if}

{#if phase === "signing-in" || phase === "completing"}
  <Card>
    <CardContent class="flex flex-col items-center gap-3 py-8 text-center">
      <Loader2 class="text-primary h-6 w-6 animate-spin" />
      {#if phase === "signing-in"}
        <p class="text-sm">Waiting for you to sign in to CareLink…</p>
        <p class="text-muted-foreground text-xs">
          Finish signing in (and the captcha) in the CareLink window. The code is captured
          automatically when Medtronic redirects.
        </p>
        <Button variant="ghost" size="sm" onclick={cancelSignIn}>Cancel</Button>
      {:else}
        <p class="text-sm">Code captured — finishing the connection…</p>
      {/if}
    </CardContent>
  </Card>
{/if}

{#if phase === "confirming"}
  <Card>
    <CardHeader>
      <CardTitle class="flex items-center gap-2">
        <KeyRound class="h-4 w-4" /> Confirm the CareLink account
      </CardTitle>
      <CardDescription>
        <span class="text-foreground font-mono">{serverUrl}</span> does not use the account until
        you confirm it. You have less than 10 minutes.
      </CardDescription>
    </CardHeader>
    <CardContent>
      <form
        class="space-y-4"
        onsubmit={(event) => {
          event.preventDefault();
          acceptAccount();
        }}
      >
        {#if signedInUsername}
          <p
            class="text-sm font-medium wrap-anywhere outline-none"
            tabindex="-1"
            {@attach (node: HTMLElement) => node.focus()}
          >
            You signed in as {signedInUsername}. Use it?
          </p>
        {:else}
          <p
            class="text-sm outline-none"
            tabindex="-1"
            {@attach (node: HTMLElement) => node.focus()}
          >
            Nocturne could not read the account name. Enter the name that you signed in with.
          </p>
          <div class="space-y-2">
            <Label for="carelink-username">CareLink account name</Label>
            <Input
              id="carelink-username"
              bind:value={typedUsername}
              maxlength={256}
              autocomplete="off"
              autocapitalize="none"
              spellcheck={false}
              disabled={busy}
            />
          </div>
        {/if}
        <div class="flex items-center gap-2">
          <Button type="submit" disabled={busy || !username}>
            {busy ? "Saving…" : "Yes, use this account"}
          </Button>
          <Button variant="outline" onclick={refuseAccount} disabled={busy}>No</Button>
        </div>
      </form>
    </CardContent>
  </Card>
{/if}

{#if phase === "done"}
  <Card>
    <CardContent class="space-y-4 pt-6">
      <div class="flex items-start gap-2">
        <CheckCircle2 class="mt-0.5 h-5 w-5 shrink-0 text-success" />
        <div class="text-sm">
          <p class="font-medium">CareLink connected.</p>
          <p class="text-muted-foreground">
            {connectedUsername ? `Signed in as ${connectedUsername}. ` : ""}Nocturne stored the
            refresh token and will sync automatically.
          </p>
        </div>
      </div>
      <Button variant="outline" size="sm" onclick={startOver}>
        <RotateCcw class="mr-1 h-3.5 w-3.5" /> Connect another account
      </Button>
    </CardContent>
  </Card>
{/if}
