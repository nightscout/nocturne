-- One simulated day: a day of new readings lands in hot (and ref), 2% of the last 3 days' rows are
-- edited (as nocturne's flag and attribution writes do), then the mover moves the day that crossed
-- 30 days into cold, compresses, and VACUUMs hot. Run 10 times by 04b_cycles.sh.
\set ON_ERROR_STOP on
\pset pager off
\timing on
SELECT sim_end AS d0, sim_end + interval '1 day' AS d1, sim_end + interval '1 day' - interval '30 days' AS cutoff FROM sim.clock \gset
CREATE TEMP TABLE day AS SELECT * FROM sim.gen(:'d0', :'d1');
INSERT INTO public.sensor_glucose SELECT * FROM day;
INSERT INTO ref.sensor_glucose SELECT * FROM day;
UPDATE sim.clock SET sim_end = :'d1';
CREATE TEMP TABLE edits AS
  SELECT id FROM public.sensor_glucose TABLESAMPLE SYSTEM (5)
  WHERE "timestamp" > :'d1'::timestamptz - interval '3 days' AND random() < 0.4;
UPDATE public.sensor_glucose s SET is_duplicate = NOT is_duplicate, sys_updated_at = :'d1' FROM edits e WHERE s.id = e.id;
UPDATE ref.sensor_glucose s SET is_duplicate = NOT is_duplicate, sys_updated_at = :'d1' FROM edits e WHERE s.id = e.id;
SELECT count(*) AS inserted, (SELECT count(*) FROM edits) AS edited FROM day;
SET ROLE cloud_tiering;
CALL tiering.move('sensor_glucose', :'cutoff', NULL);
SELECT tiering.compress('sensor_glucose') AS chunks_compressed;
VACUUM public.sensor_glucose;
RESET ROLE;
SELECT sim.snap('cycle ' || :'d1');
