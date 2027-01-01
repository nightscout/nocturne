import {
  ConnectorRead,
  ConnectorSourceEnd,
  ConnectorSyncReason,
  type ConnectorFailedRead,
} from "#lib/api/index.js";
import { dataTypeLabel } from "#lib/utils/data-type-labels.svelte.js";
import { ownMessage } from "#lib/utils/own-message.js";

const reasonMessages: Record<ConnectorSyncReason, string> = {
  [ConnectorSyncReason.Failed]: "The last sync failed. Try again, or check the connector settings.",
  [ConnectorSyncReason.TurnedOff]: "The connector is turned off.",
  [ConnectorSyncReason.NotSetUp]: "The connector is not configured. Enter the required settings.",
  [ConnectorSyncReason.OwnAddressNeedsOwnSecret]:
    "This connector uses its own address, so it cannot use the secret of this server. Enter the password, API secret or token for this address.",
  [ConnectorSyncReason.ServerSettingsForOneSite]:
    "The connector settings of this server apply only while the server has one site. Enter the settings of this site.",
  [ConnectorSyncReason.UnreadableSettings]:
    "Nocturne cannot read the saved settings. Enter them again.",
  [ConnectorSyncReason.UnreadableAddress]:
    "Nocturne cannot read a saved address. Enter it again or clear it.",
  [ConnectorSyncReason.SettingsNotSendable]:
    "A saved setting cannot be sent to the service. Check the connector settings.",
  [ConnectorSyncReason.SignInFailed]:
    "Sign-in to the connector failed. Check the connector settings.",
  [ConnectorSyncReason.SignInCredentialsRefused]:
    "The service did not accept the sign-in. Nocturne stopped the syncs and waits for you, because more failed sign-ins can lock the account. Check the sign-in details in the connector settings and save them again. If they are correct, sign in on the website of the service to examine the account. Then start a sync.",
  [ConnectorSyncReason.SignInSecretRefused]:
    "The service did not accept the API secret or token. Nocturne will not connect again until you act. Enter the correct value in the connector settings, or start a sync.",
  [ConnectorSyncReason.SignInAccountLocked]:
    "The service locked the account after too many failed sign-ins. Nocturne tries one more time after 35 minutes, and then waits for you. If this message stays, unlock the account on the website of the service. Then start a sync.",
  [ConnectorSyncReason.SignInReconnectRequired]:
    "The saved sign-in is not valid now. Sign in again in the connector settings.",
  [ConnectorSyncReason.SignInAccountActionRequired]:
    "The account needs your action before Nocturne can sign in. Sign in on the app or website of the service and do the steps that it shows.",
  [ConnectorSyncReason.SignInWrongServer]:
    "The service did not accept the sign-in on the selected server. Nocturne will not sign in again until you act. In the connector settings, set Server or Region to the one of the account, or to Automatic if you can select it. If the setting is correct, check the sign-in details. Then save the settings.",
  [ConnectorSyncReason.SignInBlocked]:
    "The service, or a firewall in front of it, blocked Nocturne. Make sure that it accepts connections from Nocturne.",
  [ConnectorSyncReason.SignInWrongAddress]:
    "The service did not answer at the saved address. Check the address in the connector settings.",
  [ConnectorSyncReason.SignInSavedAccountUnusable]:
    "Nocturne cannot use the saved account. Remove the connector and configure it again.",
  [ConnectorSyncReason.SignInUnavailable]:
    "Nocturne could not sign in to the service. This problem is usually temporary. The next sync will try again.",
  [ConnectorSyncReason.FetchFailed]:
    "Nocturne could not fetch data from the service. Try again later.",
  [ConnectorSyncReason.AccessRefused]:
    "The service refused to give the data. Nocturne will try again at the next sync. If this message stays, make sure that this account can see the data.",
  [ConnectorSyncReason.RateLimited]:
    "The service got too many requests and refused this one. Nocturne will try again at the next sync.",
  [ConnectorSyncReason.SourceUnreachable]:
    "The service did not answer. Nocturne will try again at the next sync.",
  [ConnectorSyncReason.SourceUnavailable]:
    "The service has a problem and did not give the data. Nocturne will try again at the next sync.",
  [ConnectorSyncReason.AnswerUnreadable]:
    "The service sent an answer that Nocturne cannot read. Nocturne will try again at the next sync.",
  [ConnectorSyncReason.PublishFailed]:
    "Nocturne could not save the data it fetched. Try again later.",
  [ConnectorSyncReason.RequestRefused]:
    "Nocturne did not send the request to the service. Check the connector settings.",
  [ConnectorSyncReason.PrivateAddressNotAllowed]:
    "This address is on the private network of the server, and the server has more than one site. Ask a platform administrator to save the connector settings and allow the address while the service is running. If they did that already, the service redirects to a different private address. Enter that address in the settings.",
  [ConnectorSyncReason.TimedOut]: "The sync took too long and was stopped. It will try again.",
  [ConnectorSyncReason.Stalled]: "The sync stopped getting data. It will try again.",
  [ConnectorSyncReason.AlreadyRunning]: "A sync is already running. Wait for it to finish.",
  [ConnectorSyncReason.ConnectorUnavailable]:
    "This connector is not configured, or it is turned off.",
  [ConnectorSyncReason.InvalidRange]: "The date range is not valid. Choose a different range.",
  [ConnectorSyncReason.ReimportCutShort]:
    "The last re-import did not reach all the stored data. It corrected only the entries changed most recently.",
  [ConnectorSyncReason.SyncCutShort]:
    "The last sync stopped before it read the full date range. Some entries in the range can be missing. Try a later start date. For scheduled syncs, decrease Lookback days in the connector settings.",
  [ConnectorSyncReason.PatientNotChosen]:
    "This account can see the data of more than one person, and Nocturne does not know which one to use. In the connector settings, use Patient ID to choose the person whose data you want.",
  [ConnectorSyncReason.PatientNotFound]:
    "This account cannot see the data of the person that is set in the connector settings, so Nocturne stored no data. Make sure that this person shares their data with the account, or correct the person in the settings.",
  [ConnectorSyncReason.OtherPersonListed]:
    "This account no longer shows the person whose data Nocturne stored. It shows a different person. Nocturne stores no data until you choose whose data to use.",
  [ConnectorSyncReason.GlookoInsulinHeld]:
    "Insulin from Glooko is not arriving. IOB can be too low. Nocturne tries again at each sync.",
  [ConnectorSyncReason.GlookoTimeZonesUnreadable]:
    "Nocturne cannot read the time zones that it saved for Glooko, so it stored no data. Delete the Glooko data and select Allow re-import.",
  [ConnectorSyncReason.GlookoTimeZoneUnknown]:
    "Glooko did not give the time zone of the account. Set the time zone in the profile settings, then sync again.",
  [ConnectorSyncReason.GlookoGlucoseUnitUnknown]:
    "Glooko did not give the glucose unit of some CGM readings. Nocturne did not store these readings.",
  [ConnectorSyncReason.GlookoSettingsUnitUnknown]:
    "Nocturne does not know the glucose unit of the pump settings from Glooko. It did not store the insulin sensitivity and the glucose targets. Compare these settings in Nocturne with your pump.",
  [ConnectorSyncReason.GlookoOtherPatient]:
    "This Glooko account shows the data of another person, so Nocturne stored no data. Use the Glooko account of the person whose data you want.",
  [ConnectorSyncReason.GlookoTwoFactorRequired]:
    "This Glooko account uses two-factor sign-in, and Nocturne cannot sign in to such an account. Nocturne will not sign in again until you act. To connect the account, turn off two-factor sign-in in Glooko. The account is then less protected. Then save the connector settings in Nocturne.",
  [ConnectorSyncReason.EversenseFollowsNobody]:
    "This account does not follow anyone in Eversense NOW. Nocturne needs an account that follows the person who wears the sensor. That person can send an invitation from their Eversense app. Accept it in Eversense NOW, then sync again.",
  [ConnectorSyncReason.EversenseFollowsSeveral]:
    "This account follows more than one person in Eversense NOW, and Nocturne does not know which one to use. In the connector settings, select Show people and choose the person whose data you want.",
  [ConnectorSyncReason.TandemNoPump]:
    "This Tandem Source account has no pump. Use the account that your pump uploads to, then sync again.",
  [ConnectorSyncReason.TandemPumpUnknown]:
    "No pump on this Tandem Source account has the serial number in the connector settings. Correct the serial number, or remove it to use the pump with the newest data.",
  [ConnectorSyncReason.TwiistFollowsNobody]:
    "Nobody shares Twiist data with this account. In the Twiist app, share the data with this account, or use the account that already gets the data. Then sync again.",
  [ConnectorSyncReason.TwiistFollowsSeveral]:
    "This account gets Twiist data from more than one person, and Nocturne cannot choose one. Use an account that gets data only from the person whose data you want.",
  [ConnectorSyncReason.MyLifePatientUnknown]:
    "Nocturne does not know whose data to use from this mylife account, so it stored no data. In the connector settings, set Patient ID to the email address or the mylife patient ID of the person whose data you want.",
  [ConnectorSyncReason.RemoteDeletesHeld]:
    "More than 100 of your entries are not on the other Nocturne now. Nocturne did not delete them here. Make sure that the address in the connector settings is correct.",
  [ConnectorSyncReason.GoogleHealthNotConnected]: "Connect Google Health first.",
  [ConnectorSyncReason.GoogleHealthNoClient]:
    "Google Health is not enabled on this Nocturne server.",
  [ConnectorSyncReason.GoogleHealthClientChanged]:
    "This server's Google client has changed since you connected. Connect Google Health again. Nocturne keeps your imported data.",
  [ConnectorSyncReason.GoogleHealthInvalidCallback]:
    "Google rejected this server's redirect URI. Ask your Nocturne operator to check the Google Health setup.",
  [ConnectorSyncReason.GoogleHealthInvalidClientCredentials]:
    "Google rejected this server's Google client. Ask your Nocturne operator to check the Google Health setup.",
  [ConnectorSyncReason.GoogleHealthOauthScopeConfiguration]:
    "Google rejected a requested Health scope.",
  [ConnectorSyncReason.GoogleHealthOauthRequestInvalid]: "Google rejected the OAuth request.",
  [ConnectorSyncReason.GoogleHealthInvalidTokenResponse]: "Google did not return a usable session.",
  [ConnectorSyncReason.GoogleHealthAccountMismatch]:
    "This is a different Google account. Purge the old import before switching.",
  [ConnectorSyncReason.GoogleHealthExpiredSignin]: "The sign-in attempt expired. Start again.",
  [ConnectorSyncReason.GoogleHealthOfflineAccessRequired]:
    "Google did not grant background access. Revoke access and reconnect.",
  [ConnectorSyncReason.GoogleHealthPartialConsent]: "Not every requested permission was granted.",
  [ConnectorSyncReason.GoogleHealthPermissionDenied]: "Google denied access.",
  [ConnectorSyncReason.GoogleHealthReconnectRequired]:
    "Google access expired or was revoked. Reconnect.",
  [ConnectorSyncReason.GoogleHealthRateLimited]:
    "Google's request limit was reached. Nocturne will retry later.",
  [ConnectorSyncReason.GoogleHealthGoogleUnavailable]:
    "Google is temporarily unavailable. Existing data was preserved.",
  [ConnectorSyncReason.GoogleHealthAccountNotLinked]:
    "This Google account is not linked to Fitbit.",
  [ConnectorSyncReason.GoogleHealthInvalidGoogleRequest]: "Google rejected the data request.",
  [ConnectorSyncReason.GoogleHealthPreviewAccessDenied]:
    "This account cannot access this API version.",
  [ConnectorSyncReason.GoogleHealthGoogleResourceNotFound]:
    "This data type is unavailable for this account.",
  [ConnectorSyncReason.GoogleHealthDataAccessDenied]:
    "Google does not permit this data type to be read.",
  [ConnectorSyncReason.GoogleHealthInvalidTimeRange]:
    "Google rejected this date range. Choose a later start date.",
  [ConnectorSyncReason.GoogleHealthInvalidFilterOperator]:
    "Google rejected Nocturne's time filter.",
  [ConnectorSyncReason.GoogleHealthInvalidGoogleFilter]:
    "Google rejected the filter for this data type.",
  [ConnectorSyncReason.GoogleHealthInvalidGoogleDataType]:
    "Google did not recognize this data type.",
  [ConnectorSyncReason.GoogleHealthInvalidSourceFamily]: "Google could not reconcile the sources.",
  [ConnectorSyncReason.GoogleHealthInvalidGoogleResponse]:
    "Google returned an incomplete response.",
  [ConnectorSyncReason.GoogleHealthUnsupportedType]:
    "The saved selection contains an unsupported type.",
  [ConnectorSyncReason.GoogleHealthRevokeInGoogle]:
    "Disconnected locally. Revoke the app in Google as well.",
  [ConnectorSyncReason.GoogleHealthHistoryTooLarge]:
    "Google exceeded the pagination safety limit. Try a later start date, or report the technical code if this persists.",
  [ConnectorSyncReason.GoogleHealthInvalidGoogleData]: "Google returned an unexpected data format.",
  [ConnectorSyncReason.GoogleHealthPaginationFailed]: "Nocturne could not retrieve every page.",
  [ConnectorSyncReason.GoogleHealthInternalSync]:
    "Nocturne could not complete the import. Check the server log for the technical code and stage.",
  [ConnectorSyncReason.GoogleHealthInternalSyncNativeWrite]:
    "Nocturne downloaded the data, but could not store it locally. Retry the same range. If the problem continues, use the technical stage from the server log.",
  [ConnectorSyncReason.GoogleHealthActivationFailed]:
    "Google Health is connected, but Nocturne could not finish the set-up. Imports continue. Check the server log if this message stays.",
};

const sourceEndMessages: Record<ConnectorSourceEnd, string> = {
  [ConnectorSourceEnd.MyLifeCloud]:
    "mylife Cloud ends, so mylife syncs can fail permanently. The data that is already in Nocturne stays. To get new data from CamAPS FX, use the Glooko connector. That data arrives about 2 hours late, so alerts on it are late too. The page of the mylife connector tells you more.",
};

/**
 * The sentence for a reason the server stored, or the generic failed line for none or an unknown
 * one. The read that failed follows it, with the status number of the answer: "(Profiles, 400)". A
 * `sourceEnd` that the server serves beside the reason adds its own sentences.
 */
export function syncReasonText(
  reason: ConnectorSyncReason | string | null | undefined,
  sourceEnd?: ConnectorSourceEnd | null,
  failedRead?: ConnectorFailedRead | null
): string {
  const text = [
    knownSyncReasonText(reason) ?? reasonMessages[ConnectorSyncReason.Failed],
    failedRead?.read ? `(${failedReadText(failedRead.read, failedRead.status)})` : undefined,
    ownMessage(sourceEndMessages, sourceEnd),
  ];
  return text.filter(Boolean).join(" ");
}

function failedReadText(read: ConnectorRead, status: number | null | undefined): string {
  const label = read === ConnectorRead.Treatments ? "Treatments" : dataTypeLabel(read);
  return status == null ? label : `${label}, ${status}`;
}

export function knownSyncReasonText(
  reason: ConnectorSyncReason | string | null | undefined
): string | undefined {
  return ownMessage(reasonMessages, reason);
}
