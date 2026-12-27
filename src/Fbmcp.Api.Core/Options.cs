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

public sealed class SourcesOptions
{
    public const string Section = "Sources";

    /// <summary>How long a read lease lasts unless the agent renews it (docs/features/sources.md).</summary>
    public int LeaseSeconds { get; set; } = 300;
}

public sealed class ConfigsOptions
{
    public const string Section = "Configs";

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

/// <summary>Settings for universal streaming file/archive upload and execution from the portal.</summary>
public sealed class PortalIngestOptions
{
    public const string Section = "PortalIngest";

    /// <summary>True when portal users may upload raw files/archives directly for bundled fbmcp-w ingestion.</summary>
    public bool Enabled { get; set; }

    /// <summary>Override executable path; falls back to Sandbox:FbmcpWPath when empty.</summary>
    public string? FbmcpWPath { get; set; }

    /// <summary>Override fbmcp.json path; falls back to Sandbox:InstanceConfig when empty.</summary>
    public string? InstanceConfig { get; set; }

    /// <summary>Parent folder for isolated portal-ingest work directories. Empty uses system temp.</summary>
    public string? TempDir { get; set; }

    /// <summary>Loopback/base URL fbmcp-w uses to POST /ingest/rows back to this fbmcp-c instance.</summary>
    public string? SelfBaseUrl { get; set; }

    /// <summary>Maximum total bytes accepted per multipart upload (default 512 MB).</summary>
    public long MaxUploadBytes { get; set; } = 536_870_912;

    /// <summary>Maximum files per upload request.</summary>
    public int MaxFiles { get; set; } = 32;

    /// <summary>Maximum child fbmcp-w execution duration in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 600;

    /// <summary>Maximum concurrent background portal ingestion runs.</summary>
    public int MaxConcurrent { get; set; } = 2;
}

/// <summary>The dedupe job (docs/features/datasets.md).</summary>
public sealed class DedupeOptions
{
    public const string Section = "Dedupe";

    /// <summary>How often the job looks for runs of dedupe workflows that ended.</summary>
    public int IntervalSeconds { get; set; } = 5;

    /// <summary>
    /// Rows of waiting runs handled at once: they are in memory, with the stored rows of their days. A run is never split,
    /// so a larger one is handled alone.
    /// </summary>
    public long MaxRows { get; set; } = 200_000;
}

/// <summary>The job that finds the adverts of one home at several agencies (docs/features/homes.md).</summary>
public sealed class HomesOptions
{
    public const string Section = "Homes";

    /// <summary>How often the job looks for new reads of listing workflows.</summary>
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>How long it waits after fbmcp-ml did not answer before it asks again.</summary>
    public int RetryMinutes { get; set; } = 15;
}

/// <summary>The job that makes the automatic reports (docs/features/automatic-reports.md).</summary>
public sealed class AutoReportOptions
{
    public const string Section = "AutoReports";

    /// <summary>False: nothing is made by itself. A report can still be made by hand in the portal.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often the job looks for a report that is due.</summary>
    public int IntervalSeconds { get; set; } = 300;

    /// <summary>How long after a period's end the job waits for its last data, unless newer data came already.</summary>
    public int GraceHours { get; set; } = 12;

    /// <summary>How long a due report waits for running imports before it is made with what is there.</summary>
    public int MaxWaitHours { get; set; } = 6;

    /// <summary>How many reports of each schedule are kept; older ones are deleted. 0 keeps all.</summary>
    public int Keep { get; set; } = 52;
}

/// <summary>fbmcp-assist, for the AI summary of the automatic reports. Empty: those reports have no AI summary.</summary>
public sealed class AssistOptions
{
    public const string Section = "Assist";

    /// <summary>The address inside the network, for example http://fbmcp-assist:5100.</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>The secret both services share (fbmcp-assist: Internal:Secret). Not fbmcp-a's service secret.</summary>
    public string Secret { get; set; } = "";

    public int TimeoutSeconds { get; set; } = 180;
}

/// <summary>fbmcp-ml, the optional domain-agnostic classical ML engine. Empty BaseUrl leaves ML endpoints disabled.</summary>
public sealed class MlOptions
{
    public const string Section = "Ml";

    /// <summary>The internal address inside the network, for example http://fbmcp-ml:5250.</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>Optional shared Bearer token (fbmcp-ml: FBMCP_ML_API_TOKEN).</summary>
    public string Secret { get; set; } = "";

    public int TimeoutSeconds { get; set; } = 60;
}

/// <summary>Server-side alerting evaluator and auto-incident integration.</summary>
public sealed class AlertsOptions
{
    public const string Section = "Alerts";

    /// <summary>False disables background evaluation; manual alert and change APIs remain active.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often the background alert evaluator runs.</summary>
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>Default pending duration (seconds) before a breached condition becomes firing.</summary>
    public int DefaultForDurationSeconds { get; set; } = 120;

    /// <summary>Default recovery duration (seconds) before a cleared condition resolves.</summary>
    public int DefaultRecoverySeconds { get; set; } = 120;

    /// <summary>Optional internal base URL of fbmcp-crud monitoring API for auto-incidents.</summary>
    public string IncidentsBaseUrl { get; set; } = "";

    /// <summary>Optional shared Bearer or service token for fbmcp-crud auto-incident calls.</summary>
    public string IncidentsSecret { get; set; } = "";

    /// <summary>Optional public portal URL used in notification deep-links.</summary>
    public string PortalBaseUrl { get; set; } = "";

    /// <summary>
    /// Optional custom link template for OEM or external UIs (placeholders: {workspace}, {alertId}, {workflowId}, {entity}).
    /// Wins over PortalBaseUrl when set; when both are empty, notifications omit portal links (pure headless mode).
    /// </summary>
    public string AlertLinkTemplate { get; set; } = "";

    /// <summary>Optional directory where ASP.NET DataProtection keys for encrypted channel secrets are persisted.</summary>
    public string KeysDir { get; set; } = "";
}

/// <summary>Who may see what in an installation (docs/features/separate-users.md).</summary>
public sealed class AccessOptions
{
    public const string Section = "Access";

    /// <summary>
    /// True where the signed-in users are strangers to each other: dashboards and reports belong to their owner only, and
    /// calls about other users or the installation itself are for operators and admins.
    /// </summary>
    public bool SeparateUsers { get; set; }
}

/// <summary>The monitoring parts of fbmcp-c: whether they exist here, and running them headlessly (without daph).</summary>
public sealed class MonitoringOptions
{
    public const string Section = "Monitoring";

    /// <summary>
    /// False: alerts, silences, notifications, change events, monitoring status, traces and the service map have no
    /// addresses, and alerts are not evaluated.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// When true (and Portal:Path is not set), operator API calls and automatic reports require fbmcp-c's license
    /// without requiring a daph portal license.
    /// </summary>
    public bool Headless { get; set; }
}
