<script lang="ts">
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import Check from "@lucide/svelte/icons/check";
  import Printer from "@lucide/svelte/icons/printer";
  import { formatList } from "@nocturne/app/utils/formatting";
  import { Button } from "@nocturne/ui/ui/button";
  import { Label } from "@nocturne/ui/ui/label";
  import { Switch } from "@nocturne/ui/ui/switch";
  import { guide } from "./guide.svelte.js";
  import GuideHeading from "./GuideHeading.svelte";
  import { open } from "./open.js";
  import type { Question } from "./plan.js";
  import { product } from "./products.js";
  import { isExtra } from "./progress.js";
  import type { StillOn } from "./still-on.js";
  import SetupPicture from "./SetupPicture.svelte";
  import {
    alarmSources,
    chapterLimits,
    chapterReason,
    chapterResult,
    chapterWait,
    leftOutText,
    stillOnText,
    placeText,
    stepText,
    type StepReader,
  } from "./steps.svelte.js";
  import { misfitText } from "./phone-notes.js";
  import { QUESTION_OF } from "./questions.svelte.js";
  import { chapterTitle, legendText, phoneText } from "./text.svelte.js";

  let named = $state(true);
  let sited = $state(false);
  const asker = $derived(guide.reading.asker);
  const reader = $derived<StepReader>({
    ...guide.stepReader,
    asker: { self: asker.self, name: named ? asker.name : "" },
    site: sited ? guide.site : undefined,
  });
  // Without steps, the last part of a move only repeats what another part waits for.
  const chapters = $derived(
    guide.plan.chapters.filter(
      ({ id, steps, asks, status }) =>
        steps.length > 0 ||
        (id !== "turn-off-nightscout" && (asks.length > 0 || status === "not-yet"))
    )
  );
  const leftAccounts = $derived(
    guide.plan.leftOut.filter(({ what }) => !guide.stillOn.some((each) => each.what === what))
  );
  /** The plan has no part for the insulin of a pump without a name. */
  const openPump = $derived.by(() => {
    const { usesPump, pump } = guide.reading.selections;
    return usesPump === true && !pump && !chapters.some(({ id }) => id === "insulin");
  });
  /** The part that connects the new source of the doses. */
  const placeOf = ({ doses }: StillOn) =>
    chapters.find(({ steps }) => steps.some((step) => step.product === doses));
  /** The part that the insulin has its place before. */
  const pumpBefore = $derived(
    chapters.find(({ id }) => id === "server" || id === "more-data" || id === "followers")
  );
</script>

{#snippet stillOnPart(account: StillOn)}
  {@const text = stillOnText(account, reader, true)}
  <li
    class="break-inside-avoid print:flow-root"
    data-still-on={account.form === "later" ? undefined : ""}
    data-for-later={account.form === "later" ? "" : undefined}
  >
    <h2 class="break-after-avoid text-lg font-semibold print:text-base">{text.title}</h2>
    {#each [`${text.lead}.`, ...text.lines] as line (line)}
      <p class="mt-1 text-sm font-medium print:text-xs">{line}</p>
    {/each}
  </li>
{/snippet}

{#snippet pumpWaits()}
  {#if openPump}
    <li class="print:flow-root">
      <h2 class="break-after-avoid text-lg font-semibold print:text-base">
        {chapterTitle("insulin", guide.moves)}
      </h2>
      <p class="mt-1 text-sm font-medium print:flow-root print:text-xs" data-waits>
        It needs an answer first. {@render answerFirst(["pump"])}
      </p>
    </li>
  {/if}
{/snippet}

{#snippet answerFirst(asks: readonly Question[])}
  Open the guide and answer:
  {formatList(asks.map((ask) => `“${guide.question(QUESTION_OF[ask]).title}”`))}
{/snippet}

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
    {#if !asker.self && asker.name}
      <span class="flex items-center gap-2">
        <Switch id="print-name" bind:checked={named} />
        <Label for="print-name">Show the name</Label>
      </span>
    {/if}
    {#if guide.site}
      <span class="flex items-center gap-2">
        <Switch id="print-site" bind:checked={sited} />
        <Label for="print-site">Show the address of the site</Label>
      </span>
    {/if}
  </div>

  <GuideHeading>
    {#if !asker.self && reader.asker.name}
      Nocturne setup for {reader.asker.name}
    {:else}
      Nocturne setup
    {/if}
  </GuideHeading>
  {#if reader.site}<p class="mt-2 wrap-anywhere">{reader.site}</p>{/if}
  <p class="mt-2 text-sm text-muted-foreground">
    Keep the alarms of {alarmSources(reader)} on. Do not write passwords on this page.
  </p>

  {#if guide.misfits.length > 0}
    <p class="mt-4" data-misfit>
      {misfitText(guide.misfits, asker.helps)}
      {#if guide.blockers.some(({ question }) => question !== "displays")}
        This page does not have all the steps yet. Open the guide, select again, and then print this
        page.
      {:else if guide.blockers.length === 0}
        The steps on this page do not use it, and they are complete without it.
      {:else}
        {guide.misfits.length > 1
          ? "The steps on this page do not use them."
          : "The steps on this page do not use it."}
        Before you start, open the guide and select again.
      {/if}
    </p>
  {/if}
  {#if guide.unreadable || guide.asksForApp}
    <p class="mt-4" data-unreadable>{guide.unreadable ?? phoneText()}</p>
  {/if}

  <!-- On paper, the steps go beside the picture and then below it. With columns, a browser can leave
    the first sheet almost empty. -->
  <div class="mt-6 print:mt-4 print:flow-root">
    <section
      class="mb-8 break-inside-avoid print:float-left print:mb-4 print:mr-[3%] print:w-[47%]"
      aria-labelledby="print-picture"
    >
      <h2 id="print-picture" class="mb-2 text-lg font-semibold print:text-base">
        The picture of the setup
      </h2>
      <SetupPicture status asker={reader.asker} />
      <p class="mt-2 text-xs text-muted-foreground">{legendText()}</p>
    </section>
    <ol class="list-none space-y-6 p-0 print:space-y-2">
      <!-- First, because an account that is on already must be off before another one is on. -->
      {#each guide.cards.now as account (account.what)}
        {@render stillOnPart(account)}
      {/each}
      {#each leftAccounts as account (account.what)}
        <li class="break-inside-avoid print:flow-root" data-left-off>
          <h2 class="break-after-avoid text-lg font-semibold print:text-base">
            {#if account.later}
              Connect later: {product(account.what).name}
            {:else if account.lacksGlucose}
              Only for the glucose: {product(account.what).name}
            {:else}
              Already covered: {product(account.what).name}
            {/if}
          </h2>
          {#each leftOutText(account) as line (line)}
            <p class="mt-1 text-sm font-medium print:text-xs">{line}</p>
          {/each}
        </li>
      {/each}
      {#each chapters as chapter (chapter.id)}
        {#if chapter === pumpBefore}{@render pumpWaits()}{/if}
        {#each
          guide.cards.soon.filter((card) => placeOf(card) === chapter) as account (account.what)
        }
          {@render stillOnPart(account)}
        {/each}
        {@const reason = chapterReason(chapter, reader)}
        <!-- A part stays together beside the picture. -->
        <li class="print:flow-root">
          <h2 class="break-after-avoid text-lg font-semibold print:text-base">
            {chapterTitle(chapter.id, guide.moves)}
            {#if isExtra(chapter, guide.done)}
              <span class="font-normal text-muted-foreground">(optional)</span>
            {/if}
          </h2>
          {#if guide.aside.includes(chapter.id) && !guide.finished(chapter)}
            <p class="break-after-avoid mt-1 text-sm print:flow-root print:text-xs">
              You left this part for later.
            </p>
          {/if}
          {#if chapter.asks.length > 0 || chapter.status === "not-yet" || chapter.notYet.length > 0}
            <p
              class="break-after-avoid mt-1 text-sm font-medium print:flow-root print:text-xs"
              data-waits
            >
              {chapterWait(chapter, guide.hasNightscout)}
              {#if chapter.asks.length > 0}{@render answerFirst(chapter.asks)}{/if}
            </p>
          {/if}
          {#if reason}
            <p class="break-after-avoid mt-1 text-sm print:flow-root print:text-xs">{reason}</p>
          {/if}
          {#each chapterLimits(chapter) as limit (limit)}
            <p class="break-after-avoid mt-1 text-sm font-medium print:flow-root print:text-xs">
              {limit}
            </p>
          {/each}
          <ol class="mt-2 list-none space-y-2 p-0 print:mt-1 print:space-y-0.5">
            {#each chapter.steps as step (step.id)}
              {@const done = guide.isDone(step)}
              {@const text = stepText(step, chapter.id, reader)}
              <li class="flex break-inside-avoid gap-3">
                <span
                  class="mt-1 flex size-4 shrink-0 items-center justify-center rounded-sm border border-foreground/60 text-xs"
                  role="img"
                  aria-label={done ? "Done" : "Not done"}
                >
                  <!-- A browser leaves out backgrounds when it prints, so the mark is a line. -->
                  {#if done}<Check class="size-3.5" strokeWidth={4} aria-hidden="true" />{/if}
                </span>
                <span class="min-w-0">
                  <span class="block print:text-sm">{text.title}</span>
                  <span class="block text-sm text-muted-foreground print:text-xs">
                    {text.device === "here"
                      ? "On a phone or a computer"
                      : placeText(step, chapter.id, reader)}. You see:
                    {text.install?.domain === "asks" ? "A domain name for your site." : text.sees}
                  </span>
                  {#each text.onPaper as line (line)}
                    <span class="block wrap-break-word text-sm font-medium print:text-xs">
                      {line}
                    </span>
                  {/each}
                  {#if text.access}
                    <span class="block text-sm print:text-xs">
                      Permissions of the token:
                      {formatList(
                        text.access.rows.map(({ permission, level }) => `${permission} (${level})`)
                      )}. No other permission.
                    </span>
                  {/if}
                  {#if text.asked}
                    <span class="mt-1 block text-sm print:text-xs">
                      {#each text.asked as { asks, answer, permanent } (asks)}
                        <span class="block">
                          <span class="text-muted-foreground">{asks}</span>
                          {answer}
                          {#if permanent}<strong>{permanent}</strong>{/if}
                        </span>
                      {/each}
                    </span>
                  {/if}
                </span>
              </li>
            {/each}
          </ol>
          {#if chapter.id === "first-reading" && chapter.steps.length > 0}
            <p class="mt-2 text-sm font-medium print:text-xs">
              {chapterResult(chapter, reader)}
              {#if !reader.lacksReadings}You can stop here, or do the rest on another day.{/if}
            </p>
          {/if}
        </li>
        {#if chapter.id === "first-reading"}
          {#each guide.stillOn.filter(({ form }) => form === "later") as account (account.what)}
            {@render stillOnPart(account)}
          {/each}
        {/if}
      {/each}
      {#if pumpBefore === undefined}{@render pumpWaits()}{/if}
    </ol>
  </div>
</div>
