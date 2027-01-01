import { describe, expect, it } from "vitest";
import { compile } from "mdsvex";
import { rehypeReaderSite } from "./rehype-reader-site.js";

const plugin = rehypeReaderSite({
  placeholder: "nocturne.example.com",
  site: { from: "#lib/site.svelte.js", name: "docsSite" },
  contentDir: "/content/docs/",
  slugFor: (path) => path.replace(/\.svx$/, "").replace(/(^|\/)index$/, "") || "overview",
});

async function render(markdown: string, filename = "E:/repo/src/content/docs/bots/index.svx") {
  const out = await compile(markdown, { extensions: [".svx"], rehypePlugins: [plugin], filename });
  return out?.code ?? "";
}

describe("rehypeReaderSite", () => {
  it("sends a link to the reader site, tagged with the page", async () => {
    const code = await render("Open [your site](https://nocturne.example.com/settings?a=1&b=2).");
    expect(code).toContain(
      `href="{__readerSite.url('/settings?a=1\\u0026b=2', 'markdown', 'bots')}"`
    );
  });

  it("shows the reader domain in prose and inline code", async () => {
    const code = await render(
      "Point `nocturne.example.com` at the server, then open nocturne.example.com."
    );
    expect(code).toContain("<code>{__readerSite.shown}</code>");
    expect(code).toContain("open {__readerSite.shown}.");
    expect(code).not.toContain("nocturne.example.com");
  });

  it("shows the port only after https://, and not in a name for DNS or an installer", async () => {
    const code = await render(
      "```bash\nsudo BASE_DOMAIN=nocturne.example.com bash install.sh\ncurl https://nocturne.example.com/api\n```\n\n*.nocturne.example.com, https://nocturne.example.com"
    );
    expect(code).toMatch(/BASE_DOMAIN.*\$\{__readerSite\.shown\} .*install\.sh/);
    expect(code).toContain("https://${__readerSite.shownAddress}/api");
    expect(code).toContain("*.{__readerSite.shown}, ");
    expect(code).toContain(">https://{__readerSite.shownAddress}</a>");
  });

  it("interpolates the domain into a highlighted code block", async () => {
    const code = await render(
      '```yaml\nrule: "Host(`nocturne.example.com`) || HostRegexp(`^.+[.]nocturne[.]example[.]com$`)"\n```'
    );
    expect(code).toContain("${__readerSite.shown}");
    expect(code).toContain("${__readerSite.shownPattern}");
    expect(code).not.toContain("example");
  });

  it("interpolates the domain into the code of a component", async () => {
    const code = await render("<Block code={`curl https://nocturne.example.com`} />");
    expect(code).toContain("<Block code={`curl https://${__readerSite.shownAddress}`} />");
  });

  it("swaps the domain inside a component in the markdown", async () => {
    const code = await render(
      '<Callout title="Address">Use https://nocturne.example.com here.</Callout>'
    );
    expect(code).toContain("https://{__readerSite.shownAddress} here.");
  });

  it("imports the site into the page script, once", async () => {
    const code = await render(
      "<script>\n  import A from 'a';\n</script>\n\nnocturne.example.com and nocturne.example.com"
    );
    expect(
      code.match(/import \{ docsSite as __readerSite \} from '#lib\/site.svelte.js'/g)
    ).toHaveLength(1);
    expect(code).toMatch(
      /<script>\s*import \{ docsSite as __readerSite \}[^\n]*\n\s*import A from 'a';/
    );
  });

  it("adds a script to a page without one", async () => {
    const code = await render("Open nocturne.example.com.");
    expect(code).toMatch(/^<script>\s*import \{ docsSite as __readerSite \}/);
  });

  it("leaves a generic example domain alone", async () => {
    const code = await render("A domain such as `health.example.com` works.");
    expect(code).toContain("health.example.com");
    expect(code).not.toContain("__readerSite");
  });

  it("leaves the placeholder in a page script alone", async () => {
    const code = await render(
      "<script>\n  const host = 'nocturne.example.com';\n</script>\n\nText."
    );
    expect(code).toContain("const host = 'nocturne.example.com';");
  });

  it("acts only on files under the content directory", async () => {
    const code = await render("Open nocturne.example.com.", "E:/repo/src/content/blog/post.svx");
    expect(code).toContain("nocturne.example.com");
    expect(code).not.toContain("__readerSite");
  });

  it("names the page by the slug it is given", async () => {
    const code = await render(
      "[Open](https://nocturne.example.com)",
      "E:/repo/src/content/docs/index.svx"
    );
    expect(code).toContain(`{__readerSite.url('/', 'markdown', 'overview')}`);
  });

  it("matches only the placeholder it is given", async () => {
    const cloud = rehypeReaderSite({
      placeholder: "your-name.nocturne.run",
      site: { from: "#lib/site.svelte.ts", name: "readerSite" },
      contentDir: "/content/blog/",
      slugFor: (path) => path.replace(/\.svx$/, ""),
    });
    const out = await compile("Open your-name.nocturne.run, not nocturne.run.", {
      extensions: [".svx"],
      rehypePlugins: [cloud],
      filename: "E:/repo/src/content/blog/connect-loop.svx",
    });
    expect(out?.code).toContain("Open {__readerSite.shown}, not nocturne.run.");
  });
});
