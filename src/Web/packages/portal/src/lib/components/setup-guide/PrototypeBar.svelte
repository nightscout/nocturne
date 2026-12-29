<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import { docsSite } from "#lib/components/docs/site/site.svelte.js";
  import { guide } from "./guide.svelte.js";
  import { PRESETS, type Preset } from "./presets.js";
  import { open, type Screen } from "./screens.js";
  import type { Chapter } from "./types.js";

  // PROTOTYPE ONLY: it jumps to a route or a screen, and goes away with the prototype.
  let route = $state.raw<Preset>(PRESETS[0]);

  type Jump = "questions" | "plan" | "map" | "step" | "stuck" | "glucose" | "back" | "print";
  const JUMPS: { id: Jump; label: string }[] = [
    { id: "questions", label: "First question" },
    { id: "plan", label: "Last question" },
    { id: "map", label: "Map" },
    { id: "step", label: "Step" },
    { id: "stuck", label: "Stuck help" },
    { id: "glucose", label: "First glucose" },
    { id: "back", label: "Welcome back" },
    { id: "print", label: "Print view" },
  ];

  const stepIds = (chapters: Chapter[]) =>
    chapters.flatMap((chapter) => chapter.steps.map((step) => step.id));

  function jump(id: Jump) {
    guide.load({ ...route.saved, mapped: id !== "questions" && id !== "plan" });
    docsSite.set("nocturne.example.com");
    const { chapters } = guide.plan;
    const glucose = chapters.findIndex((chapter) => chapter.glucose);
    const last = guide.questions[guide.questions.length - 1];
    const screens: Record<Jump, Screen> = {
      questions: { kind: "question", id: "who" },
      plan: { kind: "question", id: last },
      map: { kind: "map" },
      step: { kind: "step", id: chapters[glucose].steps[0].id, stuck: false },
      stuck: { kind: "step", id: chapters[glucose].steps[0].id, stuck: true },
      glucose: { kind: "step", id: chapters[glucose].steps.at(-1)?.id ?? "", stuck: false },
      back: { kind: "front" },
      print: { kind: "print" },
    };
    if (id === "step" || id === "stuck") guide.done = stepIds(chapters.slice(0, glucose));
    if (id === "glucose") guide.done = stepIds(chapters.slice(0, glucose + 1)).slice(0, -1);
    if (id === "back") guide.done = stepIds(chapters.slice(0, 1));
    guide.save();
    open(screens[id]);
  }

  function restart() {
    guide.clear();
    open({ kind: "front" });
  }
</script>

<details class="border-b border-dashed border-border text-sm text-muted-foreground print:hidden">
  <summary class="container mx-auto cursor-pointer px-4 py-2">
    Prototype with sample content. Jump to a route or a screen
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
