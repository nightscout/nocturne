<script lang="ts">
    import { knownClientTable, reasonParts } from './known-client-rows';

    let { softwareId }: { softwareId: string } = $props();

    const table = $derived(knownClientTable(softwareId));
</script>

<table>
    <thead>
        <tr>
            <th>Permission</th>
            <th>Level</th>
            <th>What {table.name} does with it</th>
        </tr>
    </thead>
    <tbody>
        {#each table.rows as row (row.permission)}
            <tr>
                <td>{row.permission}</td>
                <td>{row.level}</td>
                <td>
                    {#each reasonParts(row.reason) as part, i (i)}{#if part.code}<code>{part.text}</code>{:else}{part.text}{/if}{/each}
                </td>
            </tr>
        {/each}
    </tbody>
</table>
