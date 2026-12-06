const isOne = (node) => node.type === "Literal" && node.value === 1;
const isText = (node) =>
  node.type === "TemplateLiteral" ||
  (node.type === "Literal" && typeof node.value === "string");

const comparesWithOne = (test) =>
  test.type === "BinaryExpression" &&
  ["===", "!==", "==", "!="].includes(test.operator) &&
  (isOne(test.left) || isOne(test.right)) &&
  // A parity test (i % 2 === 1) is not a count.
  ![test.left, test.right].some(
    (side) => side.type === "BinaryExpression" && side.operator === "%"
  );

const startsWithOneWord = (children = []) => {
  const first = children.find(
    (child) => child.type !== "SvelteText" || child.value.trim() !== ""
  );
  if (first?.type === "SvelteElement") return startsWithOneWord(first.children);
  return first?.type === "SvelteText" && /^\s*1\s/.test(first.value);
};

// A count word picks its form per locale, which a hand-rolled English guard cannot.
export const countPlural = {
  rules: {
    "no-count-guard": {
      meta: {
        type: "problem",
        schema: [],
        messages: {
          guard:
            'A count word is chosen by plural(n, ["# meal", "# meals"]) with the forms written inline, so each locale picks its own form. A comparison with 1 that picks wording, not a count word, takes an eslint-disable with the reason.',
          block:
            'A count word in an {#if} block that compares with 1 is chosen by plural(n, ["# meal", "# meals"]) with the forms written inline, so each locale picks its own form.',
          forms:
            'wuchale reads the forms of plural(n, [...]) only when each is a string literal. Write the plural inside the sentence, plural(n, ["# record", "# records"]), or reword so each form is a literal.',
        },
      },
      create: (context) => ({
        ConditionalExpression(node) {
          if (!comparesWithOne(node.test)) return;
          if (isText(node.consequent) || isText(node.alternate))
            context.report({ node, messageId: "guard" });
        },
        SvelteIfBlock(node) {
          if (!comparesWithOne(node.expression)) return;
          if (
            startsWithOneWord(node.children) ||
            startsWithOneWord(node.else?.children)
          )
            context.report({ node, messageId: "block" });
        },
        CallExpression(node) {
          if (
            node.callee.type !== "Identifier" ||
            node.callee.name !== "plural"
          )
            return;
          const forms = node.arguments[1];
          if (
            forms &&
            !(
              forms.type === "ArrayExpression" &&
              forms.elements.every(
                (element) =>
                  element?.type === "Literal" &&
                  typeof element.value === "string"
              )
            )
          )
            context.report({ node: forms, messageId: "forms" });
        },
      }),
    },
  },
};
