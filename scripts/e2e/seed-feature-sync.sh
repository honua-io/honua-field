#!/usr/bin/env bash
# Activate the editable feature and attachment fixture in a disposable Server database.
set -euo pipefail

if [[ $# -ne 4 ]]; then
    echo "Usage: $0 SERVER_CHECKOUT POSTGIS_CONTAINER DB_USER DATABASE" >&2
    exit 2
fi
seed_dir=$1/tests/seed
db=(docker exec -i "$2" psql -X -v ON_ERROR_STOP=1 -U "$3" -d "$4")

# The native edit gate requires a UUID identity index. Preserve the seed rows
# and their object IDs, supplying fixed UUIDs in place of the legacy text IDs.
sed \
    -e 's/mobile-offline-site-create-anchor/68910000-0000-4000-8000-000000000001/g' \
    -e 's/mobile-offline-site-conflict/68910000-0000-4000-8000-000000000002/g' \
    -e 's/mobile-offline-site-delete/68910000-0000-4000-8000-000000000003/g' \
    "$seed_dir/mobile-offline-demo-v1.sql" | "${db[@]}"
# The compatibility seed does not project the editable layer's global-ID field
# into Metadata v2. Declare it in the resource before the snapshot is hashed.
sed -n '/^CREATE OR REPLACE FUNCTION honua\.seed_metadata_v2_compat_snapshot()/,/^\$\$;/p' \
    "$seed_dir/client-compat-v1.sql" |
    sed "/'type', 'feature-dataset',/a\                    'editing', CASE WHEN layer_id IN (68910, 68930) THEN jsonb_build_object('globalIdField', 'globalid', 'supportsAttachments', layer_id = 68910) END," |
    "${db[@]}"
"${db[@]}" -1 -f - <<'SQL'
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
SELECT format('%I.%I', n.nspname, c.relname) AS feature_table
FROM pg_class c
JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE c.relname = 'features'
  AND c.relkind IN ('r', 'p')
  AND n.nspname IN ('honua', 'public')
ORDER BY CASE n.nspname WHEN 'honua' THEN 0 ELSE 1 END
LIMIT 1 \gset
UPDATE honua.services SET metadata = jsonb_set(metadata, '{accessPolicy,allowAnonymousWrite}', 'false')
WHERE service_name = 'mobile_offline_demo';
UPDATE honua.layers SET metadata = metadata || jsonb_build_object(
    'accessPolicy', COALESCE(metadata->'accessPolicy', '{}'::jsonb) || '{"allowAnonymous":true,"allowAnonymousWrite":false}'::jsonb,
    'annotations', COALESCE(metadata->'annotations', '{}'::jsonb) || '{"honua.io/attachments":"true"}'::jsonb)
WHERE layer_id = 68910;
-- Give the CRS regression its own empty layer with the editable point fixture's schema.
DELETE FROM honua.service_layers WHERE service_name = 'mobile_offline_demo' AND layer_id = 68930;
DELETE FROM :feature_table WHERE layer_id = 68930;
DELETE FROM honua.layer_fields WHERE layer_id = 68930;
DELETE FROM honua.layers WHERE layer_id = 68930;
INSERT INTO honua.layers (
    layer_id, layer_name, description, table_schema, table_name, primary_key_column,
    geometry_column, storage_options, storage_srid, temporal_column, geometry_type,
    srid, extent, default_visibility, enabled, metadata
)
SELECT 68930, 'Projected Field Sites', 'Web Mercator point layer for edit CRS verification.',
    table_schema, table_name, primary_key_column, geometry_column, storage_options, 3857,
    temporal_column, geometry_type, 3857,
    -- The catalog stores every layer's geographic extent as geometry(Polygon,4326).
    ST_MakeEnvelope(-123, 46, -121, 48, 4326), false, enabled,
    jsonb_build_object('accessPolicy', metadata->'accessPolicy')
FROM honua.layers WHERE layer_id = 68910;
INSERT INTO honua.layer_fields (
    layer_id, field_name, field_type, field_order, max_length, nullable, default_value, description
)
SELECT 68930, field_name, field_type, field_order, max_length, nullable, default_value, description
FROM honua.layer_fields WHERE layer_id = 68910;
INSERT INTO honua.service_layers (service_name, layer_id, layer_order)
VALUES ('mobile_offline_demo', 68930, 2);

-- Put a known ring by the Geometry editor’s default view for offline tap and drag checks.
DELETE FROM :feature_table WHERE layer_id = 68920 AND objectid = 6892003;
INSERT INTO :feature_table (objectid, layer_id, geometry, attributes)
VALUES (6892003, 68920,
        ST_GeomFromText('POLYGON((-157.81 21.31,-157.81 21.3104,-157.8096 21.3104,-157.8096 21.31,-157.81 21.31))', 4326),
        '{"globalid":"field-downloaded-snap","zone_name":"Snap fixture","zone_status":"active","sync_version":1}'::jsonb);

SELECT honua.seed_metadata_v2_compat_snapshot();
-- Provision the native edit indexes on the same physical relation resolved above.
DO $$
DECLARE
    feature_table regclass;
    fixture_layer integer;
    index_name text;
BEGIN
    SELECT c.oid::regclass INTO feature_table
    FROM pg_class c
    JOIN pg_namespace n ON n.oid = c.relnamespace
    WHERE c.relname = 'features'
      AND c.relkind IN ('r', 'p')
      AND n.nspname IN ('honua', 'public')
    ORDER BY CASE n.nspname WHEN 'honua' THEN 0 ELSE 1 END
    LIMIT 1;
    IF feature_table IS NULL THEN
        RAISE EXCEPTION 'Could not find a physical features table in schema honua or public';
    END IF;
    FOREACH fixture_layer IN ARRAY ARRAY[68910, 68930] LOOP
        index_name := 'idx_features_gid_' || md5(fixture_layer::text || ':globalid');
        EXECUTE format(
            'CREATE UNIQUE INDEX IF NOT EXISTS %I ON %s ((NULLIF(attributes->>%L, %L)::uuid)) WHERE layer_id = %s',
            index_name, feature_table, 'globalid', '', fixture_layer);
        IF NOT EXISTS (
            SELECT 1 FROM pg_index i
            JOIN pg_class c ON c.oid = i.indexrelid
            WHERE i.indrelid = feature_table
              AND c.relname = index_name
              AND i.indisunique AND i.indisvalid AND i.indisready
              AND NOT i.indnullsnotdistinct
              AND i.indnkeyatts = 1 AND i.indnatts = 1
              AND pg_get_expr(i.indexprs, i.indrelid)
                  = '(NULLIF((attributes ->> ''globalid''::text), ''''::text))::uuid'
              AND pg_get_expr(i.indpred, i.indrelid) = format('(layer_id = %s)', fixture_layer)
        ) THEN
            RAISE EXCEPTION 'The native edit fixture lacks the required GlobalID index for layer %', fixture_layer;
        END IF;
    END LOOP;
END;
$$;
SQL
