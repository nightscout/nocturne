<script lang="ts">
  import { unnamedLabel } from "./alert-labels.svelte";
  import type {
    AlertRuleChannelResponse,
    AlertRuleResponse,
    AlertRuleSeverity,
  } from "@nocturne/api-client";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import { channelLabel } from "./channelText.svelte";
  import { findChannelMeta } from "./channelMeta";
  import { isDestinationWithheld, type ChannelDef } from "./types";

  interface Props {
    /** The ids of the rules this rule silences while it is open. */
    supersedes: string[];
    /** The tenant's other rules. */
    rules: AlertRuleResponse[];
    /** This rule's channels, as edited. */
    channels: ChannelDef[];
    /** This rule's severity, as edited. */
    severity: AlertRuleSeverity;
    /** The rules this rule cannot replace, as the server gives them: each replaces this rule. */
    blocked?: string[];
  }

  let { supersedes = $bindable(), rules, channels, severity, blocked = [] }: Props = $props();

  // The two lists come from one reader's queries, so either both have the destinations or neither.
  const key = (
    c: Pick<AlertRuleChannelResponse, "channelType" | "destination" | "sameDestinationId">
  ) =>
    isDestinationWithheld({ destination: c.destination })
      ? `same:${c.sameDestinationId}`
      : `${c.channelType ?? ""}:${c.destination ?? ""}`;

  const isMoreSevere = (rule: AlertRuleResponse) =>
    !(rule.supersededBySeverities ?? []).includes(severity);

  const own = $derived(new Set(channels.map(key)));

  // A silenced rule sends to none of its channels, so a channel this rule lacks gets nothing while it is open.
  const uncovered = $derived(
    rules
      .filter((r) => r.id && supersedes.includes(r.id) && !isMoreSevere(r))
      .map((r) => ({
        name: r.name ?? unnamedLabel(),
        channels: [
          ...new Set(
            (r.channels ?? [])
              .filter((c) => !own.has(key(c)))
              .map((c) => {
                const meta = findChannelMeta(c.channelType);
                return meta ? channelLabel(meta.type) : (c.channelType ?? "");
              })
          ),
        ],
      }))
      .filter((r) => r.channels.length > 0)
  );

  function toggle(id: string, on: boolean): void {
    supersedes = on ? [...supersedes, id] : supersedes.filter((s) => s !== id);
  }
</script>

<div class="space-y-3" data-testid="alert-supersedes">
  {#if rules.length === 0}
    <p class="text-sm text-muted-foreground">There are no other alerts.</p>
  {:else}
    <ul class="space-y-2">
      {#each rules as rule (rule.id)}
        {@const id = rule.id ?? ""}
        {@const isBlocked = blocked.includes(id)}
        {@const moreSevere = !isBlocked && isMoreSevere(rule)}
        {@const isChecked = supersedes.includes(id)}
        <li class="flex items-start gap-2">
          <Checkbox
            id="supersedes-{id}"
            checked={isChecked}
            disabled={isBlocked || (moreSevere && !isChecked)}
            aria-describedby={isBlocked || moreSevere ? `supersedes-${id}-blocked` : undefined}
            onCheckedChange={(c) => toggle(id, c === true)}
          />
          <div class="grid gap-0.5">
            <Label for="supersedes-{id}" variant="option">{rule.name ?? unnamedLabel()}</Label>
            {#if isBlocked}
              <p id="supersedes-{id}-blocked" class="text-xs text-muted-foreground">
                That alert already replaces this alert, directly or through other alerts.
              </p>
            {:else if moreSevere}
              <p id="supersedes-{id}-blocked" class="text-xs text-muted-foreground">
                That alert is more severe than this alert. This alert cannot replace it.
              </p>
            {/if}
          </div>
        </li>
      {/each}
    </ul>
  {/if}

  {#each uncovered as rule (rule.name)}
    <Alert.Root variant="warning" data-testid="alert-supersedes-channels">
      <TriangleAlert />
      <Alert.Description>
        While this alert is active, {rule.name} sends nothing. This alert does not use some of its
        channels: {rule.channels.join(", ")}.
      </Alert.Description>
    </Alert.Root>
  {/each}
</div>
