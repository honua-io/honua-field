-- Add an authenticated, sign-only form target in this disposable assigned-work
-- fixture. The seven-layer field_county catalog retains its public Query policy.
DO $$
DECLARE
    snapshot record;
    patched jsonb;
    service jsonb;
    publication jsonb;
    annotations_path text[];
    next_etag text;
BEGIN
    FOR snapshot IN
        SELECT s.* FROM honua.metadata_v2_snapshots s
        JOIN honua.metadata_v2_current c USING (environment, revision)
    LOOP
        patched := snapshot.document;
        SELECT value INTO STRICT service FROM jsonb_array_elements(patched->'services')
        WHERE value #>> '{metadata,id}' = 'svc-field-county-feature';
        SELECT value INTO STRICT publication FROM jsonb_array_elements(patched->'publications')
        WHERE value #>> '{metadata,id}' = 'pub-field-county-feature-69101';
        SELECT ARRAY['resources', (ordinality - 1)::text, 'metadata', 'annotations']
        INTO STRICT annotations_path
        FROM jsonb_array_elements(patched->'resources') WITH ORDINALITY
        WHERE value #>> '{metadata,id}' = 'res-layer-69101';

        patched := jsonb_set(patched, annotations_path,
            coalesce(patched #> annotations_path, '{}'::jsonb) || '{"honua.io/attachments":"true"}'::jsonb);
        service := service || '{
            "metadata":{"id":"svc-field-county-inspections-feature","name":"field_county_inspections","title":"County sign inspections"},
            "publicationIds":["pub-field-county-inspections-feature-69101"],
            "protocols":["FeatureServer"], "enabledProtocols":["FeatureServer"],
            "options":{"capabilities":["Query","Create"]},
            "accessPolicy":{"allowAnonymous":false,"allowAnonymousWrite":false}
        }'::jsonb;
        publication := jsonb_set(publication, '{metadata,id}', '"pub-field-county-inspections-feature-69101"')
            || '{"serviceId":"svc-field-county-inspections-feature","capabilities":["Query","Create"]}'::jsonb;
        patched := jsonb_set(patched, '{services}', (patched->'services') || jsonb_build_array(service));
        patched := jsonb_set(patched, '{publications}', (patched->'publications') || jsonb_build_array(publication));
        next_etag := '"' || md5(patched::text) || '"';
        UPDATE honua.metadata_v2_snapshots s SET document = patched, etag = next_etag
        WHERE (s.environment, s.revision) = (snapshot.environment, snapshot.revision);
        UPDATE honua.metadata_v2_current c SET etag = next_etag
        WHERE (c.environment, c.revision) = (snapshot.environment, snapshot.revision);
    END LOOP;
END $$;
