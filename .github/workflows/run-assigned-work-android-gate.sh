#!/usr/bin/env bash
# Run only inside the pilot workflow's dedicated throwaway Android emulator.
set -euo pipefail
umask 077

source scripts/e2e/fixtures/android-oidc-server.sh
printf "%s\n" initial-server >> "$RUNNER_TEMP/assigned-work-stage.txt"
start_server
db=(docker exec -i "$container" psql -X -v ON_ERROR_STOP=1 -U postgres -d honua)
"${db[@]}" < scripts/e2e/fixtures/field-runtime-inspection.sql >/dev/null
sed -n '/^CREATE OR REPLACE FUNCTION honua\.seed_metadata_v2_compat_snapshot()/,/^\$\$;/p' \
    server-candidate/tests/seed/base-schema.sql | "${db[@]}" >/dev/null
service=field_inspections
layer=68950
scope=()
if [[ ${COUNTY_SIGN:-false} == true ]]; then
    service=field_county_inspections
    layer=69101
    scope+=(--county-service)
    "${db[@]}" -1 -v "county_assets=$(cat scripts/e2e/county/assets.json)" -f - < scripts/e2e/county/seed.sql >/dev/null
fi
"${db[@]}" -1 -f - < scripts/e2e/fixtures/activate-field-runtime-metadata.sql >/dev/null
if [[ ${COUNTY_SIGN:-false} == true ]]; then
    "${db[@]}" -1 -f - < scripts/e2e/fixtures/county-sign-inspection.sql >/dev/null
fi
printf "%s\n" restarting-with-seed >> "$RUNNER_TEMP/assigned-work-stage.txt"
kill "$server_pid"
wait "$server_pid" || true
server_pid=
start_server
printf "%s\n" importing-assigned-work-form >> "$RUNNER_TEMP/assigned-work-stage.txt"
printf 'X-API-Key: %s\n' "$(cat "$state/admin")" > "$state/admin-header"
python3 scripts/e2e/fixtures/write-field-runtime-workbook.py --assigned-work "$state/inspection.xlsx"
api=(curl --fail-with-body --silent --show-error --cacert "$state/tls.crt" -H @"$state/admin-header")
base=https://127.0.0.1:5191/api/v1/admin/forms
"${api[@]}" -F "file=@$state/inspection.xlsx" "$base/import?serviceId=$service&layerId=$layer" > "$state/draft.json"
version=$(jq -er '.version | select(type == "number" and . > 0)' "$state/draft.json")
printf "%s\n" publishing-assigned-work-form >> "$RUNNER_TEMP/assigned-work-stage.txt"
draft_url="$base/field_runtime_inspection/versions/$version"
printf 'If-Match: %s\n' "$(jq -er '.etag' "$state/draft.json")" > "$state/etag-header"
# This inspection uses the assigned asset's location.
jq -e '.package | .offlinePolicy.enabled = true | .submitPolicy.requiresGeometry = false' "$state/draft.json" > "$state/package.json"
"${api[@]}" -H @"$state/etag-header" -H 'Content-Type: application/json' -X PUT \
    --data-binary @"$state/package.json" "$draft_url" > /dev/null
if ! "${api[@]}" -X POST "$draft_url/publish" > "$state/published.json"; then
    jq -c '{title, errors: [.. | objects | select(has("code") and has("message")) | {code,message,path}]}' "$state/published.json" >&2 || true
    exit 1
fi
jq -e '.package | .offlinePolicy.enabled == true and .submitPolicy.requiresGeometry == false' "$state/published.json" >/dev/null
printf "%s\n" seeding-assigned-work-task >> "$RUNNER_TEMP/assigned-work-stage.txt"
python3 scripts/e2e/fixtures/seed-assigned-work.py "$state" "${scope[@]}" > "$state/task.json"

printf "%s\n" provisioning-device >> "$RUNNER_TEMP/assigned-work-stage.txt"
bash scripts/e2e/assigned-work-input/build.sh "$state/input"
serial=$(adb get-serialno)
trust_fixture_ca "$serial"
printf "%s\n" sign-in-and-cold-relaunch >> "$RUNNER_TEMP/assigned-work-stage.txt"
python3 scripts/e2e/run-assigned-work-android.py --serial "$serial" \
    --apk "$RUNNER_TEMP/assigned-work-apk/io.honua.collect-Signed.apk" --input-apk "$state/input/input.apk" \
    --url https://127.0.0.1:5191 --ca "$state/tls.crt" --tls-cert "$state/tls.crt" --tls-key "$state/tls.key" \
    --service "$(jq -r .serviceId "$state/task.json")" --task "$(jq -r .taskId "$state/task.json")" \
    --assignee "$(jq -r .assignee "$state/task.json")" --credentials "$state/worker.json" --report "$state/report.json"
printf "%s\n" final-readback >> "$RUNNER_TEMP/assigned-work-stage.txt"
jq --arg server "$(git -C server-candidate rev-parse HEAD)" \
   --arg archive "${PILOT_APK_ARTIFACT_DIGEST:?}" \
   --arg artifact "${PILOT_APK_ARTIFACT_ID:?}" \
   '. + {serverRevision: $server, apkArtifactArchiveSha256: $archive, apkArtifactId: $artifact}' "$state/report.json" \
   > "$RUNNER_TEMP/assigned-work-readback.json"

verify_inspection() {
    local expected_condition=$2
    [[ $expected_condition =~ ^[1-5]$ ]]
    task_id=$(jq -er '.taskId' "$1")
    inspection_id=$(jq -er '.inspectionId' "$1")
    [[ $task_id =~ ^[0-9a-f-]{36}$ && $inspection_id =~ ^[0-9a-f-]{36}$ ]]
    inspection_count=$("${db[@]}" -At -c \
        "SELECT count(*) FROM honua.asset_inspections WHERE task_id = '$task_id' HAVING bool_and(inspection_id = '$inspection_id' AND condition IS NOT DISTINCT FROM $expected_condition)")
    [[ $inspection_count == 1 ]]
}

run_native_inspection() {
    local source=$1 task_file=$2 receipt=$3 fixture=$4
    printf '%s\n' "installed-$source-inspection-and-photo" >> "$RUNNER_TEMP/assigned-work-stage.txt"
    python3 scripts/e2e/fixtures/seed-assigned-work.py "$state" "$fixture" > "$task_file"
    python3 scripts/e2e/check-assigned-inspection.py --state "$state" --serial "$serial" \
        --task "$task_file" --photo-source "$source" --report "$state/native-report.json" --diagnostics-dir "$RUNNER_TEMP"
    verify_inspection "$state/native-report.json" 4
    if [[ $fixture == --county-sign ]]; then
        local observed
        observed=$("${db[@]}" -At -v task_id="$task_id" \
            -v asset_id="$(jq -er .assetId "$task_file")" -v profile_id="$(jq -er .profileId "$task_file")" <<'SQL'
SELECT condition FROM honua.asset_inspections
WHERE task_id = :'task_id'::uuid AND profile_id = :'profile_id'::uuid AND asset_id = :'asset_id';
SQL
)
        [[ $observed == 4 ]]
    fi
    jq --arg server "$(git -C server-candidate rev-parse HEAD)" --argjson count "$inspection_count" \
       --arg apk "$(jq -er .apkSha256 "$state/report.json")" \
       '. + {serverRevision: $server, inspectionRows: $count, apkSha256: $apk}' "$state/native-report.json" > "$receipt"
}

if [[ ${COUNTY_SIGN:-false} == true ]]; then
    run_native_inspection camera "$state/camera-task.json" "$RUNNER_TEMP/assigned-work-native-camera-inspection.json" --county-sign
    exit 0
fi

run_native_inspection gallery "$state/native-task.json" "$RUNNER_TEMP/assigned-work-native-inspection.json" --inspection
run_native_inspection camera "$state/camera-task.json" "$RUNNER_TEMP/assigned-work-native-camera-inspection.json" --inspection

printf "%s\n" host-inspection-and-asset-request >> "$RUNNER_TEMP/assigned-work-stage.txt"
python3 scripts/e2e/fixtures/seed-assigned-work.py "$state" --inspection > "$state/host-task.json"
HONUA_ASSIGNED_WORK_FIXTURE="$state" MSBuildEnableWorkloadResolver=false \
    dotnet test tests/Honua.Field.Core.Tests/Honua.Field.Core.Tests.csproj -p:RestoreLockedMode=true \
    --filter FullyQualifiedName~AssignedWorkServerTests
verify_inspection "$state/host-report.json" 3
jq --arg server "$(git -C server-candidate rev-parse HEAD)" --argjson count "$inspection_count" \
   '. + {serverRevision: $server, inspectionRows: $count}' "$state/host-report.json" \
   > "$RUNNER_TEMP/assigned-work-host-receipts.json"

printf '%s\n' shared-device-sign-out-and-switch >> "$RUNNER_TEMP/assigned-work-stage.txt"
python3 scripts/e2e/fixtures/seed-assigned-work.py "$state" --worker-b > "$state/task-b.json"
python3 scripts/e2e/run-shared-device-android.py --serial "$serial" --state "$state" \
    --report "$RUNNER_TEMP/assigned-work-shared-device.json"
