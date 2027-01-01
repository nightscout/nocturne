<script lang="ts">
  import Check from "@lucide/svelte/icons/check";
  import type { PatientVoice } from "#lib/onboarding/patient-voice.svelte.js";

  let {
    path,
    currentStep,
    furthestStep,
    steps,
    voice,
    onJumpToStep,
  }: {
    path: "fresh" | "migration";
    currentStep: number;
    /** The last step reached; the steps after it cannot be jumped to. */
    furthestStep: number;
    steps: readonly { id: string; label: string }[];
    voice: PatientVoice;
    onJumpToStep: (index: number) => void;
  } = $props();
</script>

<nav class="flex flex-col gap-4 @4xl/wizard:gap-8">
  <h2
    class="font-brand text-2xl @4xl/wizard:text-4xl font-hairline leading-tight tracking-tight text-foreground"
  >
    {#if path === "fresh"}
      {#if voice.kind === "self"}
        Get your data <em class="not-italic text-primary">flowing.</em>
      {:else if voice.kind === "named"}
        Get {voice.name}'s data <em class="not-italic text-primary">flowing.</em>
      {:else}
        Get the data <em class="not-italic text-primary">flowing.</em>
      {/if}
    {:else if voice.kind === "self"}
      Bring your <em class="not-italic text-primary">history</em> across.
    {:else if voice.kind === "named"}
      Bring {voice.name}'s <em class="not-italic text-primary">history</em> across.
    {:else}
      Bring the <em class="not-italic text-primary">history</em> across.
    {/if}
  </h2>

  <p class="hidden @4xl/wizard:block text-sm leading-relaxed text-muted-foreground">
    {#if path === "fresh"}
      A few short steps. Skip anything you are not ready for. You can change every choice in
      Settings afterwards.
    {:else if voice.kind === "self"}
      We will connect to your Nightscout site and copy your history across. Your Nightscout site is
      not changed, and your uploaders keep sending to it until you choose to move them.
    {:else if voice.kind === "named"}
      We will connect to the Nightscout site and copy {voice.name}'s history across. The site is not
      changed, and its uploaders keep sending to it until you choose to move them.
    {:else}
      We will connect to the Nightscout site and copy its history across. The site is not changed,
      and its uploaders keep sending to it until you choose to move them.
    {/if}
  </p>

  <ol class="hidden @4xl/wizard:flex flex-col">
    {#each steps as step, index (step.id)}
      {@const isDone = index < currentStep}
      {@const isCurrent = index === currentStep}
      {@const isFuture = index > currentStep}
      {@const isLast = index === steps.length - 1}

      <li class="flex flex-col">
        <button
          type="button"
          onclick={() => onJumpToStep(index)}
          disabled={index > furthestStep}
          aria-current={isCurrent ? "step" : undefined}
          data-testid="step-{step.id}"
          class="group flex items-center gap-3 rounded-md text-left text-sm focus-visible:outline-hidden focus-visible:ring-3 focus-visible:ring-ring"
        >
          <span
            aria-hidden="true"
            data-step-marker
            class="flex size-8 shrink-0 items-center justify-center rounded-full transition-colors
              {isDone ? 'bg-primary text-primary-foreground' : ''}
              {isCurrent ? 'border-2 border-primary text-foreground' : ''}
              {isFuture ? 'border border-border text-muted-foreground' : ''}"
          >
            {#if isDone}
              <Check class="size-4" />
            {:else}
              {index + 1}
            {/if}
          </span>
          <span
            data-step-label
            class="transition-colors {isCurrent
              ? 'font-medium text-foreground'
              : 'text-muted-foreground group-enabled:group-hover:text-foreground'}"
          >
            {step.label}
          </span>
        </button>

        {#if !isLast}
          <span aria-hidden="true" data-step-connector class="my-1 flex w-8 justify-center">
            <span class="h-4 w-px bg-border"></span>
          </span>
        {/if}
      </li>
    {/each}
  </ol>
</nav>
