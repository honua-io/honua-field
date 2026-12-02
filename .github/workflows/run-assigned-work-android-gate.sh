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
"${db[@]}" -1 -f - < scripts/e2e/fixtures/activate-field-runtime-metadata.sql >/dev/null
printf "%s\n" restarting-with-seed >> "$RUNNER_TEMP/assigned-work-stage.txt"
kill "$server_pid"
wait "$server_pid" || true
server_pid=
start_server
printf "%s\n" importing-assigned-work-form >> "$RUNNER_TEMP/assigned-work-stage.txt"
printf 'X-API-Key: %s\n' "$(cat "$state/admin")" > "$state/admin-header"
python3 scripts/e2e/fixtures/write-field-runtime-workbook.py --assigned-work "$state/inspection.xlsx"
api=(curl --fail --silent --show-error --cacert "$state/tls.crt" -H @"$state/admin-header")
base=https://127.0.0.1:5191/api/v1/admin/forms
"${api[@]}" -F "file=@$state/inspection.xlsx" "$base/import?serviceId=field_inspections&layerId=68950" > "$state/draft.json"
version=$(jq -er '.version | select(type == "number" and . > 0)' "$state/draft.json")
printf "%s\n" publishing-assigned-work-form >> "$RUNNER_TEMP/assigned-work-stage.txt"
"${api[@]}" -X POST "$base/field_runtime_inspection/versions/$version/publish" > /dev/null
printf "%s\n" seeding-assigned-work-task >> "$RUNNER_TEMP/assigned-work-stage.txt"
python3 scripts/e2e/fixtures/seed-assigned-work.py "$state" > "$state/task.json"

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

printf "%s\n" host-inspection-and-asset-request >> "$RUNNER_TEMP/assigned-work-stage.txt"
python3 scripts/e2e/fixtures/seed-assigned-work.py "$state" --inspection > "$state/host-task.json"
HONUA_ASSIGNED_WORK_FIXTURE="$state" MSBuildEnableWorkloadResolver=false \
    dotnet test tests/Honua.Field.Core.Tests/Honua.Field.Core.Tests.csproj --no-restore \
    --filter FullyQualifiedName~AssignedWorkServerTests
task_id=$(jq -er '.taskId' "$state/host-report.json")
inspection_id=$(jq -er '.inspectionId' "$state/host-report.json")
[[ $task_id =~ ^[0-9a-f-]{36}$ && $inspection_id =~ ^[0-9a-f-]{36}$ ]]
inspection_count=$("${db[@]}" -At -c \
    "SELECT count(*) FROM honua.asset_inspections WHERE task_id = '$task_id' HAVING bool_and(inspection_id = '$inspection_id')")
[[ $inspection_count == 1 ]]
jq --arg server "$(git -C server-candidate rev-parse HEAD)" --argjson count "$inspection_count" \
   '. + {serverRevision: $server, inspectionRows: $count}' "$state/host-report.json" \
   > "$RUNNER_TEMP/assigned-work-host-receipts.json"
