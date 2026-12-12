using Kentops.Bff.Domain.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Kentops.Bff.Infrastructure.Persistence;

/// <summary>EF mapping of skill_cards and skill_card_versions. knowledge_chunks is raw SQL (see the KnowledgeBase migration).</summary>
public sealed class SkillCardConfiguration : IEntityTypeConfiguration<SkillCard>
{
    public void Configure(EntityTypeBuilder<SkillCard> builder)
    {
        builder.ToTable("skill_cards");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).HasMaxLength(128);
        builder.Property(c => c.Status).HasMaxLength(16);
        builder.Property(c => c.Title).HasMaxLength(512);
        builder.Property(c => c.Team).HasMaxLength(64);
        builder.Property(c => c.ServiceType).HasMaxLength(16);
        builder.Property(c => c.CreatedBy).HasMaxLength(128);
        builder.Property(c => c.ApprovedBy).HasMaxLength(256);
        builder.HasIndex(c => c.Status);
        builder.HasIndex(c => c.Team);
        builder.HasMany(c => c.Versions).WithOne(v => v.Card).HasForeignKey(v => v.CardId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class SkillCardVersionConfiguration : IEntityTypeConfiguration<SkillCardVersion>
{
    public void Configure(EntityTypeBuilder<SkillCardVersion> builder)
    {
        builder.ToTable("skill_card_versions");
        builder.HasKey(v => new { v.CardId, v.Version });
        builder.Property(v => v.CardId).HasMaxLength(128);
        builder.Property(v => v.Status).HasMaxLength(16);
        builder.Property(v => v.Body).HasColumnType("jsonb");
    }
}
