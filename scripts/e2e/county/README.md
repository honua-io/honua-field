# County evaluation fixture

Run `scripts/e2e/up.sh --county` from the Field checkout on a host with Docker, curl and Python 3. The command starts the isolated PostGIS and Honua Server containers used by the Field tests, seeds the county service and verifies its public FeatureServer responses. The existing mobile inspection fixture remains available in the same server.

The service is available at [field_county](http://localhost:18080/rest/services/field_county/FeatureServer?f=json). Its seven layers contain two synthetic assets each near Wailuku, Hawaiʻi. Each asset has a stable object ID, asset code, display name, condition and EPSG:4326 geometry. IDs 69101 through 69107 correspond to signs, trees, trails, catch basins, outfalls, road segments and parcels, respectively.

For example, inspect the [two road segments](http://localhost:18080/rest/services/field_county/FeatureServer/69106/query?where=1%3D1&outFields=%2A&returnGeometry=true&f=json). Run `python3 scripts/e2e/county/verify.py http://localhost:18080` to check every asset again. The verifier uses the public service and layer metadata and anonymous feature queries. No database credentials are needed.

The default county fixture pins the Server container digest and companion SQL revision. Its PostGIS image targets Linux on AMD64. Set `HONUA_E2E_POSTGIS_IMAGE` to a compatible PostGIS image when running on a different architecture. Set `HONUA_SERVER_REPO` and `HONUA_SERVER_IMAGE` together to evaluate a matched local Server revision. Use `scripts/e2e/down.sh` to remove the disposable containers. The browser-hosted Field client remains part of [#170](https://github.com/honua-io/honua-field/issues/170).

### Resident request evidence

The county 311 sample keeps fictional reports in the browser session. The native task API serves authenticated records. To check both surfaces, save the published [311 sample HTML](https://samples.honua.io/state-local/311/), install the dependencies and Chromium for the [Samples checkout](https://github.com/honua-io/honua-samples), and use a local TLS fixture containing a completed task. Run the following command with that task's UUID and the disposable fixture's paths.

```sh
node scripts/e2e/county/check-resident-boundary.mjs \
  --samples "$SAMPLES_CHECKOUT" --html "$SAVED_311_HTML" \
  --port "$FIXTURE_TLS_PORT" --ca "$FIXTURE_CA" --api-key-file "$FIXTURE_KEY_FILE" \
  --task "$COMPLETED_TASK_ID" --screenshot resident-sample.png > resident-boundary.json
```

The browser runs the Samples repository's own request, assignment and reload checks against the saved HTML, then looks up the same report in a fresh session. Browser network access is intercepted. The verifier reads the completed task and its history over loopback TLS with and without credentials. A production acceptance test still needs a single persistent resident ID, a signed-in worker follow-up and a signed-out status projection that filters private worker content. [Field #276](https://github.com/honua-io/honua-field/issues/276)
