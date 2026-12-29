<script lang="ts">
  import { toggled } from "#lib/utils/collections.js";
  import { formatDayTime, formatList, formatMediumDate } from "#lib/utils/formatting.js";
  import { page } from "$app/state";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import * as ToggleGroup from "#lib/components/ui/toggle-group/index.js";
  import { createCopyFeedback } from "#lib/hooks/copy-feedback.svelte.js";
  import Globe from "@lucide/svelte/icons/globe";
  import Lock from "@lucide/svelte/icons/lock";
  import Copy from "@lucide/svelte/icons/copy";
  import Check from "@lucide/svelte/icons/check";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import LinkIcon from "@lucide/svelte/icons/link";
  import Eye from "@lucide/svelte/icons/eye";
  import EyeOff from "@lucide/svelte/icons/eye-off";
  import Clock from "@lucide/svelte/icons/clock";
  import {
    getShareLink,
    revealShareLink,
    rotateShareLink,
    disableShareLink,
    setShareLinkFullHistory,
    setShareLinkScope,
  } from "#lib/api/generated/shareLinks.generated.remote.js";
  import { categoriesIn } from "./data-categories";
  import { dataCategoryDescription, dataCategoryName } from "./data-category-labels.svelte";
  import { accessEndDate } from "./access-end";
  import { retainQuery } from "#lib/api/retain-query.svelte.js";
  import {
    describeSubmitError,
    errorCode,
    type ProblemCodeMessages,
  } from "#lib/forms/submit-error.js";
  import SignInGate from "#lib/components/auth/SignInGate.svelte";
  import UnsavedGuard from "#lib/components/shared/UnsavedGuard.svelte";
  import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";
  import { FormError } from "#lib/forms/index.js";

  let {
    onEnabled,
    signInRequired = false,
  }: {
    onEnabled?: () => void;
    /**
     * The session started from a sign-in link. Making, showing or changing the link is the person's
     * own sign-in's to do, so those controls give way to it; turning access off stays.
     */
    signInRequired?: boolean;
  } = $props();

  const canManageSharing = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "sharing.manage")
  );

  const shareQuery = $derived(canManageSharing ? getShareLink() : null);
  retainQuery(() => shareQuery);
  const share = $derived(shareQuery?.current ?? null);

  // Optimistic overrides held only while a mutation is in flight; null = use server truth.
  let pendingEnabled = $state<boolean | null>(null);
  let pendingFullHistory = $state<boolean | null>(null);
  /**
   * By category, the last switch the person made of it, until it is answered. One that is taken out
   * before its turn is not sent (`switchScope`).
   */
  let pendingScopes = $state.raw<Record<string, { shared: boolean }>>({});

  const enabled = $derived(pendingEnabled ?? share?.enabled ?? false);
  const scopes = $derived([
    ...(share?.scopes ?? []).filter((scope) => !(scope in pendingScopes)),
    ...Object.keys(pendingScopes).filter((scope) => pendingScopes[scope].shared),
  ]);
  const fullHistory = $derived(pendingFullHistory ?? share?.fullHistory ?? false);

  let busy = $state(false);
  /**
   * The link the person is asked to replace, as `linkCreatedAt`, so that a later link closes the
   * question.
   */
  let confirmingFor = $state<{ linkCreatedAt: string | undefined } | null>(null);
  const copy = createCopyFeedback();
  let errorMessage = $state<string | null>(null);
  let lastScopeWrite: Promise<void> = Promise.resolve();

  type ShareLink = Awaited<ReturnType<typeof revealShareLink>>;

  /**
   * What the last reveal or new link gave. The read that loads this card deliberately does not
   * carry the URL; it travels only when asked for, and each reveal is audited.
   */
  let held = $state<{ url: string | null; canReveal: boolean; linkCreatedAt?: string } | null>(
    null
  );
  /** `held`, until the card reads that a later link took its place. */
  const revealed = $derived(held && linkTime(share) > linkTime(held) ? null : held);
  /**
   * The `linkCreatedAt` of the link on the card. One this card made can be later than the last
   * read.
   */
  const shownLinkCreatedAt = $derived((revealed ?? share)?.linkCreatedAt ?? undefined);
  const confirmingRotate = $derived(
    confirmingFor !== null && confirmingFor.linkCreatedAt === shownLinkCreatedAt
  );
  const revealedUrl = $derived(revealed?.url ?? null);
  let revealing = $state(false);
  /** Whether the URL is on screen, as opposed to merely fetched. Copying does not show it. */
  let plainVisible = $state(false);
  const plainShown = $derived(plainVisible && revealedUrl != null);

  const loadFailed = $derived(share == null && !!shareQuery?.error);
  const callerAccessEndsAt = $derived(share?.callerAccessEndsAt);
  const locked = $derived(!!callerAccessEndsAt);
  const lockedDate = $derived(
    callerAccessEndsAt ? formatMediumDate(accessEndDate(callerAccessEndsAt)) : ""
  );
  const lockedId = "public-access-locked";
  const lockedDescribedBy = $derived(locked ? lockedId : undefined);
  const addingLocked = $derived(share?.callerMayNotAddScopes === true);
  const addingLockedId = "public-access-adding-locked";

  const notShareable = $derived(new Set(share?.callerMayNotShareScopes ?? []));
  /** Categories the link shares, or a new link would, that the caller cannot share. */
  const withheldLabels = $derived(
    categoriesIn(share?.enabled ? scopes : share?.newLinkScopes)
      .filter((c) => notShareable.has(c.scope))
      .map((c) => dataCategoryName(c))
  );
  const withheld = $derived(!signInRequired && withheldLabels.length > 0);
  const withheldId = "public-access-withheld";
  const someNotShareable = $derived(!locked && notShareable.size > 0);
  const notShareableId = "public-access-not-shareable";
  /** Whether the caller cannot show the link or make a new one; the reason is on the card. */
  const handOutLocked = $derived(withheld || addingLocked);
  const handOutDescribedBy = $derived(
    withheld ? withheldId : addingLocked ? addingLockedId : lockedDescribedBy
  );

  /** Why the switch of a category cannot be used, as the id of the text that says it. */
  function scopeLockedBy(scope: string): string | undefined {
    if (locked) return lockedId;
    if (addingLocked && !scopes.includes(scope)) return addingLockedId;
    return [...toggled(new Set(scopes), scope)].some((s) => notShareable.has(s))
      ? notShareableId
      : undefined;
  }

  const redactedUrl = $derived(share?.redactedUrl ?? null);
  /**
   * What a reveal found outranks the query's answer, which is read off the columns and so cannot
   * see a link whose stored copy no longer decrypts.
   */
  const canReveal = $derived(revealed?.canReveal ?? share?.canReveal ?? false);
  /** Whether there is a link to show or copy at all, as opposed to only to regenerate. */
  const recoverable = $derived(canReveal || revealedUrl != null);

  const shareable = $derived(categoriesIn(share?.shareableScopes));

  const sharedLabels = $derived(
    shareable.filter((c) => scopes.includes(c.scope)).map((c) => dataCategoryName(c))
  );
  const hiddenLabels = $derived(
    shareable.filter((c) => !scopes.includes(c.scope)).map((c) => dataCategoryName(c))
  );
  const newLinkLabels = $derived(
    share?.enabled === false
      ? categoriesIn(share.newLinkScopes).map((c) => dataCategoryName(c))
      : []
  );
  // @wc-include
  const windowPhrase = $derived(fullHistory ? "your entire history" : "the last 24 hours");

  async function setEnabled(on: boolean) {
    busy = true;
    errorMessage = null;
    pendingEnabled = on;
    // A switch that still waits was made for the link that is on now, not for the next one.
    pendingScopes = {};
    try {
      if (on) {
        held = null;
        plainVisible = false;
        await mint({ replace: false });
        onEnabled?.();
      } else {
        await disableShareLink();
        held = null;
        plainVisible = false;
      }
    } catch (err) {
      await showRefusal(
        err,
        on
          ? "Could not create the link. Try again."
          : "Could not disable public access. Try again.",
        { share_link_on: "Public access is already on, so the link was not replaced." }
      );
      if (errorCode(err) === "share_link_on") onEnabled?.();
    } finally {
      busy = false;
      pendingEnabled = null;
    }
  }

  async function regenerate() {
    busy = true;
    errorMessage = null;
    confirmingFor = null;
    const meant = shownLinkCreatedAt;
    try {
      await mint({ replace: true, linkCreatedAt: meant });
    } catch (err) {
      const readByRefusal = await showRefusal(err, "Could not regenerate the link. Try again.", {
        share_link_off: "Public access is off, so there is no link to replace.",
        share_link_replaced: "The link was replaced elsewhere, so nothing was changed.",
      });
      explainNotReplaced(errorCode(err), meant, readByRefusal ?? (await readShare()));
    } finally {
      busy = false;
    }
  }

  /**
   * Completes why the link the person `meant` was not replaced with what the read after it brought.
   * A failure without a known code can be a lost answer to a link that was made, so a new link is
   * then either the person's own or one made elsewhere.
   */
  function explainNotReplaced(code: string | undefined, meant: string | undefined, read: boolean) {
    const refused = code === "share_link_replaced";
    if (!read) {
      if (refused)
        errorMessage =
          "The link was replaced elsewhere, so nothing was changed. The new link could not be loaded. Reload the page.";
      return;
    }
    if (share?.enabled === false) {
      errorMessage = "Public access is off, so there is no link to replace.";
      return;
    }
    if (shownLinkCreatedAt === meant) return;
    const mayReplace = !locked && !handOutLocked;
    if (refused) {
      if (mayReplace)
        errorMessage =
          "The link was replaced elsewhere, so nothing was changed. To replace the link that is on now, select Regenerate again.";
    } else {
      errorMessage = mayReplace
        ? "The link was replaced. To replace the link that is on now, select Regenerate again."
        : "The link was replaced.";
    }
  }

  /** Takes a freshly minted link onto the screen: the owner just asked for it. */
  async function mint(intent: { replace: boolean; linkCreatedAt?: string }) {
    hold(await rotateShareLink(intent));
    plainVisible = revealedUrl != null;
  }

  /** When a link was made, or NaN, which equals and precedes nothing, when that is not known. */
  function linkTime(link: { linkCreatedAt?: string } | null): number {
    return new Date(link?.linkCreatedAt ?? NaN).getTime();
  }

  /**
   * Keeps what the server answered of the link that is on. A server that cannot show the link again
   * answers with no URL, so the URL of the same link, held since it was made, stays.
   */
  function hold(link: ShareLink) {
    const url = link.url ?? (held && linkTime(held) === linkTime(link) ? held.url : null);
    held = { url, canReveal: link.canReveal ?? url != null, linkCreatedAt: link.linkCreatedAt };
  }

  /**
   * The URL of the link that works now. It is asked for each time, since the link can be replaced
   * elsewhere while the card holds one.
   */
  async function loadUrl(fallback: string): Promise<string | null> {
    revealing = true;
    errorMessage = null;
    try {
      const link = await revealShareLink();
      const madeAt = linkTime(link);
      const isAnother = () => !Number.isNaN(madeAt) && madeAt !== linkTime(share);
      // Another link can share more than the card says, so it is handed out only once the card describes it.
      if (isAnother()) await shareQuery?.refresh().catch(() => {});
      if (link.enabled === false || share?.enabled === false) {
        errorMessage = "Public access is off, so there is no link to show or copy.";
        await readAgain();
        return null;
      }
      if (isAnother()) {
        held = null;
        plainVisible = false;
        errorMessage = fallback;
        return null;
      }
      hold(link);
      return revealedUrl;
    } catch (err) {
      confirmIdentity.askAfterRefusal(err);
      errorMessage = describeSubmitError(err, fallback);
      return null;
    } finally {
      revealing = false;
    }
  }

  async function togglePlain() {
    if (plainShown) {
      plainVisible = false;
      return;
    }
    plainVisible = (await loadUrl("Could not show the link. Try again.")) != null;
  }

  /**
   * Says why a change was refused, with `changed` for a link that was turned on or off or replaced
   * elsewhere. Answers whether the read that such a change asks for worked, or undefined when none
   * was asked for.
   */
  async function showRefusal(
    err: unknown,
    fallback: string,
    changed: ProblemCodeMessages
  ): Promise<boolean | undefined> {
    confirmIdentity.askAfterRefusal(err);
    errorMessage = describeSubmitError(err, fallback, changed);
    const code = errorCode(err);
    return code !== undefined && code in changed ? readAgain() : undefined;
  }

  async function showChangeRefusal(err: unknown, fallback: string) {
    const read = await showRefusal(err, fallback, {
      share_link_off: "Public access is off, so your change was not saved.",
    });
    // The refusal can come from a change made elsewhere, which the card then shows.
    if (read === undefined) await readShare();
  }

  /**
   * Reads a link that was turned on or off or replaced elsewhere again, and drops what the card
   * holds of it.
   */
  async function readAgain(): Promise<boolean> {
    held = null;
    plainVisible = false;
    confirmingFor = null;
    pendingFullHistory = null;
    pendingScopes = {};
    return readShare();
  }

  /** Reads the link again, and answers whether that worked. */
  async function readShare(): Promise<boolean> {
    if (!shareQuery) return false;
    return shareQuery.refresh().then(
      () => true,
      () => false
    );
  }

  /**
   * Sends the switches one after the other, so that the last one of a category wins, and the read
   * that comes with the last answer has them all.
   */
  function switchScope(scope: string, shared: boolean) {
    const change = { shared };
    pendingScopes = { ...pendingScopes, [scope]: change };
    errorMessage = null;
    lastScopeWrite = lastScopeWrite.then(async () => {
      if (pendingScopes[scope] !== change) return;
      try {
        await setShareLinkScope({ scope, request: change });
      } catch (err) {
        await showChangeRefusal(err, "Could not update what is shared. Try again.");
      } finally {
        if (pendingScopes[scope] === change) {
          const { [scope]: _settled, ...rest } = pendingScopes;
          pendingScopes = rest;
        }
      }
    });
  }

  async function setWindow(fh: boolean) {
    if (fh === fullHistory) return;
    pendingFullHistory = fh;
    errorMessage = null;
    try {
      await setShareLinkFullHistory({ fullHistory: fh });
    } catch (err) {
      await showChangeRefusal(err, "Could not update the time window. Try again.");
    } finally {
      pendingFullHistory = null;
    }
  }

  // The copy starts in the click with the link still to come (see `copyDeferredToClipboard`).
  async function copyLink() {
    // A replaced link has left the screen, and the copy must not put the new one there.
    plainVisible = plainShown;
    const loaded = loadUrl("Could not copy the link. Try again.");
    const copied = await copy.copyDeferred(
      loaded.then((url) => url ?? Promise.reject(new Error("There is no link to copy.")))
    );
    if ((await loaded) && !copied) {
      errorMessage = plainShown
        ? "Could not copy to the clipboard. Select the link and copy it manually."
        : "Could not copy to the clipboard. Show the link, then select it and copy it manually.";
    }
  }

  function formatDate(date: Date | string | undefined | null): string {
    // @wc-include
    if (!date) return "never";
    const d = date instanceof Date ? date : new Date(date);
    return formatDayTime(d);
  }
</script>

{#if canManageSharing}
  <UnsavedGuard dirty={Object.keys(pendingScopes).length > 0} survivesNavigation />
  <Card.Root data-testid="public-access-card">
    <!-- Hero header: globe/lock + master toggle -->
    <div class="flex items-start gap-4 p-5 @md:p-6">
      <div
        class="flex h-11 w-11 shrink-0 items-center justify-center rounded-xl {enabled
          ? 'bg-success/15 text-success'
          : 'bg-muted text-muted-foreground'}"
      >
        {#if enabled}
          <Globe class="h-5 w-5" />
        {:else}
          <Lock class="h-5 w-5" />
        {/if}
      </div>
      <div class="min-w-0 flex-1">
        <h2 class="text-lg font-semibold">Public access</h2>
        <p class="mt-0.5 max-w-prose text-sm text-muted-foreground">
          Anyone with your link can view selected data without signing in. They need no account and
          no invite. Choose carefully what they can see.
        </p>
      </div>
      {#if !signInRequired || enabled}
        <Switch
          data-testid="public-access-toggle"
          checked={enabled}
          disabled={busy || revealing || locked || !share || (!enabled && withheld)}
          onCheckedChange={(v: boolean) => setEnabled(v)}
          aria-label="Public access"
          aria-describedby={!enabled && withheld ? withheldId : lockedDescribedBy}
        />
      {/if}
    </div>

    {#if locked}
      <p
        id={lockedId}
        data-testid="public-access-locked"
        class="mx-5 mb-2 text-sm text-muted-foreground @md:mx-6"
      >
        Your access ends on {lockedDate}, so you cannot change public sharing.
      </p>
    {/if}

    {#if withheld}
      <p
        id={withheldId}
        data-testid="public-access-withheld"
        class="mx-5 mb-2 text-sm text-muted-foreground @md:mx-6"
      >
        {#if share?.enabled}
          This link shares {formatList(withheldLabels)}, which your own access does not include. You
          cannot show the link, replace it, or share all history.
        {:else}
          A new link shares {formatList(withheldLabels)}, which your own access does not include.
          You cannot turn on public access.
        {/if}
      </p>
    {/if}

    <FormError issues={errorMessage} focusOnShow class="mx-5 mb-2 @md:mx-6" />

    {#if signInRequired}
      <div class="border-t border-border px-5 py-5 @md:px-6">
        <SignInGate
          reason="Sign in again to make a public link, show it, or change what it shares."
        />
      </div>
    {:else if !share}
      {#if loadFailed}
        <div class="space-y-2 border-t border-border px-5 py-4 @md:px-6">
          <p class="text-sm text-muted-foreground">The public access settings did not load.</p>
          <Button variant="outline" size="sm" onclick={() => shareQuery?.refresh()}>
            Try again
          </Button>
        </div>
      {/if}
    {:else if enabled}
      <div class="space-y-6 border-t border-border px-5 py-5 @md:px-6">
        <!-- Link row -->
        <div class="space-y-2">
          <div class="flex flex-col gap-2 @sm:flex-row @sm:items-center">
            <div
              class="flex h-11 min-w-0 flex-1 items-center gap-2 rounded-lg border border-border bg-background px-3 font-mono text-sm"
            >
              <LinkIcon class="h-4 w-4 shrink-0 text-muted-foreground" />
              {#if plainShown}
                <span class="truncate" data-testid="public-access-url">{revealedUrl}</span>
              {:else if redactedUrl}
                <span class="truncate" data-testid="public-access-url-redacted">
                  {redactedUrl}
                </span>
              {:else}
                <!-- The optimistic toggle turns this section on before the refreshed share
                     arrives, so this is the moment between the two, not a steady state. -->
                <span class="truncate font-sans text-muted-foreground">Fetching your link...</span>
              {/if}
            </div>
            <div class="flex gap-2">
              {#if recoverable}
                <Button
                  variant="ghost"
                  size="icon"
                  class="shrink-0"
                  disabled={busy || revealing || (handOutLocked && !plainShown)}
                  aria-describedby={handOutLocked ? handOutDescribedBy : undefined}
                  onclick={togglePlain}
                  aria-label={plainShown ? "Hide the link" : "Show the link"}
                  data-testid="public-access-reveal"
                >
                  {#if revealing}
                    <Loader2 class="h-4 w-4 animate-spin" />
                  {:else if plainShown}
                    <EyeOff class="h-4 w-4" />
                  {:else}
                    <Eye class="h-4 w-4" />
                  {/if}
                </Button>
                <Button
                  variant="outline"
                  class="shrink-0"
                  disabled={busy || revealing || handOutLocked}
                  aria-describedby={handOutLocked ? handOutDescribedBy : undefined}
                  onclick={copyLink}
                >
                  {#if copy.isCopied()}
                    <Check class="mr-1.5 h-4 w-4 text-success" />
                  {:else}
                    <Copy class="mr-1.5 h-4 w-4" />
                  {/if}
                  Copy
                </Button>
              {/if}
              <Button
                variant="ghost"
                class="shrink-0"
                disabled={busy || revealing || locked || handOutLocked}
                aria-describedby={handOutDescribedBy}
                onclick={() => (confirmingFor = { linkCreatedAt: shownLinkCreatedAt })}
              >
                <RefreshCw class="mr-1.5 h-4 w-4" />
                Regenerate
              </Button>
            </div>
          </div>

          {#if confirmingRotate}
            <div
              class="flex items-center justify-between gap-2 rounded-md border border-warning/30 bg-warning/10 p-2"
            >
              <span class="text-xs text-warning">
                Regenerating invalidates the current link immediately.
              </span>
              <div class="flex shrink-0 gap-2">
                <Button variant="ghost" size="sm" onclick={() => (confirmingFor = null)}>
                  Cancel
                </Button>
                <Button
                  variant="default"
                  size="sm"
                  disabled={busy || revealing || locked || handOutLocked}
                  onclick={regenerate}
                >
                  {#if busy}
                    <Loader2 class="mr-1.5 h-3.5 w-3.5 animate-spin" />
                  {/if}
                  Regenerate
                </Button>
              </div>
            </div>
          {:else if recoverable}
            <p class="text-xs text-muted-foreground">
              Anyone you send this link to can open the read-only view without signing in. It stays
              hidden here until you show or copy it. Last viewed
              {formatDate(share?.lastAccessedAt)}.
            </p>
          {:else}
            <p class="text-xs text-muted-foreground">
              Anyone who already has your link can still open the read-only view without signing in.
              Nocturne can no longer show you what the link is. To get a link you can send,
              regenerate it. This stops the current link from working. Last viewed
              {formatDate(share?.lastAccessedAt)}.
            </p>
          {/if}
        </div>

        <!-- What anonymous viewers can see -->
        <div class="space-y-3">
          <div class="flex items-center justify-between gap-2">
            <h3 class="text-sm font-semibold">What anonymous viewers can see</h3>
            <span class="text-xs text-muted-foreground">
              {scopes.length} of {shareable.length} shared
            </span>
          </div>
          {#if addingLocked}
            <p id={addingLockedId} class="text-xs text-muted-foreground">
              You can see the last 24 hours only. This link shares all history, so you cannot show
              the link, replace it, or add a category.
            </p>
          {/if}
          {#if someNotShareable}
            <p id={notShareableId} class="text-xs text-muted-foreground">
              You cannot save a choice with a category that your own access does not include.
            </p>
          {/if}
          <div class="grid gap-2 @md:grid-cols-2">
            {#each shareable as cat (cat.scope)}
              {@const on = scopes.includes(cat.scope)}
              {@const ScopeIcon = cat.icon}
              {@const lockedBy = scopeLockedBy(cat.scope)}
              {@const scopeLocked = lockedBy !== undefined}
              <label
                class="flex items-center gap-3 rounded-lg border p-3 transition-colors {scopeLocked
                  ? ''
                  : 'cursor-pointer'} {on
                  ? 'border-success/40 bg-success/5'
                  : scopeLocked
                    ? 'border-border bg-background'
                    : 'border-border bg-background hover:border-muted-foreground/40'}"
              >
                <div
                  class="flex h-9 w-9 shrink-0 items-center justify-center rounded-lg {on
                    ? 'bg-success/15 text-success'
                    : 'bg-muted text-muted-foreground'}"
                >
                  <ScopeIcon class="h-4 w-4" />
                </div>
                <div class="min-w-0 flex-1">
                  <div class="text-sm font-medium">{dataCategoryName(cat)}</div>
                  <div class="truncate text-xs text-muted-foreground">
                    {dataCategoryDescription(cat)}
                  </div>
                </div>
                <Switch
                  checked={on}
                  disabled={scopeLocked}
                  onCheckedChange={(shared: boolean) => switchScope(cat.scope, shared)}
                  aria-label={dataCategoryName(cat)}
                  aria-describedby={lockedBy}
                />
              </label>
            {/each}
          </div>
        </div>

        <!-- Time window -->
        <div class="flex flex-col gap-3 @sm:flex-row @sm:items-center @sm:justify-between">
          <div class="min-w-0">
            <div class="text-sm font-medium">Time window</div>
            <div class="text-xs text-muted-foreground">
              Limit public viewers to recent data only. Older history stays private.
            </div>
          </div>
          <ToggleGroup.Root
            type="single"
            variant="segmented"
            size="xs"
            class="shrink-0"
            data-testid="public-access-window"
            disabled={locked}
            aria-describedby={lockedDescribedBy}
            value={fullHistory ? "all" : "24h"}
            onValueChange={(v: string) => v && setWindow(v === "all")}
          >
            <ToggleGroup.Item
              value="all"
              disabled={withheld && !fullHistory}
              aria-describedby={withheld && !fullHistory ? withheldId : lockedDescribedBy}
            >
              All history
            </ToggleGroup.Item>
            <ToggleGroup.Item value="24h" aria-describedby={lockedDescribedBy}>
              <Clock class="h-3 w-3" />
              Last 24 hours
            </ToggleGroup.Item>
          </ToggleGroup.Root>
        </div>

        <!-- Plain-language summary -->
        <div class="flex gap-3 rounded-lg border border-success/30 bg-success/5 p-4">
          <Eye class="mt-0.5 h-5 w-5 shrink-0 text-success" />
          <p class="text-sm leading-relaxed">
            {#if scopes.length === 0}
              <strong class="font-semibold">Your link is live, but nothing is shared yet.</strong>
              <span class="text-muted-foreground">Enable a category above to start sharing.</span>
            {:else}
              <strong class="font-semibold">Anyone with the link can see</strong>
              data from
              <strong class="font-semibold">{windowPhrase}</strong>: {formatList(sharedLabels)}.
              {#if hiddenLabels.length > 0}
                <span class="text-muted-foreground">
                  They cannot see: {formatList(hiddenLabels)}.
                </span>
              {/if}
            {/if}
          </p>
        </div>
      </div>
    {:else}
      <div class="flex items-start gap-3 border-t border-border px-5 py-4 @md:px-6">
        <div
          class="flex h-9 w-9 shrink-0 items-center justify-center rounded-lg bg-muted text-muted-foreground"
        >
          <Lock class="h-4 w-4" />
        </div>
        <p class="text-sm text-muted-foreground">
          <strong class="font-medium text-foreground">Public access is off.</strong>
          Only signed-in members and people with a guest link from you can see your data. Turn it on
          to share a read-only public link.
          {#if newLinkLabels.length > 0}
            <span data-testid="public-access-new-link">
              A new link shares data from {windowPhrase}: {formatList(newLinkLabels)}.
            </span>
          {/if}
        </p>
      </div>
    {/if}
  </Card.Root>
{/if}
