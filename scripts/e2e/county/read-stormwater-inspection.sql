SELECT coalesce(json_agg(json_build_object(
    'taskId', task_id, 'inspectionId', inspection_id, 'assetId', asset_id,
    'basin', answers->>'catch_basin', 'observation', answers->>'name'
)), '[]'::json)
FROM honua.asset_inspections WHERE profile_id = :'profile_id'::uuid AND asset_id = :'asset_id';
