<!--
  Share for one story entry. The image actions share, copy or save the entry's card as a 9:16 story
  or a 4:5 post and never make a link. A public link is made only after the person agrees to what it
  shows: the dialog then uploads the 4:5 card and the 1200 x 630 preview, drawn from what the link
  would publish (getSnapshot) rather than from the story on screen, and offers the link to copy, to
  the device's share sheet and to other sites. Renders nothing for an entry with no card.
-->
<script lang="ts">
  import {
    WrappedLinkKind,
    WrappedLinkProblem,
    WrappedSlideKind,
    type WrappedLinkDto,
    type WrappedSlide,
    type WrappedStory,
  } from "@nocturne/api-client";
  import ClipboardCopy from "@lucide/svelte/icons/clipboard-copy";
  import Copy from "@lucide/svelte/icons/copy";
  import Download from "@lucide/svelte/icons/download";
  import Ellipsis from "@lucide/svelte/icons/ellipsis";
  import Link from "@lucide/svelte/icons/link";
  import LoaderCircle from "@lucide/svelte/icons/loader-circle";
  import Share2 from "@lucide/svelte/icons/share-2";
  import { onDestroy, tick } from "svelte";
  import { toast } from "svelte-sonner";
  import { page } from "$app/state";
  import { isHandedOffSession } from "#lib/components/auth/handed-off-session.js";
  import { getLinks, getSnapshot } from "#lib/api/generated/wrappedLinks.generated.remote.js";
  import { createWrappedLink } from "#lib/api/wrapped-links.remote.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";
  import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import * as DropdownMenu from "#lib/components/ui/dropdown-menu/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as ToggleGroup from "#lib/components/ui/toggle-group/index.js";
  import {
    describeSubmitError,
    errorStatus,
    type ProblemCodeMessages,
  } from "#lib/forms/submit-error.js";
  import { createCopyFeedback } from "#lib/hooks/copy-feedback.svelte.js";
  import { KEY_CLOSE, STORY_KEYS } from "../engine/keys.js";
  import type { SlideEntry } from "../engine/story.js";
  import { dayMonthYearText, parseIsoDate } from "../slides/story-format.js";
  import { FEED, PREVIEW, STORY, type CardSize } from "./card-layout.js";
  import { cardText, cardTitle, shareText } from "./card-text.svelte.js";
  import {
    mastodonHost,
    mastodonIntent,
    platformIntents,
    saveMastodonHost,
    savedMastodonHost,
  } from "./intents.js";
  import {
    linkEndDay,
    linkImageUrl,
    liveLinkFor,
    publishedCard,
    type LinkTarget,
  } from "./links.js";
  import { isShareCancel, renderShareCard, type ShareCard } from "./share-card.js";

  interface Props {
    entry: SlideEntry<WrappedSlide>;
    story: WrappedStory;
    /**
     * `tool` sits in the story's top bar and `pill` under the coda's card; both link the entry's
     * card. `year`, the coda's second pill, links the whole story, and shows only to those who may
     * make a public link.
     */
    variant?: "tool" | "pill" | "year";
    /** Called as the share view opens and closes, so the story can hold still while it is open. */
    onopenchange?: (open: boolean) => void;
  }

  let { entry, story, variant = "tool", onopenchange }: Props = $props();
  const uid = $props.id();
  /** This dialog's own instance: the coda shows two dialogs, and an instance takes one form. */
  const linkForm = createWrappedLink.for(uid);

  /** The formats the switch offers. The preview is drawn only to upload. */
  const FORMATS = { story: STORY, feed: FEED } as const;
  type FormatId = keyof typeof FORMATS;

  let open = $state(false);
  let format = $state<FormatId>("story");
  /** The drawn cards by size, with an object URL for those the view shows. */
  let drawn = $state<Partial<Record<CardSize["id"], ShareCard & { url: string }>>>({});
  let trigger = $state<HTMLElement | null>(null);
  /** `share` is the image and link actions, `consent` the step before a link is made. */
  let step = $state<"share" | "consent" | "making">("share");
  /** While a link is made: its images being drawn, then sent. */
  let making = $state<"drawing" | "sending">("drawing");
  /** The links this view made, which the list may not hold yet. */
  let made = $state<WrappedLinkDto[]>([]);
  let linkError = $state<string | null>(null);
  let askingMastodon = $state(false);
  let mastodonInput = $state("");
  let mastodonError = $state<string | null>(null);
  let mastodon = $state<string | null>(null);
  let mastodonField = $state<HTMLInputElement | null>(null);

  let content = $state<HTMLElement | null>(null);
  let linkHeading = $state<HTMLElement | null>(null);
  let makeButton = $state<HTMLElement | null>(null);
  let consentTitle = $state<HTMLElement | null>(null);
  let uploadForm = $state<HTMLFormElement | null>(null);
  let cardInput = $state<HTMLInputElement | null>(null);
  let previewInput = $state<HTMLInputElement | null>(null);

  /**
   * The story's dark root, where the view opens so it takes the story's theme and ink. Outside a
   * story the view opens in the page's body.
   */
  const theme = $derived(trigger?.closest<HTMLElement>(".dark") ?? undefined);

  const coda = $derived(entry.slide.kind === WrappedSlideKind.Coda);
  /** Every coda has a card; a slide has one when it has words for it. */
  const hasCard = $derived(coda || cardText(entry.slide, story) !== null);
  const year = $derived(story.year ?? 0);
  const words = $derived(shareText(year));
  const shown = $derived(drawn[FORMATS[format].id]);
  const canShareFile = $derived(
    !!shown &&
      typeof navigator.canShare === "function" &&
      navigator.canShare({ files: [shown.file] })
  );
  const canCopyImage = $derived(
    typeof ClipboardItem !== "undefined" &&
      typeof navigator.clipboard?.write === "function" &&
      (typeof ClipboardItem.supports !== "function" || ClipboardItem.supports("image/png"))
  );
  const canShareLink = $derived(typeof navigator.share === "function");

  const target = $derived<LinkTarget>(
    variant === "year"
      ? { year, kind: WrappedLinkKind.Story }
      : { year, kind: WrappedLinkKind.Card, slideKind: entry.slide.kind }
  );
  const granted = $derived<string[]>(page.data.effectivePermissions ?? []);
  /** Holds the permission that makes public links; the demo's visitor holds it too, and is refused. */
  const managesSharing = $derived(satisfiesScope(granted, "sharing.manage"));
  const demo = $derived(page.data.refusedAsDemoSubject === true);
  const canMakeLink = $derived(managesSharing && !demo);
  const handedOff = $derived(isHandedOffSession());
  /**
   * The coda's `year` pill shows only when the list allows a link, so it reads the list before it
   * opens.
   */
  const linksQuery = $derived(
    canMakeLink && !handedOff && (open || variant === "year") ? getLinks() : null
  );
  const listed = $derived(linksQuery?.current !== undefined || !!linksQuery?.error);
  /** The problem code a create would get for who the caller is, before any upload. */
  const refusal = $derived(linksQuery?.current?.createRefusal ?? null);
  /**
   * The story's top bar keeps one view as its slides change, so a link it made is found by what it
   * links.
   */
  const link = $derived(
    liveLinkFor(made, target) ?? liveLinkFor(linksQuery?.current?.links, target)
  );
  const offerYear = $derived(canMakeLink && (handedOff || (listed && (!refusal || !!link?.url))));
  /** What the link would publish, asked once the view could offer to make it. */
  const snapshotQuery = $derived(
    open && canMakeLink && !handedOff && listed && !refusal && !link?.url
      ? getSnapshot({ year, kind: target.kind, slideKind: target.slideKind })
      : null
  );
  const snapshot = $derived(snapshotQuery?.current);
  const snapshotFailed = $derived(snapshot === undefined && !!snapshotQuery?.error);
  /** Why the link cannot be made from what it would publish: the slide is not in it, say. */
  const publishRefusal = $derived(
    snapshot?.refusal ??
      (snapshot && !publishedCard(snapshot, target) ? WrappedLinkProblem.SlideNotInStory : null)
  );
  const endDay = $derived(dayMonthYearText(parseIsoDate(linkEndDay(year))));
  /** What the view's one status line says: the link's progress, else the image's. */
  const status = $derived(
    step === "making"
      ? making === "drawing"
        ? "Making the link: drawing its images"
        : "Making the link: sending its images"
      : step === "consent"
        ? ""
        : liveLinkFor(made, target)
          ? "The link is ready"
          : shown
            ? "The image is ready"
            : "Making the image"
  );
  const intents = $derived(link?.url ? platformIntents(link.url, words) : []);
  const mastodonLink = $derived(
    link?.url && mastodon ? mastodonIntent(mastodon, link.url, words) : null
  );

  const linkProblems: ProblemCodeMessages = {
    [WrappedLinkProblem.TooManyLinks]:
      "Your site has 100 links that work. Delete a link in the settings, then try again.",
    [WrappedLinkProblem.SlideNotInStory]: "This slide cannot have a public link.",
    [WrappedLinkProblem.InvalidImage]: "The server did not accept the images.",
    [WrappedLinkProblem.SnapshotTooLarge]: "Your year in review is too large for a public link.",
    [WrappedLinkProblem.NotInWindow]: "Your year in review is not open now.",
    [WrappedLinkProblem.NotEnoughData]: "There is not enough data for a year in review.",
    [WrappedLinkProblem.HistoryLimited]:
      "Your access shows only the last 24 hours, so you cannot make a public link.",
    [WrappedLinkProblem.PublicShare]: "You cannot make a public link from a shared link.",
    [WrappedLinkProblem.NoGlucoseAccess]:
      "You cannot see glucose data, so you cannot make a public link.",
    [WrappedLinkProblem.NoTimeZone]: "Set a time zone in the settings, then try again.",
    [WrappedLinkProblem.AccessEnds]:
      "Your access to this site ends on a date, so you cannot make a public link.",
    [WrappedLinkProblem.AccessFromTeam]:
      "You have access to this site only through a team, so you cannot make a public link.",
    [WrappedLinkProblem.DemoMember]: "The demo cannot make public links.",
    [WrappedLinkProblem.MissingScope]: "You cannot see reports, so you cannot make a public link.",
  } satisfies Record<WrappedLinkProblem, string> & ProblemCodeMessages;

  /**
   * A 413 comes from the web server, as plain text, before the remote function reads the images, or
   * from the API over its own limit. Both mean the same thing to the person.
   */
  const IMAGES_TOO_LARGE = "The images are too large for a public link.";

  /** Why the caller cannot make a link, said before they try. */
  function refusalText(code: string): string {
    return linkProblems[code] ?? "You cannot make a public link.";
  }

  /** The step last shown, so focus moves only when the step changes. */
  let shownStep: typeof step = "share";
  /** A changed step unmounts the focused button: focus goes to the new step's heading or its action. */
  $effect(() => {
    const now = step;
    if (!open) {
      shownStep = "share";
      return;
    }
    if (now === shownStep) return;
    const from = shownStep;
    shownStep = now;
    if (now !== "share") consentTitle?.focus();
    else if (from === "making") linkHeading?.focus();
    else makeButton?.focus();
  });

  const copied = createCopyFeedback();

  /** Counts the drawings started, so one that ends after its view closed is dropped. */
  let drawing = 0;

  function revokeAll() {
    for (const card of Object.values(drawn)) if (card) URL.revokeObjectURL(card.url);
    drawn = {};
  }

  function setOpen(next: boolean) {
    if (open === next) return;
    open = next;
    if (!next) {
      drawing++;
      revokeAll();
      step = "share";
      linkError = null;
      askingMastodon = false;
      mastodonError = null;
    }
    onopenchange?.(next);
  }

  onDestroy(() => {
    drawing++;
    for (const card of Object.values(drawn)) if (card) URL.revokeObjectURL(card.url);
  });

  /** The card at `size`, drawn once per view. */
  async function cardAt(size: CardSize): Promise<ShareCard & { url: string }> {
    const ready = drawn[size.id];
    if (ready) return ready;
    if (!trigger) throw new Error("The share button is not on the page.");
    const mine = drawing;
    const card = await renderShareCard(entry, story, trigger, size);
    if (mine !== drawing) throw new DOMException("The view closed.", "AbortError");
    const kept = { ...card, url: URL.createObjectURL(card.file) };
    drawn = { ...drawn, [size.id]: kept };
    return kept;
  }

  async function show(next: FormatId) {
    format = next;
    try {
      await cardAt(FORMATS[next]);
    } catch (err) {
      if (isShareCancel(err)) return;
      console.error("Failed to draw the share card:", err);
      toast.error("Could not make the image. Try again.");
      setOpen(false);
    }
  }

  function start() {
    if (!trigger) return;
    mastodon = savedMastodonHost(() => globalThis.localStorage);
    setOpen(true);
    void show(format);
  }

  async function shareImage() {
    if (!shown) return;
    try {
      await navigator.share({ files: [shown.file], title: cardTitle(year), text: words });
      toast.success("Image shared.");
    } catch (err) {
      if (isShareCancel(err)) return;
      console.error("Failed to share the card:", err);
      toast.error("Could not share the image. Save it, then share it from your files.");
    }
  }

  async function copyImage() {
    if (!shown) return;
    try {
      await navigator.clipboard.write([
        new ClipboardItem({ "image/png": Promise.resolve(shown.file) }),
      ]);
      toast.success("Image copied.");
    } catch (err) {
      if (!(err instanceof DOMException || err instanceof TypeError)) throw err;
      console.error("Failed to copy the card:", err);
      toast.error("Could not copy the image. Save it instead.");
    }
  }

  async function shareLink() {
    if (!link?.url) return;
    try {
      await navigator.share({ url: link.url, text: words });
    } catch (err) {
      if (isShareCancel(err)) return;
      console.error("Failed to share the link:", err);
      toast.error("Could not share the link. Copy it instead.");
    }
  }

  function putFile(input: HTMLInputElement, file: File) {
    const files = new DataTransfer();
    files.items.add(file);
    input.files = files.files;
  }

  /** The link's image at `size`, drawn from what the link would publish. */
  async function publishedAt(size: CardSize): Promise<ShareCard> {
    const published = publishedCard(snapshot, target);
    if (!trigger || !published) throw new Error("There is nothing to publish.");
    const mine = drawing;
    const card = await renderShareCard(entry, story, trigger, size, undefined, published);
    if (mine !== drawing) throw new DOMException("The view closed.", "AbortError");
    return card;
  }

  /** Draws the 4:5 card and the preview from the snapshot, then submits them to make the link. */
  async function makeLink() {
    if (!uploadForm || !cardInput || !previewInput) return;
    step = "making";
    making = "drawing";
    linkError = null;
    try {
      const [card, preview] = await Promise.all([publishedAt(FEED), publishedAt(PREVIEW)]);
      putFile(cardInput, card.file);
      putFile(previewInput, preview.file);
      making = "sending";
      uploadForm.requestSubmit();
    } catch (err) {
      if (isShareCancel(err)) return;
      console.error("Failed to draw the link's images:", err);
      linkError = "Could not make the images. Try again.";
      step = "consent";
    }
  }

  function askMastodon(event: SubmitEvent) {
    event.preventDefault();
    const url = link?.url;
    if (!url) return;
    const host = mastodonHost(mastodonInput);
    if (!host) {
      mastodonError = "Enter only the name of the server, for example mastodon.social.";
      return;
    }
    mastodon = saveMastodonHost(() => globalThis.localStorage, host);
    askingMastodon = false;
    mastodonError = null;
    const intent = mastodonIntent(host, url, words);
    if (intent) post(intent.href);
  }

  function post(href: string) {
    window.open(href, "_blank", "noopener,noreferrer");
  }

  /** Set by the menu choice that opens the server's field, which then takes the focus from the menu. */
  let focusMastodon = false;

  function askForServer() {
    mastodonInput = mastodon ?? "";
    askingMastodon = true;
    focusMastodon = true;
  }

  function afterMenu(event: Event) {
    if (!focusMastodon) return;
    focusMastodon = false;
    event.preventDefault();
    void tick().then(() => mastodonField?.focus());
  }

  /**
   * The story's keys would move it on behind the open view; Escape closes the view, not the story.
   * A key aimed inside the view reaches its target first, so the arrows move between the format's
   * options, and stops at the view's root (`holdInside`).
   */
  function holdKeys(event: KeyboardEvent) {
    if (!open) return;
    // The More menu opens outside the view and handles its own keys (Escape closes only the menu);
    // it holds the rest back at its root, as the view does.
    if (event.target instanceof Element && event.target.closest('[role="menu"]')) return;
    if (event.key === KEY_CLOSE) {
      event.preventDefault();
      event.stopPropagation();
      setOpen(false);
    } else if (
      STORY_KEYS.has(event.key) &&
      !(event.target instanceof Node && content?.contains(event.target))
    ) {
      event.stopPropagation();
    }
  }

  function holdInside(event: KeyboardEvent) {
    if (STORY_KEYS.has(event.key)) event.stopPropagation();
  }
</script>

<svelte:window onkeydowncapture={holdKeys} />

{#if variant === "year"}
  {#if hasCard && offerYear}
    <!-- Opaque, so its words hold their contrast on the light end of the sunrise behind it. -->
    <Button size="touch" variant="secondary" bind:ref={trigger} onclick={start}>
      <Link size={18} aria-hidden="true" />
      Share your whole year
    </Button>
  {/if}
{:else if hasCard && variant === "pill"}
  <Button size="touch" bind:ref={trigger} onclick={start}>
    <Share2 size={18} aria-hidden="true" />
    Share your card
  </Button>
{:else if hasCard}
  <Button
    variant="overlay"
    size="icon-touch"
    bind:ref={trigger}
    onclick={start}
    aria-label="Share this slide"
  >
    <Share2 size={18} aria-hidden="true" />
  </Button>
{/if}

<Dialog.Root {open} onOpenChange={setOpen}>
  <Dialog.Content
    bind:ref={content}
    class="max-h-[calc(100dvh-2rem)] grid-cols-[minmax(0,1fr)] overflow-y-auto sm:max-w-md"
    portalProps={{ to: theme }}
    onkeydown={holdInside}
  >
    {#if step === "share"}
      <Dialog.Header>
        <Dialog.Title>
          {#if variant === "year"}
            Share your year in review
          {:else if coda}
            Share your card
          {:else}
            Share this slide
          {/if}
        </Dialog.Title>
        <Dialog.Description>
          {#if coda}
            The image shows only what this card shows.
          {:else}
            The image shows only what this slide shows.
          {/if}
        </Dialog.Description>
      </Dialog.Header>

      <ToggleGroup.Root
        type="single"
        variant="segmented"
        size="sm"
        value={format}
        onValueChange={(next: string) => {
          if (next === "story" || next === "feed") void show(next);
        }}
        aria-label="Image format"
        class="mx-auto"
      >
        <ToggleGroup.Item value="story">Story (9:16)</ToggleGroup.Item>
        <ToggleGroup.Item value="feed">Post (4:5)</ToggleGroup.Item>
      </ToggleGroup.Root>

      <div
        class={[
          "mx-auto grid h-[min(50dvh,24rem)] max-w-full place-items-center overflow-hidden rounded-md bg-muted",
          format === "story" ? "aspect-[9/16]" : "aspect-[4/5]",
        ]}
      >
        {#if shown}
          <img src={shown.url} alt={shown.text} class="size-full object-contain" />
        {:else}
          <LoaderCircle class="size-6 animate-spin text-muted-foreground" aria-hidden="true" />
        {/if}
      </div>

      <div class="flex flex-wrap justify-center gap-2" role="group" aria-label="Image">
        {#if shown}
          {#if canShareFile}
            <Button onclick={shareImage}>
              <Share2 aria-hidden="true" />
              Share
            </Button>
          {/if}
          {#if canCopyImage}
            <Button variant="outline" onclick={copyImage}>
              <ClipboardCopy aria-hidden="true" />
              Copy image
            </Button>
          {/if}
          <Button
            variant={canShareFile ? "outline" : "default"}
            href={shown.url}
            download={shown.file.name}
          >
            <Download aria-hidden="true" />
            Save image
          </Button>
        {/if}
      </div>

      {#if managesSharing}
        <section class="space-y-3 border-t pt-4" aria-labelledby="{uid}-link-heading">
          <h3
            id="{uid}-link-heading"
            class="text-sm font-semibold"
            tabindex="-1"
            bind:this={linkHeading}
          >
            Public link
          </h3>
          {#if demo}
            <p class="text-sm text-muted-foreground">
              {refusalText(WrappedLinkProblem.DemoMember)}
            </p>
          {:else if handedOff}
            <SignInGate
              reason="Sign in again to make a public link."
              onrequest={() => setOpen(false)}
            />
          {:else if link?.url}
            <img
              src={linkImageUrl(link.url, "preview")}
              alt="The preview that other sites show for the link"
              class="aspect-[1200/630] w-full rounded-md bg-muted object-cover"
            />
            <p class="truncate text-sm text-muted-foreground">{link.url}</p>
            <div class="flex flex-wrap gap-2">
              <Button size="sm" onclick={() => link?.url && copied.copy(link.url)}>
                <Copy aria-hidden="true" />
                {copied.isCopied() ? "Link copied" : "Copy link"}
              </Button>
              {#if canShareLink}
                <Button size="sm" variant="outline" onclick={shareLink}>
                  <Share2 aria-hidden="true" />
                  Share link
                </Button>
              {/if}
              <DropdownMenu.Root>
                <DropdownMenu.Trigger>
                  {#snippet child({ props })}
                    <Button {...props} size="sm" variant="outline">
                      <Ellipsis aria-hidden="true" />
                      More
                    </Button>
                  {/snippet}
                </DropdownMenu.Trigger>
                <DropdownMenu.Content
                  portalProps={{ to: theme }}
                  align="end"
                  onCloseAutoFocus={afterMenu}
                  onkeydown={holdInside}
                >
                  <DropdownMenu.Group>
                    <DropdownMenu.GroupHeading>Post the link on</DropdownMenu.GroupHeading>
                    {#each intents as intent (intent.platform)}
                      <DropdownMenu.Item onSelect={() => post(intent.href)}>
                        {intent.name}
                      </DropdownMenu.Item>
                    {/each}
                    <DropdownMenu.Item
                      onSelect={() => (mastodonLink ? post(mastodonLink.href) : askForServer())}
                    >
                      Mastodon
                    </DropdownMenu.Item>
                  </DropdownMenu.Group>
                  {#if mastodon}
                    <DropdownMenu.Separator />
                    <DropdownMenu.Item onSelect={askForServer}>
                      Change Mastodon server
                    </DropdownMenu.Item>
                  {/if}
                </DropdownMenu.Content>
              </DropdownMenu.Root>
            </div>
            {#if askingMastodon}
              <form class="flex flex-wrap items-end gap-2" onsubmit={askMastodon}>
                <div class="min-w-0 flex-1 space-y-1">
                  <Label for="{uid}-mastodon">Your Mastodon server</Label>
                  <Input
                    id="{uid}-mastodon"
                    bind:ref={mastodonField}
                    bind:value={mastodonInput}
                    placeholder="mastodon.social"
                    autocomplete="off"
                    autocapitalize="off"
                    spellcheck={false}
                    aria-invalid={mastodonError ? true : undefined}
                    aria-describedby={mastodonError ? `${uid}-mastodon-error` : undefined}
                  />
                </div>
                <Button type="submit" size="sm">Post on Mastodon</Button>
                {#if mastodonError}
                  <p id="{uid}-mastodon-error" class="w-full text-sm text-destructive">
                    {mastodonError}
                  </p>
                {/if}
              </form>
            {/if}
            <p class="text-xs text-muted-foreground">
              The link stops working on
              {dayMonthYearText(parseIsoDate(linkEndDay(link.year ?? year)))}.
            </p>
          {:else if refusal}
            <p class="text-sm text-muted-foreground">{refusalText(refusal)}</p>
          {:else if !listed}
            <p class="flex items-center gap-2 text-sm text-muted-foreground">
              <LoaderCircle class="size-4 animate-spin" aria-hidden="true" />
              Loading your links
            </p>
          {:else if snapshotFailed}
            <p class="text-sm text-destructive" role="alert">
              Could not get what the link shows. Try again later.
            </p>
          {:else if !snapshot}
            <p class="flex items-center gap-2 text-sm text-muted-foreground">
              <LoaderCircle class="size-4 animate-spin" aria-hidden="true" />
              Loading what the link shows
            </p>
          {:else if publishRefusal}
            <p class="text-sm text-muted-foreground">{refusalText(publishRefusal)}</p>
          {:else}
            <p class="text-sm text-muted-foreground">
              Make a link that anyone can open, then post it.
            </p>
            <Button
              variant="outline"
              bind:ref={makeButton}
              onclick={() => ((step = "consent"), (linkError = null))}
            >
              <Link aria-hidden="true" />
              Make a public link
            </Button>
            {#if linkError}
              <p class="text-sm text-destructive" role="alert">{linkError}</p>
            {/if}
          {/if}
        </section>
      {/if}
    {:else}
      <Dialog.Header>
        <Dialog.Title tabindex={-1} bind:ref={consentTitle}>
          {#if variant === "year"}
            Make a public link to your year in review
          {:else}
            Make a public link to this image
          {/if}
        </Dialog.Title>
        <Dialog.Description>
          {#if variant === "year"}
            Anyone with the link can play your full year in review.
          {:else}
            Anyone with the link can see this image. It shows only what this slide shows.
          {/if}
        </Dialog.Description>
      </Dialog.Header>
      <div class="space-y-2 text-sm">
        {#if variant === "year"}
          <p>
            It shows glucose values, insulin and meal counts, the devices you use, and dates and
            times from your year. It also shows your steps, heart rate and sleep times, and how many
            people help you and answer your alerts.
          </p>
          <p>It does not show your name or the names of the people who help you.</p>
          <p>The link stops working on {endDay}. You can delete it before then.</p>
        {:else}
          <p>The link stops working on {endDay}.</p>
        {/if}
      </div>
      {#if step === "making"}
        <p class="flex items-center gap-2 text-sm font-medium" aria-hidden="true">
          <LoaderCircle class="size-4 animate-spin" />
          {status}
        </p>
      {/if}
      {#if linkError}
        <p class="text-sm text-destructive" role="alert">{linkError}</p>
      {/if}
      <Dialog.Footer>
        <Button variant="outline" disabled={step === "making"} onclick={() => (step = "share")}>
          Cancel
        </Button>
        <Button disabled={step === "making"} onclick={makeLink}>
          {#if step === "making"}
            <LoaderCircle class="animate-spin" aria-hidden="true" />
          {/if}
          Make public link
        </Button>
      </Dialog.Footer>
    {/if}
    <p class="sr-only" role="status">{status}</p>

    <!-- The images go up as the files of a form the person never sees. -->
    <form
      bind:this={uploadForm}
      class="hidden"
      enctype="multipart/form-data"
      {...linkForm.enhance(async ({ submit }) => {
        try {
          await submit();
          const result = linkForm.result;
          if (result) made = [result, ...made];
          step = "share";
        } catch (err) {
          confirmIdentity.askAfterRefusal(err);
          linkError =
            errorStatus(err) === 413
              ? IMAGES_TOO_LARGE
              : describeSubmitError(err, "Could not make the link. Try again.", linkProblems);
          step = "consent";
        }
      })}
    >
      <input {...linkForm.fields.kind.as("hidden", target.kind)} />
      <input {...linkForm.fields.year.as("hidden", String(year))} />
      {#if target.slideKind}
        <input {...linkForm.fields.slideKind.as("hidden", target.slideKind)} />
      {/if}
      <!-- eslint-disable-next-line no-restricted-syntax -- hidden file input the dialog fills with the rendered card -->
      <input bind:this={cardInput} type="file" name={linkForm.fields.card.as("file").name} />
      <!-- eslint-disable-next-line no-restricted-syntax -- hidden file input the dialog fills with the rendered preview -->
      <input bind:this={previewInput} type="file" name={linkForm.fields.preview.as("file").name} />
    </form>
  </Dialog.Content>
</Dialog.Root>
