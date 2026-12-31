<script lang="ts">
  import { AapsSettingsNotPermitted } from "@nocturne/api-client";
  import { dataTypePhrase } from "#lib/utils/data-type-labels.svelte.js";

  interface Props {
    /** The record types the token of a connector has no right to read. */
    types: string[] | undefined;
    /** Why the site a connector follows does not give it the settings of AAPS, if it does not. */
    aapsSettings?: AapsSettingsNotPermitted;
    /** Whether to say how to change that, which can take the right to change the address. */
    showSteps?: boolean;
    class?: string;
  }

  const { types = [], aapsSettings, showSteps = false, class: className = "" }: Props = $props();
</script>

{#each types as type (type)}
  <span class="block {className}">
    The token has no right to read {dataTypePhrase(type)}. Nocturne does not copy them.
  </span>
{/each}
{#if aapsSettings}
  <span class="block {className}">
    {#if aapsSettings === AapsSettingsNotPermitted.NoToken}
      Nightscout gives the settings of AAPS 4 only to an access token, and this connector has none.
    {:else if aapsSettings === AapsSettingsNotPermitted.TokenRefused}
      Nightscout does not accept the access token of this connector, so it does not give the
      settings of AAPS 4.
    {:else}
      The access token of this connector has no right to read the settings of AAPS 4.
    {/if}
    Without them, Nocturne cannot show the AAPS setup in the reports.
  </span>
  {#if showSteps}
    <span class="block {className}">
      {#if aapsSettings === AapsSettingsNotPermitted.NoToken}
        Open Admin Tools on your Nightscout site. Add a new subject with the role "readable" and
        copy its access token. In the settings of this connector, enter the full URL of the site
        again, with ?token= and the access token at the end. Do not change the API secret.
      {:else if aapsSettings === AapsSettingsNotPermitted.TokenRefused}
        Open Admin Tools on your Nightscout site and copy the access token of the subject for
        Nocturne. In the settings of this connector, replace the old access token.
      {:else}
        Open Admin Tools on your Nightscout site and add the role "readable" to the subject of this
        access token. Nocturne can take 6 hours to read the settings after that.
      {/if}
    </span>
  {/if}
{/if}
