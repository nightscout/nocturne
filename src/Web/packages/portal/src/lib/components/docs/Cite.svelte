<script lang="ts">
    import { REFERENCES, type Reference, type ReferenceId } from "#lib/data/references.js";
    import { citationOf } from "#lib/data/citation.js";

    interface Props {
        id: ReferenceId;
    }

    let { id }: Props = $props();

    // A page is not type-checked, so an id it misspells throws here and fails the prerendered build.
    const reference = $derived.by(() => {
        const found: Reference | undefined = REFERENCES[id];
        if (!found) {
            throw new Error(`Reference "${id}" is not in references.ts. Add it, or correct the id.`);
        }
        return found;
    });
    const citation = $derived(citationOf(reference));
</script>

<!-- eslint-disable-next-line svelte/no-navigation-without-resolve -- an external DOI link -->
{citation.names} (<a href={citation.href} title={reference.title}>{citation.year}</a>)
