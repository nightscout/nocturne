/**
 * The sidebar's navigation, and who sees which of it.
 *
 * Built here rather than in AppSidebar so the entries and the rules that trim them are one source
 * of truth. The trims key on {@link NavItemId}, never on a title: titles are translated, and are
 * built per call so they are read in the current locale (see `reportCategories`).
 */
// eslint-disable-next-line @typescript-eslint/no-explicit-any
type IconComponent = any;
import Home from "@lucide/svelte/icons/house";
import BarChart3 from "@lucide/svelte/icons/chart-column";
import PieChart from "@lucide/svelte/icons/chart-pie";
import Settings from "@lucide/svelte/icons/settings";
import Building from "@lucide/svelte/icons/building";
import Server from "@lucide/svelte/icons/server";
import Clock from "@lucide/svelte/icons/clock";
import Apple from "@lucide/svelte/icons/apple";
import Utensils from "@lucide/svelte/icons/utensils";
import StickyNote from "@lucide/svelte/icons/sticky-note";
import Bell from "@lucide/svelte/icons/bell";
import BellOff from "@lucide/svelte/icons/bell-off";
import Calendar from "@lucide/svelte/icons/calendar";
import Archive from "@lucide/svelte/icons/archive";
import HeartHandshake from "@lucide/svelte/icons/heart-handshake";
import Import from "@lucide/svelte/icons/import";
import Inbox from "@lucide/svelte/icons/inbox";
import Timer from "@lucide/svelte/icons/timer";
import MapPin from "@lucide/svelte/icons/map-pin";
import ChartGantt from "@lucide/svelte/icons/chart-gantt";
import HeartPulse from "@lucide/svelte/icons/heart-pulse";
import Syringe from "@lucide/svelte/icons/syringe";
import Wrench from "@lucide/svelte/icons/wrench";
import Users from "@lucide/svelte/icons/users";
import Target from "@lucide/svelte/icons/target";
import Sparkles from "@lucide/svelte/icons/sparkles";
import PlayCircle from "@lucide/svelte/icons/circle-play";
import HistoryIcon from "@lucide/svelte/icons/history";
import { demoSubjectAccess, type DemoSubjectGrant } from "#lib/authorization/demo-subject.js";
import { satisfiesAllScopes, satisfiesScope } from "#lib/authorization/scopes.js";
import { getSidebarReportItems } from "#lib/navigation/report-navigation.svelte.js";
import { SECTION_ACCESS } from "#lib/navigation/section-access.js";
import { filterTenantlessNav } from "#lib/navigation/tenantless-navigation.js";
import {
  visibleSettingsGroups,
  type SettingsGroupId,
} from "#lib/navigation/settings-navigation.svelte.js";

/** Stable identity of a top-level sidebar entry, independent of its translated title. */
export type NavItemId =
  | "dashboard"
  | "calendar"
  | "time-spans"
  | "reports"
  | "wrapped"
  | "goals"
  | "clock"
  | "people"
  | "food"
  | "meals"
  | "notes"
  | "tools"
  | "alerts"
  | "trackers"
  | "body-sites"
  | "community"
  | "legacy"
  | "settings"
  | "site-settings"
  | "platform";

/** The sidebar entry each settings group renders as. */
const SETTINGS_NAV_IDS: Record<SettingsGroupId, NavItemId> = {
  personal: "settings",
  site: "site-settings",
  platform: "platform",
};

const SETTINGS_NAV_ICONS: Record<SettingsGroupId, IconComponent> = {
  personal: Settings,
  site: Building,
  platform: Server,
};

/** An entry inside a sidebar group; its href is its identity. */
export interface NavLink {
  title: string;
  href: string;
  icon: IconComponent;
  strict?: boolean;
}

export interface NavItem {
  id: NavItemId;
  title: string;
  href?: string;
  icon: IconComponent;
  strict?: boolean;
  children?: NavLink[];
  /**
   * Read scope, or every one of several, a member or share must hold to see this entry. A guest
   * link session keeps its `GUEST_NAV` entries regardless.
   */
  scope?: string | readonly string[];
  /** A chip beside the title: `new` for a page that has just become available. */
  badge?: "new";
}

/** The viewer the navigation is built for. */
export interface NavViewer {
  /**
   * The signed-in subject, or null. Inside the authenticated route group the absence of one is the
   * public share view on {token}.share.{baseDomain}: every other anonymous request is redirected to
   * login before the shell renders.
   */
  user: unknown | null;
  /** Whether the session is a guest link session. */
  isGuestSession: boolean;
  /** Whether the viewer administers the platform. */
  isPlatformAdmin: boolean;
  /** Whether the viewer may read teams. Absent reads as they may. */
  canReadTeams?: boolean;
  /** The viewer's granted scopes, as `page.data.effectivePermissions` carries them. */
  grantedScopes: readonly string[];
  /** Whether the viewer may read only the last 24 hours. */
  limitTo24Hours?: boolean;
  /** How many tenants the viewer can switch between. */
  tenantCount: number;
  /** Whether this host serves the cross-tenant dashboard rather than one tenant. */
  tenantless: boolean;
  /** Whether the viewer's year in review is open now. Absent reads as it is not. */
  wrappedAvailable?: boolean;
}

/** What of a viewer decides the pages they are offered, read from `page.data` in one place. */
export function navViewer(
  session: Pick<NavViewer, "user" | "isGuestSession" | "isPlatformAdmin">,
  data: DemoSubjectGrant & {
    effectivePermissions?: readonly string[] | null;
    limitTo24Hours?: boolean;
  }
): Omit<NavViewer, "tenantCount" | "tenantless" | "wrappedAvailable"> {
  return {
    user: session.user,
    isGuestSession: session.isGuestSession,
    isPlatformAdmin: session.isPlatformAdmin,
    canReadTeams: demoSubjectAccess(data).canReadTeams,
    grantedScopes: data.effectivePermissions ?? [],
    limitTo24Hours: data.limitTo24Hours,
  };
}

/** Entries a guest link session keeps. */
const GUEST_NAV: readonly NavItemId[] = ["dashboard", "calendar", "time-spans", "reports"];

interface ShareNavEntry {
  id: NavItemId;
  /** Every scope the share must hold, on top of the entry's own `scope`. */
  scopes?: readonly string[];
  /** Left out of a share limited to the last 24 hours. */
  fullHistory?: boolean;
}

/** Entries the public share view keeps, before each is held to its own scope. */
const PUBLIC_SHARE_NAV: readonly ShareNavEntry[] = [
  { id: "dashboard" },
  // The last 24 hours would leave all but two days of the month empty.
  { id: "calendar", scopes: ["glucose.read", "reports.read"], fullHistory: true },
  { id: "reports" },
];

function keptOnShare(item: NavItem, viewer: NavViewer): boolean {
  const entry = PUBLIC_SHARE_NAV.find(({ id }) => id === item.id);
  return (
    entry !== undefined &&
    !(entry.fullHistory && viewer.limitTo24Hours) &&
    satisfiesAllScopes(viewer.grantedScopes, entry.scopes ?? [])
  );
}

/** The entries whose scope, if any, the viewer holds. */
function withinScope(items: NavItem[], viewer: NavViewer): NavItem[] {
  return items.filter(
    (item) => !item.scope || satisfiesAllScopes(viewer.grantedScopes, [item.scope].flat())
  );
}

/**
 * The navigation a read-only viewer keeps, or `null` when the viewer is a member and gets the full
 * navigation.
 *
 * Two read-only viewers reach the app shell: a guest link session, and the public share view.
 * Neither can open anything that writes — those pages land on the login page — and the share is
 * narrower still, holding only the read categories its owner opted into, so a surface is offered
 * only when the share's grant covers it.
 */
export function readOnlyNav(items: NavItem[], viewer: NavViewer): NavItem[] | null {
  if (viewer.isGuestSession) {
    return items.filter((item) => GUEST_NAV.includes(item.id));
  }

  if (viewer.user) return null;

  return withinScope(
    items.filter((item) => keptOnShare(item, viewer)),
    viewer
  );
}

/** The settings pages the Therapy group carries, which the Site settings group then leaves out. */
const THERAPY_SETTINGS_HREFS: readonly string[] = ["/settings/profile", "/settings/patient"];

/**
 * The therapy timeline, grouped with the profile and patient record pages for a member who may read
 * therapy settings. Anyone else gets the timeline alone, as a plain entry.
 */
function therapyNav(viewer: NavViewer): NavItem {
  const timeline = { href: "/time-spans", icon: ChartGantt };
  const settings =
    viewer.user && !viewer.isGuestSession && satisfiesScope(viewer.grantedScopes, "therapy.read");
  if (!settings) {
    return { id: "time-spans", title: "Therapy timeline", ...timeline };
  }

  return {
    id: "time-spans",
    title: "Therapy",
    icon: Syringe,
    children: [
      { title: "Timeline", ...timeline },
      { title: "Profiles", href: "/settings/profile", icon: Syringe },
      { title: "Patient record", href: "/settings/patient", icon: HeartPulse },
    ],
  };
}

export function buildAppNavigation(viewer: NavViewer): NavItem[] {
  const items: NavItem[] = [
    {
      id: "dashboard",
      title: "Dashboard",
      href: "/",
      icon: Home,
      strict: true,
    },
    {
      id: "calendar",
      title: "Calendar",
      href: "/calendar",
      icon: Calendar,
    },
    therapyNav(viewer),
    {
      id: "reports",
      title: "Reports",
      icon: BarChart3,
      scope: "reports.read",
      children: [
        { title: "Overview", href: "/reports", icon: PieChart, strict: true },
        ...getSidebarReportItems({
          grantedScopes: viewer.grantedScopes,
          anonymous: !viewer.user,
          share: !viewer.user && !viewer.isGuestSession,
        }),
      ],
    },
    ...(viewer.wrappedAvailable
      ? [
          {
            id: "wrapped",
            title: "Wrapped",
            href: "/wrapped",
            icon: Sparkles,
            scope: "reports.read",
            badge: "new",
          } satisfies NavItem,
        ]
      : []),
    {
      id: "goals",
      title: "Goals",
      href: "/goals",
      icon: Target,
      scope: "reports.read",
    },
    {
      id: "clock",
      title: "Clock",
      href: "/clock",
      icon: Clock,
    },
  ];

  const readOnly = readOnlyNav(items, viewer);
  if (readOnly) return readOnly;

  if (viewer.tenantCount > 1) {
    items.push({
      id: "people",
      title: "People",
      href: "/people",
      icon: Users,
    });
  }

  items.push(
    {
      id: "food",
      title: "Food",
      href: "/food",
      icon: Apple,
    },
    {
      id: "meals",
      title: "Meals",
      href: "/meals",
      icon: Utensils,
    },
    {
      id: "notes",
      title: "Notes",
      href: "/notes",
      icon: StickyNote,
      scope: "treatments.read",
    },
    {
      id: "tools",
      title: "Tools",
      icon: Wrench,
      scope: SECTION_ACCESS.tools,
      children: [{ title: "Packing", href: "/tools/packing", icon: Wrench }],
    }
  );

  items.push(
    {
      id: "alerts",
      title: "Alerts",
      icon: Bell,
      scope: "alerts.read",
      children: [
        { title: "Rules", href: "/alerts", icon: Bell, strict: true },
        { title: "Simulator", href: "/alerts/simulator", icon: PlayCircle },
        { title: "Do not disturb", href: "/alerts/dnd", icon: BellOff },
        { title: "History", href: "/alerts/history", icon: HistoryIcon },
      ],
    },
    {
      id: "trackers",
      title: "Trackers",
      icon: Timer,
      scope: SECTION_ACCESS.trackers,
      children: [
        { title: "Trackers", href: "/trackers", icon: Timer },
        { title: "Notifications", href: "/notifications", icon: Inbox },
      ],
    },
    {
      id: "body-sites",
      title: "Body sites",
      href: "/sites",
      icon: MapPin,
      scope: "devices.read",
    },
    {
      id: "community",
      title: "Community",
      href: "/community",
      icon: HeartHandshake,
    },
    {
      id: "legacy",
      title: "Legacy",
      icon: Archive,
      children: [{ title: "Move from Nightscout", href: "/settings/migration", icon: Import }],
    },
    ...visibleSettingsGroups(viewer).map((group): NavItem => ({
      id: SETTINGS_NAV_IDS[group.id],
      title: group.title,
      icon: SETTINGS_NAV_ICONS[group.id],
      children: group.links
        .filter((link) => !THERAPY_SETTINGS_HREFS.includes(link.href))
        .map(({ title, href, icon, strict }) => ({ title, href, icon, strict })),
    }))
  );

  const visible = withinScope(items, viewer).filter(
    (item) => !item.children || item.children.length > 0
  );

  // See tenantless-navigation for why the tenant-scoped pages come out.
  if (viewer.tenantless) {
    return filterTenantlessNav(visible);
  }

  return visible;
}

/**
 * Whether the sidebar of a read-only viewer leads to an address, or `null` for a member. Any other
 * list of pages holds itself to it, so it offers such a viewer nothing the menu withholds. An entry
 * leads to the pages below its own too, unless it is `strict`.
 */
export function readOnlyMenu(
  viewer: ReturnType<typeof navViewer>
): ((href: string) => boolean) | null {
  if (viewer.user && !viewer.isGuestSession) return null;

  const links = buildAppNavigation({ ...viewer, tenantCount: 0, tenantless: false }).flatMap(
    (item): Pick<NavItem, "href" | "strict">[] => [item, ...(item.children ?? [])]
  );
  return (href) =>
    links.some(
      (link) =>
        link.href === href || (!!link.href && !link.strict && href.startsWith(`${link.href}/`))
    );
}
