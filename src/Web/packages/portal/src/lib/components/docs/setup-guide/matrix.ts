import * as catalog from "osaid-compatibility-matrix";
import type { AlgorithmId, CompatStatus, Device, Variant } from "osaid-compatibility-matrix";

type CatalogPump = (typeof catalog.pumps)[number];
type CatalogSensor = (typeof catalog.sensors)[number];

/** The value of `commercialAid` on a member of a union, for the members that have it. */
type AidOf<T> = T extends { readonly commercialAid: infer Name extends string } ? Name : never;
type VariantOf<T> = T extends { readonly variants: readonly (infer V)[] } ? V : never;

export type PumpId = CatalogPump["id"];
export type SensorId = CatalogSensor["id"];
export type { AlgorithmId };

/** The automation a pump comes with, by the name the matrix gives it. */
export type OwnAutomation = AidOf<CatalogPump> | AidOf<VariantOf<CatalogPump>>;

/** The parts of the matrix that its main may not have yet. */
interface LaterProfile {
  readonly apps?: readonly { readonly app: string; readonly note?: string }[];
  readonly cloudAccounts?: readonly {
    readonly account: string;
    readonly via: string;
    readonly note?: string;
  }[];
}

type Profile = Pick<Device, "compat" | "commercialAid" | "pairsWith"> & LaterProfile;

/** Only what the guide reads, so that a field the matrix adds to `Device` cannot clash with it. */
type MatrixDevice<Id extends string> = { readonly id: Id } & Pick<Device, "name" | "maker"> &
  Profile & { readonly variants?: readonly (Pick<Variant, "id" | "name"> & Profile)[] };

export interface MatrixApp {
  readonly id: string;
  readonly name: string;
  readonly maker?: string;
  readonly roles: readonly string[];
  readonly platforms: readonly string[];
  readonly reads?: readonly string[];
  readonly note?: string;
}

export interface MatrixSource {
  readonly pumps: readonly MatrixDevice<PumpId>[];
  readonly sensors: readonly MatrixDevice<SensorId>[];
  readonly algorithms: readonly {
    readonly id: AlgorithmId;
    readonly name: string;
    readonly platform: string;
    readonly docs: string;
  }[];
  readonly globalGroups?: readonly { readonly name: string; readonly link: string }[];
  readonly apps?: readonly MatrixApp[];
  readonly cloudAccounts?: readonly { readonly id: string; readonly name: string }[];
}

/** The matrix describes in words what each group is for. */
const GROUPS: Readonly<Record<AlgorithmId, string>> = {
  loop: "Loop and Learn",
  trio: "Loop and Learn",
  aaps: "AndroidAPS Users",
};

/** A phone app that shows a sensor. */
export interface SensorApp {
  readonly id: string;
  /** What limits it, or the app that it gets the readings from. */
  readonly note?: string;
  /** The names of the versions of the sensor that it shows, when it does not show each of them. */
  readonly only?: readonly string[];
}

export interface PumpAccount {
  readonly name: string;
  /** What sends the data to the account. */
  readonly via: string;
  readonly note?: string;
}

export interface OpenSourceSystem {
  readonly id: AlgorithmId;
  readonly name: string;
  readonly platform: string;
  readonly docs: string;
  /** The best support over the variants of the pump. */
  readonly status: Extract<CompatStatus, "yes" | "partial">;
  readonly note?: string;
}

/**
 * The one reader of the compatibility matrix. The matrix gets its sensor apps, cloud accounts and
 * follower apps later than the rest: `sensorApps`, `pumpAccounts` and `followerApps` are empty
 * until the pinned version has them. An empty list means "not known", never "there is none".
 */
export function readMatrix(source: MatrixSource) {
  const pump = (id: PumpId) => source.pumps.find((device) => device.id === id);
  const sensorOf = (id: SensorId) => source.sensors.find((device) => device.id === id);

  function sensorApps(id: SensorId): SensorApp[] {
    const device = sensorOf(id);
    const variants = device?.variants ?? [];
    const general = device?.apps ?? [];
    const apps = [...general, ...variants.flatMap((variant) => variant.apps ?? [])];
    return [...new Set(apps.map(({ app }) => app))].map((app) => ({
      id: app,
      note: apps.find((entry) => entry.app === app)?.note,
      only: general.some((entry) => entry.app === app)
        ? undefined
        : variants
            .filter((variant) => variant.apps?.some((entry) => entry.app === app))
            .map(({ name }) => name),
    }));
  }

  return {
    pumps: source.pumps,
    sensors: source.sensors,
    systems: source.algorithms,

    /** The open-source systems that can run a pump today. A planned driver is not one. */
    systemsFor(id: PumpId): OpenSourceSystem[] {
      const device = pump(id);
      if (!device) return [];
      const profiles = [device, ...(device.variants ?? [])];
      return source.algorithms.flatMap(({ id: system, name, platform, docs }) => {
        const entries = profiles.map((profile) => profile.compat?.[system]);
        const entry =
          entries.find((e) => e?.status === "yes") ?? entries.find((e) => e?.status === "partial");
        if (entry?.status !== "yes" && entry?.status !== "partial") return [];
        const link = entry.link ?? docs;
        return [{ id: system, name, platform, docs: link, status: entry.status, note: entry.note }];
      });
    },

    ownAutomationsOf(id: PumpId): string[] {
      const device = pump(id);
      const names = [device, ...(device?.variants ?? [])].map((profile) => profile?.commercialAid);
      return [...new Set(names.filter((name) => name !== undefined))];
    },

    /** Whether the maker's own system of a pump reads a sensor. A pump with no list is a no. */
    pumpReads(id: PumpId, sensor: SensorId): boolean {
      const device = pump(id);
      return [device, ...(device?.variants ?? [])].some((p) => p?.pairsWith?.includes(sensor));
    },

    /** The phone apps that show a sensor, over all its variants. */
    sensorApps,

    makerOf: (id: SensorId): string | undefined => sensorOf(id)?.maker,

    /** The name of the app that the maker of a sensor has for it. */
    makerAppOf(id: SensorId): string | undefined {
      const apps = sensorApps(id).flatMap((own) => source.apps?.find((a) => a.id === own.id) ?? []);
      return apps.find(({ maker }) => maker === sensorOf(id)?.maker)?.name;
    },

    /** Where the volunteers of an open-source system answer questions. */
    groupOf(id: AlgorithmId): { readonly name: string; readonly link: string } | undefined {
      return source.globalGroups?.find(({ name }) => name === GROUPS[id]);
    },

    pumpAccounts(id: PumpId): PumpAccount[] {
      return (pump(id)?.cloudAccounts ?? []).flatMap(({ account, via, note }) => {
        const name = source.cloudAccounts?.find((known) => known.id === account)?.name;
        return name ? [{ name, via, note }] : [];
      });
    },

    /** The follower apps and displays that can read a Nightscout address. */
    followerApps(): MatrixApp[] {
      return (source.apps ?? []).filter(
        (app) =>
          app.reads?.includes("nightscout") &&
          app.roles.some((role) => role === "follower" || role === "display")
      );
    },
  };
}

export type Matrix = ReturnType<typeof readMatrix>;

export const matrix: Matrix = readMatrix(catalog);
