import type { RequestHandler } from "./$types";
import { handleBotDispatch } from "#lib/server/bot/index.js";
import { takeInstanceDispatch } from "#lib/server/bot/instance-dispatch.js";
import { parseChatAlertDispatch } from "@nocturne/bot/parse-dispatch";

export const POST: RequestHandler = ({ request }) =>
  takeInstanceDispatch(request, parseChatAlertDispatch, handleBotDispatch);
