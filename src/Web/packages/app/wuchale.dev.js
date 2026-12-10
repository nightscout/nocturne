// @ts-check
import { basename, dirname, join, relative, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

/** Read by wuchaleConfig in wuchale.shared.js. */
export const DEV_LOCALES_DIR_ENV = 'NOCTURNE_WUCHALE_LOCALES_DIR'

// The directory wuchale resolves localesDir against: the config is always loaded from here.
const wuchaleRoot = dirname(fileURLToPath(import.meta.url))
const sharedLocalesDir = resolve(wuchaleRoot, '../../locales')

/**
 * The config path for `wuchale({ configPath })`, absolute on purpose: wuchale resolves a relative
 * one, and the root it derives from it, against `process.cwd()` at each use. svelte-check changes
 * the cwd while it loads another package's config, so a relative path made one process create
 * the catalogue directory in one package's tree and write into another's.
 */
export const WUCHALE_CONFIG_PATH = join(wuchaleRoot, 'wuchale.config.js')

const slashes = (/** @type {string} */ p) => p.replaceAll('\\', '/')

/**
 * The workspace package at `src/Web/locales`: the app imports the loaders
 * through it.
 */
const TRANSLATIONS_PACKAGE = '@nocturne/translations/'

/**
 * Gives a dev server a compiled catalogue that no other process writes.
 *
 * wuchale numbers messages in memory, per process, and writes the compiled catalogue to
 * `<localesDir>/.wuchale/`. A dev server keeps its numbering for its whole life and ignores
 * changes to that file, so any other process that loads the plugin (svelte-check, the
 * `wuchale` CLI behind lint:copy and translations:sync, the render tests, a build) rewrote
 * the file under it with its own numbering, and every page then showed other messages'
 * strings until the server restarted.
 *
 * Under `vite dev` this moves wuchale's localesDir to `locales/.dev/<pkg>` and
 * resolves the app's imports of the loaders and `data.js` in `locales/`, by a
 * relative path or through `@nocturne/translations`, to their copies there. The
 * string test only spares the resolver most imports; the directory an import
 * resolves to decides. The `.po` files stay shared: their path is set apart
 * from localesDir, and the dev server reloads them when they change without
 * renumbering.
 *
 * Must come before `wuchale()`, which reads the config when Vite resolves it.
 *
 * @param {string} pkg the package running the dev server; each one gets its own directory
 * @returns {import('vite').Plugin}
 */
export function privateDevCatalogue(pkg) {
    const privateDir = join(sharedLocalesDir, '.dev', pkg)
    let active = false

    return {
        name: 'nocturne:private-dev-catalogue',
        enforce: 'pre',
        config(_, { command, isPreview }) {
            active = command === 'serve' && !isPreview
            if (active) {
                process.env[DEV_LOCALES_DIR_ENV] = slashes(relative(wuchaleRoot, privateDir))
            }
        },
        async resolveId(source, importer, options) {
            if (
                !active ||
                !importer ||
                !(source.includes('locales/') || source.startsWith(TRANSLATIONS_PACKAGE))
            ) {
                return null
            }
            const resolved = await this.resolve(source, importer, { ...options, skipSelf: true })
            if (!resolved || slashes(dirname(resolved.id)) !== slashes(sharedLocalesDir)) {
                return null
            }
            return slashes(join(privateDir, basename(resolved.id)))
        },
    }
}
