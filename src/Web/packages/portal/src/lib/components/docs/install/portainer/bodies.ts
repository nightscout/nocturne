import type { Component } from "svelte";
import AddTemplate from "./AddTemplate.svelte";
import Deploy from "./Deploy.svelte";
import DuckDns from "./DuckDns.svelte";
import FillForm from "./FillForm.svelte";
import MakeKeys from "./MakeKeys.svelte";
import Needs from "./Needs.svelte";
import OpenSite from "./OpenSite.svelte";

export { default as envTemplate } from "#lib/release/portainer/default.env.example?raw";

export const bodies: Readonly<Record<string, Component>> = {
  "before-you-start": Needs,
  duckdns: DuckDns,
  keys: MakeKeys,
  deploy: Deploy,
  "template-url": AddTemplate,
  form: FillForm,
  verify: OpenSite,
};
