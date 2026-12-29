import type { RequestHandler } from "./$types";
import { handleRelayNotice } from "#lib/server/bot/index.js";
import { takeInstanceDispatch } from "#lib/server/bot/instance-dispatch.js";
import { parseChatRelayNotice } from "@nocturne/bot/parse-dispatch";

export const POST: RequestHandler = ({ request }) =>
  takeInstanceDispatch(request, parseChatRelayNotice, handleRelayNotice);
