/* eslint-disable security/detect-non-literal-fs-filename -- every path is a remote module the linted file imports */
import { existsSync, readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";

const APP = resolve(import.meta.dirname, "..");
const REMOTE_MODULE = /\.remote(\.[jt]s)?$/;
const COMMAND_EXPORT = /^export const (\w+)\s*=\s*command\s*\(/gm;
const RE_EXPORT = /^export \{([^}]*)\} from ["']([^"']+)["']/gm;

// Array methods that run their callback before they return.
const RUNS_NOW = new Set([
  "every",
  "filter",
  "find",
  "findIndex",
  "flatMap",
  "forEach",
  "map",
  "reduce",
  "some",
  "sort",
]);

/** The names a remote module exports as commands, or null when the file is not there. */
const commandsOf = (source, importer) => {
  const path = source.replace(/\.[jt]s$/, "") + ".ts";
  const file = path.startsWith("#")
    ? resolve(APP, "src", path.slice(1))
    : resolve(dirname(importer), path);
  if (!existsSync(file)) return null;
  const text = readFileSync(file, "utf8");
  const commands = new Set([...text.matchAll(COMMAND_EXPORT)].map(([, name]) => name));
  for (const [, names, from] of text.matchAll(RE_EXPORT)) {
    const origin = commandsOf(from, file);
    for (const entry of names.split(",")) {
      const [name, exported = name] = entry.trim().split(/\s+as\s+/);
      if (origin?.has(name)) commands.add(exported);
    }
  }
  return commands;
};

const isFunction = (node) =>
  node.type === "ArrowFunctionExpression" ||
  node.type === "FunctionExpression" ||
  node.type === "FunctionDeclaration";

const contains = (outer, inner) =>
  outer.range[0] <= inner.range[0] && inner.range[1] <= outer.range[1];

/** Whether `parent` can finish without running `child`. */
const maySkip = (parent, child) => {
  switch (parent.type) {
    case "IfStatement":
    case "ConditionalExpression":
      return child !== parent.test;
    case "LogicalExpression":
      return child === parent.right;
    case "AssignmentExpression":
      return child === parent.right && ["??=", "||=", "&&="].includes(parent.operator);
    case "SwitchCase":
      return true;
    case "WhileStatement":
    case "ForStatement":
    case "ForInStatement":
    case "ForOfStatement":
      return child === parent.body;
    case "CatchClause":
      return true;
    default:
      return false;
  }
};

/** Whether `fn` has always awaited something by the time it reaches `call`. */
const awaitedBefore = (fn, call, awaits) =>
  awaits.some((node) => {
    if (contains(node, call) || node.range[1] > call.range[1]) return false;
    for (let child = node; ; child = child.parent) {
      if (child === fn) return true;
      if (isFunction(child)) return false;
      if (contains(child.parent, call))
        return (
          contains(fn, child) &&
          (child.parent.type === "SwitchCase" || !maySkip(child.parent, child))
        );
      if (maySkip(child.parent, child)) return false;
    }
  });

const isEffect = ({ type, name, object, property }) =>
  (type === "Identifier" && name === "$effect") ||
  (type === "MemberExpression" && object.name === "$effect" && property.name === "pre");

/** Whether an effect runs `call` while it still tracks what is read. */
const isTracked = (call, awaits) => {
  for (let node = call; node.parent; node = node.parent) {
    if (!isFunction(node)) continue;
    if (awaitedBefore(node, call, awaits)) return false;
    const { parent } = node;
    if (parent.type === "NewExpression" && parent.callee.name === "Promise") continue;
    if (parent.type !== "CallExpression") return false;
    if (parent.callee === node) continue;
    if (isEffect(parent.callee)) return true;
    if (!RUNS_NOW.has(parent.callee.property?.name)) return false;
  }
  return false;
};

/**
 * A command's call reads and writes its own pending count before it returns, so an effect that
 * tracks the call runs again because of it, without end.
 *
 * The rule does not see a call through a helper, even one declared in the effect, nor through a
 * prop or a local variable that holds the command.
 */
export const effectCommand = {
  rules: {
    "no-tracked-command": {
      meta: {
        type: "problem",
        schema: [],
        messages: {
          tracked:
            "This effect calls the remote command {{name}} and tracks the call. A command changes its own pending count when it is called, so the effect runs again and sends the request without end (effect_update_depth_exceeded). Read what the effect depends on first, then wrap the call: untrack(() => {{name}}(...)).",
          unresolved:
            "This effect calls {{name}} from {{source}}, which is not on disk, so the rule cannot tell a command from a query. Build the generated client, or correct the path.",
        },
      },
      create: (context) => {
        const awaits = [];
        const calls = [];

        return {
          AwaitExpression: (node) => void awaits.push(node),
          ImportDeclaration(node) {
            const source = node.source.value;
            if (!REMOTE_MODULE.test(source)) return;
            const commands = commandsOf(source, context.filename);
            for (const variable of context.sourceCode.getDeclaredVariables(node)) {
              const { node: specifier } = variable.defs[0];
              const isNamespace = specifier.type === "ImportNamespaceSpecifier";
              for (const { identifier } of variable.references) {
                const { parent } = identifier;
                const isMember =
                  parent.type === "MemberExpression" &&
                  parent.object === identifier &&
                  !parent.computed;
                if (isNamespace && !isMember) continue;
                const callee = isNamespace ? parent : identifier;
                const call = callee.parent;
                if (call.type !== "CallExpression" || call.callee !== callee) continue;
                const exported = isNamespace ? parent.property.name : specifier.imported?.name;
                if (commands && !commands.has(exported)) continue;
                calls.push({
                  node: call,
                  messageId: commands ? "tracked" : "unresolved",
                  data: { name: context.sourceCode.getText(callee), source },
                });
              }
            }
          },
          "Program:exit"() {
            for (const call of calls) if (isTracked(call.node, awaits)) context.report(call);
          },
        };
      },
    },
  },
};
