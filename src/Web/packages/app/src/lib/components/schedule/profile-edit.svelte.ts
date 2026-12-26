import { onDestroy } from "svelte";
import { editProfile, getProfileSummary } from "#lib/api/generated/profiles.generated.remote.js";
import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";

type EditRequest = Parameters<typeof editProfile>[0];

interface Options {
  profileName: () => string;
  /** The id of the settings row the shown values were read with; none when they cannot be changed */
  versionId: () => string | undefined;
  /** Shown when a refusal gives no reason of its own */
  saveError: () => string;
  /** Told when the editor opens and closes */
  onediting: (editing: boolean) => void;
}

/** The open and close, the save and the refusal of one card that edits a hand-entered profile. */
export function useProfileEdit(options: Options) {
  /**
   * The units the values are typed in and the version they were read from. Both stay as they were
   * when the editor opened, so a change of either meanwhile cannot relabel what was typed or hide a
   * conflict.
   */
  let open = $state.raw<{ units: "mg/dl" | "mmol"; versionId: string } | null>(null);
  let refusal = $state<string | null>(null);

  // The card goes away with its editor open when another profile is selected.
  let gone = false;
  onDestroy(() => {
    if (open) options.onediting(false);
    gone = true;
  });

  function start() {
    const versionId = options.versionId();
    if (!versionId) return;
    refusal = null;
    open = { units: glucoseUnits.current, versionId };
    options.onediting(true);
  }

  function close() {
    if (gone) return;
    open = null;
    options.onediting(false);
  }

  /** Saves and closes. Throws when the editor must stay open, with what was typed. */
  async function save(change: Omit<EditRequest, "profileName" | "versionId" | "glucoseUnits">) {
    if (!open) return;
    try {
      await editProfile({
        profileName: options.profileName(),
        versionId: open.versionId,
        glucoseUnits: open.units,
        ...change,
      });
    } catch (err) {
      if (errorStatus(err) !== 409) throw err;
      // The refusal tells the person to check the values, so the card shows the ones stored now.
      await getProfileSummary(undefined)
        .refresh()
        .catch(() => {});
      close();
      refusal = describeSubmitError(err, options.saveError());
      return;
    }
    close();
  }

  return {
    get open() {
      return open;
    },
    get refusal() {
      return refusal;
    },
    start,
    close,
    save,
  };
}
