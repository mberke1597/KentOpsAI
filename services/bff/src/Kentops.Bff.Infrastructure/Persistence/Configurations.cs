using System.Text.Json;
using Kentops.Bff.Domain.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Kentops.Bff.Infrastructure.Persistence;

internal static class ColumnConverters
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Stores a .NET value as jsonb text. Column type is set by the caller.</summary>
    public static ValueConverter<T, string> Json<T>() => new(
        v => JsonSerializer.Serialize(v, Options),
        s => JsonSerializer.Deserialize<T>(s, Options)!);

    /// <summary>Stores an enum as its lowercase contract value ("open", "warning", "firing").</summary>
    public static ValueConverter<T, string> LowerEnum<T>() where T : struct, Enum => new(
        v => v.ToString().ToLowerInvariant(),
        s => Enum.Parse<T>(s, ignoreCase: true));
}

internal sealed class AlertConfiguration : IEntityTypeConfiguration<Alert>
{
    public void Configure(EntityTypeBuilder<Alert> b)
    {
        b.ToTable("alerts");
        b.HasKey(a => a.Id);
        b.Property(a => a.Fingerprint).IsRequired();
        b.Property(a => a.Status).HasConversion(ColumnConverters.LowerEnum<AlertStatus>()).HasMaxLength(16).IsRequired();
        b.Property(a => a.Alertname).IsRequired();
        b.Property(a => a.Service).IsRequired();
        b.Property(a => a.Team).IsRequired();
        b.Property(a => a.Severity).HasConversion(ColumnConverters.LowerEnum<Severity>()).HasMaxLength(16).IsRequired();
        b.Property(a => a.Labels).HasConversion(ColumnConverters.Json<Dictionary<string, string>>()).HasColumnType("jsonb").IsRequired();
        b.Property(a => a.Annotations).HasConversion(ColumnConverters.Json<Dictionary<string, string>>()).HasColumnType("jsonb").IsRequired();
        b.HasIndex(a => new { a.Fingerprint, a.StartsAt }).IsUnique();
        b.HasIndex(a => a.Service);
        b.Ignore(a => a.Summary);
    }
}

internal sealed class IncidentConfiguration : IEntityTypeConfiguration<Incident>
{
    public void Configure(EntityTypeBuilder<Incident> b)
    {
        b.ToTable("incidents");
        b.HasKey(i => i.Id);
        // The value is taken from the sequence by IIncidentNumberSource before insert (see PostgresIncidentNumberSource).
        b.Property(i => i.Number).ValueGeneratedNever().IsRequired();
        b.HasIndex(i => i.Number).IsUnique();
        b.Property(i => i.Status).HasConversion(ColumnConverters.LowerEnum<IncidentStatus>()).HasMaxLength(16).IsRequired();
        b.Property(i => i.Title).IsRequired();
        b.Property(i => i.Team).IsRequired();
        b.Property(i => i.Severity).HasConversion(ColumnConverters.LowerEnum<Severity>()).HasMaxLength(16).IsRequired();
        b.Property(i => i.Services).HasConversion(ColumnConverters.Json<List<string>>()).HasColumnType("jsonb").IsRequired();
        b.Property(i => i.Correlation).HasConversion(ColumnConverters.Json<Correlation?>()).HasColumnType("jsonb");
        b.HasIndex(i => i.CreatedAt);
        b.HasIndex(i => i.UpdatedAt);
        b.HasIndex(i => i.Status);
        // Unique: a repeated create with the same key resolves to the existing row (NULLs are allowed repeatedly).
        b.HasIndex(i => i.DedupeKey).IsUnique();
        b.Ignore(i => i.AlertIds);
    }
}

internal sealed class IncidentAlertConfiguration : IEntityTypeConfiguration<IncidentAlert>
{
    public void Configure(EntityTypeBuilder<IncidentAlert> b)
    {
        b.ToTable("incident_alerts");
        b.HasKey(l => new { l.IncidentId, l.AlertId });
        b.HasOne(l => l.Incident).WithMany(i => i.Links).HasForeignKey(l => l.IncidentId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne(l => l.Alert).WithMany(a => a.IncidentLinks).HasForeignKey(l => l.AlertId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class AnalysisConfiguration : IEntityTypeConfiguration<Analysis>
{
    public void Configure(EntityTypeBuilder<Analysis> b)
    {
        b.ToTable("analyses");
        b.HasKey(a => a.Id);
        b.Property(a => a.Hypothesis).IsRequired();
        b.Property(a => a.PlainSummaryTr).IsRequired();
        b.Property(a => a.Confidence).IsRequired();
        b.Property(a => a.EvidenceIds).HasConversion(ColumnConverters.Json<List<string>>()).HasColumnType("jsonb").IsRequired();
        b.Property(a => a.Model).IsRequired();
        b.HasOne(a => a.Incident).WithMany(i => i.Analyses).HasForeignKey(a => a.IncidentId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(a => new { a.IncidentId, a.CreatedAt });
    }
}

internal sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> b)
    {
        b.ToTable("outbox_messages");
        // Seq is the key (identity): it orders the drain and EF generates it on InMemory too.
        b.HasKey(m => m.Seq);
        b.HasIndex(m => m.Id).IsUnique();
        b.Property(m => m.Stream).IsRequired();
        b.Property(m => m.Schema).IsRequired();
        b.Property(m => m.Type).IsRequired();
        b.Property(m => m.Payload).IsRequired();
        // Partial index for the drain query (unpublished rows in Seq order).
        b.HasIndex(m => m.Seq).HasFilter("published_at IS NULL").HasDatabaseName("ix_outbox_messages_unpublished");
    }
}

internal sealed class AuditLogConfiguration : IEntityTypeConfiguration<AuditLogEntry>
{
    public void Configure(EntityTypeBuilder<AuditLogEntry> b)
    {
        b.ToTable("audit_log");
        b.HasKey(e => e.Id);
        b.Property(e => e.Id).UseSerialColumn();
        b.Property(e => e.Actor).IsRequired();
        b.Property(e => e.Action).IsRequired();
        b.Property(e => e.Path).IsRequired();
        b.HasIndex(e => e.Ts);
    }
}
