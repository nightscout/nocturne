<script lang="ts">
  const { text }: { text: string } = $props();
  const id = $props.id();
</script>

<p {id}>{text}</p>
<p>2</p>
