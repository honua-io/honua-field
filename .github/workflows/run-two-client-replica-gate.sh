#!/usr/bin/env bash
# Run on a disposable Android CI host with emulator-5554 booted.
set -euo pipefail
umask 077
receipts="$RUNNER_TEMP/two-client-replica"
mkdir -p "$receipts"
sdk_version=$(python3 -c 'import xml.etree.ElementTree as ET; print(ET.parse("Directory.Packages.props").findtext(".//HonuaSdkDotNetTrainVersion", "").strip())')
jq -n --arg field "$(git rev-parse HEAD)" \
    --arg server "$(git -C server-candidate rev-parse HEAD)" --arg version "$sdk_version" \
    '{field:$field,sdkSource:"nuget.org",server:$server,sdkVersion:$version}' > "$receipts/provenance.json"

source scripts/e2e/fixtures/android-oidc-server.sh
second=
startup_stage=server-before-seeding
finish_fixture() {
    local code=$?
    if [[ $code != 0 && -n $startup_stage && ! -f "$receipts/startup.json" ]]; then
        jq -n --arg stage "$startup_stage" --argjson status "$code" \
            '{stage:$stage,exitStatus:$status}' > "$receipts/startup.json" || true
    fi
    if [[ -n $second ]]; then kill "$second" 2>/dev/null || true; fi
    cleanup
}
trap finish_fixture EXIT
start_replica_fixture() {
    local stage=$1 http
    if start_server 'Capabilities__Experimental__sync.offline__Enabled=true'; then
        return 0
    fi
    http=$(curl -s -o /dev/null -w '%{http_code}' --cacert "$state/tls.crt" --max-time 5 \
        https://127.0.0.1:5191/healthz/ready || true)
    jq -n --arg stage "$stage" --arg http "$http" '{stage:$stage,readyHttpStatus:$http}' > "$receipts/startup.json"
    return 1
}
start_replica_fixture server-before-seeding
startup_stage=seed-site
db=(docker exec -i "$container" psql -X -v ON_ERROR_STOP=1 -U postgres -d honua)
"${db[@]}" < scripts/e2e/fixtures/field-runtime-inspection.sql >/dev/null
bash scripts/e2e/seed-feature-sync.sh server-candidate "$container" postgres honua >/dev/null
# Exercise independent readback on an authenticated layer in this disposable fixture.
"${db[@]}" -1 -f - >/dev/null <<'SQL'
UPDATE honua.services SET metadata = jsonb_set(metadata, '{accessPolicy,allowAnonymous}', 'false')
WHERE service_name = 'mobile_offline_demo';
UPDATE honua.layers SET metadata = jsonb_set(metadata, '{accessPolicy,allowAnonymous}', 'false')
WHERE layer_id = 68910;
SELECT honua.seed_metadata_v2_compat_snapshot();
SQL
kill "$server_pid"
wait "$server_pid" || true
server_pid=
startup_stage=server-after-seeding
start_replica_fixture server-after-seeding

# Verify both ordinary workers can register a replica for the selected site before booting device B.
startup_stage=worker-preflight
PYTHONPATH=scripts/e2e python3 - "$state" "$receipts" <<'PY'
from pathlib import Path
import json
import runpy
import sys

state = Path(sys.argv[1])
credentials = runpy.run_path("scripts/e2e/fixtures/seed-assigned-work.py")["worker_credentials"]
gate = runpy.run_path("scripts/e2e/check-two-client-replicas.py")
fixture = gate["Fixture"](5191, state / "tls.crt")
gate["require_private_site"](fixture)
profiles = []
for user in ("worker-a", "worker-b"):
    login = credentials(state, user, roles=("data-editor:mobile_offline_demo",))
    headers, profile = fixture.sign_in(login)
    assert gate["read_site"](fixture, headers) == gate["SEED_NAME"]
    gate["verify_replica_access"](fixture, headers)
    (state / (user + ".json")).write_text(json.dumps(login))
    profiles.append(profile)
for identity in ("actorId", "personalActorId"):
    assert profiles[0][identity] != profiles[1][identity]
(Path(sys.argv[2]) / "worker-preflight.json").write_text(json.dumps({
    "workers": [p["actorId"] for p in profiles], "scopedReplicaCreateReadUnregister": True,
    "anonymousSiteReadDenied": True,
}, indent=2) + "\n")
PY
startup_stage=worker-input-build
bash scripts/e2e/assigned-work-input/build.sh "$state/input"

startup_stage=worker-b-provision
"$ANDROID_HOME/cmdline-tools/latest/bin/avdmanager" create avd --name worker-b \
    --package 'system-images;android-33;google_apis;x86_64' --device pixel_2 <<< no
startup_stage=worker-b-boot
"$ANDROID_HOME/emulator/emulator" -avd worker-b -port 5556 -memory 1536 -cores 2 \
    -gpu swiftshader_indirect -no-window -no-snapshot -no-boot-anim -noaudio \
    -no-metrics -camera-back none > "$state/worker-b-emulator.log" 2>&1 &
second=$!
ready=false
for ((i=0; i<180; i++)); do
    if ! kill -0 "$second" 2>/dev/null; then break; fi
    if [[ $(timeout 6 adb -s emulator-5556 shell getprop sys.boot_completed 2>/dev/null | tr -d '\r') == 1 ]]; then
        ready=true
        break
    fi
    sleep 2
done
if [[ $ready != true ]]; then
    process=running
    if ! kill -0 "$second" 2>/dev/null; then
        code=0
        wait "$second" || code=$?
        process="exited-$code"
    fi
    transport=$(timeout 5 adb -s emulator-5556 get-state 2>/dev/null || true)
    case "$transport" in device|offline|unauthorized) ;; *) transport=unavailable ;; esac
    jq -n --arg process "$process" --arg transport "$transport" \
        '{stage:"worker-b-boot",process:$process,adb:$transport}' > "$receipts/startup.json"
    echo "Second Android device failed to boot ($process, adb $transport)" >&2
    exit 1
fi
startup_stage=worker-b-setup
for setting in window_animation_scale transition_animation_scale animator_duration_scale; do
    adb -s emulator-5556 shell settings put global "$setting" 0
done
adb -s emulator-5556 shell input keyevent 82
for serial in emulator-5554 emulator-5556; do
    startup_stage="fixture-trust-$serial"
    trust_fixture_ca "$serial"
done
startup_stage=""

python3 scripts/e2e/check-two-client-replicas.py "$RUNNER_TEMP/replica.apk" emulator-5554 emulator-5556 \
    --port 5191 --ca "$state/tls.crt" --input-apk "$state/input/input.apk" \
    --worker-a-credentials "$state/worker-a.json" --worker-b-credentials "$state/worker-b.json" \
    --operator-key "$state/admin" --artifacts "$receipts"
