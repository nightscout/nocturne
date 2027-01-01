import { NIGHTSCOUT_OFF, type Plan, type PlanStep } from "./plan.js";
import { PRODUCTS, product, type DataKind, type ProductId, type StepKind } from "./products.js";

/**
 * An account that is on in Nocturne and that the plan does not want as it is: with the new source
 * of the doses, a dose counts two times.
 */
export interface StillOn {
  readonly what: ProductId;
  /** Who has the doses in this plan. Missing when only the readings come from two places. */
  readonly doses?: ProductId;
  /** That source already sends them. */
  readonly dosesAreOn?: boolean;
  /**
   * Only this account has the glucose now, so it keeps that until this source shows a reading. It
   * is the account itself when no other source of the plan has the glucose.
   */
  readonly glucose?: ProductId;
  /** The step of the plan that says what to leave off. Without one, the plan has no place for it. */
  readonly step?: string;
}

/** An id starts with what the step is about, and that can be more than the product. */
export const isStepOf = (account: ProductId, id: string) =>
  id.split("/", 1)[0].split("+").includes(account);

/** Nightscout turned on in the first-run setup, and on a site that exists. */
const ON_IN_SETUP: readonly StepKind[] = ["connect-in-setup", "connect-nightscout-in-setup"];
const TURNS_ON: readonly StepKind[] = ["turn-on-connector", "connect-nightscout", ...ON_IN_SETUP];

const kindOf = (id: string) => id.split("/")[1];
const turnsOn = (account: ProductId, id: string) =>
  isStepOf(account, id) &&
  TURNS_ON.some((kind) => kind === kindOf(id)) &&
  // The last part of a move connects another account, and its steps name Nightscout too.
  (account !== "nightscout" || kindOf(id) !== "turn-on-connector");

const isOn = (account: ProductId, done: readonly string[]) =>
  done.some((id) => turnsOn(account, id)) &&
  (account !== "nightscout" || !done.includes(NIGHTSCOUT_OFF));

/** What the last step of the account asked the person to leave off. */
function leftOff(account: ProductId, done: readonly string[]): readonly string[] {
  const last = done.find(
    (id) =>
      kindOf(id) === "enter-account" &&
      (account === "nightscout" ? id.startsWith("nightscout/") : isStepOf(account, id))
  );
  return last?.split("/")[2]?.split("+") ?? [];
}

/** The account is on and sends this data. */
export function brings(account: ProductId, data: DataKind, done: readonly string[]): boolean {
  const off = leftOff(account, done);
  return (
    product(account).carries.includes(data) &&
    isOn(account, done) &&
    !off.includes(data) &&
    (!off.includes(`${data}-nightscout`) || done.includes(NIGHTSCOUT_OFF))
  );
}

const isTreatment = (kind: DataKind) => kind !== "glucose";

/** Who brings the doses in the place of the account of this step, when the step leaves them off. */
const dosesOfOther = ({ leavesOff = [] }: PlanStep, done: readonly string[]) =>
  leavesOff.find(
    ({ kind, untilNightscoutIsOff }) =>
      isTreatment(kind) && !(untilNightscoutIsOff && done.includes(NIGHTSCOUT_OFF))
  )?.by;

/** Each account that has doses. Nightscout goes first when the plan does not say who stays on. */
const ACCOUNTS: readonly ProductId[] = [
  "nightscout",
  ...PRODUCTS.filter(
    ({ id, role, carries }) =>
      id !== "nightscout" && role === "account" && carries.some(isTreatment)
  ).map(({ id }) => id),
];

export function stillOn(
  plan: Plan,
  done: readonly string[],
  isConnected: (source: ProductId) => boolean
): StillOn[] {
  const steps = plan.chapters.flatMap((chapter) => chapter.steps);
  const hasDosesNow = (what: ProductId) =>
    brings(what, "insulin", done) || brings(what, "carbs", done);
  const on = ACCOUNTS.filter((what) => isOn(what, done));
  const lastWithDoses = on.filter(hasDosesNow).at(-1);
  const withDoses = (doses: ProductId) => ({
    doses,
    dosesAreOn: isConnected(doses) || hasDosesNow(doses),
  });

  return on.flatMap((what): StillOn[] => {
    const hasDoses = hasDosesNow(what);
    const other = plan.glucoseBy === what ? undefined : plan.glucoseBy;
    const otherShows =
      other !== undefined &&
      isConnected(other) &&
      (product(other).role !== "account" || brings(other, "glucose", done));
    const glucose = brings(what, "glucose", done) && !otherShows ? (other ?? what) : undefined;

    const out = plan.leftOut.find((each) => each.what === what);
    if (!out && steps.some((step) => step.product === what)) {
      const step = steps.find(({ product: id, kind }) => id === what && kind === "enter-account");
      const doses = step && !done.includes(step.id) ? dosesOfOther(step, done) : undefined;
      return step && doses && hasDoses
        ? [{ what, ...withDoses(doses), glucose, step: step.id }]
        : [];
    }

    const doses = out?.doses ?? plan.dosesBy ?? lastWithDoses;
    if (hasDoses && doses && doses !== what) return [{ what, ...withDoses(doses), glucose }];
    // Nothing else has its doses, or it has only the glucose. Nightscout is no answer any more.
    const onlyReadings = !hasDoses || what === "nightscout";
    if (!onlyReadings || !other || !brings(what, "glucose", done)) return [];
    return otherShows ? [{ what }] : what === "nightscout" ? [{ what, glucose }] : [];
  });
}

/** What is done when the person turned the account off: its steps are to do again. */
export function withoutAccount(
  account: ProductId,
  done: readonly string[],
  hosting?: string
): string[] {
  const own = done.filter((id) => turnsOn(account, id));
  // The first-run setup runs one time, so it stays done, as if it had connected nothing.
  const setup = own.some((id) => ON_IN_SETUP.some((kind) => kind === kindOf(id)));
  const rest = done.filter((id) =>
    account === "nightscout" ? !own.includes(id) : !isStepOf(account, id)
  );
  return setup && hosting
    ? [...rest, `${[hosting, "nocturne"].sort().join("+")}/skip-source-in-setup`]
    : rest;
}

/** What is done when the person left only the glucose of the account on. */
export const withOnlyGlucose = (account: ProductId, done: readonly string[]): string[] => [
  ...done.filter((id) => !(isStepOf(account, id) && kindOf(id) === "enter-account")),
  `${account}/enter-account/insulin+carbs`,
];
