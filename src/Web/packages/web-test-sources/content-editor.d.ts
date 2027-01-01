// Written by hand: the app does not depend on the editor, so it does not have the editor's types.
interface Node {
  nodeSize: number;
}
interface Editor {
  state: { doc: { firstChild: Node; slice(from: number, to: number): unknown } };
  view: { dom: HTMLElement; dragging: unknown };
  destroy(): void;
}
export function createEditor(element: HTMLElement, content: string): Editor;
