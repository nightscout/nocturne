<script lang="ts">
  import { page } from "$app/state";
  import { Button } from "#lib/components/ui/button/index.js";
  import { FormError } from "#lib/forms/index.js";
  import { signInAddress } from "#lib/navigation/sign-in-address.js";
  import SetupChrome from "./SetupChrome.svelte";
  import { setupRefusalMessage } from "./setup-refusal.svelte";
</script>

<svelte:head>
  <title>Get Started - Nocturne</title>
</svelte:head>

<SetupChrome>
  <div class="mx-auto w-full max-w-md space-y-4 py-16">
    <FormError issues={setupRefusalMessage(page.url, { closed: true })} focusOnShow />
    <Button class="w-full" size="lg" href={signInAddress("/setup")}>Go to sign in</Button>
  </div>
</SetupChrome>
