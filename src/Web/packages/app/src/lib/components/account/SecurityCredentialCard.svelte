<script lang="ts">
  import type { Component } from "svelte";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import Clock from "@lucide/svelte/icons/clock";
  import Plus from "@lucide/svelte/icons/plus";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { formatMediumDateTime } from "#lib/utils/formatting.js";

  interface Credential {
    id: string;
    label?: string | null;
    createdAt?: string | Date | null;
    lastUsedAt?: string | Date | null;
  }

  interface Props {
    title: string;
    description: string;
    icon: Component;
    addLabel: string;
    credentials: Credential[];
    isAdding: boolean;
    isRemoving: boolean;
    removingId?: string;
    /** The credential a recovery just added, marked in the list. */
    justAddedId?: string;
    canRemove: boolean;
    /** Why a credential cannot be removed, in place of the default reason. */
    cannotRemoveReason?: string;
    maxCredentials?: number;
    onAdd: () => void;
    onRemove: (credential: Credential) => void;
    /** List only: the session cannot add or remove a sign-in method, so neither control shows. */
    readOnly?: boolean;
  }

  const {
    title,
    description,
    icon: Icon,
    addLabel,
    credentials,
    isAdding,
    removingId,
    justAddedId,
    canRemove,
    cannotRemoveReason,
    maxCredentials,
    onAdd,
    onRemove,
    readOnly = false,
  }: Props = $props();
</script>

<Card.Root>
  <Card.Header>
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div>
        <Card.Title class="flex items-center gap-2">
          <Icon class="h-5 w-5" />
          {title}
        </Card.Title>
        <Card.Description>
          {description}
        </Card.Description>
      </div>
      {#if !readOnly}
        <Button
          variant="outline"
          size="sm"
          disabled={isAdding || (maxCredentials ? credentials.length >= maxCredentials : false)}
          onclick={onAdd}
        >
          {#if isAdding}
            <Loader2 class="mr-1.5 h-3.5 w-3.5 animate-spin" />
          {:else}
            <Plus class="mr-1.5 h-3.5 w-3.5" />
          {/if}
          {addLabel}
        </Button>
      {/if}
    </div>
  </Card.Header>
  <Card.Content class="space-y-3">
    {#if credentials.length === 0}
      <div class="flex flex-col items-center justify-center py-8 text-center">
        <div class="mx-auto mb-4 flex h-12 w-12 items-center justify-center rounded-full bg-muted">
          <Icon class="h-6 w-6 text-muted-foreground" />
        </div>
        <p class="text-sm text-muted-foreground max-w-sm">
          None registered. Add one to have more ways to sign in.
        </p>
      </div>
    {:else}
      {#each credentials as credential (credential.id)}
        <div class="flex items-center justify-between gap-4 rounded-md border p-3">
          <div class="space-y-1 flex-1 min-w-0">
            <p class="flex flex-wrap items-center gap-2 text-sm font-medium">
              {credential.label ?? "Unnamed credential"}
              {#if credential.id === justAddedId}
                <Badge variant="secondary" size="sm">Added just now</Badge>
              {/if}
            </p>
            <div class="flex flex-wrap gap-x-4 gap-y-1 text-xs text-muted-foreground">
              <span class="flex items-center gap-1">
                <Clock class="h-3 w-3" />
                Created
                {credential.createdAt ? formatMediumDateTime(credential.createdAt) : "Unknown"}
              </span>
              {#if credential.lastUsedAt}
                <span class="flex items-center gap-1">
                  <Clock class="h-3 w-3" />
                  Last used {formatMediumDateTime(credential.lastUsedAt)}
                </span>
              {/if}
            </div>
          </div>
          {#if !readOnly}
            <Button
              type="button"
              variant="ghost-destructive"
              size="icon-sm"
              class="shrink-0"
              disabled={!canRemove || removingId === credential.id}
              aria-label={
                credential.label ? `Remove ${credential.label}` : "Remove unnamed credential"
              }
              onclick={() => onRemove(credential)}
            >
              {#if removingId === credential.id}
                <Loader2 class="h-3.5 w-3.5 animate-spin" />
              {:else}
                <Trash2 class="h-3.5 w-3.5" />
              {/if}
            </Button>
          {/if}
        </div>
      {/each}
    {/if}

    {#if maxCredentials && credentials.length >= maxCredentials}
      <p class="text-xs text-muted-foreground">
        The maximum is {maxCredentials}. You cannot add more.
      </p>
    {/if}

    {#if !canRemove && credentials.length > 0}
      <p class="text-xs text-muted-foreground">
        {#if cannotRemoveReason}
          {cannotRemoveReason}
        {:else}
          You cannot remove your only credential without an alternative sign-in method linked to
          your account.
        {/if}
      </p>
    {/if}
  </Card.Content>
</Card.Root>
