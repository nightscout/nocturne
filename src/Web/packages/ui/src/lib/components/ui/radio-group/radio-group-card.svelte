<script lang="ts">
  import { RadioGroup as RadioGroupPrimitive } from "bits-ui";
  import { cn } from "../../../utils";

  let {
    ref = $bindable(null),
    class: className,
    ...restProps
  }: RadioGroupPrimitive.ItemProps = $props();
</script>

<RadioGroupPrimitive.Item
  bind:ref
  data-slot="radio-group-card"
  class={cn(
    "relative flex flex-col items-start gap-2 rounded-lg border-2 border-border p-4 text-left focus-visible:outline-hidden transition-colors hover:bg-accent/50 focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring disabled:cursor-not-allowed disabled:opacity-50 data-[state=checked]:border-primary data-[state=checked]:bg-accent/30 forced-colors:data-[state=checked]:border-4 forced-colors:data-[state=checked]:border-system-highlight forced-colors:data-[state=checked]:p-3.5",
    className
  )}
  {...restProps}
/>
