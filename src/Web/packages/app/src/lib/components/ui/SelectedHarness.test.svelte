<script lang="ts">
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import * as RadioGroup from "#lib/components/ui/radio-group/index.js";
  import ChoiceCard from "#lib/components/wizard/ChoiceCard.svelte";

  let { on }: { on: boolean } = $props();

  const value = $derived(on ? "a" : "b");
</script>

<!-- One of each control that holds an answer, `on` or not. -->
<div class="grid w-150 grid-cols-3 items-start gap-5 p-5">
  <div><Checkbox data-testid="checkbox" aria-label="a" checked={on} /></div>
  <div><Switch data-testid="switch" aria-label="a" checked={on} /></div>
  <RadioGroup.Root {value}>
    <RadioGroup.Item data-testid="radio-group-item" value="a" aria-label="a" />
  </RadioGroup.Root>
  <RadioGroup.Root {value}>
    <RadioGroup.Card data-testid="radio-group-card" value="a">a</RadioGroup.Card>
  </RadioGroup.Root>
  <div data-testid="choice-card dot" data-within="[data-choice-dot]">
    <RadioGroup.Root {value}><ChoiceCard value="a">a</ChoiceCard></RadioGroup.Root>
  </div>
</div>
