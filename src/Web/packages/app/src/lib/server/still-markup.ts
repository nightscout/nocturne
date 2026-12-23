import type { Component } from "svelte";
import { render } from "svelte/server";

/**
 * `markup` with its comments removed: nothing hydrates it, and an empty comment at its top level
 * would end the `{@html}` block it is placed with early, which fails the whole app's hydration.
 */
export function withoutComments(markup: string): string {
  // Repeated until nothing changes, so no comment can be formed from the pieces a pass leaves.
  let previous: string;
  let result = markup;
  do {
    previous = result;
    result = result.replace(/<!--[\s\S]*?-->/g, "");
  } while (result !== previous);
  return result;
}

/**
 * What `component` renders, as markup for `{@html}`. `idPrefix` keeps its ids apart from the
 * page's.
 */
export function stillMarkup<Props extends object>(
  component: Component<Props>,
  props: Props,
  context: Map<unknown, unknown>,
  idPrefix: string
): string {
  return withoutComments(render(component, { props, context, idPrefix }).body);
}
