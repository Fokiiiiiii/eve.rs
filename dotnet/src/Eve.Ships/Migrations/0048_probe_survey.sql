-- Preserve the flight and the launch-time assay while the owner is away.
ALTER TABLE scan_probes ADD COLUMN survey text;
