<!-- The year in review: availability first, then the story for that year, played full screen. -->
<script lang="ts">
  import {
    WrappedSlideKind,
    WrappedUnavailableReason,
    type WrappedAvailability,
    type WrappedSlide,
    type WrappedStory,
  } from "@nocturne/api-client";
  import { updateStatus } from "#lib/api/generated/coachMarks.generated.remote.js";
  import { getAvailability, getStory } from "#lib/api/generated/wrappeds.generated.remote.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import StoryPlayer from "#lib/components/wrapped/engine/StoryPlayer.svelte";
  import { announcementKey } from "#lib/components/wrapped/entry/announcement.js";
  import { chapterTitle } from "#lib/components/wrapped/engine/chapter-titles.svelte.js";
  import type { FieldDot } from "#lib/components/wrapped/engine/dot-field.svelte.js";
  import {
    storyChapters,
    storyEntries,
    type SlideEntry,
    type StoryEntry,
  } from "#lib/components/wrapped/engine/story.js";
  import ShareDialog from "#lib/components/wrapped/share/ShareDialog.svelte";
  import Slide from "#lib/components/wrapped/slides/Slide.svelte";
  import WrappedNotice from "#lib/components/wrapped/slides/WrappedNotice.svelte";
  import { slideLabel } from "#lib/components/wrapped/slides/names.svelte.js";
  import { dayMonthYearText, parseIsoDate } from "#lib/components/wrapped/slides/story-format.js";

  const availability = getAvailability();

  /** Opening the review is seeing the announcement that it is ready, so it is not made again. */
  $effect(() => {
    // A failed load is the boundary's to show; only a failed write is this one's.
    void Promise.resolve(availability).then(
      (status) => {
        if (!status.available || !status.year) return;
        updateStatus({ key: announcementKey(status.year), request: { status: "completed" } }).catch(
          (err: unknown) =>
            console.error("Failed to keep the year in review announcement as seen:", err)
        );
      },
      () => undefined
    );
  });

  let paused = $state(false);
  /** Whether the story was paused before the share view opened, to leave it that way after. */
  let pausedBeforeShare = false;

  function sharing(open: boolean) {
    if (open) {
      pausedBeforeShare = paused;
      paused = true;
    } else {
      paused = pausedBeforeShare;
    }
  }

  /**
   * Asks again for what failed, then draws the page again. A refresh that fails again leaves its
   * error in the query, where the boundary shows it.
   */
  async function retry(reset: () => void) {
    await availability.refresh().catch(() => undefined);
    const year = availability.current?.year;
    if (year)
      await getStory({ year })
        .refresh()
        .catch(() => undefined);
    reset();
  }

  function entryLabel(entry: StoryEntry<WrappedSlide>, slides: readonly WrappedSlide[]): string {
    const chapter = chapterTitle(entry.chapter, slides);
    return entry.type === "card" ? chapter : slideLabel(entry.slide.kind) || chapter;
  }

  function dotsOf(story: WrappedStory): FieldDot[] {
    return (story.dots ?? []).map((d) => ({
      day: d.day ?? 0,
      minute: d.minute ?? 0,
      mgdl: d.mgdl ?? 0,
    }));
  }

  function windowDates(status: WrappedAvailability) {
    return {
      from: dayMonthYearText(parseIsoDate(status.from)),
      to: dayMonthYearText(parseIsoDate(status.to)),
      opens: dayMonthYearText(parseIsoDate(status.opensOn)),
      closes: dayMonthYearText(parseIsoDate(status.closesOn)),
    };
  }
</script>

<svelte:head>
  <title>Your year in review - Nocturne</title>
</svelte:head>

{#snippet unavailable(reason: WrappedUnavailableReason | undefined, status: WrappedAvailability)}
  {#if reason === WrappedUnavailableReason.NotInWindow}
    {@const dates = windowDates(status)}
    <WrappedNotice title="Your year in review is not open">
      <p>Your {status.year} review opens on {dates.opens} and stays open until {dates.closes}.</p>
      <p>It shows your data from {dates.from} to {dates.to}.</p>
    </WrappedNotice>
  {:else if reason === WrappedUnavailableReason.NotEnoughData}
    <WrappedNotice title="Not enough data for a year in review">
      {#if status.from && status.to}
        {@const dates = windowDates(status)}
        <p>
          A year in review needs at least seven days of glucose readings from {dates.from} to
          {dates.to}.
        </p>
      {:else}
        <p>
          A year in review needs at least seven days of glucose readings from the year it covers.
        </p>
      {/if}
    </WrappedNotice>
  {:else if reason === WrappedUnavailableReason.HistoryLimited}
    <WrappedNotice title="Your access shows only the last 24 hours">
      <p>
        A year in review needs the full year of data. To see it, ask the account owner for full
        history.
      </p>
    </WrappedNotice>
  {:else if reason === WrappedUnavailableReason.PublicShare}
    <WrappedNotice title="Not available on a shared link">
      <p>A year in review is only for the account owner and the people they invite.</p>
    </WrappedNotice>
  {:else if reason === WrappedUnavailableReason.NoGlucoseAccess}
    <WrappedNotice title="You cannot see glucose data">
      <p>
        A year in review is made from glucose readings. To see it, ask the account owner for access
        to glucose data.
      </p>
    </WrappedNotice>
  {:else if reason === WrappedUnavailableReason.NoTimeZone}
    <WrappedNotice title="No time zone is set">
      <p>
        A year in review needs a time zone to find the start and end of each day. Set a time zone in
        the settings.
      </p>
    </WrappedNotice>
  {:else}
    <WrappedNotice title="Your year in review is not available">
      <p>There is no year in review to show now.</p>
    </WrappedNotice>
  {/if}
{/snippet}

{#snippet player(story: WrappedStory)}
  {@const slides = story.slides ?? []}
  {@const chapters = storyChapters(storyEntries(slides))}
  <StoryPlayer
    {slides}
    year={story.year ?? 0}
    dots={dotsOf(story)}
    days={story.days?.length ?? 0}
    rangeLowMgdl={story.rangeLowMgdl ?? 70}
    rangeHighMgdl={story.rangeHighMgdl ?? 180}
    label={(entry) => entryLabel(entry, slides)}
    bind:paused
  >
    {#snippet tools(entry: StoryEntry<WrappedSlide>)}
      {#if entry.type === "slide" && entry.slide.kind !== WrappedSlideKind.Coda}
        <ShareDialog {entry} {story} onopenchange={sharing} />
      {/if}
    {/snippet}
    {#snippet slide(entry: SlideEntry<WrappedSlide>)}
      <Slide {entry} {story} {chapters}>
        {#snippet codaActions()}
          <ShareDialog {entry} {story} variant="pill" onopenchange={sharing} />
          <ShareDialog {entry} {story} variant="year" onopenchange={sharing} />
        {/snippet}
      </Slide>
    {/snippet}
  </StoryPlayer>
{/snippet}

<svelte:boundary>
  {#snippet pending()}
    <WrappedNotice title="Loading your year" busy />
  {/snippet}
  {#snippet failed(error, reset)}
    <WrappedNotice title="Could not load your year in review">
      <p>{remoteErrorMessage(error, "The server did not send your year in review. Try again.")}</p>
      {#snippet action()}
        <Button size="touch" onclick={() => retry(reset)}>Try again</Button>
      {/snippet}
    </WrappedNotice>
  {/snippet}

  {@const status = await availability}
  {#if status.available && status.year}
    {@const story = await getStory({ year: status.year })}
    {#if story.reason || !story.slides?.length}
      {@render unavailable(story.reason, status)}
    {:else}
      {@render player(story)}
    {/if}
  {:else}
    {@render unavailable(status.reason, status)}
  {/if}
</svelte:boundary>
