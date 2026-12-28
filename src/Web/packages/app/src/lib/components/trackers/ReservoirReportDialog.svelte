<script lang="ts">
  import { tick } from "svelte";
  import { randomUUID } from "#lib/utils/index.js";
  import { utcOffsetAt } from "#lib/utils/timezone.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import Droplet from "@lucide/svelte/icons/droplet";
  import { toast } from "svelte-sonner";
  import { useToastSubmission } from "#lib/forms/index.js";
  import { create as createReservoirReport } from "#lib/api/generated/reservoirReports.generated.remote.js";
  import { ReservoirReportKind } from "#lib/api/index.js";

  interface ReservoirReportDialogProps {
    open: boolean;
    /** Preselected kind when opening (e.g. "Fill" from a reservoir tracker row). */
    defaultKind?: ReservoirReportKind;
    onClose?: () => void;
    onReported?: () => void;
  }

  let {
    open = $bindable(false),
    defaultKind = ReservoirReportKind.Reading,
    onClose,
    onReported,
  }: ReservoirReportDialogProps = $props();

  let kind = $state<ReservoirReportKind>(ReservoirReportKind.Reading);
  let units = $state<number | undefined>(undefined);
  let observedAt = $state("");
  /** The id of the report, kept so that a second try after a lost answer stores no second one. */
  let recordId = randomUUID();
  let attempted = false;
  const submission = useToastSubmission("Failed to record reservoir value");

  const kindLabels: Record<ReservoirReportKind, string> = {
    Reading: "Current level",
    Fill: "Fresh fill",
  };

  // Format date for datetime-local input (YYYY-MM-DDTHH:mm)
  function formatDateTimeLocal(date: Date): string {
    const pad = (n: number) => n.toString().padStart(2, "0");
    return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`;
  }

  // Reset form when dialog opens
  $effect(() => {
    if (open) {
      kind = defaultKind;
      units = undefined;
      recordId = randomUUID();
      attempted = false;
      observedAt = formatDateTimeLocal(new Date());
    }
  });

  async function handleSubmit() {
    if (!units || units <= 0) return;
    await submission.run(async () => {
      const isRepeat = attempted;
      attempted = true;
      await createReservoirReport({
        recordId,
        isRepeat,
        units,
        kind,
        timestamp: observedAt ? new Date(observedAt).toISOString() : undefined,
        utcOffset: utcOffsetAt(observedAt ? new Date(observedAt).getTime() : Date.now()),
        app: "Nocturne",
      });
      toast.success(
        kind === ReservoirReportKind.Fill
          ? `Fill of ${units}U recorded`
          : `Reservoir level of ${units}U recorded`
      );
      open = false;
      await tick();
      onReported?.();
    });
  }

  function handleClose() {
    open = false;
    onClose?.();
  }
</script>

<Dialog.Root bind:open>
  <Dialog.Content>
    <Dialog.Header>
      <Dialog.Title>Record reservoir value</Dialog.Title>
      <Dialog.Description>
        Enter the units shown on your pump, or the amount you just filled into a fresh reservoir or
        pod. A fill also resets the reservoir age.
      </Dialog.Description>
    </Dialog.Header>
    <div class="space-y-4 py-4">
      <div class="space-y-2">
        <Label for="reportKind">Type</Label>
        <Select.Root type="single" bind:value={kind}>
          <Select.Trigger id="reportKind">
            {kindLabels[kind]}
          </Select.Trigger>
          <Select.Content>
            <Select.Item value={ReservoirReportKind.Reading} label={kindLabels.Reading} />
            <Select.Item value={ReservoirReportKind.Fill} label={kindLabels.Fill} />
          </Select.Content>
        </Select.Root>
      </div>
      <div class="space-y-2">
        <Label for="reservoirUnits">Units</Label>
        <Input
          id="reservoirUnits"
          type="number"
          inputmode="decimal"
          min="0.5"
          max="1000"
          step="0.5"
          placeholder={kind === ReservoirReportKind.Fill ? "For example, 85" : "For example, 62"}
          bind:value={units}
        />
      </div>
      <div class="space-y-2">
        <Label for="observedAt">Observed at</Label>
        <Input id="observedAt" type="datetime-local" bind:value={observedAt} />
      </div>
    </div>
    <Dialog.Footer>
      <Button variant="outline" onclick={handleClose} disabled={submission.busy}>Cancel</Button>
      <Button onclick={handleSubmit} disabled={submission.busy || !units || units <= 0}>
        <Droplet class="h-4 w-4 mr-2" />
        Record
      </Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
