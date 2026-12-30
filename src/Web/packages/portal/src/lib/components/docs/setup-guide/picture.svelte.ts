import Droplet from "@lucide/svelte/icons/droplet";
import Laptop from "@lucide/svelte/icons/laptop";
import MonitorSmartphone from "@lucide/svelte/icons/monitor-smartphone";
import Pen from "@lucide/svelte/icons/pen";
import Users from "@lucide/svelte/icons/users";
import { selectedOptions, type Reading } from "./answers.js";
import { productOfSystem } from "./plan.js";
import { product } from "./products.js";
import { DISPLAYS, PLACE_IDS } from "./questions.svelte.js";
import type { Answers, Option, PictureNode, QuestionId, SetupPictureModel } from "./types.js";

/** The picture of the setup. It has an empty place for each part that has no answer yet. */
export function pictureOf(reading: Reading, answers: Answers): SetupPictureModel {
  const selected = (id: QuestionId) => selectedOptions(reading, answers, id);
  const node = (id: string, option: Option, detail?: string): PictureNode => ({
    id,
    title: option.title,
    detail,
    logo: option.logo,
    icon: option.icon,
  });

  const [sensor] = selected("glucose");
  const [pump] = selected("pump");
  const [app] = selected("app");
  const [runner] = selected("runner");
  const devices = [
    ...(sensor
      ? [node("sensor", sensor, sensor.id === "meter" ? "You enter the values" : undefined)]
      : []),
    ...(pump ? [node("pump", pump)] : []),
  ];
  // An app on the phone sends the data of the devices behind it.
  const { system } = reading.selections;
  const by = reading.asker.pump && system ? productOfSystem(reading.asker.pump, system) : null;
  const hub = by && product(by).role === "app" ? runner : undefined;
  const sends: PictureNode[] = [
    ...(sensor ? [] : [{ id: "empty-in", title: "Glucose", icon: Droplet, empty: true }]),
    ...(hub ? [node("app", hub)] : app ? [node("app", app)] : devices),
    ...(app && !hub && pump ? [node("pump", pump)] : []),
    ...(selected("insulin").some(({ id }) => id === "pen")
      ? [{ id: "pen", title: "Pen or syringe", detail: "You enter the doses", icon: Pen }]
      : []),
    ...(reading.selections.start === "nightscout"
      ? [{ id: "nightscout", title: "Nightscout", detail: "Stays on", logo: "nightscout" }]
      : []),
  ];
  const through = hub ? devices : app && sensor ? [node("sensor", sensor)] : [];

  const displays = selected("displays");
  const shows: PictureNode[] = selected("places").flatMap((place) => {
    const id = PLACE_IDS.find((known) => known === place.id);
    const there = displays.filter((option) => id && DISPLAYS[id].some((d) => d === option.id));
    // A place where nothing is selected shows the site in the browser.
    return there.length > 0
      ? there.map((option) => node(option.id, option, place.title))
      : [{ ...node(`place-${place.id}`, place), icon: place.icon ?? Laptop }];
  });
  const people = selected("people").filter(({ id }) => id !== "nobody");
  if (people.length > 0) {
    shows.push({
      id: "people",
      title: people.length === 1 ? people[0].title : "Other people",
      detail: people.length === 1 ? undefined : people.map(({ title }) => title).join(", "),
      icon: Users,
    });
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
