using Kentops.Bff.Domain.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Kentops.Bff.Infrastructure.Persistence;

internal static class PlatformConverters
{
    /// <summary>Stores an enum as its snake_case wire value ("infra_event", "needs_review", "image_revert").</summary>
    public static ValueConverter<T, string> SnakeEnum<T>() where T : struct, Enum
    {
        var byWire = Enum.GetValues<T>().ToDictionary(v => KentOpsDbContext.ToSnakeCase(v.ToString()), v => v);
        return new ValueConverter<T, string>(
            v => KentOpsDbContext.ToSnakeCase(v.ToString()),
            s => byWire[s]);
    }
}

internal sealed class TeamConfiguration : IEntityTypeConfiguration<Team>
{
    public void Configure(EntityTypeBuilder<Team> b)
    {
        b.ToTable("teams");
        b.HasKey(t => t.Id);
        b.Property(t => t.Id).HasMaxLength(64);
        b.Property(t => t.DisplayName).IsRequired();
    }
}

internal sealed class ServiceConfiguration : IEntityTypeConfiguration<Service>
{
    public void Configure(EntityTypeBuilder<Service> b)
    {
        b.ToTable("services");
        b.HasKey(s => s.Id);
        b.Property(s => s.Id).HasMaxLength(128);
        b.Property(s => s.DisplayName).IsRequired();
        b.Property(s => s.Namespace).HasMaxLength(64).IsRequired();
        b.Property(s => s.TeamId).HasMaxLength(64).IsRequired();
        b.HasOne<Team>().WithMany().HasForeignKey(s => s.TeamId).OnDelete(DeleteBehavior.Restrict);
        b.Property(s => s.ServiceType).HasConversion(PlatformConverters.SnakeEnum<ServiceType>()).HasMaxLength(16).IsRequired();
        b.Property(s => s.DependsOn).HasConversion(ColumnConverters.Json<List<string>>()).HasColumnType("jsonb").IsRequired();
        b.Property(s => s.ExternalDependencies).HasConversion(ColumnConverters.Json<List<string>>()).HasColumnType("jsonb").IsRequired();
        b.Property(s => s.SharedInfra).HasConversion(ColumnConverters.Json<List<string>>()).HasColumnType("jsonb").IsRequired();
        b.HasIndex(s => s.TeamId);
    }
}

internal sealed class DeploymentConfiguration : IEntityTypeConfiguration<Deployment>
{
    public void Configure(EntityTypeBuilder<Deployment> b)
    {
        b.ToTable("deployments");
        b.HasKey(d => d.Id);
        b.Property(d => d.Service).HasMaxLength(128).IsRequired();
        b.Property(d => d.ImageTag).HasMaxLength(256).IsRequired();
        b.Property(d => d.Source).HasConversion(PlatformConverters.SnakeEnum<DeploymentSource>()).HasMaxLength(16).IsRequired();
        b.Property(d => d.IdempotencyKey).HasMaxLength(256);
        b.HasIndex(d => new { d.Service, d.DeployedAt });
        b.HasIndex(d => d.IdempotencyKey).IsUnique();
    }
}

internal sealed class EvidenceItemConfiguration : IEntityTypeConfiguration<EvidenceItem>
{
    public void Configure(EntityTypeBuilder<EvidenceItem> b)
    {
        b.ToTable("evidence_items");
        b.HasKey(e => e.Id);
        b.Property(e => e.EvidenceId).HasMaxLength(128).IsRequired();
        b.Property(e => e.Kind).HasConversion(PlatformConverters.SnakeEnum<EvidenceKind>()).HasMaxLength(32).IsRequired();
        b.Property(e => e.Source).HasMaxLength(64).IsRequired();
        b.Property(e => e.Excerpt).IsRequired();
        b.Property(e => e.IdempotencyKey).HasMaxLength(256);
        b.HasOne<Incident>().WithMany().HasForeignKey(e => e.IncidentId).OnDelete(DeleteBehavior.Cascade);
        // evidenceId is unique per incident (agent-assigned). All rows of one batch share the idempotency key, so that
        // index is not unique; a repeated batch is answered from the stored rows.
        b.HasIndex(e => new { e.IncidentId, e.EvidenceId }).IsUnique();
        b.HasIndex(e => e.IdempotencyKey);
    }
}

internal sealed class SuggestionConfiguration : IEntityTypeConfiguration<Suggestion>
{
    public void Configure(EntityTypeBuilder<Suggestion> b)
    {
        b.ToTable("suggestions");
        b.HasKey(s => s.Id);
        b.Property(s => s.Steps).HasConversion(ColumnConverters.Json<List<SuggestionStep>>()).HasColumnType("jsonb").IsRequired();
        b.Property(s => s.RunbookIds).HasConversion(ColumnConverters.Json<List<string>>()).HasColumnType("jsonb").IsRequired();
        b.Property(s => s.SimilarSkillCards).HasConversion(ColumnConverters.Json<List<SimilarSkillCard>>()).HasColumnType("jsonb").IsRequired();
        b.Property(s => s.IdempotencyKey).HasMaxLength(256);
        b.HasOne<Incident>().WithMany().HasForeignKey(s => s.IncidentId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(s => new { s.IncidentId, s.CreatedAt });
        b.HasIndex(s => s.IdempotencyKey).IsUnique();
    }
}

internal sealed class FixPrConfiguration : IEntityTypeConfiguration<FixPr>
{
    public void Configure(EntityTypeBuilder<FixPr> b)
    {
        b.ToTable("fix_prs");
        b.HasKey(f => f.Id);
        b.Property(f => f.Repo).HasMaxLength(256).IsRequired();
        b.Property(f => f.Url).IsRequired();
        b.Property(f => f.Branch).HasMaxLength(256).IsRequired();
        b.Property(f => f.ChangeSummary).IsRequired();
        b.Property(f => f.Kind).HasConversion(PlatformConverters.SnakeEnum<FixPrKind>()).HasMaxLength(32).IsRequired();
        b.Property(f => f.Status).HasConversion(ColumnConverters.LowerEnum<FixPrStatus>()).HasMaxLength(16).IsRequired();
        b.Property(f => f.Approver).HasMaxLength(256);
        b.Property(f => f.IdempotencyKey).HasMaxLength(256);
        b.HasOne<Incident>().WithMany().HasForeignKey(f => f.IncidentId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(f => new { f.Repo, f.Number }).IsUnique();
        b.HasIndex(f => f.IncidentId);
        b.HasIndex(f => f.IdempotencyKey).IsUnique();
    }
}

internal sealed class PostmortemConfiguration : IEntityTypeConfiguration<Postmortem>
{
    public void Configure(EntityTypeBuilder<Postmortem> b)
    {
        b.ToTable("postmortems");
        b.HasKey(p => p.Id);
        b.Property(p => p.Markdown).IsRequired();
        b.Property(p => p.IdempotencyKey).HasMaxLength(256);
        b.HasOne<Incident>().WithMany().HasForeignKey(p => p.IncidentId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(p => new { p.IncidentId, p.CreatedAt });
        b.HasIndex(p => p.IdempotencyKey).IsUnique();
    }
}

internal sealed class FeedbackConfiguration : IEntityTypeConfiguration<Feedback>
{
    public void Configure(EntityTypeBuilder<Feedback> b)
    {
        b.ToTable("feedback");
        b.HasKey(f => f.Id);
        b.Property(f => f.Verdict).HasMaxLength(32).IsRequired();
        b.Property(f => f.Operator).HasMaxLength(128).IsRequired();
        b.HasOne<Incident>().WithMany().HasForeignKey(f => f.IncidentId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(f => f.IncidentId);
    }
}

internal sealed class ChatSessionConfiguration : IEntityTypeConfiguration<ChatSession>
{
    public void Configure(EntityTypeBuilder<ChatSession> b)
    {
        b.ToTable("chat_sessions");
        b.HasKey(s => s.Id);
        b.Property(s => s.Id).HasMaxLength(128);
        b.Property(s => s.Team).HasMaxLength(64);
        b.HasOne<Incident>().WithMany().HasForeignKey(s => s.IncidentId).IsRequired(false).OnDelete(DeleteBehavior.SetNull);
    }
}

internal sealed class ChatMessageConfiguration : IEntityTypeConfiguration<ChatMessage>
{
    public void Configure(EntityTypeBuilder<ChatMessage> b)
    {
        b.ToTable("chat_messages");
        b.HasKey(m => m.Id);
        b.Property(m => m.SessionId).HasMaxLength(128).IsRequired();
        b.Property(m => m.Role).HasMaxLength(16).IsRequired();
        b.Property(m => m.Text).IsRequired();
        b.Property(m => m.IdempotencyKey).HasMaxLength(256);
        b.HasOne<ChatSession>().WithMany().HasForeignKey(m => m.SessionId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Incident>().WithMany().HasForeignKey(m => m.IncidentId).IsRequired(false).OnDelete(DeleteBehavior.SetNull);
        b.HasIndex(m => new { m.SessionId, m.CreatedAt });
        b.HasIndex(m => m.IdempotencyKey).IsUnique();
    }
}

internal sealed class AgentRunConfiguration : IEntityTypeConfiguration<AgentRun>
{
    public void Configure(EntityTypeBuilder<AgentRun> b)
    {
        b.ToTable("agent_runs");
        b.HasKey(r => r.Id);
        b.Property(r => r.Id).HasMaxLength(64);
        b.Property(r => r.Agent).HasMaxLength(64).IsRequired();
        b.Property(r => r.Task).HasMaxLength(64).IsRequired();
        b.Property(r => r.Outcome).HasConversion(PlatformConverters.SnakeEnum<AgentOutcome>()).HasMaxLength(16).IsRequired();
        b.Property(r => r.Steps).HasConversion(ColumnConverters.Json<List<AgentRunStep>>()).HasColumnType("jsonb").IsRequired();
        b.Property(r => r.IdempotencyKey).HasMaxLength(256);
        b.HasIndex(r => r.IncidentId);
        b.HasIndex(r => r.IdempotencyKey).IsUnique();
    }
}

internal sealed class KpiSnapshotConfiguration : IEntityTypeConfiguration<KpiSnapshot>
{
    public void Configure(EntityTypeBuilder<KpiSnapshot> b)
    {
        b.ToTable("kpi_snapshots");
        b.HasKey(k => k.Id);
        b.Property(k => k.Id).ValueGeneratedOnAdd();
        b.Property(k => k.Metric).HasMaxLength(64).IsRequired();
        b.Property(k => k.Team).HasMaxLength(64);
        b.HasIndex(k => new { k.Metric, k.Ts });
    }
}

internal sealed class AlertGroundTruthConfiguration : IEntityTypeConfiguration<AlertGroundTruth>
{
    public void Configure(EntityTypeBuilder<AlertGroundTruth> b)
    {
        b.ToTable("alert_ground_truth");
        b.HasKey(g => g.AlertId);
        b.Property(g => g.ScenarioId).HasMaxLength(128).IsRequired();
        b.HasOne<Alert>().WithMany().HasForeignKey(g => g.AlertId).OnDelete(DeleteBehavior.Cascade);
    }
}
