<script lang="ts">
  import { enumValue } from "#lib/components/ui/enum-value.js";
  import { untrack } from "svelte";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { EmptyState } from "#lib/components/shared/index.js";
  import {
    Select,
    SelectContent,
    SelectItem,
    SelectTrigger,
  } from "#lib/components/ui/select/index.js";
  import GripVertical from "@lucide/svelte/icons/grip-vertical";
  import Plus from "@lucide/svelte/icons/plus";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import { GlucoseProcessing, type GlucoseProcessingSourceDefault } from "#lib/api/index.js";

  interface Props {
    open: boolean;
    rules: GlucoseProcessingSourceDefault[];
    onSave: (rules: GlucoseProcessingSourceDefault[]) => void;
    onCancel: () => void;
  }

  let { open = $bindable(), rules, onSave, onCancel }: Props = $props();

  let localRules = $state<GlucoseProcessingSourceDefault[]>([]);
  let dragIndex = $state<number | null>(null);
  let dropIndex = $state<number | null>(null);

  // Reads `rules` untracked: a refresh while the dialog is open must not replace the draft.
  $effect(() => {
    if (open) {
      localRules = untrack(() => rules).map((r) => ({ ...r }));
    }
  });

  const missingPrefix = $derived(localRules.some((rule) => !rule.match?.trim()));

  function addRule() {
    localRules = [
      ...localRules,
      { match: "", field: "device", processing: GlucoseProcessing.Smoothed },
    ];
  }

  function removeRule(index: number) {
    localRules = localRules.filter((_, i) => i !== index);
  }

  function handleSave() {
    onSave(localRules);
  }
</script>

<Dialog.Root bind:open>
  <Dialog.Content class="sm:max-w-[640px]">
    <Dialog.Header>
      <Dialog.Title>Source default rules</Dialog.Title>
      <Dialog.Description>
        Configure glucose processing defaults per uploading client. Rules are evaluated from top to
        bottom. The first match wins.
      </Dialog.Description>
    </Dialog.Header>

    <div class="@container space-y-2 py-4">
      {#if localRules.length === 0}
        <EmptyState
          art="plug"
          size="compact"
          variant="outline"
          title="No rules configured"
          body="Add a rule to set processing defaults based on the uploading client."
        />
      {:else}
        {#each localRules as rule, index (index)}
          <div
            role="listitem"
            draggable="true"
            ondragstart={(e) => {
              dragIndex = index;
              e.dataTransfer?.setData("text/plain", String(index));
            }}
            ondragover={(e) => {
              e.preventDefault();
              dropIndex = index;
            }}
            ondrop={(e) => {
              e.preventDefault();
              if (dragIndex !== null && dragIndex !== index) {
                const updated = [...localRules];
                const [item] = updated.splice(dragIndex, 1);
                updated.splice(index, 0, item);
                localRules = updated;
              }
              dragIndex = null;
              dropIndex = null;
            }}
            ondragend={() => {
              dragIndex = null;
              dropIndex = null;
            }}
            class="flex flex-wrap items-center gap-2 rounded-lg border p-2 transition-all @lg:flex-nowrap {dropIndex ===
            index
              ? 'border-primary bg-accent drop-mark'
              : 'border-border'} {dragIndex === index ? 'opacity-50' : ''}"
          >
            <GripVertical class="h-4 w-4 shrink-0 text-muted-foreground cursor-grab" />

            <div class="min-w-0 flex-1 @lg:w-[120px] @lg:flex-none">
              <Select
                type="single"
                value={rule.field}
                onValueChange={(value) => {
                  localRules[index].field = value;
                }}
              >
                <SelectTrigger>
                  <span>{rule.field === "app" ? "App" : "Device"}</span>
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="device">Device</SelectItem>
                  <SelectItem value="app">App</SelectItem>
                </SelectContent>
              </Select>
            </div>

            <div class="order-last basis-full min-w-0 @lg:order-none @lg:basis-auto @lg:flex-1">
              <Input
                placeholder="Prefix to match..."
                value={rule.match}
                oninput={(e: Event & { currentTarget: HTMLInputElement }) => {
                  localRules[index].match = e.currentTarget.value;
                }}
              />
            </div>

            <div class="min-w-0 flex-1 @lg:w-[150px] @lg:flex-none">
              <Select
                type="single"
                value={rule.processing}
                onValueChange={(value) => {
                  localRules[index].processing =
                    enumValue(GlucoseProcessing, value) ?? rule.processing;
                }}
              >
                <SelectTrigger>
                  <span>{rule.processing}</span>
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value={GlucoseProcessing.Smoothed}>Smoothed</SelectItem>
                  <SelectItem value={GlucoseProcessing.Unsmoothed}>Unsmoothed</SelectItem>
                </SelectContent>
              </Select>
            </div>

            <Button
              variant="ghost-destructive"
              size="icon-sm"
              class="shrink-0"
              aria-label="Remove rule {index + 1}"
              onclick={() => removeRule(index)}
            >
              <Trash2 class="h-4 w-4" />
            </Button>
          </div>
        {/each}
      {/if}

      <Button variant="outline" size="sm" class="w-full" onclick={addRule}>
        <Plus class="h-4 w-4 mr-2" />
        Add rule
      </Button>

      {#if missingPrefix}
        <p id="source-default-missing-prefix" class="text-sm text-muted-foreground">
          Enter a prefix for each rule.
        </p>
      {/if}
    </div>

    <Dialog.Footer>
      <Button variant="outline" onclick={onCancel}>Cancel</Button>
      <Button
        onclick={handleSave}
        disabled={missingPrefix}
        aria-describedby={missingPrefix ? "source-default-missing-prefix" : undefined}
      >
        Save
      </Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
