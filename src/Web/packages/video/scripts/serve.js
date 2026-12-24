/**
 * Serves a built composition's directory over HTTP, with `pages` (path to HTML) laid over its
 * files.
 */
import { createServer } from "node:http";
import { readFile } from "node:fs/promises";
import { extname } from "node:path";
import { fileURLToPath } from "node:url";

const TYPES = {
  ".html": "text/html",
  ".js": "text/javascript",
  ".css": "text/css",
  ".ttf": "font/ttf",
};

export async function serveComposition(composition, pages = {}) {
  const dir = fileURLToPath(new URL(`../compositions/${composition}/`, import.meta.url));
  const server = createServer(async (req, res) => {
    const { pathname } = new URL(req.url, "http://localhost");
    if (pages[pathname])
      return res.writeHead(200, { "content-type": "text/html" }).end(pages[pathname]);
    try {
      // Every path is under the composition directory; decodeURIComponent keeps the font's comma.
      const body = await readFile(
        dir + decodeURIComponent(pathname).replace(/^\/+/, "").replaceAll("..", "")
      );
      res
        .writeHead(200, { "content-type": TYPES[extname(pathname)] ?? "application/octet-stream" })
        .end(body);
    } catch {
      res.writeHead(404).end();
    }
  });
  await new Promise((resolve) => server.listen(0, resolve));
  return { url: `http://localhost:${server.address().port}`, close: () => server.close() };
}
