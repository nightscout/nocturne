<script lang="ts">
  import { onDestroy, tick } from "svelte";
  import {
    Card,
    CardContent,
    CardDescription,
    CardFooter,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { ConfirmRequest, ConfirmRequestDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import RadioTower from "@lucide/svelte/icons/radio-tower";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import CircleCheck from "@lucide/svelte/icons/circle-check";
  import CircleX from "@lucide/svelte/icons/circle-x";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import { toast } from "svelte-sonner";
  import {
    RelayConnectionPhase,
    RelayEntitlementStanding,
    RelayEntitlementState,
    RelayPlanCheckOutcome,
    RelayProblem,
    type RelayDisconnectResponse,
    type RelayPlanCheckResponse,
    type RelayStatus,
  } from "#lib/api/index.js";
  import { errorCode } from "#lib/forms/submit-error.js";
  import { formatLongDate, formatMediumDateTime } from "#lib/utils/formatting.js";

  interface Props {
    /** Null when the status could not be read. */
    status: RelayStatus | null;
    onConnect: () => Promise<void>;
    onCancel: () => Promise<void>;
    onDisconnect: () => Promise<RelayDisconnectResponse>;
    onSetSignIn: (on: boolean) => Promise<void>;
    /** Fetches the plan token now. The page takes the status in the response. */
    onCheck: () => Promise<RelayPlanCheckResponse>;
  }

  let { status, onConnect, onCancel, onDisconnect, onSetSignIn, onCheck }: Props = $props();

  /** How long "Check now" stays off after a check: the server's shortest time between two fetches. */
  const CHECK_COOLDOWN_MS = 60_000;

  let busy = $state(false);
  let checking = $state(false);
  let checkCoolingDown = $state(false);
  let checkOutcome = $state<RelayPlanCheckOutcome | null>(null);
  /**
   * The status the check answered with. A later read of the status replaces it, and the outcome
   * goes.
   */
  let checkedStatus = $state.raw<RelayStatus | null>(null);
  let checkResult = $state<HTMLElement | null>(null);

  const phase = $derived(status?.phase ?? RelayConnectionPhase.NotConnected);
  const entitlement = $derived(status?.entitlement);
  const socket = $derived(status?.socket);
  const approvalUrl = $derived(
    status?.pending?.verificationUriComplete ?? status?.pending?.verificationUri
  );
  const keyUnreadable = $derived(status?.problem === RelayProblem.KeyUnreadable);
  const canConnect = $derived(status?.hasPublicOrigin !== false);
  /** A connect again that did not finish while the earlier connection still works. */
  const earlierConnectFailed = $derived(
    phase === RelayConnectionPhase.Connected &&
      (status?.problem === RelayProblem.AccessDenied ||
        status?.problem === RelayProblem.ExpiredToken ||
        status?.problem === RelayProblem.InvalidResponse)
  );

  /** The plan stopped, or this server has no current plan token: a check can show it runs again. */
  const canCheck = $derived(
    phase === RelayConnectionPhase.Connected &&
      !keyUnreadable &&
      (entitlement?.state === RelayEntitlementState.Ended ||
        entitlement?.standing === RelayEntitlementStanding.Expired)
  );

  const shownOutcome = $derived(
    checkOutcome !== null && status === checkedStatus ? checkOutcome : null
  );

  const checkText: Record<RelayPlanCheckOutcome, string> = {
    [RelayPlanCheckOutcome.Relaying]: "Relaying again.",
    [RelayPlanCheckOutcome.Stopped]: "Still stopped. The relay says that the plan is stopped.",
    [RelayPlanCheckOutcome.Unreachable]:
      "Could not get a plan token from the relay. This server tries again automatically.",
    [RelayPlanCheckOutcome.NotConnected]:
      "This server is not connected to the relay. Connect again.",
  };

  let cooldownTimer: ReturnType<typeof setTimeout> | undefined;
  onDestroy(() => clearTimeout(cooldownTimer));

  async function check() {
    if (checking || checkCoolingDown) return;
    checking = true;
    checkOutcome = null;
    try {
      const result = await onCheck();
      checkOutcome = result.outcome ?? RelayPlanCheckOutcome.Unreachable;
    } catch {
      checkOutcome = RelayPlanCheckOutcome.Unreachable;
    } finally {
      checkedStatus = status;
      checking = false;
      checkCoolingDown = true;
      cooldownTimer = setTimeout(() => (checkCoolingDown = false), CHECK_COOLDOWN_MS);
    }
    // The button goes once the plan runs, so focus moves to the outcome rather than to the page.
    await tick();
    checkResult?.focus();
  }

  const problemText: Record<RelayProblem, string> = {
    [RelayProblem.AccessDenied]: "The connection was refused in your Nocturne account.",
    [RelayProblem.ExpiredToken]: "The code expired before it was approved. Connect again.",
    [RelayProblem.KeyRefused]: "The relay does not accept the key of this server. Connect again.",
    [RelayProblem.InvalidResponse]:
      "The relay sent a response that this server could not verify. Connect again.",
    [RelayProblem.KeyUnreadable]:
      "This server cannot read its relay key. Its Data Protection keys changed. Select Connect again: the server makes a new key for the same connection, and the relay stops accepting the old key. Select Disconnect only to stop using the relay on this server. Then also remove this server in your Nocturne account.",
  };

  const planText: Record<RelayEntitlementState, string> = {
    [RelayEntitlementState.Active]: "Paid",
    [RelayEntitlementState.PastDue]: "Payment failed",
    [RelayEntitlementState.Grace]: "Not paid",
    [RelayEntitlementState.Ended]: "Stopped",
  };

  async function run(action: () => Promise<void>) {
    busy = true;
    try {
      await action();
    } finally {
      busy = false;
    }
  }

  /** What a disconnect, or a connect as a new server, does to sign-in through the relay. */
  const signInOnlyWayIn = $derived(status?.signInOnlyWayIn ?? 0);
  const signInWarning = $derived(
    signInOnlyWayIn > 0
      ? `People who sign in through Nocturne Relay must link it again after you connect. People who can sign in only through Nocturne Relay: ${signInOnlyWayIn}. They will need a recovery code from an administrator.`
      : "People who sign in through Nocturne Relay must link it again after you connect."
  );

  const request = new ConfirmRequest();

  async function connect() {
    if (
      phase === RelayConnectionPhase.KeyRefused &&
      !(await request.ask({
        title: "Connect this server again as a new server?",
        description: signInWarning,
        confirmLabel: "Connect again",
      }))
    )
      return;
    return run(async () => {
      try {
        await onConnect();
      } catch (err) {
        toast.error("Could not connect to Nocturne Relay", {
          description:
            errorCode(err) === "relay_rate_limited"
              ? "The relay asked this server to wait. Try again in a few minutes."
              : errorCode(err) === "relay_no_public_origin"
                ? "This server has no public address. Set its base domain, then connect."
                : "The relay did not start the connection. Try again later.",
        });
      }
    });
  }

  function cancel() {
    return run(async () => {
      try {
        await onCancel();
      } catch {
        toast.error("Could not cancel the connection");
      }
    });
  }

  async function setSignIn(on: boolean) {
    if (
      !on &&
      !(await request.ask({
        title: "Stop sign-in through Nocturne Relay?",
        description:
          signInOnlyWayIn > 0
            ? `People who can sign in only through Nocturne Relay: ${signInOnlyWayIn}. They cannot sign in until you turn it on again or an administrator gives them a recovery code. Alerts continue to go through the relay.`
            : "Alerts continue to go through the relay.",
        confirmLabel: "Stop sign-in",
        destructive: true,
      }))
    )
      return;
    return run(async () => {
      try {
        await onSetSignIn(on);
      } catch {
        toast.error("Could not change sign-in through Nocturne Relay");
      }
    });
  }

  async function disconnect() {
    if (
      !(await request.ask({
        title: "Disconnect this server from Nocturne Relay?",
        description: `Alerts that go through the relay stop until you connect again. ${signInWarning}`,
        confirmLabel: "Disconnect",
        destructive: true,
      }))
    )
      return;
    return run(async () => {
      try {
        const result = await onDisconnect();
        if (result.confirmed) {
          toast.success("Disconnected from Nocturne Relay");
        } else {
          toast.warning("Disconnected on this server only", {
            description:
              "The relay did not confirm. Remove this server in your Nocturne account too.",
          });
        }
      } catch {
        toast.error("Could not disconnect from Nocturne Relay");
      }
    });
  }
</script>

<Card data-testid="relay-card">
  <CardHeader class="flex flex-row items-center justify-between">
    <div class="flex items-center gap-3">
      <div class="p-2 rounded-lg bg-muted">
        <RadioTower class="h-5 w-5" />
      </div>
      <div>
        <CardTitle>Nocturne Relay</CardTitle>
        <CardDescription>
          Sends alerts and messages through services that need a hosted connection, such as Discord.
        </CardDescription>
      </div>
    </div>
    {#if phase === RelayConnectionPhase.Connected}
      <Badge variant="secondary">Connected</Badge>
    {:else if phase === RelayConnectionPhase.Pending}
      <Badge variant="outline">Waiting for approval</Badge>
    {:else if phase === RelayConnectionPhase.KeyRefused}
      <Badge variant="destructive">Not accepted</Badge>
    {/if}
  </CardHeader>

  <CardContent class="space-y-4">
    {#if status === null}
      <p class="text-sm text-muted-foreground">Could not read the relay status.</p>
    {:else}
      {#if earlierConnectFailed}
        <p class="text-sm text-muted-foreground" data-testid="relay-earlier-connect">
          The last connect did not finish. This server continues to use its current connection.
        </p>
      {:else if status.problem && phase !== RelayConnectionPhase.Pending}
        <Alert.Root variant="destructive">
          <TriangleAlert class="h-4 w-4" />
          <Alert.Description>{problemText[status.problem]}</Alert.Description>
        </Alert.Root>
      {/if}

      {#if status.originChanged}
        <Alert.Root data-testid="relay-origin-changed">
          <TriangleAlert class="h-4 w-4" />
          <Alert.Description>
            The address of this server changed after it connected. Sign-in through Nocturne Relay is
            off until you connect again.
          </Alert.Description>
        </Alert.Root>
      {/if}

      <div class="flex items-start justify-between gap-4">
        <div class="space-y-0.5 min-w-0">
          <Label for="relay-sign-in">Offer sign-in through Nocturne Relay</Label>
          <p class="text-sm text-muted-foreground">
            When your plan includes sign-in, people can sign in with Google, Microsoft, GitHub, or
            Discord through the relay. When this is off, alerts continue to go through the relay.
          </p>
        </div>
        <Switch
          id="relay-sign-in"
          data-testid="relay-sign-in-switch"
          bind:checked={
            () => status?.signInSwitchOn ?? true, (checked: boolean) => void setSignIn(checked)
          }
          disabled={busy}
        />
      </div>

      {#if !canConnect && phase !== RelayConnectionPhase.Pending}
        <p class="text-sm text-muted-foreground" data-testid="relay-no-public-origin">
          To connect, this server must have a public address. Set its base domain first.
        </p>
      {/if}

      {#if phase === RelayConnectionPhase.NotConnected}
        <p class="text-sm text-muted-foreground">
          Connect this server to your Nocturne account at {status.relayUrl}. You approve the
          connection there with a code.
        </p>
      {:else if phase === RelayConnectionPhase.Pending && status.pending}
        <div class="space-y-2" data-testid="relay-pending">
          <p class="text-sm">
            Open the page below, sign in to your Nocturne account, and enter this code:
          </p>
          <p class="font-mono text-2xl tracking-widest">{status.pending.userCode}</p>
          <Button
            variant="link"
            size="inline"
            href={approvalUrl}
            target="_blank"
            rel="noopener noreferrer"
          >
            {status.pending.verificationUri}
            <ExternalLink class="h-3 w-3" />
          </Button>
          <p class="text-xs text-muted-foreground">
            The code expires at {formatMediumDateTime(status.pending.expiresAt)}.
            {#if status.pending.reconnect}
              This server uses its current key until you approve.
            {/if}
          </p>
        </div>
      {/if}

      {#if status.instanceId && phase !== RelayConnectionPhase.NotConnected}
        <dl class="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1 text-sm">
          <dt class="text-muted-foreground">Server ID</dt>
          <dd class="font-mono">{status.instanceId}</dd>
          {#if entitlement?.state}
            <dt class="text-muted-foreground">Plan</dt>
            <dd data-testid="relay-plan">{planText[entitlement.state]}</dd>
          {/if}
          {#if entitlement?.paidThrough}
            <dt class="text-muted-foreground">Paid until</dt>
            <dd>{formatLongDate(entitlement.paidThrough)}</dd>
          {/if}
          {#if entitlement?.graceUntil}
            <dt class="text-muted-foreground">Relay stops on</dt>
            <dd>{formatLongDate(entitlement.graceUntil)}</dd>
          {/if}
          {#if socket}
            <dt class="text-muted-foreground">Socket</dt>
            <dd>
              {#if socket.connected}
                Open since {formatMediumDateTime(socket.since)}
              {:else if !socket.heldHere}
                Held by a different server process
              {:else}
                Closed
              {/if}
            </dd>
          {/if}
        </dl>

        {#if canCheck || shownOutcome}
          <div class="flex flex-wrap items-center gap-3" data-testid="relay-check">
            {#if canCheck}
              <Button
                variant="outline"
                size="sm"
                onclick={check}
                disabled={busy || checking || checkCoolingDown}
              >
                <RefreshCw class={checking ? "h-4 w-4 animate-spin" : "h-4 w-4"} />
                Check now
              </Button>
            {/if}
            {#if shownOutcome}
              <p
                bind:this={checkResult}
                tabindex="-1"
                class="flex items-center gap-2 text-sm outline-none"
                role="status"
                data-testid="relay-check-result"
              >
                {#if shownOutcome === RelayPlanCheckOutcome.Relaying}
                  <CircleCheck class="h-4 w-4 text-success" />
                {:else}
                  <CircleX class="h-4 w-4 text-destructive" />
                {/if}
                {checkText[shownOutcome]}
              </p>
            {:else if canCheck}
              <p class="text-sm text-muted-foreground">
                This server checks the plan again automatically. If you paid, select Check now.
              </p>
            {/if}
            {#if canCheck && checkCoolingDown}
              <p class="w-full text-xs text-muted-foreground" data-testid="relay-check-wait">
                You can check again after one minute.
              </p>
            {/if}
          </div>
        {/if}

        {#if entitlement?.standing === RelayEntitlementStanding.Expired}
          <Alert.Root variant="destructive">
            <TriangleAlert class="h-4 w-4" />
            <Alert.Description>
              This server could not get a current plan token from the relay. Alerts that go through
              the relay are not sent until it gets one.
            </Alert.Description>
          </Alert.Root>
        {:else if
          entitlement?.standing === RelayEntitlementStanding.None &&
          phase === RelayConnectionPhase.Connected
        }
          <p class="text-sm text-muted-foreground">This server does not have a plan token yet.</p>
        {/if}

        {#if (socket?.transports ?? []).length > 0}
          <ul class="space-y-1 text-sm" data-testid="relay-transports">
            {#each socket?.transports ?? [] as transport (transport.name)}
              <li class="flex items-center gap-2">
                {#if transport.ok}
                  <CircleCheck class="h-4 w-4 text-success" />
                {:else}
                  <CircleX class="h-4 w-4 text-destructive" />
                {/if}
                <span class="capitalize">{transport.name}</span>
                {#if !transport.ok && transport.reason}
                  <span class="text-muted-foreground">({transport.reason})</span>
                {/if}
              </li>
            {/each}
          </ul>
        {/if}
      {/if}
    {/if}
  </CardContent>

  {#if status !== null}
    <CardFooter class="flex justify-between">
      {#if
        phase === RelayConnectionPhase.Connected ||
        phase === RelayConnectionPhase.KeyRefused ||
        keyUnreadable
      }
        <Button variant="destructive" size="sm" onclick={disconnect} disabled={busy}>
          Disconnect
        </Button>
        <Button variant="outline" onclick={connect} disabled={busy || !canConnect}>
          Connect again
        </Button>
      {:else if phase === RelayConnectionPhase.Pending}
        <div></div>
        <Button variant="outline" onclick={cancel} disabled={busy}>Cancel</Button>
      {:else}
        <div></div>
        <Button onclick={connect} disabled={busy || !canConnect}>Connect</Button>
      {/if}
    </CardFooter>
  {/if}
</Card>

<ConfirmRequestDialog {request} />
