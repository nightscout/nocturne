import { describe, it, expect } from "vitest";
import { existsSync, readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";

/**
 * `ReorderDevices` is the one generated command whose body is an array, and the generator used to
 * drop such a body from both the wrapper signature and the client call. Typechecking caught that
 * only because the client method then received too few arguments; a body bound as optional
 * satisfies the arity and posts nothing, so the emitted source is what has to be asserted.
 *
 * The generated tree is gitignored and appears after an API build.
 */
const WRAPPER = fileURLToPath(
  new URL("./generated/patientRecords.generated.remote.ts", import.meta.url)
);

const ABSENT =
  "src/lib/api/generated/patientRecords.generated.remote.ts is not present — run `dotnet build src/API/Nocturne.API/Nocturne.API.csproj -p:GenerateNSwagClient=true` first.";

function reorderDevicesSource(): string {
  const source = readFileSync(WRAPPER, "utf8");
  const start = source.indexOf("export const reorderDevices =");
  return source.slice(start, source.indexOf("\n});", start));
}

describe("the array body a generated command carries", () => {
  it("validates it as a required array", (ctx) => {
    if (!existsSync(WRAPPER)) ctx.skip(ABSENT);

    expect(reorderDevicesSource()).toContain(
      "command(z.array(DeviceRankAssignmentSchema), async (request) =>"
    );
  });

  it("hands it to the client instead of an empty object", (ctx) => {
    if (!existsSync(WRAPPER)) ctx.skip(ABSENT);

    expect(reorderDevicesSource()).toContain(".reorderDevices(request);");
  });
});
