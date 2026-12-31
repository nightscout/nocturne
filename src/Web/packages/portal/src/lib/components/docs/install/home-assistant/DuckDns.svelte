<script lang="ts">
  import { CODE } from "../classes.js";
</script>

<p class="text-muted-foreground mb-4">
  <a href="https://www.duckdns.org" class="text-primary hover:underline">DuckDNS</a> is a free
  service that gives out names under <strong>duckdns.org</strong>. Nocturne uses a name below yours.
</p>
<ol class="list-decimal list-inside space-y-2 text-muted-foreground mb-8">
  <li>Sign in at duckdns.org with one of the accounts it offers, such as GitHub or Google.</li>
  <li>
    Under <strong>domains</strong>, type a name and select <strong>add domain</strong>. Copy the
    <strong>token</strong> shown at the top of the page, and keep it to yourself.
  </li>
  <li>
    In Home Assistant, install the DuckDNS app. Give it your name and your token. It keeps the name
    pointed at your public address.
  </li>
  <li>
    At the top of this page, enter the name for Nocturne:
    <code class={CODE}>nocturne.yourname.duckdns.org</code>, with your own name in place of
    <code class={CODE}>yourname</code>.
  </li>
</ol>
