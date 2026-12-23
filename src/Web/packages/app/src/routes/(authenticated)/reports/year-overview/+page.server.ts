import type { PageServerLoad } from "./$types";

/**
 * Starts the reads the page opens with, and sends each answer after the page instead of holding it
 * back: the browser could only ask for them once its scripts run. Null where the read failed or was
 * not started: the page then asks itself, and reports what fails. A client navigation starts none,
 * since hovering over a link makes one.
 */
export const load: PageServerLoad = ({ locals, isDataRequest }) => {
  if (isDataRequest || !(locals.isAuthenticated || locals.isShareHost)) return { opening: null };

  const { dataOverview } = locals.apiClient;
  const year = new Date().getFullYear();
  return {
    opening: {
      year,
      years: orNull(dataOverview.getAvailableYears()),
      summary: orNull(dataOverview.getYearSummary(year)),
    },
  };
};

function orNull<T>(read: Promise<T>): Promise<T | null> {
  return read.catch(() => null);
}
