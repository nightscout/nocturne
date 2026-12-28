<script lang="ts">
  import { unnamedLabel } from "#lib/components/alerts/alert-labels.svelte.js";
  import { onMount } from "svelte";
  import {
    uploadCustomSound,
    deleteCustomSound,
    loadCustomSounds,
    previewAlarmSound,
    stopPreview,
    CustomSoundRejectedError,
    CUSTOM_SOUND_ACCEPT,
    MAX_CUSTOM_SOUND_SIZE_MB,
    type CustomAlarmSound,
    type CustomSoundRejection,
  } from "#lib/audio/alarm-sounds.js";
  import type { AlarmProfileConfiguration } from "#lib/api/index.js";
  import { deleteUsedSoundWarning } from "#lib/audio/alarm-sound-labels.svelte.js";
  import { formatFileSize } from "#lib/utils/formatting.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { EmptyState } from "#lib/components/shared/index.js";
  import { soundArtwork } from "#lib/watercolour-icons.js";
  import {
    Dialog,
    DialogContent,
    DialogDescription,
    DialogFooter,
    DialogHeader,
    DialogTitle,
    DialogTrigger,
  } from "#lib/components/ui/dialog/index.js";
  import { ConfirmRequest, ConfirmRequestDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import Upload from "@lucide/svelte/icons/upload";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import Play from "@lucide/svelte/icons/play";
  import Square from "@lucide/svelte/icons/square";
  import FileAudio from "@lucide/svelte/icons/file-headphone";
  import AlertCircle from "@lucide/svelte/icons/circle-alert";
  import Loader2 from "@lucide/svelte/icons/loader-circle";

  interface Props {
    /** The alarm profiles, so deleting a sound that one uses can warn first. */
    profiles?: AlarmProfileConfiguration[];
    /** Called after a sound is added or deleted. */
    onChange?: () => void;
  }

  let { profiles = [], onChange }: Props = $props();

  let customSounds = $state<CustomAlarmSound[]>([]);
  let isLoading = $state(true);
  let error = $state<string | null>(null);
  let uploadError = $state<string | null>(null);
  let isUploading = $state(false);
  let uploadDialogOpen = $state(false);
  let previewingId = $state<string | null>(null);

  let fileInput: HTMLInputElement | null = $state(null);
  let selectedFile = $state<File | null>(null);
  let customName = $state("");

  onMount(async () => {
    await loadSounds();
  });

  async function loadSounds() {
    isLoading = true;
    error = null;
    try {
      customSounds = await loadCustomSounds();
    } catch {
      error = "Nocturne could not load the sounds.";
    } finally {
      isLoading = false;
    }
  }

  function handleFileSelect(event: Event) {
    const input = event.target;
    if (!(input instanceof HTMLInputElement)) return;
    const file = input.files?.[0];
    if (file) {
      selectedFile = file;
      customName = file.name.replace(/\.[^.]+$/, "");
    }
  }

  // @wc-ignore
  const FORMATS = "MP3, WAV, OGG, FLAC, WebM, M4A, AAC";

  function describeRejection(reason: CustomSoundRejection): string {
    switch (reason) {
      case "unsupported-type":
        return `Choose one of these formats: ${FORMATS}`;
      case "too-large":
        return `The file is larger than ${MAX_CUSTOM_SOUND_SIZE_MB} MB`;
      case "undecodable":
        return "Nocturne cannot play this file. Make sure it is a valid audio file.";
      case "timed-out":
        return "The file took too long to load.";
      case "storage-failed":
        return "Nocturne could not save the sound. Delete a sound and try again.";
    }
  }

  async function handleUpload() {
    if (!selectedFile) return;

    isUploading = true;
    uploadError = null;

    try {
      const sound = await uploadCustomSound(selectedFile, customName || undefined);
      customSounds = [...customSounds, sound];
      onChange?.();

      selectedFile = null;
      customName = "";
      if (fileInput) fileInput.value = "";
      uploadDialogOpen = false;
    } catch (err) {
      uploadError =
        err instanceof CustomSoundRejectedError
          ? describeRejection(err.reason)
          : "Nocturne could not add the sound. Try again.";
    } finally {
      isUploading = false;
    }
  }

  const request = new ConfirmRequest();

  async function handleDelete(sound: CustomAlarmSound) {
    const users = profiles.filter((profile) => profile.audio?.soundId === sound.id);
    const confirmed = await request.ask({
      title: `Delete "${sound.name}"?`,
      description:
        users.length > 0
          ? deleteUsedSoundWarning(users.map((profile) => profile.name ?? unnamedLabel()))
          : "This cannot be undone.",
      confirmLabel: "Delete",
      destructive: true,
    });
    if (!confirmed) return;

    error = null;
    try {
      await deleteCustomSound(sound.id);
      customSounds = customSounds.filter((s) => s.id !== sound.id);
      onChange?.();
    } catch {
      error = "Nocturne could not delete the sound. Try again.";
    }
  }

  async function handlePreview(sound: CustomAlarmSound) {
    if (previewingId === sound.id) {
      stopPreview();
      previewingId = null;
      return;
    }

    previewingId = sound.id;
    error = null;
    try {
      await previewAlarmSound(sound.id, { volume: 80 });
    } catch {
      error = "Nocturne could not play the sound.";
    } finally {
      if (previewingId === sound.id) previewingId = null;
    }
  }
</script>

<div class="space-y-4">
  <div class="flex flex-wrap items-center justify-between gap-3">
    <div>
      <Label size="lg">Custom sounds</Label>
      <p class="text-sm text-muted-foreground">
        Formats: {FORMATS}. Size limit: {MAX_CUSTOM_SOUND_SIZE_MB} MB.
      </p>
      <p class="text-sm text-muted-foreground">
        Sounds stay in this browser. Your other devices do not get them.
      </p>
    </div>

    <Dialog
      bind:open={uploadDialogOpen}
      onOpenChange={(open) => {
        if (!open) return;
        uploadError = null;
        selectedFile = null;
        customName = "";
      }}
    >
      <DialogTrigger>
        {#snippet child({ props }: { props: Record<string, unknown> })}
          <Button variant="outline" size="sm" {...props}>
            <Upload class="h-4 w-4 mr-2" />
            Upload sound
          </Button>
        {/snippet}
      </DialogTrigger>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Upload custom sound</DialogTitle>
          <DialogDescription>Choose an audio file to add to your sounds.</DialogDescription>
        </DialogHeader>

        <div class="space-y-4 py-4">
          {#if uploadError}
            <div
              class="flex items-center gap-2 p-3 rounded-lg bg-destructive/10 text-destructive text-sm"
            >
              <AlertCircle class="h-4 w-4 shrink-0" />
              <span>{uploadError}</span>
            </div>
          {/if}

          <div class="space-y-2">
            <Label for="audio-file">Audio file</Label>
            <div class="flex items-center gap-2">
              <Input
                id="audio-file"
                type="file"
                accept={CUSTOM_SOUND_ACCEPT}
                onchange={handleFileSelect}
                bind:ref={fileInput}
                class="flex-1"
              />
            </div>
            {#if selectedFile}
              <p class="text-sm text-muted-foreground flex items-center gap-2">
                <FileAudio class="h-4 w-4" />
                {selectedFile.name} ({formatFileSize(selectedFile.size)})
              </p>
            {/if}
          </div>

          <div class="space-y-2">
            <Label for="sound-name">Display name</Label>
            <Input
              id="sound-name"
              type="text"
              placeholder="My custom alarm"
              bind:value={customName}
            />
            <p class="text-xs text-muted-foreground">
              Optional. Name the sound so you can find it.
            </p>
          </div>
        </div>

        <DialogFooter>
          <Button variant="outline" onclick={() => (uploadDialogOpen = false)}>Cancel</Button>
          <Button onclick={handleUpload} disabled={!selectedFile || isUploading}>
            {#if isUploading}
              <Loader2 class="h-4 w-4 mr-2 animate-spin" />
              Uploading...
            {:else}
              <Upload class="h-4 w-4 mr-2" />
              Upload
            {/if}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </div>

  {#if error}
    <div
      role="alert"
      class="flex items-center gap-2 p-3 rounded-lg bg-destructive/10 text-destructive text-sm"
    >
      <AlertCircle class="h-4 w-4 shrink-0" />
      <span>{error}</span>
    </div>
  {/if}

  {#if isLoading}
    <div class="flex items-center justify-center py-8 text-muted-foreground">
      <Loader2 class="h-5 w-5 animate-spin mr-2" />
      Loading custom sounds...
    </div>
  {:else if customSounds.length === 0}
    <EmptyState
      art={soundArtwork}
      size="compact"
      variant="outline"
      title="No custom sounds yet"
      body="Use the Upload sound button to add one."
    />
  {:else}
    <div class="space-y-2">
      {#each customSounds as sound (sound.id)}
        <div class="flex flex-wrap items-center gap-x-3 gap-y-1 rounded-lg border bg-muted/30 p-3">
          <div class="flex min-w-0 grow basis-48 items-center gap-3">
            <div class="flex items-center justify-center w-10 h-10 rounded-lg bg-primary/10">
              <FileAudio class="h-5 w-5 text-primary" />
            </div>
            <div class="flex-1 min-w-0">
              <span class="block font-medium truncate">{sound.name}</span>
              <div class="text-xs text-muted-foreground truncate">
                {sound.fileName} • {formatFileSize(sound.size)}
              </div>
            </div>
          </div>

          <div class="ml-auto flex items-center gap-1">
            <Button
              variant={previewingId === sound.id ? "default" : "ghost"}
              size="icon"
              onclick={() => handlePreview(sound)}
              aria-label={previewingId === sound.id ? "Stop" : `Play ${sound.name}`}
            >
              {#if previewingId === sound.id}
                <Square class="h-4 w-4 fill-current" />
              {:else}
                <Play class="h-4 w-4" />
              {/if}
            </Button>
            <Button
              variant="ghost-destructive"
              size="icon"
              onclick={() => handleDelete(sound)}
              aria-label={`Delete ${sound.name}`}
            >
              <Trash2 class="h-4 w-4" />
            </Button>
          </div>
        </div>
      {/each}
    </div>
  {/if}
</div>

<ConfirmRequestDialog {request} />
