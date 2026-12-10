<script lang="ts">
  import { GlucoseProcessing } from "#lib/api/index.js";
  import { a1cLabel } from "#lib/utils/a1c-formatting.js";
  import { time } from "#lib/utils/formatting.js";
  import {
    getColorTheme,
    setColorTheme,
    glucoseRangePalette,
    setGlucoseRangePalette,
    type ColorTheme,
  } from "#lib/stores/appearance-store.svelte.js";
  import {
    glucoseUnits,
    energyUnit,
    getEnergyUnit,
    a1cName,
    a1cUnits,
    timeFormat,
    nightModeSchedule,
    setColorScheme,
    userPrefersMode,
    dashboardTopWidgets,
    dashboardRail,
    hiddenLegacyFallbacks,
    chartLineColorMode,
    chartLineColor,
    chartPointColorMode,
    chartPointColor,
    chartShowPoints,
    chartAreaMode,
    chartAreaOpacity,
    chartAlwaysShowPatterns,
    regionFormat,
    regionFormatLabel,
    REGION_FORMATS,
    type AreaMode,
    type ColorScheme,
    type RegionFormat,
  } from "#lib/stores/appearance-store.svelte.js";
  import { ENERGY_UNITS } from "@nocturne/ui/energy";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import TitleFaviconSettings from "#lib/components/settings/TitleFaviconSettings.svelte";
  import DashboardWidgetConfigurator from "#lib/components/settings/DashboardWidgetConfigurator.svelte";
  import DashboardRailConfigurator from "#lib/components/settings/DashboardRailConfigurator.svelte";
  import { TextureSwatch } from "@nocturne/charts/print";
  import LanguageSelector from "#lib/components/LanguageSelector.svelte";
  import CarbRatioFormatSelect from "#lib/components/settings/CarbRatioFormatSelect.svelte";
  import { updateLanguagePreference } from "#lib/api/user-preferences.remote.js";
  import {
    getPreference,
    setPreference,
    getSourceDefaults,
    setSourceDefaults,
  } from "#lib/api/generated/glucoseProcessingSettings.generated.remote.js";
  import GlucoseSourceDefaultsDialog from "#lib/components/settings/GlucoseSourceDefaultsDialog.svelte";
  import type { FeatureSettings } from "@nocturne/api-client";
  import { getUiSettings } from "#lib/api/ui-settings.remote.js";
  import { patchFeatureSettings } from "#lib/api/generated/uiSettings.generated.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { SETTINGS_LOAD_FAILED } from "#lib/api/ui-settings-messages.js";
  import { toast } from "svelte-sonner";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { Slider } from "#lib/components/ui/slider/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import * as RadioGroup from "#lib/components/ui/radio-group/index.js";
  import {
    Select,
    SelectContent,
    SelectItem,
    SelectTrigger,
  } from "#lib/components/ui/select/index.js";
  import { Label as FormLabel } from "#lib/components/ui/label/index.js";
  import Activity from "@lucide/svelte/icons/activity";
  import Palette from "@lucide/svelte/icons/palette";
  import Sun from "@lucide/svelte/icons/sun";
  import Moon from "@lucide/svelte/icons/moon";
  import Monitor from "@lucide/svelte/icons/monitor";
  import Clock from "@lucide/svelte/icons/clock";
  import Globe from "@lucide/svelte/icons/globe";
  import Languages from "@lucide/svelte/icons/languages";
  import AlertCircle from "@lucide/svelte/icons/circle-alert";
  import Timer from "@lucide/svelte/icons/timer";
  import Eye from "@lucide/svelte/icons/eye";
  import Paintbrush from "@lucide/svelte/icons/paintbrush";
  import { illustrations } from "#lib/stores/illustrations.svelte.js";
  import { PRESENTATIONS } from "water-ui";
  import SettingsPageSkeleton from "#lib/components/settings/SettingsPageSkeleton.svelte";
  import { browser } from "$app/env";
  import { resolve } from "$app/paths";
  import { WidgetId } from "@nocturne/api-client";
  import { page } from "$app/state";
  import { coachmark } from "@nocturne/coach";
  import { coachFor } from "#lib/coach-marks/copy.svelte.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { canChangeTenantSettings } from "#lib/authorization/tenant-settings.js";
  import ReadOnlyNotice from "#lib/components/settings/ReadOnlyNotice.svelte";
  import { plural } from "#lib/utils/plural.js";

  const realtimeStore = getRealtimeStore();

  // Dashboard widgets - use persisted state for immediate localStorage persistence
  function handleWidgetsChange(widgets: WidgetId[]) {
    dashboardTopWidgets.current = widgets;
  }

  // Theme state - reactive wrapper around store (color theme: nocturne/trio)
  let currentTheme = $state<ColorTheme>(getColorTheme());

  // Handle color theme change (Nocturne vs Trio) with runtime switching
  function handleThemeChange(theme: ColorTheme) {
    if (currentTheme === theme) return;
    setColorTheme(theme);
    currentTheme = theme;
  }

  // Reactive derived value for current color scheme (light/dark/system)
  const currentColorScheme = $derived<ColorScheme>(
    userPrefersMode.current ?? "system"
  );

  // Get browser timezone
  const browserTimezone = $derived.by(() => {
    if (!browser) return "Unknown";
    try {
      return Intl.DateTimeFormat().resolvedOptions().timeZone;
    } catch {
      return "Unknown";
    }
  });

  // Get timezone offset
  const timezoneOffset = $derived.by(() => {
    if (!browser) return "";
    try {
      const offset = new Date().getTimezoneOffset();
      const hours = Math.abs(Math.floor(offset / 60));
      const minutes = Math.abs(offset % 60);
      const sign = offset <= 0 ? "+" : "-";
      return `UTC${sign}${hours.toString().padStart(2, "0")}:${minutes.toString().padStart(2, "0")}`;
    } catch {
      return "";
    }
  });

  // Follows the 12/24 preference, which the selector two cards below sets: this
  // field is the only place a reader sees that choice take effect.
  const currentTime = $derived(time(realtimeStore.now, { seconds: true }));

  /**
   * This page carries two scopes: units, formats, theme, chart style, widgets and language live on
   * the subject, while chart range, glucose processing and tracker pills are the tenant's. The
   * endpoints behind the tenant half are not served on a host that resolves none, so its queries
   * are never created rather than left to 404.
   */
  const tenantless = page.data.tenantless === true;

  // Glucose processing settings
  const preferenceQuery = tenantless ? null : getPreference();
  const sourceDefaultsQuery = tenantless ? null : getSourceDefaults();
  const glucoseProcessingPreference: string | null = $derived(
    preferenceQuery?.current?.preferredGlucoseProcessing ?? null,
  );
  const sourceDefaults = $derived(sourceDefaultsQuery?.current?.rules ?? []);
  // The dialog drafts from the rules it opens with and saves the whole list, so it opens only
  // once the stored rules are known.
  const sourceDefaultsLoaded = $derived(sourceDefaultsQuery?.current !== undefined);
  let sourceDefaultsDialogOpen = $state(false);
  const canChangeGlucoseProcessing = $derived(
    canChangeTenantSettings(page.data.effectivePermissions, page.data.refusedAsDemoSubject),
  );

  async function saveGlucoseProcessing(save: () => Promise<unknown>): Promise<boolean> {
    try {
      await save();
      return true;
    } catch (err) {
      toast.error(
        describeSubmitError(err, "Could not save. Check your connection and try again.")
      );
      return false;
    } finally {
      await Promise.allSettled([preferenceQuery?.refresh(), sourceDefaultsQuery?.refresh()]);
    }
  }

  // Chart range and tracker pills persist server-side. They used to only mutate
  // the in-memory settings store, which nothing ever saved, so the dashboard
  // picked the change up live and then lost it on reload.
  const uiSettingsQuery = tenantless ? null : getUiSettings();
  const featureSettings = $derived(uiSettingsQuery?.current?.features);
  const focusHours = $derived(featureSettings?.display?.focusHours ?? 12);
  const trackerPillsEnabled = $derived(featureSettings?.trackerPills?.enabled ?? true);

  /** Sends only the fields the control changed. The API merges them into the stored section. */
  async function saveFeatures(patch: Partial<FeatureSettings>) {
    try {
      await patchFeatureSettings(patch);
    } catch (err) {
      toast.error(
        describeSubmitError(err, "Could not save. Check your connection and try again.")
      );
    }
    await uiSettingsQuery?.refresh();
  }
</script>

<svelte:head>
  <title>Appearance - Settings - Nocturne</title>
</svelte:head>

<div class="@container container mx-auto max-w-4xl p-3 @md:p-6 space-y-6">
  <!-- Header -->
  <div class="flex items-center gap-3">
    <div class="flex h-12 w-12 shrink-0 items-center justify-center rounded-xl bg-primary/10">
      <Palette class="size-6 text-primary" />
    </div>
    <div>
      <h1 class="text-2xl font-bold tracking-tight">Appearance</h1>
      <p class="text-muted-foreground">Customize the look and feel of Nocturne</p>
    </div>
  </div>

  {#if uiSettingsQuery?.loading}
    <SettingsPageSkeleton cardCount={4} />
  {:else if uiSettingsQuery?.error}
    <Card variant="destructive">
      <CardContent class="flex items-center gap-3 py-6">
        <AlertCircle class="h-5 w-5 text-destructive" />
        <p class="font-medium">{remoteErrorMessage(uiSettingsQuery.error, SETTINGS_LOAD_FAILED)}</p>
      </CardContent>
    </Card>
  {:else}
    <!-- Color Theme & Scheme -->
    <Card>
      <CardHeader>
        <CardTitle class="flex items-center gap-2">
          <Palette class="h-5 w-5" />
          Color theme
        </CardTitle>
        <CardDescription>
          Choose a color theme and light/dark mode
        </CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <RadioGroup.Root
          class="grid @xl:grid-cols-2 @5xl:grid-cols-4"
          aria-label="Color theme"
          value={currentTheme}
          onValueChange={(theme) => {
            if (
              theme === "nocturne" ||
              theme === "trio" ||
              theme === "aaps" ||
              theme === "classic" ||
              theme === "nightscout"
            )
              handleThemeChange(theme);
          }}
        >
          <!-- Nocturne Theme -->
          <RadioGroup.Card value="nocturne">
            {#if currentTheme === "nocturne"}
              <Badge class="absolute right-2 top-2" variant="default">
                Active
              </Badge>
            {/if}
            <div class="font-semibold">Nocturne</div>
            <p class="text-sm text-muted-foreground">
              Custom palette designed for Nocturne
            </p>
            <div class="flex gap-1 mt-2">
              <div
                class="h-4 w-4 rounded-full"
                style="background: oklch(0.6 0.118 184.704)"
                title="In range"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: oklch(0.646 0.222 41.116)"
                title="Low"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: oklch(0.577 0.245 27.325)"
                title="Very low"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: #7928ca"
                title="High"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: oklch(0.769 0.188 70.08)"
                title="Carbs"
              ></div>
            </div>
          </RadioGroup.Card>

          <!-- Trio Theme -->
          <RadioGroup.Card value="trio">
            {#if currentTheme === "trio"}
              <Badge class="absolute right-2 top-2" variant="default">
                Active
              </Badge>
            {/if}
            <div class="font-semibold">Trio</div>
            <p class="text-sm text-muted-foreground">
              Match the Trio iOS app color scheme
            </p>
            <div class="flex gap-1 mt-2">
              <div
                class="h-4 w-4 rounded-full"
                style="background: rgb(111, 207, 151)"
                title="LoopGreen"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: rgb(255, 193, 69)"
                title="LoopYellow"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: rgb(235, 87, 87)"
                title="LoopRed"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: rgb(30, 150, 252)"
                title="Insulin"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: rgb(255, 240, 23)"
                title="Carbs"
              ></div>
            </div>
          </RadioGroup.Card>

          <!-- AAPS Theme -->
          <RadioGroup.Card value="aaps">
            {#if currentTheme === "aaps"}
              <Badge class="absolute right-2 top-2" variant="default">
                Active
              </Badge>
            {/if}
            <div class="font-semibold">AAPS</div>
            <p class="text-sm text-muted-foreground">
              Match the AndroidAPS color scheme
            </p>
            <div class="flex gap-1 mt-2">
              <div
                class="h-4 w-4 rounded-full"
                style="background: #006493"
                title="Primary blue"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: #006A5F"
                title="Teal secondary"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: #00FF00"
                title="In range"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: #FFFF00"
                title="Warning"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: #40bbaa"
                title="Accent"
              ></div>
            </div>
          </RadioGroup.Card>

          <!-- Classic Theme -->
          <RadioGroup.Card value="classic">
            {#if currentTheme === "classic"}
              <Badge class="absolute right-2 top-2" variant="default">
                Active
              </Badge>
            {/if}
            <div class="font-semibold">Classic</div>
            <p class="text-sm text-muted-foreground">
              Legacy Nightscout dark theme
            </p>
            <div class="flex gap-1 mt-2">
              <div
                class="h-4 w-4 rounded-full"
                style="background: #000000"
                title="Black background"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: #4cff00"
                title="Neon green"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: #808080"
                title="Pill gray"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: #bdbdbd"
                title="Text gray"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: #0099ff"
                title="Classic blue"
              ></div>
            </div>
          </RadioGroup.Card>

          <!-- Nightscout Theme -->
          <RadioGroup.Card value="nightscout">
            {#if currentTheme === "nightscout"}
              <Badge class="absolute right-2 top-2" variant="default">
                Active
              </Badge>
            {/if}
            <div class="font-semibold">Nightscout</div>
            <p class="text-sm text-muted-foreground">
              Use the Nightscout dashboard layout, pills, and chart
            </p>
            <div class="flex gap-1 mt-2">
              <div
                class="h-4 w-4 rounded-full"
                style="background: #4cff00"
                title="In range"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: #ffff00"
                title="Warning"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: #ff0000"
                title="Urgent"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: #0099ff"
                title="Insulin"
              ></div>
              <div
                class="h-4 w-4 rounded-full"
                style="background: #ff00ff"
                title="Forecast"
              ></div>
            </div>
          </RadioGroup.Card>
        </RadioGroup.Root>

        <Separator />

        <div class="space-y-2">
          <Label>Glucose range colors</Label>
          <RadioGroup.Root
            class="grid @xl:grid-cols-2"
            aria-label="Glucose range colors"
            value={glucoseRangePalette.current}
            onValueChange={(palette) => {
              if (palette === "theme" || palette === "clarity") setGlucoseRangePalette(palette);
            }}
          >
            <RadioGroup.Card value="theme">
              <div class="font-semibold">Theme</div>
              <p class="text-sm text-muted-foreground">
                The range colors of the selected color theme
              </p>
            </RadioGroup.Card>
            <RadioGroup.Card value="clarity">
              <div class="font-semibold">Distinct</div>
              <p class="text-sm text-muted-foreground">
                Maroon, red, yellow and orange for the four out-of-range bands on every theme
              </p>
            </RadioGroup.Card>
          </RadioGroup.Root>
          <ul class="flex flex-wrap items-center gap-x-4 gap-y-1 text-sm" aria-label="Range color preview">
            <li class="flex items-center gap-1.5">
              <TextureSwatch texture="very-high" />
              Very high
            </li>
            <li class="flex items-center gap-1.5">
              <TextureSwatch texture="high" />
              High
            </li>
            <li class="flex items-center gap-1.5">
              <TextureSwatch texture="in-range" />
              In range
            </li>
            <li class="flex items-center gap-1.5">
              <TextureSwatch texture="low" />
              Low
            </li>
            <li class="flex items-center gap-1.5">
              <TextureSwatch texture="very-low" />
              Very low
            </li>
          </ul>
        </div>

        <Separator />

        <div class="grid gap-4 @sm:grid-cols-2">
          <div class="space-y-2">
            <Label>Color scheme</Label>
            <Select
              type="single"
              value={currentColorScheme}
              onValueChange={(value) => {
                // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- value is constrained to the ColorScheme options by the sibling SelectItems
                setColorScheme(value as ColorScheme);
              }}
            >
              <SelectTrigger>
                <span class="flex items-center gap-2">
                  {#if currentColorScheme === "light"}
                    <Sun class="h-4 w-4" />
                    Light
                  {:else if currentColorScheme === "dark"}
                    <Moon class="h-4 w-4" />
                    Dark
                  {:else}
                    <Monitor class="h-4 w-4" />
                    System
                  {/if}
                </span>
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="system">
                  <span class="flex items-center gap-2">
                    <Monitor class="h-4 w-4" />
                    System
                  </span>
                </SelectItem>
                <SelectItem value="light">
                  <span class="flex items-center gap-2">
                    <Sun class="h-4 w-4" />
                    Light
                  </span>
                </SelectItem>
                <SelectItem value="dark">
                  <span class="flex items-center gap-2">
                    <Moon class="h-4 w-4" />
                    Dark
                  </span>
                </SelectItem>
              </SelectContent>
            </Select>
          </div>

          <div class="flex items-center justify-between">
            <div class="space-y-0.5">
              <Label>Night mode schedule</Label>
              <p class="text-sm text-muted-foreground">
                Auto-switch to dark at night
              </p>
            </div>
            <Switch
              checked={nightModeSchedule.current}
              onCheckedChange={(checked: boolean) => {
                nightModeSchedule.current = checked;
              }}
            />
          </div>
        </div>

        <p class="text-xs text-muted-foreground">
          Theme changes take effect immediately
        </p>
      </CardContent>
    </Card>

    <!-- Language Selection -->
    <Card>
      <CardHeader>
        <CardTitle class="flex items-center gap-2">
          <Languages class="h-5 w-5" />
          Language
        </CardTitle>
        <CardDescription>
          Choose your preferred language for the interface
        </CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <div class="space-y-2">
          <Label>Display language</Label>
          <LanguageSelector
            onLanguageChange={page.data.isAuthenticated
              ? (locale: string) => updateLanguagePreference({ preferredLanguage: locale })
              : undefined}
          />
        </div>
        <p class="text-xs text-muted-foreground">
          {#if page.data.isAuthenticated}
            Your language preference will be saved to your account and synced across devices.
          {:else}
            Sign in to sync your language preference across devices.
          {/if}
        </p>
      </CardContent>
    </Card>

    <!-- Illustrations -->
    <Card>
      <CardHeader>
        <CardTitle class="flex items-center gap-2">
          <Paintbrush class="h-5 w-5" />
          Illustrations
        </CardTitle>
        <CardDescription>
          How the watercolour paintings are shown. This applies to this device
          only.
        </CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <RadioGroup.Root
          class="grid @xl:grid-cols-3"
          aria-label="Illustrations"
          value={illustrations.current}
          onValueChange={(value) => {
            const choice = PRESENTATIONS.find((option) => option === value);
            if (choice) illustrations.current = choice;
          }}
        >
          <RadioGroup.Card value="animated">
            <div class="font-semibold">Animated</div>
            <p class="text-sm text-muted-foreground">
              Paint each illustration in as it appears. Follows your device's
              reduced-motion setting.
            </p>
          </RadioGroup.Card>
          <RadioGroup.Card value="still">
            <div class="font-semibold">Still</div>
            <p class="text-sm text-muted-foreground">
              Show finished paintings without animation.
            </p>
          </RadioGroup.Card>
          <RadioGroup.Card value="off">
            <div class="font-semibold">Off</div>
            <p class="text-sm text-muted-foreground">
              Hide decorative paintings.
            </p>
          </RadioGroup.Card>
        </RadioGroup.Root>
      </CardContent>
    </Card>

    <!-- Units & Formats -->
    <Card>
      <CardHeader>
        <CardTitle class="flex items-center gap-2">
          <Globe class="h-5 w-5" />
          Units & formats
        </CardTitle>
        <CardDescription>
          Configure measurement units and display formats. These preferences sync
          across your devices.
        </CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <div class="grid gap-4 @sm:grid-cols-2">
          <div class="space-y-2">
            <Label>Blood glucose units</Label>
            <Select
              type="single"
              value={glucoseUnits.current}
              onValueChange={(value) => {
                // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- value is constrained to the glucose unit options by the sibling SelectItems
                glucoseUnits.current = value as "mg/dl" | "mmol";
              }}
            >
              <SelectTrigger>
                <span>
                  {glucoseUnits.current === "mg/dl" ? "mg/dL" : "mmol/L"}
                </span>
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="mg/dl">mg/dL</SelectItem>
                <SelectItem value="mmol">mmol/L</SelectItem>
              </SelectContent>
            </Select>
          </div>

          <div class="space-y-2">
            <Label for="energy-unit">Food energy units</Label>
            <Select
              type="single"
              value={getEnergyUnit()}
              onValueChange={(value) => {
                const unit = ENERGY_UNITS.find((u) => u === value);
                if (unit) energyUnit.current = unit;
              }}
            >
              <SelectTrigger id="energy-unit">
                <span>
                  {getEnergyUnit() === "kJ" ? "Kilojoules (kJ)" : "Calories (kcal)"}
                </span>
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="kJ">Kilojoules (kJ)</SelectItem>
                <SelectItem value="kcal">Calories (kcal)</SelectItem>
              </SelectContent>
            </Select>
          </div>

          <CarbRatioFormatSelect />
          <div class="hidden @sm:block" aria-hidden="true"></div>

          <div class="space-y-2">
            <Label>Time format</Label>
            <Select
              type="single"
              value={timeFormat.current}
              onValueChange={(value) => {
                // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- value is constrained to the time format options by the sibling SelectItems
                timeFormat.current = value as "12" | "24";
              }}
            >
              <SelectTrigger>
                <span>
                  {timeFormat.current === "12" ? "12-hour (AM/PM)" : "24-hour"}
                </span>
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="12">12-hour (AM/PM)</SelectItem>
                <SelectItem value="24">24-hour</SelectItem>
              </SelectContent>
            </Select>
          </div>
        </div>

        <div class="space-y-2">
          <Label>Regional format</Label>
          <Select
            type="single"
            value={regionFormat.current}
            onValueChange={(value) => {
              // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- value is constrained to REGION_FORMATS by the sibling SelectItems
              regionFormat.current = value as RegionFormat;
            }}
          >
            <SelectTrigger>
              <span>{regionFormatLabel(regionFormat.current)}</span>
            </SelectTrigger>
            <SelectContent>
              {#each REGION_FORMATS as region (region)}
                <SelectItem value={region}>{regionFormatLabel(region)}</SelectItem>
              {/each}
            </SelectContent>
          </Select>
          <p class="text-xs text-muted-foreground">
            Sets date order, month and weekday names, and the day your calendars
            start on. Each option shows the date it writes and the day its weeks
            begin, so pick whichever matches how you read a calendar. Your
            interface stays in the language above.
          </p>
        </div>
        <div class="grid gap-4 @sm:grid-cols-2">
          <div class="space-y-2">
            <Label for="a1c-name">{a1cLabel()} display name</Label>
            <!-- @wc-ignore -->
            <Select type="single" value={a1cName.current} onValueChange={(value) => {
              if (value === "HbA1c" || value === "A1c") a1cName.current = value;
            }}>
              <SelectTrigger id="a1c-name">{a1cName.current}</SelectTrigger>
              <SelectContent>
                <SelectItem value="HbA1c">HbA1c</SelectItem>
                <SelectItem value="A1c">A1c</SelectItem>
              </SelectContent>
            </Select>
            <p class="text-xs text-muted-foreground">Estimated values retain the e prefix: eHbA1c or eA1c.</p>
          </div>
          <div class="space-y-2">
            <Label for="a1c-units">{a1cLabel()} display unit</Label>
            <!-- @wc-ignore -->
            <Select type="single" value={a1cUnits.current} onValueChange={(value) => {
              if (value === "percent" || value === "mmol/mol") a1cUnits.current = value;
            }}>
              <SelectTrigger id="a1c-units">{a1cUnits.current === "percent" ? "% (NGSP)" : "mmol/mol (IFCC)"}</SelectTrigger>
              <SelectContent>
                <SelectItem value="percent">% (NGSP)</SelectItem>
                <SelectItem value="mmol/mol">mmol/mol (IFCC)</SelectItem>
              </SelectContent>
            </Select>
            <p class="text-xs text-muted-foreground">Use % (NGSP) or mmol/mol (IFCC) for measured and estimated {a1cLabel()}. Blood glucose units are set separately.</p>
          </div>
        </div>
      </CardContent>
    </Card>

    <!-- Timezone -->
    <Card>
      <CardHeader>
        <CardTitle class="flex items-center gap-2">
          <Clock class="h-5 w-5" />
          Timezone
        </CardTitle>
        <CardDescription>
          Your device's current timezone settings
        </CardDescription>
      </CardHeader>
      <CardContent>
        <div class="grid gap-4 @sm:grid-cols-2">
          <div class="space-y-1">
            <Label size="sm" variant="muted">Timezone</Label>
            <p class="font-medium">{browserTimezone}</p>
          </div>
          <div class="space-y-1">
            <Label size="sm" variant="muted">UTC offset</Label>
            <p class="font-medium">{timezoneOffset}</p>
          </div>
          <div class="space-y-1">
            <Label size="sm" variant="muted">Current time</Label>
            <p class="font-medium font-mono">{currentTime}</p>
          </div>
        </div>
        <p class="text-xs text-muted-foreground mt-4">
          Timezone is automatically detected from your device. Data is displayed
          in this timezone.
        </p>
      </CardContent>
    </Card>

    <!-- Chart Options -->
    <Card>
      <CardHeader>
        <CardTitle class="flex items-center gap-2">
          <Eye class="h-5 w-5" />
          Chart options
        </CardTitle>
        <CardDescription>Configure chart display preferences</CardDescription>
      </CardHeader>
      <CardContent>
        {#if !tenantless}
          <div class="grid gap-4 @sm:grid-cols-2">
            <div class="space-y-2">
              <FormLabel>Default chart range</FormLabel>
              <Select
                type="single"
                value={String(focusHours)}
                onValueChange={(value: string) =>
                  saveFeatures({ display: { focusHours: parseInt(value) } })}
              >
                <SelectTrigger>
                  <span>{focusHours} hours</span>
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="2">2 hours</SelectItem>
                  <SelectItem value="3">3 hours</SelectItem>
                  <SelectItem value="4">4 hours</SelectItem>
                  <SelectItem value="6">6 hours</SelectItem>
                  <SelectItem value="12">12 hours</SelectItem>
                  <SelectItem value="24">24 hours</SelectItem>
                </SelectContent>
              </Select>
            </div>
          </div>

          <Separator class="my-4" />
        {/if}

        <!-- Glucose line visual style -->
        <div class="grid gap-4 @sm:grid-cols-2">
          <!-- Line Color Mode -->
          <div class="space-y-2">
            <FormLabel>Line color mode</FormLabel>
            <div class="flex items-center gap-2">
              <Select
                type="single"
                value={chartLineColorMode.current}
                onValueChange={(value: string) => {
                  // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- value is constrained to the line color mode options by the sibling SelectItems
                  chartLineColorMode.current = value as "single" | "threshold" | "continuous";
                }}
              >
                <SelectTrigger>
                  <span>
                    {chartLineColorMode.current === "threshold"
                      ? "Threshold bands"
                      : chartLineColorMode.current === "continuous"
                        ? "Continuous gradient"
                        : "Single color"}
                  </span>
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="continuous">Continuous gradient</SelectItem>
                  <SelectItem value="threshold">Threshold bands</SelectItem>
                  <SelectItem value="single">Single color</SelectItem>
                </SelectContent>
              </Select>
              {#if chartLineColorMode.current === "single"}
                <!-- eslint-disable-next-line no-restricted-syntax -- native colour picker -->
                <input
                  type="color"
                  value={chartLineColor.current}
                  oninput={(e) => {
                    chartLineColor.current = e.currentTarget.value;
                  }}
                  class="h-9 w-12 cursor-pointer rounded border"
                />
              {/if}
            </div>
          </div>

          <!-- Show Points -->
          <div class="flex items-center justify-between gap-4">
            <FormLabel>Show data points</FormLabel>
            <Switch
              checked={chartShowPoints.current}
              onCheckedChange={(checked: boolean) => {
                chartShowPoints.current = checked;
              }}
            />
          </div>

          <!-- Point Color Mode (visible only when showPoints is on) -->
          {#if chartShowPoints.current}
            <div class="space-y-2">
              <FormLabel>Point color mode</FormLabel>
              <div class="flex items-center gap-2">
                <Select
                  type="single"
                  value={chartPointColorMode.current}
                  onValueChange={(value: string) => {
                    // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- value is constrained to the point color mode options by the sibling SelectItems
                    chartPointColorMode.current = value as "single" | "threshold" | "continuous";
                  }}
                >
                  <SelectTrigger>
                    <span>
                      {chartPointColorMode.current === "threshold"
                        ? "Threshold bands"
                        : chartPointColorMode.current === "continuous"
                          ? "Continuous gradient"
                          : "Single color"}
                    </span>
                  </SelectTrigger>
                  <SelectContent>
                    <SelectItem value="continuous">Continuous gradient</SelectItem>
                    <SelectItem value="threshold">Threshold bands</SelectItem>
                    <SelectItem value="single">Single color</SelectItem>
                  </SelectContent>
                </Select>
                {#if chartPointColorMode.current === "single"}
                  <!-- eslint-disable-next-line no-restricted-syntax -- native colour picker -->
                  <input
                    type="color"
                    value={chartPointColor.current}
                    oninput={(e) => {
                      chartPointColor.current = e.currentTarget.value;
                    }}
                    class="h-9 w-12 cursor-pointer rounded border"
                  />
                {/if}
              </div>
            </div>
          {/if}

          <!-- Area Fill -->
          <div class="space-y-2">
            <FormLabel>Area fill</FormLabel>
            <Select
              type="single"
              value={chartAreaMode.current}
              onValueChange={(value: string) => {
                // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- value is constrained to the area fill options by the sibling SelectItems
                chartAreaMode.current = value as AreaMode;
              }}
            >
              <SelectTrigger>
                <span>
                  {chartAreaMode.current === "off"
                    ? "Off"
                    : chartAreaMode.current === "full"
                      ? "Full"
                      : chartAreaMode.current === "baseline"
                        ? "Fade (Trio style)"
                        : "Outside target only"}
                </span>
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="off">Off</SelectItem>
                <SelectItem value="full">Full</SelectItem>
                <SelectItem value="baseline">Fade (Trio style)</SelectItem>
                <SelectItem value="deviation">Outside target only</SelectItem>
              </SelectContent>
            </Select>
            <p class="text-sm text-muted-foreground">
              {chartAreaMode.current === "off"
                ? "No fill under the glucose line."
                : chartAreaMode.current === "full"
                  ? "Fills from the glucose line to the bottom of the chart at one opacity."
                  : chartAreaMode.current === "baseline"
                    ? "Fills from the glucose line to the bottom of the chart, fading out toward the bottom."
                    : "Fills only between the glucose line and the target range when it is out of range."}
            </p>
          </div>
        </div>

        <!-- Area Opacity (visible only when area fill is not off) -->
        {#if chartAreaMode.current !== "off"}
          <div class="mt-4 space-y-2">
            <FormLabel>Area opacity: {Math.round(chartAreaOpacity.current * 100)}%</FormLabel>
            <Slider
              type="single"
              min={0}
              max={1}
              step={0.05}
              value={chartAreaOpacity.current}
              onValueChange={(v: number) => {
                chartAreaOpacity.current = v;
              }}
            />
          </div>
        {/if}

        <Separator class="my-4" />

        <!-- Always show patterns (accessibility) -->
        <div class="flex items-center justify-between gap-4">
          <div class="space-y-0.5">
            <FormLabel>Always show chart patterns</FormLabel>
            <p class="text-sm text-muted-foreground">
              Add textures to chart colors so series stay distinguishable for
              color-blind and low-vision readers. Patterns always appear when printing.
            </p>
          </div>
          <Switch
            checked={chartAlwaysShowPatterns.current}
            onCheckedChange={(checked: boolean) => {
              chartAlwaysShowPatterns.current = checked;
            }}
          />
        </div>
      </CardContent>
    </Card>

    <!-- Dashboard Widgets -->
    <div {@attach coachmark({
      ...coachFor("feature-intro.appearance-widgets"),
      completeOn: { event: "dragend" },
    })}>
      <DashboardWidgetConfigurator
        value={dashboardTopWidgets.current}
        onchange={handleWidgetsChange}
        maxWidgets={3}
      />
    </div>

    <div {@attach coachmark({ ...coachFor("tracker-intro.rail") })}>
      <DashboardRailConfigurator
        value={dashboardRail.current}
        trackerPillsEnabled={trackerPillsEnabled}
        onchange={(preference) => dashboardRail.current = preference}
        hiddenLegacyFallbacks={hiddenLegacyFallbacks.current}
        onhiddenlegacyfallbackschange={(kinds) => hiddenLegacyFallbacks.current = kinds}
      />
    </div>


    {#if !tenantless}
      <!-- Glucose Processing -->
      <Card>
        <CardHeader>
        <CardTitle class="flex items-center gap-2">
          <Activity class="h-5 w-5" />
          Glucose processing
        </CardTitle>
        <CardDescription>
          Choose how glucose values are displayed when both smoothed and unsmoothed readings are available
        </CardDescription>
        </CardHeader>
        <CardContent class="space-y-4">
          {#if !canChangeGlucoseProcessing}
            <ReadOnlyNotice data-testid="glucose-processing-read-only">
              Only members who can manage this site's settings can change glucose processing.
            </ReadOnlyNotice>
          {/if}
          <div class="grid gap-4 @sm:grid-cols-2">
            <div class="space-y-2">
              <Label>Display preference</Label>
              <Select
                type="single"
                bind:value={
                  () => glucoseProcessingPreference ?? "default",
                  (value) =>
                    void saveGlucoseProcessing(() =>
                      setPreference({
                        preferredGlucoseProcessing: value === "default" ? null : value,
                      }),
                    )
                }
                disabled={!canChangeGlucoseProcessing}
              >
                <SelectTrigger>
                  <span>
                    {#if glucoseProcessingPreference === GlucoseProcessing.Smoothed}
                      Smoothed
                    {:else if glucoseProcessingPreference === GlucoseProcessing.Unsmoothed}
                      Unsmoothed
                    {:else}
                      Default
                    {/if}
                  </span>
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="default">Default</SelectItem>
                  <SelectItem value={GlucoseProcessing.Smoothed}>Smoothed</SelectItem>
                  <SelectItem value={GlucoseProcessing.Unsmoothed}>Unsmoothed</SelectItem>
                </SelectContent>
              </Select>
            </div>
          </div>
          <p class="text-xs text-muted-foreground">
          This only affects values where both smoothed and unsmoothed readings are present.
          "Default" uses the value as reported by the data source.
          </p>

          <Separator />

        <div class="flex flex-wrap items-center justify-between gap-3">
            <div class="space-y-0.5">
              <Label>Client upload source defaults</Label>
              <p class="text-sm text-muted-foreground">
                {#if sourceDefaults.length === 0}
                  No source rules configured. All uploads use the default processing.
                {:else}
                  {plural(sourceDefaults.length, [
                    "# rule configured",
                    "# rules configured",
                  ])}
                {/if}
              </p>
            </div>

            <Button
              variant="outline"
              size="sm"
              disabled={!canChangeGlucoseProcessing || !sourceDefaultsLoaded}
              onclick={() => sourceDefaultsDialogOpen = true}
            >Configure</Button>
          </div>

          <GlucoseSourceDefaultsDialog
            bind:open={sourceDefaultsDialogOpen}
            rules={sourceDefaults}
            onSave={async (rules) => {
              if (await saveGlucoseProcessing(() => setSourceDefaults({ rules }))) {
                sourceDefaultsDialogOpen = false;
              }
            }}
            onCancel={() => sourceDefaultsDialogOpen = false}
          />
        </CardContent>
      </Card>

      <!-- Tracker Pills -->
      <Card>
        <CardHeader>
        <CardTitle class="flex items-center gap-2">
          <Timer class="h-5 w-5" />
          Tracker pills
        </CardTitle>
        <CardDescription>
          Show active tracker ages on the dashboard
        </CardDescription>
        </CardHeader>
        <CardContent class="space-y-6">
          <div class="flex items-center justify-between">
            <div class="space-y-0.5">
              <Label>Show tracker pills</Label>
            <p class="text-sm text-muted-foreground">
              Display active tracker ages (such as sensor and pump site) on homepage
            </p>
            <p class="text-sm text-muted-foreground">
              When this is off, tracker pills do not show for any user.
            </p>
            </div>
            <Switch
              checked={trackerPillsEnabled}
            onCheckedChange={(checked: boolean) =>
              saveFeatures({ trackerPills: { enabled: checked } })}
            />
          </div>

        <p class="text-xs text-muted-foreground">
          Each tracker's dashboard visibility is configured in
          <a href={resolve("trackers")} class="text-primary hover:underline">
            Trackers
          </a>
        </p>
      </CardContent>
    </Card>
    {/if}

    <!-- Browser Tab Settings (Favicon) -->
    <TitleFaviconSettings />
  {/if}
</div>
