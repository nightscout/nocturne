/**
 * Whether the newest release of Nocturne knows the links of the setup guide: the plan that `/setup`
 * reads, and `?create-token=` that opens the box for a token. 0.5.0 knows neither. Change this to
 * `true` on the day that a release with both is out, and not when that code is on main: until then,
 * a text about it promises what nobody has.
 */
export const RELEASE_KNOWS_GUIDE: boolean = false;
