import type { Component } from "svelte";
import DuckDnsSteps from "../DuckDnsSteps.svelte";
import ConnectToInternet from "./ConnectToInternet.svelte";
import Needs from "./needs.svx";
import RunInstaller from "./run-installer.svx";

export const bodies: Readonly<Record<string, Component>> = {
  "before-you-start": Needs,
  duckdns: DuckDnsSteps,
  "step-1-run-the-installer": RunInstaller,
  "step-2-connect-nocturne-to-the-internet": ConnectToInternet,
};
