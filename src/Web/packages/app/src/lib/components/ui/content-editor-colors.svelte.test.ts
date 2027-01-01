import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { render } from "vitest-browser-svelte";
import { createRawSnippet } from "svelte";
import { userEvent } from "vitest/browser";
import {
  createEditor,
  MediaExtended,
  QuickColors,
  SlashCommandList,
} from "@nocturne/web-test-sources/content-editor";
import "@nocturne/web-test-sources/content-editor.css";
import {
  forceColors,
  markAround,
  markedBy,
  painted,
  still,
} from "#lib/test-utils/forced-colors.js";

/* The editor of the site's content, whose own tests have no browser. */
describe("the editor of site content", () => {
  let holder: HTMLElement;
  let editor: ReturnType<typeof createEditor> | undefined;

  beforeEach(() => {
    document.head.append(still);
    holder = document.createElement("div");
    holder.className = "edra-editor";
    holder.style.cssText = "position: relative; padding: 20px; color: rgb(0, 0, 200)";
    document.body.append(holder);
  });
  afterEach(async () => {
    editor?.destroy();
    holder.remove();
    still.remove();
    await forceColors(false);
  });

  const open = (content: string) => (editor = createEditor(holder, content));

  /** Holds the first block over the start of the third, and returns the line that shows there. */
  function dragFirstBlock(): HTMLElement {
    const { view, state } = open("<p>One</p><p>Two</p><p>Three</p>");
    view.dragging = { slice: state.doc.slice(0, state.doc.firstChild.nodeSize), move: true };
    const third = view.dom.children[2]!.getBoundingClientRect();
    view.dom.dispatchEvent(
      new DragEvent("dragover", {
        bubbles: true,
        cancelable: true,
        clientX: third.left + 1,
        clientY: third.top + 1,
        dataTransfer: new DataTransfer(),
      })
    );
    return holder.querySelector<HTMLElement>(".prosemirror-dropcursor-block")!;
  }

  it.each(["light", "dark"] as const)(
    "shows where a dragged block lands, %s palette",
    async (palette) => {
      await forceColors(palette);
      const line = dragFirstBlock();
      line.hidden = true;
      const without = await painted();
      line.hidden = false;

      expect(markAround(line, without, await painted(), { reach: 1 })).toBeGreaterThan(0.4);
    }
  );

  it("draws that line as before with other colors", () => {
    const { backgroundColor, height } = getComputedStyle(dragFirstBlock());

    expect([backgroundColor, height]).toEqual(["rgb(0, 0, 200)", "1px"]);
  });

  it("shows a finished task apart from an open one", async () => {
    await forceColors("light");
    const tasks = ["true", "false"].map(
      (done) => `<li data-type="taskItem" data-checked="${done}"><p>Task</p></li>`
    );
    open(`<ul data-type="taskList">${tasks.join("")}</ul>`);
    // The editor draws its tasks again once it is there.
    await expect.poll(() => holder.querySelector("input")?.getBoundingClientRect().width).toBe(20);
    const image = await painted();
    const [done, todo] = holder.querySelectorAll("input");

    const was = todo.getBoundingClientRect();
    expect(markAround(done, image, image, { reach: 0, was })).toBeGreaterThan(0.5);
  });

  it("shows the edge of a table column that is resized", async () => {
    await forceColors("light");
    // The editor makes the edge only under a pointer that stays there.
    holder.innerHTML = `<div class="ProseMirror"><table><tbody><tr><td>
      <p>One</p></td><td><p>Two</p></td></tr></tbody></table></div>`;
    const edge = Object.assign(document.createElement("div"), {
      className: "column-resize-handle",
    });
    const without = await painted();
    holder.querySelector("td")!.append(edge);

    expect(markAround(edge, without, await painted(), { reach: 0 })).toBeGreaterThan(0.4);
  });

  it.each([
    ["cell", "td", "selectedCell"],
    ["column grip", ".grip-column", "selected"],
    ["row grip", ".grip-row", "selected"],
  ])("marks a selected table %s", async (_, selector, chosen) => {
    holder.innerHTML = `<div class="ProseMirror"><div class="tableWrapper"><table><tbody><tr><td>
      <p>One</p><a class="grip-column" style="opacity: 1"></a><a class="grip-row" style="opacity: 1"></a>
      </td></tr></tbody></table></div></div>`;
    const part = holder.querySelector(selector)!;

    expect(await markedBy(part, () => part.classList.add(chosen))).toBeGreaterThan(1.5);
  });

  it("marks the command of the slash menu that Enter runs", async () => {
    const commands = ["Heading", "Table"].map((tooltip) => ({
      tooltip,
      icon: createRawSnippet(() => ({ render: () => "<i></i>" })),
    }));
    const { container } = await render(SlashCommandList, {
      props: { props: { items: [{ title: "Blocks", commands }], command: () => {} } },
    });
    const table = container.querySelectorAll("button")[1]!;

    expect(await markedBy(table, () => userEvent.keyboard("{ArrowDown}"))).toBeGreaterThan(1.5);
  });

  it("marks a selected picture", async () => {
    const node = { attrs: { width: "50%", align: "left", title: null } };
    const { container, rerender } = await render(MediaExtended, {
      props: {
        node,
        selected: false,
        editor: { isEditable: false },
        children: createRawSnippet(() => ({ render: () => `<div style="height: 60px"></div>` })),
      },
      context: new Map([["TipTapNodeView", {}]]),
    });
    container.style.padding = "20px";
    const picture = container.querySelector("[data-node-view-wrapper]")!;
    await forceColors("light");
    const before = await painted();
    await rerender({ selected: true });

    expect(markAround(picture, before, await painted())).toBeGreaterThan(1.5);
  });

  /** The mean color painted in a box. */
  function meanIn({ left, top, width, height }: DOMRect, image: ImageData): string {
    const sum = [0, 0, 0];
    for (let y = 0; y < height; y++)
      for (let x = 0; x < width; x++) {
        const at = (Math.floor(top + y) * image.width + Math.floor(left + x)) * 4;
        sum.forEach((_, k) => (sum[k]! += image.data[at + k]!));
      }
    return String(sum.map((total) => Math.round(total / (width * height))));
  }

  it.each(["light", "dark"] as const)(
    "shows each text and highlight color apart from the others, %s palette",
    async (palette) => {
      await forceColors(palette);
      const editor = { getAttributes: () => ({}), isActive: () => false };
      const { container } = await render(QuickColors, { props: { editor } });
      await userEvent.click(container.querySelector("button")!);
      await expect.poll(() => document.querySelectorAll("[data-slot=toggle]").length).toBe(20);
      await userEvent.unhover(document.body);
      // The first of each ten takes the color away.
      const swatches = [...document.querySelectorAll("[data-slot=toggle]")].filter(
        (_, i) => i % 10
      );
      const image = await painted();
      const means = swatches.map((swatch) => meanIn(swatch.getBoundingClientRect(), image));

      expect(new Set(means).size).toBe(18);
    }
  );

  it("keeps the sample beside a color code", async () => {
    await forceColors("light");
    holder.innerHTML = `<span class="color" style="--color: rgb(180, 0, 90)">#b4005a</span>`;
    const { left, top, height } = holder.firstElementChild!.getBoundingClientRect();

    const sample = new DOMRect(left + 5, top + height / 2 - 2, 4, 4);
    expect(meanIn(sample, await painted())).toBe("180,0,90");
  });
});
