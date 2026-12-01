// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;
using Fbmcp.Api.Agents;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Agents;
using Fbmcp.Api.Core.Audit;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Embeddings;
using Fbmcp.Api.Core.Ingest;
using Fbmcp.Api.Core.Maintenance;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Api.Core.Runs;
using Fbmcp.Api.Core.Search;
using Fbmcp.Api.Core.Work;
using Fbmcp.Api.Data;
using Fbmcp.Api.Hosting;
using Fbmcp.Api.Ingest;
using Fbmcp.Api.Jobs;
using Fbmcp.Api.Operator;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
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
s.Configure<EmbeddingsOptions>(builder.Configuration.GetSection(EmbeddingsOptions.Section));
s.Configure<IngestOptions>(builder.Configuration.GetSection(IngestOptions.Section));

string connection = builder.Configuration.GetConnectionString("Database")
    ?? throw new InvalidOperationException("ConnectionStrings:Database is not set.");
s.AddDbContext<FbmcpDbContext>(o => o.UseFbmcp(connection));
s.AddScoped<ConfigService>();
s.AddScoped<AgentRegistry>();
s.AddScoped<CredentialService>();
s.AddScoped<WorkService>();
s.AddScoped<RunService>();
s.AddScoped<IngestService>();
s.AddScoped<HashVerifier>();
s.AddScoped<AuditChainService>();
s.AddScoped<EmbeddingIndexer>();
s.AddScoped<RowSearchService>();
s.AddScoped<SummaryQueries>();
s.AddScoped<RowHistogramService>();
s.AddScoped<RowSeriesService>();
s.AddScoped<PartitionService>();
s.AddScoped<RetentionService>();
s.AddScoped<PortalActionLog>();
s.AddSingleton<IEmbedderProvider, OnnxEmbedderProvider>();
s.AddHostedService<LeaseExpiryJob>();
s.AddHostedService<MaintenanceJob>();
s.AddHostedService<EmbeddingJob>();
s.AddHostedService<HashVerificationJob>();

var keycloak = builder.Configuration.GetSection(KeycloakOptions.Section).Get<KeycloakOptions>() ?? new KeycloakOptions();
s.AddAuthentication()
    .AddScheme<AuthenticationSchemeOptions, AgentTokenHandler>(AgentTokenHandler.SchemeName, null)
    .AddJwtBearer(KeycloakSetup.Scheme, o => KeycloakSetup.Configure(o, keycloak));
s.AddAuthorizationBuilder()
    .AddPolicy(Policies.Agent, p => p.AddAuthenticationSchemes(AgentTokenHandler.SchemeName).RequireClaim(Claims.AgentId)
        .RequireAssertion(c => !c.User.HasClaim(Claims.AgentDisabled, "true")))
    .AddPolicy(Policies.Viewer, p => p.AddAuthenticationSchemes(KeycloakSetup.Scheme).RequireRole(Roles.Viewer, Roles.Operator, Roles.Admin))
    .AddPolicy(Policies.Operator, p => p.AddAuthenticationSchemes(KeycloakSetup.Scheme).RequireRole(Roles.Operator, Roles.Admin))
    .AddPolicy(Policies.Admin, p => p.AddAuthenticationSchemes(KeycloakSetup.Scheme).RequireRole(Roles.Admin));

// The portal on another origin (Q11). Only /api/v1 allows it; the agent API never does.
string[] origins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? [];
s.AddCors(o => o.AddPolicy("portal", p => p.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod()
    .WithExposedHeaders("ETag", "Location", "Content-Disposition")));
s.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database");
OpenApiSetup.Add(s, builder.Configuration);

WebApplication app = builder.Build();

if (app.Configuration.GetValue("Database:MigrateOnStartup", false))
{
    await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<FbmcpDbContext>().Database.MigrateAsync();
}

app.UseExceptionHandler();
app.UseStatusCodePages();

// The portal's built files on the same origin (Q11, docs/plan.md 6.2), when Portal:Path is set.
string? portal = app.Configuration["Portal:Path"];
PhysicalFileProvider? portalFiles = string.IsNullOrEmpty(portal) ? null
    : new PhysicalFileProvider(Path.GetFullPath(portal, app.Environment.ContentRootPath));
if (portalFiles is not null)
{
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = portalFiles });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = portalFiles });
}

app.UseCors();
app.UseRequestDecompression();
app.UseAuthentication();
app.UseAuthorization();

app.MapOpenApi("/openapi/{documentName}.json");
app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready");

AgentEndpoints.Map(app);
IngestEndpoints.Map(app);
RouteGroupBuilder api = app.MapGroup("/api/v1").WithGroupName(OpenApiSetup.OperatorGroup).RequireCors("portal")
    .WithMetadata(new Microsoft.AspNetCore.Mvc.ProducesResponseTypeAttribute(StatusCodes.Status401Unauthorized))
    .WithMetadata(new Microsoft.AspNetCore.Mvc.ProducesResponseTypeAttribute(StatusCodes.Status403Forbidden));
WorkflowAndWorkEndpoints.Map(api);
DataEndpoints.Map(api);
AdminEndpoints.Map(api);
StreamEndpoints.Map(api);

if (portalFiles is not null)
{
    // Client-side routes of the portal fall back to index.html; API paths never do.
    app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = portalFiles });
}

await app.RunAsync();

/// <summary>The host. Public for WebApplicationFactory in the tests.</summary>
public partial class Program;
