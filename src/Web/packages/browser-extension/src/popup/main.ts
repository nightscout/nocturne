import "../app.css";
import { mount } from "svelte";
import { preparePage } from "../lib/page";
import Popup from "./Popup.svelte";

await preparePage();
mount(Popup, { target: document.getElementById("app")! });
