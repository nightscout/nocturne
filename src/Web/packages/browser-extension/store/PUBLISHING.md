# Publishing to the Chrome Web Store and addons.mozilla.org

One source builds both packages. `LISTING.md` has the text and the answers for each store,
and `images/` has the pictures.

## Before the first release

These steps are done once, by a person with the store accounts.

1. **Chrome Web Store developer account.** Register at
   https://chrome.google.com/webstore/devconsole with the Nightscout Foundation's Google
   account (a one-time fee). Verify the publisher email, and verify `getnocturne.dev` in
   Google Search Console to show it as the official site.
2. **addons.mozilla.org developer account.** Sign in at https://addons.mozilla.org/developers/
   with a Mozilla account for the Foundation, and accept the distribution agreement.
3. **A reviewer site.** Both stores test the extension. Make a Nocturne account that a
   reviewer can sign in to on a site with sample data, and put its address and sign-in in
   the test instructions (`LISTING.md`). Seeded sample data keeps the reading and the alerts
   live.
4. **Privacy policy.** Make sure that https://getnocturne.dev/docs/browser-extension-privacy
   is live (the portal page `browser-extension-privacy.svx`). Both listings link to it.

## Release a version

1. Set `version` in `package.json`. Both manifests take it from there. The stores refuse a
   version that is not higher than the last one.
2. Build and check the packages:

   ```bash
   cd src/Web/packages/browser-extension
   pnpm run check && pnpm run test && pnpm run lint:ci
   pnpm run build
   pnpm run lint:firefox      # addons.mozilla.org's checks, warnings fail
   pnpm run package           # artifacts/nocturne-{chrome,firefox,source}-<version>.zip
   pnpm run verify-source     # rebuilds from the source zip and compares, as AMO's review does
   ```

   `package` reads the generated API client and the files on disk, so build the API first
   (`dotnet build src/API/Nocturne.API/Nocturne.API.csproj`) and package from a clean commit.

3. Merge the version change, then push the tag `browser-extension-v<version>`. The
   `Browser extension release` workflow builds the packages again, checks them, and uploads
   them as a workflow artifact.

### First version in each store

The workflow cannot make a new listing, so submit the first version by hand:

- **Chrome Web Store:** in the developer dashboard, select **New item**, upload
  `nocturne-chrome-<version>.zip`, and fill in the store listing, the privacy practices and
  the test instructions from `LISTING.md`. Submit for review.
- **addons.mozilla.org:** select **Submit a New Add-on**, choose **On this site**, upload
  `nocturne-firefox-<version>.zip`, answer **Yes** to the source code question, and upload
  `nocturne-source-<version>.zip`. Fill in the listing and the notes to reviewer from
  `LISTING.md`. Do not select Firefox for Android.

The Firefox add-on id is `browser-extension@getnocturne.dev` (`GECKO_ID` in `manifest.ts`).
The AMO listing is tied to it, so never change it.

### Later versions

When the repository secrets below are set, a tag push uploads both packages and submits them
for review. The stores publish them when the review passes. A store whose secrets are not set
is skipped with a warning, and its package is in the workflow artifact for a manual upload.

| Secret                               | Where to get it                                                                                      |
| ------------------------------------ | ---------------------------------------------------------------------------------------------------- |
| `CWS_PUBLISHER_ID`                   | Chrome Web Store developer dashboard, account page                                                   |
| `CWS_EXTENSION_ID`                   | The item id in the dashboard, after the first upload                                                 |
| `CWS_CLIENT_ID`, `CWS_CLIENT_SECRET` | A Google Cloud OAuth client (type: desktop app) in a project with the Chrome Web Store API turned on |
| `CWS_REFRESH_TOKEN`                  | A refresh token for that client with the `https://www.googleapis.com/auth/chromewebstore` scope      |
| `AMO_JWT_ISSUER`, `AMO_JWT_SECRET`   | https://addons.mozilla.org/developers/addon/api/key/                                                 |

## What the Firefox review looks at

- The add-on is built (Vite bundles and minifies it), so AMO needs the source package and a
  build that gives the same files. `pnpm run verify-source` does the reviewer's steps in an
  empty directory and fails on any difference. Keep it passing: a build output that depends
  on the machine (an absolute path, a date) fails the review.
- Svelte compiles components with `fragments: "tree"`, so the bundle never sets `innerHTML`,
  which `web-ext lint` reports as unsafe.
- `data_collection_permissions` in the manifest tells Firefox users what the add-on sends.
  Change it, and the privacy policy, if the add-on starts to send other data.

## The pictures

`images/` holds the screenshots (1280x800) and the small promo tile (440x280) from a local
stack with sample data. The store icon is `static/icons/icon-128.png`, which is the logomark
from `packages/video/src/logo/assets/logomark.png`, 96 pixels high with a transparent border.
Make the pictures again when the popup or the settings page changes visibly.
