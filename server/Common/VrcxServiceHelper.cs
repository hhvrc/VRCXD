using VRCX.Common.Services;
using StackExchange.Redis;
using VRCX.Common.Services.Images;
using VRCX.Common.Services.Presence;
using Asp.Versioning;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using VRCX.Common.ExceptionHandling;
using OpenTelemetry.Metrics;
using VRCX.Common.Authentication;
using VRCX.Common.Features.Friends;
using VRCX.Common.Features.GameLog;
using VRCX.Common.Features.Notifications;
using VRCX.Common.Features.Notifications.Webhooks;
using VRCX.Common.Live.Topics;
using VRCX.Common.Authentication.AuthenticationHandlers;
using VRCX.Common.HealthChecks;
using VRCX.Common.Options;
using VRCX.Common.Problems;
using VRCX.Common.Services.Automation;
using VRCX.Common.Features.Charts;
using VRCX.Common.Features.Feed;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.Services.Live;
using VRCX.Common.Websocket;
using VRCX.Common.Services.Sessions;
using VRCX.Common.Services.Sync;
using VRCX.Common.VrcxDb;
using JsonOptions = VRCX.Common.JsonSerialization.JsonOptions;

namespace VRCX.Common;

public static class VrcxServiceHelper
{
    /// <summary>Cap on a single dependency probe.</summary>
    private static readonly TimeSpan HealthCheckTimeout = TimeSpan.FromSeconds(5);

    public static IServiceCollection AddVrcxDB(this IServiceCollection services, DatabaseOptions options)
    {
        // <---- Postgres EF Core ---->
        // One pooled factory, and the scoped context for request handlers is drawn from it: a
        // second options registration would map the Postgres enums twice onto the same Npgsql type
        // mapping source ("Multiple enum definitions registered for CLR type ...").
        services.AddSingleton<AfterCommit>();
        services.AddSingleton<PresenceFlushInterceptor>();
        services.AddSingleton<LiveChangeInterceptor>();
        services.AddSingleton<VRCX.Common.Profiling.DbTimingInterceptor>();
        services.AddSingleton(sp => new FriendWriter.CommitHook(new Lazy<FriendWriter>(sp.GetRequiredService<FriendWriter>), sp.GetRequiredService<AfterCommit>()));
        services.AddSingleton(sp => new NotificationWriter.CommitHook(new Lazy<NotificationWriter>(sp.GetRequiredService<NotificationWriter>), sp.GetRequiredService<AfterCommit>()));
        services.AddSingleton(sp => new CurrentInstanceWriter.CommitHook(new Lazy<CurrentInstanceWriter>(sp.GetRequiredService<CurrentInstanceWriter>), sp.GetRequiredService<AfterCommit>()));
        services.AddSingleton(sp => new GameLogWriter.CommitHook(new Lazy<GameLogWriter>(sp.GetRequiredService<GameLogWriter>), sp.GetRequiredService<AfterCommit>()));
        services.AddSingleton(sp => new FeedWriter.CommitHook(new Lazy<FeedWriter>(sp.GetRequiredService<FeedWriter>), sp.GetRequiredService<AfterCommit>()));
        services.AddSingleton(sp => new Lazy<IPresenceCache>(sp.GetRequiredService<IPresenceCache>));
        // The host's own data source, built by the container so the container closes it with the host.
        if (!options.Local) services.AddSingleton(_ => VrcxContext.BuildDataSource(options.Conn));
        services.AddPooledDbContextFactory<VrcxContext>((sp, builder) =>
        {
            if (options.Local) builder.UseSqlite(options.Conn).AddInterceptors(LocalSearch.Instance, LocalFunctions.Instance);
            else VrcxContext.ConfigureOptionsBuilder(builder, sp.GetRequiredService<Npgsql.NpgsqlDataSource>(), options.Debug);
            // The friend and current instance writers' hooks after the presence flush: they announce changes that rows read from Redis show.
            builder.AddInterceptors(sp.GetRequiredService<VRCX.Common.Profiling.DbTimingInterceptor>(), sp.GetRequiredService<PresenceFlushInterceptor>(), sp.GetRequiredService<LiveChangeInterceptor>(), sp.GetRequiredService<FriendWriter.CommitHook>(),
                sp.GetRequiredService<NotificationWriter.CommitHook>(), sp.GetRequiredService<CurrentInstanceWriter.CommitHook>(),
                sp.GetRequiredService<GameLogWriter.CommitHook>(), sp.GetRequiredService<FeedWriter.CommitHook>(),
                // What those do "once committed" waits here while an explicit transaction is open.
                sp.GetRequiredService<AfterCommit>());
        });
        services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<VrcxContext>>().CreateDbContext());

        if (options.Local)
        {
            services.AddSingleton<PresenceEventReader>();
            services.AddSingleton<IPresenceCache, LocalPresenceCache>();
            services.AddSingleton<IPendingPresenceQueue, LocalPendingQueue>();
            services.AddSingleton<IGameClientState, LocalGameState>();
            services.AddSingleton<VRCX.Vrchat.IRetryAfterStore, LocalRetryAfterStore>();
            services.AddHealthChecks()
                .AddCheck<LocalDatabaseHealth>(HealthCheckNames.Database, tags: [HealthCheckTags.Ready], timeout: HealthCheckTimeout)
                .AddCheck<AccountCollectionHealthCheck>(HealthCheckNames.Accounts, timeout: HealthCheckTimeout);
            return services;
        }

        // Readiness for the database we just registered. Deliberately its own connection rather than
        // the pooled EF context: this must answer "is Postgres up", not "is EF's pool warm".
        services.AddHealthChecks()
            .AddNpgSql(
                options.Conn,
                name: HealthCheckNames.Database,
                tags: [HealthCheckTags.Ready],
                timeout: HealthCheckTimeout)
            .AddCheck<SchemaHealthCheck>(HealthCheckNames.Schema, tags: [HealthCheckTags.Ready], timeout: HealthCheckTimeout)
            .AddCheck<AccountCollectionHealthCheck>(HealthCheckNames.Accounts, timeout: HealthCheckTimeout);

        return services;
    }

    /// <summary>Redis: where things that change constantly live. Everything here can be rebuilt from Postgres.</summary>
    public static IServiceCollection AddVrcxRedis(this IServiceCollection services, RedisOptions options)
    {
        var configuration = ConfigurationOptions.Parse(options.Conn);
        // Start up and keep retrying while Redis is away: Postgres still has the truth.
        configuration.AbortOnConnectFail = false;
        // Built by the container, so the container closes it with the host. An instance handed in
        // ready-made is never disposed: its sockets stay open and its event handlers keep every
        // singleton of a stopped host alive, which is what a test run piled up host after host.
        services.AddSingleton<IConnectionMultiplexer>(_ =>
        {
            var multiplexer = ConnectionMultiplexer.Connect(configuration);
            VRCX.Common.Profiling.RedisRequestProfiler.Register(multiplexer);
            return multiplexer;
        });
        services.AddSingleton<PresenceEventReader>();
        services.AddSingleton(sp =>
        {
            var cache = ActivatorUtilities.CreateInstance<RedisPresenceCache>(sp);
            // The writers are resolved when it happens, not now: they depend on this cache.
            cache.Reconciled += userIds =>
            {
                sp.GetService<FriendWriter>()?.PresenceReconciled(userIds);
                sp.GetService<CurrentInstanceWriter>()?.PresenceReconciled(userIds);
            };
            return cache;
        });
        services.AddSingleton<IPresenceCache>(sp => sp.GetRequiredService<RedisPresenceCache>());
        services.AddSingleton<IPendingPresenceQueue, RedisPendingPresenceQueue>();
        services.AddSingleton<IGameClientState, RedisGameClientState>();
        services.AddSingleton<VRCX.Vrchat.IRetryAfterStore, RedisRetryAfterStore>();
        services.AddHealthChecks().AddRedis(sp => sp.GetRequiredService<IConnectionMultiplexer>(), name: "redis", tags: [HealthCheckTags.Ready], timeout: HealthCheckTimeout);
        return services;
    }

    /// <summary>
    /// Register all VRCX services for PRODUCTION use: exception handling, the API token
    /// authentication scheme, controllers + JSON, API versioning + OpenAPI, CORS, metrics,
    /// and the VRChat-facing services (sessions, store, sync, pipeline ingestion).
    /// </summary>
    public static IServiceCollection AddVrcxServices(this IServiceCollection services,
        Action<AuthenticationBuilder>? configureAuth = null, Action<MeterProviderBuilder>? configureMetrics = null)
    {
        // <---- ASP.NET ---->
        // The exception handler takes its JsonSerializerOptions by constructor injection.
        services.AddSingleton(JsonOptions.Default);
        services.AddExceptionHandler<VrcxExceptionHandler>();

        services.TryAddSingleton(TimeProvider.System);

        var authBuilder = services
            .AddAuthentication(opt =>
            {
                opt.DefaultScheme = VrcxAuthSchemes.ApiToken;
                opt.DefaultAuthenticateScheme = VrcxAuthSchemes.ApiToken;
                opt.DefaultChallengeScheme = VrcxAuthSchemes.ApiToken;
            })
            .AddScheme<AuthenticationSchemeOptions, ApiTokenAuthentication>(VrcxAuthSchemes.ApiToken, _ => { });

        configureAuth?.Invoke(authBuilder);

        services.AddAuthorization();

        services.ConfigureHttpJsonOptions(opt => JsonOptions.ConfigureDefault(opt.SerializerOptions));
        services.AddControllers().AddJsonOptions(opt => JsonOptions.ConfigureDefault(opt.JsonSerializerOptions));

        var apiVersioningBuilder = services.AddApiVersioning(options =>
        {
            options.DefaultApiVersion = new ApiVersion(1, 0);
            options.AssumeDefaultVersionWhenUnspecified = true;
            // All routes are versioned via the /{version:apiVersion}/ segment
            options.ApiVersionReader = new UrlSegmentApiVersionReader();
        }).AddMvc();

        apiVersioningBuilder.AddApiExplorer(setup =>
        {
            setup.GroupNameFormat = "VVV";
            setup.SubstituteApiVersionInUrl = true;
            setup.DefaultApiVersion = new ApiVersion(1, 0);
            setup.AssumeDefaultVersionWhenUnspecified = true;
        });

        apiVersioningBuilder.AddOpenApi(options =>
        {
            var version = options.Description.ApiVersion.ToString();
            var isDeprecated = options.Description.IsDeprecated;

            options.Document.AddDocumentTransformer((document, _, _) =>
            {
                document.Info.Title = "VRCX.API";
                document.Info.Version = version;
                if (isDeprecated)
                {
                    document.Info.Description = (document.Info.Description ?? "") + " This API version has been deprecated.";
                }

                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
                {
                    [VrcxAuthSchemes.ApiToken] = new OpenApiSecurityScheme
                    {
                        Name = Constants.AuthConstants.ApiTokenHeaderName,
                        Description = "Enter the server's API token (VRCX:Auth:Token)",
                        In = ParameterLocation.Header,
                        Type = SecuritySchemeType.ApiKey,
                        Scheme = VrcxAuthSchemes.ApiToken
                    }
                };

                return Task.CompletedTask;
            });

            options.Document.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1;

            // XML doc comments are picked up by Microsoft.AspNetCore.OpenApi's source generator
            // (GenerateDocumentationFile is on for every project).
        });

        // generic ASP.NET stuff
        services.AddMemoryCache();
        services.AddHttpContextAccessor();
        services.AddWebEncoders();
        services.AddProblemDetails();

        var local = services.Any(d => d.ImplementationInstance is DatabaseOptions { Local: true });
        services.AddCors(options =>
        {
            options.AddDefaultPolicy(builder =>
            {
                // Local builds serve the client on the same origin. Other loopback
                // ports can belong to unrelated applications sharing the media cookie.
                if (!local) builder.SetIsOriginAllowed(_ => true);
                builder.AllowAnyHeader();
                builder.AllowCredentials();
                // A page on another origin reads the timings the server reports (RequestTimingMiddleware).
                builder.WithExposedHeaders(VRCX.Common.Profiling.RequestTimingMiddleware.HeaderName);
                builder.AllowAnyMethod();
                builder.SetPreflightMaxAge(TimeSpan.FromHours(24));
            });
        });

        // This needs to be at this position, earlier will break validation error responses
        services.Configure<ApiBehaviorOptions>(options =>
        {
            options.InvalidModelStateResponseFactory = context =>
            {
                var problemDetails = new ValidationProblem(context.ModelState);
                return problemDetails.ToObjectResult(context.HttpContext);
            };
        });

        services.AddSingleton<CollectionMetrics>();

        // OpenTelemetry
        services.AddOpenTelemetry()
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter(CollectionMetrics.MeterName)
                    .AddMeter(VRCX.Common.Services.Live.GameLogMetrics.MeterName)
                    .AddMeter(VRCX.Common.Services.Live.LiveMetrics.MeterName)
                    .AddMeter(VRCX.Common.Profiling.RequestMetrics.MeterName)
                    .AddRuntimeInstrumentation()
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddPrometheusExporter();

                configureMetrics?.Invoke(metrics);
            });

        // <---- VRCX Services ---->
        services.AddSingleton<IVrchatClientFactory, VrchatClientFactory>();
        services.AddSingleton<SavedCredentialStore>();
        // The owner's webhooks. A named client of their own: these go to the owner's receiver, not
        // to VRChat, whose calls stay with VrchatApiClient alone. The factory's request logging is
        // off for it, since that logs the address, which is a secret.
        services.TryAddSingleton(new VRCX.Common.Options.WebhookOptions());
        services.AddSingleton<IWebhookHostResolver, DnsWebhookHostResolver>();
        services.AddHttpClient(WebhookSender.ClientName, c => c.Timeout = WebhookSender.Timeout)
            .ConfigurePrimaryHttpMessageHandler(WebhookSender.CreateHandler)
            .RemoveAllLoggers();
        services.AddSingleton<WebhookSender>();
        services.AddSingleton<AccountWebhooks>();
        services.AddSingleton<VRCX.Common.Features.Accounts.SessionAlerts>();
        services.AddSingleton<ISessionEvents>(sp => sp.GetRequiredService<VRCX.Common.Features.Accounts.SessionAlerts>());
        services.AddSingleton<IAccountSessionManager, AccountSessionManager>();
        services.AddSingleton<CurrentUserCache>();
        services.AddSingleton<IAvatarImageResolver, AvatarImageResolver>();
        services.AddSingleton<VrchatStore>();
        services.AddSingleton<PresenceLocks>();
        services.AddSingleton<PresenceDebouncer>();
        services.AddSingleton<FeedService>();
        services.AddSingleton<AvatarFeedCleanup>();
        services.AddSingleton<ChartsService>();
        services.AddSingleton<MutualGraphService>();
        services.AddSingleton<IPipelineIngestor, PipelineIngestor>();
        services.AddSingleton<IAccountSyncService, AccountSyncService>();
        services.AddSingleton<ILiveEventBus, LiveEventBus>();
        services.AddHttpClient(YouTubeLookup.ClientName, c => c.Timeout = TimeSpan.FromSeconds(10));
        services.AddSingleton<YouTubeLookup>();
        services.AddHttpClient(VrchatStatus.ClientName, c => c.Timeout = TimeSpan.FromSeconds(10));
        services.AddSingleton<VrchatStatus>();
        services.AddSingleton<GameLogIngestor>();
        services.AddSingleton<IpcIngestor>();
        services.AddSingleton<LiveSocketHandler>();
        // Live topics (docs/live-topics.md): the hub, and one singleton per topic.
        services.AddSingleton<TopicHub>();
        services.AddSingleton<FriendLogTopic>();
        services.AddSingleton<ILiveTopic>(sp => sp.GetRequiredService<FriendLogTopic>());
        services.AddSingleton<FriendsTopic>();
        services.AddSingleton<ILiveTopic>(sp => sp.GetRequiredService<FriendsTopic>());
        services.AddSingleton<NotificationsTopic>();
        services.AddSingleton<ILiveTopic>(sp => sp.GetRequiredService<NotificationsTopic>());
        services.AddSingleton<NotificationWriter>();
        services.AddSingleton<FriendWriter>();
        services.AddSingleton<CurrentInstanceTopic>();
        services.AddSingleton<ILiveTopic>(sp => sp.GetRequiredService<CurrentInstanceTopic>());
        services.AddSingleton<CurrentInstanceWriter>();
        services.AddSingleton<ILiveTopic, VRCX.Common.Features.Desktop.DesktopTopic>();
        services.AddSingleton<ILiveTopic, VRCX.Common.Features.Desktop.PhotonTopic>();
        services.AddSingleton<GameLogTopic>();
        services.AddSingleton<ILiveTopic>(sp => sp.GetRequiredService<GameLogTopic>());
        services.AddSingleton<GameLogWriter>();
        services.AddSingleton<FeedTopic>();
        services.AddSingleton<ILiveTopic>(sp => sp.GetRequiredService<FeedTopic>());
        services.AddSingleton<FeedWriter>();
        services.AddSingleton<GameClientRegistry>();
        services.AddSingleton<VRCX.Common.Services.Sync.OwnAvatarsFetchLog>();
        services.AddSingleton<DesktopClients>();
        services.AddSingleton<CrashRelaunch>();
        services.AddSingleton<AgentSettingsPush>();
        services.AddSingleton<RegistryBackups>();
        services.AddSingleton<DebugLoggingCheck>();
        services.AddSingleton<AutoCacheSweep>();
        services.AddSingleton<MediaSaver>();
        services.AddSingleton<DiscordPresenceService>();
        services.AddSingleton<VRCX.Common.Services.Live.Photon.PhotonService>();
        services.AddHostedService(sp => sp.GetRequiredService<DiscordPresenceService>());
        services.AddSingleton<InstanceQueues>();
        services.AddSingleton<AccountAutomation>();
        services.AddSingleton<VRCX.Common.Features.Notifications.Routing.NotificationWebhookQueue>();
        services.AddSingleton<VRCX.Common.Features.Notifications.Routing.NotificationRouter>();
        services.AddSingleton<VRCX.Common.Features.StatusAutomation.StatusAutomationReader>();
        services.AddSingleton<VRCX.Common.Features.StatusAutomation.StatusAutomationRunner>();
        services.AddSingleton<IImageFetcher, VrchatImageFetcher>();
        services.AddSingleton<ImageCache>();

        // Read models over what is stored, per request on the request's context: the endpoints and
        // the MCP tools share them, so neither carries query logic of its own.
        services.AddScoped<VRCX.Common.Features.Accounts.AccountQueries>();
        services.AddScoped<VRCX.Common.Features.Accounts.AccountSettingsStore>();
        services.AddScoped<VRCX.Common.Features.McpTokens.McpTokenStore>();
        services.AddScoped<VRCX.Common.Features.StatusAutomation.StatusAutomationStore>();
        services.AddScoped<VRCX.Common.Features.Notifications.Routing.NotificationSettingsStore>();
        services.AddScoped<VRCX.Common.Features.Accounts.AccountLogin>();
        services.AddScoped<VRCX.Common.Features.Groups.GroupStore>();
        services.AddSingleton<VRCX.Common.Features.Accounts.AccountSessionRunner>();
        services.AddSingleton<NotificationRefresh>();
        services.AddSingleton<VRCX.Common.Features.Notifications.NotificationRefreshGate>();
        services.AddScoped<VRCX.Common.Features.Notifications.NotificationQueries>();
        services.AddScoped<VRCX.Common.Features.Notifications.NotificationActions>();
        services.AddScoped<VRCX.Common.Features.Moderation.ModerationQueries>();
        services.AddScoped<VRCX.Common.Features.Moderation.ModerationActions>();
        services.AddScoped<VRCX.Common.Features.Locations.LocationQueries>();
        services.AddScoped<VRCX.Common.Features.Locations.LocationLabelRefresh>();
        services.AddScoped<VRCX.Common.Features.Locations.CurrentLocations>();
        services.AddScoped<FriendQueries>();
        services.AddScoped<FriendActions>();
        services.AddScoped<VRCX.Common.Features.GameLog.GameLogQueries>();
        services.AddScoped<VRCX.Common.Features.GameLog.GameLogActions>();
        services.AddScoped<VRCX.Common.Features.GameLog.PreviousInstanceQueries>();
        services.AddSingleton<VRCX.Common.Services.SingleInstanceGuard>();
        services.AddScoped<VRCX.Common.Features.Users.UserQueries>();
        services.AddScoped<VRCX.Common.Features.Users.UserPresenceQueries>();
        services.AddScoped<VRCX.Common.Features.Users.UserDialogReads>();
        services.AddScoped<VRCX.Common.Features.Content.ContentQueries>();
        services.AddScoped<VRCX.Common.Features.Groups.GroupQueries>();
        services.AddScoped<VRCX.Common.Features.Groups.GroupDiscovery>();
        services.AddScoped<VRCX.Common.Features.Search.SearchStore>();
        services.AddScoped<VRCX.Common.Features.Search.AvatarDatabaseSearch>();
        services.AddHttpClient(VRCX.Common.Features.Search.AvatarDatabaseSearch.ClientName, VRCX.Common.Features.Search.AvatarDatabaseSearch.Configure);
        services.AddScoped<VRCX.Common.Features.Profile.ProfileStore>();
        services.AddScoped<VRCX.Common.Features.Users.UserNotes>();
        services.AddScoped<VRCX.Common.Features.Gallery.PrintFavorites>();
        services.AddScoped<VRCX.Common.Features.Desktop.AccountDesktop>();
        services.AddScoped<VRCX.Common.Features.Worlds.AccountWorlds>();
        services.AddScoped<VRCX.Common.Features.Avatars.OwnAvatars>();
        services.AddSingleton<VRCX.Common.Features.Voice.VoiceCommandIds>();
        services.AddScoped<VRCX.Common.Features.Voice.VoiceCommands>();
        services.AddScoped<VRCX.Common.Features.Voice.VoiceProfiles>();
        services.AddSingleton<VRCX.Common.Features.Voice.LiveVoiceControls>();
        services.AddScoped<VRCX.Common.Features.Voice.VoiceControls>();
        services.AddSingleton<VRCX.Common.Features.Avatars.SafeAvatarSwitcher>();
        services.AddHostedService(sp => sp.GetRequiredService<VRCX.Common.Features.Avatars.SafeAvatarSwitcher>());
        services.AddScoped<VRCX.Common.Features.Instances.InstanceQueries>();
        services.AddSingleton<VrchatReadCache>();
        services.AddSingleton<VRCX.Common.Features.Content.ContentRefresh>();
        services.AddScoped<VRCX.Common.Features.Users.UserSearch>();
        services.AddScoped<VRCX.Common.Features.Database.DatabaseQueries>();
        services.AddSingleton<VRCX.Common.Features.AgentUpdate.AgentUpdates>();
        services.AddScoped<VRCX.Common.Features.Favorites.FavoriteQueries>();
        services.AddScoped<VRCX.Common.Features.Favorites.FavoriteActions>();
        services.AddScoped<VRCX.Common.Features.UserActivity.UserActivityQueries>();
        services.AddScoped<VRCX.Common.Features.Activity.ActivityQueries>();
        services.AddScoped<VRCX.Common.Features.QuickSearch.QuickSearchQueries>();
        services.AddScoped<VRCX.Common.Features.Avatars.AvatarHistory>();
        services.AddScoped<VRCX.Common.Features.Memos.MemoStore>();
        services.AddScoped<VRCX.Common.Features.Notes.NoteQueries>();
        services.AddSingleton<VRCX.Common.Features.LegacyImport.LegacyImportRuns>();
        services.AddSingleton<VRCX.Common.Features.LegacyImport.LegacyImportTopic>();
        services.AddSingleton<ILiveTopic>(sp => sp.GetRequiredService<VRCX.Common.Features.LegacyImport.LegacyImportTopic>());

        return services;
    }

    private static void TryAddSingleton<T>(this IServiceCollection services, T instance) where T : class
    {
        if (services.All(d => d.ServiceType != typeof(T))) services.AddSingleton(instance);
    }
}
