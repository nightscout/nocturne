const REMOTE_MODULE = /\.remote(\.[jt]s)?$/;
const READS = new Set(["current", "error", "loading", "ready"]);

// What passes on the value of an expression in it.
const PASSES_ON = new Set([
  "ChainExpression",
  "ConditionalExpression",
  "LogicalExpression",
  "TSAsExpression",
  "TSNonNullExpression",
  "TSSatisfiesExpression",
]);

// Array methods that run their callback before they return.
const RUNS_NOW = new Set([
  "every",
  "filter",
  "find",
  "flatMap",
  "forEach",
  "map",
  "reduce",
  "some",
]);

const isFunction = ({ type }) =>
  type === "ArrowFunctionExpression" ||
  type === "FunctionExpression" ||
  type === "FunctionDeclaration";

const runsNow = ({ parent }) =>
  parent.type === "CallExpression" && RUNS_NOW.has(parent.callee.property?.name);

const isInFunction = (node) => {
  let at = node.parent;
  while (at && !isFunction(at)) at = at.parent;
  return at != null;
};

/** The function whose run a node is part of; none for a callback that runs at once outside one. */
const functionOf = (node) => {
  let at = node.parent;
  while (at && !(isFunction(at) && !runsNow(at))) at = at.parent;
  return at;
};

/** The outermost expression whose value can be the value of `node`. */
const valueOf = (node) => {
  let at = node;
  while (PASSES_ON.has(at.parent.type) && at.parent.test !== at) at = at.parent;
  return at;
};

const nameOf = ({ computed, key, property = key }) =>
  computed ? property.value : (property.name ?? property.value);

const isRead = (node) =>
  node.parent.type === "MemberExpression" &&
  node.parent.object === node &&
  READS.has(nameOf(node.parent));

/** Whether a use only asks if there is a query. */
const isTest = (node) => {
  const { parent } = node;
  return (
    parent.test === node ||
    parent.type === "UnaryExpression" ||
    parent.type === "BinaryExpression" ||
    (parent.type === "LogicalExpression" && parent.operator === "&&" && parent.left === node)
  );
};

/**
 * A query read with no reference to it is dropped by the garbage collector, and its answer is lost;
 * `held` in src/lib/api/held-query.svelte.ts says how, and holds one.
 *
 * The rule sees a query called from a remote module and read in the same expression, taken apart
 * where it is called, or read through the variable of a function that nothing else keeps. It does
 * not see one that another function of the app returns or is handed to make, one assigned to a
 * variable later, or one read from an array or object: hold that where it is read.
 */
export const heldQuery = {
  rules: {
    "no-unheld-query": {
      meta: {
        type: "problem",
        schema: [],
        messages: {
          unheld:
            "Nothing keeps the query {{name}}(...) while this reads it, so the garbage collector can drop it before its answer arrives, and the answer is lost. Wrap the call: held({{name}}(...)), from #lib/api/held-query.svelte.js, or keep the query in a variable of the component or a $derived of its own. held() does nothing outside a $derived, an effect or the markup: in an event handler, await the query.",
        },
      },
      create: (context) => {
        /**
         * Whether only the function that makes `variable` uses it, reads it, and waits for no
         * answer.
         */
        const isDropped = (variable, home) => {
          const uses = variable.references.filter(({ init }) => !init).map((r) => r.identifier);
          return (
            uses.some(isRead) &&
            uses.every((use) => functionOf(use) === home && (isRead(use) || isTest(use)))
          );
        };

        const isUnheld = (call) => {
          const value = valueOf(call);
          if (isRead(value)) return true;
          const { parent } = value;
          const home = functionOf(value);
          if (parent.type !== "VariableDeclarator" || parent.init !== value) return false;
          if (parent.id.type === "ObjectPattern")
            return parent.id.properties.some(
              (it) => it.type === "Property" && READS.has(nameOf(it))
            );
          return (
            isInFunction(value) &&
            parent.id.type === "Identifier" &&
            isDropped(context.sourceCode.getDeclaredVariables(parent)[0], home)
          );
        };

        return {
          ImportDeclaration(node) {
            if (!REMOTE_MODULE.test(node.source.value)) return;
            for (const variable of context.sourceCode.getDeclaredVariables(node)) {
              const isNamespace = variable.defs[0].node.type === "ImportNamespaceSpecifier";
              for (const { identifier } of variable.references) {
                const { parent } = identifier;
                const callee =
                  isNamespace && parent.type === "MemberExpression" ? parent : identifier;
                const call = callee.parent;
                if (call.type !== "CallExpression" || call.callee !== callee) continue;
                if (!isUnheld(call)) continue;
                context.report({
                  node: call,
                  messageId: "unheld",
                  data: { name: context.sourceCode.getText(callee) },
                });
              }
            }
          },
        };
      },
    },
  },
};
