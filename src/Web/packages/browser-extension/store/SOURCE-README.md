# Nocturne for Firefox: source code

This archive is the source of the Nocturne add-on. The add-on is in
`packages/browser-extension`. The other packages are the parts of the Nocturne web app that the
add-on compiles in (its components, styles and fonts) and the generated API client.

The complete project is open source (AGPL-3.0) at https://github.com/nightscout/nocturne.

## Requirements

- Node.js 24.22.1 or later (https://nodejs.org)
- pnpm 11 (`npm install --global pnpm@11`, or `corepack enable` and `corepack prepare pnpm@11 --activate`)

All other tools (Vite, Svelte, Tailwind CSS, TypeScript) install from `pnpm-lock.yaml`.
The build does not need a network connection after the install.

## Build

Run these commands in the directory that holds this file:

```bash
pnpm install --frozen-lockfile --filter "@nocturne/browser-extension..."
pnpm --filter @nocturne/browser-extension run build:firefox
```

The add-on is then in `packages/browser-extension/dist/firefox`. Its files are the same, byte for
byte, as the files of the submitted add-on.

`pnpm --filter @nocturne/browser-extension run build` builds the Chrome version
(`dist/chrome`) too.

## Generated files

`packages/api-client/src` is generated from the Nocturne API's OpenAPI document
(`packages/api-client/src/openapi.json`) by NSwag and a Zod schema generator during the .NET
build of the API. It is included as it was generated, because that build needs the .NET SDK.
The `locales` directory holds the translation catalogs that the Nocturne web app reads.

The add-on does not include minified third-party files. Vite bundles and minifies the code at
build time.
