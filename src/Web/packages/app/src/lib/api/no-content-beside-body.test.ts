import { describe, expect, it } from "vitest";
import {
  ProfileActivationsClient,
  TransmitterStatusClient,
} from "@nocturne/api-client";

const answering = (body: string) => ({
  fetch: async () =>
    new Response(body, {
      status: 200,
      headers: { "content-type": "application/json" },
    }),
});

describe("the transmitter status through the generated client", () => {
  const client = (body: string) =>
    new TransmitterStatusClient("http://api.test", answering(body));

  it.each(['{"status":null}', "{}"])(
    "answers no status as an empty status, not an error: %s",
    async (body) => {
      const answer = await client(body).getTransmitterStatus();

      expect(answer.status ?? null).toBeNull();
    }
  );

  it("answers the status it holds", async () => {
    const answer = await client(
      JSON.stringify({ status: { device: "G6 Transmitter", days: 97 } })
    ).getTransmitterStatus();

    expect(answer.status?.device).toBe("G6 Transmitter");
    expect(answer.status?.days).toBe(97);
  });
});

describe("the active profile activation through the generated client", () => {
  const client = (body: string) =>
    new ProfileActivationsClient("http://api.test", answering(body));

  it.each(['{"activation":null}', "{}"])(
    "answers no activation as an empty activation, not an error: %s",
    async (body) => {
      const answer = await client(body).getActiveActivation();

      expect(answer.activation ?? null).toBeNull();
    }
  );

  it("answers the activation it holds", async () => {
    const id = "0197d0a2-0000-7000-8000-000000000001";

    const answer = await client(
      JSON.stringify({
        activation: { id, baseProfileName: "Default", percentage: 110 },
      })
    ).getActiveActivation();

    expect(answer.activation?.id).toBe(id);
    expect(answer.activation?.percentage).toBe(110);
  });
});
