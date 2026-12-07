// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

// The bodies of the agent contract (docs/api/agent-contract.yaml, a copy of fbmcp-w's openapi.yaml).
// fbmcp-c's own copy: nothing is shared with fbmcp-w. The contract tests compare the two.
using System.Text.Json.Nodes;

namespace Fbmcp.Api.Agents;

internal sealed record WorkflowConfigDocument
{
    public required string WorkflowId { get; init; }
    public required long Revision { get; init; }
    public required JsonObject Config { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public string? UpdatedBy { get; init; }
}

internal sealed record PutWorkflowConfigRequest
{
    public JsonObject? Config { get; init; }
    public string? Hash { get; init; }
    public string? AgentId { get; init; }
    public string? Actor { get; init; }
}

internal sealed record NativeVersions
{
    public string? Fbme { get; init; }
    public string? Fbmp { get; init; }
    public string? Fbmdr { get; init; }
    public string? FbmdrFeatures { get; init; }

    /// <summary>What the agent keeps: its backup folder. Sent again every few minutes.</summary>
    public AgentStorage? Storage { get; init; }
}

/// <summary>The agent's archive store (its backup folder), returned unchanged by <c>GET /agents</c>.</summary>
internal sealed record AgentStorage
{
    /// <summary>Days a backup is kept; null when it is kept for ever.</summary>
    public int? RetentionDays { get; init; }

    public long? StorageBytes { get; init; }

    public int? Archives { get; init; }
}

/// <summary>One module's license status as the agent checked it (fbmcp-w, fbme, fbmp or fbmdr).</summary>
internal sealed record ModuleLicense
{
    public string? Product { get; init; }
    public string? State { get; init; }
    public bool Usable { get; init; }
    public bool InGrace { get; init; }
    public bool ExpiringSoon { get; init; }

    /// <summary>UTC seconds; null for a perpetual license.</summary>
    public long? ExpiresAt { get; init; }

    public string? Customer { get; init; }
    public string? LicenseId { get; init; }
}

internal sealed record AgentLicenses
{
    public ModuleLicense? FbmcpW { get; init; }
    public ModuleLicense? Fbme { get; init; }
    public ModuleLicense? Fbmp { get; init; }
    public ModuleLicense? Fbmdr { get; init; }
}

internal sealed record AgentRegistration
{
    public string? AgentId { get; init; }
    public string? SessionId { get; init; }
    public string? Host { get; init; }
    public string? FbmcpVersion { get; init; }
    public NativeVersions? Native { get; init; }
    public IReadOnlyList<string>? Workflows { get; init; }
    public int? MaxConcurrentRuns { get; init; }
    public AgentLicenses? Licenses { get; init; }
}

internal sealed record WorkItemDocument
{
    public required string WorkId { get; init; }
    public required string WorkflowId { get; init; }
    public long? Revision { get; init; }
    public required IReadOnlyList<string> Archives { get; init; }
    public IReadOnlyList<string> Sets { get; init; } = [];
    public string? RequestedBy { get; init; }
    public string? RequestId { get; init; }
}

internal sealed record ClaimRequest
{
    public string? AgentId { get; init; }
}

internal sealed record RenewRequest
{
    public string? AgentId { get; init; }
    public string? LeaseId { get; init; }
    public string? RunId { get; init; }
}

internal sealed record LeaseDocument
{
    public required string LeaseId { get; init; }
    public required int LeaseSeconds { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public bool CancelRequested { get; init; }
}

internal sealed record RunEventDocument
{
    public long Seq { get; init; }
    public string? Type { get; init; }
    public DateTimeOffset Time { get; init; }
    public JsonObject? Data { get; init; }
}

internal sealed record RunEventBatch
{
    public string? AgentId { get; init; }
    public string? WorkId { get; init; }
    public IReadOnlyList<RunEventDocument>? Events { get; init; }
}

internal sealed record AuditBatch
{
    public string? AgentId { get; init; }
    public IReadOnlyList<JsonObject>? Entries { get; init; }
}

internal sealed record AuditBatchResult
{
    public required long AcceptedThroughSeq { get; init; }
}
