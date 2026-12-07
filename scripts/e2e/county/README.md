# County evaluation fixture

Run `scripts/e2e/up.sh --county` from the Field checkout on a host with Docker, curl and Python 3. The command starts the isolated PostGIS and Honua Server containers used by the Field tests, seeds the county service and verifies its public FeatureServer responses. The existing mobile inspection fixture remains available in the same server.

The service is available at [field_county](http://localhost:18080/rest/services/field_county/FeatureServer?f=json). Its seven layers contain two synthetic assets each near Wailuku, Hawaiʻi. Each asset has a stable object ID, asset code, display name, condition and EPSG:4326 geometry. IDs 69101 through 69107 correspond to signs, trees, trails, catch basins, outfalls, road segments and parcels, respectively.

For example, inspect the [two road segments](http://localhost:18080/rest/services/field_county/FeatureServer/69106/query?where=1%3D1&outFields=%2A&returnGeometry=true&f=json). Run `python3 scripts/e2e/county/verify.py http://localhost:18080` to check every asset again. The verifier uses the public service and layer metadata and anonymous feature queries. No database credentials are needed.

The default county fixture pins the Server container digest and companion SQL revision. Its PostGIS image targets Linux on AMD64. Set `HONUA_E2E_POSTGIS_IMAGE` to a compatible PostGIS image when running on a different architecture. Set `HONUA_SERVER_REPO` and `HONUA_SERVER_IMAGE` together to evaluate a matched local Server revision. Use `scripts/e2e/down.sh` to remove the disposable containers. The browser-hosted Field client remains part of [#170](https://github.com/honua-io/honua-field/issues/170).

## One-command scenario verification (#276 / #170)

Run the offline fixture integrity checks, all county Python unit tests, and the six-workflow contract simulation without starting Docker:

```bash
python3 -m unittest discover -s scripts/e2e/county -v
python3 scripts/e2e/county/run_scenarios.py --list --verify-fixtures --simulate --report /tmp/county-evidence.json
```

Against a running `scripts/e2e/up.sh --county` stack, add `--base-url http://localhost:18080` to also verify anonymous FeatureServer readback across all seven county layers:

```bash
scripts/e2e/up.sh --county
python3 scripts/e2e/county/run_scenarios.py --verify-fixtures --simulate --base-url http://localhost:18080 --report /tmp/county-live-evidence.json
scripts/e2e/down.sh
```

## County workflow notes

- **Sign inspection (`69101`)**: `seed-assigned-work.py --county-sign` binds to `COUNTY-SIGN-001` (`6910101`) and verifies neighbor `COUNTY-SIGN-002` (`6910102`) remains unchanged through offline camera capture, cold restarts, and dropped-receipt duplicate replay.
- **Asset condition — Road segments (`69106`)**: The road layer uses the inspection profile’s integer condition scale (1 Excellent through 5 Failed) and a UTC `last_inspected` timestamp. `seed-assigned-work.py --county-road` assigns Depot approach (`6910601`). `road_inspection.py` queries both roads anonymously before and after completion, checks the submitted timestamp at FeatureServer millisecond precision, and verifies that East access (`6910602`) and both road geometries are unchanged.
- **Code enforcement re-inspection — Parcels (`69107`)**: `seed-assigned-work.py --county-parcel` seeds an initial observation and schedules a distinct re-inspection on `COUNTY-PARCEL-001` (`6910701`). `parcel_reinspection.py` and `read-parcel-inspections.sql` verify both dated observations retain distinct task, command, and inspection IDs with `COUNTY-PARCEL-002` (`6910702`) unchanged.
- **Stormwater screening — Outfalls & Catch basins (`69105` / `69104`)**: `write-field-runtime-workbook.py --county-stormwater` generates the screening survey with the catch-basin choices from `assets.json`, and `seed-assigned-work.py --county-stormwater` assigns North channel outlet (`6910501`) linked to Yard inlet (`6910401`). `stormwater.py` and `read-stormwater-inspection.sql` verify the saved outfall, catch basin, observation, and unchanged neighbors.
- **Tree inventory (`69102`)**: `check-county-tree.py` and `tree_inventory.py` verify offline condition (`good` -> `poor`) and WGS84 point (`(-156.4713, 20.8911)` -> `(-156.47139, 20.89115)`) updates on Civic lawn shade tree (`6910201`) across two cold restarts while Trailhead shade tree (`6910202`) stays unchanged.
- **Resident request follow-up (`COUNTY-311-001`)**: `resident_request.py` enforces the public-status projection allowlist (verifying private crew notes, worker identity, attachments, and resident PII are omitted) and anonymous HTTP 401 checks on private task routes.

### Resident request browser and native boundary check

The county 311 sample keeps fictional reports in the browser session while the native task API serves authenticated records. To check both surfaces, save the published [311 sample HTML](https://samples.honua.io/state-local/311/), install the dependencies and Chromium for the [Samples checkout](https://github.com/honua-io/honua-samples), and use a local TLS fixture containing a completed task:

```sh
node scripts/e2e/county/check-resident-boundary.mjs \
  --samples "$SAMPLES_CHECKOUT" --html "$SAVED_311_HTML" \
  --port "$FIXTURE_TLS_PORT" --ca "$FIXTURE_CA" --api-key-file "$FIXTURE_KEY_FILE" \
  --task "$COMPLETED_TASK_ID" --screenshot resident-sample.png > resident-boundary.json
```

The browser runs the Samples repository's own request, assignment and reload checks against the saved HTML, then looks up the same report in a fresh session with browser network writes intercepted. The verifier reads the completed task and its history over loopback TLS with and without credentials. Full installed-device acceptance for resident request follow-up remains gated on persistent server intake and public status projection in [honua-server#7333](https://github.com/honua-io/honua-server/issues/7333). [Field #276](https://github.com/honua-io/honua-field/issues/276)
