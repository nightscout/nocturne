<script lang="ts">
  import * as alarmState from "#lib/stores/alarm-state.svelte.js";
  import AlarmActiveView from "./AlarmActiveView.svelte";
  import AlarmBanner from "./AlarmBanner.svelte";
  import EmergencyOverlay from "./EmergencyOverlay.svelte";

  const activeAlarm = $derived(alarmState.getActiveAlarm());
  const emergencyView = $derived(alarmState.getEmergencyView());
  const isFlashing = $derived(alarmState.getIsFlashing());
</script>

{#if emergencyView}
  <EmergencyOverlay
    profile={emergencyView.profile}
    contacts={emergencyView.contacts}
    onClose={alarmState.closeEmergencyContacts}
  />
{:else if activeAlarm}
  <AlarmActiveView
    event={activeAlarm.event}
    profile={activeAlarm.profile}
    {isFlashing}
    showEmergencyButton={activeAlarm.emergencyContacts.length > 0}
    onSnooze={alarmState.snooze}
    onDismiss={alarmState.dismiss}
    onEmergencyClick={alarmState.showEmergencyContacts}
  >
    <AlarmBanner />
  </AlarmActiveView>
{/if}
