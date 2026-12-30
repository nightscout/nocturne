<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import { Item } from "@nocturne/ui/ui/item";
  import { formatList } from "@nocturne/app/utils/formatting";
  import { guide } from "./guide.svelte.js";
  import GuideHeading from "./GuideHeading.svelte";
  import { open } from "./open.js";
  import { voice } from "./questions.svelte.js";
  import SetupPicture from "./SetupPicture.svelte";
  import { chapterTitle } from "./text.svelte.js";

  const asker = $derived(guide.reading.asker);
  const openQuestions = $derived(guide.questions.filter((id) => !guide.answered(id)));
</script>

<div class="grid grid-cols-1 gap-12 py-4 lg:grid-cols-[minmax(0,1fr)_20rem] lg:gap-20 lg:py-10">
  <div class="min-w-0">
    <GuideHeading>
      {voice(asker, "Your plan", `The plan for ${asker.name}`, "Their plan")}
    </GuideHeading>

    <ol class="mt-6 list-decimal space-y-2 pl-6">
      {#each guide.plan.chapters as chapter (chapter.id)}
        <li>{chapterTitle(chapter.id)}</li>
      {/each}
    </ol>

    <details class="mt-8 lg:hidden">
      <summary class="w-fit cursor-pointer rounded-sm py-2 font-medium">
        <h2 class="inline">See the picture of the setup</h2>
      </summary>
      <div class="mt-4"><SetupPicture /></div>
    </details>

    {#if openQuestions.length > 0}
      <section class="mt-10" aria-labelledby="map-open">
        <h2 id="map-open" class="text-lg font-semibold">Questions you left open</h2>
        <p class="mt-1 text-sm text-muted-foreground">An answer makes the plan more exact.</p>
        <ul class="mt-2 list-none p-0">
          {#each openQuestions as id (id)}
            <li>
              <Button
                variant="link-underlined"
                size="inline"
                class="min-h-11"
                onclick={() => open({ kind: "question", id })}
              >
                {guide.question(id).title}
              </Button>
            </li>
          {/each}
        </ul>
      </section>
    {/if}

    <details class="mt-10">
      <summary class="w-fit cursor-pointer rounded-sm py-2 font-medium">
        <h2 class="inline">Change an answer</h2>
      </summary>
      <ul class="mt-3 list-none border-t border-border p-0">
        {#each guide.questions as id (id)}
          <li class="border-b border-border">
            <Item variant="row" size="lg" onclick={() => open({ kind: "question", id })}>
              <span class="min-w-0 flex-1">
                <span class="block text-sm text-muted-foreground">{guide.question(id).title}</span>
                <span class="block">
                  {formatList(guide.selected(id).map(({ title }) => title)) || "No answer"}
                </span>
              </span>
              <span class="text-sm underline underline-offset-4">Change</span>
            </Item>
          </li>
        {/each}
      </ul>
    </details>
  </div>

  <aside class="hidden lg:block" aria-label="Your setup">
    <div class="sticky top-28"><SetupPicture /></div>
  </aside>
</div>
