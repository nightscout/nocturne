/**
 * Remote functions for clock face management Uses NSwag-generated types from the backend as the
 * source of truth
 */
import { getRequestEvent, query } from "$app/server";
import { z } from "zod";
import { error } from "@sveltejs/kit";
import { errorStatus } from "#lib/forms/submit-error.js";
import { newClockName } from "#lib/clock-builder/labels.svelte.js";
import { clockNotLoaded } from "#lib/api/remote-messages.svelte.js";

/**
 * Get a clock face by ID for editing (requires auth, includes name) Combines list data (for name)
 * with config data
 */
export const getByIdForEdit = query(z.string(), async (id) => {
  const { locals } = getRequestEvent();
  const { apiClient } = locals;
  try {
    const [listItems, publicDto] = await Promise.all([
      apiClient.clockFaces.list(),
      apiClient.clockFaces.getById(id),
    ]);
    const listItem = listItems.find((item) => item.id === id);
    return {
      id: publicDto.id,
      name: listItem?.name ?? newClockName(),
      config: publicDto.config,
    };
  } catch (err) {
    if (errorStatus(err) === 401) locals.answerUnauthorizedQuery();
    console.error("Error loading clock face for edit:", err);
    throw error(500, clockNotLoaded());
  }
});
