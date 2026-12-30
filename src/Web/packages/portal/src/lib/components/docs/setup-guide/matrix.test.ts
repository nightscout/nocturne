import * as catalog from "osaid-compatibility-matrix";
import { describe, expect, it } from "vitest";
import { matrix, readMatrix, type MatrixSource } from "./matrix.js";

const ids = (systems: { id: string }[]) => systems.map(({ id }) => id);

const today: MatrixSource = {
  pumps: catalog.pumps,
  sensors: catalog.sensors,
  algorithms: catalog.algorithms,
};

/** The matrix with the sensor apps, cloud accounts and follower apps that its main gets later. */
const later: MatrixSource = {
  ...today,
  pumps: today.pumps.map((pump) =>
    pump.id === "omnipod-5"
      ? { ...pump, cloudAccounts: [{ account: "glooko", via: "Omnipod 5 Controller" }] }
      : pump
  ),
  sensors: today.sensors.map((sensor) =>
    sensor.id === "libre2"
      ? {
          ...sensor,
          apps: [{ app: "libre-app" }, { app: "juggluco", note: "A limit." }],
          variants: [
            { id: "eu", name: "European build", apps: [{ app: "xdrip" }, { app: "juggluco" }] },
          ],
        }
      : sensor
  ),
  cloudAccounts: [{ id: "glooko", name: "Glooko" }],
  apps: [
    {
      id: "sugarpixel",
      name: "SugarPixel",
      roles: ["display"],
      platforms: ["Standalone display"],
      reads: ["dexcom", "nightscout"],
    },
    {
      id: "dexcom-follow",
      name: "Dexcom Follow",
      roles: ["follower"],
      platforms: ["iOS"],
      reads: ["dexcom"],
    },
    { id: "libre-app", name: "Libre", maker: "Abbott", roles: ["sensor"], platforms: ["iOS"] },
    { id: "juggluco", name: "Juggluco", maker: "Other", roles: ["sensor"], platforms: ["Android"] },
  ],
};

describe("the systems that run a pump", () => {
  it("are what the matrix says", () => {
    expect(ids(matrix.systemsFor("omnipod-5"))).toEqual(["loop", "trio"]);
    expect(ids(matrix.systemsFor("medtrum-nano"))).toEqual(["trio", "aaps"]);
    expect(matrix.ownAutomationsOf("omnipod-5")).toEqual(["SmartAdjust"]);
    expect(matrix.ownAutomationsOf("medtrum-nano")).toEqual(["TouchCare"]);
  });

  it("leave out a driver that is only planned", () => {
    expect(matrix.systemsFor("tandem-mobi")).toEqual([]);
  });

  it("include what only a variant of the pump can do", () => {
    const systems = matrix.systemsFor("medtronic-paradigm");
    expect(ids(systems)).toEqual(["loop", "trio", "aaps"]);
    expect(systems.every(({ status, note }) => status === "partial" && note)).toBe(true);
    expect(matrix.ownAutomationsOf("tslim-x2")).toEqual(["Control-IQ", "Control-IQ+"]);
  });
});

it("takes the best support over the variants of a pump", () => {
  const [pump] = today.pumps;
  const mixed = readMatrix({
    ...today,
    pumps: [
      {
        ...pump,
        compat: { loop: { status: "partial" } },
        variants: [{ id: "new", name: "New", compat: { loop: { status: "yes" } } }],
      },
    ],
  });
  expect(mixed.systemsFor("omnipod-dash").map(({ status }) => status)).toEqual(["yes"]);
});

describe("the fields that the matrix gets later", () => {
  it("are empty while the matrix does not have them", () => {
    const bare = readMatrix(today);
    expect(bare.sensorApps("libre2")).toEqual([]);
    expect(bare.makerAppOf("libre2")).toBeUndefined();
    expect(bare.makerOf("libre2")).toBe("Abbott");
    expect(bare.pumpAccounts("omnipod-5")).toEqual([]);
    expect(bare.followerApps()).toEqual([]);
  });

  it("are read when the matrix has them", () => {
    const full = readMatrix(later);
    expect(full.sensorApps("libre2")).toEqual([
      { id: "libre-app", note: undefined, only: undefined },
      { id: "juggluco", note: "A limit.", only: undefined },
      { id: "xdrip", note: undefined, only: ["European build"] },
    ]);
    expect(full.makerAppOf("libre2")).toBe("Libre");
    expect(full.pumpAccounts("omnipod-5")).toEqual([
      { name: "Glooko", via: "Omnipod 5 Controller", note: undefined },
    ]);
    expect(ids(full.followerApps())).toEqual(["sugarpixel"]);
  });

  it("do not change what the matrix says already", () => {
    const full = readMatrix(later);
    for (const { id } of catalog.pumps) {
      expect(full.systemsFor(id)).toEqual(readMatrix(today).systemsFor(id));
    }
  });
});
