<script lang="ts">
  import type { Snippet } from "svelte";
  import { useModifierKey } from "@nocturne/ui/modifier-key";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { SubmitButton } from "#lib/forms/index.js";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import Play from "@lucide/svelte/icons/play";
  import Save from "@lucide/svelte/icons/save";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Copy from "@lucide/svelte/icons/copy";
  import MonitorSmartphone from "@lucide/svelte/icons/monitor-smartphone";
  import Undo2 from "@lucide/svelte/icons/undo-2";
  import Redo2 from "@lucide/svelte/icons/redo-2";
  import X from "@lucide/svelte/icons/x";
  import type { ClockScreenStatus } from "#lib/api/index.js";
  import ClockScreenBadge from "#lib/components/clock/ClockScreenBadge.svelte";

  interface Props {
    clockName: string;
    /** What the screens showing this face last reported. */
    screen?: ClockScreenStatus;
    /** Whether the face has changes that are not saved. */
    dirty: boolean;
    saving: boolean;
    /** See `SubmitButton`'s `saved`. */
    saved: number;
    canUndo: boolean;
    canRedo: boolean;
    onNameChange: (name: string) => void;
    onUndo: () => void;
    onRedo: () => void;
    onCopyLink: () => void;
    onSetUpScreen: () => void;
    /** The face's link, shown to copy by hand when the browser refused to copy it. */
    manualLink?: string | null;
    onDismissManualLink?: () => void;
    onSave: () => void;
    onPreview: () => void;
    children?: Snippet;
  }

  let {
    clockName,
    screen,
    dirty,
    saving,
    saved,
    canUndo,
    canRedo,
    onNameChange,
    onUndo,
    onRedo,
    onCopyLink,
    onSetUpScreen,
    manualLink = null,
    onDismissManualLink,
    onSave,
    onPreview,
    children,
  }: Props = $props();
  const modifier = useModifierKey();
  // The link opens the saved face, so a face with changes is saved before its link is copied.
  const copyLabel = $derived(dirty ? "Save and copy link" : "Copy link");
  const setupLabel = $derived(dirty ? "Save and set up a screen" : "Set up a screen");
</script>

<header
  class="sticky top-(--app-sticky-top,0px) z-30 transition-all duration-300 flex flex-wrap items-center justify-between gap-2 border-b bg-background/95 px-4 py-3 backdrop-blur"
>
  <div class="flex items-center gap-3">
    <Button variant="ghost" href="/clock">
      <ArrowLeft class="size-4" />
      Back
    </Button>
    <ClockScreenBadge {screen} />
    {#if dirty}
      <Badge variant="outline" data-testid="clock-unsaved">Unsaved</Badge>
    {/if}
  </div>
  <Input
    type="text"
    value={clockName}
    oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
      onNameChange(e.currentTarget.value)
    }
    variant="title"
    class="max-w-[200px] text-center @max-xl:order-last @max-xl:max-w-none @max-xl:basis-full"
    placeholder="Clock name"
    aria-label="Clock name"
  />
  <div class="flex flex-wrap gap-2">
    <Button
      variant="outline"
      size="icon"
      onclick={onUndo}
      disabled={!canUndo}
      title="Undo ({modifier.label}+Z)"
      aria-label="Undo"
    >
      <Undo2 class="size-4" />
    </Button>
    <Button
      variant="outline"
      size="icon"
      onclick={onRedo}
      disabled={!canRedo}
      title="Redo ({modifier.label}+Shift+Z)"
      aria-label="Redo"
    >
      <Redo2 class="size-4" />
    </Button>
    <Button variant="outline" onclick={onSetUpScreen} disabled={saving} aria-label={setupLabel}>
      <MonitorSmartphone class="size-4" />
      <span class="hidden @xl:inline">{setupLabel}</span>
    </Button>
    <Button
      variant="outline"
      size="icon"
      onclick={onCopyLink}
      disabled={saving}
      title={copyLabel}
      aria-label={copyLabel}
    >
      <Copy class="size-4" />
    </Button>
    {#if children}
      {@render children()}
    {/if}
    <SubmitButton
      type="button"
      variant="outline"
      {saved}
      onclick={onSave}
      disabled={saving}
      title="Save"
      aria-label="Save"
    >
      {#if saving}<Loader2 class="size-4 animate-spin" />{:else}<Save class="size-4" />{/if}
    </SubmitButton>
    <Button onclick={onPreview} aria-label="Preview">
      <Play class="size-4" />
      <span class="ml-2 hidden @xl:inline">Preview</span>
    </Button>
  </div>
  <!-- Always present, so the message is announced when it fills; it holds the message only. -->
  <span
    role="status"
    data-testid="clock-link-status"
    class={manualLink ? "basis-full text-sm text-muted-foreground" : "sr-only"}
  >
    {#if manualLink}The browser did not copy the link. Copy it from here:{/if}
  </span>
  {#if manualLink}
    <div class="flex basis-full items-center gap-2">
      <Input
        readonly
        value={manualLink}
        aria-label="Clock link"
        size="sm"
        class="min-w-0 flex-1"
        onfocus={(e: FocusEvent & { currentTarget: HTMLInputElement }) => e.currentTarget.select()}
        {@attach (node: HTMLInputElement) => node.focus()}
      />
      <Button variant="ghost" size="icon-sm" aria-label="Close" onclick={onDismissManualLink}>
        <X class="size-4" />
      </Button>
    </div>
  {/if}
</header>
