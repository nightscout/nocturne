import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it } from "vitest";
import { page as pageState } from "$app/state";
import { InsulinActionTimeSource } from "#lib/api/index.js";
import InsulinActionTimeNote from "./InsulinActionTimeNote.svelte";

const sam = { kind: "named", name: "Sam" } as const;

describe("InsulinActionTimeNote", () => {
  it("names the primary insulin whose action time replaces the profile's", async () => {
    await render(InsulinActionTimeNote, {
      actionTime: {
        source: InsulinActionTimeSource.PrimaryInsulin,
        hours: 3.5,
        primaryInsulinName: "Fiasp",
      },
      voice: { kind: "self" },
    });

    const note = page.getByTestId("action-time");
    await expect.element(note).toMatchTextContent(/action time of Fiasp, 3\.5 hours/);
    await expect.element(note).toMatchTextContent(/in place of the value in your profile/);
    await expect.element(note).toMatchTextContent(/does not change your pump or AID app/);
  });

  describe.each([{ kind: "self" } as const, sam, { kind: "neutral" } as const])(
    "about where to change the time, for %o",
    (voice) => {
      const { data } = pageState;
      afterEach(() => {
        pageState.data = data;
      });
      const actionTime = {
        source: InsulinActionTimeSource.PrimaryInsulin,
        hours: 3.5,
        primaryInsulinName: "Fiasp",
      };

      it("sends a person who can change it to the patient settings", async () => {
        pageState.data = { effectivePermissions: ["therapy.readwrite"] };
        await render(InsulinActionTimeNote, { actionTime, voice });

        await expect
          .element(page.getByTestId("action-time"))
          .toMatchTextContent(/You can change the time in\s+patient settings\./);
        await expect.element(page.getByRole("link", { name: "patient settings" })).toBeVisible();
      });

      it("does not tell a reader to change it", async () => {
        pageState.data = { effectivePermissions: ["therapy.read"] };
        await render(InsulinActionTimeNote, { actionTime, voice });

        const note = page.getByTestId("action-time");
        await expect.element(note).toMatchTextContent(/Check the time with/);
        await expect.element(note).not.toMatchTextContent(/change the time/);
        expect(page.getByRole("link").elements()).toHaveLength(0);
      });
    }
  );

  it("says an externally managed profile's time still wins over a picked insulin", async () => {
    await render(InsulinActionTimeNote, {
      actionTime: {
        source: InsulinActionTimeSource.ExternalProfile,
        hours: 6,
        primaryInsulinName: "Fiasp",
      },
      voice: sam,
    });

    const note = page.getByTestId("action-time");
    await expect.element(note).toMatchTextContent(/Sam's profile is managed by another app/);
    await expect.element(note).toMatchTextContent(/its action time, 6 hours/);
    await expect.element(note).toMatchTextContent(/used instead of the action time of Fiasp/);
  });

  it("uses the profile's own value when no insulin is set, not the default", async () => {
    await render(InsulinActionTimeNote, {
      actionTime: { source: InsulinActionTimeSource.Profile, hours: 5 },
      voice: { kind: "neutral" },
    });

    const note = page.getByTestId("action-time");
    await expect.element(note).toMatchTextContent(/action time in the profile, 5 hours/);
    await expect.element(note).not.toMatchTextContent(/default/);
  });

  it.each([
    [
      { kind: "self" } as const,
      /You have not set an insulin, so Nocturne cannot calculate your insulin on board/,
    ],
    [sam, /No insulin is set for Sam, so Nocturne cannot calculate Sam's insulin on board/],
    [
      { kind: "neutral" } as const,
      /No insulin is set, so Nocturne cannot calculate insulin on board/,
    ],
  ])("says insulin on board is unknown when nothing sets an action time", async (voice, text) => {
    await render(InsulinActionTimeNote, {
      actionTime: { source: InsulinActionTimeSource.Unset },
      voice,
    });

    const note = page.getByTestId("action-time");
    await expect.element(note).toMatchTextContent(text);
    await expect.element(note).toMatchTextContent(/rapid-acting insulin in Devices/);
    await expect.element(note).not.toMatchTextContent(/default|hours/);
  });

  it("says a set insulin has no action time when it has none", async () => {
    await render(InsulinActionTimeNote, {
      actionTime: {
        source: InsulinActionTimeSource.Unset,
        primaryInsulinName: "Fiasp",
      },
      voice: sam,
    });

    const note = page.getByTestId("action-time");
    await expect
      .element(note)
      .toMatchTextContent(
        /Fiasp has no action time, so Nocturne cannot calculate insulin on board/
      );
    await expect.element(note).not.toMatchTextContent(/No insulin is set/);
  });

  it.each([{ kind: "self" } as const, sam, { kind: "neutral" } as const])(
    "says an insulin with an action time is not primary, not that no insulin is set",
    async (voice) => {
      await render(InsulinActionTimeNote, {
        actionTime: {
          source: InsulinActionTimeSource.Unset,
          primaryInsulinName: "Fiasp",
          insulinNotPrimary: true,
        },
        voice,
      });

      const note = page.getByTestId("action-time");
      await expect
        .element(note)
        .toMatchTextContent(
          /Fiasp is not the primary insulin, so Nocturne cannot calculate insulin on board/
        );
      await expect
        .element(note)
        .toMatchTextContent(/Make Fiasp the primary insulin in Devices to use its action time/);
      await expect
        .element(note)
        .not.toMatchTextContent(/has no action time|not set an insulin|No insulin is set/);
    }
  );
});
