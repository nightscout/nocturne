import type { Component } from "svelte";
import DuckDns from "../install-script/DuckDns.svelte";
import AddRecords from "./AddRecords.svelte";
import CreateAccount from "./CreateAccount.svelte";
import CreateSite from "./CreateSite.svelte";
import KeepFree from "./KeepFree.svelte";
import Needs from "./Needs.svelte";
import OpenCloudShell from "./OpenCloudShell.svelte";
import RunInstaller from "./RunInstaller.svelte";

export const bodies: Readonly<Record<string, Component>> = {
  "before-you-start": Needs,
  duckdns: DuckDns,
  account: CreateAccount,
  "keep-free": KeepFree,
  "step-1": OpenCloudShell,
  "step-2": RunInstaller,
  "step-3": AddRecords,
  "step-4": CreateSite,
};
