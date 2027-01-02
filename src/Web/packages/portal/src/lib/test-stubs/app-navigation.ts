import { vi } from "vitest";

export const goto = vi.fn(async (_url: string) => {});
export const afterNavigate = vi.fn();
export const replaceState = vi.fn();
