<script lang="ts">
  import CodeBlock from "../../CodeBlock.svelte";
  import { CODE } from "../classes.js";
</script>

<p class="text-muted-foreground mb-4">
  A computer is easier for this than a phone. For a server at home, you can also use its own
  keyboard and screen.
</p>
<ol class="list-decimal list-inside space-y-3 text-muted-foreground mb-8">
  <li>
    Find the address of the server, the user name, and the password or the key. Your server provider
    shows them.
  </li>
  <li>Open a terminal on your computer. On Windows, open PowerShell.</li>
  <li>
    Enter this command, with your own user name in place of <code class={CODE}>root</code> and the
    address of your server at the end:
    <CodeBlock code="ssh root@<the IP address of your server>" class="mt-3" />
  </li>
  <li>
    The first time, it wants to know if you trust the server. Enter <code class={CODE}>yes</code>.
    Then enter the password. Nothing appears on the screen as you type it.
  </li>
</ol>
