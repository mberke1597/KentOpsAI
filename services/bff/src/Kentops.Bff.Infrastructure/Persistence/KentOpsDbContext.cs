using Kentops.Bff.Domain.Model;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Infrastructure.Persistence;

/// <summary>
/// EF Core context for the BFF schema (alerts, incidents, incident_alerts, analyses, audit_log).
/// Table and column names are snake_case; the mapping is applied to the whole model in one pass.
/// </summary>
public sealed class KentOpsDbContext(DbContextOptions<KentOpsDbContext> options) : DbContext(options)
{
    /// <summary>Name of the Postgres sequence that numbers incidents (INC-0001, INC-0002, ...).</summary>
    public const string IncidentNumberSequence = "incident_number_seq";

    public DbSet<Alert> Alerts => Set<Alert>();
    public DbSet<Incident> Incidents => Set<Incident>();
    public DbSet<IncidentAlert> IncidentAlerts => Set<IncidentAlert>();
    public DbSet<Analysis> Analyses => Set<Analysis>();
    public DbSet<AuditLogEntry> AuditLog => Set<AuditLogEntry>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();
    public DbSet<SkillCard> SkillCards => Set<SkillCard>();
    public DbSet<SkillCardVersion> SkillCardVersions => Set<SkillCardVersion>();

    public DbSet<Team> Teams => Set<Team>();
    public DbSet<Service> Services => Set<Service>();
    public DbSet<Deployment> Deployments => Set<Deployment>();
    public DbSet<EvidenceItem> EvidenceItems => Set<EvidenceItem>();
    public DbSet<Suggestion> Suggestions => Set<Suggestion>();
    public DbSet<FixPr> FixPrs => Set<FixPr>();
    public DbSet<Postmortem> Postmortems => Set<Postmortem>();
    public DbSet<Feedback> Feedback => Set<Feedback>();
    public DbSet<ChatSession> ChatSessions => Set<ChatSession>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<AgentRun> AgentRuns => Set<AgentRun>();
    public DbSet<KpiSnapshot> KpiSnapshots => Set<KpiSnapshot>();
    public DbSet<AlertGroundTruth> AlertGroundTruths => Set<AlertGroundTruth>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasSequence<int>(IncidentNumberSequence).StartsAt(1).IncrementsBy(1);

        modelBuilder.ApplyConfigurationsFromAssembly(typeof(KentOpsDbContext).Assembly);

        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            entity.SetTableName(ToSnakeCase(entity.GetTableName() ?? entity.ClrType.Name));
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(ToSnakeCase(property.Name));
            }
        }
    }

    /// <summary>PascalCase to snake_case: "StartsAt" becomes "starts_at", "PlainSummaryTr" becomes "plain_summary_tr".</summary>
    public static string ToSnakeCase(string name)
    {
        var builder = new System.Text.StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])))
                {
                    builder.Append('_');
                }
                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }
        return builder.ToString();
    }
}
