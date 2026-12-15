<!--
  The calm screen in front of the story when there is none to show yet: loading, not available,
  or a load that failed. The dusk sky, a title, a line and a way back.
-->
<script lang="ts">
  import type { Snippet } from "svelte";
  import { resolve } from "$app/paths";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import LoaderCircle from "@lucide/svelte/icons/loader-circle";
  import Sky from "../engine/Sky.svelte";
  import { COVER_CHAPTER } from "../engine/chapter-ids.js";

  interface Props {
    title: string;
    /** Shows a spinner and leaves out the way back. */
    busy?: boolean;
    children?: Snippet;
    /** A button before the way back, such as try again. */
    action?: Snippet;
  }

  let { title, busy = false, children, action }: Props = $props();
</script>

<div class="notice dark">
  <Sky chapter={COVER_CHAPTER} />
  <main class="panel" aria-busy={busy}>
    {#if busy}
      <LoaderCircle class="spin" size={28} aria-hidden="true" />
    {/if}
    <h1 class="title">{title}</h1>
    {#if children}
      <div class="text">{@render children()}</div>
    {/if}
    {#if !busy}
      <div class="actions">
        {#if action}{@render action()}{/if}
        <a class="back" href={resolve("/(authenticated)")}>
          <ArrowLeft size={18} aria-hidden="true" />
          Back to the dashboard
        </a>
      </div>
    {/if}
  </main>
</div>

<style>
  .notice {
    --story-ink: #f8fafc;
    position: fixed;
    inset: 0;
    display: grid;
    place-items: center;
    padding: 24px;
    overflow: hidden;
    color: var(--story-ink);
    background: #070c20;
  }
  .panel {
    position: relative;
    z-index: 1;
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 14px;
    max-width: 26rem;
    text-align: center;
  }
  .panel :global(.spin) {
    color: color-mix(in oklab, var(--story-ink) 70%, transparent);
  }
  @media (prefers-reduced-motion: no-preference) {
    .panel :global(.spin) {
      animation: spin 1.2s linear infinite;
    }
  }
  @keyframes spin {
    to {
      transform: rotate(360deg);
    }
  }
  .title {
    margin: 0;
    font-family: var(--font-brand);
    font-weight: 300;
    font-size: 30px;
    line-height: 1.15;
    letter-spacing: -0.02em;
    text-wrap: balance;
  }
  .text {
    font-size: 16px;
    line-height: 1.5;
    color: color-mix(in oklab, var(--story-ink) 80%, transparent);
    text-wrap: pretty;
  }
  .text :global(p) {
    margin: 0;
  }
  .actions {
    display: flex;
    flex-wrap: wrap;
    justify-content: center;
    gap: 10px;
    margin-top: 10px;
  }
  .back,
  .actions :global(button) {
    display: inline-flex;
    align-items: center;
    gap: 8px;
    height: 44px;
    padding: 0 18px;
    border-radius: 9999px;
    font-weight: 600;
    font-size: 15px;
    cursor: pointer;
    color: var(--story-ink);
    background: transparent;
    border: 1px solid color-mix(in oklab, var(--story-ink) 50%, transparent);
    text-decoration: none;
    transition: background-color 200ms ease;
  }
  .back:hover,
  .actions :global(button:hover) {
    background: color-mix(in oklab, var(--story-ink) 12%, transparent);
  }
  .back:focus-visible,
  .actions :global(button:focus-visible) {
    outline: 2px solid #ffb86a;
    outline-offset: 3px;
  }
</style>
