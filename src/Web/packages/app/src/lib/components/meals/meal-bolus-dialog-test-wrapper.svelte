<script lang="ts">
  // Test-only wrapper: puts a realtime store in context above the dialog.
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import type { MealEvent } from "#lib/api/index.js";
  import MealBolusDialog from "./MealBolusDialog.svelte";

  let {
    meal,
    onstore,
    onSave,
    open = true,
  }: {
    meal: MealEvent;
    onstore: (store: RealtimeStore) => void;
    onSave: () => void;
    open?: boolean;
  } = $props();

  // Read once, deliberately: the test hands the callback in at mount.
  // svelte-ignore state_referenced_locally
  onstore(createTestRealtimeStore());
</script>

<MealBolusDialog {open} onOpenChange={() => {}} {meal} {onSave} />
