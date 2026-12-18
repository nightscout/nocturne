<script lang="ts">
  interface Props {
    /** A name the holder of a provider account chose, so it can be long and in any script. */
    name: string;
  }

  const { name }: Props = $props();
</script>

<!-- bdi keeps a right-to-left name from reordering the text around it. -->
<bdi class="inline-block max-w-[min(20rem,100%)] truncate align-bottom" title={name}>{name}</bdi>
