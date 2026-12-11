import "../app.css";
import { mount } from "svelte";
import { preparePage } from "../lib/page";
import Options from "./Options.svelte";

await preparePage();
mount(Options, { target: document.getElementById("app")! });
