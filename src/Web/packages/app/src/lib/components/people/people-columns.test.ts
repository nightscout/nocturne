import { describe, expect, it } from "vitest";
import { PeopleColumn, PeopleLens, type PeopleView } from "@nocturne/api-client";
import { PeopleViewRequestSchema } from "@nocturne/api-client/schemas";
import {
  DEFAULT_COLUMNS,
  LENS_COLUMNS,
  columnsIn,
  decodeColumns,
  encodeColumns,
  isDefaultColumns,
  rowGrid,
  withColumn,
} from "./people-columns.js";
import {
  EMPTY_QUERY,
  PLAIN,
  isWorthKeeping,
  pageUrl,
  readUnsaved,
  shownOf,
  shownOfView,
  unsavedOf,
  viewRequest,
  withColumns,
  withLens,
  writeUnsaved,
} from "./people-query.js";
import { EVERYONE } from "./people-tab.js";

const VIEW = "0193b6a0-0000-7000-8000-0000000000f1";

function savedView(overrides: Partial<PeopleView> = {}): PeopleView {
  return { id: VIEW, name: "On board", lens: PeopleLens.Now, ...overrides };
}

describe("the columns of each lens", () => {
  it("gives every column to exactly one lens", () => {
    const all = [...LENS_COLUMNS.now, ...LENS_COLUMNS.review];
    expect(new Set(all).size).toBe(all.length);
    expect([...all].sort()).toEqual(Object.values(PeopleColumn).sort());
  });

  it("shows insulin and carbs on board in the Now lens, and no reading age, when the viewer chose none", () => {
    expect(DEFAULT_COLUMNS.now).toContain(PeopleColumn.Iob);
    expect(DEFAULT_COLUMNS.now).toContain(PeopleColumn.Cob);
    expect(DEFAULT_COLUMNS.now).not.toContain(PeopleColumn.ReadingAge);
    expect(LENS_COLUMNS.now).toContain(PeopleColumn.ReadingAge);
  });

  it("keeps a lens's own columns to that lens, in the table's order", () => {
    for (const lens of ["now", "review"] as const) {
      expect(columnsIn(lens, DEFAULT_COLUMNS[lens])).toEqual(DEFAULT_COLUMNS[lens]);
    }
    expect(
      columnsIn("now", [PeopleColumn.Cob, PeopleColumn.Gmi, PeopleColumn.Glucose, PeopleColumn.Cob])
    ).toEqual([PeopleColumn.Glucose, PeopleColumn.Cob]);
  });

  it("switches one column on or off and leaves the others", () => {
    const some = [PeopleColumn.Glucose, PeopleColumn.Alerts];
    expect(withColumn("now", some, PeopleColumn.Iob, true)).toEqual([
      PeopleColumn.Glucose,
      PeopleColumn.Alerts,
      PeopleColumn.Iob,
    ]);
    expect(withColumn("now", some, PeopleColumn.Glucose, false)).toEqual([PeopleColumn.Alerts]);
    expect(withColumn("now", some, PeopleColumn.Glucose, true)).toEqual(some);
  });

  it("writes columns to an address and reads the same columns back, without a word it cannot read", () => {
    const columns = [PeopleColumn.Glucose, PeopleColumn.ReadingAge, PeopleColumn.PumpBattery];
    expect(encodeColumns(columns)).toBe("glucose.reading-age.pump-battery");
    expect(decodeColumns(encodeColumns(columns))).toEqual(columns);
    expect(decodeColumns("iob.bogus..glucose")).toEqual([PeopleColumn.Glucose, PeopleColumn.Iob]);
    expect(decodeColumns("")).toEqual([]);
  });
});

describe("the grid of the columns shown", () => {
  it("has a track for the person and for each column, and leaves a chart column to the widest layout", () => {
    const columns = [PeopleColumn.Glucose, PeopleColumn.RecentGlucose, PeopleColumn.Iob];
    expect(rowGrid(columns, true).template).toBe("minmax(8rem,1fr) 9rem 10rem 4.5rem");
    expect(rowGrid(columns, false).template).toBe("minmax(8rem,1fr) 9rem 4.5rem");
  });

  it("fits the default columns of each lens in the width its layout starts at", () => {
    const rem = (width: string) => Number(width.replace("rem", ""));
    for (const lens of ["now", "review"] as const) {
      expect(rem(rowGrid(DEFAULT_COLUMNS[lens], false).minWidth)).toBeLessThanOrEqual(42);
      expect(rem(rowGrid(DEFAULT_COLUMNS[lens], true).minWidth)).toBeLessThanOrEqual(56);
    }
  });
});

describe("the columns a tab shows", () => {
  const chosen = [PeopleColumn.Glucose, PeopleColumn.Iob];

  it("are the lens's own for Everyone, and a view's own for a view", () => {
    expect(PLAIN.columns).toEqual(DEFAULT_COLUMNS.now);
    expect(shownOfView(savedView({ columns: chosen })).columns).toEqual(chosen);
    expect(shownOfView(savedView()).columns).toEqual(DEFAULT_COLUMNS.now);
    expect(shownOfView(savedView({ columns: [PeopleColumn.Gmi] })).columns).toEqual(
      DEFAULT_COLUMNS.now
    );
  });

  it("holds a change of columns in the address and reads the same columns back", () => {
    const shown = withColumns(PLAIN, chosen);
    const unsaved = unsavedOf(PLAIN, shown);
    expect(unsaved).toEqual({ columns: chosen });

    const url = pageUrl(
      { href: "http://localhost/people" },
      { tab: EVERYONE, unsaved, person: null }
    );
    expect(url.search).toBe("?cols=glucose.iob");
    expect(shownOf(PLAIN, readUnsaved(url.searchParams))).toEqual(shown);
  });

  it("holds nothing in the address for the columns the tab has already", () => {
    const own = shownOfView(savedView({ columns: chosen }));
    expect(unsavedOf(own, withColumns(own, chosen))).toEqual({});
    expect(unsavedOf(own, withColumns(own, [...DEFAULT_COLUMNS.now]))).toEqual({
      columns: DEFAULT_COLUMNS.now,
    });
    expect(writeUnsaved(new URL("http://localhost/people"), {}).search).toBe("");
  });

  it("never shows no column, whatever the address holds", () => {
    expect(withColumns(PLAIN, [])).toBe(PLAIN);
    expect(withColumns(PLAIN, [PeopleColumn.Gmi])).toBe(PLAIN);
    expect(readUnsaved(new URLSearchParams("cols=bogus"))).toEqual({});
    expect(shownOf(PLAIN, readUnsaved(new URLSearchParams("cols=gmi.cv"))).columns).toEqual(
      DEFAULT_COLUMNS.now
    );
  });

  it("shows the other lens with its own columns, and a view's lens with the view's again", () => {
    const own = shownOfView(savedView({ columns: chosen }));
    const review = withLens(own, "review", 14, own);
    expect(review.columns).toEqual(DEFAULT_COLUMNS.review);
    expect(unsavedOf(own, review)).toEqual({ lens: "review", days: 14 });

    const back = withLens(review, "now", 14, own);
    expect(back.columns).toEqual(chosen);
    expect(unsavedOf(own, back)).toEqual({});
  });

  it("keeps a choice of columns for each lens through a switch of lens and the address", () => {
    const now = withColumns(PLAIN, chosen);
    const review = withColumns(withLens(now, "review", 14, PLAIN), [PeopleColumn.Gri]);
    expect(review.columns).toEqual([PeopleColumn.Gri]);

    const unsaved = unsavedOf(PLAIN, review);
    expect(unsaved.columns).toEqual([...chosen, PeopleColumn.Gri]);
    const url = writeUnsaved(new URL("http://localhost/people"), unsaved);
    expect(url.searchParams.get("cols")).toBe("glucose.iob.gri");

    const read = shownOf(PLAIN, readUnsaved(url.searchParams));
    expect(read.columns).toEqual([PeopleColumn.Gri]);
    const back = withLens(read, "now", 14, PLAIN);
    expect(back.columns).toEqual(chosen);
    expect(unsavedOf(PLAIN, back)).toEqual({ columns: [...chosen, PeopleColumn.Gri] });
    expect(viewRequest("On board", back).columns).toEqual(chosen);
  });

  it("reads the address's columns for the lens shown only", () => {
    const shown = shownOf(
      PLAIN,
      readUnsaved(new URLSearchParams("lens=review&days=30&cols=gri.wear.glucose"))
    );
    expect(shown.columns).toEqual([PeopleColumn.Gri, PeopleColumn.Wear]);
  });
});

describe("the columns a view keeps", () => {
  it("are sent only when they are not the lens's own", () => {
    expect(viewRequest("Plain", PLAIN)).not.toHaveProperty("columns");
    const request = viewRequest(
      "On board",
      withColumns(PLAIN, [PeopleColumn.Iob, PeopleColumn.Glucose])
    );
    expect(request.columns).toEqual([PeopleColumn.Glucose, PeopleColumn.Iob]);
    expect(PeopleViewRequestSchema.safeParse(request).success).toBe(true);
  });

  it("are something a new view can keep", () => {
    expect(isWorthKeeping({ ...PLAIN, query: EMPTY_QUERY })).toBe(false);
    expect(isWorthKeeping(withColumns(PLAIN, [PeopleColumn.Glucose]))).toBe(true);
    expect(isDefaultColumns("now", DEFAULT_COLUMNS.now)).toBe(true);
  });
});
