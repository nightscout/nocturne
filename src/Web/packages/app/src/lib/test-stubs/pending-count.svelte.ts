/**
 * The calls of a stubbed command that have not settled. Kit's count is `$state` too, so an effect
 * that calls a command while tracked runs again without end, in a test as in the app.
 */
export class PendingCount {
  current = $state(0);
}
