// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Api.Core;

/// <summary>Settings from appsettings.json (docs/architecture.md, Settings). Each class binds one section.</summary>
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
    public int MaxSchemaVersion { get; set; } = 4;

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

    /// <summary>
    /// A snapshot workflow's run that neither committed nor aborted after this long has its data deleted, once the
    /// workflow has a committed snapshot (docs/features/datasets.md). 0 never cleans.
    /// </summary>
    public int SnapshotStaleHours { get; set; } = 24;

    /// <summary>Portal usage events (docs/features/usage.md).</summary>
    public int UsageDays { get; set; } = 365;

    /// <summary>How often the maintenance job (partitions, retention) runs.</summary>
    public int IntervalHours { get; set; } = 24;
}

public sealed class IngestOptions
{
    public const string Section = "Ingest";

    /// <summary>
    /// Concurrent COPY sessions. Four sessions used only 2.3-2.5 cores in the probe (docs/performance/ingest-path.md), so more
    /// mostly add contention; requests beyond this wait.
    /// </summary>
    public int Writers { get; set; } = 4;
}
