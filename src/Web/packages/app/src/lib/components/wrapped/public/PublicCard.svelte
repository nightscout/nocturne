<!-- A published card: the 4:5 image with its words as the alternative text, then the referral block. -->
<script lang="ts">
  import AppLogo from "#lib/components/ui/AppLogo.svelte";
  import CallToAction from "./CallToAction.svelte";

  interface Props {
    /** The card image's path on the wrapped host. */
    src: string;
    alt: string;
    label: string;
    referralLink: string | null;
  }

  let { src, alt, label, referralLink }: Props = $props();
</script>

<main class="mx-auto flex min-h-dvh w-full max-w-md flex-col items-center gap-8 px-6 py-8">
  <p class="m-0 text-sm font-semibold text-muted-foreground">{label}</p>
  <img {src} {alt} width="1080" height="1350" class="h-auto w-full rounded-lg shadow-lg" />
  {#if referralLink}
    <CallToAction href={referralLink} />
  {/if}
  <div class="mt-auto flex items-center gap-2 text-muted-foreground">
    <span class="size-6"><AppLogo icon="nocturne" invertMode /></span>
    <span class="font-semibold">Nocturne</span>
  </div>
</main>
