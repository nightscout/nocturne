import Root from "./toggle.svelte";
import { type VariantProps, tv } from "tailwind-variants";

export const toggleVariants = tv({
  base: "hover:bg-muted hover:text-muted-foreground data-[state=on]:bg-accent data-[state=on]:text-accent-foreground data-[state=on]:system-mark focus-visible:border-ring focus-visible:ring-ring aria-invalid:ring-destructive/20 dark:aria-invalid:ring-destructive/40 aria-invalid:border-destructive inline-flex items-center justify-center gap-2 whitespace-nowrap rounded-md text-sm font-medium focus-visible:outline-hidden transition-[color,box-shadow] focus-visible:ring-[3px] disabled:pointer-events-none disabled:opacity-50 aria-disabled:opacity-50 [&_svg:not([class*='size-'])]:size-4 [&_svg]:pointer-events-none [&_svg]:shrink-0",
  variants: {
    variant: {
      default: "bg-transparent",
      outline:
        "border-input shadow-xs hover:bg-accent hover:text-accent-foreground border bg-transparent",
      // One answer among spaced chips, e.g. a report builder's range or window: the chosen chip is filled, so it reads at a glance.
      choice:
        "border-input hover:bg-accent hover:text-accent-foreground border bg-transparent data-[state=on]:border-primary data-[state=on]:bg-primary data-[state=on]:text-primary-foreground data-[state=on]:hover:bg-primary/90 data-[state=on]:hover:text-primary-foreground",
    },
    size: {
      default: "h-9 min-w-9 px-2 pointer-coarse:h-11 pointer-coarse:min-w-11",
      sm: "h-8 min-w-8 px-1.5 pointer-coarse:h-11 pointer-coarse:min-w-11",
      // Matches the xs Input and SelectTrigger.
      xs: "h-7 min-w-7 px-2 text-xs",
      lg: "h-10 min-w-10 px-2.5 pointer-coarse:h-11 pointer-coarse:min-w-11",
      // Matches Button's icon-xs.
      "icon-xs": "size-7 [&_svg:not([class*='size-'])]:size-3",
    },
  },
  defaultVariants: {
    variant: "default",
    size: "default",
  },
});

export type ToggleVariant = VariantProps<typeof toggleVariants>["variant"];
export type ToggleSize = VariantProps<typeof toggleVariants>["size"];
export type ToggleVariants = VariantProps<typeof toggleVariants>;

export {
  Root,
  //
  Root as Toggle,
};
