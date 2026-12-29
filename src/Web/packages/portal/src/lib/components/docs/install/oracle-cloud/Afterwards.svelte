<script lang="ts">
  import { resolve } from "$app/paths";
  import { requireInstallGuide } from "../guide.svelte.js";

  const guide = requireInstallGuide();
</script>

<p class="text-muted-foreground mb-2">Read these notes after the installation:</p>
<ul class="list-disc list-inside space-y-2 text-muted-foreground mb-8">
  <li>
    The script ends by printing your <strong>instance key</strong>. It is the master credential for
    this installation, used for administrative API access and account recovery. Save it in a
    password manager. Running the script a second time prints it once more.
  </li>
  <li>
    Download the SSH key the script created. It lives only in your Cloud Shell home, which Oracle
    deletes after six months without a Cloud Shell session. Use the Cloud Shell menu,
    <strong>Download</strong>, and enter
    <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">.ssh/nocturne_oci</code>. Nocturne keeps
    running without it, but it is your only way onto the server.
  </li>
  <li>Nocturne starts again by itself when the server reboots.</li>
  <li>
    To get a shell on the server, run the SSH command the script printed. Everything lives in
    <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">/opt/nocturne</code>.
  </li>
  <li>
    To update Caddy and Postgres, run
    <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">
      cd /opt/nocturne &amp;&amp; sudo docker compose pull &amp;&amp; sudo docker compose up -d
    </code>
    on the server.
  </li>
  <li>
    Nothing backs up your data automatically. In the Oracle console, under Block Storage, you can
    take a backup of the server's boot volume at any time. The free tier includes five volume
    backups. Take them by hand and delete old ones. Do not attach a scheduled policy, because it
    would keep more than five and be charged.
  </li>
  <li>
    The script writes
    <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">DATA_PROTECTION_KEY</code> to
    <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">/opt/nocturne/.env</code>. Nocturne uses
    it to encrypt the keys that protect authenticator app secrets, sign-in provider (OIDC) client
    secrets and the server signing key. Keep a copy of that file in a different location from your
    database backups. If you lose the value, Nocturne does not start until you set the original
    value again.
    {#if !guide.inSetupGuide}
      As a last resort only, you can delete the encrypted keys. That loses every authenticator app
      setup, the stored client secrets of sign-in providers, the identity of this server to other
      servers, and guest-link sessions. Nobody can sign in with a provider that has a stored client
      secret until the secret is entered again. The steps are in
      <a
        href="{resolve('/docs/installation/docker-compose')}#lose-data-protection-key"
        class="text-primary hover:underline"
      >
        "If you lose DATA_PROTECTION_KEY"
      </a>
      in the Docker Compose guide. Run them on the server in
      <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">/opt/nocturne</code>, and put
      <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">sudo</code> in front of each
      <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">docker</code> command.
    {/if}
    A boot volume backup holds the database and the file together, so keep each boot volume backup
    as safe as the server.
  </li>
  {#if !guide.inSetupGuide}
    <li>
      If you installed before
      <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">DATA_PROTECTION_KEY</code> was added,
      run
      <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">
        sudo /usr/local/sbin/nocturne-up
      </code>
      on the server one time. It adds the key, and Nocturne then encrypts the stored keys. Data that
      these keys protect stays readable.
    </li>
    <li>
      To remove everything, terminate the instance in the Oracle console, then delete the reserved
      public IP and the <strong>nocturne</strong> virtual cloud network.
    </li>
  {/if}
</ul>
