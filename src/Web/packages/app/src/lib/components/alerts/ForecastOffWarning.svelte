<script lang="ts">
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { AlertForecastUse } from "@nocturne/api-client";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { getPredictionStatus } from "#lib/api/predictions.remote.js";
  import { classifyForecastUse } from "#lib/api/generated/alertRules.generated.remote.js";
  import ForecastOffNote from "#lib/components/shared/ForecastOffNote.svelte";
  import { stripEditorFields, type ConditionNode, type RulePurpose } from "./types";

  type Props =
    | {
        /** One line under a forecast condition. */
        inline: true;
      }
    | {
        inline?: false;
        /** The conditions the warning is over; the server says how much of them needs the forecast. */
        node: ConditionNode;
        purpose?: RulePurpose;
      };

  let warning: Props = $props();

  // The server says which setting the forecast lacks; null while it runs or is not set up.
  const missing = $derived(getPredictionStatus({}).current?.missingSetting ?? null);

  let use = $state<AlertForecastUse>(AlertForecastUse.None);
  let asked = 0;

  $effect(() => {
    if (warning.inline || !missing) {
      use = AlertForecastUse.None;
      return;
    }
    const condition = stripEditorFields(warning.node);
    const ask = ++asked;
    void classifyForecastUse({ condition }).then(
      (answer) => {
        if (ask === asked) use = answer.forecastUse ?? AlertForecastUse.None;
      },
      () => {
        if (ask === asked) use = AlertForecastUse.None;
      }
    );
  });
</script>

{#if missing}
  {#if warning.inline}
    <ForecastOffNote setting={missing} class="w-full text-xs text-severity-warn" />
  {:else if use !== AlertForecastUse.None}
    <Alert.Root variant="warning" data-testid="rule-forecast-off" data-forecast-use={use}>
      <TriangleAlert />
      <Alert.Description>
        <p>
          {#if use === AlertForecastUse.Partly}
            While the forecast is off, only the forecast conditions stop. The other conditions still
            work.
          {:else if (warning.purpose ?? "notify") === "notify"}
            This rule does not fire while the forecast is off.
          {:else}
            These conditions are not true while the forecast is off.
          {/if}
        </p>
        <ForecastOffNote setting={missing} />
      </Alert.Description>
    </Alert.Root>
  {/if}
{/if}
