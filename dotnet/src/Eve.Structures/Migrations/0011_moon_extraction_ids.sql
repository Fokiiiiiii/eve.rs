CREATE SEQUENCE moon_extraction_id_seq OWNED BY structure_moon_extractions.extraction_id;
CREATE SEQUENCE moon_extraction_calendar_id_seq OWNED BY structure_moon_extractions.calendar_event_id;

SELECT setval('moon_extraction_id_seq', GREATEST(COALESCE(MAX(extraction_id), 0), 1),
              COALESCE(MAX(extraction_id), 0) >= 1)
FROM structure_moon_extractions;
SELECT setval('moon_extraction_calendar_id_seq', GREATEST(COALESCE(MAX(calendar_event_id), 0), 1),
              COALESCE(MAX(calendar_event_id), 0) >= 1)
FROM structure_moon_extractions;
