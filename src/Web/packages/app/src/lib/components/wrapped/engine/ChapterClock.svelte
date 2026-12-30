<!-- The hour the story has reached. Each digit rolls to its new value. -->
<script lang="ts">
  let { time }: { time: string } = $props();

  const DIGITS = "0123456789";
  const reel = DIGITS.split("");
  const glyphs = $derived(
    time.split("").map((ch, i) => ({ ch, key: i, digit: DIGITS.includes(ch) }))
  );
</script>

<span>
  <span class="sr-only">{time}</span>
  <span class="clock" aria-hidden="true">
    {#each glyphs as glyph (glyph.key)}
      {#if glyph.digit}
        <span class="digit">
          <span class="reel translate-y-(--roll)" style:--roll="-{Number(glyph.ch) * 10}%">
            {#each reel as d (d)}<span>{d}</span>{/each}
          </span>
        </span>
      {:else}
        <span class="sep">{glyph.ch}</span>
      {/if}
    {/each}
  </span>
</span>

<style>
  .clock {
    display: inline-flex;
    font-weight: 600;
    font-size: 22px;
    line-height: 1;
    font-variant-numeric: tabular-nums;
  }
  .digit {
    display: inline-block;
    height: 1em;
    /* As wide as the reel's widest digit, and open at the sides, where a round digit can lean out. */
    overflow-x: visible;
    overflow-y: clip;
    text-align: center;
  }
  .reel {
    display: flex;
    flex-direction: column;
    transition: translate 1.2s cubic-bezier(0.65, 0, 0.35, 1);
  }
  .reel span {
    height: 1em;
  }
  .sep {
    opacity: 0.7;
    width: 0.3em;
    text-align: center;
  }
  @media (prefers-reduced-motion: reduce) {
    .reel {
      transition: none;
    }
  }
</style>
