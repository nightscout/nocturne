<script lang="ts">
  import type { NodeViewProps } from "@tiptap/core";

  const { editor }: NodeViewProps = $props();

  import { Button, buttonVariants } from "@nocturne/ui/ui/button";
  import { Input } from "@nocturne/ui/ui/input";
  import * as Popover from "@nocturne/ui/ui/popover";
  import * as Tabs from "@nocturne/ui/ui/tabs";
  import Loader from "@lucide/svelte/icons/loader";
  import Audio from "@lucide/svelte/icons/audio-lines";
  import { NodeViewWrapper } from "svelte-tiptap";
  import { FileType } from "../../utils.ts";
  import { toast } from "svelte-sonner";
  import strings from "../../strings.ts";

  let open = $state(false);
  let audioUrl = $state("");
  let isUploading = $state(false);

  function handleSubmit(e: Event) {
    e.preventDefault();
    open = false;
    editor.chain().focus().setAudio(audioUrl).run();
  }

  /** Put your own implementation of the local file getter. */
  async function openFileDialog() {
    isUploading = true;
    try {
      const file = await editor.storage.fileDrop.localFileGetter(FileType.AUDIO);
      if (file) {
        editor.chain().focus().setAudio(file).run();
      }
    } catch {
      isUploading = true;
      try {
        const file = await editor.storage.fileDrop.localFileGetter(FileType.AUDIO);
        if (file) {
          editor.chain().focus().setAudio(file).run();
        }
      } catch (e) {
        console.error(e);
        toast.error(strings.extension.audio.openError);
      } finally {
        isUploading = false;
      }
    }
  }
</script>

<NodeViewWrapper
  as="div"
  contenteditable="false"
  class={buttonVariants({
    variant: "secondary",
    class: "relative my-4! select-none w-full justify-start p-6",
  })}
  draggable={true}
  onclick={() => {
    open = true;
  }}
>
  {#if isUploading}
    <Loader class="text-primary animate-spin" />
    <span>{strings.extension.audio.uploadProcessing}</span>
  {:else}
    <Audio />
    <span>{strings.extension.audio.insertPlaceholder}</span>
  {/if}
  <Popover.Root bind:open>
    <Popover.Trigger class="sr-only absolute left-1/2">
      {strings.extension.audio.openButton}
    </Popover.Trigger>
    <Popover.Content
      onCloseAutoFocus={(e) => e.preventDefault()}
      contenteditable={false}
      class="w-96 p-0"
      portalProps={{ disabled: true, to: undefined }}
    >
      <Tabs.Root value="local">
        <Tabs.List>
          <Tabs.Trigger value="local">{strings.extension.audio.uploadTab}</Tabs.Trigger>
          <Tabs.Trigger value="url">{strings.extension.audio.embedLinkTab}</Tabs.Trigger>
        </Tabs.List>
        <Tabs.Content value="local" class="py-2">
          <Button class="w-full" onclick={openFileDialog}>
            {strings.extension.audio.uploadButton}
          </Button>
        </Tabs.Content>
        <Tabs.Content value="url" class="py-2">
          <form onsubmit={handleSubmit} class="flex flex-col gap-2">
            <Input
              placeholder={strings.extension.audio.embedLinkPlaceholder}
              bind:value={audioUrl}
              required
              type="url"
            />
            <Button type="submit">{strings.extension.audio.embedLinkButton}</Button>
          </form>
        </Tabs.Content>
      </Tabs.Root>
    </Popover.Content>
  </Popover.Root>
</NodeViewWrapper>
