using Microsoft.EntityFrameworkCore;
using WATR.Shared.Models;

namespace WATR.Web.Data;

public class WatrDbContext : DbContext
{
    public WatrDbContext(DbContextOptions<WatrDbContext> options)
        : base(options)
    {
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<UserPassKey> UserPassKeys => Set<UserPassKey>();
    public DbSet<UserRefreshToken> UserRefreshTokens => Set<UserRefreshToken>();
    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<OrganizationMember> OrganizationMembers => Set<OrganizationMember>();
    public DbSet<OrganizationInvite> OrganizationInvites => Set<OrganizationInvite>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectMember> ProjectMembers => Set<ProjectMember>();
    public DbSet<TaskItem> TaskItems => Set<TaskItem>();
    public DbSet<TaskNote> TaskNotes => Set<TaskNote>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // User configuration
        modelBuilder.Entity<User>(entity =>
        {
            entity.HasIndex(e => e.Email).IsUnique();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // UserPassKey configuration
        modelBuilder.Entity<UserPassKey>(entity =>
        {
            entity.Property(e => e.Name).HasDefaultValue("");

            entity.HasOne(d => d.User)
                .WithMany(p => p.PassKeys)
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // UserRefreshToken configuration
        modelBuilder.Entity<UserRefreshToken>(entity =>
        {
            entity.HasIndex(e => e.TokenHash).IsUnique();
            entity.HasIndex(e => e.UserId);

            entity.HasOne(d => d.User)
                .WithMany()
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Organization configuration
        modelBuilder.Entity<Organization>(entity =>
        {
            entity.HasOne(d => d.CreatedBy)
                .WithMany()
                .HasForeignKey(d => d.CreatedByUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // OrganizationMember configuration
        modelBuilder.Entity<OrganizationMember>(entity =>
        {
            entity.HasKey(e => new { e.OrganizationId, e.UserId });

            entity.Property(e => e.Role)
                .HasConversion<string>();

            entity.HasOne(d => d.Organization)
                .WithMany(p => p.Members)
                .HasForeignKey(d => d.OrganizationId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(d => d.User)
                .WithMany(p => p.OrganizationMemberships)
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // OrganizationInvite configuration
        modelBuilder.Entity<OrganizationInvite>(entity =>
        {
            entity.HasIndex(e => e.Token).IsUnique();
            entity.HasIndex(e => e.OrganizationId);

            entity.HasOne(d => d.Organization)
                .WithMany(p => p.Invites)
                .HasForeignKey(d => d.OrganizationId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(d => d.CreatedBy)
                .WithMany()
                .HasForeignKey(d => d.CreatedByUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Project configuration
        modelBuilder.Entity<Project>(entity =>
        {
            entity.HasIndex(e => new { e.OrganizationId, e.Name })
                .IsUnique()
                .HasFilter("\"OrganizationId\" IS NOT NULL");

            entity.HasIndex(e => new { e.CreatedByUserId, e.Name })
                .IsUnique()
                .HasFilter("\"OrganizationId\" IS NULL");

            entity.HasOne(d => d.Organization)
                .WithMany(p => p.Projects)
                .HasForeignKey(d => d.OrganizationId)
                .OnDelete(DeleteBehavior.SetNull);
            
            entity.HasOne(d => d.CreatedBy)
                .WithMany()
                .HasForeignKey(d => d.CreatedByUserId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.PrimitiveCollection(e => e.TaskTypes);
        });

        // ProjectMember configuration
        modelBuilder.Entity<ProjectMember>(entity =>
        {
            entity.HasKey(e => new { e.ProjectId, e.UserId });

            entity.Property(e => e.Role)
                .HasConversion<string>();

            entity.HasOne(d => d.Project)
                .WithMany(p => p.Members)
                .HasForeignKey(d => d.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(d => d.User)
                .WithMany(p => p.ProjectMemberships)
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // TaskItem configuration
        modelBuilder.Entity<TaskItem>(entity =>
        {
            entity.HasOne(d => d.Project)
                .WithMany(p => p.Tasks)
                .HasForeignKey(d => d.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(d => d.AssignedTo)
                .WithMany()
                .HasForeignKey(d => d.AssignedToUserId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(d => d.CreatedBy)
                .WithMany()
                .HasForeignKey(d => d.CreatedByUserId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.Property(e => e.Status)
                .HasConversion<int>();

            entity.Property(e => e.Priority)
                .HasConversion<int>();

            entity.PrimitiveCollection(e => e.Tags);
            entity.PrimitiveCollection(e => e.SupersedesHandles);

            // Unique TaskNumber per Project
            entity.HasIndex(e => new { e.ProjectId, e.TaskNumber }).IsUnique();
            
            // Unique TaskHandle per Project (allow nulls if needed, but unique if present)
            entity.HasIndex(e => new { e.ProjectId, e.TaskHandle }).IsUnique();
        });

        // TaskNote configuration
        modelBuilder.Entity<TaskNote>(entity =>
        {
            entity.HasOne(d => d.Task)
                .WithMany(p => p.Notes)
                .HasForeignKey(d => d.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(d => d.Author)
                .WithMany()
                .HasForeignKey(d => d.AuthorUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
