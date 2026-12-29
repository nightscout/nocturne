import type { Component } from "svelte";
import CreateSite from "./CreateSite.svelte";
import DuckDns from "./DuckDns.svelte";
import Needs from "./Needs.svelte";
import PointDomain from "./PointDomain.svelte";
import RunInstaller from "./RunInstaller.svelte";

export const bodies: Readonly<Record<string, Component>> = {
  "before-you-start": Needs,
  duckdns: DuckDns,
  "step-1": PointDomain,
  "step-2": RunInstaller,
  "step-3": CreateSite,
};
