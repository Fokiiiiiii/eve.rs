-- The box covers the wreck's radius. The tractor query checks the exact three-dimensional distance afterwards.
CREATE INDEX space_items_tractor_wreck_idx
    ON space_items USING gist (box(point(x - radius, y - radius), point(x + radius, y + radius)))
    WHERE group_id = 186;
