import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import {
  MigrationFailureCause,
  MigrationJobState,
  MigrationSkipCause,
  MigrationMode,
  MigrationPhase,
  PatientRelationship,
} from "#lib/api/index.js";
import type { MigrationJobInfo, MigrationJobStatus } from "#lib/api/index.js";

let status: MigrationJobStatus;
let history: MigrationJobInfo[] = [];
let statusUnreachable = false;
const statusSpy = vi.fn();

// The factory is hoisted above every declaration here, so it may only reach the bindings
// below from inside the functions it returns.
vi.mock("#lib/api/generated/migrations.generated.remote.js", () => ({
  getStatus: (jobId: string) => {
    statusSpy(jobId);
    return createQueryResource(() =>
      statusUnreachable ? Promise.reject(new Error("unreachable")) : Promise.resolve(status)
    );
  },
  getHistory: () => createQueryResource(() => Promise.resolve(history)),
}));

import ImportProgress from "./ImportProgress.svelte";
import { patientVoice } from "#lib/onboarding/patient-voice.svelte.js";
import { createQueryResource } from "#lib/test-stubs/remote-resource.js";

const voice = patientVoice({ relationship: PatientRelationship.Self });

describe("ImportProgress", () => {
  beforeEach(() => {
    statusSpy.mockClear();
    history = [];
    statusUnreachable = false;
  });

  // A run that imported some collections and was refused others still ends Completed — there is
  // no partial state — so the server's summary is the only thing standing between the wizard and
  // presenting a half-finished import as a clean one.
  it("says so when a completed run imported only part of the data", async () => {
    status = {
      state: MigrationJobState.Completed,
      progressPercentage: 100,
      hasFailures: true,
      hasUnimportedCollections: true,
      collectionProgress: {},
    };

    await render(ImportProgress, { voice, jobId: "job-1", onComplete: () => {} });

    await expect
      .element(
        page.getByText("Some collections were not imported. Start the import again to retry them.")
      )
      .toBeVisible();
  });

  // A read-only API secret cannot list sign-ins, which is how most Nightscout sites are set up.
  // The wizard says so, but colouring it as a warning would alarm almost everyone who imports.
  it("reports a skipped collection without the warning colour", async () => {
    status = {
      state: MigrationJobState.Completed,
      progressPercentage: 100,
      hasUnimportedCollections: true,
      collectionProgress: {
        subjects: {
          collectionName: "subjects",
          isComplete: true,
          skipCause: MigrationSkipCause.NeedsAdminSecret,
        },
      },
    };

    await render(ImportProgress, { voice, jobId: "job-3", onComplete: () => {} });

    const summary = page.getByText("Some collections were skipped.");
    await expect.element(summary).toBeVisible();
    await expect.element(summary).not.toHaveClass("text-warning");
  });

  it("colours the summary as a warning when a collection actually failed", async () => {
    status = {
      state: MigrationJobState.Completed,
      progressPercentage: 100,
      hasFailures: true,
      hasUnimportedCollections: true,
      collectionProgress: {
        treatments: {
          collectionName: "treatments",
          isComplete: true,
          failureCause: MigrationFailureCause.Status,
        },
      },
    };

    await render(ImportProgress, { voice, jobId: "job-4", onComplete: () => {} });

    await expect
      .element(page.getByText(/Some collections were not imported/))
      .toHaveClass("text-warning");
    await expect.element(page.getByTestId("import-progress")).toHaveClass("bg-warning/20");
  });

  it("says nothing extra when every collection imported", async () => {
    status = {
      state: MigrationJobState.Completed,
      progressPercentage: 100,
      hasUnimportedCollections: false,
      collectionProgress: {},
    };

    await render(ImportProgress, { voice, jobId: "job-2", onComplete: () => {} });

    await expect.element(page.getByText(/Some collections/)).not.toBeInTheDocument();
    await expect.element(page.getByTestId("import-progress")).toHaveClass("bg-primary/20");
  });

  it("shows a finished run that another browser started", async () => {
    history = [
      {
        id: "other-browser",
        mode: MigrationMode.Api,
        createdAt: "2025-11-02T00:00:00Z",
        state: MigrationJobState.Completed,
        completedAt: "2025-11-02T00:04:00Z",
      },
    ];
    status = {
      state: MigrationJobState.Completed,
      progressPercentage: 100,
      collectionProgress: {},
    };

    await render(ImportProgress, { voice, onComplete: () => {} });

    await expect.element(page.getByText("100%")).toBeVisible();
    expect(statusSpy).toHaveBeenCalledWith("other-browser");
  });

  it("gives the reason of the last import when that one stopped", async () => {
    history = [{ id: "failed-job", state: MigrationJobState.Failed }];
    status = { state: MigrationJobState.Failed, collectionProgress: {} };

    await render(ImportProgress, { voice, retryHere: true, onComplete: () => {} });

    await expect
      .element(page.getByText("The import stopped before it finished. Select Try again."))
      .toBeVisible();
    expect(statusSpy).toHaveBeenCalledWith("failed-job");
  });

  it("gives the refusal of a new start, not the import that stopped before it", async () => {
    history = [{ id: "failed-job", state: MigrationJobState.Failed }];

    await render(ImportProgress, { voice, startError: "Refused.", onComplete: () => {} });

    await expect.element(page.getByText("Refused.", { exact: true })).toBeVisible();
    expect(statusSpy).not.toHaveBeenCalled();
  });

  // Someone who deleted a stretch of readings and re-imports it gets none of them back. The lane
  // has to say so beside the count, or the import reads as having restored them.
  it("shows the records a collection skipped beside its count", async () => {
    status = {
      state: MigrationJobState.Completed,
      progressPercentage: 100,
      collectionProgress: {
        entries: {
          collectionName: "entries",
          isComplete: true,
          totalDocuments: 4210,
          documentsMigrated: 4207,
          documentsSkippedUnsupported: 1,
          documentsSkippedEmptyDose: 2,
          dosesNotTaken: 5,
          documentsSkippedUndated: 3,
          recordsSkippedDeleted: 412,
        },
      },
    };

    await render(ImportProgress, { voice, jobId: "job-5", onComplete: () => {} });

    await expect.element(page.getByText(/412 records were not added again/)).toBeVisible();
    await expect
      .element(page.getByText(/1 record was not added because Nocturne does not store/))
      .toBeVisible();
    await expect.element(page.getByText(/2 doses were not added/)).toBeVisible();
    await expect.element(page.getByText(/5 doses were left out/)).toBeVisible();
    await expect
      .element(page.getByText(/3 records were not added because they have no date/))
      .toBeVisible();
  });

  // A collection whose every document was dealt with is finished even when some were of a kind
  // Nocturne does not store; the lane must not stall short of complete.
  it("shows the server's percentage for a lane rather than stored over total", async () => {
    status = {
      state: MigrationJobState.Running,
      progressPercentage: 50,
      collectionProgress: {
        entries: {
          collectionName: "entries",
          isComplete: false,
          totalDocuments: 10,
          documentsMigrated: 4,
          documentsSkippedUnsupported: 3,
          progressPercentage: 70,
        },
      },
    };

    await render(ImportProgress, { voice, jobId: "job-6", onComplete: () => {} });

    await expect.element(page.getByText("70%", { exact: true })).toBeVisible();
  });

  // The server marks a failed or skipped collection complete, meaning nothing more will be tried.
  it("shows a failed collection with its reason, not as complete", async () => {
    status = {
      state: MigrationJobState.Completed,
      progressPercentage: 100,
      hasFailures: true,
      collectionProgress: {
        entries: {
          collectionName: "entries",
          isComplete: true,
          totalDocuments: 3,
          documentsMigrated: 3,
        },
        treatments: {
          collectionName: "treatments",
          isComplete: true,
          failureCause: MigrationFailureCause.Status,
          ...({
            failureReason: "Could not connect to mongodb://owner:hunter2@db.example/ns",
          } as object),
        },
      },
    };

    await render(ImportProgress, { voice, jobId: "job-7", onComplete: () => {} });

    const failed = page.getByTestId("collection-lane-treatments");
    await expect
      .element(
        failed.getByText(
          "Nightscout answered with an error for this data. Start the import again later."
        )
      )
      .toBeVisible();
    await expect.element(page.getByText(/hunter2/)).not.toBeInTheDocument();
    await expect.element(failed.getByLabelText("Failed")).toBeVisible();
    await expect.element(failed.getByLabelText("Complete")).not.toBeInTheDocument();
    await expect
      .element(page.getByTestId("collection-lane-entries").getByLabelText("Complete"))
      .toBeVisible();
  });

  it("shows a skipped collection as skipped, with its reason", async () => {
    status = {
      state: MigrationJobState.Completed,
      progressPercentage: 100,
      collectionProgress: {
        subjects: {
          collectionName: "subjects",
          isComplete: true,
          skipCause: MigrationSkipCause.NeedsAdminSecret,
        },
      },
    };

    await render(ImportProgress, { voice, jobId: "job-8", onComplete: () => {} });

    const lane = page.getByTestId("collection-lane-subjects");
    await expect.element(lane.getByText("Access tokens", { exact: true })).toBeVisible();
    await expect.element(lane.getByText("skipped", { exact: true })).toBeVisible();
    await expect.element(lane.getByText(/use an admin API secret/)).toBeVisible();
    await expect.element(lane.getByLabelText("Complete")).not.toBeInTheDocument();
  });

  it("says how many records of a collection could not be imported", async () => {
    status = {
      state: MigrationJobState.Completed,
      progressPercentage: 100,
      collectionProgress: {
        entries: {
          collectionName: "entries",
          isComplete: true,
          totalDocuments: 10,
          documentsMigrated: 8,
          documentsFailed: 2,
        },
      },
    };

    await render(ImportProgress, { voice, jobId: "job-9", onComplete: () => {} });

    await expect.element(page.getByText("2 records could not be imported.")).toBeVisible();
  });

  // A source that gives no count has no total to measure against until the pull ends.
  it("shows no percentage for a collection in flight that has no total", async () => {
    status = {
      state: MigrationJobState.Running,
      progressPercentage: 0,
      phase: MigrationPhase.Importing,
      currentCollection: "entries",
      collectionProgress: {
        entries: {
          collectionName: "entries",
          isComplete: false,
          totalDocuments: 0,
          documentsMigrated: 12400,
          progressPercentage: 0,
        },
      },
    };

    await render(ImportProgress, { voice, jobId: "job-10", onComplete: () => {} });

    const lane = page.getByTestId("collection-lane-entries");
    await expect.element(lane.getByText("12,400 records")).toBeVisible();
    await expect.element(lane.getByLabelText("In progress")).toBeVisible();
    await expect.element(lane.getByText("0%")).not.toBeInTheDocument();
  });

  it.each([
    [0, 1, undefined, "1 record", "1 record imported"],
    [1, 1, undefined, "1 / 1 record", "1 record imported"],
    [0, 1, "00:03:00", "1 record", /remaining · 1 record$/],
    [2, 2, "00:03:00", "2 / 2 records", /remaining · 2 records$/],
  ])(
    "counts the records of an import: total %i, copied %i, time remaining %s",
    async (totalDocuments, documentsMigrated, estimatedTimeRemaining, inLane, inHeader) => {
      status = {
        state: MigrationJobState.Running,
        progressPercentage: 40,
        phase: MigrationPhase.Importing,
        currentCollection: "entries",
        estimatedTimeRemaining,
        collectionProgress: {
          entries: {
            collectionName: "entries",
            isComplete: false,
            totalDocuments,
            documentsMigrated,
            progressPercentage: 0,
          },
        },
      };

      await render(ImportProgress, { voice, jobId: "job-10", onComplete: () => {} });

      const lane = page.getByTestId("collection-lane-entries");
      await expect.element(lane.getByText(inLane, { exact: true })).toBeVisible();
      await expect.element(page.getByText(inHeader)).toBeVisible();
    }
  );

  it.each([
    ["00:03:00", "About 3m remaining"],
    ["1.02:03:04", "About 26h 3m remaining"],
    ["00:00:20.5000000", "Less than 1 minute remaining"],
  ])("words the time remaining %s", async (estimatedTimeRemaining, expected) => {
    status = {
      state: MigrationJobState.Running,
      progressPercentage: 40,
      phase: MigrationPhase.Importing,
      estimatedTimeRemaining,
      collectionProgress: {},
    };

    await render(ImportProgress, {
      voice,
      jobId: `job-eta-${estimatedTimeRemaining}`,
      onComplete: () => {},
    });

    await expect.element(page.getByText(expected)).toBeVisible();
  });

  it("says what the run is doing before it has a collection to show", async () => {
    status = {
      state: MigrationJobState.Running,
      progressPercentage: 0,
      phase: MigrationPhase.Counting,
      collectionProgress: {},
    };

    await render(ImportProgress, { voice, jobId: "job-11", onComplete: () => {} });

    await expect.element(page.getByText("Counting the records in Nightscout")).toBeVisible();
  });

  describe("a run that stopped", () => {
    const SECRET =
      "Nightscout refused access to this data. Check the API secret and start the import again.";
    const UNREACHABLE =
      "Nocturne could not reach Nightscout. Check the address, or start the import again later.";
    const connect = () => page.getByRole("button", { name: /Check the Nightscout address/ });

    const stopped = (
      state: MigrationJobState,
      failureCause?: MigrationFailureCause,
      documentsMigrated = 0
    ): MigrationJobStatus => ({
      state,
      progressPercentage: 10,
      hasFailures: true,
      collectionProgress: {
        entries: { collectionName: "entries", documentsMigrated, isComplete: true, failureCause },
      },
      // A server of an earlier build may still send the text of the failure.
      ...({ errorMessage: "Could not connect to mongodb://owner:hunter2@db.example/ns" } as object),
    });

    // In setup, "Try again" is a button of the wizard. Elsewhere there is none to name.
    it.each([
      [
        "a reason",
        MigrationFailureCause.PartialAccess,
        /did not allow this API secret/,
        null,
        false,
      ],
      [
        "an address of a site that is not Nightscout",
        MigrationFailureCause.Internal,
        /^Nocturne could not use the answer from Nightscout. Check the address/,
        null,
        true,
      ],
      ["a refused secret", MigrationFailureCause.ApiSecretRejected, SECRET, null, true],
      ["an address with no answer", MigrationFailureCause.Unreachable, UNREACHABLE, null, true],
      [
        "an address that is not allowed",
        MigrationFailureCause.NotSent,
        /address is not allowed. Check the URL/,
        null,
        true,
      ],
      [
        "no reason",
        undefined,
        "The import stopped before it finished. Select Try again.",
        "The import stopped before it finished. Start it again.",
        false,
      ],
      [
        "a reason that an old run did not keep",
        MigrationFailureCause.Unknown,
        "The import stopped before it finished. Select Try again.",
        "The import stopped before it finished. Start it again.",
        false,
      ],
    ] as const)(
      "says why with %s, in setup and outside it",
      async (_, cause, inside, outside, source) => {
        for (const [retryHere, atTheCount] of [
          [true, false],
          [false, false],
          [true, true],
          [false, true],
        ]) {
          status = stopped(MigrationJobState.Failed, cause);
          // A run that fails at the count has reached no collection.
          if (atTheCount) status = { ...status, failureCause: cause, collectionProgress: {} };
          const view = await render(ImportProgress, {
            voice,
            jobId: "job-stopped",
            retryHere,
            onChangeSource: retryHere ? () => {} : undefined,
            onComplete: () => {},
          });

          await expect
            .element(page.getByText(retryHere ? inside : (outside ?? inside)))
            .toBeVisible();
          await expect.element(page.getByText(/hunter2|Settings/)).not.toBeInTheDocument();
          await expect.element(page.getByTestId("copying")).not.toBeInTheDocument();
          if (!retryHere) await expect.element(page.getByText(/Try again/)).not.toBeInTheDocument();
          expect(connect().elements()).toHaveLength(retryHere && source ? 1 : 0);
          await view.unmount();
        }
      }
    );

    it.each([
      [true, "The import stopped because the server restarted. Select Try again."],
      [false, "The import stopped because the server restarted. Start it again."],
    ])("says that the server restarted (in setup: %s)", async (retryHere, expected) => {
      status = stopped(MigrationJobState.Interrupted, undefined, 5);

      await render(ImportProgress, {
        voice,
        jobId: "job-interrupted",
        retryHere,
        onChangeSource: () => {},
        onComplete: () => {},
      });

      await expect.element(page.getByText(expected)).toBeVisible();
      await expect.element(page.getByTestId("copying")).not.toBeInTheDocument();
      await expect.element(page.getByTestId("import-progress")).toHaveClass("bg-warning/20");
      expect(connect().elements()).toHaveLength(0);
    });

    it("does not ask for the address when Nightscout sent some of the data", async () => {
      status = stopped(MigrationJobState.Failed, MigrationFailureCause.Internal, 5);

      await render(ImportProgress, {
        voice,
        jobId: "job-part",
        onChangeSource: () => {},
        onComplete: () => {},
      });

      await expect.element(page.getByText(/could not save this data/).first()).toBeVisible();
      expect(connect().elements()).toHaveLength(0);
    });

    it("says that a person canceled it", async () => {
      status = stopped(MigrationJobState.Cancelled);

      await render(ImportProgress, { voice, jobId: "job-canceled", onComplete: () => {} });

      await expect.element(page.getByText("The import was canceled.")).toBeVisible();
    });

    it("names what ended the run before what one collection met", async () => {
      status = stopped(MigrationJobState.Failed, MigrationFailureCause.Internal);
      status.collectionProgress!.treatments = {
        collectionName: "treatments",
        failureCause: MigrationFailureCause.ApiSecretRejected,
      };

      await render(ImportProgress, { voice, jobId: "job-two-causes", onComplete: () => {} });

      await expect.element(page.getByText(SECRET)).toBeVisible();
    });

    it("reads the reason out, from a region that was there before it", async () => {
      statusUnreachable = true;
      status = stopped(MigrationJobState.Failed, MigrationFailureCause.ApiSecretRejected);
      await render(ImportProgress, { voice, jobId: "job-secret", onComplete: () => {} });
      const region = page.getByRole("status").element();
      expect(region).toBeEmptyDOMElement();

      statusUnreachable = false;

      await expect.element(page.getByText(SECRET)).toBeVisible();
      expect(region).toHaveTextContent(SECRET);
    });

    it("shows the reason in normal text with its icon on a phone", async () => {
      await page.viewport(390, 800);
      status = stopped(MigrationJobState.Failed, MigrationFailureCause.ApiSecretRejected);
      await render(ImportProgress, { voice, jobId: "job-secret", onComplete: () => {} });

      await expect.element(page.getByText(SECRET)).toHaveClass("text-base", "text-foreground");
      expect(page.getByRole("status").element().querySelector("svg")).toBeVisible();
      await page.viewport(1280, 900);
    });

    it("goes to the Nightscout step from its button", async () => {
      status = stopped(MigrationJobState.Failed, MigrationFailureCause.ApiSecretRejected);
      const onChangeSource = vi.fn();
      await render(ImportProgress, {
        voice,
        jobId: "job-secret",
        retryHere: true,
        onChangeSource,
        onComplete: () => {},
      });

      await connect().click();

      expect(onChangeSource).toHaveBeenCalledOnce();
    });
  });

  it("says once that an import found running still runs, and no copying before a stopped one is read", async () => {
    status = { state: MigrationJobState.Running, progressPercentage: 40, collectionProgress: {} };
    const view = await render(ImportProgress, {
      voice,
      jobId: "job-running",
      found: "running",
      onComplete: () => {},
    });
    await expect
      .element(page.getByTestId("copying"))
      .toMatchTextContent(/^The import from Nightscout is still running\./);
    await view.unmount();

    statusUnreachable = true;
    await render(ImportProgress, {
      voice,
      jobId: "job-stopped",
      found: "stopped",
      onComplete: () => {},
    });
    await expect.element(page.getByTestId("import-progress")).toBeVisible();
    await expect.element(page.getByTestId("copying")).not.toBeInTheDocument();
  });

  // The summary of what failed has to stay up until it is read; Finish has no way back to it.
  it("does not move on by itself from a run that completed with a failed collection", async () => {
    status = { state: MigrationJobState.Running, progressPercentage: 99, collectionProgress: {} };
    const onComplete = vi.fn();
    const onSettled = vi.fn();

    await render(ImportProgress, { voice, jobId: "job-12", onSettled, onComplete });
    await expect.poll(() => statusSpy.mock.calls.length).toBeGreaterThan(0);
    status = {
      state: MigrationJobState.Completed,
      progressPercentage: 100,
      hasFailures: true,
      hasUnimportedCollections: true,
      collectionProgress: {},
    };

    await expect.poll(() => onSettled.mock.calls.length, { timeout: 10000 }).toBe(1);
    await new Promise((resolve) => setTimeout(resolve, 5000));
    expect(onComplete).not.toHaveBeenCalled();
  }, 20000);

  it("moves on by itself from a run that completed in full", async () => {
    status = { state: MigrationJobState.Running, progressPercentage: 99, collectionProgress: {} };
    const onComplete = vi.fn();

    await render(ImportProgress, { voice, jobId: "job-13", onComplete });
    await expect.poll(() => statusSpy.mock.calls.length).toBeGreaterThan(0);
    status = {
      state: MigrationJobState.Completed,
      progressPercentage: 100,
      collectionProgress: {},
    };

    await expect.poll(() => onComplete.mock.calls.length, { timeout: 15000 }).toBe(1);
  }, 20000);

  // Finish states what the import achieved, so the wizard has to learn how it ended.
  it.each([
    ["complete", MigrationJobState.Completed, false],
    ["partial", MigrationJobState.Completed, true],
    ["nothing", MigrationJobState.Completed, true],
    ["failed", MigrationJobState.Failed, true],
  ] as const)("reports a %s run and stops blocking", async (expected, state, hasFailures) => {
    const documentsMigrated = expected === "nothing" ? 0 : 3;
    const collectionProgress = { entries: { collectionName: "entries", documentsMigrated } };
    status = { state, progressPercentage: 100, hasFailures, collectionProgress };
    const onResult = vi.fn();
    const onSettled = vi.fn();

    await render(ImportProgress, {
      voice,
      jobId: `job-${expected}`,
      onResult,
      onSettled,
      onComplete: () => {},
    });

    await expect.poll(() => onResult.mock.calls).toEqual([[expected]]);
    expect(onSettled).toHaveBeenCalledOnce();
  });

  it("reports a live run as running and keeps blocking", async () => {
    status = { state: MigrationJobState.Running, progressPercentage: 20, collectionProgress: {} };
    const onResult = vi.fn();
    const onSettled = vi.fn();

    await render(ImportProgress, {
      voice,
      jobId: "job-live",
      onResult,
      onSettled,
      onComplete: () => {},
    });

    await expect.poll(() => onResult.mock.calls).toEqual([["running"]]);
    expect(onSettled).not.toHaveBeenCalled();
  });

  // The older history can take hours. Once the recent data is in, the step stops watching and
  // hands the run to the app.
  it("hands a live run over once its recent data is in", async () => {
    status = {
      state: MigrationJobState.Running,
      progressPercentage: 12,
      recentDataReady: true,
      collectionProgress: {},
    };
    const onResult = vi.fn();
    const onSettled = vi.fn();
    const onRecentReady = vi.fn();

    await render(ImportProgress, {
      voice,
      jobId: "job-recent",
      onResult,
      onSettled,
      onRecentReady,
      onComplete: () => {},
    });

    await expect.poll(() => onRecentReady.mock.calls).toEqual([["job-recent"]]);
    expect(onResult.mock.calls).toEqual([["running"], ["background"]]);
    expect(onSettled).toHaveBeenCalledTimes(1);
    expect(statusSpy).toHaveBeenCalledTimes(1);
  });

  it("keeps watching a live run whose recent data is not in yet", async () => {
    status = {
      state: MigrationJobState.Running,
      progressPercentage: 3,
      recentDataReady: false,
      collectionProgress: {},
    };
    const onRecentReady = vi.fn();
    const onSettled = vi.fn();

    await render(ImportProgress, {
      voice,
      jobId: "job-early",
      onSettled,
      onRecentReady,
      onComplete: () => {},
    });

    await expect.poll(() => statusSpy.mock.calls.length).toBeGreaterThan(0);
    expect(onRecentReady).not.toHaveBeenCalled();
    expect(onSettled).not.toHaveBeenCalled();
  });

  it("stops blocking when there is no run to follow", async () => {
    const onSettled = vi.fn();

    await render(ImportProgress, { voice, onSettled, onComplete: () => {} });

    await expect.poll(() => onSettled.mock.calls.length).toBe(1);
    await expect.element(page.getByText(/No import from Nightscout is running/)).toBeVisible();
    await expect.element(page.getByText(/Nocturne is copying/)).not.toBeInTheDocument();
    await expect.element(page.getByText(/records imported/)).not.toBeInTheDocument();
  });

  it("says why no run could be started instead of showing an empty import", async () => {
    await render(ImportProgress, {
      voice,
      startError: "Your Nightscout site refused the request.",
      onComplete: () => {},
    });

    await expect
      .element(
        page.getByText(
          "We could not start the import from Nightscout. You can continue and run it later from Settings."
        )
      )
      .toBeVisible();
    await expect
      .element(page.getByText("Your Nightscout site refused the request.", { exact: true }))
      .toBeVisible();
    await expect.element(page.getByText(/records imported/)).not.toBeInTheDocument();
  });

  it("stops blocking once status polling is lost, reporting the run as possibly still running", async () => {
    statusUnreachable = true;
    const onResult = vi.fn();
    const onSettled = vi.fn();

    await render(ImportProgress, {
      voice,
      jobId: "job-lost",
      onResult,
      onSettled,
      onComplete: () => {},
    });

    await expect.poll(() => onSettled.mock.calls.length, { timeout: 15000 }).toBe(1);
    expect(onResult.mock.calls).toEqual([["running"]]);
    await expect.element(page.getByText(/It may still be running. Check Settings/)).toBeVisible();
  }, 20000);

  it("says that a stopped import stopped, also when its status cannot be read", async () => {
    statusUnreachable = true;
    const onResult = vi.fn();

    await render(ImportProgress, {
      voice,
      jobId: "job-stopped",
      found: "stopped",
      retryHere: true,
      onResult,
      onComplete: () => {},
    });

    await expect
      .element(page.getByText("The import stopped before it finished. Select Try again."), {
        timeout: 15000,
      })
      .toBeVisible();
    expect(onResult.mock.calls).toEqual([["failed"]]);
  }, 20000);
});
