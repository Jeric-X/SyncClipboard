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

    public DbSet<UserEntity> Users { get; set; } = null!;
    public DbSet<UserHistorySettingsEntity> UserHistorySettings { get; set; } = null!;
    internal DbSet<UserStorageQuotaEntity> UserStorageQuotas => Set<UserStorageQuotaEntity>();
    public DbSet<HistoryRecordEntity> HistoryRecords { get; set; } = null!;

    internal Task<UserState?> GetUserStateAsync(string userId, CancellationToken token) =>
        Users.Where(u => u.UserId == userId).Select(u => (UserState?)u.State).SingleOrDefaultAsync(token);

    protected override void OnConfiguring(DbContextOptionsBuilder options)
    {
        if (!options.IsConfigured)
        {
            options.UseSqlite(new SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString());
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var users = modelBuilder.Entity<UserEntity>();
        users.HasKey(user => user.UserId);
        users.Property(user => user.State).HasConversion<string>().HasDefaultValue(UserState.Enabled);
        users.Property(user => user.DeletionFailed).HasDefaultValue(false);
        users.Property(user => user.Revision).HasDefaultValueSql("lower(hex(randomblob(16)))").IsConcurrencyToken();
        users.HasIndex(user => user.UserName).IsUnique();
        users.Property(user => user.Role).HasConversion<string>().HasDefaultValue(UserRole.User);
        users.ToTable(table => table.HasCheckConstraint("CK_Users_Role", "Role IN ('User', 'Owner')"));
        users.HasIndex(user => user.Role).IsUnique().HasFilter("Role = 'Owner'");

        modelBuilder.Entity<UserHistorySettingsEntity>().HasKey(settings => settings.UserId);
        modelBuilder.Entity<UserHistorySettingsEntity>()
            .HasOne<UserEntity>()
            .WithOne()
            .HasForeignKey<UserHistorySettingsEntity>(settings => settings.UserId);

        modelBuilder.Entity<UserStorageQuotaEntity>().HasKey(quota => quota.UserId);
        modelBuilder.Entity<UserStorageQuotaEntity>()
            .HasOne<UserEntity>()
            .WithOne()
            .HasForeignKey<UserStorageQuotaEntity>(quota => quota.UserId);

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
