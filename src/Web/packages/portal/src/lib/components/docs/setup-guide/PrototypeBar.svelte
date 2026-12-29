<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import { docsSite } from "#lib/components/docs/site/site.svelte.js";
  import { guide } from "./guide.svelte.js";
  import { PRESETS, type Preset } from "./presets.js";
  import { open } from "./screens.js";
  import type { Step } from "./types.js";

  // PROTOTYPE ONLY: it jumps to a route or a screen, and goes away with the prototype.
  let route = $state.raw<Preset>(PRESETS[0]);

  type Jump =
    | "questions"
    | "plan"
    | "map"
    | "step"
    | "setup"
    | "stuck"
    | "glucose"
    | "alerts"
    | "end"
    | "back"
    | "print";
  const JUMPS: { id: Jump; label: string }[] = [
    { id: "questions", label: "First question" },
    { id: "plan", label: "Last question" },
    { id: "map", label: "Map" },
    { id: "step", label: "Step" },
    { id: "setup", label: "Setup in Nocturne" },
    { id: "stuck", label: "Stuck help" },
    { id: "glucose", label: "First glucose" },
    { id: "alerts", label: "Alerts" },
    { id: "end", label: "Last step" },
    { id: "back", label: "Welcome back" },
    { id: "print", label: "Print view" },
  ];

  function jump(id: Jump) {
    guide.load({ ...route.saved, mapped: id !== "questions" && id !== "plan" });
    // A hosted site has an address only after its setup.
    if (id === "setup" || id === "stuck") docsSite.clear();
    else docsSite.set("nocturne.example.com");
    const { chapters } = guide.plan;
    const all = chapters.flatMap((chapter) => (chapter.optional ? [] : chapter.steps));
    const at = (found: (step: Step) => boolean) => Math.max(0, all.findIndex(found));
    const last = guide.questions[guide.questions.length - 1];
    const targets: Partial<Record<Jump, number>> = {
      step: 0,
      setup: at((step) => step.asked !== undefined),
      stuck: at((step) => step.asked !== undefined),
      glucose: at((step) => step.id.startsWith("glucose-look")),
      alerts: at((step) => step.id === "alerts"),
      end: all.length - 1,
    };
    const target = targets[id];
    if (target !== undefined) guide.done = all.slice(0, target).map((step) => step.id);
    if (id === "back") guide.done = chapters[0].steps.map((step) => step.id);
    guide.save();
    if (target !== undefined) open({ kind: "step", id: all[target].id, stuck: id === "stuck" });
    else if (id === "questions") open({ kind: "question", id: "who" });
    else if (id === "plan") open({ kind: "question", id: last });
    else if (id === "map" || id === "print") open({ kind: id });
    else open({ kind: "front" });
  }

  function restart() {
    guide.clear();
    open({ kind: "front" });
  }
</script>

<details class="border-b border-dashed border-border text-sm text-muted-foreground print:hidden">
  <summary class="container mx-auto cursor-pointer px-4 py-2">
    Prototype with sample content
  </summary>
  <div class="container mx-auto space-y-3 px-4 pb-4">
    <div class="flex flex-wrap items-center gap-2" role="group" aria-label="Route">
      {#each PRESETS as preset (preset.id)}
        <Button
          size="xs"
          variant={preset.id === route.id ? "secondary" : "outline"}
          aria-pressed={preset.id === route.id}
          onclick={() => (route = preset)}
        >
          {preset.label}
        </Button>
      {/each}
    </div>
    <div class="flex flex-wrap items-center gap-2" role="group" aria-label="Screen">
      {#each JUMPS as { id, label } (id)}
        <Button size="xs" variant="outline" onclick={() => jump(id)}>{label}</Button>
      {/each}
      <Button size="xs" variant="outline" onclick={restart}>Empty front page</Button>
    </div>
  </div>
</details>
