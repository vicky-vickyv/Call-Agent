using System;
using System.Collections.Generic;
using IVRAgent.Domain.Entities.IvrAgent;
using Microsoft.EntityFrameworkCore;

namespace IVRAgent.Infrastructure.Persistence;

public partial class IvrAgentDbContext : DbContext
{
    public IvrAgentDbContext(DbContextOptions<IvrAgentDbContext> options)
        : base(options)
    {
    }

    public virtual DbSet<AgentRequest> AgentRequests { get; set; }

    public virtual DbSet<AppUser> AppUsers { get; set; }

    public virtual DbSet<AppRole> AppRoles { get; set; }

    public virtual DbSet<AppPermission> AppPermissions { get; set; }

    public virtual DbSet<AppRolePermission> AppRolePermissions { get; set; }

    public virtual DbSet<CallerAccess> CallerAccesses { get; set; }

    public virtual DbSet<CallHistory> CallHistories { get; set; }

    public virtual DbSet<Meeting> Meetings { get; set; }

    public virtual DbSet<MeetingEvent> MeetingEvents { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AgentRequest>(entity =>
        {
            entity.HasKey(e => e.RequestId);

            entity.ToTable("AgentRequest");

            entity.Property(e => e.CallSid)
                .HasMaxLength(50)
                .IsUnicode(false);
            entity.Property(e => e.CallerNumber)
                .HasMaxLength(50)
                .IsUnicode(false);
            entity.Property(e => e.CompanyId)
                .HasMaxLength(50)
                .IsUnicode(false);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.Property(e => e.CustomerName).HasMaxLength(200);
            entity.Property(e => e.Flow)
                .HasMaxLength(50)
                .IsUnicode(false);
            entity.Property(e => e.Kind)
                .HasMaxLength(50)
                .IsUnicode(false);
            entity.Property(e => e.Notes).HasMaxLength(500);
            entity.Property(e => e.Phone).HasMaxLength(50);
            entity.Property(e => e.PreferredTime).HasMaxLength(200);
            entity.Property(e => e.Reason).HasMaxLength(500);
            entity.Property(e => e.Status)
                .HasMaxLength(30)
                .IsUnicode(false)
                .HasDefaultValue("new");
            entity.Property(e => e.SubmissionId)
                .HasMaxLength(80)
                .IsUnicode(false);
        });

        modelBuilder.Entity<AppUser>(entity =>
        {
            entity.HasKey(e => e.UserId);

            entity.ToTable("AppUser");

            entity.HasIndex(e => e.Email, "UQ_AppUser_Email").IsUnique();

            entity.HasIndex(e => e.UserName, "UQ_AppUser_UserName").IsUnique();

            entity.Property(e => e.CreatedAt).HasDefaultValueSql("(sysutcdatetime())");
            entity.Property(e => e.DisplayName).HasMaxLength(200);
            entity.Property(e => e.Email).HasMaxLength(200);
            entity.Property(e => e.IsActive).HasDefaultValue(true);
            entity.Property(e => e.PassHash).HasMaxLength(32);
            entity.Property(e => e.Salt).HasDefaultValueSql("(newid())");
            entity.Property(e => e.UserName).HasMaxLength(100);
            entity.HasOne(e => e.Role)
                .WithMany(r => r.Users)
                .HasForeignKey(e => e.RoleId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AppRole>(entity =>
        {
            entity.HasKey(e => e.RoleId);
            entity.ToTable("AppRole");
            entity.HasIndex(e => e.Name, "UQ_AppRole_Name").IsUnique();
            entity.Property(e => e.Name).HasMaxLength(50);
            entity.Property(e => e.Description).HasMaxLength(200);
        });

        modelBuilder.Entity<AppPermission>(entity =>
        {
            entity.HasKey(e => e.PermissionId);
            entity.ToTable("AppPermission");
            entity.HasIndex(e => e.Key, "UQ_AppPermission_Key").IsUnique();
            entity.Property(e => e.Key).HasMaxLength(80).HasColumnName("Key");
            entity.Property(e => e.Description).HasMaxLength(200);
        });

        modelBuilder.Entity<AppRolePermission>(entity =>
        {
            entity.HasKey(e => new { e.RoleId, e.PermissionId });
            entity.ToTable("AppRolePermission");
            entity.HasOne(e => e.Role)
                .WithMany(r => r.RolePermissions)
                .HasForeignKey(e => e.RoleId);
            entity.HasOne(e => e.Permission)
                .WithMany(p => p.RolePermissions)
                .HasForeignKey(e => e.PermissionId);
        });

        modelBuilder.Entity<CallHistory>(e =>
        {
            e.ToTable("CallHistory", "dbo");
            e.HasKey(x => x.CallHistoryId);
            e.HasIndex(x => x.CallSid).IsUnique();
            e.Property(x => x.CallSid).HasMaxLength(64).IsRequired();
            e.Property(x => x.Source).HasMaxLength(40).IsRequired();
            // as the columns are made in Sql/05-call-history.sql: decimal(8,1)
            e.Property(x => x.DurationSeconds).HasPrecision(8, 1);
            e.Property(x => x.ReplySpeechSeconds).HasPrecision(8, 1);
            e.Property(x => x.RecordingSeconds).HasPrecision(8, 1);
        });

        modelBuilder.Entity<Meeting>(e =>
        {
            e.ToTable("Meeting", "dbo");
            e.HasKey(x => x.MeetingId);
            e.HasIndex(x => x.MeetingRef).IsUnique();
            e.Property(x => x.MeetingRef).HasMaxLength(64).IsRequired();
            e.Property(x => x.CallSid).HasMaxLength(64).IsRequired();
            e.Property(x => x.Kind).HasMaxLength(20).IsRequired();
            e.Property(x => x.Source).HasMaxLength(30).IsRequired();
            e.Property(x => x.Title).HasMaxLength(200).IsRequired();
            e.Property(x => x.CustomerName).HasMaxLength(200).IsRequired();
            e.Property(x => x.Status).HasMaxLength(24).IsRequired();
            e.Property(x => x.SyncStatus).HasMaxLength(16).IsRequired();
        });

        modelBuilder.Entity<CallerAccess>(e =>
        {
            e.ToTable("CallerAccess", "dbo");
            e.HasKey(x => x.CallerAccessId);
            e.Property(x => x.Last10).HasMaxLength(10).IsRequired();
            e.Property(x => x.PassHash).HasMaxLength(32).IsRequired();
        });

        modelBuilder.Entity<MeetingEvent>(e =>
        {
            e.ToTable("MeetingEvent", "dbo");
            e.HasKey(x => x.MeetingEventId);
            e.Property(x => x.Event).HasMaxLength(20).IsRequired();
            e.Property(x => x.Detail).HasMaxLength(300);
        });
    }
}
