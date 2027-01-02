import Droplet from "@lucide/svelte/icons/droplet";
import Laptop from "@lucide/svelte/icons/laptop";
import MonitorSmartphone from "@lucide/svelte/icons/monitor-smartphone";
import Pen from "@lucide/svelte/icons/pen";
import Smartphone from "@lucide/svelte/icons/smartphone";
import Users from "@lucide/svelte/icons/users";
import { selectedOptions, type Reading } from "./answers.js";
import { matrix } from "./matrix.js";
import { isOpenSource, productOfSystem, type Plan } from "./plan.js";
import { CHAT_APPS, MORE_SOURCES, SENSOR_ACCOUNT, SENSOR_ROUTE, product } from "./products.js";
import { lacksGlucose, type Connection } from "./progress.js";
import { DISPLAYS, MAKER_APP, NO_APP, PLACE_IDS, wayInOf } from "./questions.svelte.js";
import { noWayDetail } from "./text.svelte.js";
import type { Answers, Option, PictureNode, QuestionId, SetupPictureModel } from "./types.js";

/** The picture of the setup. It has an empty place for each part that has no answer yet. */
export function pictureOf(reading: Reading, answers: Answers, plan: Plan): SetupPictureModel {
  const selected = (id: QuestionId) => selectedOptions(reading, answers, id);
  const { sources } = plan;
  const node = (
    id: string,
    option: Option,
    needs: readonly (Connection | undefined)[],
    more: Partial<PictureNode> = {}
  ): PictureNode => ({
    id,
    needs: needs.filter((need) => need !== undefined),
    title: option.title,
    logo: option.logo,
    icon: option.icon,
    ...more,
  });

  const [measures] = selected("glucose");
  const [pumpOption] = selected("pump");
  const [app] = selected("app");
  const { pump, sensor } = reading.asker;
  const { system } = reading.selections;
  const by = pump && system ? productOfSystem(pump, system) : null;
  const waitsForRunner = pump !== undefined && !system;
  /** An app on the phone sends the data of the devices behind it. */
  const hub = by && product(by).role === "app" ? by : undefined;
  /** The pump gets the glucose from the sensor, and its account has both. */
  const pumpReads =
    !hub && by !== null && sources.glucose === by && matrix.pumpReads(pump!, sensor!);

  function readerOf(): PictureNode | undefined {
    if (!app || app.id === NO_APP || pumpReads || glucoseWaits) return undefined;
    const route =
      hub && sensor && system && isOpenSource(system) ? SENSOR_ROUTE[system][sensor] : undefined;
    if (route === "itself") return undefined;
    const reader = node("reader", app, [sources.glucose], { behind: sensors });
    if (app.id !== MAKER_APP) return reader;
    const { makerApp, sensorMaker } = reading.asker;
    const passesOn = hub
      ? route === "maker-app"
      : sensor && sources.glucose && sources.glucose === SENSOR_ACCOUNT[sensor];
    if (!passesOn) return undefined;
    // The sensor beside it has the logo of the maker.
    return {
      ...reader,
      title: makerApp ? `${makerApp} app` : `App from ${sensorMaker}`,
      logo: undefined,
      icon: Smartphone,
    };
  }

  const meter: PictureNode[] =
    measures?.id === "meter"
      ? [node("sensor", measures, ["meter"], { detail: "You enter the values", silent: true })]
      : [];
  const hasNoSource = lacksGlucose(plan);
  const nightscoutSends = reading.selections.start === "nightscout" && !plan.nightscoutIsOff;
  // The part that gets the glucose asks what runs the pump or what reads the sensor, so nobody
  // selected a way yet.
  const glucoseWaits = plan.chapters.some(
    ({ id, status }) => (id === "glucose" || id === "first-reading") && status === "needs-answer"
  );
  const open = { detail: "Needs an answer first", silent: true, apart: true };
  const noWay = {
    detail: noWayDetail(nightscoutSends),
    silent: true,
    apart: true,
  };
  const sensors: PictureNode[] =
    measures && meter.length === 0
      ? [
          node(
            "sensor",
            measures,
            [sources.glucose],
            glucoseWaits
              ? open
              : !hasNoSource
                ? {}
                : app?.id === NO_APP
                  ? { detail: "Does not send to Nocturne", silent: true, apart: true }
                  : noWay
          ),
        ]
      : [];
  const reader = readerOf();
  const glucose: PictureNode[] = reader
    ? [reader]
    : sensors.length + meter.length > 0
      ? sensors
      : [{ id: "empty-in", title: "Glucose", icon: Droplet, empty: true }];
  const insulin = plan.chapters.find(({ id }) => id === "insulin");
  const pumpHasNoWay = insulin?.status === "not-yet" && insulin.waitsFor.length === 0;
  const pumps = pumpOption
    ? [
        node(
          "pump",
          pumpOption,
          [sources.insulin ?? (pumpReads ? sources.glucose : undefined)],
          // Nobody selected a way yet, also when the selected app is for another phone.
          waitsForRunner ? open : pumpHasNoWay ? noWay : {}
        ),
      ]
    : [];
  const [runner] = selected("runner");
  const added = plan.chapters.flatMap(({ steps }) => steps.map((step) => step.product));

  const sends: PictureNode[] = [
    ...(hub
      ? [node("app", runner, [hub], { behind: [...glucose, ...pumps] })]
      : pumpReads
        ? pumps.map((each) => ({ ...each, behind: glucose }))
        : [...glucose, ...pumps]),
    ...meter,
    ...(selected("insulin").some(({ id }) => id === "pen")
      ? [
          {
            id: "pen",
            title: "Pen or syringe",
            detail: "You enter the doses",
            icon: Pen,
            silent: true,
          },
        ]
      : []),
    ...selected("more")
      .filter(({ id }) => added.some((known) => known === id))
      .map((option) =>
        node(
          option.id,
          option,
          [MORE_SOURCES.find((known) => known === option.id)],
          plan.leftOut.some(({ what, later }) => later && what === option.id)
            ? { detail: "After Nightscout is off" }
            : {}
        )
      ),
    ...(nightscoutSends
      ? [
          {
            id: "nightscout",
            title: "Nightscout",
            detail: "Stays on",
            logo: "nightscout",
            needs: ["nightscout" as const],
          },
        ]
      : []),
  ];

  const displays = selected("displays");
  const shows: PictureNode[] = selected("places").flatMap((place) => {
    const id = PLACE_IDS.find((known) => known === place.id);
    const there = displays.filter((option) => id && DISPLAYS[id].some((d) => d === option.id));
    // A place where nothing is selected shows the site in the browser.
    return there.length > 0
      ? there.map((option) =>
          node(option.id, option, [DISPLAYS[id!].find((d) => d === option.id)], {
            detail: place.title,
          })
        )
      : [{ ...node(`place-${place.id}`, place, ["nocturne"]), icon: place.icon ?? Laptop }];
  });
  const people = selected("people").filter(({ id }) => id !== "nobody");
  if (people.length > 0) {
    shows.push({
      id: "people",
      title: people.length === 1 ? people[0].title : "Other people",
      detail: people.length === 1 ? undefined : people.map(({ title }) => title).join(", "),
      icon: Users,
      needs: people.flatMap(({ id }) => wayInOf(id) ?? []),
    });
  }
  for (const app of selected("chat")) {
    const id = CHAT_APPS.find((known) => known === app.id);
    if (id) shows.push(node(id, app, [id], { detail: "Alerts" }));
  }
  if (shows.length === 0) {
    shows.push({
      id: "empty-out",
      title: "Where you see it",
      icon: MonitorSmartphone,
      empty: true,
    });
  }
  return { sends, shows };
}

/** One part that sends data, in the order of the picture: what is behind a part comes before it. */
export interface PictureRow {
  readonly node: PictureNode;
  /** 1 for a part that sends to Nocturne itself. */
  readonly depth: number;
  /** The parts beside it, with itself. */
  readonly beside: readonly PictureNode[];
  /** The part that gets its data. Missing for Nocturne. */
  readonly to?: PictureNode;
}

export const rowsOf = (nodes: readonly PictureNode[], to?: PictureNode, depth = 1): PictureRow[] =>
  nodes.flatMap((node) => [
    ...rowsOf(node.behind ?? [], node, depth + 1),
    { node, depth, beside: nodes, to },
  ]);

/** The same picture in words: the way of each sensor and pump to Nocturne, and what comes after. */
export function pictureText({ sends, shows }: SetupPictureModel): string {
  const waysOf = (node: PictureNode): string[] => {
    const behind = (node.behind ?? []).filter(({ empty }) => !empty);
    if (behind.length === 0) return [node.title];
    return behind.flatMap(waysOf).map((way) => `${way}, then ${node.title}`);
  };
  const ways = sends
    .filter(({ empty }) => !empty)
    .flatMap((node) =>
      node.silent
        ? [`${node.title}: ${node.detail}.`]
        : waysOf(node).map((way) => `${way}, then Nocturne.`)
    );
  const after = shows.filter(({ empty }) => !empty).map(({ title }) => title);
  return [...ways, ...(after.length > 0 ? [`After Nocturne: ${after.join(", ")}.`] : [])].join(" ");
}
