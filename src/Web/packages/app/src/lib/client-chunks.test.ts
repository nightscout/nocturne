import { describe, expect, it } from "vitest";
import { compileHints } from "../../client-chunks";

type Bundle = Record<string, { type: string; fileName: string; code?: string }>;

describe("compileHints", () => {
  const plugin = compileHints() as unknown as {
    generateBundle: { handler: (options: object, bundle: Bundle) => void };
    writeBundle: (this: { error: (message: string) => never }, options: object, b: Bundle) => void;
  };
  const context = {
    error: (message: string): never => {
      throw new Error(message);
    },
  };
  const bundle = (): Bundle => ({
    a: { type: "chunk", fileName: "a.js", code: "const __vite__mapDeps=1;\nlet a;" },
    b: { type: "asset", fileName: "b.css" },
  });

  it("puts the hint above everything else in a script", () => {
    const built = bundle();
    plugin.generateBundle.handler({}, built);
    expect(built.a.code).toMatch(/^\/\/# allFunctionsCalledOnLoad\nconst __vite__mapDeps/);
    expect(() => plugin.writeBundle.call(context, {}, built)).not.toThrow();
  });

  it("fails a build in which a script does not start with it", () => {
    expect(() => plugin.writeBundle.call(context, {}, bundle())).toThrow("a.js does not start");
  });
});
