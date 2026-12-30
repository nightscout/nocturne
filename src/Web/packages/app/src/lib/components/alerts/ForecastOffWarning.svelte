<script lang="ts">
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { untrack } from "svelte";
  import { Debounced } from "runed";
  import { AlertForecastUse } from "@nocturne/api-client";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { getPredictionStatus } from "#lib/api/predictions.remote.js";
  import { classifyForecastUse } from "#lib/api/generated/alertRules.generated.remote.js";
  import ForecastOffNote from "#lib/components/shared/ForecastOffNote.svelte";
  import { activeProfileManager } from "#lib/utils/profile-manager.svelte.js";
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

  // Held while this is shown: when every object of a query is garbage collected, Kit drops the query,
  // and an answer that comes later reaches nobody.
  const status = getPredictionStatus({});
  // The server says which setting the forecast lacks; null while it runs or is not set up.
  const missing = $derived(status.current?.missingSetting ?? null);

  const tree = $derived(warning.inline ? null : JSON.stringify(stripEditorFields(warning.node)));
  // One question once the person stops editing, not one per keystroke.
  const settled = new Debounced(() => tree, 400);

  let use = $state<AlertForecastUse>(AlertForecastUse.None);
  let asked = 0;

  $effect(() => {
    const condition = settled.current;
    if (condition === null || !missing) {
      asked++;
      use = AlertForecastUse.None;
      return;
    }
    const ask = ++asked;
    // Untracked for the reason CustomReportQuery gives.
    void untrack(() => classifyForecastUse({ condition: JSON.parse(condition) })).then(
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
    <ForecastOffNote
      setting={missing}
      profileManager={activeProfileManager}
      class="w-full text-xs text-severity-warn"
    />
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
        <ForecastOffNote setting={missing} profileManager={activeProfileManager} />
      </Alert.Description>
    </Alert.Root>
  {/if}
{/if}
