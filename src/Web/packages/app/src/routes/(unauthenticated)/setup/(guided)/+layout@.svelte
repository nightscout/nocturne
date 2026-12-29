<script lang="ts">
  import { onMount } from "svelte";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import Check from "@lucide/svelte/icons/check";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { FormError } from "#lib/forms/index.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import {
    getSetupHub,
    setSetupHubItemState,
  } from "#lib/api/generated/setupHubs.generated.remote.js";
  import { getPatientRelationship } from "#lib/api/generated/tenantSettings.generated.remote.js";
  import { SetupHubItemState, type SetupHubItemKey } from "#lib/api/index.js";
  import { warmEngineWhenDue } from "#lib/engine-warm.svelte.js";
  import { patientVoice } from "#lib/onboarding/patient-voice.svelte.js";
  import {
    alertsProblemHref,
    alertsProblemLabel,
    alertsProblemText,
  } from "#lib/setup-hub/alerts-problem.svelte.js";
  import { setupHubItems } from "#lib/setup-hub/items.svelte.js";
  import { guidePlan } from "#lib/setup-plan/guide-plan.svelte.js";
  import SetupChrome from "../SetupChrome.svelte";

  let { children } = $props();

  warmEngineWhenDue();

  onMount(() => guidePlan.restore());

  const key = $derived<SetupHubItemKey>(page.data.item);
  const view = $derived(setupHubItems()[key]);

  const hubQuery = getSetupHub();
  const relationshipQuery = getPatientRelationship();
  const voice = $derived(patientVoice(relationshipQuery.current));
  const hubItem = $derived(hubQuery.current?.items?.find((i) => i.key === key));
  const itemState = $derived(hubItem?.state);

  let error = $state<string | undefined>(undefined);

  async function setAside(next: SetupHubItemState) {
    try {
      error = undefined;
      await setSetupHubItemState({ key, request: { state: next } });
      if (next === SetupHubItemState.NotForMe) await goto(resolve("setup"));
    } catch (err) {
      error = describeSubmitError(err, "We could not save that.");
    }
  }
</script>

<svelte:head>
  <title>{view.title} - Setup - Nocturne</title>
</svelte:head>

<SetupChrome>
  {#snippet actions()}
    <Button variant="ghost-muted" size="xs" href={resolve("setup")}>
      <ArrowLeft class="h-4 w-4" />Back to setup
    </Button>
  {/snippet}

  <Card.Root size="flush" class="@container mx-auto w-full max-w-3xl" data-testid="guided-item">
    <div class="flex items-start gap-4 border-b px-5 py-6 @xl:px-7">
      <span class="flex h-10 w-10 shrink-0 items-center justify-center rounded-xl bg-primary/10">
        <view.icon class="h-5 w-5 text-primary" />
      </span>
      <div class="flex flex-col gap-1">
        <h1 class="font-brand text-3xl font-light leading-tight">{view.title}</h1>
        <p class="text-sm text-muted-foreground">{view.description(voice)}</p>
      </div>
    </div>

    <div class="flex flex-col gap-6 px-5 py-6 @xl:px-7">
      {#if hubItem?.alertsProblem}
        <Alert.Root variant="warning" data-testid="alerts-problem">
          <TriangleAlert />
          <Alert.Title>{alertsProblemLabel(hubItem.alertsProblem)}</Alert.Title>
          <Alert.Description>
            {alertsProblemText(hubItem.alertsProblem)}
            {#if hubItem.alertsProblem.ownRuleId}
              <!-- eslint-disable svelte/no-navigation-without-resolve -- resolved in alerts-problem.svelte.ts -->
              <a
                href={alertsProblemHref(hubItem.alertsProblem)}
                class="font-medium underline underline-offset-4"
              >
                Open this alert
              </a>
              <!-- eslint-enable svelte/no-navigation-without-resolve -->
            {/if}
          </Alert.Description>
        </Alert.Root>
      {/if}
      {@render children()}
    </div>

    <div
      class="flex flex-wrap items-center justify-between gap-3 border-t bg-muted/40 px-5 py-4 @xl:px-7"
    >
      <Button variant="outline" href={resolve("setup")}>
        <ArrowLeft class="h-4 w-4" />Back to setup
      </Button>

      <div class="flex items-center gap-3">
        <FormError issues={error} />
        {#if hubItem?.canSetAside}
          {#if itemState === SetupHubItemState.Done}
            <Badge variant="success"><Check />Done</Badge>
          {:else if itemState === SetupHubItemState.NotForMe}
            <Button variant="ghost" onclick={() => setAside(SetupHubItemState.Open)}>
              Put it back on the list
            </Button>
          {:else if itemState === SetupHubItemState.Open}
            <Button variant="ghost" onclick={() => setAside(SetupHubItemState.NotForMe)}>
              {view.notForMeLabel ?? "Not for me"}
            </Button>
          {/if}
        {/if}
      </div>
    </div>
  </Card.Root>
</SetupChrome>
