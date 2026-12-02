CREATE INDEX orders_station_asks ON orders(region_id,type_id,station_id,price,issued_ms,id)
    WHERE NOT bid AND state=0 AND vol_remaining>0;
