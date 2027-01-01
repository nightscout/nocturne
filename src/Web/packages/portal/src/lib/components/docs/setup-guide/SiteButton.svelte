<script lang="ts">
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import { untrack } from "svelte";
  import { Button, type ButtonVariant } from "@nocturne/ui/ui/button";
  import DocsSiteField from "#lib/components/docs/site/DocsSiteField.svelte";
  import { docsSite } from "#lib/components/docs/site/site.svelte.js";
  import type { AppPath } from "./app-screens.js";
  import { guide } from "./guide.svelte.js";
  import { linkedPlan } from "./plan-link.js";
  import QrCode from "./QrCode.svelte";
  import { returnToSetup, SETUP_TAB } from "./setup-tab.js";

  interface Props {
    label: string;
    /** A screen of the person's own Nocturne. */
    path: AppPath;
    variant?: ButtonVariant;
    /** Off where the screen already has the field: a page can have only one. */
    field?: boolean;
    /** Offers the same address for another device. */
    code?: boolean;
    /** Its first visit loads the address, which can be a corrected one. */
    setup?: "start" | "go-on";
    onopen?: () => void;
  }

  let {
    label,
    path,
    variant = "default",
    field = true,
    code = false,
    setup,
    onopen,
  }: Props = $props();

  const uid = $props.id();
  // Read one time: a part of an address can be a valid one, and the field must not go away then.
  const asks = untrack(() => field && docsSite.host === null);
  // @wc-ignore
  const url = $derived(docsSite.address ? `https://${docsSite.address}${path}` : undefined);
  // Only the setup knows the plan, and a code can end on the device of another person. A release that
  // does not read the plan ignores it, and a newer one asks about it by itself.
  const href = $derived(url && setup ? `${url}${linkedPlan(guide.products)}` : url);
</script>

{#if asks}<DocsSiteField class="mb-4 max-w-sm" />{/if}
{#snippet button()}
  <Button
    size="cta"
    {variant}
    {href}
    disabled={url === undefined}
    aria-describedby={url ? undefined : `${uid}-why`}
    target={setup ? SETUP_TAB : "_blank"}
    rel={setup ? "external" : "external noopener noreferrer"}
    referrerpolicy="no-referrer"
    onclick={(event) => {
      if (setup === "go-on" && href && returnToSetup(href)) event.preventDefault();
      onopen?.();
    }}
  >
    {label}
    <ExternalLink class="@max-[12rem]:hidden" aria-hidden="true" />
  </Button>
{/snippet}

{#if url && code}
  <QrCode {url}>{@render button()}</QrCode>
{:else}
  {@render button()}
{/if}
{#if !url}
  <p id="{uid}-why" class="mt-2 text-sm text-muted-foreground">
    Enter the address of your site first. The button then opens the correct page.
  </p>
{/if}
