<script lang="ts">
    import CopyButton from "./CopyButton.svelte";

    interface Props {
        code: string;
        class?: string;
        maxHeight?: string;
    }

    let { code, class: className = "", maxHeight }: Props = $props();
</script>

<div class="relative group rounded-lg bg-muted/50 border border-border/60 {className}">
    <!-- Shown at rest where nothing can hover (touch screens), and to a keyboard. -->
    <div class="absolute right-2 top-2 transition-opacity [@media(hover:hover)]:opacity-0 group-hover:opacity-100 group-focus-within:opacity-100">
        <CopyButton text={code} />
    </div>
    <pre
        class="p-3 text-sm overflow-x-auto max-h-(--code-max-h)"
        style:--code-max-h={maxHeight}
    ><code>{code}</code></pre>
</div>
