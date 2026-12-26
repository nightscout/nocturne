<script lang="ts">
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Textarea } from "#lib/components/ui/textarea/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import FileText from "@lucide/svelte/icons/file-text";

  interface Props {
    form: {
      text: string;
      eventType: string;
      isAnnouncement: boolean;
    };
    author?: string;
  }

  let { form = $bindable(), author }: Props = $props();
</script>

<div class="space-y-2">
  <Label for="text">
    <FileText class="h-3.5 w-3.5" />
    Text
  </Label>
  <Textarea id="text" bind:value={form.text} placeholder="Note text..." rows={3} />
  {#if author}
    <p class="text-xs text-muted-foreground wrap-anywhere">Note from {author}</p>
  {/if}
</div>

<div class="space-y-2">
  <Label for="eventType">Event type</Label>
  <Input id="eventType" bind:value={form.eventType} placeholder="For example, Announcement, Note" />
</div>

<div class="flex items-center gap-2">
  <Checkbox id="isAnnouncement" bind:checked={form.isAnnouncement} />
  <Label for="isAnnouncement" variant="option" class="cursor-pointer">Announcement</Label>
</div>
