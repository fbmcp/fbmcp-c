// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json.Nodes;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Ml;
using Fbmcp.Api.Core.Portal;
using Microsoft.AspNetCore.Mvc;

namespace Fbmcp.Api.Operator;

/// <summary>
/// Operator API gateway to the optional fbmcp-ml engine (/api/v1/ml/*). Read and scoring endpoints require Viewer;
/// training and deleting models require Operator and are recorded in the portal action log.
/// </summary>
internal static class MlEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        RouteGroupBuilder g = api.MapGroup("/ml").WithTags("ML");
        g.MapGet("/status", Status).WithName("getMlStatus").RequireAuthorization(Policies.Viewer);

        g.MapPost("/anomaly/detect", DetectAnomalies).WithName("mlDetectAnomalies").RequireAuthorization(Policies.Viewer);
        g.MapPost("/attribution/explain", ExplainAttribution).WithName("mlExplainAttribution").RequireAuthorization(Policies.Viewer);
        g.MapPost("/forecast/predict", PredictForecast).WithName("mlPredictForecast").RequireAuthorization(Policies.Viewer);
        g.MapPost("/forecast/pace", PredictPace).WithName("mlPredictPace").RequireAuthorization(Policies.Viewer);
        g.MapPost("/precursors/mine", MinePrecursors).WithName("mlMinePrecursors").RequireAuthorization(Policies.Viewer);
        g.MapPost("/patterns/cluster", ClusterPatterns).WithName("mlClusterPatterns").RequireAuthorization(Policies.Viewer);

        g.MapGet("/models", ListModels).WithName("mlListModels").RequireAuthorization(Policies.Viewer);
        g.MapGet("/models/{modelId}", GetModel).WithName("mlGetModel").RequireAuthorization(Policies.Viewer);
        g.MapPost("/models", TrainModel).WithName("mlTrainModel").RequireAuthorization(Policies.Operator);
        g.MapPost("/models/{modelId}/score", ScoreModel).WithName("mlScoreModel").RequireAuthorization(Policies.Viewer);
        g.MapPost("/models/{modelId}/drift", DriftModel).WithName("mlDriftModel").RequireAuthorization(Policies.Viewer);
        g.MapDelete("/models/{modelId}", DeleteModel).WithName("mlDeleteModel").RequireAuthorization(Policies.Operator);
    }

    private static async Task<IResult> Status(MlClient ml, CancellationToken ct) =>
        TypedResults.Ok(await ml.GetStatusAsync(ct));

    private static async Task<IResult> DetectAnomalies([FromBody] JsonNode body, MlClient ml, CancellationToken ct) =>
        ToHttpResult(await ml.PostAsync("v1/anomaly/detect", body, ct));

    private static async Task<IResult> ExplainAttribution([FromBody] JsonNode body, MlClient ml, CancellationToken ct) =>
        ToHttpResult(await ml.PostAsync("v1/attribution/explain", body, ct));

    private static async Task<IResult> PredictForecast([FromBody] JsonNode body, MlClient ml, CancellationToken ct) =>
        ToHttpResult(await ml.PostAsync("v1/forecast/predict", body, ct));

    private static async Task<IResult> PredictPace([FromBody] JsonNode body, MlClient ml, CancellationToken ct) =>
        ToHttpResult(await ml.PostAsync("v1/forecast/pace", body, ct));

    private static async Task<IResult> MinePrecursors([FromBody] JsonNode body, MlClient ml, CancellationToken ct) =>
        ToHttpResult(await ml.PostAsync("v1/precursors/mine", body, ct));

    private static async Task<IResult> ClusterPatterns([FromBody] JsonNode body, MlClient ml, CancellationToken ct) =>
        ToHttpResult(await ml.PostAsync("v1/patterns/cluster", body, ct));

    private static async Task<IResult> ListModels(MlClient ml, CancellationToken ct) =>
        ToHttpResult(await ml.GetAsync("v1/models", ct));

    private static async Task<IResult> GetModel(string modelId, [FromQuery] int? version, MlClient ml, CancellationToken ct)
    {
        string path = version is > 0
            ? $"v1/models/{Uri.EscapeDataString(modelId)}?version={version.Value}"
            : $"v1/models/{Uri.EscapeDataString(modelId)}";
        return ToHttpResult(await ml.GetAsync(path, ct));
    }

    private static async Task<IResult> TrainModel(
        [FromBody] JsonNode body, ClaimsPrincipal principal, MlClient ml, PortalActionLog log, CancellationToken ct)
    {
        MlCallResult res = await ml.PostAsync("v1/models", body, ct);
        if (res.IsSuccess)
        {
            string modelId = body["model_id"]?.ToString() ?? "unknown";
            PortalUser user = PortalUserClaims.Of(principal);
            await log.RecordAsync(user, "ml.model.trained", "ml-model", modelId, new JsonObject
            {
                ["status"] = res.Body?["status"]?.ToString(),
                ["version"] = res.Body?["model"]?["version"]?.DeepClone(),
            }, ct);
        }
        return ToHttpResult(res);
    }

    private static async Task<IResult> ScoreModel(
        string modelId, [FromQuery] int? version, [FromBody] JsonNode body, MlClient ml, CancellationToken ct)
    {
        string path = version is > 0
            ? $"v1/models/{Uri.EscapeDataString(modelId)}/score?version={version.Value}"
            : $"v1/models/{Uri.EscapeDataString(modelId)}/score";
        return ToHttpResult(await ml.PostAsync(path, body, ct));
    }

    private static async Task<IResult> DriftModel(
        string modelId, [FromQuery] int? version, [FromBody] JsonNode body, MlClient ml, CancellationToken ct)
    {
        string path = version is > 0
            ? $"v1/models/{Uri.EscapeDataString(modelId)}/drift?version={version.Value}"
            : $"v1/models/{Uri.EscapeDataString(modelId)}/drift";
        return ToHttpResult(await ml.PostAsync(path, body, ct));
    }

    private static async Task<IResult> DeleteModel(
        string modelId, ClaimsPrincipal principal, MlClient ml, PortalActionLog log, CancellationToken ct)
    {
        MlCallResult res = await ml.DeleteAsync($"v1/models/{Uri.EscapeDataString(modelId)}", ct);
        if (res.IsSuccess)
        {
            PortalUser user = PortalUserClaims.Of(principal);
            await log.RecordAsync(user, "ml.model.deleted", "ml-model", modelId, null, ct);
        }
        return ToHttpResult(res);
    }

    private static IResult ToHttpResult(MlCallResult res)
    {
        if (res.StatusCode == StatusCodes.Status204NoContent)
        {
            return TypedResults.NoContent();
        }
        if (res.IsSuccess)
        {
            return TypedResults.Json(res.Body, statusCode: res.StatusCode);
        }
        return TypedResults.Problem(detail: res.Error, statusCode: res.StatusCode);
    }
}
