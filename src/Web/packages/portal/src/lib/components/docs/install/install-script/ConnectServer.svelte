<script lang="ts">
  import CodeBlock from "../../CodeBlock.svelte";
  import { COMPUTERS } from "../../computer/computer-of.js";
  import { computerName } from "../../computer/computer.svelte.js";
  import OpenTerminal from "../../computer/OpenTerminal.svelte";
  import { CODE } from "../classes.js";
</script>

<p class="text-muted-foreground mb-4">
  A computer is easier for this than a phone. For a server at home, you can also use its own
  keyboard and screen.
</p>
<p class="mb-2 font-medium">In the browser, with the console of your hosting company</p>
<p class="text-muted-foreground mb-6">
  Many hosting companies have a console on the page of the server. Look for a button with a name
  such as <strong>Console</strong> or <strong>Terminal</strong>. If it wants a user name and a
  password, use those of the server. If you cannot paste into the console, use
  <code class={CODE}>ssh</code>.
</p>
<p class="mb-2 font-medium">From your computer, with <code class={CODE}>ssh</code></p>
<ol class="list-decimal list-outside pl-5 space-y-3 text-muted-foreground mb-8">
  <li>
    Find the address of the server, the user name, and the password or the key. The page of your
    hosting company shows them.
  </li>
  <li>
    Open a terminal on your computer:
    <ul class="list-disc list-outside pl-5 mt-2 space-y-1">
      {#each COMPUTERS as system (system)}
        <li>{computerName(system)}: <OpenTerminal on={system} /></li>
      {/each}
    </ul>
  </li>
  <li>
    Enter this command, with your own user name in place of <code class={CODE}>root</code> and the
    address of your server at the end. Then press <strong>Enter</strong>.
    <CodeBlock code="ssh root@<the IP address of your server>" class="mt-3" />
  </li>
  <li>
    The first time, it wants to know if you trust the server. Enter <code class={CODE}>yes</code>.
    Wait until it asks for the password. Then type the password, and press <strong>Enter</strong>.
    Nothing appears on the screen as you type it.
  </li>
</ol>
