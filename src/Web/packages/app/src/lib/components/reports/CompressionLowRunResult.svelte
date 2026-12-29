<script lang="ts">
  import {
    NightNotJudgedReason,
    type DetectionResult,
    type NightsNotJudged,
  } from "#lib/api/index.js";
  import { missingSettingLabels } from "#lib/utils/missing-therapy-setting.svelte.js";
  import { plural } from "#lib/utils/plural.js";

  let { result }: { result: DetectionResult } = $props();

  function whyNot({ reason, nights = 0, missingSettings = [] }: NightsNotJudged): string {
    switch (reason) {
      case NightNotJudgedReason.DetectionOff:
        return plural(nights, [
          "# night not checked: detection is off.",
          "# nights not checked: detection is off.",
        ]);
      case NightNotJudgedReason.HasSuggestions:
        return plural(nights, [
          "# night not checked again: it already has suggestions.",
          "# nights not checked again: they already have suggestions.",
        ]);
      case NightNotJudgedReason.TooFewReadings:
        return plural(nights, [
          "# night not checked: it has too few readings.",
          "# nights not checked: they have too few readings.",
        ]);
      case NightNotJudgedReason.MissingSettings: {
        const settings = missingSettingLabels(missingSettings);
        return `${plural(nights, [
          "# night has a low that could not be checked.",
          "# nights have a low that could not be checked.",
        ])} ${settings}.`;
      }
      default:
        return "";
    }
  }
</script>

<div class="text-sm text-muted-foreground" role="status">
  <p>
    {plural(result.totalSuggestionsCreated ?? 0, [
      "# compression low found",
      "# compression lows found",
    ])}
    {plural(result.nightsProcessed ?? 0, ["in # night.", "in # nights."])}
  </p>
  {#each result.notJudged ?? [] as skipped (skipped.reason)}
    <p>{whyNot(skipped)}</p>
  {/each}
</div>
