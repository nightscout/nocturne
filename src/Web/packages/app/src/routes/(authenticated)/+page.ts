import type { PageLoad } from "./$types";

/**
 * The people overview replaces the dashboard on a tenantless host only, so its code is loaded there
 * and nowhere else. Imported here rather than in the page, so the server still renders it.
 */
export const load: PageLoad = async ({ data, parent }) => {
  const { tenantless } = await parent();
  if (!tenantless) return { ...data, PeoplePage: null };
  const { default: PeoplePage } = await import("#lib/components/people/PeoplePage.svelte");
  return { ...data, PeoplePage };
};
