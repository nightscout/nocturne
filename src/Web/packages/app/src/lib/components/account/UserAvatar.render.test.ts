import { render } from "svelte/server";
import { describe, expect, it } from "vitest";
import UserAvatar from "./UserAvatar.svelte";

describe("UserAvatar on the server", () => {
  it("renders the picture without an inline event handler", () => {
    const { body } = render(UserAvatar, { props: { name: "Sam Lee", src: "/picture.png" } });

    const img = body.match(/<img\b[^>]*>/)?.[0];
    expect(img).toContain('src="/picture.png"');
    expect(img).toContain('alt="Sam Lee"');
    expect(img).not.toMatch(/\son\w+=/);
  });
});
