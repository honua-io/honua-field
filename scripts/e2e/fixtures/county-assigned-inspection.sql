-- Add an authenticated, single-layer form target in this disposable assigned-work
-- fixture. The seven-layer field_county catalog retains its public Query policy.
SELECT set_config('honua.county_fixture_layer', :'county_layer', true);

DO $$
DECLARE
    layer_id text := current_setting('honua.county_fixture_layer');
    publication_id text := 'pub-field-county-inspections-feature-' || layer_id;
    capabilities jsonb := '["Query","Create"]';
    snapshot record;
    patched jsonb;
    service jsonb;
    publication jsonb;
    annotations_path text[];
    next_etag text;
BEGIN
    IF layer_id = '69106' THEN
        capabilities := capabilities || '["Update"]'::jsonb;
    ELSIF layer_id NOT IN ('69101','69105','69107') THEN
        RAISE EXCEPTION 'Unsupported county assignment layer %', layer_id;
    END IF;
    FOR snapshot IN
        SELECT s.* FROM honua.metadata_v2_snapshots s
        JOIN honua.metadata_v2_current c USING (environment, revision)
    LOOP
        patched := snapshot.document;
        SELECT value INTO STRICT service FROM jsonb_array_elements(patched->'services')
        WHERE value #>> '{metadata,id}' = 'svc-field-county-feature';
        SELECT value INTO STRICT publication FROM jsonb_array_elements(patched->'publications')
        WHERE value #>> '{metadata,id}' = ('pub-field-county-feature-' || layer_id);
        SELECT ARRAY['resources', (ordinality - 1)::text, 'metadata', 'annotations']
        INTO STRICT annotations_path
        FROM jsonb_array_elements(patched->'resources') WITH ORDINALITY
        WHERE value #>> '{metadata,id}' = ('res-layer-' || layer_id);

        patched := jsonb_set(patched, annotations_path,
            coalesce(patched #> annotations_path, '{}'::jsonb) || '{"honua.io/attachments":"true"}'::jsonb);
        service := service || '{
            "metadata":{"id":"svc-field-county-inspections-feature","name":"field_county_inspections","title":"County asset inspections"},
            "protocols":["FeatureServer"], "enabledProtocols":["FeatureServer"],
            "accessPolicy":{"allowAnonymous":false,"allowAnonymousWrite":false}
        }'::jsonb || jsonb_build_object('publicationIds', jsonb_build_array(publication_id),
            'options', jsonb_build_object('capabilities', capabilities));
        publication := jsonb_set(publication, '{metadata,id}', to_jsonb(publication_id))
            || jsonb_build_object('serviceId', 'svc-field-county-inspections-feature', 'capabilities', capabilities);
        patched := jsonb_set(patched, '{services}', (patched->'services') || jsonb_build_array(service));
        patched := jsonb_set(patched, '{publications}', (patched->'publications') || jsonb_build_array(publication));
        next_etag := '"' || md5(patched::text) || '"';
        UPDATE honua.metadata_v2_snapshots s SET document = patched, etag = next_etag
        WHERE (s.environment, s.revision) = (snapshot.environment, snapshot.revision);
        UPDATE honua.metadata_v2_current c SET etag = next_etag
        WHERE (c.environment, c.revision) = (snapshot.environment, snapshot.revision);
    END LOOP;
END $$;
