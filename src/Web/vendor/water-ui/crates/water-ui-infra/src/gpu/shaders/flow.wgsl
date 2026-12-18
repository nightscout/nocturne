// Rules: Curtis FlowOutward and MovePigment (sim::pass_blur_h, pass_blur_v,
// pass_pigment_share, pass_advect). Separable box blur of the wet mask, then
// one gather pass that advects water and suspended pigment upwind, diffuses
// them between wet neighbours in proportion to depth, and removes water near
// the wet boundary (edge darkening, scaled by local depth and paper height).
// Deviations from Curtis are those of the CPU reference (water advected,
// pigment diffusion, depth- and height-scaled drain).
//
// The same gather stirs the suspended pigment, and only the pigment, with
// the standing-water swirl (sim::swirl_faces, domain::swirl; the technique
// is sudoaquarelle's): a drifting curl-noise current, tapered to nothing
// toward thin film and the wet edge. Two dispatches ahead of the gather
// leave its stream function in scratch (sim::swirl_stream_tick): the taper's
// distance field, then the corner values.
//
// Advect leaves water and suspended pigment in scratch.
//
// No deviation from the CPU reference.

@compute @workgroup_size(256)
fn blur_h(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if i >= P.n { return; }
    let w = i32(P.width);
    let radius = i32(P.blur_radius);
    let inv = 1.0 / f32(2 * radius + 1);
    let x = i32(i) % w;
    let row = i32(i) - x;
    var sum = 0.0;
    for (var dx = -radius; dx <= radius; dx++) {
        let sx = clamp(x + dx, 0, w - 1);
        sum += state[o_wet() + u32(row + sx)];
    }
    scratch[so_blur_tmp() + i] = sum * inv;
}

@compute @workgroup_size(256)
fn blur_v(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if i >= P.n { return; }
    let w = i32(P.width);
    let h = i32(P.height);
    let radius = i32(P.blur_radius);
    let inv = 1.0 / f32(2 * radius + 1);
    let x = i32(i) % w;
    let y = i32(i) / w;
    var sum = 0.0;
    for (var dy = -radius; dy <= radius; dy++) {
        let sy = clamp(y + dy, 0, h - 1);
        sum += scratch[so_blur_tmp() + u32(sy * w + x)];
    }
    scratch[so_blurred() + i] = sum * inv;
}

// blur_h, blur_v, sim::pass_pigment_share and advect in one dispatch, for a
// radius up to BLUR_MAX_RADIUS. A workgroup covers a 16x16 tile. Into
// workgroup memory it runs blur_h over the tile's columns for its rows and
// `radius` rows either side, and the pigment share of the tile and one cell
// around it; then blur_v over the tile from there, and advects each cell
// with its own blurred value and its neighbours' shares. Each value is
// blur_h's and blur_v's own sum, in their order, so the blurred mask is the
// two-pass one.
const BLUR_MAX_RADIUS: u32 = 8u;
var<workgroup> blur_rows: array<f32, 512>;
var<workgroup> tile_share: array<f32, 324>;

// Index of cell `j` in `tile_share` for the tile whose share region starts
// at cell (x0, y0).
fn share_index(j: u32, x0: i32, y0: i32) -> u32 {
    let w = P.width;
    return u32(i32(j / w) - y0) * 18u + u32(i32(j % w) - x0);
}

@compute @workgroup_size(256)
fn blur_advect(
    @builtin(workgroup_id) wg: vec3<u32>,
    @builtin(local_invocation_index) lid: u32,
) {
    let w = i32(P.width);
    let h = i32(P.height);
    let radius = i32(P.blur_radius);
    let inv = 1.0 / f32(2 * radius + 1);
    let x0 = i32(wg.x * 16u);
    let top = i32(wg.y * 16u);
    let y0 = top - radius;
    for (var c = lid; c < (16u + 2u * u32(radius)) * 16u; c += 256u) {
        let x = x0 + i32(c % 16u);
        let y = y0 + i32(c / 16u);
        if x < w && y >= 0 && y < h {
            var sum = 0.0;
            for (var dx = -radius; dx <= radius; dx++) {
                let sx = clamp(x + dx, 0, w - 1);
                sum += state[o_wet() + u32(y * w + sx)];
            }
            blur_rows[c] = sum * inv;
        }
    }
    for (var c = lid; c < 324u; c += 256u) {
        let x = x0 - 1 + i32(c % 18u);
        let y = top - 1 + i32(c / 18u);
        if x >= 0 && x < w && y >= 0 && y < h {
            tile_share[c] = pigment_share(u32(y * w + x));
        }
    }
    workgroupBarrier();
    let x = x0 + i32(lid % 16u);
    let y = top + i32(lid / 16u);
    if x >= w || y >= h { return; }
    var sum = 0.0;
    for (var dy = -radius; dy <= radius; dy++) {
        let sy = clamp(y + dy, 0, h - 1);
        sum += blur_rows[u32(sy - y0) * 16u + u32(x - x0)];
    }
    let i = u32(y * w + x);
    let nb = neighbours(i);
    let share_at = vec4<f32>(
        tile_share[share_index(nb.x, x0 - 1, top - 1)],
        tile_share[share_index(nb.y, x0 - 1, top - 1)],
        tile_share[share_index(nb.z, x0 - 1, top - 1)],
        tile_share[share_index(nb.w, x0 - 1, top - 1)],
    );
    advect_cell(i, sum * inv, tile_share[share_index(i, x0 - 1, top - 1)], share_at);
}

fn diffusion_weight(i: u32, j: u32, coef: f32, pi: f32) -> f32 {
    if j == i || wet(j) == 0.0 {
        return 0.0;
    }
    return coef * 0.25 * min((pi + state[o_p() + j]) * 0.5 / P.diffusion_depth, 1.0);
}

// sim::pass_pigment_share at cell `j`. The velocity is the projected one,
// which the solve leaves in scratch.
fn pigment_share(j: u32) -> f32 {
    if wet(j) == 0.0 {
        return 1.0;
    }
    let nb = neighbours(j);
    let pj = state[o_p() + j];
    var given = (abs(scratch[so_u() + j]) + abs(scratch[so_v() + j])) * P.dt;
    given += swirl_out(swirl_faces(j)) * P.dt;
    for (var t = 0u; t < 4u; t++) {
        given += diffusion_weight(j, nb[t], P.pigment_diffusion, pj);
    }
    if given > 1.0 {
        return 1.0 / given;
    }
    return 1.0;
}

// `blurred` is the blurred wet mask at `i`; `share` is the pigment share of
// `i` and `share_at` of its left, right, upper and lower neighbours. The
// velocity is the projected one, which the solve leaves in scratch.
fn advect_cell(i: u32, blurred: f32, share: f32, share_at: vec4<f32>) {
    let k_count = P.pigment_count;
    if wet(i) == 0.0 {
        scratch[so_p() + i] = state[o_p() + i];
        for (var k = 0u; k < k_count; k++) {
            scratch[so_g(k) + i] = state[o_g(k) + i];
        }
        return;
    }
    let nb = neighbours(i);
    let l = nb.x; let r = nb.y; let up = nb.z; let dn = nb.w;
    let ui = scratch[so_u() + i];
    let vi = scratch[so_v() + i];
    let in_l = select(0.0, max(scratch[so_u() + l], 0.0) * P.dt, l != i);
    let in_r = select(0.0, max(-scratch[so_u() + r], 0.0) * P.dt, r != i);
    let in_u = select(0.0, max(scratch[so_v() + up], 0.0) * P.dt, up != i);
    let in_d = select(0.0, max(-scratch[so_v() + dn], 0.0) * P.dt, dn != i);
    let flow_in = vec4<f32>(in_l, in_r, in_u, in_d);
    let pi = state[o_p() + i];
    // What the cell gives its neighbours and takes from each, every share
    // scaled by its giver's factor.
    let faces = swirl_faces(i);
    let stirred_in = swirl_in(faces);
    var given = (abs(ui) + abs(vi)) * P.dt;
    given += swirl_out(faces) * P.dt;
    var taken = vec4<f32>(0.0);
    for (var t = 0u; t < 4u; t++) {
        let wj = diffusion_weight(i, nb[t], P.pigment_diffusion, pi);
        given += wj;
        taken[t] = share_at[t] * (flow_in[t] + stirred_in[t] * P.dt + wj);
    }
    let keep_g = max(1.0 - share * given, 0.0);
    for (var k = 0u; k < k_count; k++) {
        let base = o_g(k);
        let ng = state[base + i] * keep_g + taken.x * state[base + l] + taken.y * state[base + r] + taken.z * state[base + up] + taken.w * state[base + dn];
        scratch[so_g(k) + i] = max(ng, 0.0);
    }
    let keep = 1.0 - (abs(ui) + abs(vi)) * P.dt;
    let wl = diffusion_weight(i, l, P.water_diffusion, pi);
    let wr = diffusion_weight(i, r, P.water_diffusion, pi);
    let wu = diffusion_weight(i, up, P.water_diffusion, pi);
    let wd = diffusion_weight(i, dn, P.water_diffusion, pi);
    let pl = state[o_p() + l];
    let pr = state[o_p() + r];
    let pu = state[o_p() + up];
    let pd = state[o_p() + dn];
    var np = pi * keep + in_l * pl + in_r * pr + in_u * pu + in_d * pd;
    np += wl * (pl - pi) + wr * (pr - pi) + wu * (pu - pi) + wd * (pd - pi);
    let drain = clamp(pi / DRAIN_DEPTH, DRAIN_MIN, DRAIN_MAX) * (1.5 - state[o_h() + i]);
    np -= P.flow_outward_eta * (1.0 - blurred) * drain * P.dt;
    scratch[so_p() + i] = clamp(np, 0.0, P.max_water_depth);
}

// After blur_h and blur_v, for a blur wider than BLUR_MAX_RADIUS.
@compute @workgroup_size(256)
fn advect(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if i >= P.n { return; }
    let nb = neighbours(i);
    let share_at = vec4<f32>(pigment_share(nb.x), pigment_share(nb.y), pigment_share(nb.z), pigment_share(nb.w));
    advect_cell(i, scratch[so_blurred() + i], pigment_share(i), share_at);
}

// Mirrors swirl::SWIRL_DRIFT_SKEW, swirl::SWIRL_FACE_LIMIT and
// grid::MAX_TICK.
const SWIRL_DRIFT_SKEW: f32 = 0.618;
const SWIRL_FACE_LIMIT: f32 = 0.5;
const MAX_TICK: f32 = 16777216.0;

fn swirl_lattice(x: i32, y: i32, seed: u32) -> f32 {
    var h = (bitcast<u32>(x) * 0x8DA6B343u) ^ (bitcast<u32>(y) * 0xD8163841u) ^ (seed * 0xCB1AB31Fu);
    h = h ^ (h >> 16u);
    h = h * 0x7FEB352Du;
    h = h ^ (h >> 15u);
    h = h * 0x846CA68Bu;
    h = h ^ (h >> 16u);
    return f32(h >> 8u) * (1.0 / 16777216.0);
}

fn swirl_value_noise(qx: f32, qy: f32, seed: u32) -> f32 {
    let fx = floor(qx);
    let fy = floor(qy);
    let ix = i32(fx);
    let iy = i32(fy);
    let tx = qx - fx;
    let ty = qy - fy;
    let sx = tx * tx * (3.0 - 2.0 * tx);
    let sy = ty * ty * (3.0 - 2.0 * ty);
    let a = swirl_lattice(ix, iy, seed);
    let b = swirl_lattice(ix + 1, iy, seed);
    let c = swirl_lattice(ix, iy + 1, seed);
    let d = swirl_lattice(ix + 1, iy + 1, seed);
    return a + (b - a) * sx + (c - a) * sy + (a - b - c + d) * sx * sy;
}

fn swirl_blocks(j: u32) -> bool {
    return wet(j) == 0.0 || state[o_p() + j] < P.swirl_depth;
}

// sim::pass_swirl_distance_h.
@compute @workgroup_size(256)
fn swirl_distance_h(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if i >= P.n { return; }
    let w = i32(P.width);
    let r = i32(P.swirl_radius_x);
    let x = i32(i) % w;
    let row = i32(i) - x;
    var d = 1.0;
    for (var k = 0; k <= r; k++) {
        let a = x - k;
        let b = x + k;
        let block_a = a < 0 || swirl_blocks(u32(row + max(a, 0)));
        let block_b = b >= w || swirl_blocks(u32(row + min(b, w - 1)));
        if block_a || block_b {
            d = f32(k) * P.swirl_inv_x;
            break;
        }
    }
    scratch[so_div() + i] = d;
}

// sim::pass_swirl_distance_v at cell (x, y).
fn swirl_distance_v(x: i32, y: i32) -> f32 {
    let w = i32(P.width);
    let h = i32(P.height);
    let r = i32(P.swirl_radius_y);
    var d = scratch[so_div() + u32(y * w + x)];
    for (var k = 1; k <= r; k++) {
        let dy = f32(k) * P.swirl_inv_y;
        if dy >= d {
            break;
        }
        let up = y - k;
        let dn = y + k;
        var far_up = 0.0;
        if up >= 0 { far_up = scratch[so_div() + u32(up * w + x)]; }
        d = min(d, max(dy, far_up));
        var far_dn = 0.0;
        if dn < h { far_dn = scratch[so_div() + u32(dn * w + x)]; }
        d = min(d, max(dy, far_dn));
    }
    return d;
}

// The taper distance of the 17x17 cells whose corners a `swirl_stream`
// workgroup owns: its 16x16 tile and the row and column before it.
var<workgroup> stream_distance: array<f32, 289>;

// Taper of cell (x, y) for the workgroup whose `stream_distance` starts at
// cell (x0, y0).
fn swirl_taper(x: i32, y: i32, x0: i32, y0: i32) -> f32 {
    if x < 0 || y < 0 || x >= i32(P.width) || y >= i32(P.height) {
        return 0.0;
    }
    let t = stream_distance[u32(y - y0) * 17u + u32(x - x0)];
    return t * t * (3.0 - 2.0 * t);
}

// sim::pass_swirl_distance_v and sim::pass_swirl_stream in one dispatch. A
// workgroup owns a 16x16 tile of cell corners: it takes the distance of the
// cells around them into workgroup memory, then the stream function of each
// corner from there.
@compute @workgroup_size(16, 16)
fn swirl_stream(
    @builtin(workgroup_id) wg: vec3<u32>,
    @builtin(local_invocation_id) lid: vec3<u32>,
) {
    let x0 = i32(wg.x * 16u) - 1;
    let y0 = i32(wg.y * 16u) - 1;
    for (var by = 0u; by < 2u; by++) {
        for (var bx = 0u; bx < 2u; bx++) {
            let lx = lid.x + 16u * bx;
            let ly = lid.y + 16u * by;
            let cell_x = x0 + i32(lx);
            let cell_y = y0 + i32(ly);
            if lx < 17u && ly < 17u && cell_x >= 0 && cell_y >= 0 && cell_x < i32(P.width) && cell_y < i32(P.height) {
                stream_distance[ly * 17u + lx] = swirl_distance_v(cell_x, cell_y);
            }
        }
    }
    workgroupBarrier();
    let cx = wg.x * 16u + lid.x;
    let cy = wg.y * 16u + lid.y;
    let cw = P.width + 1u;
    if cx >= cw || cy > P.height { return; }
    let c = cy * cw + cx;
    let x = i32(cx);
    let y = i32(cy);
    let taper = min(min(swirl_taper(x - 1, y - 1, x0, y0), swirl_taper(x, y - 1, x0, y0)), min(swirl_taper(x - 1, y, x0, y0), swirl_taper(x, y, x0, y0)));
    var psi = 0.0;
    if taper != 0.0 {
        let t = state[o_tick()] * P.swirl_drift;
        let seed = u32(state[o_swirl_seed()]);
        let n = swirl_value_noise(f32(cx) * P.swirl_step_x + t, f32(cy) * P.swirl_step_y + t * SWIRL_DRIFT_SKEW, seed);
        psi = taper * (P.swirl_scale * (n - 0.5));
    }
    scratch[so_psi() + c] = psi;
}

// sim::swirl_faces: the swirl flux through the left, right, upper and lower
// faces of cell `i`, positive along +x and +y, from the stream function
// `swirl_stream` wrote. Two cells sharing a face read the same two corners.
fn swirl_faces(i: u32) -> vec4<f32> {
    if P.swirl_scale == 0.0 {
        return vec4<f32>(0.0);
    }
    let cw = P.width + 1u;
    let x = i % P.width;
    let y = i / P.width;
    let tl = scratch[so_psi() + y * cw + x];
    let tr = scratch[so_psi() + y * cw + x + 1u];
    let bl = scratch[so_psi() + (y + 1u) * cw + x];
    let br = scratch[so_psi() + (y + 1u) * cw + x + 1u];
    return clamp(vec4<f32>(bl - tl, br - tr, -(tr - tl), -(br - bl)), vec4<f32>(-SWIRL_FACE_LIMIT), vec4<f32>(SWIRL_FACE_LIMIT));
}

// sim::swirl_out and sim::swirl_in: what the faces carry out of their cell,
// and into it through each.
fn swirl_out(s: vec4<f32>) -> f32 {
    return max(-s.x, 0.0) + max(s.y, 0.0) + max(-s.z, 0.0) + max(s.w, 0.0);
}

fn swirl_in(s: vec4<f32>) -> vec4<f32> {
    return vec4<f32>(max(s.x, 0.0), max(-s.y, 0.0), max(s.z, 0.0), max(-s.w, 0.0));
}

// sim::step's closing `grid.tick = (grid.tick + 1).min(MAX_TICK)`, run by
// the tick's last dispatch; nothing in that dispatch reads the tick.
fn advance_clock() {
    state[o_tick()] = min(state[o_tick()] + 1.0, MAX_TICK);
}
