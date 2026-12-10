<script lang="ts">
  import type { EmergencyContactConfig } from "#lib/api/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import Plus from "@lucide/svelte/icons/plus";

  interface Props {
    contacts: EmergencyContactConfig[];
    canWrite: boolean;
    saving: boolean;
    onChange: (contacts: EmergencyContactConfig[]) => Promise<boolean>;
  }

  let { contacts, canWrite, saving, onChange }: Props = $props();

  let editing = $state<{ id: string | null } | null>(null);
  let name = $state("");
  let phone = $state("");
  let email = $state("");
  let nameMissing = $state(false);

  function open(id: string | null) {
    const contact = contacts.find((c) => c.id === id);
    name = contact?.name ?? "";
    phone = contact?.phone ?? "";
    email = contact?.email ?? "";
    nameMissing = false;
    editing = { id };
  }

  async function submit() {
    if (!editing) return;
    if (name.trim() === "") {
      nameMissing = true;
      return;
    }
    const entered = {
      name: name.trim(),
      phone: phone.trim() === "" ? undefined : phone.trim(),
      email: email.trim() === "" ? undefined : email.trim(),
    };
    const id = editing.id;
    if (id !== null && !contacts.some((c) => c.id === id)) {
      editing = null;
      return;
    }
    const next =
      id === null
        ? [...contacts, { ...entered, enabled: true }]
        : contacts.map((contact) =>
            contact.id === id ? { ...contact, ...entered } : contact
          );
    if (await onChange(next)) editing = null;
  }
</script>

<Card>
  <CardHeader>
    <CardTitle>Emergency contacts</CardTitle>
    <CardDescription>
      The people the Emergency contacts button lists. A profile shows them only
      when its Show emergency contacts switch is on.
    </CardDescription>
  </CardHeader>
  <CardContent class="space-y-4">
    {#each contacts as contact, index (contact.id)}
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div class="min-w-0">
          <p class="font-medium truncate">{contact.name}</p>
          <p class="text-xs text-muted-foreground truncate">
            {[contact.phone, contact.email].filter(Boolean).join(" · ")}
          </p>
        </div>
        <div class="flex items-center gap-2">
          <Switch
            aria-label="Offer {contact.name}"
            checked={contact.enabled ?? true}
            disabled={!canWrite || saving || !!editing}
            onCheckedChange={(on: boolean) =>
              onChange(
                contacts.map((c, i) =>
                  i === index ? { ...c, enabled: on } : c
                )
              )}
          />
          {#if canWrite}
            {#if contact.id}
              <Button
                type="button"
                variant="outline"
                size="sm"
                disabled={saving}
                onclick={() => open(contact.id ?? null)}
                aria-label="Edit {contact.name}"
              >
                Edit
              </Button>
            {/if}
            <Button
              type="button"
              variant="outline"
              size="sm"
              disabled={saving || !!editing}
              onclick={() => onChange(contacts.filter((_, i) => i !== index))}
              aria-label="Remove {contact.name}"
            >
              Remove
            </Button>
          {/if}
        </div>
      </div>
    {:else}
      <p class="text-sm text-muted-foreground">
        There are no emergency contacts.
      </p>
    {/each}

    {#if editing}
      <form
        class="space-y-3 rounded-md border p-3"
        onsubmit={(e) => {
          e.preventDefault();
          void submit();
        }}
      >
        <div class="space-y-1">
          <Label for="contact-name">Name</Label>
          <Input
            id="contact-name"
            bind:value={name}
            aria-invalid={nameMissing}
          />
          {#if nameMissing}
            <p class="text-xs text-destructive">Enter a name.</p>
          {/if}
        </div>
        <div class="space-y-1">
          <Label for="contact-phone">Phone</Label>
          <Input id="contact-phone" type="tel" bind:value={phone} />
        </div>
        <div class="space-y-1">
          <Label for="contact-email">Email</Label>
          <Input id="contact-email" type="email" bind:value={email} />
        </div>
        <div class="flex gap-2">
          <Button type="submit" disabled={saving}>Save contact</Button>
          <Button
            type="button"
            variant="ghost"
            disabled={saving}
            onclick={() => (editing = null)}
          >
            Cancel
          </Button>
        </div>
      </form>
    {:else if canWrite}
      <Button type="button" variant="outline" onclick={() => open(null)}>
        <Plus class="h-4 w-4 mr-2" /> Add contact
      </Button>
    {/if}
  </CardContent>
</Card>
