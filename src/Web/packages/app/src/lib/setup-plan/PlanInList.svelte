<script lang="ts">
  import { onMount } from "svelte";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { fresh } from "#lib/api/fresh-query.js";
  import { SetupHubItemKey, type ServicesOverview } from "#lib/api/index.js";
  import { getServicesOverview } from "#lib/api/generated/services.generated.remote.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import type { PlanProductId } from "#lib/constants/setup-plan.js";
  import { setupHubItems } from "#lib/setup-hub/items.svelte.js";
  import { guidePlan } from "./guide-plan.svelte.js";
  import { planProductName } from "./plan-meaning.svelte.js";
  import { connectedSources, ofKind, planParts, type PlanState } from "./plan-marks.js";
  import PlanBadge from "./PlanBadge.svelte";
  import PlanMoves from "./PlanMoves.svelte";
  import PlanProducts from "./PlanProducts.svelte";

  interface Props {
    /** The kinds whose row in the setup list is not open. Undefined until the list is read. */
    closed: PlanState["closed"];
  }

  const { closed }: Props = $props();

  // The list's own "Connect data" row goes away with the first source, so the rest of a plan needs
  // a way in of its own.
  const connectHref = resolve("/(unauthenticated)/setup/(guided)/connect-data");
  const overviewQuery = getServicesOverview();
  let overview = $state.raw<ServicesOverview>();
  let failed = $state(false);

  // The page that connects a source holds the same query, with the answer from before the save.
  onMount(async () => {
    try {
      overview = (await fresh(overviewQuery)) ?? {};
    } catch {
      // The page behind the link reads the same list, and says there why it could not.
      failed = true;
    }
  });

  const parts = $derived(
    planParts(guidePlan.accepted, {
      stage: "hub",
      connected: connectedSources(
        overview?.availableConnectors ?? [],
        overview?.activeDataSources ?? []
      ),
      closed,
    })
  );
  const sources = $derived(ofKind(parts.marked, "source"));
  const rows = $derived.by(() => {
    const items = setupHubItems();
    return [
      ...(ofKind(parts.marked, "audience").length > 0 ? [items[SetupHubItemKey.Sharing]] : []),
      ...(ofKind(parts.marked, "alert").length > 0 ? [items[SetupHubItemKey.Alerts]] : []),
    ];
  });

  const listsSources = $derived(overview !== undefined && sources.length > 0);
  const listsRows = $derived(closed !== undefined && rows.length > 0);

  /** The product goes with the navigation and not in the address, which a server log would keep. */
  function connect(event: MouseEvent, source: PlanProductId) {
    if (event.metaKey || event.ctrlKey || event.shiftKey) return;
    event.preventDefault();
    void goto(connectHref, { state: { connectSource: source } });
  }
</script>

<div class="flex flex-col gap-2">
  {#if listsSources || listsRows}
    <div><PlanBadge /></div>
  {/if}
  {#if overview}
    {#if listsSources}
      <div class="flex flex-wrap items-center gap-x-3 gap-y-1">
        Still to do:
        {#each sources as source (source)}
          <Button
            variant="link-underlined"
            size="inline"
            href={connectHref}
            onclick={(event: MouseEvent) => connect(event, source)}
          >
            Connect {planProductName(source)}
          </Button>
        {/each}
      </div>
    {/if}
  {:else if failed}
    <div>
      We could not check which sources of your plan are connected.
      <Button variant="link-underlined" size="inline" href={connectHref}>See the sources</Button>
    </div>
  {:else}
    <Skeleton class="h-4 w-56 max-w-full" />
  {/if}
  {#if listsRows}
    <div class="flex flex-wrap items-center gap-x-3 gap-y-1">
      Also in:
      {#each rows as row (row.slug)}
        <Button
          variant="link-underlined"
          size="inline"
          href={resolve("/(unauthenticated)/setup/(guided)/[item]", { item: row.slug })}
        >
          {row.title}
        </Button>
      {/each}
    </div>
  {/if}
  {#if overview && parts.move.length > 0}
    <p data-testid="plan-move"><PlanMoves ids={parts.move} /></p>
  {/if}
  {#if overview && parts.guide.length > 0}
    <div class="flex flex-wrap items-center gap-x-2 gap-y-1">
      Do these from the guide:
      <PlanProducts ids={parts.guide} />
    </div>
  {:else if overview && parts.marked.length === 0 && parts.move.length === 0}
    This setup has nothing more to do from your plan.
  {/if}
</div>
