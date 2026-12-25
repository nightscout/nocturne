import { svelteConfig } from "@nocturne/eslint-config";

export default [
  ...svelteConfig({
    shadcnSettings: { ui: "@nocturne/ui/ui" },
    noRestyle: {
      allow: ["layout"],
      // The same allowances @nocturne/app makes for these components.
      contracts: [
        {
          pattern: "^Card(Header|Content|Footer)$",
          allow: ["layout", "spacing", "border-t", "border-b"],
        },
        { pattern: "^CardTitle$", allow: ["layout", "typography", "gap"] },
      ],
    },
  }),
  {
    languageOptions: {
      globals: { chrome: "readonly" },
    },
  },
];
