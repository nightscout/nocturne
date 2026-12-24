import { createHash } from "node:crypto";
import { readdirSync, statSync } from "node:fs";
import { dirname, join, relative, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { crc32 as zlibCrc32 } from "node:zlib";
import { describe, expect, it } from "vitest";
import { DOCS_NAV_SECTIONS } from "#lib/data/docs-nav.js";
import { linkText, llmsTxt } from "#lib/llms.js";
import { frontmatter, SKILLS } from "./catalogue.js";
import { DISCOVERY_SCHEMA, discoveryIndex } from "./discovery.js";
import { crc32, zip } from "./zip.js";

const here = dirname(fileURLToPath(import.meta.url));
const skillsRoot = resolve(here, "../../../../../../../skills");
const docsContent = resolve(here, "../../content/docs");
const docsRoutes = resolve(here, "../../routes/docs");

/** The fields the Agent Skills specification defines (https://agentskills.io/specification). */
const SPEC_FIELDS = [
  "name",
  "description",
  "license",
  "compatibility",
  "metadata",
  "allowed-tools",
];

/**
 * The specification allows 1024 characters; claude.ai's skill upload documents 200
 * (https://support.claude.com/en/articles/12512198-creating-custom-skills), and the ZIP each skill
 * is offered as must pass that upload.
 */
const DESCRIPTION_LIMIT = 200;

function filesUnder(dir: string): string[] {
  return readdirSync(dir).flatMap((entry) => {
    const path = join(dir, entry);
    return statSync(path).isDirectory() ? filesUnder(path) : [path];
  });
}

/** Every docs path the site serves: each sidebar link, each markdown page, each bespoke route. */
function docsPaths(): Set<string> {
  const paths = new Set<string>(DOCS_NAV_SECTIONS.flatMap((s) => s.items.map((i) => i.href)));
  for (const file of filesUnder(docsContent).filter((f) => f.endsWith(".svx"))) {
    const slug = relative(docsContent, file)
      .replaceAll("\\", "/")
      .replace(/\.svx$/, "")
      .replace(/\/?index$/, "");
    paths.add(slug ? `/docs/${slug}` : "/docs");
  }
  for (const file of filesUnder(docsRoutes).filter((f) => f.endsWith("+page.svelte"))) {
    const route = relative(docsRoutes, dirname(file)).replaceAll("\\", "/");
    if (!route.includes("[")) paths.add(route ? `/docs/${route}` : "/docs");
  }
  return paths;
}

describe("the skills folder", () => {
  it("is found by the catalogue", () => {
    const folders = readdirSync(skillsRoot).filter((entry) =>
      statSync(join(skillsRoot, entry)).isDirectory()
    );
    expect(SKILLS.map((skill) => skill.folder).sort()).toEqual(folders.sort());
    expect(SKILLS.length).toBeGreaterThan(0);
  });

  it("holds one SKILL.md per skill, since the index serves that file alone", () => {
    for (const skill of SKILLS) {
      const files = filesUnder(join(skillsRoot, skill.folder)).map((f) =>
        relative(skillsRoot, f).replaceAll("\\", "/")
      );
      expect(files).toEqual([`${skill.folder}/SKILL.md`]);
    }
  });
});

describe.each(SKILLS.map((skill) => [skill.folder, skill] as const))("skill %s", (_, skill) => {
  it("has a name the specification allows, equal to its folder", () => {
    expect(skill.name).toBe(skill.folder);
    expect(skill.name.length).toBeLessThanOrEqual(64);
    expect(skill.name).toMatch(/^[a-z0-9]+(-[a-z0-9]+)*$/);
  });

  it("has a description that fits every client", () => {
    expect(skill.description.length).toBeGreaterThan(0);
    expect(skill.description.length).toBeLessThanOrEqual(DESCRIPTION_LIMIT);
  });

  it("uses only the fields the specification defines", () => {
    const block = skill.source.match(/^---\n([\s\S]*?)\n---\n/);
    expect(block).not.toBeNull();
    const keys = (block?.[1] ?? "")
      .split("\n")
      .flatMap((line) => line.match(/^([^\s:#][^:]*):/)?.[1] ?? []);
    expect(keys.filter((key) => !SPEC_FIELDS.includes(key))).toEqual([]);
    const compatibility = frontmatter(skill.source).compatibility;
    if (compatibility !== undefined) expect(compatibility.length).toBeLessThanOrEqual(500);
  });

  it("stays under the 500 lines the specification recommends", () => {
    expect(skill.source.split("\n").length).toBeLessThan(500);
  });

  it("links only to docs pages that exist", () => {
    const known = docsPaths();
    const linked = [
      ...skill.source.matchAll(/https:\/\/getnocturne\.dev(\/docs[^\s)>`'"]*)/g),
      ...skill.source.matchAll(/`(\/docs\/[^`\s]*)`/g),
    ].map((match) => match[1].replace(/[#?].*$/, "").replace(/[.,;:]$/, ""));
    expect(linked.filter((path) => !known.has(path))).toEqual([]);
  });
});

describe("the discovery index", () => {
  const index = discoveryIndex(SKILLS, "");

  it("is written to version 0.2.0 of the discovery RFC", () => {
    expect(index.$schema).toBe(DISCOVERY_SCHEMA);
    expect(index.skills.map((entry) => entry.name)).toEqual(SKILLS.map((skill) => skill.name));
  });

  it("gives each SKILL.md its address and the digest of its bytes", () => {
    for (const [i, entry] of index.skills.entries()) {
      const skill = SKILLS[i];
      expect(entry.type).toBe("skill-md");
      expect(entry.description).toBe(skill.description);
      expect(entry.url).toBe(`/.well-known/agent-skills/${skill.name}/SKILL.md`);
      expect(entry.digest).toMatch(/^sha256:[a-f0-9]{64}$/);
      expect(entry.digest).toBe(
        `sha256:${createHash("sha256").update(Buffer.from(skill.source, "utf8")).digest("hex")}`
      );
    }
  });

  it("keeps the base path of a site served below the root", () => {
    expect(discoveryIndex(SKILLS, "/nocturne").skills[0].url).toMatch(
      /^\/nocturne\/\.well-known\/agent-skills\//
    );
  });
});

describe("zip", () => {
  const data = new TextEncoder().encode("---\nname: x\n---\n");

  it("computes the same CRC-32 as zlib", () => {
    expect(crc32(data)).toBe(zlibCrc32(data));
    expect(crc32(new Uint8Array())).toBe(0);
  });

  it("writes local headers, a central directory and its end record", () => {
    const archive = zip([
      { path: "x/", data: new Uint8Array() },
      { path: "x/SKILL.md", data },
    ]);
    const view = new DataView(archive.buffer);
    const end = archive.length - 22;
    expect(view.getUint32(end, true)).toBe(0x06054b50);
    expect(view.getUint16(end + 10, true)).toBe(2);
    const directory = view.getUint32(end + 16, true);
    expect(view.getUint32(directory, true)).toBe(0x02014b50);
    expect(view.getUint32(0, true)).toBe(0x04034b50);

    const second = 30 + "x/".length;
    expect(view.getUint32(second, true)).toBe(0x04034b50);
    expect(view.getUint32(second + 14, true)).toBe(zlibCrc32(data));
    const nameEnd = second + 30 + "x/SKILL.md".length;
    expect(new TextDecoder().decode(archive.slice(second + 30, nameEnd))).toBe("x/SKILL.md");
    expect(archive.slice(nameEnd, nameEnd + data.length)).toEqual(data);
  });

  it("gives the same bytes for the same files", () => {
    expect(zip([{ path: "a", data }])).toEqual(zip([{ path: "a", data }]));
  });
});

describe("llms.txt", () => {
  const text = llmsTxt("https://getnocturne.dev", SKILLS);

  it("opens with the title and the summary", () => {
    const [title, blank, summary] = text.split("\n");
    expect(title).toBe("# Nocturne");
    expect(blank).toBe("");
    expect(summary).toMatch(/^> /);
  });

  it("lists every sidebar page and every skill with an absolute link", () => {
    for (const item of DOCS_NAV_SECTIONS.flatMap((section) => section.items)) {
      expect(text).toContain(`](https://getnocturne.dev${item.href})`);
    }
    for (const skill of SKILLS) {
      expect(text).toContain(
        `](https://getnocturne.dev/.well-known/agent-skills/${skill.name}/SKILL.md): `
      );
    }
  });

  it("escapes brackets and backslashes in link text", () => {
    expect(linkText("a [b] \\c")).toBe("a \\[b\\] \\\\c");
  });

  it("puts no heading above H3 before the first section", () => {
    const preamble = text.split("\n## ")[0].split("\n").slice(1);
    expect(preamble.filter((line) => /^#{1,2} /.test(line))).toEqual([]);
  });
});
