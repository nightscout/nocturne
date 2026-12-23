/**
 * Puts the reader's own site in a markdown page. A page writes the site as the placeholder, in
 * prose, inline code, code blocks and links, and this swaps each one for the domain the reader
 * gave (a {@link ReaderSite}):
 *
 * - a link to `https://{placeholder}/...` goes to that path on the reader's site, with the UTM
 *   parameters that name this page;
 * - any other placeholder shows the reader's domain, or the placeholder until they give one, and
 *   the placeholder with each dot as `[.]` (a proxy's regular expression) the same.
 *
 * To show a generic domain that is not the reader's, write another name, such as `example.com`.
 *
 * @see ReaderSite in ./reader-site.svelte.ts
 */

interface HastNode {
    type: string;
    tagName?: string;
    value?: string;
    properties?: Record<string, unknown>;
    children?: HastNode[];
}

interface ContentFile {
    filename?: string;
    path?: string;
}

export interface RehypeReaderSiteOptions {
    /** The domain the markdown writes for the reader's site. */
    placeholder: string;
    /** The module and export name of the page's {@link ReaderSite}. */
    site: { from: string; name: string };
    /** The plugin acts only on files under this directory, e.g. `/content/docs/`. */
    contentDir: string;
    /** The page a file under `contentDir` is served as, from its path there, for `utm_content`. */
    slugFor: (relativePath: string) => string;
}

// The local name the page script gives the site.
const SITE = "__readerSite";

/** A JavaScript string literal that survives inside a double-quoted HTML attribute. */
function literal(value: string): string {
    return `'${value.replace(/[\\'"&<>]/g, (c) => `\\u${c.charCodeAt(0).toString(16).padStart(4, "0")}`)}'`;
}

/** mdsvex writes a highlighted code block as one `{@html `...`}` template literal. */
const inTemplate = (expression: string) => `\${${expression}}`;
const inMarkup = (expression: string) => `{${expression}}`;

const SCRIPT_OPEN = /^\s*<script(?![^>]*\bcontext\s*=\s*["']module["'])(?![^>]*\smodule[\s>])[^>]*>/;

export function rehypeReaderSite(options: RehypeReaderSiteOptions) {
    const placeholder = options.placeholder;
    const patternPlaceholder = placeholder.replaceAll(".", "[.]");
    const siteUrl = `https://${placeholder}`;
    const importLine = `import { ${options.site.name} as ${SITE} } from '${options.site.from}';`;

    const swap = (value: string, wrap: (expression: string) => string) =>
        value
            .split(patternPlaceholder)
            .join(wrap(`${SITE}.shownPattern`))
            .split(placeholder)
            .join(wrap(`${SITE}.shown`));

    const addImport = (root: HastNode) => {
        const children = (root.children ??= []);
        const script = children.find((node) => node.type === "raw" && SCRIPT_OPEN.test(node.value ?? ""));
        if (script) {
            script.value = (script.value ?? "").replace(SCRIPT_OPEN, (open) => `${open}\n\t${importLine}`);
        } else {
            children.unshift({ type: "raw", value: `<script>\n\t${importLine}\n</script>\n` });
        }
    };

    return () => (tree: HastNode, file: ContentFile) => {
        const path = (file.filename ?? file.path ?? "").replaceAll("\\", "/");
        const at = path.lastIndexOf(options.contentDir);
        if (at === -1) return;
        const slug = options.slugFor(path.slice(at + options.contentDir.length));
        let used = false;

        const visit = (node: HastNode) => {
            if (node.type === "element" && (node.tagName === "script" || node.tagName === "style")) return;

            const properties = node.properties;
            const href = properties?.href;
            if (
                properties &&
                node.type === "element" &&
                node.tagName === "a" &&
                typeof href === "string" &&
                (href === siteUrl || href.startsWith(`${siteUrl}/`))
            ) {
                const rest = href.slice(siteUrl.length) || "/";
                properties.href = `{${SITE}.url(${literal(rest)}, 'markdown', ${literal(slug)})}`;
                used = true;
            }

            const children = node.children ?? [];
            for (let i = 0; i < children.length; i++) {
                const child = children[i];
                const value = child.value ?? "";
                if (child.type === "text" && value.includes(placeholder)) {
                    // Text is escaped on output, so the expression goes in a raw node beside it.
                    const replaced = value.split(placeholder).flatMap((part, index) => [
                        ...(index > 0 ? [{ type: "raw", value: inMarkup(`${SITE}.shown`) }] : []),
                        ...(part ? [{ type: "text", value: part }] : []),
                    ]);
                    children.splice(i, 1, ...replaced);
                    i += replaced.length - 1;
                    used = true;
                } else if (
                    child.type === "raw" &&
                    !/^\s*<(script|style)\b/.test(value) &&
                    (value.includes(placeholder) || value.includes(patternPlaceholder))
                ) {
                    child.value = swap(value, value.includes("{@html `") ? inTemplate : inMarkup);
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
