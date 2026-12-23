import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { flushSync } from "svelte";
import { render } from "vitest-browser-svelte";
import { page as browserPage } from "vitest/browser";
import sodium from "libsodium-wrappers";
import { page } from "$app/state";
import {
  AppBuildLinkState,
  AppBuildRepositoryProblem,
  AppBuildJobState,
  AppBuildRunState,
  BuildInputKind,
  type AppBuildLinkStatus,
  type AppBuildRun,
  type AppBuildRunDetails,
  type AppBuildsStatus,
  type BuildTarget,
} from "#lib/api/index.js";
import { appBuildsMocks } from "#lib/test-stubs/app-builds.js";
import { afterNavigateCallbacks } from "#lib/test-stubs/app-navigation.js";
import {
  createQueryResource,
  pendingQuery,
  remoteQuery,
  remoteQueryError,
} from "#lib/test-stubs/remote-resource.js";
import { reactiveFields } from "#lib/test-stubs/reactive-fields.svelte.js";

import AppBuildsPage from "./app-builds-page.svelte";
import BuildRuns from "./BuildRuns.svelte";

vi.mock(
  "#lib/api/generated/appBuilds.generated.remote.js",
  () => import("#lib/test-stubs/app-builds.js")
);

const AAPS: BuildTarget = {
  id: "aaps",
  templateOwner: "nightscout",
  templateName: "aaps-builder",
  suggestedRepositoryName: "my-aaps",
  workflowFile: "build.yml",
  inputs: [
    {
      name: "version",
      kind: BuildInputKind.Text,
      default: "latest",
      options: [],
    },
    {
      name: "variant",
      kind: BuildInputKind.Choice,
      default: "fullRelease",
      options: ["fullRelease", "aapsclientRelease"],
    },
  ],
  secrets: [{ name: "KEYSTORE_SET", required: true }],
};

function link(
  state: AppBuildLinkState,
  overrides: Partial<AppBuildLinkStatus> = {}
): AppBuildLinkStatus {
  return {
    targetId: "aaps",
    state,
    accountLogin: "octo",
    repositoryFullName:
      state === AppBuildLinkState.RepositoryNotChosen ? undefined : "octo/my-aaps",
    repositoryUrl:
      state === AppBuildLinkState.RepositoryNotChosen
        ? undefined
        : "https://github.com/octo/my-aaps",
    linkedAt: "2026-11-01T10:00:00Z",
    linkedByCaller: true,
    ...overrides,
  };
}

function showStatus(status: AppBuildsStatus) {
  appBuildsMocks.status.mockReturnValue(remoteQuery(() => status));
}

const linked = (l: AppBuildLinkStatus) =>
  showStatus({ configured: true, targets: [AAPS], links: [l] });

function run(
  id: number,
  state: AppBuildRunState,
  title = `AAPS latest fullRelease ${id}`
): AppBuildRun {
  return {
    id,
    runNumber: id,
    title,
    state,
    createdAt: "2026-11-15T09:00:00Z",
    updatedAt: "2026-11-15T09:05:00Z",
    htmlUrl: `https://github.com/octo/my-aaps/actions/runs/${id}`,
  };
}

/**
 * The details of a finished AAPS Builder run: two jobs, a skipped step, a phone APK and an expired
 * watch APK.
 */
function details(of: AppBuildRun, overrides: Partial<AppBuildRunDetails> = {}): AppBuildRunDetails {
  const runUrl = `https://github.com/octo/my-aaps/actions/runs/${of.id}`;
  return {
    run: of,
    jobs: [
      {
        id: 500,
        name: "AAPS / Check",
        state: AppBuildJobState.Succeeded,
        startedAt: "2026-11-15T09:00:10Z",
        completedAt: "2026-11-15T09:00:40Z",
        htmlUrl: `${runUrl}/job/500`,
        steps: [{ number: 1, name: "Check the signing key", state: AppBuildJobState.Succeeded }],
      },
      {
        id: 501,
        name: "AAPS / Build AAPS 4.0.1",
        state: AppBuildJobState.Succeeded,
        startedAt: "2026-11-15T09:01:00Z",
        completedAt: "2026-11-15T09:20:00Z",
        htmlUrl: `${runUrl}/job/501`,
        steps: [
          { number: 1, name: "Build APKs", state: AppBuildJobState.Succeeded },
          {
            number: 2,
            name: "Upload phone APK (download it from this page)",
            state: AppBuildJobState.Succeeded,
          },
          { number: 3, name: "Upload APKs to Google Drive", state: AppBuildJobState.Skipped },
        ],
      },
    ],
    artifacts: [
      {
        id: 9001,
        name: "aaps-4.0.1.apk",
        sizeInBytes: 154_658_755,
        expired: false,
        createdAt: "2026-11-15T09:19:00Z",
        expiresAt: "2026-11-29T09:19:00Z",
        downloadUrl: `${runUrl}/artifacts/9001`,
      },
      {
        id: 9002,
        name: "aaps-wear-4.0.1.apk",
        sizeInBytes: 58_786_602,
        expired: true,
        createdAt: "2026-11-15T09:19:30Z",
        expiresAt: "2026-11-29T09:19:30Z",
      },
    ],
    ...overrides,
  };
}

const button = (name: string) => browserPage.getByRole("button", { name, exact: true });

/** A refusal as SvelteKit hands a remote command's `error(status, code)` to the browser. */
const refused = (status: number, code: string) => ({
  status,
  body: { message: code },
});

describe("App builds page", () => {
  beforeEach(() => {
    vi.resetAllMocks();
    page.data.effectivePermissions = ["*"];
    appBuildsMocks.runs.mockReturnValue(remoteQuery(() => []));
    appBuildsMocks.run.mockReturnValue(pendingQuery());
    appBuildsMocks.repositories.mockReturnValue(remoteQuery(() => []));
  });

  afterEach(() => {
    delete page.data.effectivePermissions;
  });

  it("says the server has no GitHub app and links the operator docs, and nothing else", async () => {
    showStatus({ configured: false, targets: [AAPS], links: [] });
    await render(AppBuildsPage);

    await expect
      .element(browserPage.getByText("This Nocturne server has no GitHub app for app builds."))
      .toBeVisible();
    await expect
      .element(
        browserPage.getByRole("link", {
          name: "How the server operator configures app builds",
        })
      )
      .toHaveAttribute("href", expect.stringContaining("/docs/configuration/github-build-app"));
    await expect.element(button("Connect a repository")).not.toBeInTheDocument();
  });

  it("explains who owns what and gives the two steps when nothing is linked", async () => {
    showStatus({ configured: true, targets: [AAPS], links: [] });
    appBuildsMocks.begin.mockResolvedValue({
      createRepositoryUrl: "https://github.com/new?template_owner=nightscout",
      installUrl: "https://github.com/apps/nocturne/installations/new?state=s",
    });
    await render(AppBuildsPage);

    await expect
      .element(
        browserPage.getByText("The Nocturne server does not receive the key or its passwords.")
      )
      .toBeVisible();
    await button("Connect a repository").click();

    await expect
      .element(browserPage.getByRole("link", { name: "Make the repository" }))
      .toHaveAttribute("href", "https://github.com/new?template_owner=nightscout");
    await expect
      .element(browserPage.getByRole("link", { name: "Connect the repository" }))
      .toHaveAttribute("href", "https://github.com/apps/nocturne/installations/new?state=s");
    expect(appBuildsMocks.begin).toHaveBeenCalledWith("aaps");
  });

  it("lets the linker pick a repository when none is chosen", async () => {
    linked(link(AppBuildLinkState.RepositoryNotChosen));
    appBuildsMocks.repositories.mockReturnValue(
      remoteQuery(() => [{ fullName: "octo/my-aaps", isPrivate: true }])
    );
    await render(AppBuildsPage);

    await expect.element(button("Use this repository")).toBeDisabled();
    await expect.element(browserPage.getByText("Select a repository").first()).toBeVisible();
    expect(appBuildsMocks.repositories).toHaveBeenCalledWith("aaps");
  });

  it("shows each repository problem and offers to connect again", async () => {
    linked(
      link(AppBuildLinkState.Invalid, {
        validation: {
          problems: [AppBuildRepositoryProblem.NotPrivate, AppBuildRepositoryProblem.WrongTemplate],
        },
      })
    );
    await render(AppBuildsPage);

    await expect
      .element(browserPage.getByText("The repository is public. Make it private on GitHub."))
      .toBeVisible();
    await expect
      .element(browserPage.getByText("was not made from the AAPS Builder template"))
      .toBeVisible();
    await expect.element(button("Connect again")).toBeVisible();
  });

  it("says why GitHub could not be read, and offers to connect again", async () => {
    linked(link(AppBuildLinkState.Unreachable, { error: "installation_gone" }));
    await render(AppBuildsPage);

    await expect
      .element(
        browserPage.getByText(
          "The Nocturne GitHub app is not installed on the repository now. Connect the repository again."
        )
      )
      .toBeVisible();
    await expect.element(button("Connect again")).toBeVisible();
  });

  it("says the linker lost the admin role, and offers to connect again", async () => {
    linked(link(AppBuildLinkState.LinkerNotAdmin));
    await render(AppBuildsPage);

    await expect.element(browserPage.getByText("is not an admin of it now")).toBeVisible();
    await expect.element(button("Connect again")).toBeVisible();
  });

  it("asks the linker for the signing key while it is missing", async () => {
    linked(link(AppBuildLinkState.SecretsMissing));
    await render(AppBuildsPage);

    await expect.element(button("Import my key")).toBeVisible();
    await expect.element(button("Make a new key")).toBeVisible();
    await expect.element(browserPage.getByText("import the key that you use now")).toBeVisible();
  });

  it("starts a build with the target's inputs and lists the runs with their GitHub pages", async () => {
    linked(link(AppBuildLinkState.Ready));
    appBuildsMocks.runs.mockReturnValue(
      remoteQuery(() => [run(7, AppBuildRunState.Succeeded, "AAPS 3.3.2 fullRelease")])
    );
    appBuildsMocks.dispatch.mockResolvedValue({
      runsUrl: "https://github.com/octo/my-aaps/actions",
    });
    await render(AppBuildsPage);

    await expect.element(browserPage.getByLabelText("AAPS version")).toHaveValue("latest");
    await expect.element(browserPage.getByText("AAPS 3.3.2 fullRelease")).toBeVisible();
    await expect.element(browserPage.getByText("Succeeded")).toBeVisible();
    await expect
      .element(browserPage.getByRole("link", { name: "Open on GitHub" }))
      .toHaveAttribute("href", "https://github.com/octo/my-aaps/actions/runs/7");
    await expect
      .element(browserPage.getByText("download the APK file from the files of the build"))
      .toBeVisible();

    await button("Start build").click();

    await expect.element(browserPage.getByText("The build started")).toBeVisible();
    expect(appBuildsMocks.dispatch).toHaveBeenCalledWith({
      targetId: "aaps",
      request: { inputs: { version: "latest", variant: "fullRelease" } },
    });
  });

  it("gives a person who did not link it no write controls, and says who can act", async () => {
    for (const state of [
      AppBuildLinkState.RepositoryNotChosen,
      AppBuildLinkState.SecretsMissing,
      AppBuildLinkState.Ready,
    ]) {
      linked(link(state, { linkedByCaller: false }));
      appBuildsMocks.runs.mockReturnValue(remoteQuery(() => [run(3, AppBuildRunState.Failed)]));
      const screen = await render(AppBuildsPage);

      await expect
        .element(
          browserPage.getByText(
            "Only the person who connected this repository can change it or start a build"
          )
        )
        .toBeVisible();
      await expect.element(button("Connect my own repository")).toBeVisible();
      await expect.element(button("Disconnect the repository")).toBeVisible();
      for (const write of [
        "Use this repository",
        "Import my key",
        "Make a new key",
        "Save the key to GitHub",
        "Start build",
      ]) {
        await expect.element(button(write)).not.toBeInTheDocument();
      }
      screen.unmount();
    }
  });

  it("disconnects and then shows where the GitHub app is removed", async () => {
    linked(link(AppBuildLinkState.Ready));
    appBuildsMocks.unlink.mockResolvedValue({
      uninstallUrl: "https://github.com/settings/installations/42",
    });
    await render(AppBuildsPage);

    await button("Disconnect the repository").click();
    await button("Disconnect").click();

    await expect
      .element(browserPage.getByRole("link", { name: "Open the GitHub app settings" }))
      .toHaveAttribute("href", "https://github.com/settings/installations/42");
    expect(appBuildsMocks.unlink).toHaveBeenCalledWith("aaps");
  });

  it("clears the callback query once shown, and drops the banner on a disconnect", async () => {
    linked(link(AppBuildLinkState.Ready));
    appBuildsMocks.unlink.mockResolvedValue({
      uninstallUrl: "https://github.com/settings/installations/42",
    });
    page.url = new URL("http://localhost/settings/app-builds?target=aaps&linked=success");
    afterNavigateCallbacks.length = 0;
    await render(AppBuildsPage, { linked: "success" });

    await expect
      .element(browserPage.getByText("The repository is connected to Nocturne."))
      .toBeVisible();
    expect(page.url.search).not.toBe("");
    for (const callback of afterNavigateCallbacks) callback({ type: "enter" });
    expect(page.url.search).toBe("");
    await expect
      .element(browserPage.getByText("The repository is connected to Nocturne."))
      .toBeVisible();

    await button("Disconnect the repository").click();
    await button("Disconnect").click();

    await expect
      .element(browserPage.getByText("The repository is connected to Nocturne."))
      .not.toBeInTheDocument();
  });

  it("lets the linker replace the signing key of a ready repository", async () => {
    linked(link(AppBuildLinkState.Ready));
    appBuildsMocks.runs.mockReturnValue(remoteQuery(() => []));
    await render(AppBuildsPage);

    await expect.element(button("Make a new key")).not.toBeInTheDocument();
    await button("Replace the signing key").click();

    await expect.element(button("Import my key")).toBeVisible();
    await expect.element(button("Make a new key")).toBeVisible();
    await button("Cancel").click();
    await expect.element(button("Import my key")).not.toBeInTheDocument();
  });

  it("does not offer Cancel while a replacement key is being saved", async () => {
    linked(link(AppBuildLinkState.Ready));
    appBuildsMocks.runs.mockReturnValue(remoteQuery(() => []));
    let release!: () => void;
    const held = new Promise<void>((resolve) => (release = resolve));
    appBuildsMocks.secretKey.mockReturnValue(
      createQueryResource(async () => {
        await held;
        await sodium.ready;
        return {
          keyId: "1",
          key: sodium.to_base64(
            sodium.crypto_box_keypair().publicKey,
            sodium.base64_variants.ORIGINAL
          ),
        };
      })
    );
    appBuildsMocks.put.mockResolvedValue({});
    await render(AppBuildsPage);

    await button("Replace the signing key").click();
    await button("Make a new key").click();
    await browserPage.getByLabelText("Password for the new key").fill("Secret#Pass1");
    await browserPage.getByLabelText("Type the password again").fill("Secret#Pass1");
    await button("Make the key").click();
    await button("Download the backup file").click();
    await button("Save the key to GitHub").click();

    await expect.element(button("Cancel")).toBeDisabled();
    release();
    await expect
      .element(browserPage.getByText("The new signing key is saved. The next build uses it."))
      .toBeVisible();
  });

  it("words a bare 403 as a permission refusal", async () => {
    linked(link(AppBuildLinkState.Ready));
    appBuildsMocks.dispatch.mockRejectedValue(refused(403, "Forbidden"));
    await render(AppBuildsPage);

    await button("Start build").click();

    await expect
      .element(
        browserPage.getByText(
          "Your Nocturne account cannot use app builds now. Sign in again. If the problem continues, ask a site owner."
        )
      )
      .toBeVisible();
  });

  it("does not offer a person who did not link it to replace the key", async () => {
    linked(link(AppBuildLinkState.Ready, { linkedByCaller: false }));
    await render(AppBuildsPage);

    await expect.element(browserPage.getByText("Recent builds").first()).toBeVisible();
    await expect.element(button("Replace the signing key")).not.toBeInTheDocument();
  });

  it("says when no repository can be chosen, and offers to connect again", async () => {
    linked(link(AppBuildLinkState.RepositoryNotChosen));
    appBuildsMocks.repositories.mockReturnValue(remoteQuery(() => []));
    await render(AppBuildsPage);

    await expect
      .element(browserPage.getByText("cannot get access to a repository that you are an admin of"))
      .toBeVisible();
    await expect.element(button("Use this repository")).not.toBeInTheDocument();
    await expect.element(button("Connect again")).toBeVisible();
  });

  it("does not render an address that is not https as a link", async () => {
    linked(link(AppBuildLinkState.Ready, { repositoryUrl: "javascript:alert(1)" }));
    appBuildsMocks.runs.mockReturnValue(
      remoteQuery(() => [
        {
          ...run(4, AppBuildRunState.Failed),
          htmlUrl: "http://github.com/octo/my-aaps/actions/runs/4",
        },
      ])
    );
    await render(AppBuildsPage);

    await expect.element(browserPage.getByText("octo/my-aaps")).toBeVisible();
    await expect
      .element(browserPage.getByRole("link", { name: "octo/my-aaps" }))
      .not.toBeInTheDocument();
    await expect
      .element(browserPage.getByRole("link", { name: "Open on GitHub" }))
      .not.toBeInTheDocument();
  });

  it("refuses connect links that are not https", async () => {
    showStatus({ configured: true, targets: [AAPS], links: [] });
    appBuildsMocks.begin.mockResolvedValue({
      createRepositoryUrl: "https://github.com/new",
      installUrl: "javascript:alert(1)",
    });
    await render(AppBuildsPage);

    await button("Connect a repository").click();

    await expect.element(browserPage.getByText("not secure")).toBeVisible();
    await expect
      .element(browserPage.getByRole("link", { name: "Connect the repository" }))
      .not.toBeInTheDocument();
  });

  it("names a target from its id, and does not offer a signing step it cannot make", async () => {
    const other: BuildTarget = {
      ...AAPS,
      id: "other",
      secrets: [{ name: "OTHER_SECRET", required: true }],
    };
    showStatus({
      configured: true,
      targets: [other],
      links: [link(AppBuildLinkState.SecretsMissing, { targetId: "other" })],
    });
    await render(AppBuildsPage);

    await expect
      .element(browserPage.getByText("This page cannot save the signing key for this app."))
      .toBeVisible();
    await expect.element(button("Make a new key")).not.toBeInTheDocument();
    await expect.element(browserPage.getByText("AAPS", { exact: true })).not.toBeInTheDocument();
  });

  it("shows the callback outcome", async () => {
    showStatus({ configured: true, targets: [AAPS], links: [] });
    const success = await render(AppBuildsPage, { linked: "success" });
    await expect
      .element(browserPage.getByText("The repository is connected to Nocturne."))
      .toBeVisible();
    success.unmount();

    const failed = await render(AppBuildsPage, { error: "authorization_denied" });
    await expect
      .element(
        browserPage.getByText(
          "GitHub did not give access. Connect again, and approve the request on GitHub."
        )
      )
      .toBeVisible();
    failed.unmount();

    await render(AppBuildsPage, { error: "something_new" });
    await expect
      .element(browserPage.getByText("Nocturne could not connect the repository. Try again."))
      .toBeVisible();
  });

  it("words a refused command from its code", async () => {
    linked(link(AppBuildLinkState.Ready));
    appBuildsMocks.dispatch.mockRejectedValue(refused(403, "linker_not_admin"));
    await render(AppBuildsPage);

    await button("Start build").click();

    await expect.element(browserPage.getByText("is not an admin of it now")).toBeVisible();
  });

  it("words a status read that failed", async () => {
    appBuildsMocks.status.mockReturnValue(remoteQueryError(refused(500, "github_unavailable")));
    await render(AppBuildsPage);

    await expect
      .element(browserPage.getByText("GitHub did not respond. Try again later."))
      .toBeVisible();
  });

  it("does not read the status for a member without the site settings permission", async () => {
    page.data.effectivePermissions = ["glucose.read"];
    await render(AppBuildsPage);

    await expect
      .element(browserPage.getByText("You must have permission to change the site settings"))
      .toBeVisible();
    expect(appBuildsMocks.status).not.toHaveBeenCalled();
  });
});

describe("Signing key step", () => {
  beforeEach(() => {
    vi.resetAllMocks();
    page.data.effectivePermissions = ["*"];
    linked(link(AppBuildLinkState.SecretsMissing));
  });

  it("sends GitHub only the sealed value and key id, and only after the backup is downloaded", async () => {
    await sodium.ready;
    const repositoryKey = sodium.crypto_box_keypair();
    appBuildsMocks.secretKey.mockReturnValue(
      createQueryResource(async () => ({
        keyId: "568250167242549743",
        key: sodium.to_base64(repositoryKey.publicKey, sodium.base64_variants.ORIGINAL),
      }))
    );
    appBuildsMocks.put.mockResolvedValue({
      configured: true,
      targets: [AAPS],
      links: [],
    });
    const password = "Secret#Pass1";
    await render(AppBuildsPage);

    await button("Make a new key").click();
    await browserPage.getByLabelText("Password for the new key").fill(password);
    await browserPage.getByLabelText("Type the password again").fill(password);
    await button("Make the key").click();

    await expect
      .element(browserPage.getByText("Nocturne cannot recover the key or its password"))
      .toBeVisible();
    await expect.element(button("Save the key to GitHub")).toBeDisabled();

    await button("Download the backup file").click();
    await expect.element(button("Save the key to GitHub")).toBeEnabled();
    await button("Save the key to GitHub").click();

    await expect.poll(() => appBuildsMocks.put.mock.calls.length).toBe(1);
    expect(appBuildsMocks.secretKey).toHaveBeenCalledWith("aaps");
    const argument = appBuildsMocks.put.mock.calls[0][0] as {
      targetId: string;
      name: string;
      request: Record<string, string>;
    };
    expect(argument.targetId).toBe("aaps");
    expect(argument.name).toBe("KEYSTORE_SET");
    expect(Object.keys(argument.request).sort()).toEqual(["encryptedValue", "keyId"]);
    expect(argument.request.keyId).toBe("568250167242549743");

    const packed = sodium.to_string(
      sodium.crypto_box_seal_open(
        sodium.from_base64(argument.request.encryptedValue, sodium.base64_variants.ORIGINAL),
        repositoryKey.publicKey,
        repositoryKey.privateKey
      )
    );
    const fields = atob(packed).split("|");
    expect(fields.slice(1)).toEqual([password, "key0", password]);

    const sent = JSON.stringify(argument);
    expect(sent).not.toContain(password);
    expect(sent).not.toContain(packed);
    expect(sent).not.toContain(fields[0].slice(0, 64));

    for (const storage of [localStorage, sessionStorage]) {
      for (let i = 0; i < storage.length; i++) {
        expect(storage.getItem(storage.key(i)!) ?? "").not.toContain(password);
      }
    }
    expect(location.href).not.toContain(password);

    appBuildsMocks.unlink.mockResolvedValue({
      uninstallUrl: "https://github.com/settings/installations/42",
    });
    await button("Disconnect the repository").click();
    await button("Disconnect").click();
    await expect.poll(() => appBuildsMocks.unlink.mock.calls.length).toBe(1);
    for (const command of [
      appBuildsMocks.begin,
      appBuildsMocks.choose,
      appBuildsMocks.dispatch,
      appBuildsMocks.unlink,
    ]) {
      const calls = JSON.stringify(command.mock.calls);
      expect(calls).not.toContain(password);
      expect(calls).not.toContain(packed);
      expect(calls).not.toContain(fields[0].slice(0, 64));
    }
  });

  it("checks an imported keystore before it can be saved", async () => {
    await render(AppBuildsPage);

    await button("Import my key").click();
    await browserPage.getByLabelText(/Keystore file/).upload(
      new File([new Uint8Array([1, 2, 3, 4])], "notes.jks", {
        type: "application/octet-stream",
      })
    );

    await expect.element(browserPage.getByText("This file is not a keystore file.")).toBeVisible();
    await expect.element(button("Save the key to GitHub")).not.toBeInTheDocument();
  });

  it("accepts an existing keystore with its password, and drops the check when a field changes", async () => {
    const { createKeystore } = await import("#lib/app-builds/keystore.js");
    const existing = await createKeystore("Existing#1");
    await render(AppBuildsPage);

    await button("Import my key").click();
    await browserPage
      .getByLabelText(/Keystore file/)
      .upload(new File([existing.bytes.slice()], "upload.p12"));
    await browserPage.getByLabelText("Keystore password", { exact: true }).fill("Wrong#Pass");
    await browserPage.getByLabelText("Key alias").fill("key0");
    await button("Check the key").click();
    await expect
      .element(browserPage.getByText("The keystore password is not correct."))
      .toBeVisible();

    await browserPage.getByLabelText("Keystore password", { exact: true }).fill("Existing#1");
    await button("Check the key").click();
    await expect
      .element(browserPage.getByText("The keystore and the passwords are correct."))
      .toBeVisible();
    await expect.element(button("Save the key to GitHub")).toBeEnabled();

    await browserPage.getByLabelText("Keystore password", { exact: true }).fill("Existing#2");
    await expect.element(button("Save the key to GitHub")).not.toBeInTheDocument();
  });
});

describe("Recent builds", () => {
  beforeEach(() => {
    vi.resetAllMocks();
    appBuildsMocks.run.mockReturnValue(pendingQuery());
  });

  const toggle = (title: string) =>
    browserPage.getByRole("button", { name: `Details ${title}`, exact: true });
  const stepsList = () => browserPage.getByRole("list", { name: "Steps", exact: true });
  const filesList = () => browserPage.getByRole("list", { name: "Files of this build" });

  /** A refusal as the generated wrapper forwards a problem that carries a code. */
  const coded = (status: number, code: string) => ({
    status,
    body: { message: "Not found", code },
  });

  /**
   * Runs `body` on fake timers and a fake clock, so a poll is counted by the clock and not by how
   * long the browser took. Nothing in `body` can wait on a real timer: read the page with
   * `elements()` after `flushSync()`.
   */
  async function onFakeTimers(body: () => Promise<void>) {
    vi.useFakeTimers({
      toFake: ["setTimeout", "clearTimeout", "setInterval", "clearInterval", "Date"],
    });
    try {
      await body();
    } finally {
      vi.useRealTimers();
    }
  }

  /** Moves the fake clock, with every read that falls due settled and its outcome rendered. */
  async function pass(ms: number) {
    await vi.advanceTimersByTimeAsync(ms);
    flushSync();
  }

  /** Lists `runs`, and answers each run's details from `detailsOf`. */
  function showRuns(
    runs: AppBuildRun[],
    detailsOf: (of: AppBuildRun) => AppBuildRunDetails = details
  ) {
    appBuildsMocks.runs.mockReturnValue(remoteQuery(() => runs));
    appBuildsMocks.run.mockImplementation(({ runId }) =>
      remoteQuery(() => detailsOf(runs.find((r) => String(r.id) === runId)!))
    );
  }

  /** Answers the details of any run as a finished run of that id. */
  function showRunDetails() {
    appBuildsMocks.run.mockImplementation(({ runId }) =>
      remoteQuery(() => details(run(Number(runId), AppBuildRunState.Succeeded)))
    );
  }

  it("shows the details of the newest run only, with its jobs and their steps", async () => {
    showRuns([
      run(9, AppBuildRunState.Succeeded, "AAPS 4.0.1 fullRelease"),
      run(8, AppBuildRunState.Failed, "AAPS 4.0.0 fullRelease"),
    ]);
    await render(BuildRuns, { targetId: "aaps" });

    await expect.element(toggle("AAPS 4.0.1 fullRelease")).toHaveAttribute("aria-expanded", "true");
    await expect
      .element(toggle("AAPS 4.0.0 fullRelease"))
      .toHaveAttribute("aria-expanded", "false");
    expect(appBuildsMocks.run.mock.calls.map(([arg]) => arg)).toEqual([
      { targetId: "aaps", runId: "9" },
    ]);

    await expect.element(stepsList().getByText("AAPS / Check", { exact: true })).toBeVisible();
    await expect
      .element(stepsList().getByText("AAPS / Build AAPS 4.0.1", { exact: true }))
      .toBeVisible();
    const steps = browserPage.getByRole("list", { name: "Steps of AAPS / Build AAPS 4.0.1" });
    await expect.poll(() => steps.getByRole("listitem").elements().length).toBe(3);
    await expect.element(steps.getByText("Build APKs")).toBeVisible();
    const skipped = steps.getByRole("listitem").filter({ hasText: "Upload APKs to Google Drive" });
    await expect.element(skipped).toMatchTextContent("Skipped");
    await expect.element(skipped).toHaveClass(/text-muted-foreground/);
    await expect
      .element(steps.getByRole("listitem").filter({ hasText: "Build APKs" }))
      .not.toHaveClass(/text-muted-foreground/);
    await expect
      .element(
        browserPage.getByRole("link", {
          name: "Open the log of AAPS / Check on GitHub",
          exact: true,
        })
      )
      .toHaveAttribute("href", "https://github.com/octo/my-aaps/actions/runs/9/job/500");
    await expect
      .element(
        browserPage.getByRole("link", {
          name: "Open the log of AAPS / Build AAPS 4.0.1 on GitHub",
          exact: true,
        })
      )
      .toHaveAttribute("href", "https://github.com/octo/my-aaps/actions/runs/9/job/501");
    expect(browserPage.getByText(/\bjobs?\b/i).elements()).toHaveLength(0);
    await expect
      .element(browserPage.getByRole("link", { name: "Open on GitHub" }).first())
      .toHaveAttribute("href", "https://github.com/octo/my-aaps/actions/runs/9");
  });

  it("opens and closes the details of a run from its button", async () => {
    showRuns([
      run(9, AppBuildRunState.Succeeded, "AAPS 4.0.1 fullRelease"),
      run(8, AppBuildRunState.Failed, "AAPS 4.0.0 fullRelease"),
    ]);
    await render(BuildRuns, { targetId: "aaps" });
    await expect.element(filesList()).toBeVisible();

    await toggle("AAPS 4.0.1 fullRelease").click();

    await expect
      .element(toggle("AAPS 4.0.1 fullRelease"))
      .toHaveAttribute("aria-expanded", "false");
    await expect.element(filesList()).not.toBeInTheDocument();

    await toggle("AAPS 4.0.0 fullRelease").click();

    await expect.element(toggle("AAPS 4.0.0 fullRelease")).toHaveAttribute("aria-expanded", "true");
    await expect.element(filesList()).toBeVisible();
    expect(appBuildsMocks.run).toHaveBeenLastCalledWith({ targetId: "aaps", runId: "8" });
  });

  it("lists the files of a run with a GitHub download for each one GitHub still has", async () => {
    showRuns([run(9, AppBuildRunState.Succeeded)]);
    await render(BuildRuns, { targetId: "aaps" });

    await expect.poll(() => filesList().getByRole("listitem").elements().length).toBe(2);
    const phone = filesList().getByRole("listitem").filter({ hasText: "aaps-4.0.1.apk" });
    await expect.element(phone).toMatchTextContent(/147[.,]5 MB/);
    await expect.element(phone).toMatchTextContent("GitHub keeps this file until");
    await expect
      .element(browserPage.getByRole("link", { name: "Download aaps-4.0.1.apk" }))
      .toHaveAttribute("href", "https://github.com/octo/my-aaps/actions/runs/9/artifacts/9001");

    const watch = filesList().getByRole("listitem").filter({ hasText: "aaps-wear-4.0.1.apk" });
    await expect.element(watch).toMatchTextContent("GitHub deleted this file.");
    expect(browserPage.getByRole("link", { name: /^Download/ }).elements()).toHaveLength(1);

    await expect
      .element(
        browserPage.getByText(
          "Each Download link goes to GitHub. To download a file, you must be signed in to GitHub"
        )
      )
      .toBeVisible();
  });

  it("gives no download for an expired file or for an address that is not https", async () => {
    const newest = run(9, AppBuildRunState.Succeeded);
    showRuns([newest], (of) => ({
      ...details(of),
      artifacts: [
        {
          id: 1,
          name: "expired.apk",
          sizeInBytes: 10,
          expired: true,
          downloadUrl: "https://github.com/octo/my-aaps/actions/runs/9/artifacts/1",
        },
        {
          id: 2,
          name: "plain.apk",
          sizeInBytes: 10,
          expired: false,
          downloadUrl: "http://github.com/octo/my-aaps/actions/runs/9/artifacts/2",
        },
        { id: 3, name: "script.apk", sizeInBytes: 10, expired: false, downloadUrl: "javascript:1" },
      ],
    }));
    await render(BuildRuns, { targetId: "aaps" });

    await expect.poll(() => filesList().getByRole("listitem").elements().length).toBe(3);
    await expect
      .element(browserPage.getByRole("link", { name: /^Download/ }))
      .not.toBeInTheDocument();
    expect(
      filesList().getByText("GitHub keeps this file for a limited time.").elements()
    ).toHaveLength(2);
  });

  it("says a running build has no files yet, and a finished one made none", async () => {
    const running = run(9, AppBuildRunState.Running);
    showRuns([running], (of) => ({ run: of, jobs: [], artifacts: [] }));
    const screen = await render(BuildRuns, { targetId: "aaps", pollMs: 60_000 });

    await expect.element(browserPage.getByText("The build did not start yet.")).toBeVisible();
    await expect
      .element(
        browserPage.getByText("No files yet. The files show here when the build is complete.")
      )
      .toBeVisible();
    await expect
      .element(browserPage.getByText("Each Download link goes to GitHub"))
      .not.toBeInTheDocument();
    screen.unmount();

    showRuns([run(9, AppBuildRunState.Succeeded)], (of) => ({ ...details(of), artifacts: [] }));
    await render(BuildRuns, { targetId: "aaps" });

    await expect.element(browserPage.getByText("This build made no files.")).toBeVisible();
  });

  it("words a details read that failed, and keeps the run in the list", async () => {
    appBuildsMocks.runs.mockReturnValue(
      remoteQuery(() => [run(9, AppBuildRunState.Succeeded, "AAPS 4.0.1 fullRelease")])
    );
    appBuildsMocks.run.mockReturnValue(remoteQueryError(coded(404, "run_not_found")));
    const missing = await render(BuildRuns, { targetId: "aaps" });

    await expect
      .element(browserPage.getByRole("alert"))
      .toMatchTextContent(
        /^\s*Nocturne could not find this build on GitHub\. Reload the page\.\s*$/
      );
    await expect.element(toggle("AAPS 4.0.1 fullRelease")).toBeVisible();
    await expect
      .element(browserPage.getByRole("link", { name: "Open on GitHub" }))
      .toHaveAttribute("href", "https://github.com/octo/my-aaps/actions/runs/9");
    await expect.element(stepsList()).not.toBeInTheDocument();
    missing.unmount();

    appBuildsMocks.run.mockReturnValue(remoteQueryError(refused(502, "github_unavailable")));
    const unavailable = await render(BuildRuns, { targetId: "aaps" });

    await expect
      .element(browserPage.getByRole("alert"))
      .toMatchTextContent("GitHub did not respond. Try again later.");
    unavailable.unmount();

    appBuildsMocks.run.mockReturnValue(remoteQueryError(coded(404, "not_linked")));
    const unlinked = await render(BuildRuns, { targetId: "aaps" });

    await expect
      .element(browserPage.getByRole("alert"))
      .toMatchTextContent(/^\s*The app build connection changed\. Reload the page\.\s*$/);
    unlinked.unmount();

    appBuildsMocks.run.mockReturnValue(remoteQueryError(refused(404, "Not found")));
    await render(BuildRuns, { targetId: "aaps" });

    await expect
      .element(browserPage.getByRole("alert"))
      .toMatchTextContent("Nocturne could not get the details of this build. Reload the page.");
  });

  it("keeps the steps and the files it has when a later read of the details fails", async () => {
    const source = reactiveFields<{ error: unknown }>({ error: undefined });
    appBuildsMocks.runs.mockReturnValue(remoteQuery(() => [run(9, AppBuildRunState.Running)]));
    appBuildsMocks.run.mockReturnValue(
      remoteQuery(() => details(run(9, AppBuildRunState.Running)), { error: () => source.error })
    );
    await render(BuildRuns, { targetId: "aaps", pollMs: 60_000 });
    await expect.element(filesList()).toBeVisible();

    source.error = refused(502, "github_unavailable");

    await expect
      .element(browserPage.getByRole("alert"))
      .toMatchTextContent(
        "GitHub did not respond. Try again later. These are the last details that Nocturne got from GitHub."
      );
    await expect.element(stepsList().getByText("AAPS / Check", { exact: true })).toBeVisible();
    await expect
      .element(browserPage.getByRole("link", { name: "Download aaps-4.0.1.apk" }))
      .toBeVisible();

    source.error = undefined;

    await expect.element(browserPage.getByRole("alert")).not.toBeInTheDocument();
    await expect.element(filesList()).toBeVisible();
  });

  it("keeps the builds it has when a later read of the list fails", async () => {
    const source = reactiveFields<{ error: unknown }>({ error: undefined });
    appBuildsMocks.runs.mockReturnValue(
      remoteQuery(() => [run(9, AppBuildRunState.Succeeded, "AAPS 4.0.1 fullRelease")], {
        error: () => source.error,
      })
    );
    showRunDetails();
    await render(BuildRuns, { targetId: "aaps" });
    await expect.element(filesList()).toBeVisible();

    source.error = { status: 429, body: { message: "Too many requests" } };

    await expect
      .element(browserPage.getByRole("alert"))
      .toMatchTextContent("This is the last list that Nocturne got from GitHub.");
    await expect.element(toggle("AAPS 4.0.1 fullRelease")).toBeVisible();
    await expect.element(filesList()).toBeVisible();
    await expect.element(browserPage.getByText("No builds yet.")).not.toBeInTheDocument();
  });

  it("says only what failed when the first read of the list fails", async () => {
    appBuildsMocks.runs.mockReturnValue(remoteQueryError(refused(502, "github_unavailable")));
    await render(BuildRuns, { targetId: "aaps" });

    await expect
      .element(browserPage.getByRole("alert"))
      .toMatchTextContent(/^\s*GitHub did not respond\. Try again later\.\s*$/);
    await expect.element(browserPage.getByText("No builds yet.")).not.toBeInTheDocument();
  });

  it("says the details are on their way while GitHub has not answered", async () => {
    appBuildsMocks.runs.mockReturnValue(remoteQuery(() => [run(9, AppBuildRunState.Succeeded)]));
    await render(BuildRuns, { targetId: "aaps" });

    await expect
      .element(browserPage.getByText("Nocturne is getting the build details from GitHub."))
      .toBeVisible();
  });

  it("refreshes the open details while its run is in progress, until both reads say it ended", async () => {
    const source = reactiveFields({
      listed: run(9, AppBuildRunState.Running),
      detailed: run(9, AppBuildRunState.Running),
    });
    appBuildsMocks.runs.mockReturnValue(remoteQuery(() => [source.listed]));
    const resource = remoteQuery(() => details(source.detailed));
    const refresh = vi.spyOn(resource, "refresh");
    appBuildsMocks.run.mockReturnValue(resource);

    await onFakeTimers(async () => {
      await render(BuildRuns, { targetId: "aaps", pollMs: 20 });
      flushSync();
      expect(filesList().elements()).toHaveLength(1);

      await pass(60);
      expect(refresh).toHaveBeenCalledTimes(3);

      source.listed = run(9, AppBuildRunState.Succeeded);
      flushSync();
      await pass(40);
      expect(refresh).toHaveBeenCalledTimes(5);

      source.detailed = run(9, AppBuildRunState.Succeeded);
      flushSync();
      await pass(60_000);
      expect(refresh).toHaveBeenCalledTimes(5);
    });
  });

  it("does not refresh the details of a run that ended", async () => {
    appBuildsMocks.runs.mockReturnValue(remoteQuery(() => [run(9, AppBuildRunState.Succeeded)]));
    const resource = remoteQuery(() => details(run(9, AppBuildRunState.Succeeded)));
    const refresh = vi.spyOn(resource, "refresh");
    appBuildsMocks.run.mockReturnValue(resource);

    await onFakeTimers(async () => {
      await render(BuildRuns, { targetId: "aaps", pollMs: 20 });
      flushSync();
      expect(filesList().elements()).toHaveLength(1);

      await pass(60_000);
      expect(refresh).not.toHaveBeenCalled();
    });
  });

  it("reads a build that GitHub ended without saying how at the slow rate, and promises no files", async () => {
    const ended = run(9, AppBuildRunState.Unknown);
    const list = remoteQuery(() => [ended]);
    const listRefresh = vi.spyOn(list, "refresh");
    appBuildsMocks.runs.mockReturnValue(list);
    const resource = remoteQuery((): AppBuildRunDetails => ({
      run: ended,
      jobs: [],
      artifacts: [],
    }));
    const detailsRefresh = vi.spyOn(resource, "refresh");
    appBuildsMocks.run.mockReturnValue(resource);

    await onFakeTimers(async () => {
      await render(BuildRuns, { targetId: "aaps", pollMs: 20 });
      flushSync();
      expect(browserPage.getByText("Unknown", { exact: true }).elements()).toHaveLength(1);
      expect(browserPage.getByText("GitHub has no files for this build.").elements()).toHaveLength(
        1
      );
      expect(browserPage.getByText(/Start a new build/).elements()).toHaveLength(0);

      await pass(119);
      expect(listRefresh).not.toHaveBeenCalled();
      expect(detailsRefresh).not.toHaveBeenCalled();
      await pass(1);
      expect(listRefresh).toHaveBeenCalledTimes(1);
      expect(detailsRefresh).toHaveBeenCalledTimes(1);
      await pass(120);
      expect(detailsRefresh).toHaveBeenCalledTimes(2);
    });
  });

  /** Hides or shows the tab, as the browser tells the page. */
  function setTabHidden(hidden: boolean) {
    vi.spyOn(document, "hidden", "get").mockReturnValue(hidden);
    document.dispatchEvent(new Event("visibilitychange"));
  }

  /** A run in the list that ended, with details that say it runs: only the details are read. */
  function watchDetails(live: { error?: () => unknown } = {}) {
    appBuildsMocks.runs.mockReturnValue(remoteQuery(() => [run(9, AppBuildRunState.Succeeded)]));
    const resource = remoteQuery(() => details(run(9, AppBuildRunState.Running)), live);
    appBuildsMocks.run.mockReturnValue(resource);
    return vi.spyOn(resource, "refresh");
  }

  it("does not read while the tab is hidden, and reads once when it shows again", async () => {
    const refresh = watchDetails();

    await onFakeTimers(async () => {
      try {
        await render(BuildRuns, { targetId: "aaps", pollMs: 20 });
        flushSync();
        await pass(20);
        expect(refresh).toHaveBeenCalledTimes(1);

        setTabHidden(true);
        await pass(10_000);
        expect(refresh).toHaveBeenCalledTimes(1);

        setTabHidden(false);
        await pass(0);
        expect(refresh).toHaveBeenCalledTimes(2);
        await pass(19);
        expect(refresh).toHaveBeenCalledTimes(2);
        await pass(1);
        expect(refresh).toHaveBeenCalledTimes(3);
      } finally {
        vi.restoreAllMocks();
      }
    });
  });

  it("keeps the wait after failed reads when the tab shows again", async () => {
    const source = reactiveFields<{ error: unknown }>({ error: undefined });
    const refresh = watchDetails({ error: () => source.error });

    await onFakeTimers(async () => {
      try {
        await render(BuildRuns, { targetId: "aaps", pollMs: 20 });
        flushSync();
        source.error = refused(502, "github_unavailable");
        flushSync();
        // Failed reads at 20 and 60 ms: the next is due 80 ms later, at 140 ms.
        await pass(60);
        expect(refresh).toHaveBeenCalledTimes(2);

        setTabHidden(true);
        setTabHidden(false);
        await pass(79);
        expect(refresh).toHaveBeenCalledTimes(2);
        await pass(1);
        expect(refresh).toHaveBeenCalledTimes(3);
      } finally {
        vi.restoreAllMocks();
      }
    });
  });

  it("counts a refresh that rejects as a failed read, and waits longer after it", async () => {
    const source = reactiveFields<{ error: unknown }>({ error: undefined });
    const refresh = watchDetails({ error: () => source.error });
    refresh.mockImplementation(() => {
      source.error = refused(502, "github_unavailable");
      return Promise.reject(new Error("network"));
    });

    await onFakeTimers(async () => {
      await render(BuildRuns, { targetId: "aaps", pollMs: 20 });
      flushSync();

      await pass(20);
      expect(refresh).toHaveBeenCalledTimes(1);
      await pass(39);
      expect(refresh).toHaveBeenCalledTimes(1);
      await pass(1);
      expect(refresh).toHaveBeenCalledTimes(2);
      await pass(80);
      expect(refresh).toHaveBeenCalledTimes(3);
      expect(filesList().elements()).toHaveLength(1);
    });
  });

  it("leaves no timer when the page goes away during a read", async () => {
    const refresh = watchDetails();
    let answer!: () => void;
    refresh.mockImplementation(() => new Promise<void>((resolve) => (answer = resolve)));

    await onFakeTimers(async () => {
      const screen = await render(BuildRuns, { targetId: "aaps", pollMs: 20 });
      flushSync();
      await pass(20);
      expect(refresh).toHaveBeenCalledTimes(1);

      screen.unmount();
      answer();
      await pass(0);
      expect(vi.getTimerCount()).toBe(0);
      await pass(60_000);
      expect(refresh).toHaveBeenCalledTimes(1);
    });
  });

  /** A list of one run and that run's details, both read from `source.listed`. */
  function watchOne(source: { listed: AppBuildRun }) {
    const list = remoteQuery(() => [source.listed]);
    appBuildsMocks.runs.mockReturnValue(list);
    const resource = remoteQuery((): AppBuildRunDetails => ({
      run: source.listed,
      jobs: [],
      artifacts: [],
    }));
    appBuildsMocks.run.mockReturnValue(resource);
    return {
      listRefresh: vi.spyOn(list, "refresh"),
      detailsRefresh: vi.spyOn(resource, "refresh"),
    };
  }

  it("reads a run that waited long to start less often, and reads at once when it starts", async () => {
    const source = reactiveFields({ listed: run(9, AppBuildRunState.Queued) });
    const { listRefresh, detailsRefresh } = watchOne(source);

    await onFakeTimers(async () => {
      await render(BuildRuns, { targetId: "aaps", pollMs: 20 });
      flushSync();
      expect(browserPage.getByText("The build did not start yet.").elements()).toHaveLength(1);

      await pass(119);
      expect(listRefresh).not.toHaveBeenCalled();
      expect(detailsRefresh).not.toHaveBeenCalled();
      await pass(1);
      expect(listRefresh).toHaveBeenCalledTimes(1);
      expect(detailsRefresh).toHaveBeenCalledTimes(1);

      // 100 ms after the last read, the run starts: a read at the fast rate is already overdue.
      await pass(100);
      source.listed = run(9, AppBuildRunState.Running);
      flushSync();
      await pass(0);
      expect(listRefresh).toHaveBeenCalledTimes(2);
      expect(detailsRefresh).toHaveBeenCalledTimes(2);

      await pass(60);
      expect(listRefresh).toHaveBeenCalledTimes(5);
      expect(detailsRefresh).toHaveBeenCalledTimes(5);
    });
  });

  it("reads a run that started to wait a short time ago as often as one that runs, for five minutes", async () => {
    await onFakeTimers(async () => {
      const now = new Date().toISOString();
      const source = reactiveFields({
        listed: { ...run(9, AppBuildRunState.Queued), createdAt: now, updatedAt: now },
      });
      const { listRefresh, detailsRefresh } = watchOne(source);
      await render(BuildRuns, { targetId: "aaps", pollMs: 60_000 });
      flushSync();

      await pass(59_999);
      expect(detailsRefresh).not.toHaveBeenCalled();
      await pass(1);
      expect(listRefresh).toHaveBeenCalledTimes(1);
      expect(detailsRefresh).toHaveBeenCalledTimes(1);

      await pass(240_000);
      expect(listRefresh).toHaveBeenCalledTimes(5);
      expect(detailsRefresh).toHaveBeenCalledTimes(5);

      await pass(359_999);
      expect(listRefresh).toHaveBeenCalledTimes(5);
      expect(detailsRefresh).toHaveBeenCalledTimes(5);
      await pass(1);
      expect(listRefresh).toHaveBeenCalledTimes(6);
      expect(detailsRefresh).toHaveBeenCalledTimes(6);
    });
  });

  it("waits longer after each read that fails, to a limit, and reads at the usual rate after one that works", async () => {
    const source = reactiveFields<{ error: unknown }>({ error: undefined });
    appBuildsMocks.runs.mockReturnValue(remoteQuery(() => [run(9, AppBuildRunState.Running)]));
    const resource = remoteQuery(() => details(run(9, AppBuildRunState.Running)), {
      error: () => source.error,
    });
    const refresh = vi.spyOn(resource, "refresh");
    appBuildsMocks.run.mockReturnValue(resource);

    await onFakeTimers(async () => {
      await render(BuildRuns, { targetId: "aaps", pollMs: 20 });
      flushSync();
      source.error = refused(502, "github_unavailable");
      flushSync();

      // Reads at 20, then 40, 80, 160 and 320 ms apart, then at the limit of 600 ms.
      await pass(140);
      expect(refresh).toHaveBeenCalledTimes(3);
      await pass(1160);
      expect(refresh).toHaveBeenCalledTimes(6);
      await pass(519);
      expect(refresh).toHaveBeenCalledTimes(6);

      source.error = undefined;
      await pass(1);
      expect(refresh).toHaveBeenCalledTimes(7);
      await pass(60);
      expect(refresh).toHaveBeenCalledTimes(10);
    });
  });

  it("says beside a file that it was made before the build was run again, and keeps its download", async () => {
    showRuns([run(9, AppBuildRunState.Failed)], (of) => {
      const finished = details(of);
      return {
        ...finished,
        artifacts: [
          { ...finished.artifacts![0], fromEarlierAttempt: true },
          finished.artifacts![1],
        ],
      };
    });
    await render(BuildRuns, { targetId: "aaps" });

    const earlier = filesList().getByRole("listitem").filter({ hasText: "aaps-4.0.1.apk" });
    await expect
      .element(earlier)
      .toMatchTextContent("This file was made before the build was run again on GitHub.");
    await expect
      .element(browserPage.getByRole("link", { name: "Download aaps-4.0.1.apk" }))
      .toBeVisible();
    expect(filesList().getByText("This file was made before").elements()).toHaveLength(1);
    expect(browserPage.getByText(/attempt/i).elements()).toHaveLength(0);
  });

  it("refreshes while a run is queued or running, and stops when none is", async () => {
    const source = reactiveFields({ runs: [run(1, AppBuildRunState.Running)] });
    const resource = remoteQuery(() => source.runs);
    const refresh = vi.spyOn(resource, "refresh");
    appBuildsMocks.runs.mockReturnValue(resource);
    await render(BuildRuns, { targetId: "aaps", pollMs: 20 });

    await expect.poll(() => refresh.mock.calls.length).toBeGreaterThanOrEqual(3);

    source.runs = [run(1, AppBuildRunState.Succeeded)];
    await expect.element(browserPage.getByText("Succeeded")).toBeVisible();
    const settled = refresh.mock.calls.length;
    await new Promise((resolve) => setTimeout(resolve, 150));

    expect(refresh.mock.calls.length).toBe(settled);
  });

  it("does not refresh when nothing is in progress", async () => {
    const resource = remoteQuery(() => [run(2, AppBuildRunState.Failed)]);
    const refresh = vi.spyOn(resource, "refresh");
    appBuildsMocks.runs.mockReturnValue(resource);
    await render(BuildRuns, { targetId: "aaps", pollMs: 20 });

    await expect.element(browserPage.getByText("Failed")).toBeVisible();
    await new Promise((resolve) => setTimeout(resolve, 150));

    expect(refresh).not.toHaveBeenCalled();
  });

  it("refreshes while a run is expected, with nothing in progress yet, and stops after", async () => {
    const resource = remoteQuery(() => [run(2, AppBuildRunState.Failed)]);
    const refresh = vi.spyOn(resource, "refresh");
    appBuildsMocks.runs.mockReturnValue(resource);
    const screen = await render(BuildRuns, {
      targetId: "aaps",
      pollMs: 20,
      expectingRun: true,
    });

    await expect.poll(() => refresh.mock.calls.length).toBeGreaterThanOrEqual(3);

    await screen.rerender({
      targetId: "aaps",
      pollMs: 20,
      expectingRun: false,
    });
    const settled = refresh.mock.calls.length;
    await new Promise((resolve) => setTimeout(resolve, 150));

    expect(refresh.mock.calls.length).toBe(settled);
  });

  it("expects a run for two minutes after a build starts", async () => {
    page.data.effectivePermissions = ["*"];
    linked(link(AppBuildLinkState.Ready));
    const resource = remoteQuery(() => [run(2, AppBuildRunState.Succeeded)]);
    const refresh = vi.spyOn(resource, "refresh");
    appBuildsMocks.runs.mockReturnValue(resource);
    appBuildsMocks.dispatch.mockResolvedValue({
      runsUrl: "https://github.com/octo/my-aaps/actions",
    });
    await render(AppBuildsPage);
    await expect.element(button("Start build")).toBeVisible();

    const refreshArmed = () =>
      appBuildsMocks.dispatch.mock.calls.length > 0 && vi.getTimerCount() > 0;
    vi.useFakeTimers({
      toFake: ["setTimeout", "clearTimeout", "setInterval", "clearInterval"],
    });
    try {
      await button("Start build").click();
      for (let i = 0; i < 100 && !refreshArmed(); i++) await Promise.resolve();
      flushSync();

      await vi.advanceTimersByTimeAsync(10_000);
      expect(refresh).toHaveBeenCalledTimes(1);
      await vi.advanceTimersByTimeAsync(100_000);
      const beforeWindowEnds = refresh.mock.calls.length;
      expect(beforeWindowEnds).toBeGreaterThan(1);

      await vi.advanceTimersByTimeAsync(20_000);
      flushSync();
      const atWindowEnd = refresh.mock.calls.length;
      await vi.advanceTimersByTimeAsync(60_000);
      expect(refresh.mock.calls.length).toBe(atWindowEnd);
    } finally {
      vi.useRealTimers();
      delete page.data.effectivePermissions;
    }
  });
});
