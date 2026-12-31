<script lang="ts">
  import { browser } from "$app/env";
  import { resolve } from "$app/paths";
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import CircleCheck from "@lucide/svelte/icons/circle-check";
  import { ConfirmationBackground, DropGroup } from "water-ui";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import { getSetupHub } from "#lib/api/generated/setupHubs.generated.remote.js";
  import { held } from "#lib/api/held-query.svelte.js";
  import { getServicesOverview } from "#lib/api/generated/services.generated.remote.js";
  import { getPatientRelationship } from "#lib/api/generated/tenantSettings.generated.remote.js";
  import { PatientRelationship, SetupHubItemKey, SetupHubItemState } from "#lib/api/index.js";
  import { patientVoice } from "#lib/onboarding/patient-voice.svelte.js";
  import { page } from "$app/state";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { guidePlan } from "#lib/setup-plan/guide-plan.svelte.js";
  import { connectedSources, ofKind, planParts } from "#lib/setup-plan/plan-marks.js";
  import type { PlanMeaning } from "#lib/setup-plan/plan-meaning.svelte.js";
  import PlanInList from "#lib/setup-plan/PlanInList.svelte";
  import PlanQuestion from "#lib/setup-plan/PlanQuestion.svelte";
  import SetupChrome from "../SetupChrome.svelte";
  import HubItemRow from "./HubItemRow.svelte";
  import HubBasics from "./HubBasics.svelte";
  import HubRecipientQuestion from "./HubRecipientQuestion.svelte";
  import HubStepDown from "./HubStepDown.svelte";

  const hubQuery = getSetupHub();
  const relationshipQuery = getPatientRelationship();

  const hub = $derived(hubQuery.current);
  const voice = $derived(patientVoice(relationshipQuery.current));
  /** The rows with nothing left to ask, by what a plan calls them. Undefined until the list is read. */
  const closedKinds = $derived.by(() => {
    if (!hub) return undefined;
    const isOpen = (key: SetupHubItemKey) =>
      hub.items?.some((item) => item.key === key && item.state === SetupHubItemState.Open);
    return new Set<PlanMeaning["kind"]>([
      ...(isOpen(SetupHubItemKey.Sharing) ? [] : (["audience"] as const)),
      ...(isOpen(SetupHubItemKey.Alerts) ? [] : (["alert"] as const)),
    ]);
  });
  // Only a person with a plan needs to know what is connected.
  const overview = $derived(
    guidePlan.accepted.size > 0 ? held(getServicesOverview()).current : undefined
  );
  const plannedRows = $derived.by(() => {
    const { marked } = planParts(guidePlan.accepted, {
      stage: "hub",
      connected: connectedSources(
        overview?.availableConnectors ?? [],
        overview?.activeDataSources ?? []
      ),
      closed: closedKinds,
    });
    return new Set<SetupHubItemKey | undefined>([
      ...(overview && ofKind(marked, "source").length > 0 ? [SetupHubItemKey.ConnectData] : []),
      ...(ofKind(marked, "audience").length > 0 ? [SetupHubItemKey.Sharing] : []),
      ...(ofKind(marked, "alert").length > 0 ? [SetupHubItemKey.Alerts] : []),
    ]);
  });
  const complete = $derived(hub !== undefined && hub.openCount === 0);
  const handover = $derived(hub?.handover);
  const isRecipient = $derived(!!handover && !handover.callerIsHelper);
  const recipientToAnswer = $derived(isRecipient && !handover?.recipientAnswered);
  /** Setting it up for someone else is the helper's answer, never the recipient's. */
  const RECIPIENT_ANSWERS = [PatientRelationship.Self, PatientRelationship.Caregiver];

  /** How long the wash over the finished hub holds before the card collapses. */
  const WASH_MS = 3200;

  // Whether this tab last saw the hub with items open. Kept per tab: it only decides the finish.
  const SEEN_OPEN_KEY = "nocturne.setup-hub.open";
  const seenOpen = browser ? readSeenOpen() : false;

  function readSeenOpen(): boolean {
    try {
      return sessionStorage.getItem(SEEN_OPEN_KEY) === "true";
    } catch {
      return false;
    }
  }

  // Only a hub finished since it was last seen open earns the finish; one opened already finished
  // starts collapsed. The finish washes, then collapses.
  let sawOpen = seenOpen;
  let washing = $state(false);
  $effect(() => {
    if (!hub) return;
    if (!complete) sawOpen = true;
    else if (sawOpen) {
      sawOpen = false;
      washing = true;
    }
  });
  $effect(() => {
    if (!washing) return;
    const timer = setTimeout(() => (washing = false), WASH_MS);
    return () => clearTimeout(timer);
  });

  $effect(() => {
    if (!hub) return;
    try {
      sessionStorage.setItem(SEEN_OPEN_KEY, String(!complete));
    } catch {
      // Without storage a hub finished on a guided page opens collapsed, with no finish.
    }
  });
</script>

<svelte:head>
  <title>Setup - Nocturne</title>
</svelte:head>

<SetupChrome>
  {#snippet actions()}
    <Button variant="ghost-muted" size="xs" href={resolve("")}>Go to dashboard</Button>
  {/snippet}
  <div class="mx-auto w-full max-w-3xl">
    <PlanQuestion
      stage="hub"
      owner={satisfiesScope(page.data.effectivePermissions ?? [], "*")}
      known={{ closed: closedKinds }}
    >
      {#snippet inUse()}<PlanInList closed={closedKinds} />{/snippet}
      <div class="flex flex-col gap-6">
        {#if complete && !washing}
          <Card.Root variant="success" size="sm" data-testid="hub-all-set">
            <div class="flex items-center gap-4">
              <CircleCheck class="h-6 w-6 shrink-0 text-success" />
              <div class="flex flex-col gap-1">
                <h1 class="font-brand text-2xl font-light">Setup is complete</h1>
                <p class="text-sm text-muted-foreground">
                  Everything here is done or set aside. You can change any of it below.
                </p>
              </div>
            </div>
          </Card.Root>
        {:else}
          <Card.Root size="flush" class="@container relative" data-testid="hub-header">
            {#if washing}
              <ConfirmationBackground palette="moss" />
            {/if}
            <div class="relative flex flex-col gap-2 p-6">
              <h1 class="font-brand font-hairline text-3xl leading-tight @xl:text-4xl">
                {#if recipientToAnswer}
                  {handover?.helperName} set up
                  <em class="not-italic font-light text-primary">Nocturne</em> for you.
                {:else if voice.kind === "self"}
                  Make Nocturne <em class="not-italic font-light text-primary">yours</em>.
                {:else if voice.kind === "named"}
                  Set Nocturne up for
                  <em class="not-italic font-light text-primary">{voice.name}</em>.
                {:else}
                  Finish setting up <em class="not-italic font-light text-primary">Nocturne</em>.
                {/if}
              </h1>
              {#if recipientToAnswer}
                <p class="text-sm text-muted-foreground" data-testid="hub-handover">
                  A few things only you can decide.
                </p>
              {/if}
              {#if hub}
                <p class="text-sm text-muted-foreground" data-testid="hub-progress">
                  {hub.resolvedCount} of {hub.totalCount} set up. Each of these is optional: do what
                  helps, and mark the rest "not for me".
                </p>
              {:else}
                <Skeleton class="h-4 w-64 max-w-full" />
              {/if}
            </div>
          </Card.Root>
        {/if}

        {#if recipientToAnswer}
          <HubRecipientQuestion offered={RECIPIENT_ANSWERS} />
        {/if}

        <Card.Root size="flush">
          {#if hub}
            <DropGroup name="setup hub items">
              <ul class="divide-y">
                {#each hub.items ?? [] as item (item.key)}
                  <li>
                    <HubItemRow
                      {item}
                      {voice}
                      planned={item.state === SetupHubItemState.Open && plannedRows.has(item.key)}
                    />
                  </li>
                {/each}
              </ul>
            </DropGroup>
          {:else}
            <div class="flex flex-col gap-3 p-6">
              {#each [0, 1, 2] as row (row)}
                <Skeleton class="h-10 w-full" />
              {/each}
            </div>
          {/if}
        </Card.Root>

        {#if handover?.canStepDown}
          <HubStepDown />
        {/if}

        <HubBasics
          {voice}
          unanswered={recipientToAnswer}
          offered={isRecipient ? RECIPIENT_ANSWERS : undefined}
        />

        <div class="flex justify-end">
          <Button variant="outline" href={resolve("")}>
            Go to dashboard
            <ArrowRight class="h-4 w-4" />
          </Button>
        </div>
      </div>
    </PlanQuestion>
  </div>
</SetupChrome>
