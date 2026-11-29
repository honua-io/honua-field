#!/usr/bin/env bash
# Activate the editable feature and attachment fixture in a disposable Server database.
set -euo pipefail

if [[ $# -ne 4 ]]; then
    echo "Usage: $0 SERVER_CHECKOUT POSTGIS_CONTAINER DB_USER DATABASE" >&2
    exit 2
fi
seed_dir=$1/tests/seed
db=(docker exec -i "$2" psql -X -v ON_ERROR_STOP=1 -U "$3" -d "$4")

"${db[@]}" < "$seed_dir/mobile-offline-demo-v1.sql"
# The compatibility seed does not project the editable layer's global-ID field
# into Metadata v2. Declare it in the resource before the snapshot is hashed.
sed -n '/^CREATE OR REPLACE FUNCTION honua\.seed_metadata_v2_compat_snapshot()/,/^\$\$;/p' \
    "$seed_dir/client-compat-v1.sql" |
    sed "/'type', 'feature-dataset',/a\                    'editing', CASE WHEN layer_id IN (68910, 68930) THEN jsonb_build_object('globalIdField', 'globalid', 'supportsAttachments', layer_id = 68910) END," |
    "${db[@]}"
"${db[@]}" -1 -f - <<'SQL'
UPDATE honua.services SET metadata = jsonb_set(metadata, '{accessPolicy,allowAnonymousWrite}', 'false')
WHERE service_name = 'mobile_offline_demo';
UPDATE honua.layers SET metadata = metadata || jsonb_build_object(
    'accessPolicy', COALESCE(metadata->'accessPolicy', '{}'::jsonb) || '{"allowAnonymous":true,"allowAnonymousWrite":false}'::jsonb,
    'annotations', COALESCE(metadata->'annotations', '{}'::jsonb) || '{"honua.io/attachments":"true"}'::jsonb)
WHERE layer_id = 68910;
-- Give the CRS regression its own empty layer with the editable point fixture's schema.
DELETE FROM honua.service_layers WHERE service_name = 'mobile_offline_demo' AND layer_id = 68930;
DELETE FROM features WHERE layer_id = 68930;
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

SELECT honua.seed_metadata_v2_compat_snapshot();
SQL
