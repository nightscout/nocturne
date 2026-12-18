// Rule: Curtis TransferPigment plus evaporation, capillary absorption and
// drying (sim::pass_transfer). Each cell touches only its own index: it reads
// water from advect's scratch and the projected velocity from the solve's,
// takes the suspended pigment from advect's scratch too, and writes all
// three back into state. The saturation it leaves goes to scratch, where
// `capillary` reads it at the cell's neighbours. Deviations from Curtis shared with the CPU reference:
// deposition follows the settle rule (a thinning film settles hard, while a
// deep film still settles by density and stains by staining power), flow
// speed keeps pigment suspended, and lift needs water and grows with flow.
// Deviation from Curtis: absorption is a transfer that takes the water it
// adds to the fibres out of the film, so the sheet cannot manufacture water.
// No deviation from the CPU reference.

fn transfer_cell(i: u32) {
    let p = scratch[so_p() + i];
    let u = scratch[so_u() + i];
    let v = scratch[so_v() + i];
    if wet(i) == 0.0 {
        state[o_p() + i] = p;
        state[o_u() + i] = u;
        state[o_v() + i] = v;
        scratch[so_s() + i] = state[o_s() + i];
        for (var k = 0u; k < P.pigment_count; k++) {
            state[o_g(k) + i] = scratch[so_g(k) + i];
        }
        return;
    }
    let h = state[o_h() + i];
    let m = state[o_m() + i];
    let dry_rate = state[o_dry_rate()];
    let w = smoothstep(P.wet_lo, P.wet_hi, p);
    let settle_gate = P.settle_base + P.dry_deposition * pow(1.0 - w, P.settle_curve);
    let speed = sqrt(u * u + v * v);
    let lift_flow = w * (P.lift_still + (1.0 - P.lift_still) * min(speed * P.lift_flow_gain, 1.0));
    for (var k = 0u; k < P.pigment_count; k++) {
        let coef = pigments[k];
        let gi = o_g(k) + i;
        let di = o_d(k) + i;
        let g = scratch[so_g(k) + i];
        let d = state[di];
        let carry = clamp(1.0 - speed * P.carry * (P.carry_reach - coef.density), P.carry_min, 1.0);
        let settle = coef.density * (settle_gate + P.wet_settle * w) + P.stain_bite * coef.staining_power * w;
        var down = g * (1.0 - h * coef.granulation) * settle * carry * P.deposition_rate * P.dt;
        var up = d * (1.0 + (h - 1.0) * coef.granulation) * coef.density / coef.staining_power * P.lift_rate * lift_flow * P.dt;
        // An exchange moves no more than its source holds.
        down = clamp(down, 0.0, g);
        up = clamp(up, 0.0, d);
        state[di] = d + down - up;
        state[gi] = g + up - down;
    }
    let boost = 1.0 + P.mask_evaporation * (1.0 - m);
    let evap = (P.evaporation * dry_rate + state[o_settle_share()] * p) * boost * P.dt;
    var np = max(p - evap, 0.0);
    let c = state[o_c() + i];
    let s = state[o_s() + i];
    let absorbed = min(min(P.capillary_absorb * state[o_dry_rate()] * P.dt, max(c - s, 0.0)), np);
    scratch[so_s() + i] = min(s + absorbed, c);
    np -= absorbed;
    var nu = u;
    var nv = v;
    if np < P.dry_threshold {
        for (var k = 0u; k < P.pigment_count; k++) {
            let gi = o_g(k) + i;
            let di = o_d(k) + i;
            state[di] += state[gi];
            state[gi] = 0.0;
        }
        np = 0.0;
        state[o_wet() + i] = 0.0;
        nu = 0.0;
        nv = 0.0;
    }
    state[o_u() + i] = nu;
    state[o_v() + i] = nv;
    state[o_p() + i] = np;
}

@compute @workgroup_size(256)
fn transfer(@builtin(global_invocation_id) gid: vec3<u32>) {
    let i = gid.x;
    if i >= P.n { return; }
    transfer_cell(i);
}
