# Disk projection for prod with and without the hot/cold split. Inputs are prod facts from the task;
# ratios: sensor_glucose 10x and aps_snapshots 4.6x measured here (cold bytes vs today's layout);
# temp_basals 8x and pump/uploader_snapshots 4.6x are ASSUMED (narrow rows like glucose; JSON like aps).
# Growth is split across tables in proportion to their current size (assumption). Hot = last 30 days.
tables = {"aps_snapshots": (26.0, 4.6), "sensor_glucose": (17.0, 10.0), "temp_basals": (8.0, 8.0),
          "pump_snapshots": (7.5, 4.6), "uploader_snapshots": (7.5, 4.6)}
total0, eur = 80.0, 0.057
def size(days, g, tiered):
    other = total0 - sum(s for s, _ in tables.values())
    out = other + g * days * other / total0
    for name, (s, r) in tables.items():
        gi = g * s / total0
        now = s + gi * days
        if name in tiered:
            hot = min(now, gi * 30)
            out += hot + (now - hot) / r
        else:
            out += now
    return out
scen = {"none": set(), "glucose+aps (measured)": {"aps_snapshots", "sensor_glucose"}, "all five (3 ratios assumed)": set(tables)}
print("| growth GB/day | tiered | now (after move) | 12 months | 24 months | saved at 12 / 24 months | Volume EUR/month saved at 12 / 24 | EUR saved over 24 months |")
print("|---|---|---|---|---|---|---|---|")
for g in (0.4, 0.5):
    for label, t in scen.items():
        a0, a12, a24 = size(0, g, t), size(365, g, t), size(730, g, t)
        n12, n24 = size(365, g, set()), size(730, g, set())
        cum = sum((size(d, g, set()) - size(d, g, t)) for d in range(0, 730, 30)) * eur  # GB-months
        print(f"| {g} | {label} | {a0:.0f} GB | {a12:.0f} GB | {a24:.0f} GB | {n12-a12:.0f} / {n24-a24:.0f} GB | {(n12-a12)*eur:.1f} / {(n24-a24)*eur:.1f} | {cum:.0f} |")
