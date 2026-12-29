<script lang="ts">
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import Printer from "@lucide/svelte/icons/printer";
  import { Button } from "@nocturne/ui/ui/button";
  import { Label } from "@nocturne/ui/ui/label";
  import { Switch } from "@nocturne/ui/ui/switch";
  import { guide } from "./guide.svelte.js";
  import GuideHeading from "./GuideHeading.svelte";
  import { deviceLabel } from "./plan.svelte.js";
  import { open } from "./screens.js";
  import type { Asker } from "./questions.svelte.js";

  let named = $state(true);
  const reader = $derived<Asker>({
    self: guide.self,
    name: named ? guide.name : "",
    has: (id, option) => guide.has(id, option),
  });
</script>

<div class="mx-auto max-w-2xl py-4 lg:py-10 print:max-w-none print:py-0">
  <div class="mb-8 flex flex-wrap items-center gap-x-6 gap-y-3 print:hidden">
    <Button variant="ghost-muted" onclick={() => open({ kind: "map" })}>
      <ArrowLeft aria-hidden="true" />
      My plan
    </Button>
    <Button onclick={() => window.print()}>
      <Printer aria-hidden="true" />
      Print
    </Button>
    {#if guide.name}
      <span class="flex items-center gap-2">
        <Switch id="print-name" bind:checked={named} />
        <Label for="print-name">Show the name</Label>
      </span>
    {/if}
  </div>

  <GuideHeading>
    {#if reader.name}Nocturne setup for {reader.name}{:else}Nocturne setup{/if}
  </GuideHeading>
  <p class="mt-2 text-sm text-muted-foreground">
    Keep the alarms of the sensor and the pump on. Do not write passwords on this page.
  </p>

  <ol class="mt-6 list-none space-y-6 p-0 print:mt-4 print:space-y-4">
    {#each guide.plan.chapters as chapter (chapter.id)}
      <li>
        <h2 class="break-after-avoid text-lg font-semibold print:text-base">
          {chapter.title}
          {#if chapter.optional}
            <span class="font-normal text-muted-foreground">(optional)</span>
          {/if}
        </h2>
        <ol class="mt-2 list-none space-y-2 p-0 print:space-y-1">
          {#each chapter.steps as step (step.id)}
            {@const done = guide.done.includes(step.id)}
            <li class="flex break-inside-avoid gap-3">
              <span
                class="mt-1 flex size-4 shrink-0 items-center justify-center rounded-sm border border-foreground/60 text-xs"
                role="img"
                aria-label={done ? "Done" : "Not done"}
              >
                {#if done}<span class="size-2 rounded-xs bg-foreground"></span>{/if}
              </span>
              <span class="min-w-0">
                <span class="block">{step.title}</span>
                <span class="block text-sm text-muted-foreground">
                  {deviceLabel(step.device, reader)}{#if step.sees}
                    . You see: {step.sees}
                  {/if}
                </span>
                {#if step.printsWarning}
                  <span class="block text-sm font-medium">{step.body[0]}</span>
                {/if}
                {#if step.asked}
                  <span class="mt-1 block text-sm">
                    {#each step.asked as { asks, answer } (asks)}
                      <span class="block">
                        <span class="text-muted-foreground">{asks}</span>
                        {answer}
                      </span>
                    {/each}
                  </span>
                {/if}
                {#if step.command}
                  <code class="mt-1 block text-xs whitespace-pre-wrap wrap-anywhere">
                    {step.command}
                  </code>
                {/if}
              </span>
            </li>
          {/each}
        </ol>
        {#if chapter.warning}
          <p class="mt-2 text-sm font-medium">{chapter.warning}</p>
        {/if}
        {#if chapter.glucose}
          <p class="mt-2 text-sm font-medium">
            {chapter.result} You can stop here, or do the rest on another day.
          </p>
        {/if}
      </li>
    {/each}
  </ol>
</div>
