// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Fbmcp.Api.Data;

/// <summary>
/// The fbmcp-c database (docs/plan.md, section 4). Names are snake_case. Parts EF Core cannot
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
    public DbSet<ReportRow> ReportRows => Set<ReportRow>();
    public DbSet<RunSummary> RunSummaries => Set<RunSummary>();
    public DbSet<IngestRequest> IngestRequests => Set<IngestRequest>();
    public DbSet<EmbeddingModel> EmbeddingModels => Set<EmbeddingModel>();
    public DbSet<EmbeddingText> EmbeddingTexts => Set<EmbeddingText>();
    public DbSet<Embedding> Embeddings => Set<Embedding>();
    public DbSet<AuditEntryCopy> AuditEntries => Set<AuditEntryCopy>();
    public DbSet<AuditChain> AuditChains => Set<AuditChain>();
    public DbSet<PortalAction> PortalActions => Set<PortalAction>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasPostgresExtension("pg_trgm");
        modelBuilder.HasPostgresExtension("vector");

        modelBuilder.Entity<Workflow>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(64);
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

        modelBuilder.Entity<ReportRow>(e =>
        {
            // Created by raw SQL in the migration (PARTITION BY RANGE); this mapping is for reads and queries.
            e.HasKey(x => new { x.Id, x.ReceivedAt });
            e.Property(x => x.Id).UseIdentityByDefaultColumn();
            e.Property(x => x.RunId).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.Instance).HasMaxLength(128);
            e.Property(x => x.CycleId).HasMaxLength(64);
            e.Property(x => x.Workflow).HasMaxLength(64);
            e.Property(x => x.ConfigHash).HasMaxLength(128);
            e.Property(x => x.Terminal).HasMaxLength(256);
            e.Property(x => x.EventDate).HasMaxLength(10);
            e.Property(x => x.EventTime).HasMaxLength(12);
            e.Property(x => x.Attrs).HasColumnType("jsonb");
            e.Property(x => x.Fields).HasColumnType("jsonb");
            e.Property(x => x.Ts).HasComputedColumnSql(ReportRowSql.TsExpression, stored: true);
            e.Property(x => x.SimhashB0).HasComputedColumnSql(ReportRowSql.Band(0), stored: true);
            e.Property(x => x.SimhashB1).HasComputedColumnSql(ReportRowSql.Band(1), stored: true);
            e.Property(x => x.SimhashB2).HasComputedColumnSql(ReportRowSql.Band(2), stored: true);
            e.Property(x => x.SimhashB3).HasComputedColumnSql(ReportRowSql.Band(3), stored: true);
            e.HasOne<Run>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<EmbeddingText>().WithMany().HasForeignKey(x => x.EmbeddingTextId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => x.EmbeddingTextId);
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

        modelBuilder.Entity<IngestRequest>(e =>
        {
            e.HasKey(x => new { x.RunId, x.Kind, x.Request });
            e.Property(x => x.RunId).HasMaxLength(26).IsFixedLength();
            e.Property(x => x.Kind).HasMaxLength(16);
            e.HasOne<Run>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<EmbeddingModel>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(64);
            e.Property(x => x.FileSha256).HasMaxLength(64).IsFixedLength();
            e.Property(x => x.Status).HasMaxLength(16);
        });

        modelBuilder.Entity<EmbeddingText>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.CreatedAt);
        });

        modelBuilder.Entity<Embedding>(e =>
        {
            e.HasKey(x => new { x.TextId, x.ModelId });
            e.Property(x => x.ModelId).HasMaxLength(64);
            e.Property(x => x.Vector).HasColumnName("embedding").HasColumnType("vector");
            e.HasOne<EmbeddingText>().WithMany().HasForeignKey(x => x.TextId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<EmbeddingModel>().WithMany().HasForeignKey(x => x.ModelId).OnDelete(DeleteBehavior.Cascade);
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

    /// <summary>Band <paramref name="i"/> (0 = highest 16 bits) of row_simhash, as 0..65535.</summary>
    public static string Band(int i) => $"((row_simhash >> {48 - (16 * i)}) & 65535)::integer";
}
