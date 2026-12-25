<script lang="ts">
  import { page } from "$app/state";
  import { demoSubjectAccess } from "#lib/authorization/demo-subject.js";

  import * as Sidebar from "#lib/components/ui/sidebar/index.js";
  import * as Collapsible from "#lib/components/ui/collapsible/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import SidebarGlucoseWidget from "./SidebarGlucoseWidget.svelte";
  import SidebarNotifications from "./SidebarNotifications.svelte";
  import SidebarDndToggle from "#lib/components/alerts/SidebarDndToggle.svelte";
  import SetupOpenCount from "#lib/components/setup-hub/SetupOpenCount.svelte";
  import UserMenu from "./UserMenu.svelte";
  import LanguageSelector from "#lib/components/LanguageSelector.svelte";
  import { updateLanguagePreference } from "#lib/api/user-preferences.remote.js";
  import { hasLanguagePreference } from "#lib/stores/appearance-store.svelte.js";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import Shield from "@lucide/svelte/icons/shield";
  import Eye from "@lucide/svelte/icons/eye";
  import { SelectionEdge } from "water-ui";
  import { incidentalWatercolour } from "#lib/watercolour-deferral.svelte.js";
  import { coachmark } from "@nocturne/coach";
  import { whileShown } from "#lib/coach-marks/attach.js";
  import { coachFor } from "#lib/coach-marks/copy.svelte.js";
  import {
    buildAppNavigation,
    type NavItem,
    type NavLink,
  } from "#lib/navigation/app-navigation.svelte.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { openWrapped } from "#lib/components/wrapped/entry/availability.svelte.js";
  import { goToTenant, type TenantSwitcherTarget } from "#lib/utils/tenant-host.js";
  import type { AuthUser } from "#lib/stores/auth-store.svelte.js";

  interface Props {
    /** Current authenticated user (passed from layout data) */
    user?: AuthUser | null;
    /** Whether the current user is a platform administrator */
    isPlatformAdmin?: boolean;
    /** Whether this session is a platform-admin access grant on a non-member tenant */
    isPlatformAccessGrant?: boolean;
    /** Whether the current session is a guest link session (read-only) */
    isGuestSession?: boolean;
    /** Slug of the tenant this host resolves to, or null on the apex (from layout data) */
    currentSlug?: string | null;
    /** Public base domain tenant subdomains hang off (from layout data) */
    baseDomain?: string | null;
    /** Whether this host serves the cross-tenant dashboard rather than one tenant (from layout data) */
    tenantless?: boolean;
    /** The tenants the current member can move between (from layout data) */
    tenantTargets?: TenantSwitcherTarget[];
  }

  const {
    user = null,
    isPlatformAdmin = false,
    isPlatformAccessGrant = false,
    isGuestSession = false,
    currentSlug = null,
    baseDomain = null,
    tenantless = false,
    tenantTargets = [],
  }: Props = $props();

  const sidebar = Sidebar.useSidebar();

  const selectionEdge = incidentalWatercolour();

  // Defer localStorage check to after hydration so SSR and client initial render
  // both produce the same DOM (avoids hydration mismatch from conditional rendering).
  // $derived would read localStorage during hydration and reintroduce the mismatch.
  // Starts true so the picker stays out of the server render and the pre-hydration
  // DOM: shown there it is a control nobody can click yet, and it disappears again
  // for everyone who already has a preference.
  // eslint-disable-next-line svelte/prefer-writable-derived -- $effect defers the localStorage read past hydration; $derived would not
  let langPrefKnown = $state(true);
  $effect(() => {
    langPrefKnown = hasLanguagePreference();
  });

  /**
   * Platform-admin "access" mode: the session is a short-lived platform-access grant on a tenant
   * the operator is NOT a member of. This is the backend's authoritative signal
   * (AuthType.PlatformAccess) rather than an inference from the subdomain slug, so it can never be
   * mistaken for ordinary membership.
   */
  const isPlatformAccessView = $derived(isPlatformAccessGrant && !isGuestSession);
  // Minutes left on the access grant (its JWT expiry flows through to the session).
  const grantExpiresInMin = $derived(
    user?.expiresAt
      ? Math.max(0, Math.round((new Date(user.expiresAt).getTime() - Date.now()) / 60000))
      : null
  );

  // Available tenants for the subdomain switcher. The switcher is valued by slug, so a host that
  // names no tenant needs a sentinel; a slug can never be one, having no underscores.
  const TENANTLESS = "__self__";

  function handleTenantChange(value: string | undefined) {
    if (!value || !baseDomain || value === TENANTLESS || value === currentSlug) {
      return;
    }

    goToTenant(value, baseDomain);
  }

  function formatTenantLabel(target: TenantSwitcherTarget): string {
    return target.displayName ? `${target.displayName} (${target.slug})` : target.slug;
  }

  // A platform-access grant views a tenant the operator is not a member of, so the host's slug
  // can name a tenant the list does not carry.
  const viewedTenantLabel = $derived.by(() => {
    if (!currentSlug) return "My data";
    const viewed = tenantTargets.find((t) => t.slug === currentSlug);
    return viewed ? formatTenantLabel(viewed) : currentSlug;
  });

  const wrapped = openWrapped(
    () =>
      !!user &&
      !isGuestSession &&
      !tenantless &&
      satisfiesScope(page.data.effectivePermissions ?? [], "reports.read")
  );

  const navigation: NavItem[] = $derived(
    buildAppNavigation({
      user,
      isGuestSession,
      isPlatformAdmin,
      canReadTeams: demoSubjectAccess(page.data).canReadTeams,
      grantedScopes: page.data.effectivePermissions ?? [],
      limitTo24Hours: page.data.limitTo24Hours,
      tenantCount: tenantTargets.length,
      tenantless,
      wrappedAvailable: wrapped.year !== null,
    })
  );

  // Which collapsible menus are open. A menu nobody has opened has no entry and renders no items:
  // they would come ahead of the current reading in the document and make up most of it.
  let openMenus = $state<Record<string, boolean>>({});

  const isActive = (item: NavItem | NavLink): boolean => {
    if (item.href && item?.strict) {
      return page.url.pathname === item.href;
    }

    if (item.href) {
      return page.url.pathname.startsWith(item.href);
    }

    if ("children" in item && item.children) {
      return item.children.some((child) => isActive(child));
    }

    return false;
  };

  // Initialize open state for menus that have active children
  $effect(() => {
    navigation.forEach((item) => {
      if (item.children && isActive(item)) {
        openMenus[item.id] = true;
      }
    });
  });

  /**
   * The edge marks the most specific active item on screen: a parent only while its active child is
   * hidden, in a closed submenu or the icon rail.
   */
  const showParentEdge = (item: NavItem): boolean =>
    isActive(item) && (!openMenus[item.id] || sidebar.state === "collapsed");

  function toggleMenu(id: string) {
    openMenus[id] = !openMenus[id];
  }
</script>

{#snippet edge(active: boolean)}
  {#if selectionEdge.shown}
    <SelectionEdge {active} class="watercolour-incidental" />
  {/if}
{/snippet}

<Sidebar.Sidebar collapsible="icon">
  <Sidebar.Header
    class="flex flex-row items-center justify-between p-4 group-data-[collapsible=icon]:justify-center group-data-[collapsible=icon]:px-2"
  >
    <div class="flex items-center gap-2 group-data-[collapsible=icon]:hidden">
      <!-- Lazy, so the browser skips the one the theme hides. -->
      <img
        src="/logos/nocturne.png"
        alt="Nocturne"
        loading="lazy"
        class="h-8 w-8 rounded-lg dark:block hidden"
      />
      <img
        src="/logos/nocturne-light.png"
        alt="Nocturne"
        loading="lazy"
        class="h-8 w-8 rounded-lg dark:hidden block"
      />
      <span class="text-lg font-bold">Nocturne</span>
    </div>
    <Sidebar.Trigger />
  </Sidebar.Header>

  <!-- Glucose Widget (fixed, not scrollable). One tenant's latest reading. -->
  {#if !tenantless}
    <Sidebar.Group>
      <Sidebar.GroupContent>
        <SidebarGlucoseWidget />
      </Sidebar.GroupContent>
    </Sidebar.Group>

    <Sidebar.Separator />
  {/if}

  <!-- Platform-admin access indicator: viewing a tenant you're NOT a member of,
       via a short-lived platform-access grant (distinct from the member switcher). -->
  {#if isPlatformAccessView}
    <div
      class="border-b border-warning/40 bg-warning/10 px-3 py-2 group-data-[collapsible=icon]:hidden"
    >
      <p class="mb-1 flex items-center gap-1.5 text-xs font-semibold text-warning">
        <Shield class="h-3 w-3 shrink-0" />
        Platform admin access
      </p>
      <p class="flex items-center gap-1.5 text-xs text-muted-foreground">
        <Eye class="h-3 w-3 shrink-0" />
        <span>
          Viewing <span class="font-medium text-foreground">{currentSlug}</span>: you are not a
          member
        </span>
      </p>
      {#if grantExpiresInMin !== null && grantExpiresInMin > 0}
        <p class="mt-0.5 text-xs text-muted-foreground">
          Access expires in ~{grantExpiresInMin} min
        </p>
      {/if}
    </div>
  {/if}

  <!-- The switcher needs a host to navigate to, so unlike the Tenants nav item it stays gated
       on baseDomain. -->
  {#if baseDomain && tenantTargets.length > 1 && !isGuestSession}
    <div class="border-b px-3 py-2 group-data-[collapsible=icon]:hidden">
      <p class="mb-1.5 text-xs font-medium text-muted-foreground flex items-center gap-1.5">
        <Eye class="h-3 w-3" />
        Viewing data for
      </p>
      <Select.Root
        type="single"
        value={currentSlug ?? TENANTLESS}
        onValueChange={handleTenantChange}
      >
        <Select.Trigger size="sm" class="w-full">
          {viewedTenantLabel}
        </Select.Trigger>
        <Select.Content>
          {#if !currentSlug}
            <Select.Item value={TENANTLESS}>My data</Select.Item>
          {/if}
          {#each tenantTargets as target (target.slug)}
            <Select.Item value={target.slug}>
              {formatTenantLabel(target)}
            </Select.Item>
          {/each}
        </Select.Content>
      </Select.Root>
    </div>
  {/if}

  <Sidebar.Content>
    <!-- Navigation -->
    <Sidebar.Group>
      <Sidebar.GroupLabel>Navigation</Sidebar.GroupLabel>
      <Sidebar.GroupContent>
        <Sidebar.Menu>
          {#each navigation as item (item.id)}
            {#if item.children}
              <!-- Collapsible submenu -->
              <Collapsible.Root open={openMenus[item.id]} onOpenChange={() => toggleMenu(item.id)}>
                <!-- On a phone the navigation is a sheet, and a tip raised as it opens covers it. -->
                <Sidebar.MenuItem
                  {@attach 
                    isGuestSession && item.id === "reports" && !sidebar.isMobile
                      ? whileShown(coachmark(coachFor("guest-tour.reports")))
                      : undefined
                  }
                >
                  <Sidebar.MenuButton isActive={isActive(item)} onclick={() => toggleMenu(item.id)}>
                    {@render edge(showParentEdge(item))}
                    <item.icon class="h-4 w-4" />
                    <span class="group-data-[collapsible=icon]:hidden">
                      {item.title}
                    </span>
                    <ChevronDown
                      class="ml-auto h-4 w-4 transition-transform duration-200 group-data-[collapsible=icon]:hidden {openMenus[
                        item.id
                      ]
                        ? 'rotate-180'
                        : ''}"
                    />
                  </Sidebar.MenuButton>
                </Sidebar.MenuItem>
                <Collapsible.Content>
                  {#if openMenus[item.id] !== undefined}
                    <Sidebar.MenuSub>
                      {#each item.children as child (child.href)}
                        <Sidebar.MenuSubItem>
                          {#if child.href === "/alerts/dnd"}
                            <SidebarDndToggle visible={openMenus[item.id] === true} />
                          {:else}
                            <Sidebar.MenuSubButton href={child.href} isActive={isActive(child)}>
                              {@render edge(isActive(child))}
                              <child.icon class="h-4 w-4" />
                              <span>{child.title}</span>
                              {#if child.href === "/setup"}
                                <SetupOpenCount />
                              {/if}
                            </Sidebar.MenuSubButton>
                          {/if}
                        </Sidebar.MenuSubItem>
                      {/each}
                    </Sidebar.MenuSub>
                  {/if}
                </Collapsible.Content>
              </Collapsible.Root>
            {:else}
              <!-- Simple menu item with link -->
              <Sidebar.MenuItem>
                <Sidebar.MenuButton isActive={isActive(item)}>
                  {#snippet child({ props })}
                    <!-- eslint-disable-next-line svelte/no-navigation-without-resolve -- item.href is a runtime string | undefined from NavItem; resolve() requires a literal route id and throws on undefined -->
                    <a href={item.href} {...props}>
                      {@render edge(isActive(item))}
                      <item.icon class="h-4 w-4" />
                      <span class="group-data-[collapsible=icon]:hidden">
                        {item.title}
                      </span>
                      {#if item.badge === "new"}
                        <Badge size="sm" class="ml-auto group-data-[collapsible=icon]:hidden">
                          New
                        </Badge>
                      {/if}
                    </a>
                  {/snippet}
                </Sidebar.MenuButton>
              </Sidebar.MenuItem>
            {/if}
          {/each}
        </Sidebar.Menu>
      </Sidebar.GroupContent>
    </Sidebar.Group>
  </Sidebar.Content>

  <Sidebar.Footer>
    <Sidebar.Menu>
      {#if !langPrefKnown}
        <Sidebar.MenuItem class="group-data-[collapsible=icon]:hidden">
          <LanguageSelector
            onLanguageChange={
              user
                ? (locale: string) => updateLanguagePreference({ preferredLanguage: locale })
                : undefined
            }
          />
        </Sidebar.MenuItem>
      {/if}
      <Sidebar.MenuItem
        class="flex items-center gap-2 min-w-0 group-data-[collapsible=icon]:flex-col"
      >
        {#if user && !isGuestSession && !tenantless}
          <SidebarNotifications />
        {/if}
        <UserMenu
          {user}
          {isPlatformAdmin}
          {isGuestSession}
          {tenantless}
          collapsed={sidebar.state === "collapsed"}
          class="flex-1 min-w-0"
        />
      </Sidebar.MenuItem>
    </Sidebar.Menu>
  </Sidebar.Footer>

  <Sidebar.Rail />
</Sidebar.Sidebar>
