<script lang="ts">
  import More from "../More.svelte";
  import Only from "../Only.svelte";
  import ConnectServer from "./ConnectServer.svelte";
  import Callout from "@nocturne/cms/components/Callout.svelte";
  import CodeBlock from "../../CodeBlock.svelte";
  import Domain from "../Domain.svelte";
  import { CODE, SUMMARY } from "../classes.js";
  import { requireInstallGuide } from "../guide.svelte.js";
  import installScript from "#lib/release/install/install.sh?raw";
  import { REPAIR_COMMAND } from "./commands.js";

  const guide = requireInstallGuide();
  // @wc-ignore
  const runCommand = $derived(
    [
      "curl -fsSL https://github.com/nightscout/nocturne/releases/latest/download/install.sh -o install.sh",
      `sudo BASE_DOMAIN=${guide.commandHost} bash install.sh`,
    ].join("\n")
  );
</script>

{#if guide.host}
  <p class="text-muted-foreground mb-4">
    Connect to your server and run these two commands. They contain your domain. Nocturne will
    answer on <Domain fallback={guide.commandHost} />. Every site you create gets a subdomain under
    it.
  </p>
{:else}
  <p class="text-muted-foreground mb-4">
    Enter your domain in the docs menu. The commands below then contain it. Then connect to your
    server and run the two commands.
  </p>
{/if}
<Only on="page">
  <details class="mb-4">
    <summary class={SUMMARY}>How to connect to your server</summary>
    <div class="mt-3"><ConnectServer /></div>
  </details>
</Only>
<p class="text-muted-foreground mb-4">
  Paste the commands, and press <strong>Enter</strong>. If <code class={CODE}>sudo</code> asks for a
  password, type the password of your user on the server, and press <strong>Enter</strong>. The
  password does not show while you type it.
</p>
<CodeBlock code={runCommand} class="mb-4" />
{#if !guide.host || guide.duckDns}
  <p class="text-muted-foreground mb-4">
    {#if !guide.host}<strong class="text-foreground">A domain under duckdns.org:</strong>{/if}
    The installer asks early on for your DuckDNS token. Wait for that before you paste the token.
    <strong>Nothing appears on screen as you paste it</strong>. The token is hidden. The installer
    tells you how many characters it read, so you can see that the paste landed. If DuckDNS does not
    accept it, you can paste another.
  </p>
  <More title="What the server does with the token">
    <p class="text-muted-foreground mb-4">
      The server keeps the token in <code class={CODE}>/opt/nocturne/install.env</code>, which only
      root can read. Every five minutes, the server compares its public address with the last one it
      sent to DuckDNS. If the address changed, the server changes the record. The token controls
      every name on your DuckDNS account. If you do not want the server to keep it, press Enter at
      the token prompt and set the record yourself. To remove a token that the server keeps, delete
      the value after <code class={CODE}>DUCKDNS_TOKEN=</code> in that file. If you set
      <code class={CODE}>PUBLIC_IP</code>, the server does not keep the token. On a server that
      already runs Nocturne, download the installer again and run it to give it the token.
    </p>
  </More>
{/if}
<p class="text-muted-foreground mb-4">
  The installer waits ten minutes for the DNS records. If they are not ready then, the installer
  stops waiting, and the server continues to wait by itself. Nocturne starts when the records
  resolve.
</p>
<p class="text-muted-foreground mb-4">
  The installer ends by printing your <strong>instance key</strong>. It is the master credential for
  this installation, used for administrative API access and account recovery. Save it in a password
  manager.
</p>
<details class="mb-4">
  <summary class={SUMMARY}>What the script does</summary>
  <ul class="list-disc list-inside space-y-1 text-sm text-muted-foreground mt-2 mb-2">
    <li>Finds the public IP address of the server</li>
    <li>
      Points your DuckDNS name at that address when you give it the token, and keeps the record
      current. For any other domain, it prints the two records to create by hand
    </li>
    <li>Opens ports 80 and 443 in a ufw firewall on the server</li>
    <li>Installs Docker on a server that does not have it</li>
    <li>Downloads the Nocturne release bundle to <code class={CODE}>/opt/nocturne</code></li>
    <li>
      Makes the keys and the database passwords, and writes them to
      <code class={CODE}>/opt/nocturne/.env</code>. It does not change a value that exists
    </li>
    <li>Starts Nocturne when DNS resolves</li>
    <li>
      Stops, and changes nothing, if Docker already holds Nocturne data from an installation that it
      did not make
    </li>
    <li>
      Keeps itself on the server as <code class={CODE}>nocturne-up</code>, with a systemd unit that
      starts Nocturne after a restart
    </li>
  </ul>
  <CodeBlock code={installScript} class="mt-2" maxHeight="400px" />
</details>
<More title="If anything goes wrong">
  <Callout type="info" title="If anything goes wrong, run it again">
    <p>
      Running the installer a second time is the fix for almost any failure. Each step checks before
      it acts, and it does not change keys or passwords that exist. It remembers your domain. The
      installer is also on the server as a command:
    </p>
    <CodeBlock code={REPAIR_COMMAND} class="mt-2" />
  </Callout>
</More>
