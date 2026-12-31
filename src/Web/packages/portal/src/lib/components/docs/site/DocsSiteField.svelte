<script lang="ts">
  import Globe from "@lucide/svelte/icons/globe";
  import X from "@lucide/svelte/icons/x";
  import { onMount } from "svelte";
  import { Button } from "@nocturne/ui/ui/button";
  import { Label } from "@nocturne/ui/ui/label";
  import * as InputGroup from "@nocturne/ui/ui/input-group";
  import { SITE_PLACEHOLDER } from "./site-address.js";
  import { docsSite } from "./site.svelte.js";

  interface Props {
    class?: string;
  }

  let { class: className = "" }: Props = $props();

  // The docs are prerendered, so the stored domain is read only in the browser.
  onMount(() => docsSite.start());

  // A part of an address is not an error yet.
  let typing = $state(false);
  const invalid = $derived(!typing && docsSite.domain !== "" && !docsSite.valid);

  function clear() {
    docsSite.clear();
    docsSite.field?.focus();
  }
</script>

<div class="space-y-1.5 {className}">
  <Label for="docs-site" size="sm" variant="muted">
    <Globe class="size-3.5" aria-hidden="true" />
    Your Nocturne domain
  </Label>
  <InputGroup.Root>
    <InputGroup.Input
      id="docs-site"
      bind:ref={docsSite.field}
      value={docsSite.input}
      oninput={(event) => {
        typing = true;
        docsSite.set(event.currentTarget.value);
      }}
      onblur={() => (typing = false)}
      size="sm"
      placeholder={SITE_PLACEHOLDER}
      autocomplete="off"
      autocapitalize="off"
      spellcheck={false}
      valid={docsSite.valid}
      aria-invalid={invalid}
      aria-describedby="docs-site-hint"
    />
    {#if docsSite.input !== ""}
      <InputGroup.Addon align="inline-end">
        <Button variant="ghost" size="icon-xs" onclick={clear} aria-label="Clear your domain">
          <X aria-hidden="true" />
        </Button>
      </InputGroup.Addon>
    {/if}
  </InputGroup.Root>
  <p
    id="docs-site-hint"
    class="m-0 text-xs {invalid ? 'text-destructive' : 'text-muted-foreground'}"
  >
    {#if invalid && docsSite.isExample}
      This is an example. Put your own name in place of “yourname”.
    {:else if invalid && docsSite.refusal === "ip"}
      Nocturne needs a domain name, because a passkey does not work at an IP address. Enter the
      domain name of your site.
    {:else if invalid && docsSite.refusal === "http"}
      Enter the address that starts with https, because a passkey works only there.
    {:else if invalid && docsSite.refusal === "port"}
      This port is not correct. Enter a number from 1 to 65535 after the colon, or enter only the
      domain.
    {:else if invalid}
      Enter only the domain, for example {SITE_PLACEHOLDER}.
    {:else if docsSite.valid}
      Links and commands in the docs go to this site. This browser keeps it.
    {:else}
      Enter it once. Links and commands in the docs then go to your site.
    {/if}
  </p>
</div>
