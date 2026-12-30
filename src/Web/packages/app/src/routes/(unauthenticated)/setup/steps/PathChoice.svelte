<script lang="ts">
  import Check from "@lucide/svelte/icons/check";
  import Sprout from "@lucide/svelte/icons/sprout";
  import Cable from "@lucide/svelte/icons/cable";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import * as RadioGroup from "#lib/components/ui/radio-group/index.js";
  import ChoiceCard from "#lib/components/wizard/ChoiceCard.svelte";

  import type { PatientVoice } from "#lib/onboarding/patient-voice.svelte.js";

  interface Props {
    path: "fresh" | "migration";
    voice: PatientVoice;
    /** The Nightscout path is in the person's plan. It then comes first, with a mark. */
    migrationPlanned?: boolean;
  }

  let { path = $bindable(), voice, migrationPlanned = false }: Props = $props();

  const PATHS = $derived([
    {
      value: "fresh",
      icon: Sprout,
      title: "Start with a blank slate",
      description:
        "I am new to open-source diabetes data, or I prefer not to bring old data with me.",
      bullets: [
        "Connect a CGM, pump, or phone app",
        "Skip anything and set it up later",
        voice.kind === "self"
          ? "Land on your dashboard"
          : voice.kind === "named"
            ? `Land on ${voice.name}'s dashboard`
            : "Land on the dashboard",
      ],
    },
    {
      value: "migration",
      icon: Cable,
      title:
        voice.kind === "self"
          ? "Migrate my Nightscout data"
          : voice.kind === "named"
            ? `Migrate ${voice.name}'s Nightscout data`
            : "Migrate Nightscout data",
      description:
        voice.kind === "self"
          ? "I already run Nightscout. Copy my history across without changing my Nightscout site."
          : voice.kind === "named"
            ? `${voice.name} already has a Nightscout site. Copy ${voice.name}'s history across without changing that site.`
            : "There is already a Nightscout site. Copy its history across without changing that site.",
      bullets: [
        "Point at the existing Nightscout address",
        "Import entries, treatments, and profiles",
        "Keep Nightscout running while you try Nocturne",
      ],
    },
  ] as const);
  const shown = $derived(migrationPlanned ? PATHS.toReversed() : PATHS);
</script>

<div class="@container flex flex-col items-center gap-10 px-4 py-8">
  <div class="flex flex-col items-center gap-4 text-center">
    <!-- prettier-ignore -->
    <h1
      id="path-choice-heading"
      class="font-brand font-hairline leading-tight tracking-tight text-foreground text-3xl @lg:text-4xl @min-[40rem]:text-5xl"
    >
      How are you <em class="not-italic font-light text-primary">arriving</em>?
    </h1>
    <p class="max-w-140 text-base leading-relaxed text-muted-foreground">
      Nocturne can copy the history from a Nightscout site, or start with no data.
    </p>
  </div>

  <RadioGroup.Root
    class="w-full max-w-170 grid-cols-1 gap-5 @lg:grid-cols-2"
    aria-labelledby="path-choice-heading"
    value={path}
    onValueChange={(value) => {
      if (value === "fresh" || value === "migration") path = value;
    }}
  >
    {#each shown as option (option.value)}
      <ChoiceCard value={option.value}>
        <span class="flex w-full flex-col gap-5 p-2">
          <span class="flex items-center gap-2">
            <option.icon class="size-6 text-primary" aria-hidden="true" />
            {#if migrationPlanned && option.value === "migration"}
              <Badge>In your plan</Badge>
            {/if}
          </span>

          <span class="font-brand text-xl font-normal leading-snug text-foreground">
            {option.title}
          </span>

          <span class="text-sm leading-relaxed text-muted-foreground">
            {option.description}
          </span>

          <span class="flex flex-col gap-2.5">
            {#each option.bullets as bullet (bullet)}
              <span class="flex items-start gap-2.5 text-sm text-foreground">
                <Check class="mt-0.5 h-4 w-4 shrink-0 text-primary" />
                {bullet}
              </span>
            {/each}
          </span>
        </span>
      </ChoiceCard>
    {/each}
  </RadioGroup.Root>
</div>
