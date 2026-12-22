import { transformWithEsbuild } from "vite";

/**
 * One error arm of the codegen config as a callable function, compiled the way the build compiles
 * the generated file it is spliced into. The arm reaches its helpers by import there, so a caller
 * names them in `parameters` and passes them in.
 *
 * Call it at module level: a compile inside a test counts against that test's timeout.
 */
export async function compileArm<Arm extends (...args: never[]) => never>(
  parameters: string,
  source: string
): Promise<Arm> {
  const compiled = await transformWithEsbuild(`(${parameters}) => { ${source}; }`, "arm.ts", {
    loader: "ts",
  });
  return new Function(`return ${compiled.code.trim().replace(/;$/, "")}`)();
}
