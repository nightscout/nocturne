import { BolusType, type Bolus } from "#lib/api/index.js";

type BolusParts = {
  [F in "bolusType" | "insulin" | "immediateInsulin" | "duration"]?: Bolus[F] | null;
};

/** `Bolus.MaxExtendedDuration` of the server, which reads a longer one as not known. */
const LONGEST_MINUTES = 12 * 60;

export const isExtended = (type: BolusParts["bolusType"]) =>
  type === BolusType.Square || type === BolusType.Dual;

/**
 * Why a dialog holds the save of an extended bolus, one text for each reason. Without its parts
 * insulin on board counts all of it as given at its start, so a new bolus needs them. A stored one
 * can lack them, because its source did not send them, and is held only when it had them.
 */
export function missingBolusParts(bolus: BolusParts, stored?: BolusParts): string[] {
  if (!isExtended(bolus.bolusType)) return [];
  const { insulin, immediateInsulin: atOnce, duration } = bolus;
  const reasons: string[] = [];

  if (bolus.bolusType === BolusType.Dual) {
    if (atOnce == null) {
      if (!stored) {
        reasons.push(
          'Enter the insulin given at once. If you do not know it, select "Normal" as the bolus type.'
        );
      } else if (stored.immediateInsulin != null) {
        reasons.push("Enter the insulin given at once. You cannot remove it from this bolus.");
      }
    } else if (atOnce < 0 || (insulin != null && atOnce > insulin)) {
      reasons.push("The insulin given at once must be from 0 U to all the insulin of the bolus.");
    }
  }

  if (duration == null || duration <= 0) {
    if (!stored || (stored.duration ?? 0) > 0) {
      reasons.push("Enter the duration of the extended part.");
    }
  } else if (duration > LONGEST_MINUTES && duration !== stored?.duration) {
    reasons.push("Enter a duration of 12 hours (720 minutes) or less.");
  }
  return reasons;
}
