import { createRawSnippet } from "svelte";
import { beforeAll, describe, expect, it } from "vitest";
import supportedLocales from "@nocturne/locales";
import { loadLocales } from "wuchale/load-utils/server";
import * as main from "@nocturne/translations/main.loader.server.svelte.js";
import { renderInLanguage } from "#lib/test-fixtures/render-in-language.js";
import { CHAPTER_IDS } from "./engine/chapter-ids.js";
import StoryPlayer from "./engine/StoryPlayer.svelte";
import WrappedNotice from "./slides/WrappedNotice.svelte";

const body = createRawSnippet(() => ({ render: () => "<p>Slide</p>" }));

const storyIn = (chapter: string) => [{ kind: "slide", chapter, seconds: 5 }];

const player = (language: (typeof supportedLocales)[number], slides: ReturnType<typeof storyIn>) =>
  renderInLanguage(language, {
    component: StoryPlayer,
    viewProps: {
      slides,
      year: 2026,
      dots: [],
      days: 365,
      rangeLowMgdl: 70,
      rangeHighMgdl: 180,
      slide: body,
    },
  });

const notice = (language: (typeof supportedLocales)[number]) =>
  renderInLanguage(language, { component: WrappedNotice, viewProps: { title: "Notice" } });

describe("the year in review under the production translation transform", () => {
  beforeAll(async () => {
    await loadLocales(main.key, main.loadCount, main.loadCatalog, [...supportedLocales]);
  });

  for (const language of supportedLocales) {
    describe(language, () => {
      it.each(CHAPTER_IDS)("renders the story at a slide in the %s chapter", async (chapter) => {
        await expect(player(language, storyIn(chapter))).resolves.toContain("2026");
      });

      it("renders the story with no slides", async () => {
        await expect(player(language, [])).resolves.toContain("2026");
      });

      it("renders the notice in front of the story", async () => {
        await expect(notice(language)).resolves.toContain("Notice");
      });
    });
  }
});
