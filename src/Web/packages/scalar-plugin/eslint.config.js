import { SHADCN_FILES, svelteConfig } from "@nocturne/eslint-config";

export default [
  ...svelteConfig({
    // Scalar loads the plugin into its own page, outside the design system and with no component
    // library, so the diagram draws its own full screen button.
    rawButtonFiles: ["src/components/Diagram.svelte"]
  }),
  {
    // The plugin styles itself with scoped plain CSS over Scalar's --scalar-* properties and does
    // not use Tailwind, so the Tailwind class rules have nothing to check.
    files: SHADCN_FILES,
    rules: {
      "shadcn/no-restyle": "off",
      "shadcn/no-raw-colors": "off",
      "shadcn/no-arbitrary-values": "off",
      "shadcn/no-unknown-classes": "off",
      "shadcn/require-static-classes": "off"
    }
  }
];
