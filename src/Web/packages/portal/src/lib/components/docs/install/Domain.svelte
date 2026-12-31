<script lang="ts">
  import { docsSite } from "../site/site.svelte.js";
  import { SITE_PLACEHOLDER } from "../site/site-address.js";

  interface Props {
    /** Text in front of the domain, e.g. a wildcard or a subdomain. */
    prefix?: string;
    suffix?: string;
    /** Shown until the reader enters a domain. */
    fallback?: string;
  }

  let { prefix = "", suffix = "", fallback = SITE_PLACEHOLDER }: Props = $props();

  // An address has the port of the site. A name for DNS or an installer has none.
  // @wc-ignore
  const domain = $derived(prefix.startsWith("https://") ? docsSite.address : docsSite.host);
</script>

<code
  class="text-xs bg-muted/50 px-1.5 py-0.5 rounded wrap-anywhere {docsSite.host
    ? 'text-foreground font-medium'
    : ''}"
>
  {prefix}{domain ?? fallback}{suffix}
</code>
