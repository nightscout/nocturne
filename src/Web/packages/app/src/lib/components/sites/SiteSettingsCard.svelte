<!-- Which kinds of site the forms ask for, and how long a place rests after each. -->
<script lang="ts">
  import type { SiteKindSettings } from "#lib/api/index.js";
  import {
    getRunsWithoutSite,
    getSiteRotationSettings,
    getSiteZones,
    saveSiteRotationSettings,
  } from "#lib/api/generated/siteRotations.generated.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { toastSaved, useToastSubmission } from "#lib/forms/index.js";
  import { siteKindLabel } from "./site-labels.svelte";

  const MAX_REST_DAYS = 365;

  const id = $props.id();
  const settings = getSiteRotationSettings();
  const submission = useToastSubmission("Could not save the settings");

  /** The kinds a person changed here and did not save. */
  let changed = $state<Record<string, Partial<SiteKindSettings>>>({});
  const kinds = $derived(
    (settings.current?.kinds ?? []).map((kind) => ({ ...kind, ...changed[kind.kind!] }))
  );
  const isDirty = $derived(Object.keys(changed).length > 0);
  const isValid = $derived(
    kinds.every(
      ({ restDays }) => Number.isInteger(restDays) && restDays! >= 0 && restDays! <= MAX_REST_DAYS
    )
  );

  function change(kind: SiteKindSettings, value: Partial<SiteKindSettings>) {
    changed[kind.kind!] = { ...changed[kind.kind!], ...value };
  }

  async function save() {
    await submission.run(async () => {
      await saveSiteRotationSettings({
        kinds: kinds.map(({ kind, enabled, restDays }) => ({ kind, enabled, restDays })),
      }).updates(getSiteRotationSettings, getSiteZones, getRunsWithoutSite);
      changed = {};
      toastSaved("Settings saved");
    });
  }
</script>

<Card.Root data-testid="site-settings">
  <Card.Header>
    <Card.Title>What to record</Card.Title>
    <Card.Description>
      For each kind that is on, the forms ask where it went. A place rests after something comes out
      of it. Sites that an app sends always show here.
    </Card.Description>
  </Card.Header>
  <Card.Content class="space-y-4">
    {#if settings.error}
      <p class="text-sm text-destructive">
        {remoteErrorMessage(settings.error, "Could not load the settings.")}
      </p>
    {/if}
    {#each kinds as kind (kind.kind)}
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div class="flex items-center gap-3">
          <Switch
            id="{id}-{kind.kind}"
            checked={kind.enabled}
            onCheckedChange={(enabled) => change(kind, { enabled })}
          />
          <Label for="{id}-{kind.kind}">{siteKindLabel(kind.kind!)}</Label>
        </div>
        <div class="flex items-center gap-2">
          <Label for="{id}-{kind.kind}-rest" variant="muted">Rest in days</Label>
          <Input
            id="{id}-{kind.kind}-rest"
            type="number"
            min="0"
            max={MAX_REST_DAYS}
            step="1"
            class="w-24"
            value={kind.restDays}
            oninput={(event: Event & { currentTarget: HTMLInputElement }) =>
              change(kind, { restDays: event.currentTarget.valueAsNumber })
            }
          />
        </div>
      </div>
    {/each}
    {#if !isValid}
      <p class="text-sm text-destructive" role="alert">
        Enter a whole number of days from 0 to {MAX_REST_DAYS}.
      </p>
    {/if}
  </Card.Content>
  <Card.Footer>
    <Button onclick={save} disabled={!isDirty || !isValid || submission.busy}>Save</Button>
  </Card.Footer>
</Card.Root>
