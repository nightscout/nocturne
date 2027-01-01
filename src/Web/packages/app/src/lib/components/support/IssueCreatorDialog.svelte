<script lang="ts">
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Textarea } from "#lib/components/ui/textarea/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { Switch } from "#lib/components/ui/switch/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import { DisclosureSummary } from "#lib/components/ui/disclosure/index.js";
  import Bug from "@lucide/svelte/icons/bug";
  import Lightbulb from "@lucide/svelte/icons/lightbulb";
  import Database from "@lucide/svelte/icons/database";
  import CreditCard from "@lucide/svelte/icons/credit-card";
  import Upload from "@lucide/svelte/icons/upload";
  import X from "@lucide/svelte/icons/x";
  import ExternalLink from "@lucide/svelte/icons/external-link";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import CheckCircle from "@lucide/svelte/icons/circle-check-big";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import Eye from "@lucide/svelte/icons/eye";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import Copy from "@lucide/svelte/icons/copy";
  import Mail from "@lucide/svelte/icons/mail";
  import {
    submitIssue,
    getFallbackUrl,
    getSupportConfig,
    getSupportDiagnostics,
    getSupportReporter,
  } from "#lib/api/support.remote.js";
  import { readApiFailures, type ApiFailure } from "#lib/support/api-failure-log.js";
  import { buildDiagnosticInfo } from "#lib/support/diagnostic-info.js";
  import { reportMailto } from "#lib/support/report-mailto.svelte.js";
  import { errorStatus } from "#lib/forms/submit-error.js";
  import { page } from "$app/state";
  import type {
    CreateIssueResponse,
    SupportDiagnosticsResponse as SupportDiagnostics,
  } from "@nocturne/api-client";
  import { createCopyFeedback } from "#lib/hooks/copy-feedback.svelte.js";
  import { fresh } from "#lib/api/fresh-query.js";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    open: boolean;
    template: string;
    useOperatorSupport?: boolean;
    /**
     * Whether the support settings of this server are known. Until they are, the form cannot say
     * where a report goes, and it opens no public page.
     */
    supportConfigRead: boolean;
    /** Whether this server tells the support team who sent a report. */
    reporterShared?: boolean;
    /** Where to send a report that Nocturne could not. No public GitHub issue is offered then. */
    supportContactEmail?: string | null;
  }

  let {
    open = $bindable(false),
    template = "bug",
    useOperatorSupport = false,
    supportConfigRead,
    reporterShared = false,
    supportContactEmail,
  }: Props = $props();

  const templateConfigs: Record<string, { label: string; icon: typeof Bug; description: string }> =
    {
      bug: {
        label: "Bug report",
        icon: Bug,
        description: "Report something that is not working correctly",
      },
      feature: {
        label: "Feature request",
        icon: Lightbulb,
        description: "Suggest a new feature or improvement",
      },
      "data-issue": {
        label: "Data issue",
        icon: Database,
        description: "Report a problem with CGM data or readings",
      },
      account: {
        label: "Account / billing",
        icon: CreditCard,
        description: "Get help with your account or billing",
      },
    };

  // Form fields
  let title = $state("");
  let description = $state("");
  let stepsToReproduce = $state("");
  let expectedBehavior = $state("");
  let actualBehavior = $state("");
  let cgmSource = $state("");
  let timeRange = $state("");
  let contactEmail = $state("");
  let contactEmailValid = $state(true);
  let images = $state<File[]>([]);
  let imagePreviews = $state<string[]>([]);

  // Debug info toggles
  let includeTenantSlug = $state(false);
  let includeCgmSource = $state(false);
  let includeRecentLogs = $state(false);
  let includeSettings = $state(false);

  // Snapshotted when the dialog opens rather than read live, so what the preview
  // showed is what gets submitted even if a request fails while the form is open.
  let recentFailures = $state<readonly ApiFailure[]>([]);
  let collectedSettings = $state<SupportDiagnostics | null>(null);
  const recentFailureCount = $derived(recentFailures.length);

  // UI state
  let formState = $state<"idle" | "preview" | "submitting" | "success" | "error">("idle");
  let publicFormOpened = $state(false);
  let signedOut = $state(false);
  let issueUrl = $state("");
  let issueNumber = $state(0);
  let isDragging = $state(false);
  let fileInput = $state<HTMLInputElement | null>(null);
  const copy = createCopyFeedback();

  const config = $derived(templateConfigs[template] ?? templateConfigs.bug);

  const diagnosticInfo = $derived(
    buildDiagnosticInfo(
      {
        userAgent: typeof navigator !== "undefined" ? navigator.userAgent : "unknown",
        screenSize:
          typeof window !== "undefined" ? `${window.innerWidth}x${window.innerHeight}` : "unknown",
        route: typeof window !== "undefined" ? window.location.pathname : "unknown",
        locale: typeof navigator !== "undefined" ? navigator.language : "unknown",
        tenantSlug: page.data.tenantSlug ?? "unknown",
        cgmSource,
        recentFailures,
        settings: collectedSettings,
      },
      {
        tenantSlug: includeTenantSlug,
        cgmSource: includeCgmSource,
        recentErrors: includeRecentLogs,
        settings: includeSettings,
      }
    )
  );

  const reporterQuery = $derived(open && reporterShared ? getSupportReporter() : undefined);
  const reporter = $derived(reporterQuery?.current);
  const asksContactEmail = $derived(reporter?.identified === true && !reporter.emailConfirmed);

  const isValid = $derived(
    title.trim().length > 0 &&
      title.length <= 256 &&
      description.trim().length > 0 &&
      (!asksContactEmail || contactEmailValid)
  );

  const MEGABYTE = 1024 * 1024;
  // The API refuses more than this on a report it forwards, which is where every shared report goes.
  const forwarded = $derived(reporterShared || !supportConfigRead);
  const imageLimits = $derived(
    forwarded
      ? { each: 5 * MEGABYTE, total: 10 * MEGABYTE }
      : { each: 10 * MEGABYTE, total: 40 * MEGABYTE }
  );

  // The file input is the single source the browser submits; keep it in sync
  // with the `images` state (drag-drop additions, removals, remounts).
  function syncInputFiles(input: HTMLInputElement) {
    const dataTransfer = new DataTransfer();
    for (const file of images) dataTransfer.items.add(file);
    input.files = dataTransfer.files;
  }

  $effect(() => {
    if (fileInput) syncInputFiles(fileInput);
  });

  // The failure log is a plain module buffer, not reactive state, so it is read once
  // on open rather than tracked.
  $effect(() => {
    if (open) recentFailures = [...readApiFailures()];
  });

  $effect(() => {
    if (!includeSettings) return;
    if (collectedSettings) return;

    let cancelled = false;
    void getSupportDiagnostics()
      .then((settings) => {
        if (!cancelled) collectedSettings = settings;
      })
      .catch(() => {
        // The report is worth more than the snapshot: a tenant whose settings cannot be
        // read still gets to describe the problem.
        if (!cancelled) includeSettings = false;
      });

    return () => {
      cancelled = true;
    };
  });

  function resetState() {
    title = "";
    description = "";
    stepsToReproduce = "";
    expectedBehavior = "";
    actualBehavior = "";
    cgmSource = "";
    timeRange = "";
    contactEmail = "";
    contactEmailValid = true;
    removeAllImages();
    includeTenantSlug = false;
    includeCgmSource = false;
    includeRecentLogs = false;
    includeSettings = false;
    recentFailures = [];
    collectedSettings = null;
    formState = "idle";
    issueUrl = "";
    issueNumber = 0;
    isDragging = false;
  }

  function removeAllImages() {
    for (const url of imagePreviews) {
      URL.revokeObjectURL(url);
    }
    images = [];
    imagePreviews = [];
  }

  function handleClose() {
    // Keep the draft (fields + screenshots) unless the issue was submitted, so
    // a failed attempt can be retried without retyping everything.
    if (formState === "success") {
      resetState();
    } else {
      formState = "idle";
      isDragging = false;
    }
    open = false;
  }

  function addFiles(files: FileList | File[]) {
    const fileArray = Array.from(files);
    const allowedTypes = ["image/png", "image/jpeg", "image/webp", "image/gif"];

    for (const file of fileArray) {
      if (images.length >= 4) break;
      if (file.size > imageLimits.each) continue;
      const total = images.reduce((sum, image) => sum + image.size, file.size);
      if (total > imageLimits.total) continue;
      if (!allowedTypes.includes(file.type)) continue;

      images = [...images, file];
      imagePreviews = [...imagePreviews, URL.createObjectURL(file)];
    }
  }

  function removeImage(index: number) {
    URL.revokeObjectURL(imagePreviews[index]);
    images = images.filter((_, i) => i !== index);
    imagePreviews = imagePreviews.filter((_, i) => i !== index);
  }

  function handleDrop(e: DragEvent) {
    e.preventDefault();
    isDragging = false;
    if (e.dataTransfer?.files) {
      addFiles(e.dataTransfer.files);
    }
  }

  function handleDragOver(e: DragEvent) {
    e.preventDefault();
    isDragging = true;
  }

  function handleDragLeave() {
    isDragging = false;
  }

  function handleFileInput(e: Event & { currentTarget: HTMLInputElement }) {
    const input = e.currentTarget;
    if (input.files) {
      addFiles(input.files);
      // A browse pick replaces input.files with the raw selection; restore the
      // validated list unconditionally — when every picked file was rejected,
      // `images` didn't change and the sync effect won't rerun.
      syncInputFiles(input);
    }
  }

  // Also the body of the public GitHub form that can open when a report cannot be sent, so it never
  // holds the reporter or the contact address.
  function generateBodyMarkdown(): string {
    const lines: string[] = [];

    lines.push("## Description");
    lines.push("");
    lines.push(description);

    if (template === "bug") {
      if (stepsToReproduce.trim()) {
        lines.push("");
        lines.push("## Steps to Reproduce");
        lines.push("");
        lines.push(stepsToReproduce);
      }
      if (expectedBehavior.trim()) {
        lines.push("");
        lines.push("## Expected Behavior");
        lines.push("");
        lines.push(expectedBehavior);
      }
      if (actualBehavior.trim()) {
        lines.push("");
        lines.push("## Actual Behavior");
        lines.push("");
        lines.push(actualBehavior);
      }
    }

    if (template === "data-issue") {
      if (cgmSource.trim()) {
        lines.push("");
        lines.push(`**CGM Source:** ${cgmSource}`);
      }
      if (timeRange.trim()) {
        lines.push("");
        lines.push(`**Time Range:** ${timeRange}`);
      }
    }

    if (images.length > 0) {
      lines.push("");
      lines.push(`**Screenshots:** ${images.length} attached`);
    }

    lines.push("");
    lines.push("<details>");
    lines.push("<summary>Diagnostic info</summary>");
    lines.push("");
    lines.push("```json");
    lines.push(diagnosticInfo);
    lines.push("```");
    lines.push("");
    lines.push("</details>");

    return lines.join("\n");
  }

  function generatePreviewMarkdown(): string {
    return `# ${title}\n\n${generateBodyMarkdown()}`;
  }

  async function copyPreview() {
    await copy.copy(generatePreviewMarkdown());
  }

  /** The page reads the same query, so the props above follow what this gets. */
  async function readSupportConfigAgain() {
    await getSupportConfig()
      .refresh()
      .catch(() => {});
  }

  async function openFallback() {
    if (!supportConfigRead) return await readSupportConfigAgain();
    if (supportContactEmail) return;

    try {
      const fallback = await fresh(
        getFallbackUrl({
          template,
          title,
          body: generateBodyMarkdown(),
        })
      );
      if (fallback?.url) {
        publicFormOpened = true;
        window.open(fallback.url, "_blank");
      }
    } catch (err) {
      if (errorStatus(err) === 404) {
        // This server gives a support address, and the page had not read it.
        await readSupportConfigAgain();
        return;
      }
      publicFormOpened = true;
      // Last resort: open generic issue page
      window.open("https://github.com/nightscout/nocturne/issues/new", "_blank");
    }
  }
</script>

{#snippet reporterNotice()}
  <div class="space-y-2 rounded-md border p-3 text-sm">
    {#if !reporter}
      <p>Your name and email address are sent only if they are shown here.</p>
    {:else if !reporter.identified}
      <p>
        Your name and email address are not sent with this report, because this session is not your
        own sign-in. The support team cannot reply to you.
      </p>
    {:else}
      <p>
        Your name, email address and site are sent to the support team with this report, so that
        they can reply to you.
      </p>
      <dl class="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1">
        <dt class="text-muted-foreground">Name</dt>
        <dd class="min-w-0 break-words">{reporter.name}</dd>
        <dt class="text-muted-foreground">Email</dt>
        <dd class="min-w-0 break-all">{reporter.email || "No email address on your account"}</dd>
        {#if reporter.site}
          <dt class="text-muted-foreground">Site</dt>
          <dd class="min-w-0 break-all">{reporter.site}</dd>
        {/if}
        {#if formState !== "idle" && asksContactEmail && contactEmail.trim()}
          <dt class="text-muted-foreground">Email for replies</dt>
          <dd class="min-w-0 break-all">{contactEmail.trim()}</dd>
        {/if}
      </dl>
    {/if}
  </div>
{/snippet}

<Dialog.Root
  bind:open
  onOpenChange={(isOpen) => {
    if (!isOpen) {
      if (formState === "submitting") {
        // A submission is in flight; keep the dialog up until it settles so
        // its outcome (issue created or not) is visible.
        open = true;
        return;
      }
      handleClose();
    }
  }}
>
  <Dialog.Content class="max-w-2xl max-h-[85vh] overflow-hidden flex flex-col">
    <Dialog.Header>
      <Dialog.Title class="flex items-center gap-2">
        <config.icon class="h-5 w-5" />
        {config.label}
      </Dialog.Title>
      <Dialog.Description>
        {config.description}
      </Dialog.Description>
    </Dialog.Header>

    {#if formState === "success"}
      <div class="flex flex-col items-center gap-4 py-8">
        <CheckCircle class="h-12 w-12 text-success" />
        <h3 class="text-lg font-semibold">Issue submitted</h3>
        {#if useOperatorSupport || reporterShared}
          <p class="text-sm text-muted-foreground text-center">
            Your issue was submitted to the support team.
          </p>
        {:else if !supportConfigRead}
          <p class="text-sm text-muted-foreground text-center">Your report was sent.</p>
        {:else}
          <p class="text-sm text-muted-foreground text-center">
            Your issue #{issueNumber} was created successfully.
          </p>
          <!-- eslint-disable-next-line svelte/no-navigation-without-resolve -- external absolute GitHub issue URL -->
          <a href={issueUrl} target="_blank" rel="noopener noreferrer">
            <Button variant="outline">
              <ExternalLink class="h-4 w-4" />
              View on GitHub
            </Button>
          </a>
        {/if}
        <Button variant="ghost" onclick={handleClose}>Close</Button>
      </div>
    {:else if formState === "error"}
      <div class="flex flex-col items-center gap-4 py-8">
        <AlertTriangle class="h-12 w-12 text-warning" />
        <h3 class="text-lg font-semibold">Could not create issue</h3>
        {#if signedOut}
          <p class="text-sm text-muted-foreground text-center">
            You are signed out. Open Nocturne in a new tab and sign in. Then go back here and send
            your report again. Your entries stay here.
          </p>
        {:else if supportContactEmail}
          <p class="text-sm text-muted-foreground text-center">
            Nocturne could not send your report. Send it by email to
            <span class="font-medium break-all text-foreground select-all">
              {supportContactEmail}
            </span>
          </p>
          <p class="text-sm text-muted-foreground text-center">
            "Open email" also copies the report. If the email does not have the full report, paste
            it there. Attach your screenshots to the email. Your entries stay here if you want to
            try again.
          </p>
        {:else if !publicFormOpened}
          <p class="text-sm text-muted-foreground text-center">
            Nocturne could not send your report. Your entries stay here. Go back and try again, or
            copy the report to keep it.
          </p>
        {:else}
          <p class="text-sm text-muted-foreground text-center">
            A pre-filled GitHub issue form is open in a new tab as a fallback. You can paste your
            screenshots there manually. Your entries stay here if you want to try again.
          </p>
        {/if}
        <div class="flex flex-wrap items-center justify-center gap-2">
          {#if supportContactEmail && !signedOut}
            <Button
              href={reportMailto(supportContactEmail, title, generatePreviewMarkdown())}
              onclick={copyPreview}
            >
              <Mail class="h-4 w-4 mr-2" />
              Open email
            </Button>
          {/if}
          {#if signedOut || supportContactEmail || !publicFormOpened}
            <Button variant="outline" onclick={copyPreview}>
              {#if copy.isCopied()}
                <CheckCircle class="h-4 w-4 mr-2" />
                Copied
              {:else}
                <Copy class="h-4 w-4 mr-2" />
                Copy report
              {/if}
            </Button>
          {/if}
          <Button
            variant="outline"
            onclick={() => {
              formState = "preview";
            }}
          >
            <ArrowLeft class="h-4 w-4 mr-2" />
            Back
          </Button>
          <Button variant="ghost" onclick={handleClose}>Close</Button>
        </div>
      </div>
    {:else}
      <form
        class="contents"
        enctype="multipart/form-data"
        {...submitIssue.enhance(async ({ submit }) => {
          if (formState === "idle") {
            // Enter in a field advances to the preview step; actual
            // submission only happens from the preview footer.
            if (isValid) formState = "preview";
            return;
          }

          formState = "submitting";
          publicFormOpened = false;
          signedOut = false;
          try {
            // `updates()` stops the refresh of the page after a submit. Its queries send an expired
            // session to sign in, which loses the draft.
            await submit().updates();
            const result: CreateIssueResponse | { signedOut: true } | undefined =
              submitIssue.result;
            if (result && "signedOut" in result) {
              signedOut = true;
              formState = "error";
              return;
            }
            if (!result) {
              // A redirect (e.g. expired session -> login) resolves submit()
              // without a result; the navigation is already underway.
              formState = "preview";
              return;
            }
            issueUrl = result.issueUrl ?? "";
            issueNumber = result.issueNumber ?? 0;
            formState = "success";
          } catch {
            formState = "error";
            await openFallback();
          }
        })}
      >
        <!-- Submitted alongside the named fields; also serves as the browse picker -->
        <!-- eslint-disable-next-line no-restricted-syntax -- hidden file input, opened by the drop zone -->
        <input
          bind:this={fileInput}
          type="file"
          name={submitIssue.fields.images.as("file multiple").name}
          accept="image/png,image/jpeg,image/webp,image/gif"
          multiple
          class="hidden"
          onchange={handleFileInput}
        />

        {#if formState === "idle"}
          <div class="@container flex-1 overflow-y-auto space-y-4 pr-1">
            <!-- Title -->
            <div class="space-y-2">
              <Label for="issue-title">Title *</Label>
              <Input
                id="issue-title"
                bind:value={title}
                placeholder="Brief summary of the issue"
                maxlength={256}
              />
              <p class="text-xs text-muted-foreground text-right">{title.length}/256</p>
            </div>

            <!-- Description -->
            <div class="space-y-2">
              <Label for="issue-description">Description *</Label>
              <Textarea
                id="issue-description"
                bind:value={description}
                placeholder={
                  template === "feature"
                    ? "Describe the feature and why it would be useful..."
                    : "Describe the issue in detail..."
                }
                rows={4}
              />
            </div>

            <!-- Bug-specific fields -->
            {#if template === "bug"}
              <div class="space-y-2">
                <Label for="issue-steps">Steps to reproduce</Label>
                <Textarea
                  id="issue-steps"
                  bind:value={stepsToReproduce}
                  placeholder="1. Go to...&#10;2. Click on...&#10;3. Observe..."
                  rows={3}
                />
              </div>

              <div class="grid gap-4 @md:grid-cols-2">
                <div class="space-y-2">
                  <Label for="issue-expected">Expected behavior</Label>
                  <Textarea
                    id="issue-expected"
                    bind:value={expectedBehavior}
                    placeholder="What you expected to happen..."
                    rows={2}
                  />
                </div>
                <div class="space-y-2">
                  <Label for="issue-actual">Actual behavior</Label>
                  <Textarea
                    id="issue-actual"
                    bind:value={actualBehavior}
                    placeholder="What actually happens..."
                    rows={2}
                  />
                </div>
              </div>
            {/if}

            <!-- Data issue-specific fields -->
            {#if template === "data-issue"}
              <div class="grid gap-4 @md:grid-cols-2">
                <div class="space-y-2">
                  <Label for="issue-cgm">CGM source</Label>
                  <Input
                    id="issue-cgm"
                    bind:value={cgmSource}
                    placeholder="For example, Dexcom G7, Libre 3"
                  />
                </div>
                <div class="space-y-2">
                  <Label for="issue-timerange">Time range affected</Label>
                  <Input
                    id="issue-timerange"
                    bind:value={timeRange}
                    placeholder="For example, last 24 hours, April 25"
                  />
                </div>
              </div>
            {/if}

            <Separator />

            <!-- Image Drop Zone -->
            <div class="space-y-2">
              <Label>Screenshots ({images.length}/4)</Label>
              <!-- eslint-disable-next-line no-restricted-syntax -- file drop zone -->
              <button
                type="button"
                class="w-full border-2 border-dashed rounded-lg p-6 text-center transition-colors cursor-pointer {isDragging
                  ? 'border-primary bg-primary/5 drop-mark'
                  : 'border-muted-foreground/25 hover:border-primary/50'}"
                ondrop={handleDrop}
                ondragover={handleDragOver}
                ondragleave={handleDragLeave}
                onclick={() => fileInput?.click()}
              >
                <Upload class="h-8 w-8 mx-auto mb-2 text-muted-foreground" />
                <p class="text-sm text-muted-foreground">Drop images here or select to browse</p>
                <p class="text-xs text-muted-foreground mt-1">
                  {forwarded
                    ? "PNG, JPEG, WebP, GIF - max 5 MB each, 10 MB in total"
                    : "PNG, JPEG, WebP, GIF - max 10 MB each"}
                </p>
              </button>

              {#if imagePreviews.length > 0}
                <div class="flex gap-2 flex-wrap">
                  {#each imagePreviews as preview, i (preview)}
                    <div class="relative group">
                      <img
                        src={preview}
                        alt="Screenshot {i + 1}"
                        class="h-20 w-20 object-cover rounded-md border"
                      />
                      <Button
                        variant="destructive"
                        size="icon-2xs"
                        reveal
                        class="absolute -top-2 -right-2"
                        onclick={() => removeImage(i)}
                        aria-label="Remove screenshot {i + 1}"
                      >
                        <X />
                      </Button>
                    </div>
                  {/each}
                </div>
              {/if}
            </div>

            {#if reporterShared}
              <Separator />

              <div class="space-y-3">
                <Label>About you</Label>
                {@render reporterNotice()}

                {#if asksContactEmail}
                  <div class="space-y-2">
                    <Label for="issue-contact-email">Email for replies (optional)</Label>
                    <Input
                      id="issue-contact-email"
                      type="email"
                      autocomplete="email"
                      maxlength={254}
                      bind:value={contactEmail}
                      oninput={(e) => {
                        contactEmailValid = e.currentTarget.validity.valid;
                      }}
                      aria-invalid={!contactEmailValid}
                      aria-describedby="issue-contact-email-help"
                    />
                    <p id="issue-contact-email-help" class="text-xs text-muted-foreground">
                      {#if !contactEmailValid}
                        Enter a full email address, or clear this field.
                      {:else if reporter?.email}
                        The email address on your account is not confirmed. If you enter an address
                        here, the support team replies to it instead.
                      {:else}
                        Your account has no email address. The support team can reply only if you
                        enter one.
                      {/if}
                    </p>
                  </div>
                {/if}
              </div>
            {/if}

            <Separator />

            <!-- Debug Info Toggles -->
            <div class="space-y-3">
              <Label>Diagnostic info (included automatically)</Label>
              <p class="text-xs text-muted-foreground">
                Browser, screen size, route, and locale are always included. Toggle additional info
                below:
              </p>
              <p class="text-xs text-muted-foreground">
                {#if !supportConfigRead}
                  Everything you enable here is sent with your report. Check the preview before you
                  send.
                {:else if reporterShared}
                  Your report goes to the support team with everything you enable here.
                  {#if supportContactEmail}
                    If Nocturne cannot send it, you can copy it or send it by email.
                  {:else}
                    If Nocturne cannot send it, a public GitHub form opens with the report in it.
                    Your name and email address are not in that form.
                  {/if}
                {:else}
                  Your report is filed as a public issue on GitHub. Anything you enable here is
                  published with it, and anyone can read it. Check the preview before you send.
                {/if}
              </p>

              <div class="space-y-3">
                <div class="flex items-center justify-between">
                  <div class="space-y-0.5">
                    <Label>Site address</Label>
                    <p class="text-xs text-muted-foreground">
                      The first part of the address of your site
                    </p>
                  </div>
                  <Switch bind:checked={includeTenantSlug} />
                </div>

                <div class="flex items-center justify-between">
                  <div class="space-y-0.5">
                    <Label>CGM source</Label>
                    <p class="text-xs text-muted-foreground">Your connector type</p>
                  </div>
                  <Switch bind:checked={includeCgmSource} />
                </div>

                <div class="flex items-center justify-between">
                  <div class="space-y-0.5">
                    <Label>Recent errors</Label>
                    <p class="text-xs text-muted-foreground">
                      {recentFailureCount === 0
                        ? "No failed requests recorded this session"
                        : plural(recentFailureCount, [
                            "# failed request: time, status, page and message",
                            "# failed requests: time, status, page and message",
                          ])}
                    </p>
                  </div>
                  <Switch bind:checked={includeRecentLogs} disabled={recentFailureCount === 0} />
                </div>

                <div class="flex items-center justify-between gap-3">
                  <div class="space-y-0.5">
                    <Label>Settings</Label>
                    <p class="text-xs text-muted-foreground">
                      {includeSettings && !collectedSettings
                        ? "Collecting…"
                        : "Units, timezone, CGM sources and connector names. Never passwords, tokens or glucose values."}
                    </p>
                  </div>
                  <Switch bind:checked={includeSettings} />
                </div>
              </div>
            </div>
          </div>

          <Dialog.Footer class="pt-4 border-t mt-4">
            <Button type="button" variant="outline" onclick={handleClose}>Cancel</Button>
            <Button
              type="button"
              onclick={() => {
                formState = "preview";
              }}
              disabled={!isValid}
            >
              <Eye class="h-4 w-4 mr-2" />
              Preview issue
            </Button>
          </Dialog.Footer>
        {:else if formState === "preview" || formState === "submitting"}
          <!-- Named fields the form submits; mirrors the state edited in the idle step -->
          <input
            {...submitIssue.fields.channel.as("hidden", useOperatorSupport ? "operator" : "github")}
          />
          <input {...submitIssue.fields.template.as("hidden", template)} />
          <input {...submitIssue.fields.title.as("hidden", title)} />
          <input {...submitIssue.fields.description.as("hidden", description)} />
          {#if template === "bug"}
            <input {...submitIssue.fields.stepsToReproduce.as("hidden", stepsToReproduce)} />
            <input {...submitIssue.fields.expectedBehavior.as("hidden", expectedBehavior)} />
            <input {...submitIssue.fields.actualBehavior.as("hidden", actualBehavior)} />
          {/if}
          {#if template === "data-issue"}
            <input {...submitIssue.fields.cgmSource.as("hidden", cgmSource)} />
            <input {...submitIssue.fields.timeRange.as("hidden", timeRange)} />
          {/if}
          <input {...submitIssue.fields.diagnosticInfo.as("hidden", diagnosticInfo)} />
          {#if reporterShared && reporter?.identified}
            <input {...submitIssue.fields.shownAccountId.as("hidden", reporter.accountId ?? "")} />
            {#if asksContactEmail}
              <input {...submitIssue.fields.contactEmail.as("hidden", contactEmail.trim())} />
            {/if}
          {/if}

          <div class="@container flex-1 overflow-y-auto space-y-4 pr-1">
            {#if reporterShared}
              {@render reporterNotice()}
              <Separator />
            {/if}

            <div class="space-y-1">
              <p class="text-xs font-medium text-muted-foreground uppercase tracking-wide">Title</p>
              <h3 class="text-lg font-semibold">{title}</h3>
            </div>

            <Separator />

            <div class="space-y-1">
              <p class="text-xs font-medium text-muted-foreground uppercase tracking-wide">
                Description
              </p>
              <p class="text-sm whitespace-pre-wrap">{description}</p>
            </div>

            {#if template === "bug"}
              {#if stepsToReproduce.trim()}
                <Separator />
                <div class="space-y-1">
                  <p class="text-xs font-medium text-muted-foreground uppercase tracking-wide">
                    Steps to reproduce
                  </p>
                  <p class="text-sm whitespace-pre-wrap">{stepsToReproduce}</p>
                </div>
              {/if}

              {#if expectedBehavior.trim() || actualBehavior.trim()}
                <Separator />
                <div class="grid gap-4 @md:grid-cols-2">
                  {#if expectedBehavior.trim()}
                    <div class="space-y-1">
                      <p class="text-xs font-medium text-muted-foreground uppercase tracking-wide">
                        Expected behavior
                      </p>
                      <p class="text-sm whitespace-pre-wrap">{expectedBehavior}</p>
                    </div>
                  {/if}
                  {#if actualBehavior.trim()}
                    <div class="space-y-1">
                      <p class="text-xs font-medium text-muted-foreground uppercase tracking-wide">
                        Actual behavior
                      </p>
                      <p class="text-sm whitespace-pre-wrap">{actualBehavior}</p>
                    </div>
                  {/if}
                </div>
              {/if}
            {/if}

            {#if template === "data-issue" && (cgmSource.trim() || timeRange.trim())}
              <Separator />
              <div class="grid gap-4 @md:grid-cols-2">
                {#if cgmSource.trim()}
                  <div class="space-y-1">
                    <p class="text-xs font-medium text-muted-foreground uppercase tracking-wide">
                      CGM source
                    </p>
                    <p class="text-sm">{cgmSource}</p>
                  </div>
                {/if}
                {#if timeRange.trim()}
                  <div class="space-y-1">
                    <p class="text-xs font-medium text-muted-foreground uppercase tracking-wide">
                      Time range
                    </p>
                    <p class="text-sm">{timeRange}</p>
                  </div>
                {/if}
              </div>
            {/if}

            {#if imagePreviews.length > 0}
              <Separator />
              <div class="space-y-1">
                <p class="text-xs font-medium text-muted-foreground uppercase tracking-wide">
                  Screenshots ({images.length})
                </p>
                <div class="flex gap-2 flex-wrap">
                  {#each imagePreviews as preview, i (preview)}
                    <img
                      src={preview}
                      alt="Screenshot {i + 1}"
                      class="h-20 w-20 object-cover rounded-md border"
                    />
                  {/each}
                </div>
              </div>
            {/if}

            <Separator />

            <details>
              <DisclosureSummary size="xs">
                <span class="font-medium tracking-wide uppercase">Diagnostic info</span>
              </DisclosureSummary>
              <pre class="mt-2 text-xs bg-muted rounded-md p-3 overflow-x-auto">{
                diagnosticInfo
              }</pre>
            </details>
          </div>

          <Dialog.Footer class="pt-4 border-t mt-4">
            <Button
              type="button"
              variant="outline"
              disabled={formState === "submitting"}
              onclick={() => {
                formState = "idle";
              }}
            >
              <ArrowLeft class="h-4 w-4 mr-2" />
              Back
            </Button>
            <div class="flex-1"></div>
            <Button type="button" variant="outline" onclick={copyPreview}>
              {#if copy.isCopied()}
                <CheckCircle class="h-4 w-4 mr-2" />
                Copied
              {:else}
                <Copy class="h-4 w-4 mr-2" />
                Copy
              {/if}
            </Button>
            <Button type="submit" disabled={formState === "submitting"}>
              {#if formState === "submitting"}
                <Loader2 class="h-4 w-4 mr-2 animate-spin" />
                Creating issue...
              {:else}
                Submit issue
              {/if}
            </Button>
          </Dialog.Footer>
        {/if}
      </form>
    {/if}
  </Dialog.Content>
</Dialog.Root>
