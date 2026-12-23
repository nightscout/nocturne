<script lang="ts">
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import Pencil from "@lucide/svelte/icons/pencil";
  import { completionReasonLabel } from "./completion-reasons.svelte";
  import { EmptyState } from "#lib/components/shared/index.js";
  import { CompletionReason, type TrackerInstanceDto } from "#lib/api/index.js";

  interface Props {
    historyInstances: TrackerInstanceDto[];
    openEditRunDialog: (run: TrackerInstanceDto) => void;
    formatAge: (hours: number) => string;
    formatDate: (dateStr: Date | undefined | string) => string;
  }

  let { historyInstances, openEditRunDialog, formatAge, formatDate }: Props = $props();
</script>

<Tabs.Content value="history">
  <Card data-testid="tracker-history">
    <CardHeader>
      <CardTitle>History</CardTitle>
      <CardDescription>Completed tracker instances</CardDescription>
    </CardHeader>
    <CardContent>
      {#if historyInstances.length === 0}
        <EmptyState art="clock" title="No history yet" />
      {:else}
        <div class="space-y-2">
          {#each historyInstances as instance (instance.id)}
            <div
              class="flex flex-col gap-1 p-3 rounded-lg border @md:flex-row @md:items-center @md:justify-between"
            >
              <div class="min-w-0">
                <div class="font-medium break-words">{instance.definitionName}</div>
                <div class="text-sm text-muted-foreground break-words">
                  {formatAge(instance.ageHours ?? 0)} ·
                  {completionReasonLabel(instance.completionReason ?? CompletionReason.Completed)}
                  {#if instance.startNotes}
                    · {instance.startNotes}
                  {/if}
                  {#if instance.completionNotes}
                    · {instance.completionNotes}
                  {/if}
                </div>
              </div>
              <div class="flex shrink-0 items-center gap-2 text-sm text-muted-foreground">
                {formatDate(instance.completedAt ?? instance.startedAt)}
                <Button
                  variant="ghost"
                  size="icon-touch"
                  onclick={() => openEditRunDialog(instance)}
                  aria-label="Edit {instance.definitionName}"
                >
                  <Pencil class="h-4 w-4" />
                </Button>
              </div>
            </div>
          {/each}
        </div>
      {/if}
    </CardContent>
  </Card>
</Tabs.Content>
