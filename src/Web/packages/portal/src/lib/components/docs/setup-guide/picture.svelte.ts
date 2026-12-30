import Droplet from "@lucide/svelte/icons/droplet";
import Laptop from "@lucide/svelte/icons/laptop";
import MonitorSmartphone from "@lucide/svelte/icons/monitor-smartphone";
import Pen from "@lucide/svelte/icons/pen";
import Users from "@lucide/svelte/icons/users";
import { selectedOptions, type Reading } from "./answers.js";
import { productOfSystem, type Plan } from "./plan.js";
import { CHAT_APPS, product } from "./products.js";
import { lacksGlucose, sourcesOf, type Connection } from "./progress.js";
import { DISPLAYS, NO_APP, PLACE_IDS, wayInOf } from "./questions.svelte.js";
import type { Answers, Option, PictureNode, QuestionId, SetupPictureModel } from "./types.js";

/** The picture of the setup. It has an empty place for each part that has no answer yet. */
export function pictureOf(reading: Reading, answers: Answers, plan: Plan): SetupPictureModel {
  const selected = (id: QuestionId) => selectedOptions(reading, answers, id);
  const sources = sourcesOf(plan);
  const saysNoApp = selected("app").some(({ id }) => id === NO_APP);
  const node = (
    id: string,
    option: Option,
    needs: readonly (Connection | undefined)[],
    detail?: string
  ): PictureNode => ({
    id,
    needs: needs.filter((need) => need !== undefined),
    title: option.title,
    detail,
    logo: option.logo,
    icon: option.icon,
  });

  const [sensor] = selected("glucose");
  const [pump] = selected("pump");
  // The app of the sensor stands for the sensor itself.
  const [app] = selected("app").filter(({ id }) => id === sources.glucose);
  const [runner] = selected("runner");
  const devices = [
    ...(sensor
      ? [
          sensor.id === "meter"
            ? node("sensor", sensor, ["meter"], "You enter the values")
            : node(
                "sensor",
                sensor,
                [sources.glucose],
                saysNoApp && lacksGlucose(plan) ? "Does not send to Nocturne" : undefined
              ),
        ]
      : []),
    ...(pump ? [node("pump", pump, [sources.insulin])] : []),
  ];
  // An app on the phone sends the data of the devices behind it.
  const { system } = reading.selections;
  const by = reading.asker.pump && system ? productOfSystem(reading.asker.pump, system) : null;
  const hub = by && product(by).role === "app" ? runner : undefined;
  const sends: PictureNode[] = [
    ...(sensor || app ? [] : [{ id: "empty-in", title: "Glucose", icon: Droplet, empty: true }]),
    ...(hub
      ? [node("app", hub, [by ?? undefined])]
      : app
        ? [node("app", app, [sources.glucose])]
        : devices),
    ...(app && !hub && pump ? [node("pump", pump, [sources.insulin])] : []),
    ...(selected("insulin").some(({ id }) => id === "pen")
      ? [{ id: "pen", title: "Pen or syringe", detail: "You enter the doses", icon: Pen }]
      : []),
    ...(reading.selections.start === "nightscout"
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
  const through = hub ? devices : app && sensor ? [node("sensor", sensor, [sources.glucose])] : [];

  const displays = selected("displays");
  const shows: PictureNode[] = selected("places").flatMap((place) => {
    const id = PLACE_IDS.find((known) => known === place.id);
    const there = displays.filter((option) => id && DISPLAYS[id].some((d) => d === option.id));
    // A place where nothing is selected shows the site in the browser.
    return there.length > 0
      ? there.map((option) =>
          node(option.id, option, [DISPLAYS[id!].find((d) => d === option.id)], place.title)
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
    if (id) shows.push(node(id, app, [id], "Alerts"));
  }
  if (shows.length === 0) {
    shows.push({
      id: "empty-out",
      title: "Where you see it",
      icon: MonitorSmartphone,
      empty: true,
    });
  }
  return { through, sends, shows };
}
