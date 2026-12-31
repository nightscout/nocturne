/**
 * Whether the newest release of Nocturne knows what the setup guide counts on: the plan that
 * `/setup` reads, `?create-token=` that opens the box for a token, Zukka in the list of apps, and
 * the app that a token is for as the name of a transmitter. 0.5.0 knows none of them. Change this
 * to `true` on the day that a release with all of them is out, and not when that code is on main:
 * until then, a text about it promises what nobody has.
 */
export const RELEASE_KNOWS_GUIDE: boolean = false;
