<script lang="ts">
  import { Button } from "#lib/components/ui/button/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import type { OidcProviderInfo } from "@nocturne/api-client";
  import { brandColors } from "./brand-colors";
  import { choiceKey } from "./provider-choice";
  import SignInProviderLogo from "./SignInProviderLogo.svelte";

  interface Props {
    providers: OidcProviderInfo[];
    disabled?: boolean;
    onLogin: (provider: OidcProviderInfo) => void;
    isRedirecting?: boolean;
    /** The key (`choiceKey`) of the choice that was clicked. */
    selectedProvider?: string | null;
    dividerText?: string;
    showDivider?: boolean;
  }

  let {
    providers,
    disabled = false,
    onLogin,
    isRedirecting = false,
    selectedProvider = null,
    dividerText = "Or create an account with a passkey",
    showDivider = true,
  }: Props = $props();
</script>

<div class="space-y-3">
  {#each providers as provider (choiceKey(provider))}
    {@const brand = brandColors(provider)}
    <Button
      variant={brand ? "brand" : "outline"}
      {brand}
      size="lg"
      class="w-full relative"
      {disabled}
      onclick={() => provider.id && onLogin(provider)}
    >
      {#if isRedirecting && selectedProvider === choiceKey(provider)}
        <Loader2 class="mr-2 h-4 w-4 animate-spin" />
        Redirecting...
      {:else}
        <SignInProviderLogo name={provider.name} />
        Continue with {provider.name}
        {#if provider.besideDirect}
          <span class="ml-1 font-normal opacity-80">via Nocturne Relay</span>
        {/if}
      {/if}
    </Button>
  {/each}
</div>

{#if showDivider}
  <div class="relative">
    <div class="absolute inset-0 flex items-center">
      <span class="w-full border-t"></span>
    </div>
    <div class="relative flex justify-center text-xs uppercase">
      <span class="bg-background px-2 text-muted-foreground">
        {dividerText}
      </span>
    </div>
  </div>
{/if}
