import { rehypeReaderSite } from "@nocturne/cms/site/rehype";
import { remarkVars } from "@nocturne/cms/remark/vars";
import rehypeSlug from "rehype-slug";
import { SITE_PLACEHOLDER } from "../components/docs/site/site-address.js";
import { docsSlug } from "./docs-slug.js";
import { rehypeInstallSteps } from "./rehype-install-steps.js";
import { remarkCodeBlocks } from "./remark-code-blocks.js";

const site = {
  placeholder: SITE_PLACEHOLDER,
  site: { from: "#lib/components/docs/site/site.svelte.js", name: "docsSite" },
};

/**
 * How a markdown page is compiled, in the build and in the tests.
 *
 * @type {import("mdsvex").MdsvexOptions}
 */
export const mdsvexOptions = {
  extensions: [".svx"],
  remarkPlugins: [remarkVars, remarkCodeBlocks],
  rehypePlugins: [
    rehypeSlug,
    rehypeInstallSteps,
    rehypeReaderSite({ ...site, contentDir: "/content/docs/", slugFor: docsSlug }),
    // The steps that an installation guide shares with the setup guide: `<guide>/<step>.svx`.
    rehypeReaderSite({
      ...site,
      contentDir: "/components/docs/install/",
      slugFor: (path) => `installation/${path.split("/")[0]}`,
    }),
  ],
};
