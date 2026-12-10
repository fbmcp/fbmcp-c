// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Agents;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Ingest;
using Fbmcp.Api.Operator;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Fbmcp.Api.Hosting;

/// <summary>
/// Three OpenAPI documents (docs/features/operator-api.md): the agent contract, the ingest calls, and the
/// operator API the portal's client is generated from. Served at /openapi/{name}.json.
/// </summary>
internal static class OpenApiSetup
{
    public const string OperatorGroup = "operator";

    public static readonly IReadOnlyList<string> Documents = [AgentEndpoints.Group, IngestEndpoints.Group, OperatorGroup];

    public static void Add(IServiceCollection services)
    {
        Add(services, AgentEndpoints.Group, "fbmcp-c agent API",
            "The calls fbmcp-w agents make (docs/api/agent-contract.yaml). Agent token as bearer or X-Api-Key.", AgentSchemes);
        Add(services, IngestEndpoints.Group, "fbmcp-c ingest API",
            "Filtered rows and summaries from fbmdr's http reporter, with the agent's token.", AgentSchemes);
        Add(services, OperatorGroup, "fbmcp-c operator API",
            "The API of the fbmcp portal. A Keycloak access token, checked by fbmcp-a (OIDC, authorization code with PKCE).",
            OperatorScheme);
    }

    private static void Add(IServiceCollection services, string name, string title, string description, Action<OpenApiDocument, string> security) =>
        services.AddOpenApi(name, o =>
        {
            o.ShouldInclude = d => d.GroupName == name;
            o.AddDocumentTransformer((doc, _, _) =>
            {
                doc.Info = new OpenApiInfo { Title = title, Version = "1.0.0", Description = description };
                security(doc, name);
                return Task.CompletedTask;
            });
        });

    private static void AgentSchemes(OpenApiDocument doc, string name)
    {
        doc.AddComponent<IOpenApiSecurityScheme>("bearer", new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer" });
        doc.AddComponent<IOpenApiSecurityScheme>("apiKey", new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Header, Name = AgentTokenHandler.ApiKeyHeader,
        });
        doc.Security =
        [
            new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("bearer", doc)] = [] },
            new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("apiKey", doc)] = [] },
        ];
    }

    private static void OperatorScheme(OpenApiDocument doc, string name)
    {
        doc.AddComponent<IOpenApiSecurityScheme>("bearer", new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            Description = "A Keycloak access token for fbmcp-c; fbmcp-a checks it and its roles.",
        });
        doc.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("bearer", doc)] = [] }];
    }
}
