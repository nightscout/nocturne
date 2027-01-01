<script lang="ts">
  import alert from "#lib/assets/samsung-tv/alert.webp";
  import connect from "#lib/assets/samsung-tv/connect.webp";
  import home from "#lib/assets/samsung-tv/home.webp";
  import people from "#lib/assets/samsung-tv/people.webp";

  const pictures = { alert, connect, home, people };

  let { name, alt }: { name: keyof typeof pictures; alt: string } = $props();
</script>

<img
  src={pictures[name]}
  {alt}
  width="1920"
  height="1080"
  loading="lazy"
  decoding="async"
  class="not-prose my-6 h-auto w-full rounded-lg ring-1 ring-border/60"
/>
