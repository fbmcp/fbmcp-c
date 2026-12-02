// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Api.Core;

/// <summary>Settings from appsettings.json (docs/plan.md, section 5). Each class binds one section.</summary>
public sealed class AgentsOptions
{
    public const string Section = "Agents";

    /// <summary>Another session of an agent id counts as active this long after its last call (5.2).</summary>
    public int ActivityWindowSeconds { get; set; } = 90;
}

public sealed class WorkOptions
{
    public const string Section = "Work";

    public int LeaseSeconds { get; set; } = 60;

    /// <summary>How long an offered item is kept for the agent it was offered to.</summary>
    public int OfferSeconds { get; set; } = 60;

    public int MaxAttempts { get; set; } = 3;

    /// <summary>How often the lease expiry job runs.</summary>
    public int ExpiryCheckSeconds { get; set; } = 10;

    /// <summary>How often a long-poll looks for new work.</summary>
    public int PollCheckMilliseconds { get; set; } = 1000;
}

public sealed class ConfigsOptions
{
    public const string Section = "Configs";

    /// <summary>The highest workflow schemaVersion fbmcp-c knows; higher ones get a warning.</summary>
    public int MaxSchemaVersion { get; set; } = 1;

    public int MaxConfigBytes { get; set; } = 1024 * 1024;
}

public sealed class RetentionOptions
{
    public const string Section = "Retention";

    /// <summary>0 keeps forever.</summary>
    public int RunEventsDays { get; set; } = 90;

    public int RunResultsDays { get; set; }
    public int AuditDays { get; set; }
    public int ReportRowsDays { get; set; }
    public int SummariesDays { get; set; }

    /// <summary>How often the maintenance job (partitions, retention) runs.</summary>
    public int IntervalHours { get; set; } = 24;
}

public sealed class EmbeddingsOptions
{
    public const string Section = "Embeddings";

    public bool Enabled { get; set; } = true;

    /// <summary>A folder with model.onnx and vocab.txt. Empty: no embeddings are made.</summary>
    public string ModelPath { get; set; } = "";

    public string ModelId { get; set; } = "all-minilm-l6-v2";
    public int BatchSize { get; set; } = 64;

    /// <summary>0: half the CPU cores.</summary>
    public int Threads { get; set; }

    public int MaxTokens { get; set; } = 256;
    public int IdleSeconds { get; set; } = 5;
}

public sealed class IngestOptions
{
    public const string Section = "Ingest";

    /// <summary>When true (default), verify row_hash synchronously on HTTP ingest; when false, store NULL and verify asynchronously.</summary>
    public bool VerifyHashOnIngest { get; set; } = true;

    /// <summary>When true (default), HashVerificationJob verifies rows with hash_ok IS NULL in the background.</summary>
    public bool VerifyHashAsync { get; set; } = true;

    public int HashVerifyBatchSize { get; set; } = 2000;
    public int HashVerifyIdleSeconds { get; set; } = 2;
}
