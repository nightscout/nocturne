<script lang="ts">
  import { DisclosureSummary } from "./index";
</script>

<details>
  <DisclosureSummary>Outer</DisclosureSummary>
  <details>
    <DisclosureSummary>Inner</DisclosureSummary>
    <p>Content</p>
  </details>
</details>
