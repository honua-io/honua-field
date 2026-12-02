SELECT coalesce(json_agg(json_build_object(
    'taskId', task_id, 'inspectionId', inspection_id, 'observedAt', observed_at,
    'condition', condition, 'name', answers->>'name'
) ORDER BY observed_at), '[]'::json)
FROM honua.asset_inspections WHERE profile_id = :'profile_id'::uuid AND asset_id = :'asset_id';
