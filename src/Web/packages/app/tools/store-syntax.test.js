import { svelteConfig } from "@nocturne/eslint-config";
import { Linter } from "eslint";
import { expect, it } from "vitest";

/** @param {string} code */
const storeReads = (code) =>
  new Linter()
    .verify(code, svelteConfig(), "src/lib/Example.svelte")
    .filter(({ message }) => message.includes("svelte store"))
    .map(({ line }) => line);

it("refuses a store read in the script, the markup and a binding", () => {
  const code = `<script lang="ts">
  import { page } from "$app/state";
  const path = $page.url;
</script>
{$page.url}{path}
<Field bind:value={$page} />`;
  expect(storeReads(code)).toEqual([3, 5, 6]);
});

it("refuses a store read named after a rune", () => {
  const code = `<script lang="ts">
  import { host, state } from "./values";
  const name: string = $host;
  const first = $state.first;
</script>
{$state}{name}{first}{host}{state}`;
  expect(storeReads(code)).toEqual([3, 4, 6]);
});

it("allows runes, and names with a $ that are not reads", () => {
  const code = `<script lang="ts">
  interface Row { $type: string }
  let { value = $bindable() }: Props = $props();
  let count = $state(0);
  const list = $state.raw<Row[]>([]);
  const doubled = $derived.by(() => count * 2);
  $effect.pre(() => $inspect(doubled).with(console.log));
  const id = $props.id();
  const event = { $type: "row" };
  const type = event.$type;
  $host().dispatchEvent(new Event(type));
</script>
{type}{value}{id}{list.length}`;
  expect(storeReads(code)).toEqual([]);
});
