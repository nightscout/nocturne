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

const isFunction = ({ type }) =>
  type === "ArrowFunctionExpression" ||
  type === "FunctionExpression" ||
  type === "FunctionDeclaration";

const functionOf = (node) => {
  let at = node.parent;
  while (at && !isFunction(at)) at = at.parent;
  return at;
};

/** The outermost expression whose value can be the value of `node`. */
const valueOf = (node) => {
  let at = node;
  while (PASSES_ON.has(at.parent.type) && at.parent.test !== at) at = at.parent;
  return at;
};

const isRead = ({ parent }, node) =>
  parent.type === "MemberExpression" &&
  parent.object === node &&
  !parent.computed &&
  READS.has(parent.property.name);

/**
 * A query read with no reference to it is dropped by the garbage collector, and its answer is lost;
 * `held` in src/lib/api/held-query.ts says how, and holds one.
 *
 * The rule sees a query called from a remote module and read in the same expression, or through a
 * local variable of a function that nothing else keeps. It does not see one that another function
 * of the app returns: hold that where it is read.
 */
export const heldQuery = {
  rules: {
    "no-unheld-query": {
      meta: {
        type: "problem",
        schema: [],
        messages: {
          unheld:
            "Nothing keeps the query {{name}}(...) while this reads it, so the garbage collector can drop it before its answer arrives, and the answer is lost. Wrap the call: held({{name}}(...)), from #lib/api/held-query.js, or keep the query in a variable of the component or a $derived of its own.",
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
            uses.some((use) => isRead(use, use)) &&
            uses.every((use) => isRead(use, use) && functionOf(use) === home)
          );
        };

        const isUnheld = (call) => {
          const value = valueOf(call);
          if (isRead(value, value)) return true;
          const { parent } = value;
          const home = functionOf(value);
          if (parent.type !== "VariableDeclarator" || parent.init !== value || !home) return false;
          return (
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
