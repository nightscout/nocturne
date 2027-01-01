// Written by hand: the app does not depend on the editor, so it does not have the editor's types.
import type { Component } from "svelte";

interface Node {
  nodeSize: number;
}
interface Editor {
  state: { doc: { firstChild: Node; slice(from: number, to: number): unknown } };
  view: { dom: HTMLElement; dragging: unknown };
  destroy(): void;
}
export function createEditor(element: HTMLElement, content: string): Editor;
export const MediaExtended: Component<Record<string, unknown>>;
export const QuickColors: Component<Record<string, unknown>>;
export const SlashCommandList: Component<{ props: Record<string, unknown> }>;
