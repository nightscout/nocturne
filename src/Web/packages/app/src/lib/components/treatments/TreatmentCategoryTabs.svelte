<script lang="ts">
  import { Badge } from "#lib/components/ui/badge/index.js";
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import type { LogCategoryFilter, LogCategoryId } from "#lib/constants/entry-categories.js";
  import { entryCategoryName } from "#lib/constants/entry-category-labels.svelte.js";
  import { LOG_CATEGORIES } from "#lib/constants/entry-categories.js";
  import Syringe from "@lucide/svelte/icons/syringe";
  import Utensils from "@lucide/svelte/icons/utensils";
  import Droplet from "@lucide/svelte/icons/droplet";
  import FileText from "@lucide/svelte/icons/file-text";
  import Smartphone from "@lucide/svelte/icons/smartphone";
  import SlidersHorizontal from "@lucide/svelte/icons/sliders-horizontal";
  import Target from "@lucide/svelte/icons/target";
  import List from "@lucide/svelte/icons/list";

  interface Props {
    activeCategory: LogCategoryFilter;
    categoryCounts: Record<LogCategoryFilter, number>;
    /** The categories the viewer's access leaves out, which have no count to show. */
    withheld?: readonly LogCategoryId[];
    onChange: (category: LogCategoryFilter) => void;
  }

  let { activeCategory, categoryCounts, withheld = [], onChange }: Props = $props();

  const categoryIcons = {
    bolus: Syringe,
    carbs: Utensils,
    bgCheck: Droplet,
    note: FileText,
    deviceEvent: Smartphone,
    basalInjection: Syringe,
    override: SlidersHorizontal,
    temporaryTarget: Target,
  } as const;

  function toCategory(value: string): LogCategoryFilter | undefined {
    if (value === "all") return "all";
    return Object.values(LOG_CATEGORIES).find((cat) => cat.id === value)?.id;
  }
</script>

<Tabs.Root
  value={activeCategory}
  onValueChange={(v: string) => {
    const category = toCategory(v);
    if (category) onChange(category);
  }}
>
  <Tabs.List variant="tiles">
    <Tabs.Trigger value="all">
      <List class="h-5 w-5" />
      <span class="text-xs font-medium">All</span>
      <Badge variant="secondary" size="sm">
        {categoryCounts.all}
      </Badge>
    </Tabs.Trigger>

    {#each Object.values(LOG_CATEGORIES) as cat (cat.id)}
      {@const Icon = categoryIcons[cat.id]}
      <Tabs.Trigger value={cat.id}>
        <Icon class="h-5 w-5 {cat.colorClass}" />
        <span class="text-center text-xs leading-tight font-medium">
          {entryCategoryName(cat.id)}
        </span>
        {#if !withheld.includes(cat.id)}
          <Badge variant="secondary" size="sm">
            {categoryCounts[cat.id]}
          </Badge>
        {/if}
      </Tabs.Trigger>
    {/each}
  </Tabs.List>
</Tabs.Root>
