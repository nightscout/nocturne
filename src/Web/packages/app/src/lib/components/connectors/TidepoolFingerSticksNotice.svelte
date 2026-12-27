<script lang="ts">
  import * as Alert from "#lib/components/ui/alert/index.js";
  import Droplet from "@lucide/svelte/icons/droplet";
</script>

<Alert.Root data-testid="tidepool-finger-sticks">
  <Droplet class="h-4 w-4" />
  <Alert.Title>Glucose alerts need a sensor</Alert.Title>
  <Alert.Description>
    <p>
      Nocturne stores finger sticks from Tidepool as BG checks, not as sensor readings. Glucose
      alerts and time in range use only sensor readings, so they do not work without a sensor. The
      "Sync manual BG" setting controls the finger sticks.
    </p>
  </Alert.Description>
</Alert.Root>
