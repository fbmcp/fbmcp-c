// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;
using Fbmcp.Api.Agents;
using Fbmcp.Api.Auth;
using Fbmcp.Auth;
using Fbmcp.Auth.Database;
using Fbmcp.Auth.Identity;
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

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

RowRules rowRules = DatabaseRules.For(builder.Configuration.GetValue("Access:SeparateUsers", false));
if (DatabaseSetup.IsAsked(args))
{
    // The step before a new version starts: it alone uses the account that owns the tables.
    await DatabaseSetup.RunAsync<FbmcpDbContext>(builder.Configuration, rowRules, (o, c) => o.UseFbmcp(c), o => new FbmcpDbContext(o));
    return;
}

// Kestrel: long-polls wait up to 60 s, SSE streams stay open; batches of events, audit entries and rows are large.
// Segment requests are compressed columns: 16 segments of 1,000 rows are well under a megabyte.
builder.WebHost.ConfigureKestrel(k =>
{
    k.Limits.MaxRequestBodySize = 32 * 1024 * 1024;
    k.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(3);
});

builder.AddServiceIdentity();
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

s.AddFbmcpDatabase<FbmcpDbContext>(builder.Configuration, rowRules, (o, c) => o.UseFbmcp(c));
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
s.AddLeavers<Fbmcp.Api.Core.Leaving.PortalLeaver>(builder.Configuration["Accounts:Url"]);
s.AddScoped<Fbmcp.Api.Core.Dedupe.DedupeService>();
s.AddScoped<Fbmcp.Api.Core.Runs.SourceCursors>();
s.Configure<SourcesOptions>(builder.Configuration.GetSection(SourcesOptions.Section));
s.AddOptions<ActivityOptions>().Bind(builder.Configuration.GetSection(ActivityOptions.Section))
    .Validate(o => o.IsValid, "Activity:SealKey is missing or shorter than 32 characters. It seals the record of what users changed.").ValidateOnStart();
s.AddSingleton(sp => new ActionSeal(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ActivityOptions>>().Value));
s.AddScoped<PortalActionLog>();
s.AddScoped<UsageService>();
s.AddScoped<Fbmcp.Api.Core.Dashboards.DashboardService>();
s.AddScoped<Fbmcp.Api.Core.WorkflowGroups.WorkflowGroupService>();
s.AddScoped<Fbmcp.Api.Core.SavedFilters.SavedFilterService>();
s.AddScoped<Fbmcp.Api.Core.Assistant.AssistantPromptService>();
s.AddScoped<Fbmcp.Api.Core.Assistant.AssistantFeedbackService>();
s.AddScoped<Fbmcp.Api.Core.Assistant.AssistantUsageService>();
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
s.AddHttpClient<Fbmcp.Api.Core.AutoReports.ReportSummaryClient>(c => c.Timeout = Timeout.InfiniteTimeSpan).ToService(ServiceNames.Assist); // It has its own: Assist:TimeoutSeconds.
s.Configure<MlOptions>(builder.Configuration.GetSection(MlOptions.Section));
s.AddHttpClient<Fbmcp.Api.Core.Ml.MlClient>(c => c.Timeout = Timeout.InfiniteTimeSpan).ToService(ServiceNames.Ml); // It has its own: Ml:TimeoutSeconds.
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
s.AddHttpClient<Fbmcp.Api.Core.Alerts.AutoIncidentClient>(c => c.Timeout = TimeSpan.FromSeconds(15)).ToService(ServiceNames.Incidents);
s.AddScoped<Fbmcp.Api.Core.Alerts.AlertService>();
s.AddScoped<Fbmcp.Api.Core.Alerts.AlertEvaluator>();
s.AddScoped<Fbmcp.Api.Core.Alerts.MonitoringStatusService>();
bool monitoring = builder.Configuration.GetValue("Monitoring:Enabled", true);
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
// After the two above: the first rounds of these two need the licenses they load.
s.AddHostedService<AutoReportJob>();
if (monitoring)
{
    s.AddHostedService<AlertEvaluatorJob>();
}

// Portal users: tokens checked by fbmcp-a, which owns the Keycloak integration.
s.AddFbmcpAuth(builder.Configuration);
// Agents: fbmcp-c's own tokens, accepted on the agent and ingest paths only. fbmcp-a is never asked about them.
s.AddAuthentication(o => o.DefaultAuthenticateScheme = PortalTokenHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, PortalTokenHandler>(PortalTokenHandler.SchemeName, null)
    .AddScheme<AuthenticationSchemeOptions, AgentTokenHandler>(AgentTokenHandler.SchemeName, null);
s.AddAuthorizationBuilder()
    .AddPolicy(Policies.Agent, p => p.AddAuthenticationSchemes(AgentTokenHandler.SchemeName).RequireClaim(AgentClaims.AgentId)
        .RequireAssertion(c => !c.User.HasClaim(AgentClaims.AgentDisabled, "true")));

s.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database").AddCheck<LicenseHealthCheck>("license");
OpenApiSetup.Add(s);
ApiRateLimit.Add(s, builder.Configuration);

WebApplication app = builder.Build();

await app.CheckDatabaseAsync();

// Agents come through the proxy, or run in this container. People come through the gateway; programs that work for the
// owner of the installation send tokens of their own through the proxy.
string[] agentPaths = ["/agents", "/work", "/runs", "/audit", "/workflows", "/ingest"];
var callers = new ServiceCallers()
    .AllowLocal("/health", ServiceNames.Proxy)
    .Allow("/api/v1", ServiceNames.Gateway, ServiceNames.Query, ServiceNames.Admin, ServiceNames.Assist, ServiceNames.Proxy)
    // Everything about a person leaves together, as one file that the gateway makes.
    .Allow("/api/v1" + OwnDataEndpoints.Path, ServiceNames.Gateway)
    .Allow("/openapi", ServiceNames.Gateway, ServiceNames.Proxy)
    .Allow(Fbmcp.Api.Internal.AssistantUsageEndpoints.Path, ServiceNames.Assist, ServiceNames.Houses, ServiceNames.Messages);
foreach (string path in agentPaths)
{
    callers.AllowLocal(path, ServiceNames.Proxy);
}
app.UseServiceCallers(callers);
app.UseExceptionHandler();
app.UseSecurityEvents();
app.UseStatusCodePages();

StartupIntegrityVerifier.VerifyOnStartup(
    AppContext.BaseDirectory,
    null,
    MaskedKeyVault.IntegrityEnforced,
    typeof(LicenseVerifier).Assembly,
    typeof(LicenseEnforcement).Assembly);
app.UseRequestDecompression();
app.UseAuthWithDatabase();
// After authorization, so the limit is per signed-in user (Hosting/ApiRateLimit.cs).
app.UseRateLimiter();
// After authorization: an anonymous caller gets 401, never the license state.
app.UseLicenseEnforcement();

// The API's shape is not public: any signed-in portal user may read it, nobody else.
app.MapOpenApi("/openapi/{documentName}.json").RequireAuthorization(Permissions.DataRead);
app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready");

AgentEndpoints.Map(app);
IngestEndpoints.Map(app);
Fbmcp.Api.Internal.AssistantUsageEndpoints.Map(app);
bool headlessMonitoring = app.Configuration.GetValue("Monitoring:Headless", false);
string[] operatorLicenseProducts = headlessMonitoring
    ? [LicenseProducts.FbmcpC]
    : [LicenseProducts.FbmcpC, LicenseProducts.Daph];
RouteGroupBuilder api = app.MapGroup("/api/v1").WithGroupName(OpenApiSetup.OperatorGroup)
    .WithMetadata(new Microsoft.AspNetCore.Mvc.ProducesResponseTypeAttribute(StatusCodes.Status401Unauthorized))
    .WithMetadata(new Microsoft.AspNetCore.Mvc.ProducesResponseTypeAttribute(StatusCodes.Status403Forbidden))
    .WithMetadata(new Microsoft.AspNetCore.Mvc.ProducesResponseTypeAttribute(typeof(Microsoft.AspNetCore.Mvc.ProblemDetails), StatusCodes.Status402PaymentRequired, "application/problem+json"))
    .WithMetadata(new RequiresLicense(StatusCodes.Status402PaymentRequired, operatorLicenseProducts))
    .RequireRateLimiting(ApiRateLimit.Policy)
    .RequirePermissions(RoutePermissions.ByOperation);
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
api.MapOwnData(Fbmcp.Api.Core.Leaving.PortalOwnData.All, (sp, user, rows) => Fbmcp.Api.Core.Leaving.PortalOwnData.OfOthersAsync(sp.GetRequiredService<FbmcpDbContext>(), user, rows));
api.MapKeepingPeriods(sp =>
{
    RetentionOptions keep = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<RetentionOptions>>().Value;
    return [new("visits", keep.UsageDays), new("actions", keep.PortalActionsDays), new("assistant", keep.AssistantDays)];
});
if (monitoring)
{
    AlertEndpoints.Map(api);
    MonitoringStatusEndpoints.Map(api);
    ChangeEventEndpoints.Map(api);
    TraceAndTopologyEndpoints.Map(api);
}

// Run folders a crash left behind.
app.Services.GetRequiredService<Fbmcp.Api.Core.Sandbox.SandboxService>().Sweep();
app.Services.GetRequiredService<PortalIngestService>().Sweep();

await app.RunAsync();

/// <summary>The host. Public for WebApplicationFactory in the tests.</summary>
public partial class Program;
