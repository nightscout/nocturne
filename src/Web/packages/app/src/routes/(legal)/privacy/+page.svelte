<script lang="ts">
  import { resolve } from "$app/paths";
  import type { PageProps } from "./$types";

  let { data }: PageProps = $props();
</script>

<svelte:head>
  <title>Privacy policy - Nocturne</title>
</svelte:head>

<h1>Privacy policy</h1>

<p class="lead">
  Your privacy matters. This policy explains how Nocturne handles your data and protects your
  privacy.
</p>

<h2>1. Introduction</h2>

<p>
  Nocturne is a self-hosted, open-source diabetes data management platform. This means
  <strong>you control where your data lives</strong>. Unlike cloud-based services, Nocturne runs on
  your own server or hosting provider, and your data stays in your own database.
</p>

<p>
  This privacy policy explains what data Nocturne collects (very little), how it is stored, and your
  rights.
</p>

<h2>2. Data we do not collect</h2>

<p>
  Because Nocturne is self-hosted, we (the Nocturne project developers) do not have access to your
  health data. Specifically:
</p>

<ul>
  <li>
    <strong>No health data:</strong> Your glucose readings, treatments, meals, and other health data
    never leave your server unless you choose to share them.
  </li>
  <li>
    <strong>No personal data by itself:</strong> The usage report that this server sends us has no
    names, no email addresses, and no text that people write.
  </li>
  <li>
    <strong>No selling data:</strong> We do not sell your data because we do not have access to it.
  </li>
  <li>
    <strong>No cloud storage:</strong> Nocturne does not store your health data in our cloud or on
    our servers. All of it stays on your infrastructure.
  </li>
</ul>

<p>
  This server sends us a small usage report by itself. <a href="#usage-report">Section 5</a> lists
  what is in it. Other data goes to us or to a Nocturne service only when a person uses a function
  that sends it. Examples are an issue report, a translation, and Nocturne Relay.
</p>

<h2>3. Data Storage</h2>

<p>
  All your Nocturne data is stored in your own database on your own server or hosting provider. This
  includes:
</p>

<ul>
  <li>Glucose readings (CGM data)</li>
  <li>Treatments (insulin, medications)</li>
  <li>Meals and nutrition data</li>
  <li>Activity and exercise logs</li>
  <li>User account information</li>
  <li>Settings and preferences</li>
</ul>

<p>
  <strong>Where your data lives:</strong>
</p>

<ul>
  <li>
    <strong>Your database:</strong> All persistent data is stored in a PostgreSQL database that you
    control.
  </li>
  <li>
    <strong>Your hosting provider:</strong> Your hosting provider's privacy policy and security
    practices apply to your data. Choose a provider you trust.
  </li>
  <li>
    <strong>Browser local storage:</strong> Nocturne can store some temporary data (like UI
    preferences) in your browser's local storage. This never leaves your device.
  </li>
</ul>

<h2>4. Third-party services and connectors</h2>

<p>
  Nocturne can connect to third-party diabetes data services to import your glucose and treatment
  data. When you use these integrations:
</p>

<ul>
  <li>
    <strong>Third-party privacy policies apply:</strong> Services like Dexcom, FreeStyle Libre,
    Glooko, and Tidepool have their own privacy policies. Review them before connecting.
  </li>
  <li>
    <strong>We do not control third parties:</strong> We cannot control what data these services
    collect about you or how they use it.
  </li>
  <li>
    <strong>Credentials storage:</strong> Your API keys and sign-in credentials for third-party
    services are stored <strong>encrypted</strong> in your database. Only your Nocturne instance can
    decrypt them.
  </li>
  <li>
    <strong>Data transfer:</strong> When you connect to a third-party service, data flows between
    that service and your Nocturne instance. We (the Nocturne developers) do not see or have access
    to this data.
  </li>
</ul>

<p>
  <strong>Third-party services you can connect:</strong>
</p>

<ul>
  <li>Dexcom (CGM data)</li>
  <li>FreeStyle Libre (CGM data)</li>
  <li>Glooko (multi-source data aggregation)</li>
  <li>Tidepool (open diabetes data platform)</li>
  <li>Nightscout (diabetes data platform)</li>
  <li>Others via community plugins</li>
</ul>

<h2 id="usage-report">5. Usage report</h2>

<p>
  Once a day, this server sends a small report to the Nocturne project. The report is about the
  server, not about a person or a site. The first report goes out within an hour after the server
  first starts, or first starts with the update that adds the report.
</p>

<p>The report always has:</p>

<ul>
  <li>The version of the report format</li>
  <li>A random ID that the server makes once and keeps</li>
  <li>The version of Nocturne that runs on the server</li>
  <li>The number of active sites on the server</li>
</ul>

<p>
  Servers with more than 20 active sites also send their domain, so that the project can contact the
  people who run large servers. The domain of one site is never in the report.
</p>

<p>When usage tracking is on, the report also has:</p>

<ul>
  <li>How the server was installed, for example with Docker or with Home Assistant</li>
  <li>How many active sites use each connector</li>
  <li>How many active sites use each known uploader app</li>
  <li>
    How many times each page of the app was opened each day, for all sites together. The report does
    not say who opened a page or on which site.
  </li>
</ul>

<p>
  The report never has glucose readings, doses, other health data, names, email addresses, or text
  that people write.
</p>

{#if data.usageTrackingOn !== null}
  <p data-testid="usage-tracking-status">
    <strong>Current status:</strong>
    {#if data.usageTrackingOn}
      Usage tracking is on for this server.
    {:else}
      Usage tracking is off for this server.
    {/if}
  </p>
{/if}

<p>
  An administrator of the server can opt out of usage tracking on the Administration page. The items
  that the report always has are sent after that too. Demo servers and development servers send no
  report.
</p>

<p>Nocturne does not send us crash reports or error logs by itself.</p>

<h2>6. Your rights and data control</h2>

<p>Because you self-host Nocturne, you have complete control over your data:</p>

<ul>
  <li><strong>You own your data:</strong> All data belongs to you. We make no claims to it.</li>
  <li>
    <strong>Export anytime:</strong> You can export your data at any time. It is a PostgreSQL
    database, and you have full access.
  </li>
  <li>
    <strong>Delete anytime:</strong> You can delete any or all of your data whenever you want.
  </li>
  <li>
    <strong>Control access:</strong> You decide who can access your Nocturne instance and what they
    can see.
  </li>
  <li>
    <strong>Move your data:</strong> You can migrate your database to a different server or hosting
    provider at any time.
  </li>
  <li>
    <strong>Backup your data:</strong> You are responsible for backing up your database. We
    recommend regular backups.
  </li>
</ul>

<h2>7. Security</h2>

<p>Nocturne is designed with security best practices:</p>

<ul>
  <li>
    <strong>Encryption:</strong> API keys and sensitive credentials are stored encrypted in the
    database.
  </li>
  <li>
    <strong>HTTPS recommended:</strong> We strongly recommend running Nocturne behind HTTPS to
    encrypt data in transit.
  </li>
  <li>
    <strong>Authentication:</strong> User accounts are protected with password hashing (bcrypt).
  </li>
  <li><strong>Open source:</strong> The code is open for security review by the community.</li>
</ul>

<p><strong>Your responsibility:</strong> As a self-hosted application, you are responsible for:</p>

<ul>
  <li>Keeping your server and dependencies updated</li>
  <li>Using strong passwords</li>
  <li>Securing your hosting environment</li>
  <li>Configuring HTTPS/SSL certificates</li>
  <li>Regular backups</li>
</ul>

<h2>8. Children's Privacy</h2>

<p>
  Nocturne is often used to manage diabetes data for children. Because the software is self-hosted:
</p>

<ul>
  <li>Parents/guardians control all data for their children</li>
  <li>Nocturne does not send health data to us (the developers) by itself</li>
  <li>All data stays within the family's or caregiver's control</li>
</ul>

<p>
  If you are hosting Nocturne for your child, you have full control and responsibility for their
  data privacy and security.
</p>

<h2>9. Changes to this privacy policy</h2>

<p>We can update this privacy policy from time to time. When we do:</p>

<ul>
  <li>The updated policy will be posted at this URL</li>
  <li>The "Last updated" date will change</li>
  <li>Major changes will be announced in the GitHub repository</li>
</ul>

<p>
  Because Nocturne is self-hosted, privacy policy changes do not affect data you already collected.
  That data stays under your control.
</p>

<h2>10. Contact</h2>

<p>For questions about this privacy policy or Nocturne's privacy practices:</p>

<ul>
  <li>
    GitHub:
    <a href="https://github.com/nightscout/nocturne" target="_blank" rel="noopener noreferrer">
      github.com/nightscout/nocturne
    </a>
  </li>
  <li>Open an issue or discussion on GitHub</li>
</ul>

<p>
  For questions about your specific Nocturne instance's privacy and data handling, contact your
  instance administrator (this can be you if you are self-hosting).
</p>

<h2>Summary</h2>

<p>
  The key point: <strong>Nocturne is self-hosted, which means you control your data</strong>. We
  (the developers) do not collect your health data, do not have access to it, and cannot sell it or
  share it. The usage report in section 5 is the only data that a server sends us by itself.
</p>

<p>
  See also:
  <a href={resolve("terms")}>Terms of service</a>
</p>

<hr />

<p class="text-sm text-muted-foreground">
  This privacy policy is effective as of December 26, 2026.
</p>
