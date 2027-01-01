// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Fbmcp.Api.Data;

/// <summary>
/// The fbmcp-c database. Names are snake_case. Parts EF Core cannot
/// express (the partitioned report_rows table, the append-only triggers) are raw SQL in the migrations.
/// </summary>
public sealed class FbmcpDbContext(DbContextOptions<FbmcpDbContext> options) : DbContext(options)
{
    public DbSet<Workflow> Workflows => Set<Workflow>();
    public DbSet<WorkflowRevision> WorkflowRevisions => Set<WorkflowRevision>();
    public DbSet<Agent> Agents => Set<Agent>();
    public DbSet<AgentCredential> AgentCredentials => Set<AgentCredential>();
    public DbSet<WorkItem> WorkItems => Set<WorkItem>();
    public DbSet<Run> Runs => Set<Run>();
    public DbSet<RunEvent> RunEvents => Set<RunEvent>();
    public DbSet<RunSummary> RunSummaries => Set<RunSummary>();
    public DbSet<RunCategory> RunCategories => Set<RunCategory>();
    public DbSet<RunMeasure> RunMeasures => Set<RunMeasure>();
    public DbSet<RunSubjectDim> RunSubjectDims => Set<RunSubjectDim>();
    public DbSet<RunRuleSummary> RunRuleSummaries => Set<RunRuleSummary>();
    public DbSet<IngestRequest> IngestRequests => Set<IngestRequest>();
    public DbSet<AuditEntryCopy> AuditEntries => Set<AuditEntryCopy>();
    public DbSet<AuditChain> AuditChains => Set<AuditChain>();
    public DbSet<PortalAction> PortalActions => Set<PortalAction>();
    public DbSet<PortalActionChain> PortalActionChain => Set<PortalActionChain>();
    public DbSet<UsageEvent> UsageEvents => Set<UsageEvent>();
    public DbSet<StoredLicense> Licenses => Set<StoredLicense>();
    public DbSet<LicenseClock> LicenseClock => Set<LicenseClock>();
    public DbSet<Dashboard> Dashboards => Set<Dashboard>();
    public DbSet<DashboardShare> DashboardShares => Set<DashboardShare>();
    public DbSet<WorkflowGroupList> WorkflowGroups => Set<WorkflowGroupList>();
    public DbSet<SavedFilterList> SavedFilters => Set<SavedFilterList>();
    public DbSet<DetectionSettingsRow> DetectionSettings => Set<DetectionSettingsRow>();
    public DbSet<SourceCursor> SourceCursors => Set<SourceCursor>();
    public DbSet<AssistantPrompt> AssistantPrompts => Set<AssistantPrompt>();
    public DbSet<AssistantFeedback> AssistantFeedback => Set<AssistantFeedback>();
    public DbSet<AssistantUsage> AssistantUsage => Set<AssistantUsage>();
    public DbSet<AssistantReservation> AssistantReservations => Set<AssistantReservation>();
    public DbSet<AssistantBudgetRow> AssistantBudget => Set<AssistantBudgetRow>();
    public DbSet<ReportDocument> ReportDocuments => Set<ReportDocument>();
    public DbSet<ReportSchedule> ReportSchedules => Set<ReportSchedule>();
    public DbSet<HomeListing> HomeListings => Set<HomeListing>();
    public DbSet<HomePair> HomePairs => Set<HomePair>();
    public DbSet<HomeMarket> HomeMarkets => Set<HomeMarket>();
    public DbSet<AlertInstance> AlertInstances => Set<AlertInstance>();
    public DbSet<AlertTransition> AlertTransitions => Set<AlertTransition>();
    public DbSet<AlertSilence> AlertSilences => Set<AlertSilence>();
    public DbSet<NotificationChannel> NotificationChannels => Set<NotificationChannel>();
    public DbSet<NotificationRoute> NotificationRoutes => Set<NotificationRoute>();
    public DbSet<NotificationDelivery> NotificationDeliveries => Set<NotificationDelivery>();
    public DbSet<ChangeEvent> ChangeEvents => Set<ChangeEvent>();
    public DbSet<WorkflowRetentionPolicy> WorkflowRetentionPolicies => Set<WorkflowRetentionPolicy>();
    public DbSet<TraceSpan> TraceSpans => Set<TraceSpan>();
    public DbSet<TopologyEdge> TopologyEdges => Set<TopologyEdge>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasPostgresExtension("pg_trgm");

        modelBuilder.Entity<Workflow>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(64);
            e.Property(x => x.Thresholds).HasColumnType("jsonb");
        });

        modelBuilder.Entity<WorkflowRevision>(e =>
        {
            e.HasKey(x => new { x.WorkflowId, x.Revision });
            e.Property(x => x.WorkflowId).HasMaxLength(64);
            e.Property(x => x.Config).HasColumnType("jsonb");
            e.Property(x => x.Hash).HasMaxLength(128);
            e.Property(x => x.Warnings).HasColumnType("jsonb");
            e.Property(x => x.Source).HasMaxLength(16);
            e.Property(x => x.AgentId).HasMaxLength(128);
            e.Property(x => x.UpdatedBy).HasMaxLength(256);
            e.Property(x => x.UserId).HasMaxLength(64);
            e.HasOne<Workflow>().WithMany().HasForeignKey(x => x.WorkflowId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Agent>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(128);
            e.Property(x => x.DisplayName).HasMaxLength(256);
            e.Property(x => x.SessionId).HasMaxLength(128);
            e.Property(x => x.Host).HasMaxLength(256);
            e.Property(x => x.FbmcpVersion).HasMaxLength(64);
            e.Property(x => x.NativeVersions).HasColumnType("jsonb");
            e.Property(x => x.CreatedBy).HasMaxLength(256);
            e.Property(x => x.Licenses).HasColumnType("jsonb");
        });

        modelBuilder.Entity<AgentCredential>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.AgentId).HasMaxLength(128);
            e.Property(x => x.Name).HasMaxLength(128);
            e.Property(x => x.TokenPrefix).HasMaxLength(8);
            e.Property(x => x.CreatedBy).HasMaxLength(256);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkItem>(e =>
        {
            e.HasKey(x => x.WorkId);
            e.Property(x => x.WorkId).HasMaxLength(128);
            e.Property(x => x.WorkflowId).HasMaxLength(64);
            e.Property(x => x.TargetAgentId).HasMaxLength(128);
            e.Property(x => x.RequestedBy).HasMaxLength(256);
            e.Property(x => x.RequestedByUserId).HasMaxLength(64);
            e.Property(x => x.RequestId).HasMaxLength(128);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.OfferedTo).HasMaxLength(128);
            e.Property(x => x.ClaimedBy).HasMaxLength(128);
            e.Property(x => x.LeaseId).HasMaxLength(64);
            e.Property(x => x.RunId).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.ResultStatus).HasMaxLength(32);
            e.Property(x => x.Version).HasColumnName("xmin").HasColumnType("xid").IsRowVersion();
            e.HasOne<Workflow>().WithMany().HasForeignKey(x => x.WorkflowId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Agent>().WithMany().HasForeignKey(x => x.TargetAgentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Agent>().WithMany().HasForeignKey(x => x.ClaimedBy).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.Status, x.WorkflowId, x.CreatedAt });
            e.HasIndex(x => x.TargetAgentId).HasFilter("target_agent_id IS NOT NULL");
            e.HasIndex(x => x.LeaseExpiresAt).HasFilter("status = 'claimed'");
            e.HasIndex(x => x.RequestId).IsUnique().HasFilter("request_id IS NOT NULL");
            e.HasIndex(x => x.UpdatedAt);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_work_items_status", "status IN ('pending', 'claimed', 'finished', 'cancelled', 'abandoned')");
                t.HasCheckConstraint("ck_work_items_attempts", "attempts <= max_attempts");
            });
        });

        modelBuilder.Entity<Run>(e =>
        {
            e.HasKey(x => x.RunId);
            e.Property(x => x.RunId).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.Origin).HasMaxLength(8);
            e.Property(x => x.WorkId).HasMaxLength(128);
            e.Property(x => x.CycleId).HasMaxLength(64);
            e.Property(x => x.AgentId).HasMaxLength(128);
            e.Property(x => x.WorkflowId).HasMaxLength(64);
            e.Property(x => x.ConfigHash).HasMaxLength(128);
            e.Property(x => x.Status).HasMaxLength(32);
            e.Property(x => x.Result).HasColumnType("jsonb");
            e.Property(x => x.Dedupe).HasMaxLength(16);
            e.HasIndex(x => new { x.WorkflowId, x.Dedupe }).HasFilter("dedupe IS NOT NULL");
            e.HasOne<WorkItem>().WithMany().HasForeignKey(x => x.WorkId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.WorkId);
            e.HasIndex(x => new { x.AgentId, x.CreatedAt }).IsDescending(false, true);
            e.HasIndex(x => new { x.WorkflowId, x.CreatedAt }).IsDescending(false, true);
            e.HasIndex(x => new { x.Origin, x.CreatedAt }).IsDescending(false, true);
            e.HasIndex(x => x.CycleId).HasFilter("cycle_id IS NOT NULL");
        });

        modelBuilder.Entity<RunEvent>(e =>
        {
            e.HasKey(x => new { x.RunId, x.Seq });
            e.Property(x => x.RunId).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.Type).HasMaxLength(64);
            e.Property(x => x.Data).HasColumnType("jsonb");
            e.HasOne<Run>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.ReceivedAt);
        });

        modelBuilder.Entity<RunSummary>(e =>
        {
            e.HasKey(x => new { x.RunId, x.GroupKey });
            e.Property(x => x.RunId).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.GroupKey).HasMaxLength(64);
            e.Property(x => x.GroupValues).HasColumnType("jsonb");
            e.Property(x => x.Terminal).HasMaxLength(256);
            e.Property(x => x.Workflow).HasMaxLength(64);
            e.Property(x => x.ConfigHash).HasMaxLength(128);
            e.Property(x => x.Instance).HasMaxLength(128);
            e.Property(x => x.CycleId).HasMaxLength(64);
            e.Property(x => x.Source).HasMaxLength(16);
            e.HasOne<Run>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.Workflow, x.Terminal, x.FirstTs });
            e.HasIndex(x => x.ConfigHash);
            e.HasIndex(x => x.ReceivedAt);
        });

        modelBuilder.Entity<RunMeasure>(e =>
        {
            e.ToTable("run_measures");
            e.HasKey(x => new { x.RunId, x.Day, x.Dimension, x.Value, x.Measure });
            e.Property(x => x.RunId).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.Day).HasMaxLength(10);
            e.Property(x => x.Dimension).HasMaxLength(128);
            e.Property(x => x.Value).HasMaxLength(512);
            e.Property(x => x.Measure).HasMaxLength(128);
            e.Property(x => x.Workflow).HasMaxLength(64);
            e.Property(x => x.Sketch).HasColumnType("jsonb");
            e.HasOne<Run>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.Workflow, x.Dimension, x.Measure, x.Value });
        });

        modelBuilder.Entity<RunSubjectDim>(e =>
        {
            e.ToTable("run_subject_dims");
            e.HasKey(x => new { x.RunId, x.Subject, x.Dimension, x.Value });
            e.Property(x => x.RunId).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.Workflow).HasMaxLength(64);
            e.Property(x => x.Subject).HasMaxLength(512);
            e.Property(x => x.Dimension).HasMaxLength(128);
            e.Property(x => x.Value).HasMaxLength(512);
            e.HasOne<Run>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.Workflow, x.Dimension, x.Subject });
            e.HasIndex(x => x.ReceivedAt);
        });

        modelBuilder.Entity<RunCategory>(e =>
        {
            e.HasKey(x => new { x.RunId, x.Name, x.Value, x.Day });
            e.Property(x => x.RunId).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.Name).HasMaxLength(128);
            e.Property(x => x.Value).HasMaxLength(512);
            e.Property(x => x.Day).HasMaxLength(10);
            e.Property(x => x.Workflow).HasMaxLength(64);
            e.Property(x => x.ConfigHash).HasMaxLength(128);
            e.Property(x => x.Instance).HasMaxLength(128);
            e.Property(x => x.CycleId).HasMaxLength(64);
            e.Property(x => x.Source).HasMaxLength(16);
            e.HasOne<Run>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.Workflow, x.Name, x.Matched }).IsDescending(false, false, true);
            e.HasIndex(x => new { x.Workflow, x.Day });
            e.HasIndex(x => x.ReceivedAt);
        });

        modelBuilder.Entity<RunRuleSummary>(e =>
        {
            e.HasKey(x => new { x.RunId, x.Rule, x.Outcome, x.Terminal, x.Day });
            e.Property(x => x.RunId).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.Rule).HasMaxLength(64);
            e.Property(x => x.Outcome).HasMaxLength(16);
            e.Property(x => x.Terminal).HasMaxLength(256);
            e.Property(x => x.Day).HasMaxLength(10);
            e.Property(x => x.Workflow).HasMaxLength(64);
            e.Property(x => x.ConfigHash).HasMaxLength(128);
            e.Property(x => x.Instance).HasMaxLength(128);
            e.Property(x => x.CycleId).HasMaxLength(64);
            e.Property(x => x.Sketch).HasColumnType("jsonb");
            e.Property(x => x.Source).HasMaxLength(16);
            e.HasOne<Run>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.Workflow, x.Rule, x.Day });
            e.HasIndex(x => x.ReceivedAt);
        });

        modelBuilder.Entity<IngestRequest>(e =>
        {
            e.HasKey(x => new { x.RunId, x.Kind, x.Request }); e.Property(x => x.RunId).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.Kind).HasMaxLength(16);
            e.HasOne<Run>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AuditEntryCopy>(e =>
        {
            e.ToTable("audit_entries");
            e.HasKey(x => new { x.AgentId, x.Seq });
            e.Property(x => x.AgentId).HasMaxLength(128);
            e.Property(x => x.Hash).HasMaxLength(64).IsFixedLength();
            e.Property(x => x.PrevHash).HasMaxLength(64).IsFixedLength();
            e.Property(x => x.Type).HasMaxLength(64);
            e.Property(x => x.RunId).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.Actor).HasMaxLength(256);
            e.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.AgentId, x.RunId });
            e.HasIndex(x => new { x.AgentId, x.Type, x.Time });
            e.HasIndex(x => x.ReceivedAt);
        });

        modelBuilder.Entity<AuditChain>(e =>
        {
            e.HasKey(x => x.AgentId);
            e.Property(x => x.AgentId).HasMaxLength(128);
            e.Property(x => x.LastHash).HasMaxLength(64).IsFixedLength();
            e.HasOne<Agent>().WithOne().HasForeignKey<AuditChain>(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PortalAction>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).UseIdentityAlwaysColumn();
            e.Property(x => x.UserId).HasMaxLength(64);
            e.Property(x => x.UserName).HasMaxLength(256);
            e.Property(x => x.Action).HasMaxLength(64);
            e.Property(x => x.TargetType).HasMaxLength(32);
            e.Property(x => x.TargetId).HasMaxLength(128);
            e.Property(x => x.Data).HasColumnType("jsonb");
            e.HasIndex(x => new { x.TargetType, x.TargetId });
            e.HasIndex(x => x.Time);
            e.Property(x => x.Previous).HasMaxLength(64);
            e.Property(x => x.WhoSalt).HasMaxLength(32);
            e.Property(x => x.WhoHash).HasMaxLength(64);
            e.Property(x => x.DataSalt).HasMaxLength(32);
            e.Property(x => x.DataHash).HasMaxLength(64);
            e.Property(x => x.Seal).HasMaxLength(64);
            e.HasIndex(x => x.Seq).IsUnique();
        });

        modelBuilder.Entity<PortalActionChain>(e =>
        {
            e.ToTable("portal_action_chain", t => t.HasCheckConstraint("ck_portal_action_chain_one", "id = 1"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Seal).HasMaxLength(64);
            e.Property(x => x.DeletedSeal).HasMaxLength(64);
            e.HasData(new PortalActionChain());
        });

        modelBuilder.Entity<UsageEvent>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).UseIdentityAlwaysColumn();
            e.Property(x => x.UserId).HasMaxLength(64);
            e.Property(x => x.UserName).HasMaxLength(256);
            e.Property(x => x.SessionId).HasMaxLength(64);
            e.Property(x => x.Kind).HasMaxLength(8);
            e.Property(x => x.Page).HasMaxLength(32);
            e.Property(x => x.Section).HasMaxLength(32);
            e.Property(x => x.Name).HasMaxLength(64);
            e.Property(x => x.Target).HasMaxLength(128);
            e.HasIndex(x => x.Time);
            e.HasIndex(x => new { x.UserId, x.Time });
        });

        modelBuilder.Entity<StoredLicense>(e =>
        {
            e.ToTable("licenses", t => t.HasCheckConstraint("ck_licenses_product", "product IN ('fbmcp-c', 'daph')"));
            e.HasKey(x => x.Product);
            e.Property(x => x.Product).HasMaxLength(16);
            e.Property(x => x.Token).HasMaxLength(4096);
            e.Property(x => x.Jti).HasMaxLength(128);
            e.Property(x => x.Customer).HasMaxLength(256);
            e.Property(x => x.UpdatedBy).HasMaxLength(256);
        });

        modelBuilder.Entity<LicenseClock>(e =>
        {
            e.ToTable("license_state");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(32);
        });

        modelBuilder.Entity<Dashboard>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.OwnerId).HasMaxLength(64);
            e.Property(x => x.OwnerName).HasMaxLength(256).HasDefaultValue("");
            e.Property(x => x.Visibility).HasMaxLength(16).HasDefaultValue("private");
            e.Property(x => x.Folder).HasMaxLength(40);
            e.Property(x => x.Title).HasMaxLength(80);
            e.Property(x => x.Tiles).HasColumnType("jsonb");
            e.Property(x => x.Filters).HasColumnType("jsonb");
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => x.OwnerId);
        });

        modelBuilder.Entity<DashboardShare>(e =>
        {
            e.ToTable("dashboard_shares");
            e.HasKey(x => new { x.DashboardId, x.UserId });
            e.Property(x => x.UserId).HasMaxLength(64);
            e.Property(x => x.UserName).HasMaxLength(256);
            e.Property(x => x.Access).HasMaxLength(8);
            // The dashboard's owner, for the row rules. The database fills it in.
            e.Property<string>("OwnerId").HasMaxLength(64).IsRequired().ValueGeneratedOnAddOrUpdate();
            e.HasIndex(x => x.UserId);
            e.HasOne<Dashboard>().WithMany().HasForeignKey(x => x.DashboardId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkflowGroupList>(e =>
        {
            e.ToTable("workflow_groups");
            e.HasKey(x => x.OwnerId);
            e.Property(x => x.OwnerId).HasMaxLength(64);
            e.Property(x => x.Groups).HasColumnType("jsonb");
            e.Property(x => x.Version).IsConcurrencyToken();
        });

        modelBuilder.Entity<SavedFilterList>(e =>
        {
            e.ToTable("saved_filters");
            e.HasKey(x => x.OwnerId);
            e.Property(x => x.OwnerId).HasMaxLength(64);
            e.Property(x => x.Filters).HasColumnType("jsonb");
            e.Property(x => x.Version).IsConcurrencyToken();
        });

        modelBuilder.Entity<SourceCursor>(e =>
        {
            e.ToTable("source_cursors");
            e.HasKey(x => x.WorkflowId);
            e.Property(x => x.WorkflowId).HasMaxLength(64);
            e.Property(x => x.Fingerprint).HasMaxLength(64);
            e.Property(x => x.CursorRunId).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.CursorAgentId).HasMaxLength(128);
            e.Property(x => x.LeaseAgentId).HasMaxLength(128);
            e.Property(x => x.LeaseRunId).HasMaxLength(26).IsFixedLength();
        });

        modelBuilder.Entity<DetectionSettingsRow>(e =>
        {
            e.ToTable("detection_settings");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Values).HasColumnType("jsonb");
            e.Property(x => x.UpdatedBy).HasMaxLength(256);
            e.Property(x => x.Version).IsConcurrencyToken();
        });

        modelBuilder.Entity<AssistantUsage>(e =>
        {
            e.ToTable("assistant_usage");
            e.HasKey(x => new { x.Day, x.UserId, x.Model });
            e.Property(x => x.UserId).HasMaxLength(128);
            e.Property(x => x.Model).HasMaxLength(256);
            e.Property(x => x.UserName).HasMaxLength(256);
        });

        modelBuilder.Entity<AssistantReservation>(e =>
        {
            e.ToTable("assistant_reservations");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.UserId).HasMaxLength(128);
            e.Property(x => x.UserName).HasMaxLength(256);
            e.Property(x => x.Model).HasMaxLength(256);
            e.HasIndex(x => new { x.Day, x.UserId });
        });

        modelBuilder.Entity<AssistantBudgetRow>(e =>
        {
            e.ToTable("assistant_budget");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.UpdatedBy).HasMaxLength(256);
        });

        modelBuilder.Entity<AssistantPrompt>(e =>
        {
            e.ToTable("assistant_prompts");
            e.HasKey(x => x.Preset);
            e.Property(x => x.Preset).HasMaxLength(16);
            e.Property(x => x.Instructions).HasMaxLength(2000);
            e.Property(x => x.Starters).HasColumnType("jsonb");
            e.Property(x => x.UpdatedBy).HasMaxLength(256);
            e.Property(x => x.Version).IsConcurrencyToken();
        });

        modelBuilder.Entity<AssistantFeedback>(e =>
        {
            e.ToTable("assistant_feedback");
            e.HasKey(x => x.Id);
            e.Property(x => x.UserId).HasMaxLength(64);
            e.Property(x => x.UserName).HasMaxLength(256);
            e.Property(x => x.Rating).HasMaxLength(8);
            e.Property(x => x.Preset).HasMaxLength(16);
            e.Property(x => x.Model).HasMaxLength(128);
            e.Property(x => x.Question).HasMaxLength(2000);
            e.Property(x => x.Answer).HasMaxLength(4000);
            e.Property(x => x.Comment).HasMaxLength(1000);
            e.HasIndex(x => x.CreatedAt);
        });

        modelBuilder.Entity<ReportDocument>(e =>
        {
            // The row rules show automatic reports to every user, so nobody else can make one.
            e.ToTable("report_documents", t => t.HasCheckConstraint("ck_report_documents_automatic", "cadence IS NULL OR owner_id = 'system'"));
            e.HasKey(x => x.Id);
            e.Property(x => x.OwnerId).HasMaxLength(64);
            e.Property(x => x.OwnerName).HasMaxLength(256);
            e.Property(x => x.Visibility).HasMaxLength(16);
            e.Property(x => x.Title).HasMaxLength(120);
            e.Property(x => x.Preset).HasMaxLength(16);
            e.Property(x => x.Range).HasMaxLength(16);
            e.Property(x => x.Blocks).HasColumnType("jsonb");
            e.Property(x => x.Status).HasMaxLength(8);
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => x.OwnerId);
            e.Property(x => x.Cadence).HasMaxLength(8);
            e.Property(x => x.Workspace).HasMaxLength(256);
            e.Property(x => x.AiState).HasMaxLength(8);
            e.Property(x => x.AiNote).HasMaxLength(300);
            // One automatic report per workspace, cadence and period, however many fbmcp-c instances run.
            e.HasIndex(x => new { x.Preset, x.Workspace, x.Cadence, x.From }).IsUnique().HasFilter("cadence IS NOT NULL");
        });

        modelBuilder.Entity<ReportSchedule>(e =>
        {
            e.ToTable("report_schedules");
            e.HasKey(x => new { x.Preset, x.Workspace, x.Cadence });
            e.Property(x => x.Preset).HasMaxLength(16);
            e.Property(x => x.Workspace).HasMaxLength(256);
            e.Property(x => x.Cadence).HasMaxLength(8);
            e.Property(x => x.UpdatedBy).HasMaxLength(256);
        });

        modelBuilder.Entity<HomeListing>(e =>
        {
            e.ToTable("home_listings");
            e.HasKey(x => x.Number);
            e.Property(x => x.Number).UseIdentityAlwaysColumn();
            e.Property(x => x.Workflow).HasMaxLength(64);
            e.Property(x => x.ListingId).HasMaxLength(256);
            e.Property(x => x.Market).HasMaxLength(8);
            e.Property(x => x.Facts).HasColumnType("jsonb");
            e.HasIndex(x => new { x.Workflow, x.ListingId }).IsUnique();
            e.HasIndex(x => new { x.Market, x.LastDay });
        });

        modelBuilder.Entity<HomePair>(e =>
        {
            e.ToTable("home_pairs");
            e.HasKey(x => new { x.A, x.B });
            e.Property(x => x.Market).HasMaxLength(8);
            e.Property(x => x.Caution).HasMaxLength(32);
            e.Property(x => x.Reasons).HasColumnType("jsonb");
            e.Property(x => x.Answer).HasMaxLength(16);
            e.Property(x => x.AnsweredBy).HasMaxLength(256);
            e.HasIndex(x => x.Market);
        });

        modelBuilder.Entity<HomeMarket>(e =>
        {
            e.ToTable("home_markets");
            e.HasKey(x => x.Market);
            e.Property(x => x.Market).HasMaxLength(8);
            e.Property(x => x.Reads).HasColumnType("jsonb");
            e.Property(x => x.Model).HasColumnType("jsonb");
            e.Property(x => x.Note).HasMaxLength(300);
        });

        modelBuilder.Entity<AlertInstance>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.Fingerprint).HasMaxLength(64);
            e.Property(x => x.Workspace).HasMaxLength(128);
            e.Property(x => x.WorkflowId).HasMaxLength(64);
            e.Property(x => x.Kind).HasMaxLength(32);
            e.Property(x => x.SignalKey).HasMaxLength(128);
            e.Property(x => x.Entity).HasMaxLength(256);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Summary).HasMaxLength(1000);
            e.Property(x => x.Severity).HasMaxLength(16);
            e.Property(x => x.State).HasMaxLength(16);
            e.Property(x => x.AcknowledgedBy).HasMaxLength(256);
            e.Property(x => x.ResolvedBy).HasMaxLength(256);
            e.Property(x => x.SilencedBy).HasMaxLength(26);
            e.Property(x => x.IncidentId).HasMaxLength(64);
            e.Property(x => x.IncidentKey).HasMaxLength(64);
            e.Property(x => x.Snapshot).HasColumnType("jsonb");
            e.HasIndex(x => x.Fingerprint).IsUnique();
            e.HasIndex(x => new { x.Workspace, x.State, x.Severity });
            e.HasIndex(x => x.UpdatedAt);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_alert_instances_state", "state IN ('pending', 'firing', 'acknowledged', 'resolved')");
                t.HasCheckConstraint("ck_alert_instances_severity", "severity IN ('critical', 'warning', 'info')");
            });
        });

        modelBuilder.Entity<AlertTransition>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).UseIdentityAlwaysColumn();
            e.Property(x => x.AlertId).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.FromState).HasMaxLength(16);
            e.Property(x => x.ToState).HasMaxLength(16);
            e.Property(x => x.Actor).HasMaxLength(256);
            e.Property(x => x.Note).HasMaxLength(500);
            e.HasOne<AlertInstance>().WithMany().HasForeignKey(x => x.AlertId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.AlertId, x.At });
        });

        modelBuilder.Entity<AlertSilence>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.Workspace).HasMaxLength(128);
            e.Property(x => x.WorkflowIds).HasColumnType("jsonb");
            e.Property(x => x.Entities).HasColumnType("jsonb");
            e.Property(x => x.RuleNames).HasColumnType("jsonb");
            e.Property(x => x.Severities).HasColumnType("jsonb");
            e.Property(x => x.Comment).HasMaxLength(500);
            e.Property(x => x.CreatedBy).HasMaxLength(256);
            e.HasIndex(x => new { x.EndsAt, x.StartsAt });
        });

        modelBuilder.Entity<NotificationChannel>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.Name).HasMaxLength(128);
            e.Property(x => x.Kind).HasMaxLength(24);
            e.Property(x => x.Config).HasColumnType("jsonb");
            e.Property(x => x.SecretHint).HasMaxLength(16);
            e.Property(x => x.CreatedBy).HasMaxLength(256);
        });

        modelBuilder.Entity<NotificationRoute>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.Name).HasMaxLength(128);
            e.Property(x => x.Workspace).HasMaxLength(128);
            e.Property(x => x.WorkflowIds).HasColumnType("jsonb");
            e.Property(x => x.Severities).HasColumnType("jsonb");
            e.Property(x => x.ChannelIds).HasColumnType("jsonb");
            e.HasIndex(x => x.SortOrder);
        });

        modelBuilder.Entity<NotificationDelivery>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).UseIdentityAlwaysColumn();
            e.Property(x => x.AlertId).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.ChannelId).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.ChannelName).HasMaxLength(128);
            e.Property(x => x.ChannelKind).HasMaxLength(24);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.Error).HasMaxLength(500);
            e.HasOne<AlertInstance>().WithMany().HasForeignKey(x => x.AlertId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.AlertId, x.At });
        });

        modelBuilder.Entity<ChangeEvent>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.Workspace).HasMaxLength(128);
            e.Property(x => x.Kind).HasMaxLength(24);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Version).HasMaxLength(128);
            e.Property(x => x.Actor).HasMaxLength(256);
            e.Property(x => x.Url).HasMaxLength(1000);
            e.Property(x => x.WorkflowIds).HasColumnType("jsonb");
            e.Property(x => x.Entity).HasMaxLength(256);
            e.Property(x => x.Metadata).HasColumnType("jsonb");
            e.HasIndex(x => new { x.Workspace, x.Ts });
        });

        modelBuilder.Entity<WorkflowRetentionPolicy>(e =>
        {
            e.HasKey(x => x.WorkflowId);
            e.Property(x => x.WorkflowId).HasMaxLength(64);
            e.Property(x => x.UpdatedBy).HasMaxLength(256);
        });

        modelBuilder.Entity<TraceSpan>(e =>
        {
            e.HasKey(x => x.SpanId);
            e.Property(x => x.SpanId).HasMaxLength(32);
            e.Property(x => x.TraceId).HasMaxLength(32);
            e.Property(x => x.ParentSpanId).HasMaxLength(32);
            e.Property(x => x.Workspace).HasMaxLength(128);
            e.Property(x => x.Service).HasMaxLength(128);
            e.Property(x => x.Operation).HasMaxLength(256);
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.StatusMessage).HasMaxLength(500);
            e.Property(x => x.Entity).HasMaxLength(256);
            e.Property(x => x.Attributes).HasColumnType("jsonb");
            e.HasIndex(x => new { x.TraceId, x.StartedAt });
            e.HasIndex(x => new { x.Workspace, x.StartedAt });
            e.HasIndex(x => new { x.Workspace, x.Service, x.StartedAt });
        });

        modelBuilder.Entity<TopologyEdge>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.Workspace).HasMaxLength(128);
            e.Property(x => x.SourceNode).HasMaxLength(128);
            e.Property(x => x.SourceKind).HasMaxLength(24);
            e.Property(x => x.TargetNode).HasMaxLength(128);
            e.Property(x => x.TargetKind).HasMaxLength(24);
            e.Property(x => x.Relation).HasMaxLength(24);
            e.Property(x => x.Origin).HasMaxLength(16);
            e.HasIndex(x => new { x.Workspace, x.SourceNode, x.TargetNode, x.Relation }).IsUnique();
        });

        ApplySnakeCase(modelBuilder);
    }

    /// <summary>snake_case for every table, column, key, index and foreign key name.</summary>
    private static void ApplySnakeCase(ModelBuilder modelBuilder)
    {
        foreach (IMutableEntityType entity in modelBuilder.Model.GetEntityTypes())
        {
            entity.SetTableName(SnakeCase(entity.GetTableName()!));
            foreach (IMutableProperty property in entity.GetProperties())
            {
                if (property.GetColumnName() == property.GetDefaultColumnName())
                {
                    property.SetColumnName(SnakeCase(property.Name));
                }
            }
        }
        foreach (IMutableEntityType entity in modelBuilder.Model.GetEntityTypes())
        {
            string table = entity.GetTableName()!;
            foreach (IMutableKey key in entity.GetKeys())
            {
                key.SetName(key.IsPrimaryKey() ? $"pk_{table}" : $"ak_{table}_{Columns(key.Properties)}");
            }
            foreach (IMutableForeignKey fk in entity.GetForeignKeys())
            {
                fk.SetConstraintName($"fk_{table}_{Columns(fk.Properties)}");
            }
            foreach (IMutableIndex index in entity.GetIndexes())
            {
                index.SetDatabaseName($"ix_{table}_{Columns(index.Properties)}");
            }
        }
    }

    private static string Columns(IReadOnlyList<IMutableProperty> properties) =>
        string.Join("_", properties.Select(p => p.GetColumnName()));

    internal static string SnakeCase(string name)
    {
        var sb = new StringBuilder(name.Length + 8);
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (char.IsUpper(c))
            {
                bool boundary = i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])
                                          || (i + 1 < name.Length && char.IsLower(name[i + 1]) && char.IsUpper(name[i - 1])));
                if (boundary)
                {
                    sb.Append('_');
                }
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}

/// <summary>SQL shared by the model and the migration that creates report_rows by hand.</summary>
public static class ReportRowSql
{
    /// <summary>epoch nanoseconds → timestamptz (microseconds).</summary>
    public const string TsExpression = "to_timestamp(event_ts::double precision / 1000000000.0)";
}
