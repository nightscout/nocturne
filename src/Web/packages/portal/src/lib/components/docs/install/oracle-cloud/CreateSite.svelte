<script lang="ts">
  import ClaimNow from "../ClaimNow.svelte";
  import SiteLink from "../SiteLink.svelte";
</script>

<p class="text-muted-foreground mb-4">
  Once the script reports that Nocturne is answering, open <SiteLink /> in a browser. You are taken
  to the setup page to name your first site and create the owner account, with a passkey or a
  sign-in provider. A passkey is your phone's or computer's built-in unlock. If you choose one,
  register a second device as soon as you can, because there is no password to fall back on.
</p>
<ClaimNow />
