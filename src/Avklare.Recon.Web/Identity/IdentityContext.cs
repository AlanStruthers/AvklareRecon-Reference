using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Avklare.Recon.Web.Identity;

public sealed class ApplicationUser : IdentityUser
{
    public bool IsActive { get; set; }
    public string DisplayName { get; set; } = "";
}

// The only EF context in Recon. It must never map financial/application entities.
public sealed class IdentityContext(DbContextOptions<IdentityContext> options)
    : IdentityDbContext<ApplicationUser>(options)
{
    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasDefaultSchema("identity");
        builder.Entity<ApplicationUser>().Property(u => u.Id).HasMaxLength(64);
        builder.Entity<IdentityRole>().Property(r => r.Id).HasMaxLength(64);
        builder.Entity<IdentityUserToken<string>>().Property(t => t.LoginProvider).HasMaxLength(128);
        builder.Entity<IdentityUserToken<string>>().Property(t => t.Name).HasMaxLength(128);
        builder.Entity<IdentityUserLogin<string>>().Property(t => t.LoginProvider).HasMaxLength(128);
        builder.Entity<IdentityUserLogin<string>>().Property(t => t.ProviderKey).HasMaxLength(128);
        builder.Entity<ApplicationUser>().Property(u => u.DisplayName).HasMaxLength(120);
        builder.Entity<ApplicationUser>().HasIndex(u => u.NormalizedEmail).IsUnique()
            .HasFilter("[NormalizedEmail] IS NOT NULL");
        // Exactly one fixed application role per account. No browser-defined roles/claims.
        builder.Entity<IdentityUserRole<string>>().HasIndex(r => r.UserId).IsUnique();
    }
}
