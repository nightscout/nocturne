import { describe, expect, it } from 'vitest';
import { compile } from 'mdsvex';
import { rehypeReaderSite } from './rehype-reader-site.js';

async function render(markdown: string, filename = 'E:/repo/src/content/docs/bots/index.svx') {
  const out = await compile(markdown, { extensions: ['.svx'], rehypePlugins: [rehypeReaderSite], filename });
  return out?.code ?? '';
}

describe('rehypeReaderSite', () => {
  it('sends a link to the reader site, tagged with the page', async () => {
    const code = await render('Open [your site](https://nocturne.example.com/settings?a=1&b=2).');
    expect(code).toContain(`href="{__docsSite.url('/settings?a=1\\u0026b=2', 'markdown', 'bots')}"`);
  });

  it('shows the reader domain in prose and inline code', async () => {
    const code = await render('Point `nocturne.example.com` at the server, then open nocturne.example.com.');
    expect(code).toContain('<code>{__docsSite.shown}</code>');
    expect(code).toContain('open {__docsSite.shown}.');
    expect(code).not.toContain('nocturne.example.com');
  });

  it('interpolates the domain into a highlighted code block', async () => {
    const code = await render('```yaml\nrule: "Host(`nocturne.example.com`) || HostRegexp(`^.+[.]nocturne[.]example[.]com$`)"\n```');
    expect(code).toContain('${__docsSite.shown}');
    expect(code).toContain('${__docsSite.shownPattern}');
    expect(code).not.toContain('example');
  });

  it('imports the site into the page script, once', async () => {
    const code = await render("<script>\n  import A from 'a';\n</script>\n\nnocturne.example.com and nocturne.example.com");
    expect(code.match(/import \{ docsSite as __docsSite \}/g)).toHaveLength(1);
    expect(code).toMatch(/<script>\s*import \{ docsSite as __docsSite \}[^\n]*\n\s*import A from 'a';/);
  });

  it('adds a script to a page without one', async () => {
    const code = await render('Open nocturne.example.com.');
    expect(code).toMatch(/^<script>\s*import \{ docsSite as __docsSite \}/);
  });

  it('leaves a generic example domain alone', async () => {
    const code = await render('A domain such as `health.example.com` works.');
    expect(code).toContain('health.example.com');
    expect(code).not.toContain('__docsSite');
  });

  it('leaves the placeholder in a page script alone', async () => {
    const code = await render("<script>\n  const host = 'nocturne.example.com';\n</script>\n\nText.");
    expect(code).toContain("const host = 'nocturne.example.com';");
  });

  it('acts only on docs pages', async () => {
    const code = await render('Open nocturne.example.com.', 'E:/repo/src/content/blog/post.svx');
    expect(code).toContain('nocturne.example.com');
    expect(code).not.toContain('__docsSite');
  });

  it('names the docs landing page as the overview', async () => {
    const code = await render('[Open](https://nocturne.example.com)', 'E:/repo/src/content/docs/index.svx');
    expect(code).toContain(`{__docsSite.url('/', 'markdown', 'overview')}`);
  });
});
