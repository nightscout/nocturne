/**
 * Names the published films whose notes changed after they were rendered: `node
 * scripts/old-notes.js`. On GitHub it is a notice on the pull request. It never fails for an old
 * film, because a render is started by a person, when it suits. A page that only looks different is
 * not found.
 */
import { readManifest, withOldNotes } from "./published.js";

const old = await withOldNotes(readManifest());
if (!old.length) {
  console.log("Every published film has the notes of its script.");
} else {
  const text = `The notes of ${old.length} published film(s) changed after the render: ${old.join(" ")}. This does not block the merge. To render them again, start the "Render films" workflow with these names.`;
  console.log(
    process.env.GITHUB_ACTIONS ? `::warning title=Published films with old notes::${text}` : text
  );
}
