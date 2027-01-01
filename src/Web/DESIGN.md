---
name: Nocturne
description: A self-hosted, Nightscout-compatible diabetes data platform that shows the data and leaves the conclusions to the user.
colors:
  foreground: "oklch(0.13 0.028 261.692)"
  primary: "oklch(0.21 0.034 264.665)"
  background: "oklch(1 0 0)"
  primary-foreground: "oklch(0.985 0.002 247.839)"
  muted: "oklch(0.967 0.003 264.542)"
  border: "oklch(0.928 0.006 264.531)"
  muted-foreground: "oklch(0.551 0.027 264.364)"
  muted-dark: "oklch(0.278 0.033 256.848)"
  destructive: "oklch(0.577 0.245 27.325)"
  success: "oklch(0.47 0.13 149.214)"
  warning: "oklch(0.49 0.117 58.318)"
  info: "oklch(0.546 0.245 262.881)"
  glucose-in-range: "oklch(0.6 0.118 184.704)"
  glucose-tight-range: "oklch(0.72 0.16 150)"
  glucose-low: "oklch(0.646 0.222 41.116)"
  glucose-very-low: "oklch(0.577 0.245 27.325)"
  glucose-high: "oklch(0.65 0.18 270)"
  glucose-very-high: "oklch(0.55 0.25 15)"
  insulin: "rgb(30, 150, 252)"
  basal: "oklch(0.75 0.134 248.6)"
  carbs: "oklch(0.769 0.188 70.08)"
  demo: "oklch(0.558 0.288 302.321)"
  brand: "oklch(0.6 0.118 184.704)"
  sunken: "oklch(0.1 0.025 261)"
typography:
  display:
    fontFamily: "Cabin, sans-serif"
    fontSize: "clamp(2.5rem, 7vw, 4.8rem)"
    fontWeight: 700
    lineHeight: 1.06
    letterSpacing: "-0.025em"
  headline:
    fontFamily: "Cabin, sans-serif"
    fontSize: "clamp(1.6rem, 3.5vw, 2.5rem)"
    fontWeight: 700
    lineHeight: 1.2
    letterSpacing: "-0.02em"
  title:
    fontFamily: "Cabin, sans-serif"
    fontSize: "1rem"
    fontWeight: 600
    lineHeight: 1
  body:
    fontFamily: "Cabin, sans-serif"
    fontSize: "0.875rem"
    fontWeight: 400
    lineHeight: 1.43
  label:
    fontFamily: "Cabin, sans-serif"
    fontSize: "0.75rem"
    fontWeight: 500
    lineHeight: 1.33
  eyebrow:
    fontFamily: "Montserrat, sans-serif"
    fontSize: "0.75rem"
    fontWeight: 700
    letterSpacing: "0.14em"
  micro:
    fontFamily: "Cabin, sans-serif"
    fontSize: "0.625rem"
    lineHeight: 1.5
rounded:
  sm: "6px"
  md: "8px"
  lg: "10px"
  xl: "14px"
  full: "9999px"
spacing:
  xs: "4px"
  sm: "8px"
  md: "16px"
  lg: "24px"
  xl: "32px"
components:
  button-primary:
    backgroundColor: "{colors.primary}"
    textColor: "{colors.primary-foreground}"
    rounded: "{rounded.md}"
    padding: "8px 16px"
    height: "36px"
  button-outline:
    backgroundColor: "{colors.background}"
    textColor: "{colors.foreground}"
    rounded: "{rounded.md}"
    padding: "8px 16px"
    height: "36px"
  button-ghost:
    textColor: "{colors.foreground}"
    rounded: "{rounded.md}"
    padding: "8px 16px"
    height: "36px"
  button-alarm:
    backgroundColor: "{colors.destructive}"
    textColor: "{colors.primary-foreground}"
    rounded: "{rounded.md}"
    padding: "0 32px"
    height: "56px"
  card:
    backgroundColor: "{colors.background}"
    textColor: "{colors.foreground}"
    rounded: "{rounded.xl}"
    padding: "24px"
  card-stat:
    backgroundColor: "{colors.background}"
    textColor: "{colors.foreground}"
    rounded: "{rounded.xl}"
    padding: "16px"
  input:
    backgroundColor: "{colors.background}"
    textColor: "{colors.foreground}"
    rounded: "{rounded.md}"
    padding: "0 12px"
    height: "36px"
  badge-success:
    textColor: "{colors.success}"
    typography: "{typography.label}"
    rounded: "{rounded.md}"
    padding: "2px 8px"
---

# Design System: Nocturne

This system covers both the tenant app (`packages/app`) and the marketing and docs portal (`packages/portal`). Both import `@nocturne/ui/theme.css`, so they share one set of tokens and one component library, `packages/ui`. The portal adds its own layer on top, described under each section's **Portal** notes.

## Overview

**Creative North Star: "The Clinical Ledger"**

Nocturne is a precise, dense, honest record of a body's data. It reads like a well-kept ledger: tabular, exact, and indifferent to fashion. The user comes to read numbers and trace lines, so the interface is a quiet grid of cards on a neutral cool-navy field. Colour is spent almost entirely on meaning. Glucose range, insulin, carbs, basal, severity, and record kind each have a named token, and nothing borrows a clinical hue for decoration.

The screens are dense on purpose. A dashboard carries a strip of device pills, stat cards, and a multi-lane glucose chart in one viewport, because the people using it read these values daily and want them together. Density is held in check by consistent card rhythm (24px inside, 24px between), hairline borders, and a type scale that rarely goes above a card title. The loudest thing on any screen should be the current reading.

The system is themeable at runtime. Nocturne is the default, and Trio, AAPS, and Classic theme packs (`packages/ui/src/styles/*-theme.css`) re-point the same tokens to match the apps users already know. Consumers therefore reference tokens and never literal values. It is also print-aware: reports print with their clinical colours intact and shadows stripped.

**Key Characteristics:**
- A neutral cool-navy base (hue ≈ 261–265) with near-zero chroma, in light and dark
- Every clinical concept has a named token, and colour is reserved for meaning
- Flat, tonal surfaces with hairline borders, and shadows that barely register
- Dense, card-based layouts led by one dominant reading
- Runtime theme packs, so tokens are always referenced, never hard-coded
- Reports print faithfully

## Colors

The base is a cool, almost colourless slate. On top of it sits a large, strictly role-bound palette of clinical and data colours, all specified in OKLCH.

### Primary
- **`--primary`**: the primary action fill and the default button and badge. In light mode it is dark slate. In dark mode it flips to near-white (`oklch(0.928 0.006 264.531)`), so the primary action is always the highest-contrast element rather than a coloured one. The app has no brand accent.

### Secondary
- **`--glucose-in-range`** (shared with `--status-normal`): a reading within its target range, and the normal state for pump modes and system events. It is the colour that appears most often, but it stays a clinical token. Theme packs swap it: Trio makes it LoopGreen.

### Tertiary: clinical and data tokens
Defined in `packages/ui/src/styles/nocturne-theme.css`. Each token family has exactly one job.
- **Glucose range:** `--glucose-very-low`, `--glucose-low`, `--glucose-in-range`, `--glucose-tight-range`, `--glucose-high`, and `--glucose-very-high`. `--glucose-high` is violet, not orange, so low and high are never confused.
- **Therapy:** `--insulin` (bolus and IOB), `--basal` (scheduled and temp basal are told apart by lightness, not hue), and `--carbs`.
- **Record-kind text grade:** `--entry-bolus`, `--entry-basal`, `--entry-carbs`, `--entry-bg-check`, and `--entry-device-event` are the same hues as the chart tokens, held at 4.5:1 on the page and on their own 10–20% tints. Use them for text, icons, and chip labels. The chart tokens are for fills and strokes only.
- **Glucose text grade:** `--glucose-very-low-text`, `--glucose-low-text`, `--glucose-in-range-text`, `--glucose-high-text`, and `--glucose-very-high-text` are the same hues as the range fills, held at 4.5:1 on the page, a card, and a popover in every theme. Use them for a reading, a range name, or an icon in a range's colour. Text on a range's fill takes `--glucose-*-foreground`.
- **Current glucose field:** the solid field behind the current reading. A field colour only ever means glucose: an alarm, a lost connection or a low battery on the field takes an icon and words, never a colour of its own. Text and icons on a field take the `-foreground` of the same name, held at 4.5:1 in every theme, light and dark.
  - `--glucose-field-very-low`, `--glucose-field-low`, `--glucose-field-in-range`, `--glucose-field-high`, and `--glucose-field-very-high`: the range of the reading. In light mode each is the range colour itself. In dark mode it is worked out from the range colour, darker and less vivid, because a large area of the range colour is too bright there. A dark yellow turns toward orange, because a screen cannot show it, so the range is always named on the field and never left to the colour. The Clarity palette has its own dark fields, in `range-palette.css`, except where the Nightscout theme keeps its own range colours: lightness sets very low apart from low, and high apart from very high, for people with red-green colour blindness too. Points, bars, and small tiles keep `--glucose-*`.
  - `--glucose-field-old`: the reading is old, so its range is no longer known.
  - `--glucose-field-none`: there is no reading.
  - `--glucose-field-unset`: there is a reading, but its range is not known.
  - `--glucose-field-strong`: the words on the two grey fields, old and none, where the number is dimmed.
- **Severity:** `--severity-urgent`, `--severity-hazard`, `--severity-warn`, and `--severity-info` cover notification and tracker urgency, as text and tints. Each scheme sets its own lightness. `--severity-info` is blue, never green.
- **System events and status:** `--system-event-*` and `--status-*` (critical, warning, normal, info).
- **Pump modes, predictions, GRI zones, eHbA1c zones, heatmap, sleep lanes, weekdays:** each family is its own set: `--pump-mode-*`, `--pred-*`, `--gri-zone-*`, `--ehba1c-zone-*`, `--glucose-heatmap-*`, `[data-lane]`, and `--weekday-*`. The weekday series is derived from Okabe-Ito so it stays distinguishable for colour-blind viewers.
- **`--demo`**: synthetic demo data only, kept apart from every clinical and outcome hue.
- **`--report-overview`, `--report-patterns`, `--report-lifestyle`, `--report-treatment`**: identity only, on the reports hub and in each report's header.

### Neutral
- **`--background`**: the page. In light mode it is white, and `--card` has the same value, so the border separates them. In dark mode it is deep navy.
- **`--card`, `--popover`**: in dark mode these sit one tonal step above `--background`.
- **`--secondary`, `--muted`, `--accent`**: hover fills, muted panels, and secondary buttons. They are one step above white in light mode and one step above `--card` in dark mode (`muted-dark` in the frontmatter).
- **`--foreground`**: body text.
- **`--muted-foreground`**: secondary text, captions, units, and "1 min ago" timestamps.
- **`--border`, `--input`**: 1px dividers and field strokes. In dark mode they are 10% and 15% white.
- **`--primary-foreground`**: text on primary fills.
- **`--sidebar-*`**: the sidebar's own set. In light mode the sidebar is off-white.

### Outcome colours
`--success`, `--warning`, `--info`, and `--destructive` describe **UI outcomes**: saved, failed, stale, syncing, remove. In light mode they are held at 4.5:1 on their own 5–20% tints, because they are mostly read as tinted text. The opaque `--color-warning-subtle` and `--color-info-subtle` mixes (mixed in oklab) back surfaces that content scrolls beneath, such as sticky banners.

### Portal
The portal renders dark only (`app.html` pins `.dark`), so the `brand` and `sunken` values in the frontmatter are their dark values.
- **`--brand`**: the portal's accent. It is a separate token from `--glucose-in-range` because theme packs can repoint that one.
- **`--sunken`**: recessed terminals and demo canvases.
- **`--feature-*`**: the identity accent of each headline feature, used only for its check marks and the demos.
- **`--highlight`**: carries a per-item accent.

### Named Rules
**The One Meaning Rule.** A colour token has exactly one meaning. Glucose-range, outcome, severity, record-kind, and identity colours are never interchangeable, even where two share a value. `--status-warning` is not `--warning`.

**The Colour-Plus-One Rule.** No clinical state is carried by colour alone. Pair every range, severity, or mode colour with a second channel: a number, label, icon, position on an axis, dash pattern, or chart texture (`CHART_TEXTURES`).

**The Referenced-Not-Literal Rule.** Components reference tokens (`bg-glucose-low`, `var(--insulin)`) and never Tailwind palette literals such as `bg-green-500`. Theme packs and print overrides only work through tokens. The one sanctioned exception is `STATUS_TOKENS` in `packages/ui/src/lib/tokens.ts`, which exists for out-of-browser consumers (chat cards, email) and has a guard test against drift.

## Typography

**Body Font:** Cabin (variable, 400–700), with sans-serif fallback
**Brand Font:** Montserrat (variable, 100–900), with sans-serif fallback

**Character:** Cabin is a humanist sans with open apertures. It stays legible at 10–14px in dense tables and chart labels, and its figures hold up in glucose values. Montserrat is the brand voice: the wordmark, uppercase eyebrows, and the onboarding's hairline-weight (250) display headings. It never sets running text.

### Hierarchy
- **Display** (700, `clamp(2.5rem, 7vw, 4.8rem)`, 1.06, −0.025em): portal hero only (`--text-display`).
- **Headline** (700, `clamp(1.6rem, 3.5vw, 2.5rem)`, 1.2, −0.02em): portal section headings (`--text-section`). The portal also has `--text-headline` and `--text-subsection` steps.
- **Field reading** (600, up to 148px on a phone and 98px from 768px, smaller only when the field is too narrow for the number): the current glucose value on its field, and the largest type in a standard app view. The range word under it (700) is 22px on a phone and 18px from 768px. The unit (600) is 17px and 14px at the same two widths, and the change (500) and the age (600) are both 16px and 14px at them.
- **Reading** (700, 36px, `text-4xl`, in the `lg` tile): the current glucose value where it is a tile and not a field. Clock faces scale it further.
- **Title** (600, 16px, leading-none): card titles such as "Time in range" and "Blood glucose". Titles use sentence case.
- **Body** (400, 14px, 1.43): the UI default (`text-sm`). Inputs are 16px on mobile to prevent iOS zoom and 14px from `md` up.
- **Label** (500, 12px): badges, captions, and units.
- **Eyebrow** (Montserrat 700, 12px, 0.14em, uppercase): portal section kickers, for example "01 · Why this exists".
- **Micro** (10px, `text-2xs`): the floor for UI text, used for dense counts and table-header tags.
- **Chart annotation** (8px / 7px, `text-3xs` / `text-4xs`): only inside a chart lane or beside a marker glyph, never outside a chart.

### Named Rules
**The Ten-Pixel Floor Rule.** No UI text is set below 10px (`text-2xs`). The 3xs and 4xs steps exist only for annotations inside a chart.

**The Unit-Beside-Value Rule.** A glucose, insulin, or carb value is never set without its unit (mg/dL or mmol/L, U, g). The unit takes the label or muted grade so the figure leads.

## Layout

The app is a collapsible left sidebar (`--sidebar`) beside a scrolling main column. The sidebar carries the wordmark, a compact current-reading tile with sparkline, the navigation, and the account row. The dashboard opens with a horizontal strip of device and therapy pills (COB, basal, IOB, reservoir, site and sensor age, clock), then a row of stat cards, then the full-width glucose chart with its basal, mode, and IOB/COB lanes.

Spacing runs on Tailwind's 4px grid. Cards use 24px internal padding and a 24px gap between header and content. Stat tiles use 16px. Grids of cards separate with 16–24px gutters. Portal sections sit in a centred 1200px container with 24px side padding and 80px vertical rhythm, divided by top hairlines. Feature grids use `repeat(auto-fit, minmax(240px, 1fr))` with 1px gaps over a border-coloured backing, so the gaps read as ruled lines.

Reports have a print layout. App chrome, banners, and toasts are hidden; `main` overflow is released; sticky and fixed elements go static; cards, table rows, figures, and SVGs avoid page breaks; tables repeat their headers; and `print-color-adjust: exact` keeps the clinical colours.

Fullscreen surfaces (clock faces, alarms) own their background. Controls over them use the `overlay` button and badge variants, which are white at 80% on a 10% white hover.

## Elevation & Depth

Nocturne is flat and tonal. In light mode, depth comes from 1px borders, with `--card` the same value as `--background`. In dark mode, cards and popovers step one tonal level lighter than the page (`--card` above `--background`), and muted or secondary fills step once more. Shadows are vestigial: `shadow-xs` on buttons and inputs, `shadow-sm` on cards. Print removes them completely. The only real lift is `shadow-lg` on the extra-large alarm button, which has to read as a physical control.

### Shadow Vocabulary
- **Control** (`shadow-xs`): buttons (except ghost, link, and menu variants) and inputs. It is barely perceptible and suggests pressability.
- **Surface** (`shadow-sm`): cards at rest.
- **Alarm** (`shadow-lg`): only on `size="xl"` full-screen alarm and emergency actions.

### Named Rules
**The Flat-By-Default Rule.** Surfaces separate by tone and hairline, not shadow. Adding a shadow step beyond `shadow-sm` to a resting surface is a system change, not a component choice.

## Shapes

The corners are gently rounded from one root radius, `--radius: 0.625rem` (10px). The derived steps are sm 6px (menu rows), md 8px (buttons, inputs, badges), lg 10px, and xl 14px (cards). Pills and remove pips are fully round. Borders are 1px hairlines everywhere. Dashed borders carry meaning: an empty state (`card variant="dashed"`), an add-item placeholder (`button variant="dashed"`), or a disconnected live reading. Portal feature grids clip a 1px-gap grid inside a 12px rounded frame.

## Components

Components come from shadcn-svelte, extended in `packages/ui` with Tailwind Variants (`tv()`). Every variant exists for a named use case, recorded in a comment beside it. Add a use-case variant rather than restyling at the call site.

### Buttons
- **Shape:** gently rounded (8px). The default height is 36px, with sm 32px, xs 28px, and lg 40px.
- **Primary:** `--primary` fill with `--primary-foreground` text, 16px horizontal padding, 14px medium weight, and a 90% fill on hover.
- **Focus:** the border shifts to `--ring` and a 3px `--ring` ring appears at 50%. Invalid states swap in `--destructive`.
- **Variants:**
  - outline (`--background` with a `--border` stroke; `--input` at 30% in dark mode);
  - secondary, ghost, ghost-muted, subtle, and link;
  - destructive, ghost-destructive, and outline-destructive for removes;
  - combobox and menu;
  - dashed (add item);
  - overlay (fullscreen);
  - brand (colour supplied by an admin through `--button-bg` / `--button-fg`).
- **Sizes of note:**
  - `cta` (40px, 16px type) for marketing calls to action;
  - `xl` (56px, 18px semibold, `shadow-lg`) for full-screen alarms, read at a glance;
  - `inline` and `inline-xs` for link-buttons in running text;
  - `reveal` hides a button until its group is hovered or focused, but keyboard focus always shows it.

### Chips / Badges
- **Style:** 8px radius, 2px × 8px padding, 12px medium weight. The `sm` size (10px) is for dense rows and the `lg` size (14px) is for a status read across a room.
- **Outcome variants** (success, warning, info, demo): a 15% tint of the tone with text in that tone and no border.
- **Record-kind variants** (`entry-*`): a 10% tint, text in the kind's text grade, and a 30% border.
- **Severity variants:** solid fills with their paired foreground, for counts and level chips.
- **Cluster variants:** 15–20% tints for sensor-integrity confidence.
- **Live:** `animate-pulse` for something running now.

### Cards / Containers
- **Corner Style:** 14px (`rounded-xl`).
- **Background:** `--card`, the same tone as the page in light mode and one step up in dark mode.
- **Shadow Strategy:** `shadow-sm` (see Elevation & Depth).
- **Border:** a 1px hairline.
- **Internal Padding:** 24px vertical padding with a 24px gap, and 24px horizontal padding on each slot. `size="sm"` stat tiles use 16px all round.
- **Variants:**
  - tinted outcome cards (destructive, success, warning, info: a 30–50% border over a 5% fill);
  - primary (report headline figures);
  - muted (supporting notes, filter bars);
  - dashed (empty state);
  - `size="flush"` (no padding or gap, clipped): a panel split into ruled cells that carry their own padding, such as the dashboard's widget row.
  - `interactive` (a card that is a link; hover fills with accent at 50%).

### Inputs / Fields
- **Style:** a hairline `--input` stroke, 8px radius, 36px height, 12px padding, and `shadow-xs`. In dark mode the fill is a 30% input tint.
- **Focus:** `--ring` border with a 3px ring at 50%, the same as buttons.
- **Error / Valid / Disabled:** `aria-invalid` switches to a destructive border and ring. `data-valid` (a value the server accepted) shows a 60% success border. Disabled fields are at 50% opacity.
- **Variants:** `code` (centred, uppercase, wide-tracked, for pairing codes) and `title` (borderless in-place rename that shows its border on focus). The `heading` size sets a `title` at 18px semibold, for a heading edited in place such as a custom report's title. The `page-title` size sets it at the page `h1`'s 24px bold, for a page whose name its owner renames in place, such as a team.

### Navigation
The sidebar navigation is a list of rows, each a 16px Lucide icon with 14px text, 8px padding, and 8px rounding. The hovered or active row takes a `--sidebar-accent` fill, and the active row is set in medium weight. Groups expand with a chevron. The sidebar collapses to icons, and the current-reading tile collapses with it (`xs` size). On mobile the sidebar becomes a sheet behind a trigger.

### Banner
A sticky, full-width strip for app-wide conditions such as a stale connection or maintenance. It uses 14px type, an 8px × 16px pad, a bottom hairline in the tone at 30%, and an opaque `*-subtle` fill so that scrolling content never shows through. It comes in warning and info variants.

### Figure Strip
A report's headline figures sit in one `FigureStrip` (`packages/app/src/lib/components/reports/FigureStrip.svelte`): a flush card whose cells are divided by 1px rules. Each cell has a muted label, the figure at 20px semibold with tabular numerals, the unit in the label grade, and an optional note such as the consensus target. A figure appears once per page. Supporting cards explain or break it down rather than repeating it larger.

### Page header
A page's `h1` (24px bold) sits beside its section icon in a 48px tile (`rounded-xl`, `--primary` at 10%, the icon 24px in `--primary`), with a one-line description under the heading. This tile is the one sanctioned icon tile; it marks the page, not individual items on it.

### Status line
The dashboard header leads with the current reading, followed by one wrapping line of status items: COB, basal, IOB, loop, reservoir and trackers. Each item is a muted 12px label over a 14px medium, tabular, single-line value, with no fill at rest and a hover fill of `--accent` at 50%. Alert levels tone the value with the `--severity-*` tokens, and warn, hazard and urgent add a `TriangleAlert` icon so the level is never colour alone. A stale item fades to 60% and adds a `History` icon. A tracker shows its used lifespan as a hairline under the item. The clock sits last, in muted text.

### Lists of links
Indexes of destinations, such as the reports hub, the settings hub and the portal's docs and install pages, are ruled lists: a row per link with title, description and a trailing chevron, and a hover fill of `--accent` at 50%. They are not grids of cards with icon tiles.

### Detail page
A page about one thing with several parts, such as a team, is one header and then sections, not a stack of cards. The header is the page header with the thing's facts on one muted line under the `h1` (counts joined by middots), the one primary action at the top right, and the rare or destructive actions (leave, delete) in a ghost `Ellipsis` menu beside it. When the parts outgrow one page they split into link tabs: each tab is its own address with a count beside its label, and the current one takes a `--muted` fill and `aria-current="page"`. Each section is an 18px semibold `h2` outside any card, an optional muted line under it, and its rows in one `Card size="flush"` divided by rules, at 16px × 12px padding that widens to 24px at the `md` container width. A clickable row is `Item variant="row" size="flush"`, so it lines up with the static rows. A row edits in place, with no tile around the form. Creating a link or an invite is one dialog with a kind step, opened from the header, not a form card for each kind.

### Glucose Value Indicator (signature)
The current reading is a solid tile filled with the range colour, holding the value in heavy numerals, with a trend arrow, the delta, and the age of the reading beside it. It comes in `lg` (dashboard and top bar), `sm` (sidebar), and `xs` (collapsed sidebar). It pulses once when the value changes. When the reading is stale, the fill drops to `--muted`. When the connection is lost, the border turns dashed, and stale plus disconnected flashes the border. The value is never shown without its age.

### Glucose Field (signature)
The current reading as a solid field (`CurrentGlucoseField`), for the dashboard. It holds the number with its unit and trend arrow, the range word, the change, the age, and the uploader battery. It has two sizes, on either side of the 768px viewport, and fills the cell it is in.

- **The word is always there.** The range is never left to the colour. A field with no range says why in the same place: "Old reading", "No reading", "Glucose is not shared", "Glucose could not be loaded", or "Range not known".
- **Old reading:** the grey field, with no arrow and no change. `shownTrend()` holds that rule for the field, the tile, the header, and the sidebar.
- **No value:** a dash, never 0. LOW and HIGH from the sensor take the place of the number, with no unit.
- **No connection:** the words on the field and an icon beside the age. The field keeps its colour until the reading is old.
- **Low battery:** a `TriangleAlert` icon in the text colour of the field.
- **Focus:** `--ring` is the text colour of the field for each control on it.
- **Screen readers:** the field is one image, named with the reading, its range word, and its age. A new reading is spoken once, without the age, so the minutes are not spoken.

### Glucose Bar (signature)
What is left of the Glucose Field on the screen as the page scrolls (`StickyGlucoseField`): the value, the unit, the arrow, the range word, and the age, on the colour of the field. It is 44px high on a window from 768px and 56px below that, and higher with large text.

- **One set of parts.** The parts of the field move to their places in the bar, so each of them is on the page one time, and at every step it can be read and touches no other. The change, the title, and the battery go.
- **Nothing jumps.** The field keeps its size in the page.
- **On a phone** (a window below 768px) the field is always at the top of the dashboard, from edge to edge, whatever widgets are chosen. It is the header there, so it holds the menu button in every state, and the bar keeps the button. The chart is directly below it, then the status values, the chart's title and controls, the notices, and the other widgets. Every other page keeps the header that hides on scroll.
- **Reduced motion, large text, and names that take two lines:** no part moves. The field scrolls away as any content, and the parts change over to the bar with a short fade.
- **A screen less than 480px high** starts with the bar.
- **Above other sticky bars:** they pin to `--app-sticky-top`, which is below it. The browser stops a focused control and a heading below it too.

### Alert Bar (signature)
The open alerts (`AlertBanner`), a row for each in the tint of its severity, above everything else on the page. It stays at the top of the screen as the page scrolls, above the Glucose Bar.

- **A phone closes it to one row** once the rest has scrolled away: the severity, the name of one alert, whether it is snoozed or silent, how many more there are, and the answer. At large text the answer goes below the words. The row shows an alert that alarms before one that is snoozed or silent, then the highest severity, then the oldest. The snooze times and the details come back at the top of the page. A wide window keeps the whole bar, unless it takes more than a quarter of the screen.
- **One set of rows.** The closed form is laid out from the same elements, and the answer keeps its place at the right, so it does not move under a finger.
- **A press is for one alert.** The buttons of an alert that came or moved are off for half a second, so that a press meant for another one, or for what was there before, does not reach it.
- **The keyboard opens it.** While the focus is in the bar, all of its controls are there.
- **Nothing jumps.** The bar keeps its size in the page.

### Reading Line (signature)
When Current glucose is the last widget, on a window from 768px, it is the Glucose Field, and on a phone the field is always on the chart. A line (`ReadingLine`) leads from the field to the newest reading of the chart. On a wide window the widgets and the chart are then one card with a single rule between them (`Card` with `joins`), or none in one column, where the field is on the chart. The chart's title and controls are below the plot.

- **The line is decoration.** The field says all of it in words, so the line is hidden from screen readers and takes no pointer.
- **Path:** straight down from the field to a reading under it, else along the seam and down. It ends on the reading that the chart reports, never on a position of its own.
- **Colour:** the field's at the top. At the reading it is the range colour in light mode, and its text grade (`--glucose-*-text`) in dark mode, with an edge in the surface colour where it crosses the lanes.
- **Old reading:** dotted and grey, to a hollow point.
- **No line** when the newest reading is not in view, there is no value, or the chart lacks the reading on the field. The chart can draw a new reading up to a minute after the field shows it, and until then the line stays on the one before it, in that reading's colour.
- **Motion:** the line comes down once, and with reduced motion it fades in.

### Charts
Charts are drawn with layerchart. The main glucose chart stacks lanes over a shared time axis: basal (scheduled pale, temp full, with a hatched pattern for gaps), pump mode, glucose points coloured by range against target bands, predictions (a cone or per-input lines), and IOB/COB. A vertical rule marks "now" and the last pump sync. Chart fills and strokes use the chart tokens, and labels use the `entry-*` text grades. Textures from `CHART_TEXTURES` give print and colour-blind readers a second channel.

## Do's and Don'ts

### Do:
- **Do** reference every colour through its token (`bg-glucose-low`, `text-entry-carbs`, `var(--insulin)`) so the Trio, AAPS, and Classic packs and print overrides apply.
- **Do** pair every clinical colour with a second channel (value, label, icon, position, dash, or texture), per the Colour-Plus-One Rule.
- **Do** use the `entry-*` text grades for any text or icon in a record kind's colour, the `glucose-*-text` grades for one in a glucose range's colour, and the chart tokens only for fills and strokes.
- **Do** show every glucose value with its unit and age, and drop a stale reading to the muted treatment (on the field, `--glucose-field-old`) rather than leaving it in its range colour.
- **Do** add a named `tv()` variant with a one-line use-case comment when a component needs a new look, instead of overriding classes at the call site.
- **Do** keep printed reports faithful: clinical colours at `print-color-adjust: exact`, no shadows, cards unbroken across pages.
- **Do** use the `overlay` variants over fullscreen clock and alarm surfaces whose background the theme does not own.

### Don't:
- **Don't** lay out stat figures as a row of separate cards, or put two figures of the same size side by side competing. Use the Figure Strip, and keep the current reading the largest number on any screen.
- **Don't** build a grid of same-size cards of icon, heading and text. Destinations are ruled lists.
- **Don't** nest a bordered or filled tile inside a card row. Rows inside a card are divided by rules.
- **Don't** set uppercase tracked labels above headings, or number sections, unless the sequence itself is information.
- **Don't** use Tailwind palette literals (`bg-green-500`, `text-orange-500`) for any clinical or outcome state.
- **Don't** use `--success` or `--warning` for glucose or therapy state. They are UI outcomes. Use the `--glucose-*`, `--status-*`, or `--severity-*` families.
- **Don't** use `--glucose-in-range` as a brand or decorative accent. In the portal, use `--brand`.
- **Don't** use `--demo` for anything except synthetic demo data.
- **Don't** set UI text below 10px. `text-3xs` and `text-4xs` are for chart annotations only.
- **Don't** raise a resting surface above `shadow-sm`. `shadow-lg` belongs only to the `xl` alarm button.
- **Don't** use emoji. Icons are Lucide.
