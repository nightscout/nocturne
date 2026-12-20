<script lang="ts">
  import ExternalLink from "@lucide/svelte/icons/external-link";

  interface Props {
    /** The provider's name, as a sign-in button shows it. */
    name: string | undefined;
  }

  const { name }: Props = $props();

  const key = $derived(name?.toLowerCase() ?? "");
</script>

{#if key.includes("google")}
  <img
    src="/logos/google.webp"
    alt=""
    class="mr-2 h-4 w-4 shrink-0 object-contain"
    aria-hidden="true"
  />
{:else if key.includes("apple")}
  <!-- A mask, so the logo takes the button's text color: Apple's button is black. -->
  <span
    class="mr-2 h-4 w-4 shrink-0 bg-current [mask:url(/logos/apple.svg)_center/contain_no-repeat]"
    aria-hidden="true"
  ></span>
{:else if key.includes("github")}
  <img
    src="/logos/github.png"
    alt=""
    class="mr-2 h-4 w-4 shrink-0 object-contain"
    aria-hidden="true"
  />
{:else if key.includes("discord")}
  <img
    src="/logos/discord.png"
    alt=""
    class="mr-2 h-4 w-4 shrink-0 object-contain"
    aria-hidden="true"
  />
{:else}
  <ExternalLink class="mr-2 h-4 w-4" />
{/if}
