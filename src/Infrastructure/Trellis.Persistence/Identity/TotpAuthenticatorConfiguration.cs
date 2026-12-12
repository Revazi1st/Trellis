using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Trellis.Persistence.Identity;

internal sealed class TotpAuthenticatorConfiguration : IEntityTypeConfiguration<TotpAuthenticator>
{
    /// <summary>
    /// Pinned so that <see cref="UniqueConstraintErrors"/> recognises two first setups racing for the row: the loser is
    /// the 409 a setup on an account with an authenticator gets.
    /// </summary>
    public const string PrimaryKeyName = "PK_TotpAuthenticators";

    public void Configure(EntityTypeBuilder<TotpAuthenticator> builder)
    {
        builder.ToTable("TotpAuthenticators");
        builder.HasKey(static a => a.UserId).HasName(PrimaryKeyName);
        builder.Property(static a => a.UserId).ValueGeneratedNever();
        builder.Property(static a => a.ProtectedSecret).HasMaxLength(128);

        // Cascade from AspNetUsers: a deleted user leaves no secret behind.
        builder.HasOne<ApplicationUser>()
            .WithOne()
            .HasForeignKey<TotpAuthenticator>(static a => a.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
