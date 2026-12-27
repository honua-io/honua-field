-- Run in a single transaction against the disposable Field fixture.
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.relname = 'features'
          AND c.relkind IN ('r', 'p')
          AND n.nspname IN ('honua', 'public')
    ) THEN
        RAISE EXCEPTION 'Could not find a physical features table in schema honua or public';
    END IF;
END;
$$;
-- Older pinned servers can keep the base table in public while exposing honua.features
-- as a view; newer servers store the base table directly in honua.features.
SELECT n.nspname AS feature_schema,
       format('%I.%I', n.nspname, c.relname) AS feature_table
FROM pg_class c
JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE c.relname = 'features'
  AND c.relkind IN ('r', 'p')
  AND n.nspname IN ('honua', 'public')
ORDER BY CASE n.nspname WHEN 'honua' THEN 0 ELSE 1 END
LIMIT 1 \gset

CREATE TEMP TABLE county_layers ON COMMIT DROP AS
SELECT id, name, type, assets FROM jsonb_to_recordset(:'county_assets'::jsonb)
    AS l(id integer, name text, type text, assets jsonb);

INSERT INTO honua.services (service_name, description, srid, supported_formats, capabilities, service_extent, metadata)
VALUES ('field_county', 'Synthetic county evaluation assets', 4326, ARRAY['JSON','GeoJSON'], ARRAY['Query'],
        ST_MakeEnvelope(-156.49,20.87,-156.45,20.91,4326),
        '{"accessPolicy":{"allowAnonymous":true,"allowAnonymousWrite":false}}');

INSERT INTO honua.layers (layer_id, layer_name, description, table_schema, table_name,
    primary_key_column, geometry_column, storage_options, storage_srid, geometry_type,
    srid, extent, default_visibility, enabled, metadata)
SELECT id, name, 'Synthetic county evaluation assets',
       :'feature_schema',
       'features', 'objectid', 'geometry', '{"attributesColumn":"attributes"}', 4326,
       type, 4326, ST_MakeEnvelope(-156.49,20.87,-156.45,20.91,4326), true, true,
       '{"accessPolicy":{"allowAnonymous":true,"allowAnonymousWrite":false}}'::jsonb
FROM county_layers;

INSERT INTO honua.service_layers (service_name, layer_id, layer_order)
SELECT 'field_county', id, (row_number() OVER (ORDER BY id) - 1)::integer FROM county_layers;

INSERT INTO honua.layer_fields (layer_id, field_name, field_type, field_order, nullable)
SELECT id, f.name, CASE WHEN id = 69106 AND f.name = 'condition' THEN 'Integer' ELSE f.type END, f.position, false
FROM county_layers CROSS JOIN (VALUES ('objectid','Integer',0), ('asset_code','String',1),
    ('name','String',2), ('condition','String',3), ('shape','Geometry',4)) AS f(name,type,position);

INSERT INTO honua.layer_fields (layer_id, field_name, field_type, field_order, nullable)
VALUES (69106, 'last_inspected', 'DateTime', 5, false),
       (69105, 'catch_basin', 'String', 5, false);

INSERT INTO :feature_table (layer_id, objectid, geometry, attributes)
SELECT id, (asset->>'objectid')::bigint, ST_SetSRID(ST_GeomFromGeoJSON(asset->'geometry'),4326),
       asset - 'geometry' - 'objectid'
FROM county_layers CROSS JOIN LATERAL jsonb_array_elements(assets) AS a(asset);

SELECT honua.seed_metadata_v2_compat_snapshot();
