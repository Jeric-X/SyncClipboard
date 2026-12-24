using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Services;

namespace SyncClipboard.Server.Core.Utilities;

public class ServerDbContext : DbContext
{
    private readonly string _dbPath;

    public ServerDbContext()
    {
        // Default constructor for design-time services like migrations
        _dbPath = ServerDatabaseFile.Name;
    }

    public ServerDbContext(DbContextOptions<ServerDbContext> options, ServerEnvProvider serverEnv) : base(options)
    {
        var dataFolder = serverEnv.GetDbDir();
        Directory.CreateDirectory(dataFolder);
        _dbPath = Path.Combine(dataFolder, ServerDatabaseFile.Name);
    }

    internal DbSet<StorageQuotaEntity> StorageQuotas => Set<StorageQuotaEntity>();
    public DbSet<UserEntity> Users { get; set; } = null!;
    public DbSet<UserHistorySettingsEntity> UserHistorySettings { get; set; } = null!;
    public DbSet<HistoryRecordEntity> HistoryRecords { get; set; } = null!;

    protected override void OnConfiguring(DbContextOptionsBuilder options)
    {
        if (!options.IsConfigured)
        {
            options.UseSqlite(new SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString());
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var quotas = modelBuilder.Entity<StorageQuotaEntity>();
        quotas.Property(row => row.Id).ValueGeneratedNever();
        quotas.ToTable(table => table.HasCheckConstraint("CK_StorageQuotas_Instance", "Id = 1"));
        quotas.HasData(new StorageQuotaEntity());

        var users = modelBuilder.Entity<UserEntity>();
        users.HasKey(user => user.UserId);
        users.HasIndex(user => user.UserName).IsUnique();
        users.Property(user => user.Role).HasConversion<string>().HasDefaultValue(UserRole.User);
        users.ToTable(table => table.HasCheckConstraint("CK_Users_Role", "Role IN ('User', 'Owner')"));
        users.HasIndex(user => user.Role).IsUnique().HasFilter("Role = 'Owner'");

        modelBuilder.Entity<UserHistorySettingsEntity>().HasKey(settings => settings.UserId);
        modelBuilder.Entity<UserHistorySettingsEntity>()
            .HasOne<UserEntity>()
            .WithOne()
            .HasForeignKey<UserHistorySettingsEntity>(settings => settings.UserId);

        modelBuilder.Entity<HistoryRecordEntity>()
            .HasIndex(e => new { e.UserId, e.CreateTime, e.ID })
            .HasDatabaseName("IX_History_User_CreateTime_ID");

        // Optimize favorite (starred) queries combined with time-range and paging
        modelBuilder.Entity<HistoryRecordEntity>()
            .HasIndex(e => new { e.UserId, e.Stared, e.CreateTime, e.ID })
            .HasDatabaseName("IX_History_User_Stared_CreateTime_ID");

        // Further optimize when filtering by both starred and type
        modelBuilder.Entity<HistoryRecordEntity>()
            .HasIndex(e => new { e.UserId, e.Stared, e.Type, e.CreateTime, e.ID })
            .HasDatabaseName("IX_History_User_Stared_Type_CreateTime_ID");

        base.OnModelCreating(modelBuilder);
    }
}
