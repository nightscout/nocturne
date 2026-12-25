<script lang="ts">
  import { DeviceEventType, type LegacyConsumableKind } from "../enums.js";
  import { renewalIcons } from "./renewal-icons.js";
  import SensorIcon from "./SensorIcon.svelte";
  import CircleQuestionMark from "@lucide/svelte/icons/circle-question-mark";

  interface Props {
    eventType?: string;
    renewal?: LegacyConsumableKind;
    class?: string;
    size?: number;
    strokeWidth?: number;
    color?: string;
  }

  let {
    eventType,
    renewal,
    class: className = "",
    size = 16,
    strokeWidth = 2,
    color,
  }: Props = $props();

  const Icon = $derived(
    renewal
      ? renewalIcons[renewal]
      : eventType === DeviceEventType.Unknown
        ? CircleQuestionMark
        : SensorIcon
  );
</script>

<Icon class={className} {size} {strokeWidth} {color} />
