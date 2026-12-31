// Written by hand: the portal's own types, with the routes of its pages, do not fit into the app's.
import type { Component } from "svelte";

export const QuestionScreen: Component<{ id: string }>;
export const guide: { clear(): void };
