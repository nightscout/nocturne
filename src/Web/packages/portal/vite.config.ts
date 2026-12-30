import { sveltekit } from "@sveltejs/kit/vite";
import adapter from "@sveltejs/adapter-static";
import { vitePreprocess } from "@sveltejs/vite-plugin-svelte";
import { mdsvex } from "mdsvex";
import rehypeSlug from "rehype-slug";
import { remarkVars } from "@nocturne/cms/remark/vars";
import { rehypeInstallSteps } from "./src/lib/markdown/rehype-install-steps.js";
import { remarkCodeBlocks } from "./src/lib/markdown/remark-code-blocks.js";
import { rehypeReaderSite } from "@nocturne/cms/site/rehype";
import { SITE_PLACEHOLDER } from "./src/lib/components/docs/site/site-address.js";
import { docsSlug } from "./src/lib/markdown/docs-slug.js";
import { isReferenceAnchor } from "./src/lib/scalar/reference-anchors.js";
import tailwindcss from "@tailwindcss/vite";
import { wuchale } from "wuchale/vite";
import { privateDevCatalogue, WUCHALE_CONFIG_PATH } from "../app/wuchale.dev.js";
import lingo from "vite-plugin-lingo";
import { blogManifest } from "@nocturne/cms/blog/vite-plugin";
import { resolve, sep } from "node:path";
import { cpSync, rmSync, existsSync, mkdirSync, realpathSync } from "node:fs";
import { defineConfig, searchForWorkspaceRoot, type Plugin } from "vite";

const API_DESCRIPTIONS = resolve(__dirname, "../../../../docs/api-descriptions");

/**
 * pnpm's global virtual store (`enableGlobalVirtualStore` in pnpm-workspace.yaml) links every
 * package out of the user-wide store, outside the workspace, so the dev server must be allowed to
 * serve from it or the client entry 403s and nothing hydrates. Found from where SvelteKit actually
 * resolves; empty under a conventional node_modules layout.
 */
function pnpmStoreRoots(): string[] {
  try {
    const kit = realpathSync(resolve(__dirname, "node_modules/@sveltejs/kit"));
    const links = kit.lastIndexOf(`${sep}links${sep}`);
    return links === -1 ? [] : [kit.slice(0, links)];
  } catch {
    return [];
  }
}

/** `paths.base`: empty, or a path from the root. */
function basePath(value: string | undefined): "" | `/${string}` {
  if (!value) return "";
  if (isRootPath(value)) return value;
  throw new Error(`BASE_PATH must start with "/": ${value}`);
}

function isRootPath(value: string): value is `/${string}` {
  return value.startsWith("/");
}

function sharedLogos(): Plugin {
  return {
    name: "shared-logos",
    buildStart() {
      // Runs once at dev-server startup and at the start of every build.
      // Adding a logo to packages/app/static/logos during a running dev session
      // requires a server restart to be reflected here.
      const src = resolve(__dirname, "../app/static/logos");
      if (!existsSync(src)) {
        this.warn(`shared-logos: source not found at ${src}; skipping logo copy`);
        return;
      }
      const dest = resolve(__dirname, "static/logos");
      if (existsSync(dest)) {
        rmSync(dest, { recursive: true, force: true });
      }
      cpSync(src, dest, { recursive: true });
    },
  };
}

function sharedFonts(): Plugin {
  return {
    name: "shared-fonts",
    buildStart() {
      const src = resolve(__dirname, "../app/static/fonts");
      if (!existsSync(src)) {
        this.warn(`shared-fonts: source not found at ${src}; skipping font copy`);
        return;
      }
      const dest = resolve(__dirname, "static/fonts");
      if (existsSync(dest)) {
        rmSync(dest, { recursive: true, force: true });
      }
      cpSync(src, dest, { recursive: true });
    },
  };
}

function releaseAssets(): Plugin {
  return {
    name: "release-assets",
    buildStart() {
      const deployRoot = resolve(__dirname, "../../../../deploy");
      const dest = resolve(__dirname, "src/lib/release");

      if (existsSync(dest)) {
        rmSync(dest, { recursive: true, force: true });
      }
      mkdirSync(dest, { recursive: true });

      const variants = ["portainer", "docker-compose"] as const;
      for (const variant of variants) {
        const srcDir = resolve(deployRoot, variant);
        if (!existsSync(srcDir)) {
          this.warn(`release-assets: deploy/${variant} not found at ${srcDir}; skipping`);
          continue;
        }
        const variantDest = resolve(dest, variant);
        mkdirSync(variantDest, { recursive: true });
        // Copied under its release download name: Vite's dev server refuses to serve any
        // `.env.*` file (server.fs.deny), so a `.env.example?raw` import 403s in the browser.
        const files: Array<[string, string]> = [
          ["docker-compose.yaml", "docker-compose.yaml"],
          [".env.example", "default.env.example"],
        ];
        if (variant === "docker-compose") {
          files.push(["docker-compose.bind-data.yaml", "docker-compose.bind-data.yaml"]);
        }
        for (const [file, destName] of files) {
          const src = resolve(srcDir, file);
          if (existsSync(src)) {
            cpSync(src, resolve(variantDest, destName));
          } else {
            this.warn(`release-assets: ${file} not found in deploy/${variant}; skipping`);
          }
        }
      }

      const installer = resolve(deployRoot, "install/install.sh");
      if (existsSync(installer)) {
        mkdirSync(resolve(dest, "install"), { recursive: true });
        cpSync(installer, resolve(dest, "install/install.sh"));
      } else {
        this.warn(`release-assets: install.sh not found at ${installer}; skipping`);
      }

      // The Kubernetes guide shows the values file that scripts/test-helm-install.sh installs with.
      const guideValues = resolve(deployRoot, "helm/nocturne/ci/guide-values.yaml");
      if (existsSync(guideValues)) {
        mkdirSync(resolve(dest, "helm"), { recursive: true });
        cpSync(guideValues, resolve(dest, "helm/guide-values.yaml"));
      } else {
        this.warn(`release-assets: guide-values.yaml not found at ${guideValues}; skipping`);
      }

      const oracleInstaller = resolve(deployRoot, "oracle-cloud/oracle-cloud-install.sh");
      if (existsSync(oracleInstaller)) {
        mkdirSync(resolve(dest, "oracle-cloud"), { recursive: true });
        cpSync(oracleInstaller, resolve(dest, "oracle-cloud/oracle-cloud-install.sh"));
      } else {
        this.warn(
          `release-assets: oracle-cloud-install.sh not found at ${oracleInstaller}; skipping`
        );
      }

      // Copy standalone docs assets (e.g. BYO Postgres bootstrap script)
      const docsRoot = resolve(__dirname, "../../../../docs");
      const bootstrapSql = resolve(docsRoot, "postgres/bootstrap-roles.sql");
      if (existsSync(bootstrapSql)) {
        cpSync(bootstrapSql, resolve(dest, "bootstrap-roles.sql"));
      } else {
        this.warn(`release-assets: bootstrap-roles.sql not found at ${bootstrapSql}; skipping`);
      }
    },
  };
}

export default defineConfig({
  plugins: [
    sharedLogos(),
    sharedFonts(),
    releaseAssets(),
    tailwindcss(),
    // The shared catalogue records references relative to packages/app, where translations:sync
    // runs, and wuchale reads references relative to its config's directory. Loaded from here,
    // no portal reference matched, so every portal string compiled to empty.
    privateDevCatalogue("portal"),
    wuchale({ configPath: WUCHALE_CONFIG_PATH }),
    lingo({
      route: "/_translations",
      localesDir: "../../locales",
    }),
    blogManifest({ contentDir: resolve(__dirname, "src/content/blog") }),
    sveltekit({
      preprocess: [
        vitePreprocess(),
        mdsvex({
          extensions: [".svx"],
          remarkPlugins: [remarkVars, remarkCodeBlocks],
          rehypePlugins: [
            rehypeSlug,
            rehypeInstallSteps,
            rehypeReaderSite({
              placeholder: SITE_PLACEHOLDER,
              site: { from: "#lib/components/docs/site/site.svelte.js", name: "docsSite" },
              contentDir: "/content/docs/",
              slugFor: docsSlug,
            }),
          ],
        }),
      ],
      extensions: [".svelte", ".svx"],
      compilerOptions: { experimental: { async: true } },
      adapter: adapter({
        pages: "build",
        assets: "build",
        fallback: "404.html",
      }),
      paths: {
        base: basePath(process.env.BASE_PATH),
      },
      prerender: {
        handleHttpError: ({ path, message }) => {
          if (path === "/setup") return;
          throw new Error(message);
        },
        handleMissingId: ({ path, id, message }) => {
          const isReference = path === `${basePath(process.env.BASE_PATH)}/scalar`;
          if (isReference && isReferenceAnchor(id, API_DESCRIPTIONS)) return;
          throw new Error(message);
        },
      },
    }),
  ],
  server: {
    host: "0.0.0.0",
    port: parseInt(process.env.PORT || "5173", 10),
    strictPort: true,
    fs: {
      allow: [
        searchForWorkspaceRoot(process.cwd()),
        resolve(__dirname, "src/lib/release"),
        ...pnpmStoreRoots(),
      ],
    },
  },
  // Per-icon imports would each be a new dep, re-optimized with a reload on first render.
  optimizeDeps: {
    exclude: ["@lucide/svelte"],
  },
  ssr: {
    // layerchart and @layerstack/*, reached through the app's alert replay, emit .svelte sources and
    // bare `svelte` imports Node cannot resolve from pnpm's store, as in the app's config.
    noExternal: [
      "@nocturne/api-client",
      "@nocturne/app",
      "@nocturne/ui",
      "@nocturne/cms",
      "@nocturne/locales",
      // TypeScript source, which Node does not load from node_modules.
      "osaid-compatibility-matrix",
      "layerchart",
      /^@layerstack\//,
    ],
  },
});
