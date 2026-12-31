import { describe, expect, it } from "vitest";
import { ConnectorRead, ConnectorSourceEnd, ConnectorSyncReason } from "#lib/api/index.js";
import { knownSyncReasonText, syncReasonText } from "./connector-sync-reason.svelte";

const generic = "The last sync failed. Try again, or check the connector settings.";

describe("connector sync reasons", () => {
  it.each(Object.values(ConnectorSyncReason))("has a sentence for %s", (reason) => {
    expect(knownSyncReasonText(reason)).toBeTruthy();
  });

  it.each([
    [{ read: ConnectorRead.Profiles, status: 400 }, " (Profiles, 400)"],
    [{ read: ConnectorRead.Treatments, status: 503 }, " (Treatments, 503)"],
    [{ read: ConnectorRead.DeviceStatus }, " (Device status)"],
    [{ read: ConnectorRead.Profiles, status: null }, " (Profiles)"],
    [null, ""],
    [undefined, ""],
  ])("names the failed read %j after the sentence", (failedRead, suffix) => {
    expect(syncReasonText(ConnectorSyncReason.FetchFailed, null, failedRead as never)).toBe(
      `${syncReasonText(ConnectorSyncReason.FetchFailed)}${suffix}`
    );
  });

  it("names the failed read before it says that the source ends", () => {
    expect(
      syncReasonText(ConnectorSyncReason.SourceUnavailable, ConnectorSourceEnd.MyLifeCloud, {
        read: ConnectorRead.Glucose,
        status: 503,
      })
    ).toMatch(/next sync\. \(Glucose, 503\) mylife Cloud ends/);
  });

  it.each(Object.values(ConnectorRead))("has a name of its own for a read of %s", (read) => {
    expect(syncReasonText(ConnectorSyncReason.FetchFailed, null, { read })).not.toMatch(
      /Legacy|\([A-Z][a-z]+[A-Z]/
    );
  });

  it.each([null, undefined, "", "NotAReason"])("shows the generic line for %j", (reason) => {
    expect(syncReasonText(reason)).toBe(generic);
  });

  it.each([
    ConnectorSyncReason.SignInUnavailable,
    ConnectorSyncReason.SignInBlocked,
    ConnectorSyncReason.RequestRefused,
    ConnectorSyncReason.PrivateAddressNotAllowed,
    ConnectorSyncReason.AccessRefused,
    ConnectorSyncReason.RateLimited,
    ConnectorSyncReason.SourceUnreachable,
    ConnectorSyncReason.SourceUnavailable,
    ConnectorSyncReason.AnswerUnreadable,
  ])("does not send a person to their credentials for %s", (reason) => {
    expect(syncReasonText(reason)).not.toMatch(/sign-in details|password|secret|token/i);
  });

  it.each([ConnectorSyncReason.RequestRefused, ConnectorSyncReason.PrivateAddressNotAllowed])(
    "does not tell a person to wait out a request that Nocturne did not send for %s",
    (reason) => {
      expect(syncReasonText(reason)).not.toMatch(/try again|later/i);
    }
  );

  it("names who can allow an address on the private network", () => {
    expect(syncReasonText(ConnectorSyncReason.PrivateAddressNotAllowed)).toContain(
      "platform administrator"
    );
    expect(syncReasonText(ConnectorSyncReason.PrivateAddressNotAllowed)).toMatch(
      /allow the address while the service is running.*redirects to a different private address/
    );
  });

  it.each([ConnectorSyncReason.SignInCredentialsRefused, ConnectorSyncReason.SignInWrongServer])(
    "sends a person to the sign-in details for %s",
    (reason) => {
      expect(syncReasonText(reason)).toContain("sign-in details");
    }
  );

  it.each([
    [ConnectorSyncReason.SignInCredentialsRefused, "waits for you"],
    [ConnectorSyncReason.SignInSecretRefused, "will not connect again until you act"],
    [ConnectorSyncReason.SignInWrongServer, "will not sign in again until you act"],
    [ConnectorSyncReason.SignInAccountLocked, "then waits for you"],
    [ConnectorSyncReason.GlookoTwoFactorRequired, "will not sign in again until you act"],
  ])("says that Nocturne waits for the person after %s", (reason, words) => {
    expect(syncReasonText(reason)).toContain(words);
    expect(syncReasonText(reason)).not.toMatch(/will try again|next sync/i);
  });

  it("names two-factor sign-in, the way to connect, and what that costs", () => {
    const text = syncReasonText(ConnectorSyncReason.GlookoTwoFactorRequired);
    expect(text).toContain("cannot sign in to such an account");
    expect(text).toContain("turn off two-factor sign-in in Glooko");
    expect(text).toContain("save the connector settings");
    expect(text).toContain("less protected");
  });

  it("names both settings that select a server", () => {
    expect(syncReasonText(ConnectorSyncReason.SignInWrongServer)).toContain("Server or Region");
  });

  it("names the API secret or token, not a password, for a refused secret", () => {
    const text = syncReasonText(ConnectorSyncReason.SignInSecretRefused);
    expect(text).toContain("API secret or token");
    expect(text).not.toMatch(/password/i);
  });

  it.each([
    [ConnectorSyncReason.PatientNotChosen, "use Patient ID to choose the person"],
    [ConnectorSyncReason.PatientNotFound, "correct the person in the settings"],
    [ConnectorSyncReason.OtherPersonListed, "until you choose whose data to use"],
    [ConnectorSyncReason.EversenseFollowsNobody, "does not follow anyone in Eversense NOW"],
    [ConnectorSyncReason.EversenseFollowsSeveral, "select Show people"],
    [
      ConnectorSyncReason.GlookoOtherPatient,
      "Use the Glooko account of the person whose data you want",
    ],
    [ConnectorSyncReason.TwiistFollowsNobody, "Nobody shares Twiist data"],
    [ConnectorSyncReason.TwiistFollowsSeveral, "from more than one person"],
    [ConnectorSyncReason.MyLifePatientUnknown, "set Patient ID"],
    [ConnectorSyncReason.TandemNoPump, "has no pump"],
    [ConnectorSyncReason.TandemPumpUnknown, "Correct the serial number"],
  ])("names the follow problem for %s", (reason, words) => {
    expect(syncReasonText(reason)).toContain(words);
  });

  it("does not send a person to a Patient username field that Twiist does not have", () => {
    expect(syncReasonText(ConnectorSyncReason.TwiistFollowsSeveral)).not.toContain("username");
  });

  it("tells a person to start later only for a sync that was cut short", () => {
    expect(syncReasonText(ConnectorSyncReason.SyncCutShort)).toContain("Try a later start date");
    expect(syncReasonText(ConnectorSyncReason.ReimportCutShort)).not.toContain("start date");
  });

  it("adds the end of the source to the reason, and not in place of it", () => {
    const refused = syncReasonText(ConnectorSyncReason.SignInCredentialsRefused);
    const text = syncReasonText(
      ConnectorSyncReason.SignInCredentialsRefused,
      ConnectorSourceEnd.MyLifeCloud
    );

    expect(text).toContain(refused);
    expect(text).toContain("mylife Cloud ends");
    expect(text).toContain("already in Nocturne stays");
    expect(text).toContain("use the Glooko connector");
    expect(text).toContain("about 2 hours late");
  });

  it.each([null, undefined, "NotAnEnd" as ConnectorSourceEnd])("adds nothing for %j", (end) => {
    expect(syncReasonText(ConnectorSyncReason.FetchFailed, end)).toBe(
      syncReasonText(ConnectorSyncReason.FetchFailed)
    );
  });

  it("does not echo text the server did not tag as a reason", () => {
    expect(syncReasonText("The Dexcom password was refused.")).toBe(generic);
  });
});
