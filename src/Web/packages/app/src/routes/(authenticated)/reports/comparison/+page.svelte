<script lang="ts">
  import { getReportsToday } from "#lib/api/reports.remote.js";
  import { documentAnswers } from "#lib/reports/document-answers.svelte.js";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import ComparisonReport from "./ComparisonReport.svelte";

  const readToday = documentAnswers().over("getReportsToday", () => getReportsToday());
  const today = contextResource(() => readToday({}), {
    errorTitle: "Error loading comparison",
  });
</script>

{#if today.current}
  <ComparisonReport today={today.current} />
{/if}
