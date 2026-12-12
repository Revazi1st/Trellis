using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Trellis.Persistence.Identity;

internal sealed class RecoveryCodeConfiguration : IEntityTypeConfiguration<RecoveryCode>
{
    public void Configure(EntityTypeBuilder<RecoveryCode> builder)
    {
        builder.ToTable("RecoveryCodes");
        builder.HasKey(static c => c.Id);
        builder.Property(static c => c.CodeHash).HasMaxLength(64);

        // The redemption's one statement: the user and the hash.
        builder.HasIndex(static c => new { c.UserId, c.CodeHash });

        // Cascade from AspNetUsers: a deleted user leaves no code behind.
        builder.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(static c => c.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
