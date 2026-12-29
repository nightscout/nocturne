<script lang="ts">
  import Callout from "@nocturne/cms/components/Callout.svelte";
  import More from "../More.svelte";
  import RouteChoice from "../RouteChoice.svelte";
  import StepRef from "../StepRef.svelte";
  import { requireInstallGuide } from "../guide.svelte.js";

  const guide = requireInstallGuide();
  const IDLE_ROUTES = [
    {
      value: "payg",
      title: "Upgrade to Pay As You Go",
      description:
        "One change in the Oracle console. The card on file can be charged for resources outside the free allowance.",
      recommended: true,
    },
    {
      value: "folding",
      title: "Donate spare time to Folding@home",
      description:
        "The account stays Always Free and cannot be billed. A research client runs on the server for two hours each night.",
    },
  ];
  const folding = $derived(guide.choice("idle", "payg") === "folding");
</script>

{#snippet why()}
  <p class="text-muted-foreground mb-4">
    Oracle switches off servers on Always Free accounts that it judges idle for seven days in a row.
    Its measure is whether the processor, network and memory each stayed below 20 percent of
    capacity for nearly all of that week. A Nocturne server for one person does very little work by
    that yardstick. Left alone, it is likely to be stopped after its first quiet week. There are two
    ways to prevent that.
    {#if !guide.inSetupGuide}
      Select one. This page then shows only that option, and the command in
      <StepRef to="step-2" number={2} /> matches it.
    {/if}
  </p>
  <Callout type="tip" title="Which option to choose">
    Pay As You Go suits most people. It is a single change in the Oracle console and adds nothing to
    the server. Paying accounts are served first when Ampere capacity is scarce. The trade-off is
    that the card already on file <em>can</em> be charged if anything outside the free allowance is
    ever created. Choose Folding@home instead if you want an Always Free account that cannot be
    billed at all. This puts a second piece of software with network access on the server that holds
    your health data.
  </Callout>
{/snippet}

{#if !guide.inSetupGuide}{@render why()}{/if}
<RouteChoice id="idle" label="How to keep the server" options={IDLE_ROUTES} fallback="payg" />
{#if !folding}
  <p class="text-muted-foreground mb-4">
    In the Oracle console, open <strong>Billing &amp; Cost Management</strong>, then
    <strong>Upgrade and Manage Payment</strong>, and choose Pay As You Go. Your card is already on
    file from sign-up. Always Free resources stay free after the upgrade, and Oracle's own terms
    exempt Pay As You Go accounts from idle reclamation. Everything this installer creates is within
    the free allowance, so the upgrade does not by itself cost anything.
  </p>
  <details class="mb-8">
    <summary class="text-sm font-medium text-muted-foreground cursor-pointer hover:text-foreground">
      How the installer keeps the account free
    </summary>
    <p class="text-sm text-muted-foreground mt-2 mb-2">
      The change is that the card can now be charged if something outside the free tier is ever
      created. The installer closes that off from both ends. It refuses a server size above the free
      allowance. It also writes an Oracle quota policy. The policy stops the account creating
      anything outside the Always Free compute shapes, whether or not you upgraded. That policy is a
      real limit rather than a warning: Oracle refuses the request instead of billing you for it.
      The installer also sets a spending alert that emails you the moment the account is billed one
      unit of your currency.
    </p>
  </details>
{:else}
  <p class="text-muted-foreground mb-4">
    <a href="https://foldingathome.org" class="text-primary hover:underline">Folding@home</a>
    is a research project that simulates how proteins fold. It helps to understand diseases such as
    Alzheimer's, cancer and, yes, diabetes. With this option the installer adds its client to the
    server and runs it from 02:00 to 04:00 UTC each night. Two hours a day of real computation is
    well above Oracle's idle threshold. The server is then never a candidate for reclamation, and
    the time goes to something useful.
  </p>
  <p class="text-muted-foreground mb-4">
    The client runs at the lowest priority the system has, so Nocturne and its alarms always come
    first. The command in
    <StepRef to="step-2" number={2} /> now starts with
    <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">FOLDING=1</code>.
  </p>
  <p class="text-muted-foreground mb-8">
    Work is contributed anonymously by default. To count it towards a team, add
    <code class="text-xs bg-muted/50 px-1.5 py-0.5 rounded">FOLDING_TEAM=&lt;number&gt;</code>
    as well. Always Free accounts cannot be charged, but the installer still creates the spending
    alert in case the account is upgraded later.
  </p>
{/if}
{#if guide.inSetupGuide}
  <More title="Why this is necessary, and which one to select">{@render why()}</More>
{/if}
