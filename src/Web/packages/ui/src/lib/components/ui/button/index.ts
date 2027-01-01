import Root from "./button.svelte";
import type { WithElementRef } from "../../../utils";
import type { HTMLAnchorAttributes, HTMLButtonAttributes } from "svelte/elements";
import { type VariantProps, tv } from "tailwind-variants";

export const buttonVariants = tv({
  base: "aria-pressed:system-mark aria-[current=page]:system-mark aria-[current=true]:system-mark focus-visible:border-ring focus-visible:ring-ring aria-invalid:ring-destructive/20 dark:aria-invalid:ring-destructive/40 aria-invalid:border-destructive inline-flex shrink-0 items-center justify-center gap-2 whitespace-nowrap rounded-md text-sm font-medium focus-visible:outline-hidden transition-all focus-visible:ring-[3px] disabled:pointer-events-none disabled:opacity-50 aria-disabled:pointer-events-none aria-disabled:opacity-50 [&_svg:not([class*='size-'])]:size-4 [&_svg]:pointer-events-none [&_svg]:shrink-0",
  variants: {
    variant: {
      default: "bg-primary text-primary-foreground shadow-xs hover:bg-primary/90",
      destructive:
        "bg-destructive shadow-xs hover:bg-destructive/90 dark:bg-destructive/60 text-white",
      outline:
        "bg-background shadow-xs hover:bg-accent hover:text-accent-foreground dark:bg-input/30 dark:border-input dark:hover:bg-input/50 border",
      secondary: "bg-secondary text-secondary-foreground shadow-xs hover:bg-secondary/80",
      ghost: "hover:bg-accent hover:text-accent-foreground dark:hover:bg-accent/50",
      link: "text-primary underline-offset-4 hover:underline",
      // A link that must read as one at rest, where an action sits among form controls.
      "link-underlined": "text-primary underline underline-offset-4",
      // A part of a sentence that is also a control, e.g. a chart caption whose parts go to their settings: set as the text around it until hovered or focused.
      prose:
        "inline whitespace-normal text-left text-current text-[1em] font-normal leading-[inherit] decoration-dotted underline-offset-4 hover:underline focus-visible:underline rounded-sm",
      // A quiet secondary action.
      "ghost-muted":
        "text-muted-foreground hover:bg-accent hover:text-accent-foreground dark:hover:bg-accent/50",
      // Muted text with no fill: a disclosure toggle, or a secondary action in a line of text.
      subtle: "text-muted-foreground hover:text-foreground",
      // A quiet remove action.
      "ghost-destructive":
        "text-destructive hover:bg-destructive/10 hover:text-destructive dark:hover:bg-destructive/20",
      // A bordered remove action.
      "outline-destructive":
        "bg-background text-destructive shadow-xs hover:bg-destructive/10 dark:bg-input/30 dark:hover:bg-destructive/20 border border-destructive/30",
      // The trigger of a combobox or date picker, typed like SelectTrigger.
      combobox:
        "bg-background shadow-xs hover:bg-accent hover:text-accent-foreground dark:bg-input/30 dark:border-input dark:hover:bg-input/50 border font-normal",
      // The add-item placeholder at the end of a list.
      dashed:
        "text-muted-foreground hover:bg-accent hover:text-accent-foreground dark:hover:bg-accent/50 border border-dashed",
      // An option in a menu that is not a DropdownMenu, e.g. an editor's bubble or slash menu;
      // data-highlighted marks the keyboard-selected one. Pair with size="menu".
      menu: "hover:bg-accent hover:text-accent-foreground data-highlighted:bg-accent data-highlighted:text-accent-foreground data-highlighted:drop-mark [&_svg:not([class*='text-'])]:text-muted-foreground",
      // Over a full-screen display whose background the theme does not own, e.g. a clock face.
      overlay: "text-white/80 hover:bg-white/10 hover:text-white",
      // On a coloured surface, in its text colour, e.g. the menu button on the glucose field.
      "on-color": "hover:bg-current/10",
      // A colour the theme does not own, e.g. an admin-configured sign-in provider. Pass
      // it as `brand`; the foreground has to be chosen for contrast by whoever owns the colour.
      brand:
        "bg-(--button-bg) text-(--button-fg) border border-(--button-bg) shadow-xs hover:opacity-90",
    },
    // On a touch device every size is a 44px target, except the ones made for a dense row or a line of
    // text: xs, icon-xs, icon-2xs, menu and inline. `pointer` is the main one, so a laptop with a
    // touch screen and a touchpad keeps the smaller sizes.
    size: {
      default: "h-9 px-4 py-2 has-[>svg]:px-3 pointer-coarse:h-11",
      xs: "h-7 gap-1 rounded-md px-2 text-xs has-[>svg]:px-1.5 [&_svg:not([class*='size-'])]:size-3",
      sm: "h-8 gap-1.5 rounded-md px-3 has-[>svg]:px-2.5 pointer-coarse:h-11",
      lg: "h-10 rounded-md px-6 has-[>svg]:px-4 pointer-coarse:h-11",
      // default, for a label too long for one line of a phone: it wraps and the button grows.
      wrap: "h-auto min-h-9 shrink px-4 py-1.75 whitespace-normal has-[>svg]:px-3 pointer-coarse:min-h-11",
      // A marketing call to action: lg, set in body-size type.
      cta: "h-10 rounded-md px-6 text-base has-[>svg]:px-4 pointer-coarse:h-11",
      // Full-screen alarm and emergency actions: a touch target read at a glance.
      xl: "h-14 rounded-md px-8 text-lg font-semibold shadow-lg has-[>svg]:px-6 [&_svg:not([class*='size-'])]:size-5",
      // A page's primary action floating over a phone's scrolling content. The page-coloured ring
      // cuts it out of whatever passes beneath, in place of a lifting shadow.
      fab: "size-14 rounded-full ring-4 ring-background [&_svg:not([class*='size-'])]:size-6",
      icon: "size-9 pointer-coarse:size-11",
      "icon-xs": "size-7 rounded-md [&_svg:not([class*='size-'])]:size-3",
      "icon-sm": "size-8 pointer-coarse:size-11",
      // A round remove pip pinned to the corner of a thumbnail or tile, or a remove in a dense row.
      "icon-2xs": "size-5 rounded-full [&_svg:not([class*='size-'])]:size-3",
      // Matches DropdownMenu.Item: a full-width, left-aligned row in a menu. A remove is variant="ghost-destructive".
      menu: "h-8 w-full justify-start gap-2 rounded-sm px-2 py-1.5 font-normal",
      // A link-style button that sits in running text or a label row. A whole sentence wraps as text does.
      inline: "h-auto shrink gap-1 whitespace-normal p-0 text-start",
      // The same, beside a caption or other text-xs copy.
      "inline-xs":
        "h-auto shrink gap-1 whitespace-normal p-0 text-start text-xs [&_svg:not([class*='size-'])]:size-3",
    },
    // Hidden until the enclosing `group` is hovered or holds focus; keyboard focus always shows it.
    reveal: {
      true: "opacity-0 group-hover:opacity-100 group-focus-within:opacity-100 focus-visible:opacity-100",
      false: "",
    },
  },
  defaultVariants: {
    variant: "default",
    size: "default",
    reveal: false,
  },
});

export type ButtonVariant = VariantProps<typeof buttonVariants>["variant"];
export type ButtonSize = VariantProps<typeof buttonVariants>["size"];

export type ButtonProps = WithElementRef<HTMLButtonAttributes> &
  WithElementRef<HTMLAnchorAttributes> & {
    variant?: ButtonVariant;
    size?: ButtonSize;
    reveal?: boolean;
    /** Fills variant="brand" (as --button-bg and --button-fg). */
    brand?: { background: string; foreground: string };
  };

export {
  Root,
  type ButtonProps as Props,
  //
  Root as Button,
};
