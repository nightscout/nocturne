<!-- Stands in for a choice of roles that are not read yet: they load, or the read failed. -->
<script lang="ts" module>
  /** What this needs of the query that reads the roles. */
  export interface RolesQuery {
    error?: unknown;
    refresh(): Promise<void>;
  }
</script>

<script lang="ts">
  import { ReadFailed, ReadPending } from "#lib/components/shared/index.js";

  let { query }: { query?: RolesQuery | null } = $props();
</script>

{#if query?.error}
  <ReadFailed compact message="Could not load the roles." {query} />
{:else}
  <ReadPending />
{/if}
