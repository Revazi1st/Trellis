using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Trellis.Persistence.Identity;

internal sealed class ApplicationUserConfiguration : IEntityTypeConfiguration<ApplicationUser>
{
    /// <summary>
    /// Identity's own name for the unique index on the normalized user name (the e-mail), restated here so
    /// the constraint map (<see cref="UniqueConstraintErrors"/>) recognises a lost registration race by a
    /// name this code pins rather than one Identity could rename underneath it. The model is unchanged.
    /// </summary>
    public const string UserNameIndexName = "UserNameIndex";

    public void Configure(EntityTypeBuilder<ApplicationUser> builder)
    {
        builder.HasIndex(static user => user.NormalizedUserName).HasDatabaseName(UserNameIndexName).IsUnique();

        // Identity saves the whole row as the scope loaded it (its store attaches the user and updates every column):
        // a scope that loaded the account before a cut-off and then counted a wrong password would write the old epoch
        // back, with a concurrency stamp the cut-off never changed. Only the cut-off's own conditional statements write it.
        builder.Property(static user => user.SessionEpoch).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
    }
}
