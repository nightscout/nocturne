import { errorCode, errorOrigins, type ProblemCodeMessages } from "#lib/forms/submit-error.js";

/** The code of a request that has to approve an address on the server's private network. */
const NOT_APPROVED_CODE = "private_address_not_approved";

/** The addresses a refused save asks to approve, or undefined for any other rejection. */
export function addressesToApprove(err: unknown): string[] | undefined {
  return errorCode(err) === NOT_APPROVED_CODE ? errorOrigins(err) : undefined;
}

/** The host of `origin`, with its port when the address names one. */
export function addressHost(origin: string): string {
  return origin.replace(/^https?:\/\//i, "");
}

/** The sentence where the page cannot ask, or the address needs an approval again. */
export function privateAddressMessages(): ProblemCodeMessages {
  return {
    private_address_not_approved:
      "The connector uses an address on the private network of the server. Open the connector settings, save them and allow the address. Then try again.",
  };
}
