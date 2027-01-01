<!--
  The pages of a team a manager moves between. Each is its own address, so a tab can be linked to and
  survives a reload; the styling is ReportPageSwitcher's.
-->
<script lang="ts">
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { cn } from "#lib/utils/index.js";
  import type { TeamDetail } from "@nocturne/api-client";

  interface Props {
    teamId: string;
    team: TeamDetail;
  }

  let { teamId, team }: Props = $props();

  const tabs = $derived([
    {
      label: "Staff",
      route: "/(authenticated)/people/teams/[teamId]" as const,
      count: (team.staff ?? []).filter((s) => !s.hasEnded).length,
      current: page.route.id === "/(authenticated)/people/teams/[teamId]",
    },
    {
      label: "People",
      route: "/(authenticated)/people/teams/[teamId]/people" as const,
      count: (team.sites ?? []).filter((s) => !s.hasEnded).length,
      current: page.route.id === "/(authenticated)/people/teams/[teamId]/people",
    },
    {
      label: "Groups",
      route: "/(authenticated)/people/teams/[teamId]/groups" as const,
      count: (team.groups ?? []).length,
      current: page.route.id?.startsWith("/(authenticated)/people/teams/[teamId]/groups") ?? false,
    },
  ]);
</script>

<nav aria-label="Team" class="flex flex-wrap gap-1 border-b pb-2" data-testid="team-tabs">
  {#each tabs as tab (tab.label)}
    <a
      href={resolve(tab.route, { teamId })}
      aria-current={tab.current ? "page" : undefined}
      class={cn(
        "inline-flex items-center gap-2 rounded-md px-3 py-1.5 text-sm font-medium whitespace-nowrap text-muted-foreground transition-colors hover:bg-muted hover:text-foreground pointer-coarse:min-h-11",
        tab.current && "bg-muted text-foreground system-mark"
      )}
    >
      {tab.label}
      <span class="text-xs tabular-nums text-muted-foreground">{tab.count}</span>
    </a>
  {/each}
</nav>
