# Publishing to the Pebble store

`LISTING.md` has the text, and `images/` has the pictures. The store has no review: a published
release is live at once.

## Before the first release

1. Sign in at https://developer.repebble.com/dashboard and accept the developer agreements. The
   account that makes the listing owns it.
2. Make sure that https://getnocturne.dev/docs/pebble and
   https://getnocturne.dev/docs/pebble-privacy are live. The listing links to them, and the
   distribution agreement asks for a privacy policy.
3. Make sure that the companion app address in `package.json` (`companionApp.android.url`) opens
   for a person who is not signed in to GitHub.

## Release a version

1. Set `version` in `package.json`. The store refuses a version that was used before.
2. Build from a clean checkout of `main`, in `src/Pebble`:

   ```bash
   npm test
   docker build -t nocturne-pebble-sdk .
   docker run --rm -v "$PWD:/app" nocturne-pebble-sdk pebble build   # build/app.pbw
   ```

3. Install `build/app.pbw` on a watch, and check the sign-in and a reading.
4. For the first release, select **New** in the dashboard, upload `build/app.pbw`, and fill in the
   listing from `LISTING.md`. For a later one, add a **New Release** to the listing.

The UUID in `package.json` ties a release to the listing, so never change it.

## Screenshots

The readings in them are made up. After a change to the face, build it and take them again, one
platform at a time:

```bash
for p in emery gabbro flint basalt chalk diorite aplite; do
  docker run --rm -v "$PWD:/app" nocturne-pebble-sdk xvfb-run -a python3 store/screenshots.py $p
done
cp store/images/emery_*.png ../Web/packages/portal/src/lib/assets/pebble/   # the docs page
```
