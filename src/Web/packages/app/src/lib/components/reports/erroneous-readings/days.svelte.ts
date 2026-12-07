import { ErroneousEpisodeKind, type ErroneousReadingsDay } from "#lib/api/index.js";
import { plural } from "#lib/utils/plural.js";

/** What a day's card says under its date, e.g. "2 episodes · 29 invalid readings · 1 on its own". */
export function daySummary(day: ErroneousReadingsDay): string {
  const parts: string[] = [];
  const episodes = day.episodes?.length ?? 0;
  if (episodes > 0) parts.push(plural(episodes, ["# episode", "# episodes"]));
  const readings = (day.episodes ?? []).filter((e) => e.kind === ErroneousEpisodeKind.Readings).length;
  const alone = day.isolatedReadingMills?.length ?? 0;
  const invalid = day.invalidReadings ?? 0;
  if (readings > 0 || alone > 0) parts.push(plural(invalid, ["# invalid reading", "# invalid readings"]));
  if (alone > 0) parts.push(plural(alone, ["# on its own", "# on their own"]));
  return parts.join(" · ");
}
