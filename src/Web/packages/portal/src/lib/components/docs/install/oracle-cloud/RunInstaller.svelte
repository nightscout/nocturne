<script lang="ts">
  import Afterwards from "./Afterwards.svelte";
  import More from "../More.svelte";
  import Callout from "@nocturne/cms/components/Callout.svelte";
  import CodeBlock from "../../CodeBlock.svelte";
  import Domain from "../Domain.svelte";
  import StepRef from "../StepRef.svelte";
  import { requireInstallGuide } from "../guide.svelte.js";
  import installScript from "#lib/release/oracle-cloud/oracle-cloud-install.sh?raw";

  const guide = requireInstallGuide();
  const folding = $derived(guide.choice("idle", "payg") === "folding");
  // @wc-ignore
  const INSTALLER =
    "bash <(curl -fsSL https://github.com/nightscout/nocturne/releases/latest/download/oracle-cloud-install.sh)";
  const runCommand = $derived(
    `${folding ? "FOLDING=1 " : ""}BASE_DOMAIN=${guide.commandHost} ${INSTALLER}`
  );
</script>

{#if guide.host}
  <p class="text-muted-foreground mb-4">
    Paste this into Cloud Shell. The command contains your domain and your selection above. Nocturne
    will answer on <Domain fallback={guide.commandHost} />. Every site you create gets a subdomain
    under it, so pick something you are happy to keep.
  </p>
{:else}
  <p class="text-muted-foreground mb-4">
    Enter your domain in the docs menu, such as
    <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">yourname.duckdns.org</code>. The command
    below then contains it. Nocturne will answer on that name. Every site you create gets a
    subdomain under it, so pick something you are happy to keep. Then paste the command into Cloud
    Shell.
  </p>
{/if}
<CodeBlock code={runCommand} class="mb-4" />
<p class="text-muted-foreground mb-4">After you paste it, press <strong>Enter</strong>.</p>
<More title="If Cloud Shell disconnects">
  <Callout type="tip" title="Keep the run alive if Cloud Shell disconnects">
    <p>
      Cloud Shell closes idle sessions, which stops the installer part-way. Run
      <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">tmux new -s nocturne</code>
      first and the run survives a dropped connection. Detach with Ctrl-B then D, and come back to
      it with
      <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">tmux attach -t nocturne</code>.
    </p>
  </Callout>
</More>
{#if !guide.host || guide.duckDns}
  <p class="text-muted-foreground mb-4">
    {#if !guide.host}<strong class="text-foreground">A domain under duckdns.org:</strong>{/if}
    The installer asks early on for your DuckDNS token. Wait for that before you paste the token.
    <strong>Nothing appears on screen as you paste it</strong>. The token is hidden. The installer
    tells you how many characters it read, so you can see that the paste landed. If DuckDNS does not
    accept it, you can paste another. If you press Enter with nothing pasted, the installer tells
    you the address to set yourself
    {#if guide.inSetupGuide}
      at duckdns.org: put it into the <strong>current ip</strong> box next to your name, and select
      <strong>update ip</strong>.
    {:else}
      in <StepRef to="step-3" number={3} /> instead.
    {/if}
  </p>
{/if}
{#if !guide.duckDns}
  <p class="text-muted-foreground mb-4">
    {#if !guide.host}<strong class="text-foreground">Any other domain:</strong>{/if}
    The installer prints the two records to create by hand in
    <StepRef to="step-3" number={3} />.
  </p>
{/if}
<p class="text-muted-foreground mb-4">
  The installer keeps working while the server boots, and waits for DNS before it requests
  certificates.
</p>
<details class="mb-4">
  <summary class="text-sm font-medium text-muted-foreground cursor-pointer hover:text-foreground">
    What the script does
  </summary>
  <ul class="list-disc list-inside space-y-1 text-sm text-muted-foreground mt-2 mb-2">
    <li>
      Creates a spending alert that emails you if the account is ever charged. Also creates a quota
      policy that stops the account creating anything outside the Always Free compute shapes
    </li>
    <li>Creates a virtual network with ports 80 and 443 open, in your home region</li>
    <li>Reserves a public IP address so it never changes</li>
    {#if !guide.host || guide.duckDns}
      <li>Points your DuckDNS name at that address when you give it the token</li>
    {/if}
    {#if !guide.duckDns}
      <li>Prints the two DNS records to create by hand</li>
    {/if}
    <li>Generates an SSH key in your Cloud Shell home if you do not have one</li>
    <li>
      Starts an Ampere A1 server with 1 core and 6 GB of memory, half the Always Free allowance,
      retrying when Oracle has no free capacity
    </li>
    {#if folding}
      <li>Installs Folding@home on a nightly schedule</li>
    {/if}
    <li>
      On the server, it runs the install script. That script opens the firewall and installs Docker.
      It downloads the Nocturne release bundle and generates the database passwords. It starts
      everything once DNS resolves. It checks each of these again on every run
    </li>
  </ul>
  <CodeBlock code={installScript} class="mt-2" maxHeight="400px" />
</details>
<More title="If the installer stops">
  <Callout type="warning" title="If Oracle has no free capacity">
    <p class="mb-2">
      Ampere A1 servers are popular and regions often run out. The installer tries every
      availability domain in your region and keeps retrying for 30 minutes. It already requests the
      smallest size the installer offers, 1 core and 6 GB, so there is nothing smaller to fall back
      to. If it gives up, run the command again later. It remembers your domain, so the command no
      longer needs it. Everything already created is reused. Upgrading to Pay As You Go also tends
      to end these errors, since paying accounts are served first when servers are scarce.
    </p>
    <p class="mb-2">To have it keep trying for longer instead of re-running by hand:</p>
    <CodeBlock code={"CAPACITY_RETRY_MINUTES=180 " + runCommand} />
  </Callout>
  <Callout type="info" title="If anything goes wrong, run it again">
    <p>
      Running the installer a second time is the fix for almost any failure. It looks every resource
      up before creating it. It also checks the server itself on every run. A run that was
      interrupted or stopped part-way carries on from where it got to, rather than starting over. It
      remembers your domain, so the command on its own is enough.
    </p>
  </Callout>
</More>
{#if guide.inSetupGuide && guide.duckDns}
  <More title="Afterwards"><Afterwards /></More>
{/if}
