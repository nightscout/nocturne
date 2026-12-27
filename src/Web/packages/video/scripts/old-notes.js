/**
 * Names the published films whose notes changed after they were rendered: `node
 * scripts/old-notes.js`. On GitHub it is a notice on the pull request. It never fails for an old
 * film, because a render is started by a person, when it suits. A page that only looks different is
 * not found.
 */
import { readManifest, withOldNotes } from "./published.js";

const { old, gone } = await withOldNotes(readManifest());
const lines = [];
if (old.length)
  lines.push(
    `The notes of ${old.length} published film(s) changed after the render: ${old.join(" ")}. This does not block the merge. To render them again, start the "Render films" workflow with these names.`
  );
if (gone.length)
  lines.push(`Published film(s) with no script: ${gone.join(" ")}. Remove them from published/.`);
if (!lines.length) {
  console.log("Every published film has the notes of its script.");
}
for (const line of lines)
  console.log(
    process.env.GITHUB_ACTIONS ? `::notice title=Published films with old notes::${line}` : line
  );
