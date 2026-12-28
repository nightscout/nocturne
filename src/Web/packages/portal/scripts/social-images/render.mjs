/**
 * Draws the social card (`og:image`) of every page whose card is missing or out of date, with
 * HyperFrames, into static/og/:
 *
 * pnpm --filter @nocturne/portal run social-images # what is missing or out of date pnpm --filter
 * @nocturne/portal run social-images --all # every card pnpm --filter @nocturne/portal run
 * social-images docs/food # these pages
 *
 * Commit the images with src/lib/seo/social-cards.json. The pages come from the docs sidebar and
 * the blog, their pictures from pictures.mjs. A changed screenshot does not date a card, so name
 * the page to draw it again. HyperFrames downloads a headless Chrome on its first run; a card with
 * a moment of a film also needs ffmpeg on the PATH.
 */
import { execFileSync } from "node:child_process";
import {
  copyFileSync,
  existsSync,
  mkdirSync,
  readFileSync,
  readdirSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { createRequire } from "node:module";
import { basename, dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import sharp from "sharp";
import { runnerImport } from "vite";
import { cardHtml, compositionHtml, drawCode, drawImage, drawLogos } from "./card.mjs";
import { MAIN_COLUMN, PICTURES, SHOT_CROPS } from "./pictures.mjs";

const portal = resolve(dirname(fileURLToPath(import.meta.url)), "../..");
const packages = resolve(portal, "..");
const work = resolve(portal, ".social-images");
const cardsFile = resolve(portal, "src/lib/seo/social-cards.json");
const contentDir = resolve(portal, "src/content/docs");
const require = createRequire(import.meta.url);

/** @param {string} path */
const readJson = (path) => JSON.parse(readFileSync(path, "utf8"));
const screenshots = readJson(resolve(packages, "screenshots/manifest.json"));

/** @template T @param {string} path @returns {Promise<T>} */
const load = async (path) =>
  (await runnerImport(resolve(portal, path), { root: portal, configFile: false })).module;

const { SITE_PAGES, postPage } = await load("src/lib/seo/pages.ts");
const { SOCIAL_IMAGE_SIZE, cardText, socialImagePath } = await load("src/lib/seo/social-image.ts");
const { buildManifest, parseFrontmatter } = await load("../cms/src/blog/manifest.ts");

const blogDir = resolve(portal, "src/content/blog");
const posts = buildManifest(
  readdirSync(blogDir)
    .filter((file) => file.endsWith(".svx"))
    .map((file) => parseFrontmatter(readFileSync(resolve(blogDir, file), "utf8"), file))
    .filter(Boolean),
  true
).posts;
const pages = [...SITE_PAGES, ...posts.map(postPage).filter((post) => !post.image)];

/** The first screenshot a docs page embeds. */
function embeddedPicture(path) {
  const slug = path.replace(/^\/docs\/?/, "");
  const file = [`${slug}.svx`, `${slug}/index.svx`]
    .map((name) => resolve(contentDir, name))
    .find((name) => existsSync(name));
  const id = file && readFileSync(file, "utf8").match(/<Screenshot\s[^>]*?\bid="([^"]+)"/)?.[1];
  return id ? { shot: id } : undefined;
}

function pictureFor(page) {
  const parent = page.path.slice(0, page.path.lastIndexOf("/"));
  return (
    PICTURES[page.path] ??
    embeddedPicture(page.path) ??
    PICTURES[parent] ??
    embeddedPicture(parent) ??
    PICTURES["/"]
  );
}

/** Copies a file into the composition and returns its address there. */
function use(path) {
  const name = `${basename(dirname(path))}-${basename(path)}`;
  copyFileSync(path, resolve(work, "assets", name));
  return `assets/${name}`;
}

const useLogo = (file) => use(resolve(packages, "app/static/logos", file));

async function draw(picture) {
  if ("shot" in picture) {
    const image = screenshots[picture.shot]?.variants.dark;
    if (!image) throw new Error(`No screenshot "${picture.shot}" in @nocturne/screenshots`);
    const wholePage = image.width === 2880 && image.height === 1800;
    const drawn = drawImage(
      use(resolve(packages, "screenshots", image.file)),
      image,
      picture.crop ?? SHOT_CROPS[picture.shot] ?? (wholePage ? MAIN_COLUMN : undefined)
    );
    return { drawn, alt: "a screenshot of Nocturne" };
  }
  if ("film" in picture) {
    const still = resolve(work, "assets", `film-${picture.film}.png`);
    const film = resolve(packages, "video/published", `${picture.film}.mp4`);
    const seek = ["-v", "error", "-y", "-ss", String(picture.at), "-i", film, "-frames:v", "1"];
    execFileSync("ffmpeg", [...seek, still]);
    const size = { width: 1920, height: 1080 };
    return {
      drawn: drawImage(`assets/${basename(still)}`, size, picture.crop),
      alt: "a report in Nocturne",
    };
  }
  if ("file" in picture) {
    const path = resolve(packages, picture.file);
    const { width, height } = await sharp(path).metadata();
    return { drawn: drawImage(use(path), { width, height }, picture.crop), alt: picture.of };
  }
  if ("logos" in picture) {
    const drawn = drawLogos(picture.logos.map(useLogo), useLogo("nocturne.png"));
    return { drawn, alt: picture.of };
  }
  return { drawn: drawCode(picture.code), alt: picture.of };
}

const cards = existsSync(cardsFile) ? readJson(cardsFile) : {};
const args = process.argv.slice(2);
// No leading slash is needed: Git Bash on Windows turns such an argument into a file path.
const named = args
  .filter((arg) => !arg.startsWith("--"))
  .map((arg) => `/${arg.replace(/^\//, "")}`);
const imageFile = (path) => resolve(portal, `static${socialImagePath(path)}`);

function isStale(page) {
  const card = cards[page.path];
  const { heading, line } = cardText(page);
  return card?.heading !== heading || card?.line !== line || !existsSync(imageFile(page.path));
}

const unknown = named.filter((path) => !pages.some((page) => page.path === path));
if (unknown.length > 0) throw new Error(`No such page: ${unknown.join(", ")}`);
const chosen = pages.filter((page) =>
  named.length > 0 ? named.includes(page.path) : args.includes("--all") || isStale(page)
);

for (const path of Object.keys(cards)) {
  if (pages.some((page) => page.path === path)) continue;
  delete cards[path];
  rmSync(imageFile(path), { force: true });
}

if (chosen.length > 0) {
  rmSync(work, { recursive: true, force: true });
  mkdirSync(resolve(work, "assets"), { recursive: true });
  const logo = useLogo("nocturne.png");
  const font = use(resolve(packages, "app/static/fonts/Cabin-VariableFont_wdth,wght.ttf"));

  const sections = [];
  for (const [start, page] of chosen.entries()) {
    const { drawn, alt } = await draw(pictureFor(page));
    const text = cardText(page);
    sections.push(cardHtml({ ...text, logo, picture: drawn, start }));
    cards[page.path] = { ...text, alt: `${text.heading}, beside ${alt}` };
  }
  writeFileSync(
    resolve(work, "index.html"),
    compositionHtml({ cards: sections, ...SOCIAL_IMAGE_SIZE, font })
  );

  // Each card is on screen for one second; the still is taken in the middle of it.
  const hyperframes = require.resolve("hyperframes/package.json");
  const cli = resolve(dirname(hyperframes), readJson(hyperframes).bin.hyperframes);
  const moments = chosen.map((_, index) => index + 0.5);
  const stills = resolve(work, "stills");
  execFileSync(
    process.execPath,
    [
      cli,
      "snapshot",
      work,
      "--at",
      moments.join(","),
      "--no-end",
      "--keep",
      "--describe",
      "false",
    ].concat(["--timeout", "60000", "--output", stills]),
    { stdio: "inherit" }
  );

  await Promise.all(
    chosen.map(async (page, index) => {
      const target = imageFile(page.path);
      mkdirSync(dirname(target), { recursive: true });
      await sharp(resolve(stills, `at-${moments[index]}s.png`))
        .resize(SOCIAL_IMAGE_SIZE)
        .png({ palette: true, quality: 90, effort: 10 })
        .toFile(target);
    })
  );
  rmSync(work, { recursive: true, force: true });
}

const ordered = Object.fromEntries(
  pages.filter(({ path }) => cards[path]).map(({ path }) => [path, cards[path]])
);
writeFileSync(cardsFile, `${JSON.stringify(ordered, null, 2)}\n`);
console.log(`[social-images] drew ${chosen.length} of ${pages.length} card(s)`);
