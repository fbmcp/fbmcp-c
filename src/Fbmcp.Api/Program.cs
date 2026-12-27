// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;
using Fbmcp.Api.Agents;
using Fbmcp.Api.Auth;
using Fbmcp.Auth;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Agents;
using Fbmcp.Api.Core.Audit;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Ingest;
using Fbmcp.Api.Core.Licensing;
using Fbmcp.Api.Core.Maintenance;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Core.Runs;
using Fbmcp.Api.Core.Runtime;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Core.Work;
using Fbmcp.Api.Data;
using Fbmcp.Api.Hosting;
using Fbmcp.Api.Ingest;
using Fbmcp.Api.Jobs;
using Fbmcp.Api.Licensing;
using Fbmcp.Api.Operator;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting.WindowsServices;

// A Windows service starts in System32: settings files and the portal path are read next to the program instead.
WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = WindowsServiceHelpers.IsWindowsService() ? AppContext.BaseDirectory : null,
});
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);
builder.Host.UseWindowsService(o => o.ServiceName = "fbmcp-c");

// Kestrel: long-polls wait up to 60 s, SSE streams stay open; batches of events, audit entries and rows are large.
// Segment requests are compressed columns: 16 segments of 1,000 rows are well under a megabyte.
builder.WebHost.ConfigureKestrel(k =>
{
    k.Limits.MaxRequestBodySize = 32 * 1024 * 1024;
    k.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(3);
});

IServiceCollection s = builder.Services;
s.AddRequestDecompression();
s.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
s.AddProblemDetails();
s.AddSingleton(TimeProvider.System);
s.Configure<AgentsOptions>(builder.Configuration.GetSection(AgentsOptions.Section));
s.Configure<WorkOptions>(builder.Configuration.GetSection(WorkOptions.Section));
s.Configure<ConfigsOptions>(builder.Configuration.GetSection(ConfigsOptions.Section));
s.Configure<RetentionOptions>(builder.Configuration.GetSection(RetentionOptions.Section));
s.Configure<IngestOptions>(builder.Configuration.GetSection(IngestOptions.Section));
s.Configure<PortalIngestOptions>(builder.Configuration.GetSection(PortalIngestOptions.Section));
s.Configure<LicenseOptions>(builder.Configuration.GetSection(LicenseOptions.Section));
s.Configure<Fbmcp.Api.Core.Sandbox.SandboxOptions>(builder.Configuration.GetSection(Fbmcp.Api.Core.Sandbox.SandboxOptions.Section));
s.AddSingleton(sp => new Fbmcp.Api.Core.Sandbox.SandboxService(
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Fbmcp.Api.Core.Sandbox.SandboxOptions>>(),
    sp.GetRequiredService<ILogger<Fbmcp.Api.Core.Sandbox.SandboxService>>(),
    sp.GetRequiredService<TimeProvider>(),
    builder.Environment.ContentRootPath));
s.AddSingleton(sp => new PortalIngestService(
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PortalIngestOptions>>(),
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Fbmcp.Api.Core.Sandbox.SandboxOptions>>(),
    sp.GetRequiredService<IServiceScopeFactory>(),
    sp.GetRequiredService<ILogger<PortalIngestService>>(),
    sp.GetRequiredService<TimeProvider>(),
    builder.Environment.ContentRootPath));

s.Configure<AccessOptions>(builder.Configuration.GetSection(AccessOptions.Section));

string connection = builder.Configuration.GetConnectionString("Database")
    ?? throw new InvalidOperationException("ConnectionStrings:Database is not set.");
s.AddDbContext<FbmcpDbContext>(o => o.UseFbmcp(connection));
s.AddScoped<ConfigService>();
s.AddScoped<WorkflowLifecycleService>();
s.AddScoped<AgentRegistry>();
s.AddScoped<CredentialService>();
s.AddScoped<WorkService>();
s.AddScoped<RunService>();
s.AddScoped<IngestService>();
s.AddScoped<AuditChainService>();
s.AddSingleton<SegmentCatalog>();
s.AddScoped<SegmentQuery>();
s.AddSingleton<ChartCache>();
s.AddScoped<RowSearchService>();
s.AddScoped<SummaryQueries>();
s.AddScoped<Fbmcp.Api.Core.Settings.DetectionSettingsService>();
s.AddScoped<OverviewQueries>();
s.AddScoped<Fbmcp.Api.Core.Reports.ReportQueries>();
s.AddScoped<Fbmcp.Api.Core.Reports.ReportService>();
s.AddScoped<CategoryQueries>();
s.AddScoped<Fbmcp.Api.Core.Measures.MeasureQueries>();
s.AddScoped<Fbmcp.Api.Core.Measures.MeasureChanges>();
s.AddScoped<Fbmcp.Api.Core.Dedupe.AsOfTotals>();
s.AddScoped<Fbmcp.Api.Core.Measures.SubjectJoin>();
s.AddScoped<Fbmcp.Api.Core.Configs.Datasets>();
s.AddScoped<Fbmcp.Api.Core.Rules.RuleQueries>();
s.AddScoped<Fbmcp.Api.Core.Rules.ConditionCases>();
s.AddScoped<Fbmcp.Api.Core.Rules.RuleResults>();
s.AddSingleton<Fbmcp.Api.Core.Rules.ConditionMemo>();
s.AddScoped<RowHistogramService>();
s.AddScoped<RowSeriesService>();
s.AddScoped<RowAttrsService>();
s.AddScoped<Fbmcp.Api.Core.Query.PostgresFc2QueryEngine>();
s.AddScoped<Fbmcp.Api.Core.Query.IAnalyticalQueryEngine>(p => p.GetRequiredService<Fbmcp.Api.Core.Query.PostgresFc2QueryEngine>());
s.AddScoped<PartitionService>();
s.AddScoped<RetentionService>();
s.AddScoped<Fbmcp.Api.Core.Dedupe.DedupeService>();
s.AddScoped<Fbmcp.Api.Core.Runs.SourceCursors>();
s.Configure<SourcesOptions>(builder.Configuration.GetSection(SourcesOptions.Section));
s.AddScoped<PortalActionLog>();
s.AddScoped<UsageService>();
s.AddScoped<Fbmcp.Api.Core.Dashboards.DashboardService>();
s.AddScoped<Fbmcp.Api.Core.WorkflowGroups.WorkflowGroupService>();
s.AddScoped<Fbmcp.Api.Core.SavedFilters.SavedFilterService>();
s.AddScoped<Fbmcp.Api.Core.Assistant.AssistantPromptService>();
s.AddScoped<Fbmcp.Api.Core.Assistant.AssistantFeedbackService>();
s.AddScoped<Fbmcp.Api.Core.ReportDocuments.ReportDocumentService>();
s.AddHostedService<LeaseExpiryJob>();
s.AddHostedService<MaintenanceJob>();
s.Configure<DedupeOptions>(builder.Configuration.GetSection(DedupeOptions.Section));
s.AddHostedService<DedupeJob>();
s.Configure<HomesOptions>(builder.Configuration.GetSection(HomesOptions.Section));
s.AddScoped<Fbmcp.Api.Core.Homes.HomeService>();
s.AddScoped<Fbmcp.Api.Core.Homes.HomeQueries>();
s.AddScoped<Fbmcp.Api.Core.Homes.AreaPriceQueries>();
s.AddScoped<Fbmcp.Api.Core.Homes.AskingPriceQueries>();
s.AddSingleton<Fbmcp.Api.Core.Homes.AreaPriceMemo>();
s.AddHostedService<HomesJob>();
s.Configure<AutoReportOptions>(builder.Configuration.GetSection(AutoReportOptions.Section));
s.Configure<AssistOptions>(builder.Configuration.GetSection(AssistOptions.Section));
s.AddHttpClient<Fbmcp.Api.Core.AutoReports.ReportSummaryClient>(c => c.Timeout = Timeout.InfiniteTimeSpan); // It has its own: Assist:TimeoutSeconds.
s.Configure<MlOptions>(builder.Configuration.GetSection(MlOptions.Section));
s.AddHttpClient<Fbmcp.Api.Core.Ml.MlClient>(c => c.Timeout = Timeout.InfiniteTimeSpan); // It has its own: Ml:TimeoutSeconds.
IDataProtectionBuilder dp = s.AddDataProtection().SetApplicationName("fbmcp-c");
string? alertKeysDir = builder.Configuration["Alerts:KeysDir"];
if (!string.IsNullOrWhiteSpace(alertKeysDir))
{
    Directory.CreateDirectory(alertKeysDir);
    dp.PersistKeysToFileSystem(new DirectoryInfo(alertKeysDir));
}
s.Configure<AlertsOptions>(builder.Configuration.GetSection(AlertsOptions.Section));
s.Configure<MonitoringOptions>(builder.Configuration.GetSection(MonitoringOptions.Section));
s.AddHttpClient<Fbmcp.Api.Core.Alerts.NotificationDispatcher>(c => c.Timeout = TimeSpan.FromSeconds(15));
s.AddHttpClient<Fbmcp.Api.Core.Alerts.AutoIncidentClient>(c => c.Timeout = TimeSpan.FromSeconds(15));
s.AddScoped<Fbmcp.Api.Core.Alerts.AlertService>();
s.AddScoped<Fbmcp.Api.Core.Alerts.AlertEvaluator>();
s.AddScoped<Fbmcp.Api.Core.Alerts.MonitoringStatusService>();
bool monitoring = builder.Configuration.GetValue("Monitoring:Enabled", true);
if (monitoring)
{
    s.AddHostedService<AlertEvaluatorJob>();
}
s.AddScoped<Fbmcp.Api.Core.Hygiene.HygieneService>();
s.AddScoped<LogPatternService>();
s.AddScoped<Fbmcp.Api.Core.Traces.TraceService>();
s.AddScoped<Fbmcp.Api.Core.Topology.TopologyService>();
s.AddScoped<Fbmcp.Api.Core.AutoReports.ReportBuilder>();
s.AddScoped<Fbmcp.Api.Core.AutoReports.AutoReportService>();
s.AddSingleton<Fbmcp.Api.Core.AutoReports.AutoReportRunner>();
s.AddSingleton(LicenseKeys.Production);
s.AddSingleton<LicenseService>();
s.AddSingleton<EntitlementPolicy>();
s.AddScoped<ExecutionContextGate>();
s.AddHostedService<LicenseRefreshJob>();
s.AddHostedService<IntegrityHostedService>();
s.AddHostedService<AutoReportJob>(); // After the two above: its first round needs the licenses they load.

// Portal users: tokens checked by fbmcp-a, which owns the Keycloak integration (docs/features/auth.md).
s.AddFbmcpAuth(builder.Configuration);
// Agents: fbmcp-c's own tokens, accepted on the agent and ingest paths only.
s.AddAuthentication()
    .AddScheme<AuthenticationSchemeOptions, AgentTokenHandler>(AgentTokenHandler.SchemeName, null);
s.AddAuthorizationBuilder()
    .AddPolicy(Policies.Agent, p => p.AddAuthenticationSchemes(AgentTokenHandler.SchemeName).RequireClaim(AgentClaims.AgentId)
        .RequireAssertion(c => !c.User.HasClaim(AgentClaims.AgentDisabled, "true")));

// The portal on another origin. Only /api/v1 allows it; the agent API never does.
string[] origins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? [];
s.AddCors(o => o.AddPolicy("portal", p => p.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod()
    .WithExposedHeaders("ETag", "Location", "Content-Disposition")));
s.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database").AddCheck<LicenseHealthCheck>("license");
OpenApiSetup.Add(s);
ApiRateLimit.Add(s, builder.Configuration);
ProxyHeaders.Add(s, builder.Configuration);

WebApplication app = builder.Build();

if (app.Configuration.GetValue("Database:MigrateOnStartup", false))
{
    await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
    Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade database = scope.ServiceProvider.GetRequiredService<FbmcpDbContext>().Database;
    // A migration may copy every stored row, which takes longer than the 30 seconds a command normally gets.
    database.SetCommandTimeout(TimeSpan.Zero);
    await database.MigrateAsync();
}

// First, so every later step sees the client's address, not the proxy's (Hosting/ProxyHeaders.cs).
app.UseProxyHeaders(app.Configuration);
app.UseExceptionHandler();
app.UseSecurityEvents();
app.UseStatusCodePages();

// The portal's built files on the same origin (docs/features/operator-api.md), when Portal:Path is set.
string? portal = app.Configuration["Portal:Path"];
PhysicalFileProvider? portalFiles = string.IsNullOrEmpty(portal) ? null
    : new PhysicalFileProvider(Path.GetFullPath(portal, app.Environment.ContentRootPath));
StartupIntegrityVerifier.VerifyOnStartup(
    AppContext.BaseDirectory,
    portalFiles?.Root,
    MaskedKeyVault.IntegrityEnforced,
    typeof(LicenseVerifier).Assembly,
    typeof(LicenseEnforcement).Assembly);
if (portalFiles is not null)
{
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = portalFiles });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = portalFiles });
}

app.UseCors();
app.UseRequestDecompression();
app.UseAuthentication();
app.UseAuthorization();
// After authorization, so the limit is per signed-in user (Hosting/ApiRateLimit.cs).
app.UseRateLimiter();
// After authorization: an anonymous caller gets 401, never the license state (docs/features/licensing.md).
app.UseLicenseEnforcement();

// The API's shape is not public: any signed-in portal user may read it, nobody else (docs/features/auth.md).
app.MapOpenApi("/openapi/{documentName}.json").RequireAuthorization(Policies.Viewer);
app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready");

AgentEndpoints.Map(app);
IngestEndpoints.Map(app);
bool headlessMonitoring = app.Configuration.GetValue("Monitoring:Headless", false) && portalFiles is null;
string[] operatorLicenseProducts = headlessMonitoring
    ? [LicenseProducts.FbmcpC]
    : [LicenseProducts.FbmcpC, LicenseProducts.Daph];
RouteGroupBuilder api = app.MapGroup("/api/v1").WithGroupName(OpenApiSetup.OperatorGroup).RequireCors("portal")
    .WithMetadata(new Microsoft.AspNetCore.Mvc.ProducesResponseTypeAttribute(StatusCodes.Status401Unauthorized))
    .WithMetadata(new Microsoft.AspNetCore.Mvc.ProducesResponseTypeAttribute(StatusCodes.Status403Forbidden))
    .WithMetadata(new Microsoft.AspNetCore.Mvc.ProducesResponseTypeAttribute(typeof(Microsoft.AspNetCore.Mvc.ProblemDetails), StatusCodes.Status402PaymentRequired, "application/problem+json"))
    .WithMetadata(new RequiresLicense(StatusCodes.Status402PaymentRequired, operatorLicenseProducts))
    .RequireRateLimiting(ApiRateLimit.Policy);
if (app.Configuration.GetValue("Access:SeparateUsers", false))
{
    RouteAudiences.KeepStaffCalls(api);
}
WorkflowAndWorkEndpoints.Map(api);
DataEndpoints.Map(api);
AdminEndpoints.Map(api);
StreamEndpoints.Map(api, monitoring);
LicenseEndpoints.Map(api);
DashboardEndpoints.Map(api);
WorkflowGroupEndpoints.Map(api);
SavedFilterEndpoints.Map(api);
DetectionSettingsEndpoints.Map(api);
AssistantEndpoints.Map(api);
ReportDocumentEndpoints.Map(api);
ReportScheduleEndpoints.Map(api);
UsageEndpoints.Map(api);
SandboxEndpoints.Map(api);
EntitlementEndpoints.Map(api);
MlEndpoints.Map(api);
HomeEndpoints.Map(api);
HygieneEndpoints.Map(api);
if (monitoring)
{
    AlertEndpoints.Map(api);
    MonitoringStatusEndpoints.Map(api);
    ChangeEventEndpoints.Map(api);
    TraceAndTopologyEndpoints.Map(api);
}

if (portalFiles is not null)
{
    // Client-side routes of the portal fall back to index.html; API paths never do.
    app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = portalFiles });
}

// Run folders a crash left behind (docs/features/sandbox.md).
app.Services.GetRequiredService<Fbmcp.Api.Core.Sandbox.SandboxService>().Sweep();
app.Services.GetRequiredService<PortalIngestService>().Sweep();

await app.RunAsync();

/// <summary>The host. Public for WebApplicationFactory in the tests.</summary>
public partial class Program;
