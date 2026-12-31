/** The calls of a stubbed command that have not settled, reactive as Kit's own count is. */
export class PendingCount {
  current = $state(0);
}
