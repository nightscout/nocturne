<script lang="ts">
  import Phone from "@lucide/svelte/icons/phone";
  import Mail from "@lucide/svelte/icons/mail";
  import AlertCircle from "@lucide/svelte/icons/circle-alert";
  import { Button } from "#lib/components/ui/button/index.js";
  import { heldModal } from "#lib/utils/held-modal.js";
  import type {
    AlarmProfileConfiguration,
    EmergencyContactConfig,
  } from "#lib/api/index.js";

  interface Props {
    profile: AlarmProfileConfiguration;
    contacts: EmergencyContactConfig[];
    onClose: () => void;
  }

  let { profile, contacts, onClose }: Props = $props();
</script>

<dialog
  {@attach heldModal}
  oncancel={(e) => e.preventDefault()}
  aria-labelledby="emergency-contacts-title"
  class="m-0 hidden open:flex h-dvh max-h-none w-screen max-w-none flex-col items-center justify-center border-0 bg-background p-6 text-foreground animate-in zoom-in-95 duration-300"
>
  <div class="max-w-2xl w-full space-y-8 text-center">
    <div class="space-y-4">
      <div
        class="flex items-center justify-center gap-3 text-destructive animate-pulse"
      >
        <AlertCircle class="h-12 w-12" />
        <h1
          id="emergency-contacts-title"
          tabindex="-1"
          class="text-4xl font-black uppercase tracking-wider outline-none"
        >
          Emergency contacts
        </h1>
        <AlertCircle class="h-12 w-12" />
      </div>

      <p class="text-2xl font-medium leading-relaxed max-w-xl mx-auto">
        {profile.visual?.emergencyInstructions ||
          "Contact one of the following people immediately."}
      </p>
    </div>

    <div class="grid gap-4 sm:grid-cols-2">
      {#each contacts as contact, i (i)}
        <div
          class="bg-muted p-6 rounded-xl flex flex-col gap-4 text-left shadow-lg border-2 border-border/50"
        >
          <div class="space-y-1">
            <span
              class="text-xs font-bold uppercase tracking-wider text-muted-foreground"
            >
              Contact name
            </span>
            <p class="text-2xl font-bold">{contact.name}</p>
          </div>

          <div class="grid gap-3">
            {#if contact.phone}
              <Button
                variant="default"
                size="xl"
                class="w-full justify-start"
                href="tel:{contact.phone}"
              >
                <Phone class="h-6 w-6 mr-3" />
                {contact.phone}
              </Button>
            {/if}
            {#if contact.email}
              <Button
                variant="secondary"
                size="xl"
                class="w-full justify-start"
                href="mailto:{contact.email}"
              >
                <Mail class="h-6 w-6 mr-3" />
                {contact.email}
              </Button>
            {/if}
          </div>
        </div>
      {/each}
    </div>

    <Button variant="ghost" size="lg" class="mt-8" onclick={onClose}>
      Close emergency view
    </Button>
  </div>
</dialog>
