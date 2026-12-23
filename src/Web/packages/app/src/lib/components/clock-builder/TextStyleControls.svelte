<script lang="ts">
  import { wholePercent } from "#lib/utils/formatting.js";
  import { oneOfOr } from "#lib/utils/type-guards.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Slider } from "#lib/components/ui/slider/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import Plus from "@lucide/svelte/icons/plus";
  import X from "@lucide/svelte/icons/x";
  import {
    COLOR_VALUES,
    CUSTOM_COLOR_OPTION,
    DEFAULT_ELEMENT_COLOR,
    elementInfo,
    FONT_VALUES,
    FONT_WEIGHT_VALUES,
    type InternalElement,
  } from "#lib/clock-builder/index.js";
  import { colorLabel, fontLabel, fontWeightLabel } from "#lib/clock-builder/labels.svelte.js";
  import type { ClockElement } from "#lib/api/index.js";

  interface Props {
    element: InternalElement;
    onUpdateStyle: (styleUpdates: Record<string, unknown>) => void;
    onUpdateElement: (updates: Partial<ClockElement>) => void;
    onUpdateCustomStyle: (key: string, value: string) => void;
    onRemoveCustomStyle: (key: string) => void;
  }

  let { element, onUpdateStyle, onUpdateElement, onUpdateCustomStyle, onRemoveCustomStyle }: Props =
    $props();

  const uid = $props.id();
  const info = $derived(elementInfo(element.type));

  const colorOption = $derived(
    COLOR_VALUES.find((v) => v === element.style?.color) ?? CUSTOM_COLOR_OPTION
  );
  const customColor = $derived(
    colorOption === CUSTOM_COLOR_OPTION
      ? (element.style?.color ?? DEFAULT_ELEMENT_COLOR)
      : DEFAULT_ELEMENT_COLOR
  );
</script>

<Separator class="my-4" />
<div class="space-y-4">
  <h5 class="text-sm font-medium">Text style</h5>

  <div class="space-y-2">
    <p class="text-sm font-medium" aria-hidden="true">
      Size: {element.size || info?.defaultSize || 20}
    </p>
    <Slider
      thumbLabels={["Size"]}
      type="single"
      value={element.size || info?.defaultSize || 20}
      onValueChange={(v: number) => onUpdateElement({ size: v })}
      min={info?.minSize ?? 10}
      max={info?.maxSize ?? 100}
      step={1}
    />
  </div>

  <div class="space-y-2">
    <Label for="{uid}-font">Font</Label>
    <Select.Root
      type="single"
      value={element.style?.font || "system"}
      onValueChange={(v) => onUpdateStyle({ font: v })}
    >
      <Select.Trigger id="{uid}-font">
        {fontLabel(oneOfOr(FONT_VALUES, element.style?.font, "system"))}
      </Select.Trigger>
      <Select.Content>
        {#each FONT_VALUES as value (value)}
          <Select.Item {value}>{fontLabel(value)}</Select.Item>
        {/each}
      </Select.Content>
    </Select.Root>
  </div>

  <div class="space-y-2">
    <Label for="{uid}-weight">Weight</Label>
    <Select.Root
      type="single"
      value={element.style?.fontWeight || "medium"}
      onValueChange={(v) => onUpdateStyle({ fontWeight: v })}
    >
      <Select.Trigger id="{uid}-weight">
        {fontWeightLabel(oneOfOr(FONT_WEIGHT_VALUES, element.style?.fontWeight, "medium"))}
      </Select.Trigger>
      <Select.Content>
        {#each FONT_WEIGHT_VALUES as value (value)}
          <Select.Item {value}>{fontWeightLabel(value)}</Select.Item>
        {/each}
      </Select.Content>
    </Select.Root>
  </div>

  <div class="space-y-2">
    <Label for="{uid}-color">Color</Label>
    <Select.Root
      type="single"
      value={colorOption}
      onValueChange={(v) =>
        onUpdateStyle({
          color: v === CUSTOM_COLOR_OPTION ? customColor : v,
        })
      }
    >
      <Select.Trigger id="{uid}-color">
        {colorLabel(colorOption)}
      </Select.Trigger>
      <Select.Content>
        {#each COLOR_VALUES as value (value)}
          <Select.Item {value}>{colorLabel(value)}</Select.Item>
        {/each}
      </Select.Content>
    </Select.Root>
    {#if colorOption === CUSTOM_COLOR_OPTION}
      <div class="flex min-w-0 gap-2">
        <!-- eslint-disable-next-line no-restricted-syntax -- native colour picker -->
        <input
          type="color"
          aria-label="Custom color"
          value={customColor}
          oninput={(e) =>
            onUpdateStyle({
              color: e.currentTarget.value,
            })
          }
          class="h-9 w-12 shrink-0 cursor-pointer rounded border"
        />
        <Input
          type="text"
          aria-label="Custom color code"
          value={customColor}
          oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
            onUpdateStyle({
              color: e.currentTarget.value,
            })
          }
          placeholder={DEFAULT_ELEMENT_COLOR}
          class="min-w-0 flex-1"
        />
      </div>
    {/if}
  </div>

  <div class="space-y-2">
    <p class="text-sm font-medium" aria-hidden="true">
      Opacity: {wholePercent((element.style?.opacity ?? 1.0) * 100)}
    </p>
    <Slider
      thumbLabels={["Opacity"]}
      type="single"
      value={Math.round((element.style?.opacity ?? 1.0) * 100)}
      onValueChange={(v: number) => onUpdateStyle({ opacity: v / 100 })}
      min={10}
      max={100}
      step={5}
    />
  </div>

  <!-- Custom CSS Properties -->
  <Separator />
  <div class="space-y-2">
    <p class="text-sm font-medium">Custom CSS</p>
    <p class="text-xs text-muted-foreground">
      Add CSS properties, for example text-shadow or letter-spacing. If a value has an address, each
      screen loads it, and its host can see the IP address of each person who opens the clock.
    </p>

    {#if element.style?.custom}
      {#each Object.entries(element.style.custom) as [key, value] (key)}
        <div class="flex min-w-0 items-center gap-2">
          <Input
            type="text"
            value={key}
            oninput={(e: Event & { currentTarget: HTMLInputElement }) => {
              const newKey = e.currentTarget.value;
              if (newKey && newKey !== key) {
                onRemoveCustomStyle(key);
                onUpdateCustomStyle(newKey, value);
              }
            }}
            placeholder={/* @wc-include */ "property"}
            aria-label="CSS property"
            class="min-w-0 flex-1"
          />
          <Input
            type="text"
            {value}
            oninput={(e: Event & { currentTarget: HTMLInputElement }) =>
              onUpdateCustomStyle(key, e.currentTarget.value)
            }
            placeholder={/* @wc-include */ "value"}
            aria-label="CSS value"
            class="min-w-0 flex-1"
          />
          <Button
            variant="ghost"
            size="icon"
            class="shrink-0"
            onclick={() => onRemoveCustomStyle(key)}
            aria-label="Remove CSS property"
          >
            <X class="size-4" />
          </Button>
        </div>
      {/each}
    {/if}

    <div class="flex min-w-0 gap-2">
      <Input
        type="text"
        placeholder={/* @wc-include */ "property"}
        id="new-css-prop-{element._id}"
        aria-label="New CSS property"
        class="min-w-0 flex-1"
      />
      <Input
        type="text"
        placeholder={/* @wc-include */ "value"}
        id="new-css-val-{element._id}"
        aria-label="New CSS value"
        class="min-w-0 flex-1"
      />
      <Button
        variant="outline"
        size="icon"
        aria-label="Add CSS property"
        onclick={() => {
          const propInput = document.getElementById(`new-css-prop-${element._id}`);
          const valInput = document.getElementById(`new-css-val-${element._id}`);
          if (
            propInput instanceof HTMLInputElement &&
            valInput instanceof HTMLInputElement &&
            propInput.value &&
            valInput.value
          ) {
            onUpdateCustomStyle(propInput.value, valInput.value);
            propInput.value = "";
            valInput.value = "";
          }
        }}
      >
        <Plus class="size-4" />
      </Button>
    </div>
  </div>
</div>
