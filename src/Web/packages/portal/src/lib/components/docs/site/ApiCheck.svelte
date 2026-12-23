<script lang="ts">
    import Activity from "@lucide/svelte/icons/activity";
    import CircleCheck from "@lucide/svelte/icons/circle-check";
    import CircleAlert from "@lucide/svelte/icons/circle-alert";
    import ExternalLink from "@lucide/svelte/icons/external-link";
    import LoaderCircle from "@lucide/svelte/icons/loader-circle";
    import { Button } from "@nocturne/ui/ui/button";
    import { docsSite } from "./site.svelte.js";
    import { checkSite, PROBE_PATH, type ApiCheckResult } from "./api-check.js";

    let checking = $state(false);
    let result = $state<{ host: string; outcome: ApiCheckResult } | null>(null);

    // A result is for the domain it tested. A new domain needs a new test.
    const shown = $derived(result && result.host === docsSite.host ? result.outcome : null);
    const probeUrl = $derived(`https://${docsSite.host}${PROBE_PATH}`);

    async function check() {
        const host = docsSite.host;
        if (!host || checking) return;
        checking = true;
        try {
            result = { host, outcome: await checkSite(host) };
        } finally {
            checking = false;
        }
    }

    // @wc-ignore
    const CODE = "text-xs bg-muted/50 px-1.5 py-0.5 rounded";
</script>

<div class="not-prose rounded-lg border border-border/60 bg-muted/30 p-4 space-y-3">
    {#if !docsSite.host}
        <p class="m-0 text-sm text-muted-foreground">
            Enter your domain in the docs menu. Then this page can test your site from your browser.
        </p>
        <Button variant="outline" size="sm" onclick={() => docsSite.focus()}>Enter your domain</Button>
    {:else}
        <div class="flex flex-wrap items-center gap-3">
            <Button variant="outline" size="sm" onclick={check} disabled={checking}>
                {#if checking}
                    <LoaderCircle class="animate-spin" aria-hidden="true" />
                    Testing
                {:else}
                    <Activity aria-hidden="true" />
                    Test {docsSite.host}
                {/if}
            </Button>
            <p class="m-0 text-xs text-muted-foreground">
                Your browser asks your site for its status. Nothing goes to Nocturne or to a different site.
            </p>
        </div>

        <div aria-live="polite">
            {#if shown}
                {@const ok = shown.kind === "ok"}
                <div class="flex gap-3 rounded-md border p-3 {ok ? 'border-success/40 bg-success/5' : 'border-warning/40 bg-warning/5'}">
                    {#if ok}
                        <CircleCheck class="size-5 shrink-0 text-success" aria-hidden="true" />
                    {:else}
                        <CircleAlert class="size-5 shrink-0 text-warning" aria-hidden="true" />
                    {/if}
                    <div class="min-w-0 space-y-2 text-sm text-muted-foreground">
                        {#if shown.kind === "ok"}
                            <p class="m-0 font-medium text-foreground">Your site answered.</p>
                            <p class="m-0">
                                The API is responding. It runs Nocturne <span class="font-medium text-foreground">{shown.version}</span>.
                            </p>
                        {:else if shown.kind === "blocked"}
                            <p class="m-0 font-medium text-foreground">Your server answered, but not with the status of Nocturne.</p>
                            <p class="m-0">The usual causes are:</p>
                            <ul class="m-0 list-disc space-y-1 pl-5">
                                <li>
                                    <strong class="text-foreground">Nocturne is not running behind the proxy (502 Bad Gateway).</strong>
                                    It can take some minutes after the first start. If the problem continues, look at the logs for errors.
                                </li>
                                <li>
                                    <strong class="text-foreground">The release is older than this test.</strong> Older releases do
                                    not let the docs read their status. Update Nocturne.
                                </li>
                                <li>
                                    <strong class="text-foreground">Your own proxy changes the answer.</strong> It must send the
                                    <code class={CODE}>Access-Control-Allow-Origin</code> header from Nocturne without a change (CORS).
                                </li>
                            </ul>
                            <p class="m-0">
                                To see the answer, open
                                <a href={probeUrl} target="_blank" rel="external noopener noreferrer" class="inline-flex items-baseline gap-1 text-primary hover:underline"
                                    >the status in a new tab<ExternalLink class="size-3 self-center" aria-hidden="true" /></a
                                >.
                            </p>
                        {:else if shown.kind === "unreachable"}
                            <p class="m-0 font-medium text-foreground">Your browser cannot connect to {docsSite.host}.</p>
                            <p class="m-0">The usual causes are:</p>
                            <ul class="m-0 list-disc space-y-1 pl-5">
                                <li>
                                    <strong class="text-foreground">DNS.</strong> The domain does not point to your server yet. Make
                                    sure that the A record has the public IP address of the server. A change can take some
                                    minutes to reach all DNS servers.
                                </li>
                                <li>
                                    <strong class="text-foreground">The TLS certificate.</strong> The proxy gets the certificate
                                    after DNS points to the server, which can take a minute. Open
                                    <a href="https://{docsSite.host}" target="_blank" rel="external noopener noreferrer" class="text-primary hover:underline">your site</a>
                                    in a new tab. If the browser shows a certificate error, look at the proxy's logs.
                                </li>
                                <li>
                                    <strong class="text-foreground">Ports.</strong> Ports 80 and 443 must be open from the internet
                                    to the server. On a home network, forward them on your router.
                                </li>
                            </ul>
                        {:else if shown.kind === "timeout"}
                            <p class="m-0 font-medium text-foreground">Your site did not answer in 10 seconds.</p>
                            <p class="m-0">
                                A firewall can stop the connection without an answer. Make sure that ports 80 and 443 are
                                open to the server, and that the server is on.
                            </p>
                        {:else if shown.kind === "status" && shown.status === 404}
                            <p class="m-0 font-medium text-foreground">Your site answered, but it has no status of Nocturne (HTTP 404).</p>
                            <ul class="m-0 list-disc space-y-1 pl-5">
                                <li>
                                    <strong class="text-foreground">The domain points to a different server.</strong> Make
                                    sure that its DNS record has the IP address of the server that runs Nocturne.
                                </li>
                                <li>
                                    <strong class="text-foreground">Your own proxy sends the request to a different service.</strong>
                                    It must send all paths of the domain to Nocturne.
                                </li>
                            </ul>
                        {:else if shown.kind === "status" && shown.status >= 502 && shown.status <= 504}
                            <p class="m-0 font-medium text-foreground">The proxy answered, but Nocturne did not (HTTP {shown.status}).</p>
                            <p class="m-0">
                                Nocturne can take some minutes to start the first time. If the problem continues, look at the
                                logs for errors.
                            </p>
                        {:else if shown.kind === "status"}
                            <p class="m-0 font-medium text-foreground">Your site answered with HTTP {shown.status}.</p>
                            <p class="m-0">Look at the logs of Nocturne for errors.</p>
                        {:else}
                            <p class="m-0 font-medium text-foreground">A server answered, but it is not Nocturne.</p>
                            <p class="m-0">
                                Make sure that the domain is correct and that its DNS record points to the server that runs
                                Nocturne.
                            </p>
                        {/if}
                    </div>
                </div>
            {/if}
        </div>
    {/if}
</div>
