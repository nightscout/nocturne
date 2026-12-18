// Rule: Curtis RelaxDivergence (sim::pass_divergence, pass_jacobi,
// pass_project). The divergence of the wet-cell velocity field is taken with
// the velocity itself (velocity.wgsl), then a fixed number of Jacobi
// iterations on the pressure correction, then the projection. The first two
// iterations run with the velocity (`velocity_solve`) and the rest with the
// projection (`solve_tail`). An iteration count that pair does not cover
// (`gpu::solve_tail_iterations`) follows `velocity_divergence` instead, two
// per dispatch (`jacobi_pair_a` q -> q2, `jacobi_pair_b` q2 -> q;
// `jacobi_a`/`jacobi_b` run the last of an odd count), then `project`.
// Deviation from Curtis: fixed iteration count instead of a tolerance, same
// as the CPU reference. No deviation from the CPU reference.

fn jacobi_step(i: u32, q_in: u32, q_out: u32) {
    if wet(i) == 0.0 {
        scratch[q_out + i] = 0.0;
        return;
    }
    let nb = neighbours(i);
    scratch[q_out + i] = 0.25 * (scratch[q_in + nb.x] + scratch[q_in + nb.y] + scratch[q_in + nb.z] + scratch[q_in + nb.w] - scratch[so_div() + i]);
}

@compute @workgroup_size(256)
fn jacobi_a(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if i >= P.n { return; }
    jacobi_step(i, so_q(), so_q2());
}

@compute @workgroup_size(256)
fn jacobi_b(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if i >= P.n { return; }
    jacobi_step(i, so_q2(), so_q());
}

// Two Jacobi iterations per dispatch. A workgroup covers a 16x16 tile: it
// loads `q_in` over the tile and two cells around it, runs the first
// iteration over the tile and one cell around it (the ring its neighbours
// read) into workgroup memory, then the second over the tile into `q_out`.
// A ring cell is computed by each workgroup whose tile it borders, by the
// same instructions, so every tile reads the value the one-iteration pass
// would have written. The arithmetic is `jacobi_step`'s: sums of loads and
// one product, which no compiler can contract differently.
const JACOBI_TILE: u32 = 16u;
const JACOBI_IN: u32 = 20u;
const JACOBI_MID: u32 = 18u;
var<workgroup> jacobi_in: array<f32, 400>;
var<workgroup> jacobi_mid: array<f32, 324>;

// Tile-local index of grid cell `j` in a `side`-wide region whose first
// cell is (x0, y0).
fn jacobi_local(j: u32, x0: i32, y0: i32, side: u32) -> u32 {
    let w = P.width;
    return u32(i32(j / w) - y0) * side + u32(i32(j % w) - x0);
}

fn jacobi_pair(wg: vec3<u32>, lid: u32, q_in: u32, q_out: u32) {
    let w = i32(P.width);
    let h = i32(P.height);
    let x0 = i32(wg.x * JACOBI_TILE) - 2;
    let y0 = i32(wg.y * JACOBI_TILE) - 2;
    for (var c = lid; c < JACOBI_IN * JACOBI_IN; c += 256u) {
        let x = x0 + i32(c % JACOBI_IN);
        let y = y0 + i32(c / JACOBI_IN);
        var q = 0.0;
        if x >= 0 && y >= 0 && x < w && y < h {
            q = scratch[q_in + u32(y * w + x)];
        }
        jacobi_in[c] = q;
    }
    workgroupBarrier();
    for (var c = lid; c < JACOBI_MID * JACOBI_MID; c += 256u) {
        let x = x0 + 1 + i32(c % JACOBI_MID);
        let y = y0 + 1 + i32(c / JACOBI_MID);
        var q = 0.0;
        if x >= 0 && y >= 0 && x < w && y < h {
            let i = u32(y * w + x);
            if wet(i) != 0.0 {
                let nb = neighbours(i);
                q = 0.25 * (jacobi_in[jacobi_local(nb.x, x0, y0, JACOBI_IN)]
                    + jacobi_in[jacobi_local(nb.y, x0, y0, JACOBI_IN)]
                    + jacobi_in[jacobi_local(nb.z, x0, y0, JACOBI_IN)]
                    + jacobi_in[jacobi_local(nb.w, x0, y0, JACOBI_IN)]
                    - scratch[so_div() + i]);
            }
        }
        jacobi_mid[c] = q;
    }
    workgroupBarrier();
    let x = x0 + 2 + i32(lid % JACOBI_TILE);
    let y = y0 + 2 + i32(lid / JACOBI_TILE);
    if x >= w || y >= h { return; }
    let i = u32(y * w + x);
    if wet(i) == 0.0 {
        scratch[q_out + i] = 0.0;
        return;
    }
    let nb = neighbours(i);
    scratch[q_out + i] = 0.25 * (jacobi_mid[jacobi_local(nb.x, x0 + 1, y0 + 1, JACOBI_MID)]
        + jacobi_mid[jacobi_local(nb.y, x0 + 1, y0 + 1, JACOBI_MID)]
        + jacobi_mid[jacobi_local(nb.z, x0 + 1, y0 + 1, JACOBI_MID)]
        + jacobi_mid[jacobi_local(nb.w, x0 + 1, y0 + 1, JACOBI_MID)]
        - scratch[so_div() + i]);
}

@compute @workgroup_size(256)
fn jacobi_pair_a(
    @builtin(workgroup_id) wg: vec3<u32>,
    @builtin(local_invocation_index) lid: u32,
) {
    jacobi_pair(wg, lid, so_q(), so_q2());
}

@compute @workgroup_size(256)
fn jacobi_pair_b(
    @builtin(workgroup_id) wg: vec3<u32>,
    @builtin(local_invocation_index) lid: u32,
) {
    jacobi_pair(wg, lid, so_q2(), so_q());
}

// Reads only its own cell's velocity, so it writes the projected one over it
// in scratch; `advect` and `transfer` read it there, and `transfer` puts it
// back into state.
fn project_from(i: u32, q: u32) {
    let nb = neighbours(i);
    let u = scratch[so_u() + i] - 0.5 * (scratch[q + nb.y] - scratch[q + nb.x]);
    let v = scratch[so_v() + i] - 0.5 * (scratch[q + nb.w] - scratch[q + nb.z]);
    let b = bound_velocity(i, u, v);
    scratch[so_u() + i] = b.x;
    scratch[so_v() + i] = b.y;
}

// After an even iteration count the correction is in q.
@compute @workgroup_size(256)
fn project(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if i >= P.n { return; }
    project_from(i, so_q());
}

@compute @workgroup_size(256)
fn project_q2(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if i >= P.n { return; }
    project_from(i, so_q2());
}

// The Jacobi iterations after `velocity_solve`'s two (`P.jacobi_tail`, at
// most TAIL_MAX) and the projection, in one dispatch. A workgroup covers a
// 32x32 tile: it loads the correction over the tile and `tail + 1` cells
// around it, runs each iteration over a region one cell narrower than the
// last, alternating between two workgroup arrays, and projects the tile
// from the last one. A cell outside the tile is computed by every workgroup
// whose halo holds it, by these instructions, so each reads the value the
// one-iteration pass would have written. `tail_a` starts TAIL_MAX + 1 cells
// before the tile; `tail_b`, which first holds a region one cell narrower,
// one cell later.
const TAIL_MAX: u32 = 6u;
const TAIL_A: u32 = 46u;
const TAIL_B: u32 = 44u;
var<workgroup> tail_a: array<f32, 2116>;
var<workgroup> tail_b: array<f32, 1936>;

// The correction left, right, above and below cell (x, y) at index `c` of
// `tail_a`, clamped at the border to the cell itself as `neighbours` does.
fn tail_around_a(c: u32, x: i32, y: i32) -> vec4<f32> {
    return vec4<f32>(
        tail_a[select(c, c - 1u, x > 0)],
        tail_a[select(c, c + 1u, x + 1 < i32(P.width))],
        tail_a[select(c, c - TAIL_A, y > 0)],
        tail_a[select(c, c + TAIL_A, y + 1 < i32(P.height))],
    );
}

fn tail_around_b(c: u32, x: i32, y: i32) -> vec4<f32> {
    return vec4<f32>(
        tail_b[select(c, c - 1u, x > 0)],
        tail_b[select(c, c + 1u, x + 1 < i32(P.width))],
        tail_b[select(c, c - TAIL_B, y > 0)],
        tail_b[select(c, c + TAIL_B, y + 1 < i32(P.height))],
    );
}

@compute @workgroup_size(16, 16)
fn solve_tail(
    @builtin(workgroup_id) wg: vec3<u32>,
    @builtin(local_invocation_id) lid: vec3<u32>,
) {
    let w = i32(P.width);
    let h = i32(P.height);
    let tail = P.jacobi_tail;
    // Corner of `tail_a` on the grid.
    let ax = i32(wg.x * 32u) - i32(TAIL_MAX) - 1;
    let ay = i32(wg.y * 32u) - i32(TAIL_MAX) - 1;
    // Each invocation takes the cells of a region 16 apart from its own.
    for (var by = 0u; by < 3u; by++) {
        for (var bx = 0u; bx < 3u; bx++) {
            let cx = lid.x + 16u * bx;
            let cy = lid.y + 16u * by;
            let lo = TAIL_MAX - tail;
            let hi = TAIL_A - lo;
            let x = ax + i32(cx);
            let y = ay + i32(cy);
            if cx >= lo && cy >= lo && cx < hi && cy < hi && x >= 0 && y >= 0 && x < w && y < h {
                tail_a[cy * TAIL_A + cx] = scratch[so_q() + u32(y * w + x)];
            }
        }
    }
    workgroupBarrier();
    for (var j = 1u; j <= tail; j++) {
        let lo = TAIL_MAX - tail + j;
        let hi = TAIL_A - lo;
        let from_a = (j & 1u) == 1u;
        for (var by = 0u; by < 3u; by++) {
            for (var bx = 0u; bx < 3u; bx++) {
                let cx = lid.x + 16u * bx;
                let cy = lid.y + 16u * by;
                let x = ax + i32(cx);
                let y = ay + i32(cy);
                if cx >= lo && cy >= lo && cx < hi && cy < hi && x >= 0 && y >= 0 && x < w && y < h {
                    let i = u32(y * w + x);
                    let a = cy * TAIL_A + cx;
                    let b = (cy - 1u) * TAIL_B + cx - 1u;
                    var q = 0.0;
                    if wet(i) != 0.0 {
                        var n: vec4<f32>;
                        if from_a {
                            n = tail_around_a(a, x, y);
                        } else {
                            n = tail_around_b(b, x, y);
                        }
                        q = 0.25 * (n.x + n.y + n.z + n.w - scratch[so_div() + i]);
                    }
                    if from_a {
                        tail_b[b] = q;
                    } else {
                        tail_a[a] = q;
                    }
                }
            }
        }
        workgroupBarrier();
    }
    for (var by = 0u; by < 2u; by++) {
        for (var bx = 0u; bx < 2u; bx++) {
            let cx = TAIL_MAX + 1u + lid.x + 16u * bx;
            let cy = TAIL_MAX + 1u + lid.y + 16u * by;
            let x = ax + i32(cx);
            let y = ay + i32(cy);
            if x < w && y < h {
                let i = u32(y * w + x);
                var n: vec4<f32>;
                if (tail & 1u) == 0u {
                    n = tail_around_a(cy * TAIL_A + cx, x, y);
                } else {
                    n = tail_around_b((cy - 1u) * TAIL_B + cx - 1u, x, y);
                }
                let u = scratch[so_u() + i] - 0.5 * (n.y - n.x);
                let v = scratch[so_v() + i] - 0.5 * (n.w - n.z);
                let bound = bound_velocity(i, u, v);
                scratch[so_u() + i] = bound.x;
                scratch[so_v() + i] = bound.y;
            }
        }
    }
}
