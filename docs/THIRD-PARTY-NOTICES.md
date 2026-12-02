# Third-party notices

Honua Field is built on open-source software. This file lists the third-party components distributed with Honua Field binaries and mobile app packages, together with their licenses and required attribution notices. Each component remains under its own license; the Honua Field license (see `LICENSE`) applies only to Honua Geo Inc.'s own code. Test-only dependencies are not distributed and are not listed.

The .NET package table is verified against `Directory.Packages.props` and `src/**/*.csproj` by `scripts/check-license-hygiene.py` in CI.

## .NET packages (shipped in libraries and app binaries)

For packages with two versions, the first ships with the default capture renderer and the second ships with `FieldMapViewCapture=true`. Only the opt-in renderer bundles Honua.Mobile.Maui.Maps. Its MapLibre GL JS, PMTiles and fflate license texts are included in `HonuaMapAssets`.

Replica verification builds also include Honua.Sdk.Offline at the explicitly supplied `FieldReplicaSdkVersion`. The resolved version is recorded in the candidate build’s `obj/replica.packages.lock.json`.

<!-- nuget-table:start (verified by scripts/check-license-hygiene.py) -->
| Package | Version | License | Project |
|---|---|---|---|
| BouncyCastle.Cryptography | 2.7.0 | MIT | https://www.bouncycastle.org/stable/nuget/csharp/website |
| Geospatial.Grpc | 1.5.0, 1.6.0 | Apache-2.0 | https://github.com/honua-io/geospatial-grpc |
| Honua.Mobile.Maui.Maps | 0.1.0-alpha.3 | Apache-2.0 | https://github.com/honua-io/honua-mobile |
| Honua.Mobile.Offline | 0.1.0-alpha.2, 0.1.0-alpha.3 | Apache-2.0 | https://github.com/honua-io/honua-mobile |
| Honua.Mobile.Offline.Tasks | 0.1.0-alpha.2, 0.1.0-alpha.3 | Apache-2.0 | https://github.com/honua-io/honua-mobile |
| Honua.Sdk.Field | 5.2.0, 5.3.0 | Apache-2.0 | https://github.com/honua-io/honua-sdk-dotnet |
| Honua.Sdk.GeoServices | 5.2.0, 5.3.0 | Apache-2.0 | https://github.com/honua-io/honua-sdk-dotnet |
| Honua.Sdk.Geometry | 5.2.0, 5.3.0 | Apache-2.0 | https://github.com/honua-io/honua-sdk-dotnet |
| Honua.Sdk.Grpc | 5.2.0, 5.3.0 | Apache-2.0 | https://github.com/honua-io/honua-sdk-dotnet |
| Honua.Sdk.Offline | $(FieldReplicaSdkVersion) | Apache-2.0 | https://github.com/honua-io/honua-sdk-dotnet |
| Microsoft.Data.Sqlite.Core | 11.0.0 | MIT | https://docs.microsoft.com/dotnet/standard/data/sqlite/ |
| Microsoft.Extensions.Http | 11.0.0 | MIT | https://dot.net/ |
| Microsoft.Extensions.Logging.Debug | 11.0.0 | MIT | https://dot.net/ |
| Microsoft.Maui.Controls | 11.0.10 | MIT | https://github.com/dotnet/maui |
| Plugin.Maui.Audio | 4.0.0 | MIT | https://github.com/jfversluis/Plugin.Maui.Audio |
| SkiaSharp | 4.156.1 | MIT | https://go.microsoft.com/fwlink/?linkid=868515 |
| SQLitePCLRaw.bundle_e_sqlcipher | 2.1.11 | Apache-2.0 | https://github.com/ericsink/SQLitePCL.raw |
| Xamarin.AndroidX.Fragment.Ktx | 1.9.0 | MIT AND Apache-2.0 | https://github.com/dotnet/android-libraries |
| Xamarin.AndroidX.Tracing.Tracing.Ktx | 2.0.0 | MIT AND Apache-2.0 | https://github.com/dotnet/android-libraries |
| Xamarin.Firebase.Messaging | 125.1.3 | MIT AND Apache-2.0 | https://github.com/dotnet/android-libraries |
| Xamarin.AndroidX.Work.Runtime | 2.11.2.1 | MIT AND Apache-2.0 | https://github.com/dotnet/android-libraries |
| ZXing.Net | 0.16.11 | Apache-2.0 | https://github.com/micjahn/ZXing.Net/ |
<!-- nuget-table:end -->

## Native libraries and Apache-2.0 attribution notices

The following attribution notices are preserved in accordance with Apache License 2.0 Section 4(d) and BSD-3-Clause redistribution terms:

- **SQLitePCL.raw (`SQLitePCLRaw.bundle_e_sqlcipher`)** — Copyright Eric Sink and contributors. Licensed under the Apache License, Version 2.0. Bundles SQLCipher (Copyright Zetetic LLC, BSD-3-Clause) and SQLite (Public Domain).
- **ZXing.Net (`ZXing.Net`)** — Copyright 2012 Michael Jahn and ZXing authors. Licensed under the Apache License, Version 2.0. Port of ZXing ("Zebra Crossing") barcode scanning library (Copyright ZXing authors, Apache-2.0).
- **SkiaSharp (`SkiaSharp`)** — Copyright Microsoft Corporation. Licensed under the MIT License. Bundles the Skia graphics library (Copyright Google Inc., BSD-3-Clause).
- **Honua SDK packages (`Honua.Sdk.Field`, `Honua.Sdk.GeoServices`, `Honua.Sdk.Geometry`, `Honua.Sdk.Grpc`, `Honua.Sdk.Offline`, `Honua.Mobile.*`)** — Copyright Honua Geo Inc. Licensed under the Apache License, Version 2.0.
- **Android WorkManager (`Xamarin.AndroidX.Work.Runtime`)** — .NET bindings Copyright Microsoft Corporation, licensed under the MIT License. Bundles the AndroidX WorkManager runtime (Copyright The Android Open Source Project, Apache-2.0).
