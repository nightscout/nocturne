import { ApiClient } from "../helpers/http.ts";

const SITES = "/api/v4/dev-only/admin/tenants";

export async function listSites(): Promise<{ id: string; slug: string }[]> {
  return await new ApiClient().ok("GET", SITES);
}

export async function deleteSite(slug: string): Promise<void> {
  const site = (await listSites()).find((s) => s.slug === slug);
  if (site) await new ApiClient().ok("DELETE", `${SITES}/${site.id}`);
}
