<script lang="ts">
  import * as Alert from "#lib/components/ui/alert/index.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import * as RadioGroup from "#lib/components/ui/radio-group/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import Info from "@lucide/svelte/icons/info";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { copyProfile } from "#lib/api/generated/profiles.generated.remote.js";
  import type { ProfileOrigin } from "#lib/api/index.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { formatLongDate } from "#lib/utils/formatting.js";

  interface Props {
    open?: boolean;
    /** The profile to copy */
    profileName: string;
    displayName: string;
    /** The names in use, which the copy cannot have */
    profileNames: readonly string[];
    /**
     * The uploaded profile whose recent update keeps the copy from becoming the default, if there
     * is one
     */
    blockedBy?: ProfileOrigin;
    oncopied: (name: string) => void | Promise<void>;
  }

  let {
    open = $bindable(false),
    profileName,
    displayName,
    profileNames,
    blockedBy,
    oncopied,
  }: Props = $props();

  const taken = $derived(new Set(profileNames.map((name) => name.toLowerCase())));

  function unusedName(): string {
    const base = "My profile";
    if (!taken.has(base.toLowerCase())) return base;
    let number = 2;
    while (taken.has(`${base} ${number}`.toLowerCase())) number += 1;
    return `${base} ${number}`;
  }

  let typedName = $state<string | undefined>(undefined);
  const name = $derived(typedName ?? unusedName());
  let becomesDefault = $state(true);
  let saving = $state(false);
  let error = $state<string | null>(null);

  const nameError = $derived.by(() => {
    if (name.trim() === "") return "Enter a name.";
    if (taken.has(name.trim().toLowerCase())) return "Another profile has this name.";
    return null;
  });

  function reset() {
    typedName = undefined;
    becomesDefault = true;
    error = null;
  }

  async function submit() {
    if (nameError || saving) return;
    saving = true;
    error = null;
    const newName = name.trim();
    try {
      await copyProfile({
        profileName,
        newName,
        makeDefault: blockedBy === undefined && becomesDefault,
      });
      open = false;
      reset();
      await oncopied(newName);
    } catch (err) {
      error = describeSubmitError(err, "We could not copy the profile.");
    } finally {
      saving = false;
    }
  }
</script>

<Dialog.Root
  bind:open
  onOpenChange={(next: boolean) => {
    if (!next) reset();
  }}
>
  <Dialog.Content class="sm:max-w-md">
    <Dialog.Header>
      <Dialog.Title>Copy {displayName} to your own profile</Dialog.Title>
      <Dialog.Description>
        The copy starts with the current values of {displayName}. You can change them in Nocturne.
        {displayName} does not change.
      </Dialog.Description>
    </Dialog.Header>

    <div class="grid gap-4">
      <div class="grid gap-2">
        <Label for="copy-profile-name">Name of the copy</Label>
        <Input
          id="copy-profile-name"
          maxlength={100}
          bind:value={() => name, (next) => (typedName = next)}
          aria-invalid={nameError !== null}
        />
        {#if nameError}
          <p class="text-xs text-destructive">{nameError}</p>
        {/if}
      </div>

      {#if blockedBy}
        <Alert.Root variant="info" data-testid="copy-not-default">
          <Info class="h-4 w-4" />
          <Alert.Title>The copy does not become the default profile</Alert.Title>
          <Alert.Description>
            {#if blockedBy.lastUpdate}
              {blockedBy.displayName} had an update on {formatLongDate(blockedBy.lastUpdate)}.
            {/if}
            An app that sent an update in the last 30 days can still dose with its own profile.
            Nocturne must calculate with the same values as the app.
          </Alert.Description>
        </Alert.Root>
      {:else}
        <fieldset class="grid gap-2">
          <legend class="mb-2 text-sm font-medium">Use the copy as the default profile?</legend>
          <RadioGroup.Root
            value={becomesDefault ? "yes" : "no"}
            onValueChange={(value: string) => (becomesDefault = value === "yes")}
          >
            <div class="flex items-center gap-2">
              <RadioGroup.Item value="yes" id="copy-default-yes" />
              <Label for="copy-default-yes">Yes, calculate with the copy from now</Label>
            </div>
            <div class="flex items-center gap-2">
              <RadioGroup.Item value="no" id="copy-default-no" />
              <Label for="copy-default-no">No, keep the current default profile</Label>
            </div>
          </RadioGroup.Root>
          <p class="text-xs text-muted-foreground">
            A profile switch that runs now keeps its own values until it ends.
          </p>
        </fieldset>
      {/if}

      <Alert.Root variant="warning">
        <TriangleAlert class="h-4 w-4" />
        <Alert.Description>
          Other apps can read this profile. An app that imports its settings from Nocturne can dose
          with these values.
        </Alert.Description>
      </Alert.Root>

      {#if error}
        <p class="text-sm text-destructive" role="alert">{error}</p>
      {/if}
    </div>

    <Dialog.Footer>
      <Button variant="outline" disabled={saving} onclick={() => ((open = false), reset())}>
        Cancel
      </Button>
      <Button disabled={saving || nameError !== null} onclick={submit}>
        {saving ? "Copying..." : "Copy profile"}
      </Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
