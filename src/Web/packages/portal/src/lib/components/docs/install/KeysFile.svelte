<script lang="ts">
  import EnvFileGenerator from "../EnvFileGenerator.svelte";
  import { createInstallGuide } from "./guide.svelte.js";
  import envExample from "#lib/release/docker-compose/default.env.example?raw";

  interface Props {
    /** Names the guide's stored choices. */
    id: string;
  }

  let { id }: Props = $props();

  // A markdown page cannot make the guide that the generator reads.
  // svelte-ignore state_referenced_locally
  createInstallGuide({ id, envTemplate: envExample });
</script>

<EnvFileGenerator />
