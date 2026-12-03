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

    public static void Add(IServiceCollection services, IConfiguration config)
    {
        string keycloak = config[$"{KeycloakOptions.Section}:Authority"] ?? "";
        Add(services, AgentEndpoints.Group, "fbmcp-c agent API",
            "The calls fbmcp-w agents make (docs/api/agent-contract.yaml). Agent token as bearer or X-Api-Key.", AgentSchemes);
        Add(services, IngestEndpoints.Group, "fbmcp-c ingest API",
            "Filtered rows and summaries from fbmdr's http reporter, with the agent's token.", AgentSchemes);
        Add(services, OperatorGroup, "fbmcp-c operator API",
            "The API of the fbmcp portal. Keycloak access tokens (OIDC, authorization code with PKCE).",
            (doc, _) => OperatorScheme(doc, keycloak));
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

    private static void OperatorScheme(OpenApiDocument doc, string authority)
    {
        string realm = string.IsNullOrEmpty(authority) ? "https://keycloak.example/realms/fbmcp" : authority.TrimEnd('/');
        doc.AddComponent<IOpenApiSecurityScheme>("keycloak", new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.OAuth2,
            Flows = new OpenApiOAuthFlows
            {
                AuthorizationCode = new OpenApiOAuthFlow
                {
                    AuthorizationUrl = new Uri(realm + "/protocol/openid-connect/auth"),
                    TokenUrl = new Uri(realm + "/protocol/openid-connect/token"),
                    Scopes = new Dictionary<string, string> { ["openid"] = "OpenID Connect" },
                },
            },
        });
        doc.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("keycloak", doc)] = ["openid"] }];
    }
}
