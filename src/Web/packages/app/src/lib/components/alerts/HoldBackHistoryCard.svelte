<script lang="ts">
  import { getHoldBacks } from "#lib/api/generated/alerts.generated.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { formatElapsedDuration } from "#lib/utils/duration.svelte.js";
  import { formatDateTimeCompact } from "#lib/utils/formatting.js";
  import { unnamedLabel } from "./alert-labels.svelte";

  let page = $state(1);
  const query = $derived(getHoldBacks({ page, pageSize: 10 }));
</script>

<svelte:boundary>
  {#snippet pending()}{/snippet}

  {#snippet failed(error)}
    <div
      class="rounded-md border border-destructive/40 bg-destructive/5 p-3 text-sm text-destructive"
    >
      {remoteErrorMessage(error, "Failed to load the rules that were held back")}
    </div>
  {/snippet}

  {@const holdBacks = await query}

  {#if holdBacks?.totalCount}
    <Card data-testid="hold-back-history">
      <CardHeader>
        <CardTitle class="text-base">
          Held back
          <span class="text-sm font-normal text-muted-foreground">
            ({holdBacks.totalCount} total)
          </span>
        </CardTitle>
        <CardDescription>
          The conditions of these rules were true, but the rules waited for another alert.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <ul class="space-y-2">
          {#each holdBacks.items ?? [] as h (h.id)}
            <li class="rounded-md border bg-background px-3 py-2">
              <div class="flex items-center gap-2">
                <span class="truncate text-sm font-semibold">{h.ruleName || unnamedLabel()}</span>
                {#if !h.endedAt}
                  <Badge variant="secondary" size="sm" class="shrink-0">Now</Badge>
                {/if}
              </div>
              <p class="text-xs text-muted-foreground">
                Held back by "{h.heldBackByName || unnamedLabel()}"
              </p>
              <p class="text-xs text-muted-foreground">
                {formatDateTimeCompact(h.startedAt) || "—"}{#if h.endedAt}
                  → {formatDateTimeCompact(h.endedAt) || "—"} ·
                  {formatElapsedDuration(h.startedAt, h.endedAt, "—")}
                {/if}
              </p>
            </li>
          {/each}
        </ul>

        {#if (holdBacks.totalPages ?? 1) > 1}
          <div class="mt-4 flex items-center justify-between">
            <Button
              type="button"
              variant="outline"
              size="sm"
              disabled={page <= 1}
              onclick={() => (page = page - 1)}
            >
              Previous
            </Button>
            <span class="text-xs text-muted-foreground tabular-nums">
              Page {page} of {holdBacks.totalPages}
            </span>
            <Button
              type="button"
              variant="outline"
              size="sm"
              disabled={page >= (holdBacks.totalPages ?? 1)}
              onclick={() => (page = page + 1)}
            >
              Next
            </Button>
          </div>
        {/if}
      </CardContent>
    </Card>
  {/if}
</svelte:boundary>
