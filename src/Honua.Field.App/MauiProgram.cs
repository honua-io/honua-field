// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.App.Capture;
using Honua.Field.App.Maps;
#if HONUA_FIELD_MAPVIEW
using Honua.Mobile.Maui.Maps;
#endif
using Honua.Field.App.Services;
using Honua.Field.App.Views;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Field.Related;
using Honua.Field.Core.History;
using Honua.Field.Core.Storage;
using Honua.Field.Core.Records;
using Honua.Field.Core.Sync;
using Honua.Field.Presentation.Auth;
using Honua.Field.Presentation.Diagnostics;
using Honua.Field.Presentation.Forms;
using Honua.Field.Presentation.Platform;
using Honua.Mobile.Sdk.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Field.App;

public static class MauiProgram
{
	/// <summary>The named HTTP client configured with the server base address and auth handler.</summary>
	public const string ServerHttpClient = "honua";

	/// <summary>The authenticated HTTP/2 client for native feature edits.</summary>
	public const string GrpcHttpClient = "honua-grpc";

	/// <summary>
	/// Named HTTP client for the server token endpoint (sign-in / token refresh). Points
	/// at the server but carries NO <see cref="AuthHeaderHandler"/>, so a token refresh
	/// can't recurse through the handler that triggers it.
	/// </summary>
	public const string TokenHttpClient = "honua-token";

	/// <summary>
	/// Named HTTP client for large attachment/media uploads to the server. Same
	/// base address, auth handler, and certificate pinning as <see cref="ServerHttpClient"/>,
	/// but with an effectively-infinite <see cref="HttpClient.Timeout"/>: the upload
	/// is bounded by a per-request deadline sized to the upload body. A large attachment
	/// on a slow field uplink isn't aborted by the short total timeout the small query/edit
	/// requests use.
	/// </summary>
	public const string UploadHttpClient = "honua-upload";
	private const string FeatureAttachmentDownloadHttpClient = "honua-feature-attachment-download";

	/// <summary>Named HTTP client for OpenStreetMap tile requests (no server auth).</summary>
	public const string TileHttpClient = "osm";
	public const string OfflineTileHttpClient = "offline-tiles";

	/// <summary>Named HTTP client for the Anthropic API (no server auth).</summary>
	public const string AnthropicHttpClient = "anthropic";

	/// <summary>
	/// Per-request deadline for server/token calls. Replaces the 100s HttpClient
	/// default, which is far too long for interactive field use on flaky networks —
	/// a hung sync would otherwise block ~100s per attempt.
	/// </summary>
	private static readonly TimeSpan ServerRequestTimeout = TimeSpan.FromSeconds(30);

	/// <summary>
	/// Per-request deadline for OSM tile fetches. Kept short so a slow tile releases
	/// the loader's concurrency slot quickly instead of holding it for the 100s
	/// default and stalling the whole map (head-of-line blocking).
	/// </summary>
	private static readonly TimeSpan TileRequestTimeout = TimeSpan.FromSeconds(20);

	/// <summary>
	/// Per-request deadline for the Anthropic API. More generous than the server
	/// timeout because vision/extraction responses are slower, but still bounded so a
	/// hung request fails instead of inheriting the 100s default indefinitely.
	/// </summary>
	private static readonly TimeSpan AiRequestTimeout = TimeSpan.FromSeconds(90);

	public static MauiApp CreateMauiApp()
	{
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.ConfigureFonts(fonts =>
			{
				fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
				fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
			});

		// Configuration loaded synchronously from the embedded asset — no endpoints or
		// keys in code, and no async-over-sync blocking on the startup thread.
		var settings = AppSettings.Load();
		builder.Services.AddSingleton(settings);
		builder.Services.AddSingleton(sp =>
		{
			var clients = sp.GetRequiredService<IHttpClientFactory>();
			return new FieldBasemapTiles(Path.Combine(FileSystem.AppDataDirectory, "tiles"), clients.CreateClient(TileHttpClient),
				clients.CreateClient(OfflineTileHttpClient), settings.BasemapTemplate, settings.AllowBasemapPrefetch);
		});
#if HONUA_FIELD_MAPVIEW
		builder.UseHonuaMaps(options => options.UseProxyAuthorizer<FieldMapProxyAuthorizer>().ConfigureRouter(router =>
		{
			router.ServerBaseUri = settings.BaseUri;
			router.CertificatePins.AddRange(settings.PinnedCertificateSpki);
		}));
#else
		builder.Services.AddSingleton<CompatibilityRasterTiles>();
#endif

		// Auth: the session store holds the signed-in credential (falling back to the
		// dev key); the delegating handler validates/refreshes the session and attaches
		// it to every server request, so sign-in actually changes what the transport
		// sends and a near-expiry token is renewed just-in-time.
		builder.Services.AddSingleton<IAuthSessionStore>(_ => new AuthSessionStore(settings.DemoApiKey));

		// Session lifecycle: persist the signed-in session to the platform secure
		// store (Keystore/Keychain) so it resumes across restarts, honoring expiry on
		// load and surfacing a graceful re-sign-in when it lapses. A SessionRefresher is
		// wired over the token endpoint so a near-expiry session is renewed from its
		// refresh token before use (refused/failed refresh fails closed to re-sign-in).
		// The refresher runs over an UNAUTHENTICATED client (no AuthHeaderHandler) so a
		// refresh never recurses through this same handler.
		builder.Services.AddSingleton<ISessionPersistence, SecureStorageSessionPersistence>();
		builder.Services.AddSingleton(sp =>
		{
			var tokenHttp = sp.GetRequiredService<IHttpClientFactory>().CreateClient(TokenHttpClient);
			var refresher = new ServerTokenRefresher(tokenHttp);
			return new AuthSessionManager(
				sp.GetRequiredService<IAuthSessionStore>(),
				sp.GetRequiredService<ISessionPersistence>(),
				refresher.RefreshAsync,
				logger: sp.GetService<ILogger<AuthSessionManager>>());
		});

		// The transport handler validates/refreshes via the lifecycle just before
		// authenticating each request, then presents the (possibly renewed) bearer token.
		builder.Services.AddTransient(sp =>
		{
			var manager = sp.GetRequiredService<AuthSessionManager>();
			return new AuthHeaderHandler(
				sp.GetRequiredService<IAuthSessionStore>(),
				manager.EnsureValidAsync);
		});

		// Audit trail (BACKLOG E3): security- and data-relevant events are appended to
		// a durable, tamper-evident SQLite trail in the same encrypted at-rest posture
		// as the record store. Secrets are scrubbed before persisting; the trail can be
		// queried/exported off-device for SIEM/audit.
		var dbPath = Path.Combine(FileSystem.AppDataDirectory, "collect-records.db");
		var auditDbPath = Path.Combine(FileSystem.AppDataDirectory, "collect-audit.db");
		var databaseKey = DbKeyProvider.Create(dbPath, auditDbPath);
		builder.Services.AddSingleton<IAuditStore>(_ => new LazyAuditStore(async _ =>
			new SqliteAuditStore(auditDbPath, await databaseKey.GetOrCreateAsync().ConfigureAwait(false))));
		builder.Services.AddSingleton(sp => new AuditTrail(sp.GetRequiredService<IAuditStore>()));
		builder.Services.AddSingleton<IAuditSink>(sp => sp.GetRequiredService<AuditTrail>());

		// On-device authorization (BACKLOG E2): the IdP's role claims on the session map
		// to capabilities via a data-driven capability map; the Presentation layer queries
		// IDeviceAuthorization.Can(action, resource) and authorization fails closed when no
		// session (or no granting role) is present. Denials are recorded to the audit trail.
		builder.Services.AddSingleton(_ => CapabilityMap.Build()
			.Role("field-worker",
				FieldPermission.CaptureRecords,
				FieldPermission.EditRecords,
				FieldPermission.SubmitRecords,
				FieldPermission.GenerateReports)
			.Role("supervisor",
				FieldPermission.CaptureRecords,
				FieldPermission.EditRecords,
				FieldPermission.SubmitRecords,
				FieldPermission.ReviewRecords,
				FieldPermission.DeleteRecords,
				FieldPermission.ExportData,
				FieldPermission.GenerateReports,
				FieldPermission.ManageAssignments)
			.Role("admin",
				FieldPermission.CaptureRecords,
				FieldPermission.EditRecords,
				FieldPermission.SubmitRecords,
				FieldPermission.ReviewRecords,
				FieldPermission.DeleteRecords,
				FieldPermission.ExportData,
				FieldPermission.GenerateReports,
				FieldPermission.ManageAssignments,
				FieldPermission.ConfigureForms)
			.Create());
		builder.Services.AddSingleton<IDeviceAuthorization>(sp => new DeviceAuthorization(
			sp.GetRequiredService<IAuthSessionStore>(),
			sp.GetRequiredService<CapabilityMap>(),
			sp.GetRequiredService<IAuditSink>()));

		// Server client: auth handler + optional SPKI certificate pinning. Pinning is
		// opt-in (configured pins only); with none set, platform TLS validation applies
		// so self-hosted deployments aren't broken by a pin they didn't set.
		var pinningCallback = HonuaCertificatePinning.CreateValidationCallback(settings.PinnedCertificateSpki);
		var grpcBaseUri = settings.GrpcDevelopmentBaseAddress ?? settings.BaseUri;
		var grpcPinningCallback = HonuaCertificatePinning.CreateRemoteCertificateValidationCallback(
			settings.PinnedCertificateSpki,
			pinnedHosts: [grpcBaseUri.Host]);
		HttpClientHandler CreateScopedRestHandler()
		{
			var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
			if (pinningCallback is not null)
			{
				handler.ServerCertificateCustomValidationCallback = pinningCallback;
			}

			return handler;
		}

		builder.Services.AddHttpClient(ServerHttpClient, client =>
			{
				client.BaseAddress = settings.BaseUri;
				client.Timeout = ServerRequestTimeout;
			})
			.AddHttpMessageHandler<AuthHeaderHandler>()
			.ConfigurePrimaryHttpMessageHandler(CreateScopedRestHandler);

		builder.Services.AddHttpClient(GrpcHttpClient, client =>
			{
				client.BaseAddress = grpcBaseUri;
				client.Timeout = ServerRequestTimeout;
			})
			.AddHttpMessageHandler<AuthHeaderHandler>()
			.ConfigurePrimaryHttpMessageHandler(() =>
			{
				var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
				if (grpcPinningCallback is not null)
				{
					handler.SslOptions.RemoteCertificateValidationCallback = grpcPinningCallback;
				}

				return handler;
			});

		// Upload client: identical to the server client (base address + auth +
		// optional cert pinning) but WITHOUT a short total timeout. Attachment bodies
		// can be tens to hundreds of MB; HttpClient.Timeout is a total per-request
		// deadline that covers the streamed body, so the 30s ServerRequestTimeout
		// would abort any large upload on a slow field link regardless of progress.
		// Each media transport applies a size-derived per-request deadline.
		builder.Services.AddHttpClient(UploadHttpClient, client =>
			{
				client.BaseAddress = settings.BaseUri;
				client.Timeout = Timeout.InfiniteTimeSpan;
			})
			.AddHttpMessageHandler<AuthHeaderHandler>()
			.ConfigurePrimaryHttpMessageHandler(CreateScopedRestHandler);

		// Token endpoint client: same server base address + cert pinning, but no auth
		// handler — sign-in and token refresh present their own credential and must not
		// recurse through the AuthHeaderHandler.
		builder.Services.AddHttpClient(TokenHttpClient, client =>
			{
				client.BaseAddress = settings.BaseUri;
				client.Timeout = ServerRequestTimeout;
			})
			.ConfigurePrimaryHttpMessageHandler(CreateScopedRestHandler);

		const string assignedWorkHttpClient = "honua-assigned-work";
		builder.Services.AddHttpClient(assignedWorkHttpClient, client => client.Timeout = ServerRequestTimeout)
			.ConfigurePrimaryHttpMessageHandler(CreateScopedRestHandler);
		builder.Services.AddSingleton(sp => new AssignedWorkPilot(
			sp.GetRequiredService<IAuthSessionStore>(),
			sp.GetRequiredService<AuthSessionManager>(),
			async ct => (MobileRecordStore)await sp.GetRequiredService<LazyRecordStore>().GetStoreAsync(ct).ConfigureAwait(false),
			() => sp.GetRequiredService<IHttpClientFactory>().CreateClient(assignedWorkHttpClient),
			settings.BaseUri,
			settings.ServiceId)
		{
			MediaDirectory = Honua.Field.App.Capture.CaptureFiles.MediaDirectory
		});

		// Unauthenticated clients for third-party endpoints (still pooled by the factory).
		void ConfigureTileClient(HttpClient client)
		{
			client.DefaultRequestHeaders.UserAgent.ParseAdd("HonuaField/1.0 (+https://honua.io)");
			client.Timeout = TileRequestTimeout;
		}
		builder.Services.AddHttpClient(TileHttpClient, ConfigureTileClient);
		builder.Services.AddHttpClient(OfflineTileHttpClient, ConfigureTileClient)
			.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
		builder.Services.AddHttpClient(AnthropicHttpClient, client => client.Timeout = AiRequestTimeout);

		// The signed attachment URL authorizes the download without Field credentials.
		builder.Services.AddHttpClient(FeatureAttachmentDownloadHttpClient, client => client.Timeout = ServerRequestTimeout)
			.ConfigurePrimaryHttpMessageHandler(CreateScopedRestHandler);

		// Ordinary phone feature operations reuse a scoped authenticated native Honua pipeline
		// (HttpClient + GeoServicesFeatureSync + GrpcChannel) per (principal, origin) scope,
		// preserving AllowAutoRedirect=false, UseCookies=false, SPKI pinning, and AuthHeaderHandler
		// while disposing cleanly on session change or shutdown.
		builder.Services.AddSingleton(sp => new ScopedFeatureSyncPool(
			sp.GetRequiredService<IAuthSessionStore>(),
			() =>
			{
				var clients = sp.GetRequiredService<IHttpClientFactory>();
				var handler = sp.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(GrpcHttpClient);
				var grpc = new HttpClient(OrdinaryReplayRequest.BindAmbient(handler))
				{
					BaseAddress = settings.GrpcDevelopmentBaseAddress ?? settings.BaseUri,
					Timeout = ServerRequestTimeout,
				};
				var signedDownload = clients.CreateClient(FeatureAttachmentDownloadHttpClient);
				var sync = new GeoServicesFeatureSync(
					grpc, grpcHttp: grpc, grpcDevelopmentBaseAddress: settings.GrpcDevelopmentBaseAddress,
					nativeOnly: true, signedDownloadHttp: signedDownload,
					useAmbientNativeReplay: true);
				return new ScopedFeatureSyncChannel(sync, grpc, signedDownload);
			}));
		builder.Services.AddSingleton<Func<Task<SqliteSelectiveSyncStore>>>(_ => async () =>
			new SqliteSelectiveSyncStore(dbPath, await databaseKey.GetOrCreateAsync().ConfigureAwait(false)));
		builder.Services.AddSingleton<OrdinaryRecordReplay>();
		const string replicaHttpClient = "honua-replica";
		builder.Services.AddHttpClient(replicaHttpClient)
			.AddHttpMessageHandler<AuthHeaderHandler>()
			.ConfigurePrimaryHttpMessageHandler(CreateScopedRestHandler);
		builder.Services.AddSingleton<Func<OrdinaryReplayScope, Task<ReplicaSiteWorkspace>>>(sp => async scope =>
		{
			var replay = sp.GetRequiredService<OrdinaryRecordReplay>();
			bool Matches() => replay.MatchesReplicaScope(scope);
			HttpClient OpenHttp(Func<DateTimeOffset, CancellationToken, Task>? beforePost)
			{
				var binding = new OrdinaryReplayRequest(scope.Principal, scope.Target.BaseUrl, Matches)
				{ RequiresWorkerSession = true, BeforeReplicaUpload = beforePost };
				var handler = sp.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(replicaHttpClient);
				return new HttpClient(binding.Bind(handler))
				{
					BaseAddress = new Uri(scope.Target.BaseUrl.TrimEnd('/') + "/"),
					Timeout = ServerRequestTimeout,
				};
			}
			return new ReplicaSiteWorkspace(dbPath, await databaseKey.GetOrCreateAsync().ConfigureAwait(false),
				scope, Matches, new SdkReplicaSiteTransport(OpenHttp, scope.Target));
		});

		// The shared, thread-safe record book over a SQLCipher-encrypted store. The
		// book builds the store lazily so the encryption key is fetched from secure
		// storage off the UI thread (no startup blocking).
		builder.Services.AddSingleton(_ => new LazyRecordStore(async () =>
			await MobileRecordStore.OpenEncryptedAsync(dbPath, await databaseKey.GetOrCreateAsync().ConfigureAwait(false)).ConfigureAwait(false)));
		builder.Services.AddSingleton<IRecordStore>(sp => sp.GetRequiredService<LazyRecordStore>());
		builder.Services.AddSingleton<Func<Task<CapturedGeometryStore>>>(_ => async () =>
			new CapturedGeometryStore(dbPath, await databaseKey.GetOrCreateAsync().ConfigureAwait(false)));
		builder.Services.AddSingleton<Func<Task<DownloadedSnapCache>>>(_ => async () =>
			new DownloadedSnapCache(dbPath, await databaseKey.GetOrCreateAsync().ConfigureAwait(false)));
#if ANDROID
		builder.Services.AddSingleton(sp => new OutboxWorkScheduler(global::Android.App.Application.Context,
			settings, sp.GetRequiredService<ILogger<OutboxWorkScheduler>>()));
#endif
		builder.Services.AddSingleton(sp =>
		{
			var book = new RecordBook(sp.GetRequiredService<IRecordStore>());
#if ANDROID
			sp.GetRequiredService<OutboxWorkScheduler>().Observe(book);
#endif
			return book;
		});
		builder.Services.AddSingleton<IRelatedRecordStore>(_ => new LazyRelatedRecordStore(async _ =>
			new SqliteRelatedRecordStore(dbPath, await databaseKey.GetOrCreateAsync().ConfigureAwait(false))));
		builder.Services.AddSingleton<IRecordHistoryStore>(_ => new LazyRecordHistoryStore(async _ =>
			new SqliteRecordHistoryStore(dbPath, await databaseKey.GetOrCreateAsync().ConfigureAwait(false))));
		builder.Services.AddSingleton(sp => new RecordRevertService(
			sp.GetRequiredService<IRecordStore>(),
			sp.GetRequiredService<IRecordHistoryStore>()));

		// Release-safe local crash diagnostics sink + platform capture services.
		builder.Services.AddSingleton<ICrashDiagnosticsSink>(sp => new LocalCrashDiagnosticsSink(
			Path.Combine(FileSystem.AppDataDirectory, "diagnostics", "crash.log"),
			sp.GetService<ILogger<LocalCrashDiagnosticsSink>>()));
		builder.Services.AddSingleton<IFieldLocationService, MauiFieldLocationService>();
		builder.Services.AddSingleton<IFieldMediaCaptureService, MauiFieldMediaCaptureService>();
		builder.Services.AddSingleton<IFieldFilePickerService, MauiFieldFilePickerService>();
#if ANDROID
		builder.Services.AddSingleton<INfcTagReader, Platforms.Android.AndroidNfcTagReader>();
#else
		builder.Services.AddSingleton<INfcTagReader>(UnsupportedNfcTagReader.Instance);
#endif
		builder.Services.AddSingleton(sp => new FormCaptureCoordinator(
			sp.GetRequiredService<IFieldLocationService>(),
			sp.GetRequiredService<IFieldMediaCaptureService>(),
			sp.GetRequiredService<IFieldFilePickerService>(),
			timingMark: static stage => CaptureTiming.Mark(stage),
			logger: sp.GetService<ILogger<FormCaptureCoordinator>>()));

		// Shell tab pages resolved via constructor injection (no static service locator).
		builder.Services.AddTransient<PublishedInspectionPages>();
		builder.Services.AddTransient<PublishedOutboxReplay>();
		builder.Services.AddTransient<MainPage>();
		builder.Services.AddTransient<RecordsPage>();
		builder.Services.AddTransient<SyncPage>();
		builder.Services.AddTransient<GeometryCapturePage>();
		builder.Services.AddTransient<SignaturePage>();
		builder.Services.AddTransient<LoginPage>();
		builder.Services.AddTransient<Honua.Field.App.Views.InboxPage>();
		builder.Services.AddTransient<ExportPage>();

		builder.Logging.AddDebug();

		return builder.Build();
	}
}
