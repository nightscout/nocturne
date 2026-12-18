<script lang="ts">
    // The skills the site publishes, read from the repository's skills/ folder at build time, so a
    // new skill is listed here with no edit to this page.
    import { resolve } from "$app/paths";
    import { SKILLS } from "#lib/skills/catalogue.js";
</script>

<table>
    <thead>
        <tr>
            <th>Skill</th>
            <th>What it is for</th>
            <th>Files</th>
        </tr>
    </thead>
    <tbody>
        {#each SKILLS as skill (skill.name)}
            <tr>
                <td class="md:whitespace-nowrap"><code>{skill.name}</code></td>
                <td>{skill.description}</td>
                <td class="whitespace-nowrap">
                    <a
                        href={resolve("/.well-known/agent-skills/[name]/SKILL.md", { name: skill.name })}
                        data-sveltekit-reload>SKILL.md</a
                    >
                    <br />
                    <a
                        href={resolve("/skills/[name].zip", { name: skill.name })}
                        download
                        data-sveltekit-reload>ZIP</a
                    >
                </td>
            </tr>
        {/each}
    </tbody>
</table>
