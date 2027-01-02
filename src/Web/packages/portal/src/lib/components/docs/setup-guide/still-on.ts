import { NIGHTSCOUT_OFF, type Plan, type PlanStep } from "./plan.js";
import { PRODUCTS, product, type DataKind, type ProductId, type StepKind } from "./products.js";

/**
 * What a person must do with an account that is on and that does not fit the plan:
 *
 * - `step`: the plan keeps it, and a step says what to leave off. Until then, a dose counts two
 *   times.
 * - `glucose`: only its glucose stays on, because no other source shows it now.
 * - `off`: turn it off.
 * - `switches`: an earlier plan left off its doses, and this plan wants them.
 * - `later`: nothing now. It goes off when another source shows the glucose.
 */
export type Form = "step" | "glucose" | "off" | "switches" | "later";

export interface StillOn {
  readonly what: ProductId;
  readonly form: Form;
  /** Who has the doses in this plan. Missing when no other source has them. */
  readonly doses?: ProductId;
  /** That source already sends them. */
  readonly dosesAreOn?: boolean;
  /** Who is to show the glucose that only this account has now. Itself when the plan has no other. */
  readonly glucose?: ProductId;
  readonly step?: string;
  /** Nobody else brings its doses, so they stop. */
  readonly losesDoses?: boolean;
}

/** An id starts with what the step is about, and that can be more than the product. */
const ownerOf = (id: string): readonly string[] => id.split("/", 1)[0].split("+");
export const isStepOf = (account: ProductId, id: string) => ownerOf(id).includes(account);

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
  const last = done.find((id) => isEntered(account, id));
  return last?.split("/")[2]?.split("+") ?? [];
}

/** The account is on and sends this data. */
export function brings(account: ProductId, data: DataKind, done: readonly string[]): boolean {
  const off = leftOff(account, done);
  return (
    product(account).carries.includes(data) &&
    isOn(account, done) &&
    !off.includes(data) &&
    !off.includes(`${data}-nightscout`)
  );
}

const isTreatment = (kind: DataKind) => kind !== "glucose";

/** Who brings the doses in the place of the account of this step, when the step leaves them off. */
const dosesOfOther = ({ leavesOff = [] }: PlanStep) =>
  leavesOff.find(({ kind }) => isTreatment(kind))?.by;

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
    const hasGlucose = brings(what, "glucose", done);
    const other = plan.glucoseBy === what ? undefined : plan.glucoseBy;
    const otherShows =
      other !== undefined &&
      isConnected(other) &&
      (product(other).role !== "account" || brings(other, "glucose", done));
    const glucose = hasGlucose && !otherShows ? (other ?? what) : undefined;

    const out = plan.leftOut.find((each) => each.what === what);
    const own = steps.filter((step) => step.product === what);
    const entered = own.find(({ kind }) => kind === "enter-account");
    const isOpen = entered !== undefined && !done.includes(entered.id);
    if (!out && own.length > 0) {
      const doses = isOpen ? dosesOfOther(entered) : undefined;
      if (doses && hasDoses) {
        return [{ what, form: "step", ...withDoses(doses), glucose, step: entered!.id }];
      }
      // The first-run setup connected it, so no step says what to leave off.
      const by = plan.dosesBy;
      if (!entered && what !== "nightscout" && hasDoses && by && by !== what) {
        return [{ what, form: "glucose", ...withDoses(by), glucose: glucose ?? what }];
      }
      const wants = plan.dosesBy === what && leftOff(what, done).includes("insulin");
      return wants && !isOpen ? [{ what, form: "switches" }] : [];
    }

    const doses = out?.doses ?? plan.dosesBy ?? lastWithDoses;
    if (hasDoses && doses && doses !== what) {
      return [{ what, form: glucose ? "glucose" : "off", ...withDoses(doses), glucose }];
    }
    // Nothing else has its doses, or it has only the glucose. Nightscout is no answer any more.
    if (!hasGlucose || !other || (hasDoses && what !== "nightscout")) return [];
    return [{ what, form: otherShows ? "off" : "later", glucose, losesDoses: hasDoses }];
  });
}

/** What is done when the person turned the account off: its steps are to do again. */
export function withoutAccount(account: ProductId, done: readonly string[]): string[] {
  const own = done.filter((id) => turnsOn(account, id));
  // The first-run setup of that site runs one time, so it stays done, as if it connected nothing.
  const setups = own
    .filter((id) => ON_IN_SETUP.some((kind) => kind === kindOf(id)))
    .map((id) => {
      const hosting = ownerOf(id).filter((part) => part !== account);
      return `${[...hosting, "nocturne"].sort().join("+")}/skip-source-in-setup`;
    });
  const rest = done.filter((id) =>
    account === "nightscout" ? !own.includes(id) && !isEntered(account, id) : !isStepOf(account, id)
  );
  return [...rest, ...setups];
}

const isEntered = (account: ProductId, id: string) =>
  kindOf(id) === "enter-account" &&
  (account === "nightscout" ? id.startsWith("nightscout/") : isStepOf(account, id));

const ONLY_GLUCOSE = "insulin+carbs";

/** What is done when the person left only the glucose of the account on. */
export const withOnlyGlucose = (account: ProductId, done: readonly string[]): string[] => [
  ...done.filter((id) => !isEntered(account, id)),
  `${account}/enter-account/${ONLY_GLUCOSE}`,
];

/** What is done when all the switches of the account are on again. */
export const withAllSwitches = (account: ProductId, done: readonly string[]): string[] =>
  done.filter((id) => !isEntered(account, id));

const WAITS = "-nightscout";

/** The same step when what waited for the end of Nightscout is on, except for these kinds. */
export function afterNightscout(id: string, staysOff: (kind: string) => boolean = () => false) {
  const [owner, kind, off = ""] = id.split("/");
  if (!off.includes(WAITS)) return id;
  const left = off.split("+").flatMap((each) => {
    const data = each.replace(WAITS, "");
    return data === each || staysOff(data) ? [data] : [];
  });
  return [owner, kind, ...(left.length > 0 ? [left.join("+")] : [])].join("/");
}

/**
 * What is done after the step that turns Nightscout off: each account has what is on now, so that
 * it is still right when the person connects Nightscout again. When the plan has an account no
 * more, the step did not turn its switches on.
 */
export const afterNightscoutOff = (
  { turnsOn: turnedOn = [] }: PlanStep,
  done: readonly string[]
): string[] =>
  done.map((id) => {
    if (kindOf(id) !== "enter-account") return id;
    const kinds = turnedOn.find(({ product: account }) => isStepOf(account, id))?.kinds ?? [];
    return afterNightscout(id, (kind) => !kinds.some((on) => on === kind));
  });

/** The person left the doses of the account off for an earlier plan. */
export const hasDosesOff = (account: ProductId, done: readonly string[]) =>
  done.includes(`${account}/enter-account/${ONLY_GLUCOSE}`);

/** Each finished step that says what an account sends, also of an account that the plan has not. */
export function idsOfAccounts(): string[] {
  const forms = [
    "",
    "/glucose",
    `/${ONLY_GLUCOSE}`,
    "/glucose+insulin+carbs",
    "/glucose+insulin-nightscout+carbs-nightscout",
    "/glucose-nightscout+insulin+carbs",
    "/glucose-nightscout+insulin-nightscout+carbs-nightscout",
  ];
  return [
    NIGHTSCOUT_OFF,
    "nightscout/connect-nightscout",
    ...ACCOUNTS.flatMap((account) =>
      [account, [account, "nightscout"].sort().join("+")].flatMap((owner) => [
        `${owner}/turn-on-connector`,
        ...forms.map((form) => `${owner}/enter-account${form}`),
      ])
    ),
  ];
}
