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
    public ModuleLicense? Fbma { get; init; }
    public ModuleLicense? Fbmq { get; init; }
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

internal sealed record AgentWorkflowList
{
    public required IReadOnlyList<string> Workflows { get; init; }

    /// <summary>The latest config revision of each workflow; 0: it has none.</summary>
    public required IReadOnlyDictionary<string, long> Revisions { get; init; }

    /// <summary>Stands for all of the above. The agent sends it with its polls and is told when it no longer holds.</summary>
    public required string State { get; init; }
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

/// <summary>POST /workflows/{id}/source/lease: the run that is about to read the source.</summary>
internal sealed record SourceLeaseRequest
{
    public string? RunId { get; init; }
}

/// <summary>The read lease and the cursor the read starts after.</summary>
internal sealed record SourceLeaseDocument
{
    public required string RunId { get; init; }
    public required int LeaseSeconds { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>The stored cursor; null when the workflow has none yet.</summary>
    public SourceCursorDocument? Cursor { get; init; }
}

internal sealed record SourceCursorDocument
{
    public required string Fingerprint { get; init; }
    public required string Cursor { get; init; }
    public string? RunId { get; init; }
    public DateTimeOffset? SavedAt { get; init; }
}

/// <summary>PUT /workflows/{id}/source/cursor: a run that read the whole source stores where it ended.</summary>
internal sealed record SourceCursorSave
{
    public string? RunId { get; init; }
    public string? Fingerprint { get; init; }
    public string? Cursor { get; init; }

    /// <summary>The rows the run sent; the cursor is stored once fbmcp-c stored that many.</summary>
    public long? Rows { get; init; }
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
