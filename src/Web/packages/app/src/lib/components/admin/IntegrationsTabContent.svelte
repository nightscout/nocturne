<script lang="ts">
  import * as Tabs from "#lib/components/ui/tabs/index.js";
  import {
    Card,
    CardContent,
    CardFooter,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { ConfirmRequest, ConfirmRequestDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import Info from "@lucide/svelte/icons/info";
  import Bot from "@lucide/svelte/icons/bot";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import { toast } from "svelte-sonner";
  import type {
    PlatformSettingsSummary,
    RelayDisconnectResponse,
    RelayPlanCheckResponse,
    RelayStatus,
  } from "#lib/api/index.js";
  import RelayCard from "./RelayCard.svelte";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { platformCategoryName } from "#lib/utils/platform-categories.svelte.js";

  const TELEGRAM_SET_WEBHOOK =
    'curl "https://api.telegram.org/bot<BOT_TOKEN>/setWebhook" -d "url=https://<your-instance>/api/v4/webhooks/telegram" -d "secret_token=<WEBHOOK_SECRET_TOKEN>"';

  let {
    platforms,
    onSave,
    onDelete,
    relay,
  }: {
    platforms: PlatformSettingsSummary[];
    onSave: (category: string, enabled: boolean, fields: Record<string, string>) => Promise<void>;
    onDelete: (category: string) => Promise<void>;
    /** Omitted where the relay is not shown. */
    relay?: {
      status: RelayStatus | null;
      onConnect: () => Promise<void>;
      onCancel: () => Promise<void>;
      onDisconnect: () => Promise<RelayDisconnectResponse>;
      onSetSignIn: (on: boolean) => Promise<void>;
      onCheck: () => Promise<RelayPlanCheckResponse>;
    };
  } = $props();

  type PlatformState = {
    enabled: boolean;
    fieldValues: Record<string, string>;
    /** The values the server last showed, so only an edited one is sent back. */
    shownValues: Record<string, string>;
    saving: boolean;
    deleting: boolean;
  };

  function shownValues(platform: PlatformSettingsSummary): Record<string, string> {
    return Object.fromEntries(
      (platform.fields ?? []).map((field) => [field.name ?? "", field.value ?? ""])
    );
  }

  function buildInitialState(platform: PlatformSettingsSummary): PlatformState {
    const shown = shownValues(platform);
    return {
      enabled: platform.enabled ?? false,
      fieldValues: { ...shown },
      shownValues: shown,
      saving: false,
      deleting: false,
    };
  }

  /** Shows the server's values again after a save or removal, from the refreshed summary. */
  function showSaved(category: string) {
    const state = states[category];
    const platform = platforms.find((p) => p.category === category);
    if (!state || !platform) return;
    state.shownValues = shownValues(platform);
    state.fieldValues = { ...state.shownValues };
  }

  /** A blank value can clear a field, so only what the reader changed is sent. */
  function editedValues(state: PlatformState): Record<string, string> {
    return Object.fromEntries(
      Object.entries(state.fieldValues).filter(([key, value]) => value !== state.shownValues[key])
    );
  }

  const fieldErrorMessages: Record<string, string> = {
    invalid_client_id: "The client ID must end in .apps.googleusercontent.com.",
    invalid_redirect_uri:
      "The callback URL must be an https address that ends in /api/v4/google-health/oauth/callback.",
  };

  /** The save's refusal, with each known field code written out. */
  function saveErrorMessage(err: unknown): string {
    return describeSubmitError(err)
      .split("; ")
      .map((part) => fieldErrorMessages[part] ?? part)
      .join(" ");
  }

  let states = $state<Record<string, PlatformState>>(
    Object.fromEntries(platforms.map((p) => [p.category ?? "", buildInitialState(p)]))
  );

  function hasAnyConfiguredFields(platform: PlatformSettingsSummary): boolean {
    return (platform.configuredFields ?? []).length > 0;
  }

  async function handleSave(platform: PlatformSettingsSummary) {
    const category = platform.category ?? "";
    const state = states[category];
    if (!state) return;

    state.saving = true;
    try {
      await onSave(category, state.enabled, editedValues(state));
      // Secrets are stored, not echoed, so their fields come back blank.
      showSaved(category);
      toast.success(
        category === "google-health"
          ? "Google Health settings saved. No restart required."
          : "Settings saved. Restart the frontend for changes to take effect."
      );
    } catch (err) {
      toast.error("Failed to save settings", { description: saveErrorMessage(err) });
    } finally {
      state.saving = false;
    }
  }

  const request = new ConfirmRequest();

  async function handleDelete(platform: PlatformSettingsSummary) {
    const category = platform.category ?? "";
    const displayName = platformCategoryName(category);
    const confirmed = await request.ask({
      title: `Remove all ${displayName} credentials?`,
      description: "This cannot be undone.",
      confirmLabel: "Remove",
      destructive: true,
    });
    if (!confirmed) return;

    const state = states[category];
    if (!state) return;

    state.deleting = true;
    try {
      await onDelete(category);
      state.enabled = false;
      showSaved(category);
      toast.success(`${displayName} configuration removed.`);
    } catch {
      toast.error("Failed to remove settings");
    } finally {
      state.deleting = false;
    }
  }
</script>

<Tabs.Content value="integrations">
  <div class="space-y-4">
    {#if relay}
      <RelayCard
        status={relay.status}
        onConnect={relay.onConnect}
        onCancel={relay.onCancel}
        onDisconnect={relay.onDisconnect}
        onSetSignIn={relay.onSetSignIn}
        onCheck={relay.onCheck}
      />
    {/if}
    {#each platforms as platform (platform.category)}
      {@const category = platform.category ?? ""}
      {@const state = states[category]}
      {@const displayName = platformCategoryName(category)}
      {@const isConfigured = hasAnyConfiguredFields(platform)}
      <Card>
        <CardHeader class="flex flex-row items-center justify-between">
          <div class="flex items-center gap-3">
            <div class="p-2 rounded-lg bg-muted">
              <Bot class="h-5 w-5" />
            </div>
            <CardTitle>{displayName}</CardTitle>
            {#if isConfigured}
              <Badge variant="secondary">Configured</Badge>
            {/if}
          </div>
          <div class="flex items-center gap-2">
            <Label for="switch-{category}" variant="muted">
              {state.enabled ? "Enabled" : "Disabled"}
            </Label>
            <Switch
              id="switch-{category}"
              checked={state.enabled}
              onCheckedChange={(checked: boolean) => (state.enabled = checked)}
            />
          </div>
        </CardHeader>
        <CardContent>
          <div class="space-y-4">
            {#if category === "telegram"}
              <Alert.Root>
                <TriangleAlert class="h-4 w-4" />
                <Alert.Title>Register the webhook</Alert.Title>
                <Alert.Description>
                  <p>
                    The bot gets Telegram messages only through a webhook. Nocturne does not support
                    long polling. The bot gets no messages until you register the webhook.
                  </p>
                  {#if !(platform.configuredFields ?? []).includes("webhookSecretToken")}
                    <p>
                      Telegram webhook calls are refused until a webhook secret token is set. Choose
                      a random value of letters, digits, <code>_</code> or <code>-</code> (for
                      example from <code>openssl rand -hex 32</code>). Save it here with the bot
                      enabled. Then register the webhook with the same value:
                    </p>
                  {:else}
                    <p>
                      Register the webhook with the same webhook secret token that is saved here:
                    </p>
                  {/if}
                  <code class="block whitespace-pre-wrap break-all">{TELEGRAM_SET_WEBHOOK}</code>
                </Alert.Description>
              </Alert.Root>
            {/if}
            {#if category === "whatsapp"}
              <Alert.Root>
                <Info class="h-4 w-4" />
                <Alert.Title>Alerts outside the 24-hour window</Alert.Title>
                <Alert.Description>
                  <p>
                    WhatsApp lets the bot send a message only for 24 hours after a person last sent
                    it a message. After that time, WhatsApp delivers only an approved template.
                  </p>
                  <p>
                    To send alerts after that time, create a utility template in WhatsApp Manager
                    and get approval for it. Its body has three variables: <code>{"{{1}}"}</code> is
                    the person, <code>{"{{2}}"}</code> is the alert name and
                    <code>{"{{3}}"}</code> is the glucose reading. Add one quick reply button, for
                    example Acknowledge. Then enter the template name and language here. If you do
                    not enter a language, the bot uses <code>en</code>.
                  </p>
                  <p>
                    Meta charges for each template message. If you do not set a template, these
                    alerts fail. A notice that a rule cannot run or is on hold is not sent as a
                    template.
                  </p>
                </Alert.Description>
              </Alert.Root>
            {/if}
            {#each platform.fields ?? [] as field (field.name)}
              {@const name = field.name ?? ""}
              {@const fieldConfigured = (platform.configuredFields ?? []).includes(name)}
              <div class="space-y-1.5">
                <div class="flex items-center gap-2">
                  <Label for="field-{category}-{name}">{field.label ?? name}</Label>
                  {#if fieldConfigured}
                    <Badge variant="outline">Set</Badge>
                  {/if}
                </div>
                <Input
                  id="field-{category}-{name}"
                  type={field.plain ? "text" : "password"}
                  autocomplete="off"
                  placeholder={
                    fieldConfigured && !field.plain
                      ? "Leave blank to keep current value"
                      : fieldConfigured && !field.value
                        ? "The saved value cannot be read. Enter it again."
                        : "Not set"
                  }
                  bind:value={state.fieldValues[name]}
                  aria-describedby={
                    category === "google-health" && name === "redirectUri"
                      ? "google-health-callback-help"
                      : undefined
                  }
                />
              </div>
            {/each}
            {#if category === "google-health"}
              <p id="google-health-callback-help" class="text-xs text-muted-foreground">
                The callback URL ends in /api/v4/google-health/oauth/callback.
              </p>
            {/if}
          </div>
        </CardContent>
        <CardFooter class="flex justify-between">
          {#if isConfigured}
            <Button
              variant="destructive"
              size="sm"
              onclick={() => handleDelete(platform)}
              disabled={state.deleting || state.saving}
            >
              <Trash2 class="h-4 w-4 mr-1.5" />
              {state.deleting ? "Removing..." : "Remove"}
            </Button>
          {:else}
            <div></div>
          {/if}
          <Button onclick={() => handleSave(platform)} disabled={state.saving || state.deleting}>
            {state.saving ? "Saving..." : "Save"}
          </Button>
        </CardFooter>
      </Card>
    {/each}
  </div>
</Tabs.Content>

<ConfirmRequestDialog {request} />
