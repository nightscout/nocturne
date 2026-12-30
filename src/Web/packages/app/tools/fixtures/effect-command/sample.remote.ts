import { command, query } from "$app/server";
import { z } from "zod";

export const save = command(z.string(), async (value) => value);
export const load = query(z.string(), async (value) => value);
