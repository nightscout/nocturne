<script lang="ts">
  import {
    requestCode as requestGlookoXtCode,
    complete as completeGlookoXtConnect,
  } from "#lib/api/generated/glookoXtConnects.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { formatMediumDate } from "#lib/utils/formatting.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import CheckCircle2 from "@lucide/svelte/icons/circle-check";
  import KeyRound from "@lucide/svelte/icons/key-round";
  import MailCheck from "@lucide/svelte/icons/mail-check";

  let {
    email: savedEmail = "",
    onConnected,
  }: {
    /** The email in the connector's settings, which the sign-in starts from. */
    email?: string;
    /** Called when the token is stored, with the email that the server saved in the settings. */
    onConnected?: (email: string) => void;
  } = $props();

  type Phase = "password" | "code" | "done";

  let phase = $state<Phase>("password");
  let email = $derived(savedEmail);
  let password = $state("");
  let code = $state("");
  let busy = $state(false);
  let error = $state<string | null>(null);
  let expiresAt = $state<Date | undefined>();

  async function run(step: () => Promise<void>, failure: string) {
    busy = true;
    error = null;
    try {
      await step();
    } catch (e) {
      error = describeSubmitError(e, failure);
    } finally {
      busy = false;
    }
  }

  function sendCode(event: SubmitEvent) {
    event.preventDefault();
    return run(async () => {
      await requestGlookoXtCode({ email: email.trim(), password });
      password = "";
      phase = "code";
    }, "Could not start the Glooko XT sign-in.");
  }

  function finish(event: SubmitEvent) {
    event.preventDefault();
    return run(async () => {
      const connected = await completeGlookoXtConnect({ email: email.trim(), code: code.trim() });
      expiresAt = connected.tokenExpiresAt ? new Date(connected.tokenExpiresAt) : undefined;
      phase = "done";
      onConnected?.(connected.email ?? email.trim());
    }, "Could not complete the Glooko XT sign-in.");
  }

  function startOver() {
    phase = "password";
    password = "";
    code = "";
    error = null;
  }
</script>

<Card data-testid="glookoxt-connect">
  <CardHeader>
    <CardTitle class="flex items-center gap-2">
      <KeyRound class="h-4 w-4" />
      Connect your Glooko XT account
    </CardTitle>
    <CardDescription>
      Glooko XT sends a code to your email. Nocturne uses your password one time, to request the
      code, and does not store it.
    </CardDescription>
  </CardHeader>
  <CardContent class="space-y-4">
    {#if error}
      <p class="text-sm text-destructive" role="alert">{error}</p>
    {/if}

    {#if phase === "password"}
      <form class="space-y-4" onsubmit={sendCode}>
        <div class="space-y-2">
          <Label for="glookoxt-email">Email</Label>
          <Input
            id="glookoxt-email"
            type="email"
            autocomplete="username"
            bind:value={email}
            disabled={busy}
          />
        </div>
        <div class="space-y-2">
          <Label for="glookoxt-password">Password</Label>
          <Input
            id="glookoxt-password"
            type="password"
            autocomplete="current-password"
            bind:value={password}
            disabled={busy}
          />
        </div>
        <Button type="submit" disabled={busy || !email.trim() || !password}>
          <MailCheck class="h-4 w-4 mr-2" />
          {busy ? "Sending the code…" : "Send me a code"}
        </Button>
      </form>
    {:else if phase === "code"}
      <form class="space-y-4" onsubmit={finish}>
        <div class="space-y-2">
          <Label for="glookoxt-code">Code from the email</Label>
          <Input
            id="glookoxt-code"
            inputmode="numeric"
            autocomplete="one-time-code"
            bind:value={code}
            disabled={busy}
          />
          <p class="text-sm text-muted-foreground">Glooko XT sent the code to {email.trim()}.</p>
        </div>
        <div class="flex gap-2">
          <Button type="submit" disabled={busy || !code.trim()}>
            {busy ? "Connecting…" : "Connect"}
          </Button>
          <Button type="button" variant="ghost" onclick={startOver} disabled={busy}>
            Start again
          </Button>
        </div>
      </form>
    {:else}
      <div class="flex items-start gap-2 text-sm">
        <CheckCircle2 class="h-5 w-5 shrink-0 text-success" />
        <div>
          <p class="font-medium">Glooko XT is connected as {email.trim()}.</p>
          {#if expiresAt}
            <p class="text-muted-foreground">
              The sign-in ends on {formatMediumDate(expiresAt)}. Nocturne tells you before then.
            </p>
          {/if}
        </div>
      </div>
      <Button variant="outline" size="sm" onclick={startOver}>Sign in again</Button>
    {/if}
  </CardContent>
</Card>
