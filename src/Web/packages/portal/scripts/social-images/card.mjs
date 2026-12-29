/** One social card as HTML: the page's name on the left, its picture on the right. */

/** @typedef {{ html: string; className: string }} Drawn */

/** @param {string} text */
function escapeHtml(text) {
  return text.replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;");
}

/** The right-hand side of the card, which a picture taller than it runs off at the bottom. */
const STAGE = { width: 660, height: 630, margin: 56 };

/**
 * @param {string} src
 * @param {{ width: number; height: number }} source
 * @param {readonly number[] | undefined} crop
 * @returns {Drawn}
 */
export function drawImage(src, source, crop) {
  const [x, y, width, height] = crop ?? [0, 0, source.width, source.height];
  // A wide page fills the stage to its right edge and past it; a dialog or a card stays whole.
  const isPage = width / height > 1.15 && height > 900;
  const isTall = height / width > 1.15;
  const shown = isPage ? 900 : isTall ? 470 : STAGE.width - STAGE.margin;
  const scale = shown / width;
  const top = Math.max(STAGE.margin, (STAGE.height - height * scale) / 2);
  const frame = `top:${top}px;width:${shown}px;height:${height * scale}px;`;
  const image = `width:${source.width * scale}px;left:${-x * scale}px;top:${-y * scale}px;`;
  return {
    className: isPage ? "page" : isTall ? "tall" : "whole",
    html: `<div class="frame" style="${frame}"><img src="${src}" style="${image}" alt=""></div>`,
  };
}

/**
 * @param {string[]} logos
 * @param {string} own Nocturne's logo.
 * @returns {Drawn}
 */
export function drawLogos(logos, own) {
  const tile = (/** @type {string} */ src, kind = "") =>
    `<div class="tile ${kind}"><img src="${src}" alt=""></div>`;
  return logos.length === 1
    ? { className: "pair", html: `${tile(logos[0])}<div class="link"></div>${tile(own, "own")}` }
    : { className: "grid", html: logos.map((src) => tile(src)).join("") };
}

/**
 * @param {string} code
 * @returns {Drawn}
 */
export function drawCode(code) {
  const longest = Math.max(...code.split("\n").map((line) => line.length));
  // 0.6 is the width of a monospaced character, as a part of its size.
  const size = Math.min(34, Math.floor((STAGE.width - STAGE.margin - 72) / (longest * 0.6)));
  return {
    className: "code",
    html: `<pre style="font-size:${size}px">${escapeHtml(code)}</pre>`,
  };
}

/** @param {string} heading */
function headingSize(heading) {
  const longestWord = Math.max(...heading.split(/\s+/).map((word) => word.length));
  if (longestWord > 13 || heading.length > 34) return 50;
  return heading.length > 22 ? 58 : 68;
}

/** @param {{ heading: string; line?: string; logo: string; picture: Drawn; start: number }} card */
export function cardHtml({ heading, line, logo, picture, start }) {
  return `<section class="clip card" data-start="${start}" data-duration="1" data-track-index="0">
  <div class="words">
    <div class="brand"><img src="${logo}" alt="">Nocturne</div>
    <div>
      <h1 style="font-size:${headingSize(heading)}px">${escapeHtml(heading)}</h1>
      ${line ? `<p>${escapeHtml(line)}</p>` : ""}
    </div>
  </div>
  <div class="stage ${picture.className}">${picture.html}</div>
</section>`;
}

/** @param {{ cards: string[]; width: number; height: number; font: string }} composition */
export function compositionHtml({ cards, width, height, font }) {
  return `<!doctype html>
<html lang="en">
<head>
<meta charset="UTF-8">
<meta name="viewport" content="width=${width}, height=${height}">
<title>Nocturne social cards</title>
<style>
@font-face { font-family: "Cabin"; src: url("${font}") format("truetype"); font-weight: 400 700; }
* { box-sizing: border-box; margin: 0; }
html, body, #root { width: ${width}px; height: ${height}px; overflow: hidden; background: #0a0a1a; }
#root { position: relative; }
.card {
  position: absolute; inset: 0; overflow: hidden; background: #0a0a1a; color: #fff;
  border-left: 14px solid #c92a45; font-family: "Cabin", sans-serif;
}
.words {
  position: absolute; left: 50px; top: 56px; bottom: 64px; width: 420px;
  display: flex; flex-direction: column; justify-content: space-between;
}
.brand { display: flex; align-items: center; gap: 14px; font-size: 32px; font-weight: 600; }
.brand img { width: 52px; height: 52px; border-radius: 12px; }
h1 { font-weight: 700; line-height: 1.06; letter-spacing: -0.02em; text-wrap: balance; }
p { margin-top: 20px; font-size: 29px; line-height: 1.25; color: #b9bcd3; }
.stage { position: absolute; right: 0; top: 0; width: ${STAGE.width}px; height: ${STAGE.height}px; }
.frame { position: absolute; left: 0; overflow: hidden; border-radius: 16px; box-shadow: 0 0 0 2px #34374f; }
.frame img { position: absolute; max-width: none; }
.tall .frame { left: 95px; }
.pair { display: flex; align-items: center; padding-left: 20px; }
.grid { display: grid; grid-template-columns: 200px 200px; gap: 40px; place-content: center; }
.tile {
  width: 220px; height: 220px; flex: none; padding: 38px; border-radius: 40px; background: #fff;
  display: grid; place-items: center;
}
.grid .tile { width: 200px; height: 200px; }
.tile img { width: 100%; height: 100%; object-fit: contain; }
.own { padding: 0; overflow: hidden; background: none; box-shadow: 0 0 0 2px #34374f; }
.link { flex: none; width: 110px; height: 6px; background: #c92a45; }
.code { display: flex; align-items: center; }
pre {
  width: ${STAGE.width - STAGE.margin}px; padding: 40px 36px; border-radius: 16px; background: #15162b;
  box-shadow: 0 0 0 2px #34374f; color: #eceefa; line-height: 1.6;
  font-family: ui-monospace, "Cascadia Mono", "DejaVu Sans Mono", monospace;
}
</style>
</head>
<body>
<div id="root" data-composition-id="social-cards" data-start="0" data-duration="${cards.length}" data-width="${width}" data-height="${height}">
${cards.join("\n")}
</div>
<script>window.__timelines = window.__timelines || {};</script>
</body>
</html>
`;
}
