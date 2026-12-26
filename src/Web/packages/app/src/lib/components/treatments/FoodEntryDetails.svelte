<script lang="ts">
  import type { TreatmentFood } from "#lib/api/index.js";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    food: TreatmentFood;
    class?: string;
  }

  let { food, class: className = "" }: Props = $props();

  const details = $derived.by(() => {
    const parts: string[] = [];

    // Only show portions if > 0
    if (food.portions) {
      parts.push(plural(food.portions, ["# portion", "# portions"]));
    }

    // Always show carbs
    parts.push(food.carbsUnknown ? "Carbs unknown" : `${food.carbs}g carbs`);

    // Show time offset if present
    if (food.timeOffsetMinutes) {
      const sign = food.timeOffsetMinutes > 0 ? "+" : "";
      parts.push(`${sign}${food.timeOffsetMinutes} min`);
    }

    // Without a food name the note is the title
    if (food.note && food.foodName) {
      parts.push(food.note);
    }

    return parts.join(" • ");
  });
</script>

<span class={className}>{details}</span>
