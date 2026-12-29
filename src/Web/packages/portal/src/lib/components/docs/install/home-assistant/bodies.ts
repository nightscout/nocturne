import type { Component } from "svelte";
import AddRepository from "./add-repository.svx";
import BeforeYouStart from "./BeforeYouStart.svelte";
import DuckDns from "./DuckDns.svelte";
import OpenPorts from "./OpenPorts.svelte";
import SetOptions from "./SetOptions.svelte";
import StartApp from "./start-app.svx";

export const bodies: Readonly<Record<string, Component>> = {
  "before-you-start": BeforeYouStart,
  duckdns: DuckDns,
  "step-1-add-the-repository": AddRepository,
  "step-2-set-the-options": SetOptions,
  ports: OpenPorts,
  "step-3-start-the-app": StartApp,
};
