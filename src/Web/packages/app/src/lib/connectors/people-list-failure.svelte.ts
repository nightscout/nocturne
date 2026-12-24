import { ConnectorSyncReason, type ConnectorPeopleResult } from "#lib/api/index.js";

/**
 * Why a press of "Show people" gave no list, or null when it did. Its own words, because the
 * sentences of a sync say what the next sync does.
 */
export function peopleListFailure(result: ConnectorPeopleResult): string | null {
  if (result.people) return null;
  if (!result.supported) return "Nocturne cannot show the people of this connector.";
  if (result.signInNeeded)
    return "Enter the username and password of the account. Then select Show people again.";

  switch (result.reason) {
    case ConnectorSyncReason.SignInCredentialsRefused:
      return "The service did not accept the sign-in. Check the username and the password. More failed sign-ins can lock the account.";
    case ConnectorSyncReason.SignInWrongServer:
      return "The account is not on the selected server. Change Server or Region, then try again.";
    case ConnectorSyncReason.SignInAccountLocked:
      return "The service locked the account after too many failed sign-ins. Wait, or unlock the account on the website of the service.";
    case ConnectorSyncReason.SignInAccountActionRequired:
      return "The account needs your action. Sign in on the app or website of the service and do the steps that it shows.";
    case ConnectorSyncReason.UnreadableSettings:
      return "Nocturne cannot read the saved settings. Enter them again.";
    default:
      return "Nocturne could not get the list of people from the service. Try again later.";
  }
}
