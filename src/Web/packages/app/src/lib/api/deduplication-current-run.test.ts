import { describe, expect, it } from "vitest";
import {
  DeduplicationClient,
  DeduplicationJobState,
} from "@nocturne/api-client";

const answering = (body: string, status = 200) =>
  new DeduplicationClient("http://api.test", {
    fetch: async () =>
      new Response(body, {
        status,
        headers: { "content-type": "application/json" },
      }),
  });

describe("the current deduplication run through the generated client", () => {
  it.each(['{"run":null}', "{}"])(
    "answers no run as an empty run, not an error: %s",
    async (body) => {
      const answer = await answering(body).getCurrentJobStatus();

      expect(answer.run ?? null).toBeNull();
    }
  );

  it("answers the run it holds", async () => {
    const run = {
      jobId: "0197d0a2-0000-7000-8000-000000000001",
      state: DeduplicationJobState.Running,
    };

    const answer = await answering(
      JSON.stringify({ run })
    ).getCurrentJobStatus();

    expect(answer.run?.jobId).toBe(run.jobId);
    expect(answer.run?.state).toBe(DeduplicationJobState.Running);
  });
});
