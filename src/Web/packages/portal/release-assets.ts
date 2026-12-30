import { resolve } from "node:path";

const REPOSITORY = resolve(import.meta.dirname, "../../../..");

/**
 * The files of a release that the guides show. `vite.config.ts` copies them to `src/lib/release`,
 * and `vitest.config.ts` reads them where they are.
 *
 * An `.env.example` gets its download name: Vite's dev server refuses to serve any `.env.*` file
 * (server.fs.deny), so a `.env.example?raw` import 403s in the browser.
 */
const RELEASE_ASSETS: Readonly<Record<string, string>> = {
  "portainer/docker-compose.yaml": "deploy/portainer/docker-compose.yaml",
  "portainer/default.env.example": "deploy/portainer/.env.example",
  "docker-compose/docker-compose.yaml": "deploy/docker-compose/docker-compose.yaml",
  "docker-compose/default.env.example": "deploy/docker-compose/.env.example",
  "docker-compose/docker-compose.bind-data.yaml":
    "deploy/docker-compose/docker-compose.bind-data.yaml",
  "install/install.sh": "deploy/install/install.sh",
  // The Kubernetes guide shows the values file that scripts/test-helm-install.sh installs with.
  "helm/guide-values.yaml": "deploy/helm/nocturne/ci/guide-values.yaml",
  "oracle-cloud/oracle-cloud-install.sh": "deploy/oracle-cloud/oracle-cloud-install.sh",
  "bootstrap-roles.sql": "docs/postgres/bootstrap-roles.sql",
};

/** Each file, from its path below `src/lib/release` to where the repository has it. */
export const releaseAssetPaths = Object.entries(RELEASE_ASSETS).map(
  ([name, source]) => [name, resolve(REPOSITORY, source)] as const
);
