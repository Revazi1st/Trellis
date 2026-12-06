using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Trellis.Application.Abstractions;

namespace Trellis.Persistence.Identity;

internal sealed class RefreshTokenConfiguration : IEntityTypeConfiguration<RefreshToken>
{
    public void Configure(EntityTypeBuilder<RefreshToken> builder)
    {
        builder.ToTable("RefreshTokens");
        builder.HasKey(static t => t.Id);
        builder.Property(static t => t.TokenHash).HasMaxLength(64);
        builder.HasIndex(static t => t.TokenHash).IsUnique();
        builder.HasIndex(static t => t.UserId);

        // Rows written before the column existed began with a password. The property's nullable backing field is EF Core's
        // sentinel: an insert that set no value leaves the column to this default, and an explicit value, None included, is
        // written as it is (the store refuses None).
        builder.Property(static t => t.AuthMethods).HasDefaultValue(AuthenticationMethods.Password);

        // Cascade from AspNetUsers: deleting a user must not leave their live tokens behind.
        builder.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(static t => t.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
