using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace TaskFocusAPI.Data
{
    public class ApplicationDbContext : IdentityDbContext
    {
        public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
            : base(options)
        {
        }

        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            builder.Entity<IdentityUser>().HasIndex(user => user.NormalizedEmail, "UniqueNormalizedEmail").IsUnique()
                .HasFilter("[NormalizedEmail] IS NOT NULL");
        }

        internal Task<IdentityUser?> LockUserAsync(string id, CancellationToken ct)
        {
            ChangeTracker.Clear();
            return Users.FromSql($"SELECT * FROM dbo.AspNetUsers WITH (UPDLOCK, HOLDLOCK) WHERE Id = {id}").SingleOrDefaultAsync(ct);
        }
    }
}
