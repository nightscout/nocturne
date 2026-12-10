// The `KeyboardEvent.key` values the story and its share view act on. They sit in a plain module so
// the translation catalog never takes them for copy: a translated key name would never match.

/** Moves the story on a slide. */
export const KEY_NEXT: ReadonlySet<string> = new Set(["ArrowRight", "PageDown"]);
/** Moves the story back a slide. */
export const KEY_BACK: ReadonlySet<string> = new Set(["ArrowLeft", "PageUp"]);
/** Pauses or plays the story. */
export const KEY_PAUSE = " ";
/** Closes the story, or the view open over it. */
export const KEY_CLOSE = "Escape";

/** Every key the story acts on besides {@link KEY_CLOSE}, which a view over the story holds back. */
export const STORY_KEYS: ReadonlySet<string> = new Set([...KEY_NEXT, ...KEY_BACK, KEY_PAUSE]);
