/**
 * Puts the reader's own site in a markdown docs page. A page writes the site as
 * `nocturne.example.com` (SITE_PLACEHOLDER in site-address.ts), in prose, inline code, code blocks
 * and links, and this swaps each one for the domain the reader gave in the docs menu:
 *
 * - a link to `https://nocturne.example.com/...` goes to that path on the reader's site, with the
 *   UTM parameters that name this page;
 * - any other `nocturne.example.com` shows the reader's domain, or the placeholder until they
 *   give one, and `nocturne[.]example[.]com` (a proxy's regular expression) the same with each
 *   dot as `[.]`.
 *
 * To show a generic domain that is not the reader's, write another name, such as `example.com`.
 */

/**
 * @typedef {{ type: string, tagName?: string, value?: string, properties?: Record<string, unknown>, children?: HastNode[] }} HastNode
 * @typedef {{ filename?: string, path?: string }} DocsFile
 */

const PLACEHOLDER = 'nocturne.example.com';
const PATTERN_PLACEHOLDER = 'nocturne[.]example[.]com';
// Tests for where a placeholder is written. Both only find text to swap, never check a URL.
const HAS_PLACEHOLDER = /nocturne\.example\.com/;
const HAS_PATTERN_PLACEHOLDER = /nocturne\[\.\]example\[\.\]com/;
const SITE_URL = `https://${PLACEHOLDER}`;
const SITE = '__docsSite';
const IMPORT = `import { docsSite as ${SITE} } from '#lib/components/docs/site/site.svelte.js';`;
const DOCS_DIR = '/content/docs/';

/**
 * The slug the catch-all docs route serves this file at; see routes/docs/[...slug]/+page.ts.
 * @param {string} path
 */
function slugFor(path) {
  const rel = path.replace(/\.svx$/, '');
  if (rel === 'index') return 'overview';
  return rel.endsWith('/index') ? rel.slice(0, -'/index'.length) : rel;
}

/**
 * A JavaScript string literal that survives inside a double-quoted HTML attribute.
 * @param {string} value
 */
function literal(value) {
  return `'${value.replace(/[\\'"&<>]/g, (c) => `\\u${c.charCodeAt(0).toString(16).padStart(4, '0')}`)}'`;
}

/**
 * @param {string} value
 * @param {(expression: string) => string} wrap How an expression is written where the value sits.
 */
function swap(value, wrap) {
  return value
    .split(PATTERN_PLACEHOLDER)
    .join(wrap(`${SITE}.shownPattern`))
    .split(PLACEHOLDER)
    .join(wrap(`${SITE}.shown`));
}

/**
 * mdsvex writes a highlighted code block as one `{@html `...`}` template literal.
 * @param {string} expression
 */
const inTemplate = (expression) => `\${${expression}}`;
/** @param {string} expression */
const inMarkup = (expression) => `{${expression}}`;

const SCRIPT_OPEN = /^\s*<script(?![^>]*\bcontext\s*=\s*["']module["'])(?![^>]*\smodule[\s>])[^>]*>/;

/** @param {HastNode} root */
function addImport(root) {
  const children = root.children ?? [];
  const script = children.find((node) => node.type === 'raw' && SCRIPT_OPEN.test(node.value ?? ''));
  if (script) {
    script.value = (script.value ?? '').replace(SCRIPT_OPEN, (open) => `${open}\n\t${IMPORT}`);
  } else {
    children.unshift({ type: 'raw', value: `<script>\n\t${IMPORT}\n</script>\n` });
  }
}

export function rehypeReaderSite() {
  /** @param {HastNode} tree @param {DocsFile} file */
  return (tree, file) => {
    const path = (file.filename ?? file.path ?? '').replaceAll('\\', '/');
    const at = path.lastIndexOf(DOCS_DIR);
    if (at === -1) return;
    const slug = slugFor(path.slice(at + DOCS_DIR.length));
    let used = false;

    /** @param {HastNode} node */
    const visit = (node) => {
      if (node.type === 'element' && (node.tagName === 'script' || node.tagName === 'style')) return;

      const properties = node.properties;
      const href = properties?.href;
      if (properties && node.type === 'element' && node.tagName === 'a' && typeof href === 'string'
        && (href === SITE_URL || href.startsWith(`${SITE_URL}/`))) {
        const rest = href.slice(SITE_URL.length) || '/';
        properties.href = `{${SITE}.url(${literal(rest)}, 'markdown', ${literal(slug)})}`;
        used = true;
      }

      const children = node.children ?? [];
      for (let i = 0; i < children.length; i++) {
        const child = children[i];
        if (child.type === 'text' && HAS_PLACEHOLDER.test(child.value ?? '')) {
          // Text is escaped on output, so the expression goes in a raw node beside it.
          const parts = child.value.split(PLACEHOLDER);
          const replaced = parts.flatMap((part, index) => [
            ...(index > 0 ? [{ type: 'raw', value: inMarkup(`${SITE}.shown`) }] : []),
            ...(part ? [{ type: 'text', value: part }] : []),
          ]);
          children.splice(i, 1, ...replaced);
          i += replaced.length - 1;
          used = true;
        } else if (child.type === 'raw' && !/^\s*<(script|style)\b/.test(child.value ?? '')
          && (HAS_PLACEHOLDER.test(child.value ?? '') || HAS_PATTERN_PLACEHOLDER.test(child.value ?? ''))) {
          const raw = child.value ?? '';
          child.value = swap(raw, raw.includes('{@html `') ? inTemplate : inMarkup);
          used = true;
        } else {
          visit(child);
        }
      }
    };
    visit(tree);

    if (used) addImport(tree);
  };
}
