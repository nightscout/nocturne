import checkStack from "../api/global-setup.ts";
import { listSites } from "./sites.ts";

export default async function setup() {
  await checkStack();
  const sites = await listSites();
  if (sites.length > 0)
    throw new Error(`First-run setup needs a stack with no sites and this one has ${sites.length}, so nothing was tested: run \`pnpm e2e:web\`, which starts a new stack.`);
}
