import { isIPv6 } from "net";

/**
 * How many connections of one address may be open with nobody signed in on them. A household, a
 * clinic or a camp behind one address opens a few at a time, each only until its sign-in is
 * answered, so 200 is far above what they need.
 */
export const MAX_WAITING_PER_ADDRESS = 200;

/** The connections that nobody has signed in on yet, counted for each address. */
export class WaitingConnections {
  private readonly groups = new Map<object, string>();
  private readonly counts = new Map<string, number>();

  /** Whether `address` may open one more. */
  hasRoom(address: string | null): boolean {
    return (this.counts.get(groupOf(address)) ?? 0) < MAX_WAITING_PER_ADDRESS;
  }

  add(connection: object, address: string | null): void {
    const group = groupOf(address);
    this.groups.set(connection, group);
    this.counts.set(group, (this.counts.get(group) ?? 0) + 1);
  }

  /** Stops counting a connection that closed or that somebody signed in on. */
  release(connection: object): void {
    const group = this.groups.get(connection);
    if (group === undefined) return;
    this.groups.delete(connection);
    const left = (this.counts.get(group) ?? 1) - 1;
    if (left > 0) this.counts.set(group, left);
    else this.counts.delete(group);
  }
}

/** What counts as one address: an IPv4 address, or the /64 network one IPv6 customer holds. */
function groupOf(address: string | null): string {
  const [bare = ""] = (address ?? "").split("%");
  if (!isIPv6(bare)) return bare;
  const mapped = /^::ffff:(\d+\.\d+\.\d+\.\d+)$/i.exec(bare);
  if (mapped) return mapped[1]!;

  const [head = "", tail] = bare.toLowerCase().split("::");
  const before = head.split(":").filter(Boolean);
  const after = (tail ?? "").split(":").filter(Boolean);
  // A dotted IPv4 ending takes the place of two groups.
  const written = before.length + after.length + (bare.includes(".") ? 1 : 0);
  const zeros = tail === undefined ? 0 : 8 - written;
  return [...before, ...Array<string>(zeros).fill("0"), ...after]
    .slice(0, 4)
    .map((group) => parseInt(group, 16).toString(16))
    .join(":");
}
