using Microsoft.EntityFrameworkCore;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Data;

/// <summary>
/// EF Core 数据库上下文。表名前缀为 <c>x_</c>，支持 SQLite（默认）与 PostgreSQL。
/// 对应 Go 参考实现 <c>internal/db</c>。
/// </summary>
public sealed class OpenListDbContext : DbContext
{
    private readonly DatabaseConfig _config;
    private readonly BackupMaintenanceGate? _maintenance;

    /// <summary>
    /// 创建数据库上下文实例。
    /// </summary>
    /// <param name="options">EF Core 选项（含数据库提供程序配置）。</param>
    /// <param name="config">数据库配置，用于读取表前缀等。</param>
    /// <param name="maintenance">可选的恢复维护门；恢复期间阻止普通 EF 写入。</param>
    public OpenListDbContext(
        DbContextOptions<OpenListDbContext> options,
        DatabaseConfig config,
        BackupMaintenanceGate? maintenance = null) : base(options)
    {
        _config = config;
        _maintenance = maintenance;
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        // 许可覆盖整个保存过程，而不只是入口检查：恢复与保存谁先取得状态由锁决定，
        // 不会出现“检查通过后恢复开始，随后普通写入落入恢复事务”的竞态。
        using var lease = _maintenance?.EnterBackgroundOperation();
        GuardPublicationHistory();
        MediaTextIndex.Sync(this,true,default).GetAwaiter().GetResult();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    // Ordinary tracked EF writes can append evidence but cannot rewrite or
    // remove it; controlled full backup restoration is a separate raw-SQL path.
    private void GuardPublicationHistory()
    {
        if(ChangeTracker.Entries<MediaContentPublicationHistory>().Any(e=>e.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("publication history is append-only");
        if(ChangeTracker.Entries<ResourceLocationHistory>().Any(e=>e.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<ResourceGraphReceipt>().Any(e=>e.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("resource graph audit history is append-only");
        if (ChangeTracker.Entries<StandaloneProviderTextEvent>().Any(e => e.State is EntityState.Modified or EntityState.Deleted ||
                e.State == EntityState.Added && !StandaloneProviderTextEventRules.Valid(e.Entity)))
            throw new InvalidOperationException("standalone provider text evidence must be valid and append-only");
        if (ChangeTracker.Entries<StandaloneProviderTextReaderGrantEvent>().Any(e => e.State is EntityState.Modified or EntityState.Deleted ||
                e.State == EntityState.Added && !StandaloneProviderTextReaderEvidenceRules.Valid(e.Entity)))
            throw new InvalidOperationException("standalone text reader evidence must be valid and append-only");
        // Schema-only gate: future isolated restore/writer code must explicitly
        // implement controlled epoch initialization/rotation before use.
        if (ChangeTracker.Entries<StandaloneProviderTextReaderEpoch>().Any(e => e.State is EntityState.Modified or EntityState.Deleted ||
                e.State == EntityState.Added && (!StandaloneProviderTextReaderEvidenceRules.ValidEpoch(e.Entity) || e.Entity.Revision != 1)))
            throw new InvalidOperationException("standalone text reader epoch is closed to modification");
        if (ChangeTracker.Entries<StandalonePosterReaderGrantEvent>().Any(e => e.State is EntityState.Modified or EntityState.Deleted ||
                e.State == EntityState.Added && !StandalonePosterReaderEvidenceRules.Valid(e.Entity)))
            throw new InvalidOperationException("standalone poster reader evidence must be valid and append-only");
        // Schema-only gate: future isolated restore/writer code must explicitly
        // implement controlled epoch initialization/rotation before use.
        if (ChangeTracker.Entries<StandalonePosterReaderEpoch>().Any(e => e.State is EntityState.Modified or EntityState.Deleted ||
                e.State == EntityState.Added && (!StandalonePosterReaderEvidenceRules.ValidEpoch(e.Entity) || e.Entity.Revision != 1)))
            throw new InvalidOperationException("standalone poster reader epoch is closed to modification");
        if (ChangeTracker.Entries<StandalonePosterEvent>().Any(e => e.State is EntityState.Modified or EntityState.Deleted ||
                e.State == EntityState.Added && !StandalonePosterEvidenceRules.Valid(e.Entity)) ||
            ChangeTracker.Entries<StandalonePosterObject>().Any(e => e.State is EntityState.Modified or EntityState.Deleted ||
                e.State == EntityState.Added && !StandalonePosterEvidenceRules.Valid(e.Entity)))
            throw new InvalidOperationException("standalone poster evidence and objects must be valid and append-only");
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        using var lease = _maintenance?.EnterBackgroundOperation();
        GuardPublicationHistory();
        await MediaTextIndex.Sync(this,false,cancellationToken);
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>用户表。</summary>
    public DbSet<User> Users => Set<User>();
    /// <summary>存储（存储驱动实例）表。</summary>
    public DbSet<Storage> Storages => Set<Storage>();
    /// <summary>路径元数据表。</summary>
    public DbSet<Meta> Metas => Set<Meta>();
    /// <summary>设置键值对表。</summary>
    public DbSet<SettingItem> Settings => Set<SettingItem>();
    /// <summary>SSH 公钥表。</summary>
    public DbSet<SshKey> SshKeys => Set<SshKey>();
    /// <summary>搜索索引条目表。</summary>
    public DbSet<SearchIndexEntry> SearchIndex => Set<SearchIndexEntry>();
    /// <summary>WebAuthn 凭据表。</summary>
    public DbSet<WebAuthnCredential> AuthnCredentials => Set<WebAuthnCredential>();
    /// <summary>媒体库表。</summary>
    public DbSet<MediaLibrary> MediaLibraries => Set<MediaLibrary>();
    public DbSet<MediaLibraryRootDraft> MediaLibraryRootDrafts => Set<MediaLibraryRootDraft>();
    public DbSet<MediaRootPilot> MediaRootPilots => Set<MediaRootPilot>();
    public DbSet<MediaRootPilotFile> MediaRootPilotFiles => Set<MediaRootPilotFile>();
    public DbSet<MediaContentDraft> MediaContentDrafts => Set<MediaContentDraft>();
    public DbSet<MediaContentDraftRule> MediaContentDraftRules => Set<MediaContentDraftRule>();
    public DbSet<MediaContentProjection> MediaContentProjections => Set<MediaContentProjection>();
    public DbSet<MediaContentProjectionRow> MediaContentProjectionRows => Set<MediaContentProjectionRow>();
    public DbSet<MediaContentPublication> MediaContentPublications => Set<MediaContentPublication>();
    public DbSet<MediaContentPublicationState> MediaContentPublicationStates => Set<MediaContentPublicationState>();
    public DbSet<MediaContentPublicationHistory> MediaContentPublicationHistories => Set<MediaContentPublicationHistory>();
    public DbSet<MediaContentPublishedRow> MediaContentPublishedRows => Set<MediaContentPublishedRow>();
    public DbSet<MediaContentArtworkManifest> MediaContentArtworkManifests => Set<MediaContentArtworkManifest>();
    public DbSet<MediaContentPersonArtworkManifest> MediaContentPersonArtworkManifests => Set<MediaContentPersonArtworkManifest>();
    public DbSet<MediaContentSpriteManifest> MediaContentSpriteManifests => Set<MediaContentSpriteManifest>();
    public DbSet<MediaContentTransportManifest> MediaContentTransportManifests => Set<MediaContentTransportManifest>();
    public DbSet<MediaContentLargePlaybackManifest> MediaContentLargePlaybackManifests => Set<MediaContentLargePlaybackManifest>();
    public DbSet<MediaContentSidecarManifest> MediaContentSidecarManifests => Set<MediaContentSidecarManifest>();
    // Request-scoped, never set for background management. The internal
    // experimental consumer cannot be enabled by production configuration.
    public bool FilterContentDisplay { get; set; }
    public long[] ContentProtectedLibraries { get; set; } = [];
    public long[] ContentReadableItems { get; set; } = [];
    public long[] ContentReadableLibraries { get; set; } = [];
    public long[] ContentReadableFiles { get; set; } = [];
    public Dictionary<long,string> ContentPosterEvidence { get; set; } = [];
    public Dictionary<long,string> ContentBackdropEvidence { get; set; } = [];
    public Dictionary<string,string> ContentSidecarEvidence { get; set; } = [];
    public HashSet<long> ContentSubtitleItems { get; set; } = [];
    public HashSet<long> ContentDanmakuItems { get; set; } = [];
    public Dictionary<long,string> ContentPersonArtworkEvidence { get; set; } = [];
    public Dictionary<long,long> ContentPersonArtworkLibraries { get; set; } = [];
    public Dictionary<long,string> ContentSpriteEvidence { get; set; } = [];
    public Dictionary<long,string> ContentTransportEvidence { get; set; } = [];
    public HashSet<long> ContentTranscodeFiles { get; set; } = [];
    public HashSet<long> ContentHlsFiles { get; set; } = [];
    /// <summary>媒体库扫描历史表。</summary>
    public DbSet<MediaScanLog> MediaScanLogs => Set<MediaScanLog>();
    /// <summary>媒体条目表。</summary>
    public DbSet<MediaItem> MediaItems => Set<MediaItem>();
    /// <summary>媒体文件表。</summary>
    // Scoped to presentation queries. Background maintenance must retain all identities.
    public bool FilterMediaDisplay { get; set; }
    // Only allowlisted read endpoints set this after verifying the active proof and owner.
    public string[] ReadableAdditionalGenerations { get; set; } = [];
    public long ReadableAdditionalOwnerId { get; set; }
    public DbSet<MediaDisplaySuppression> MediaSuppressions => Set<MediaDisplaySuppression>();
    public DbSet<MediaFile> MediaFiles => Set<MediaFile>();
    /// <summary>创作者表。</summary>
    public DbSet<MediaPerson> MediaPersons => Set<MediaPerson>();
    /// <summary>媒体条目与创作者关联表。</summary>
    public DbSet<MediaItemPerson> MediaItemPersons => Set<MediaItemPerson>();
    /// <summary>用户媒体状态表。</summary>
    public DbSet<UserMediaState> UserMediaStates => Set<UserMediaState>();
    /// <summary>用户文件级观看状态表（按文件续播）。</summary>
    public DbSet<UserMediaFileState> UserMediaFileStates => Set<UserMediaFileState>();
    /// <summary>观看会话表（一次连续观看一行，供历史与时长曲线统计）。</summary>
    public DbSet<MediaWatchSession> MediaWatchSessions => Set<MediaWatchSession>();
    /// <summary>用户播放列表表。</summary>
    public DbSet<MediaPlaylist> MediaPlaylists => Set<MediaPlaylist>();
    /// <summary>播放列表成员表。</summary>
    public DbSet<MediaPlaylistItem> MediaPlaylistItems => Set<MediaPlaylistItem>();
    /// <summary>片商表（番号域聚合维度）。</summary>
    public DbSet<MediaStudio> MediaStudios => Set<MediaStudio>();
    /// <summary>系列表（番号域聚合维度）。</summary>
    public DbSet<MediaSeries> MediaSeries => Set<MediaSeries>();
    /// <summary>关注创作者表（一人一行）。</summary>
    public DbSet<MediaFollow> MediaFollows => Set<MediaFollow>();
    /// <summary>关注更新流条目表（一人多行，首次见到的作品各一行）。</summary>
    public DbSet<MediaFollowEntry> MediaFollowEntries => Set<MediaFollowEntry>();
    /// <summary>用户自定义媒体标签表。</summary>
    public DbSet<MediaTag> MediaTags => Set<MediaTag>();
    /// <summary>媒体条目与标签的关联表。</summary>
    public DbSet<MediaItemTag> MediaItemTags => Set<MediaItemTag>();
    /// <summary>想看条目的资源下载记录表。</summary>
    public DbSet<MediaDownload> MediaDownloads => Set<MediaDownload>();

    /// <summary>RSS 订阅来源表（x_media_rss_subscriptions，0.9.4）。</summary>
    public DbSet<MediaRssSubscription> MediaRssSubscriptions => Set<MediaRssSubscription>();

    /// <summary>RSS 候选记录表（x_media_rss_candidates，0.9.4）。</summary>
    public DbSet<MediaRssCandidate> MediaRssCandidates => Set<MediaRssCandidate>();
    /// <summary>库外想看作品表（找资源 → 下载 → 入库的起点）。</summary>
    public DbSet<MediaWant> MediaWants => Set<MediaWant>();
    /// <summary>后台任务持久化记录表。</summary>
    public DbSet<BackgroundTask> BackgroundTasks => Set<BackgroundTask>();
    /// <summary>后台任务的文件级检查点明细（x_task_items）。</summary>
    public DbSet<TaskItem> TaskItems => Set<TaskItem>();
    /// <summary>定时备份计划表（x_backup_plans）。</summary>
    public DbSet<BackupPlan> BackupPlans => Set<BackupPlan>();
    /// <summary>定时 / 手动备份执行记录表（x_backup_runs）。</summary>
    public DbSet<BackupRun> BackupRuns => Set<BackupRun>();
    /// <summary>Jellyfin 客户端验证记录表（x_jellyfin_clients）。</summary>
    public DbSet<JellyfinClientRecord> JellyfinClients => Set<JellyfinClientRecord>();

    /// <summary>
    /// 配置实体到数据表的映射关系（表名、主键、唯一索引等）。
    /// 整个模型采用的是传统 TPH 之外的独立表映射，无导航属性。
    /// </summary>
    protected override void OnModelCreating(ModelBuilder b)
    {
        var prefix = _config.TablePrefix;
        b.Entity<MediaDisplaySuppression>(e =>
        {
            e.ToTable(prefix + "media_display_suppressions");
            e.HasKey(x => x.FileId);
            e.Property(x => x.FileId).ValueGeneratedNever();
            e.HasIndex(x => new { x.ItemId, x.LibraryId });
            e.HasOne<MediaFile>().WithOne().HasForeignKey<MediaDisplaySuppression>(x => x.FileId)
                .OnDelete(DeleteBehavior.Cascade);
        });
        // Presentation only: dormant reserved roots cannot expose old/imported catalog
        // records. An unreserved draft does not change visibility. Preserve full index
        // for admin reconciliation, and keep metadata-only items visible.
        b.Entity<MediaFile>().HasQueryFilter(f => (
            (f.SourceRootDraftId == null && f.SourceRootIdentity == null && f.SourceRootVersion == null &&
             f.SourceRootGeneration == null && (!FilterMediaDisplay ||
            (!MediaSuppressions.Any(s => s.FileId == f.Id && s.ItemId == f.ItemId) &&
             !MediaLibraryRootDrafts.Any(r =>
                 (r.ReservationIdentity != null || r.ReservedAt != null || r.ReservedBy != null ||
                  r.ReservationConfigurationDigest != null || r.ReservationRuntimeDigest != null ||
                  r.ReservationPrimaryIdentity != null || r.ReservationPrimaryVersion != null) &&
                 (r.Path == "/" || f.Path.ToUpper() == r.Path.ToUpper() ||
                  f.Path.ToUpper().StartsWith(r.Path.ToUpper() + "/")))))) ||
            (FilterMediaDisplay && f.SourceRootDraftId != null && f.SourceRootIdentity != null &&
             f.SourceRootVersion != null && f.SourceRootGeneration != null &&
             ReadableAdditionalGenerations.Contains(f.SourceRootGeneration) &&
             !MediaSuppressions.Any(s => s.FileId == f.Id && s.ItemId == f.ItemId) &&
             MediaRootPilots.Any(p => p.DraftId == f.SourceRootDraftId && p.OwnerId == ReadableAdditionalOwnerId && p.Enabled &&
                 p.Generation == f.SourceRootGeneration && p.CanonicalGeneration == p.Generation &&
                 p.ReservationIdentity == f.SourceRootIdentity && p.ReservationVersion == f.SourceRootVersion))) &&
            (!FilterContentDisplay ||
             !MediaItems.IgnoreQueryFilters().Any(i => i.Id == f.ItemId && ContentProtectedLibraries.Contains(i.LibraryId)) ||
             ContentReadableFiles.Contains(f.Id)));
        // Until a distinct metadata-only consumer policy exists, the ordinary
        // item projection is directory-origin only. Raw reconciliation queries
        // retain the complete index; the existing authorization rules follow.
        b.Entity<MediaItem>().HasQueryFilter(i => i.WorkOrigin == MediaWorkOrigin.Directory && (
            (i.SourceRootDraftId == null && i.SourceRootIdentity == null && i.SourceRootVersion == null &&
             i.SourceRootGeneration == null && (!i.Folded && (!FilterMediaDisplay ||
            (!MediaLibraryRootDrafts.Any(r =>
                 (r.ReservationIdentity != null || r.ReservedAt != null || r.ReservedBy != null ||
                  r.ReservationConfigurationDigest != null || r.ReservationRuntimeDigest != null ||
                  r.ReservationPrimaryIdentity != null || r.ReservationPrimaryVersion != null) &&
                 (r.Path == "/" || i.DirectoryPath.ToUpper() == r.Path.ToUpper() ||
                  i.DirectoryPath.ToUpper().StartsWith(r.Path.ToUpper() + "/"))) &&
             MediaLibraries.Any(l => l.Id == i.LibraryId &&
                 (l.Path == "/" || i.DirectoryPath == l.Path || i.DirectoryPath.StartsWith(l.Path + "/"))) &&
             (!MediaFiles.IgnoreQueryFilters().Any(f => f.ItemId == i.Id) ||
              MediaFiles.IgnoreQueryFilters().Any(f => f.ItemId == i.Id &&
                 !MediaSuppressions.Any(s => s.FileId == f.Id && s.ItemId == f.ItemId) &&
                 MediaLibraries.Any(l => l.Id == i.LibraryId &&
                     (l.Path == "/" || f.Path == l.Path || f.Path.StartsWith(l.Path + "/"))) &&
                 !MediaLibraryRootDrafts.Any(r =>
                     (r.ReservationIdentity != null || r.ReservedAt != null || r.ReservedBy != null ||
                      r.ReservationConfigurationDigest != null || r.ReservationRuntimeDigest != null ||
                      r.ReservationPrimaryIdentity != null || r.ReservationPrimaryVersion != null) &&
                     (r.Path == "/" || f.Path.ToUpper() == r.Path.ToUpper() ||
                      f.Path.ToUpper().StartsWith(r.Path.ToUpper() + "/"))))))))) ||
            (!i.Folded && FilterMediaDisplay && i.SourceRootDraftId != null && i.SourceRootIdentity != null &&
             i.SourceRootVersion != null && i.SourceRootGeneration != null &&
             ReadableAdditionalGenerations.Contains(i.SourceRootGeneration) &&
             MediaRootPilots.Any(p => p.DraftId == i.SourceRootDraftId && p.LibraryId == i.LibraryId && p.OwnerId == ReadableAdditionalOwnerId && p.Enabled &&
                 p.Generation == i.SourceRootGeneration && p.CanonicalGeneration == p.Generation &&
                 p.ReservationIdentity == i.SourceRootIdentity && p.ReservationVersion == i.SourceRootVersion) &&
             MediaFiles.IgnoreQueryFilters().Any(f => f.ItemId == i.Id && f.SourceRootDraftId == i.SourceRootDraftId &&
                 f.SourceRootIdentity == i.SourceRootIdentity && f.SourceRootVersion == i.SourceRootVersion &&
                 f.SourceRootGeneration == i.SourceRootGeneration &&
                 !MediaSuppressions.Any(s => s.FileId == f.Id && s.ItemId == i.Id)))) &&
            (!FilterContentDisplay || !ContentProtectedLibraries.Contains(i.LibraryId) || ContentReadableItems.Contains(i.Id)));
        b.Entity<User>(e =>
        {
            e.ToTable(prefix + "users");
            e.HasKey(u => u.Id);
            e.HasIndex(u => u.Username).IsUnique();
        });
        b.Entity<Storage>(e =>
        {
            e.ToTable(prefix + "storages");
            e.HasKey(s => s.Id);
        });
        b.Entity<Meta>(e =>
        {
            e.ToTable(prefix + "metas");
            e.HasKey(m => m.Id);
            e.HasIndex(m => m.Path).IsUnique();
        });
        b.Entity<SettingItem>(e =>
        {
            e.ToTable(prefix + "settings");
            e.HasKey(s => s.Key);
            e.Property(s => s.Key).HasMaxLength(256);
        });
        b.Entity<SshKey>(e =>
        {
            e.ToTable(prefix + "sshkeys");
            e.HasKey(k => k.Id);
            e.HasIndex(k => k.UserId);
        });
        b.Entity<SearchIndexEntry>(e =>
        {
            e.ToTable(prefix + "search_index");
            e.HasKey(s => s.Id);
            e.HasIndex(s => s.Name);
            e.HasIndex(s => s.Parent);
            e.HasIndex(s => s.Path).IsUnique();
        });
        b.Entity<WebAuthnCredential>(e =>
        {
            e.ToTable(prefix + "authn_credentials");
            e.HasKey(c => c.Id);
            e.HasIndex(c => c.UserId);
            // Credential ids must be unique per user so re-registering a key
            // with the same authenticator replaces rather than duplicates.
            e.HasIndex(c => new { c.UserId, c.CredentialId }).IsUnique();
        });
        b.Entity<BackgroundTask>(e =>
        {
            e.ToTable(prefix + "tasks");
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).HasMaxLength(64);
            e.Property(t => t.RecoveryState);
            e.HasIndex(t => t.Type);
            // 去重键唯一（空值在 SQLite / PostgreSQL 的唯一索引中均可重复）。
            e.HasIndex(t => t.DedupeKey).IsUnique();
        });
        b.Entity<TaskItem>(e =>
        {
            e.ToTable(prefix + "task_items");
            e.HasKey(t => t.Id);
            e.Property(t => t.TaskId).HasMaxLength(64).IsRequired();
            e.Property(t => t.RelativePath).HasMaxLength(1024).IsRequired();
            e.Property(t => t.Stage).HasMaxLength(32).IsRequired();
            e.Property(t => t.Error).HasMaxLength(2048);
            e.HasIndex(t => new { t.TaskId, t.RelativePath }).IsUnique();
        });
        b.Entity<BackupPlan>(e =>
        {
            e.ToTable(prefix + "backup_plans");
            e.HasKey(p => p.Id);
            e.Property(p => p.Name).HasMaxLength(100).IsRequired();
            e.Property(p => p.TimeZone).HasMaxLength(100).IsRequired();
            e.Property(p => p.TimeOfDay).HasMaxLength(5).IsRequired();
            e.Property(p => p.Directory).HasMaxLength(1024).IsRequired();
            e.Property(p => p.Secret).HasMaxLength(2048);
            e.Property(p => p.OffsiteDirectory).HasMaxLength(1024);
        });
        b.Entity<BackupRun>(e =>
        {
            e.ToTable(prefix + "backup_runs");
            e.HasKey(r => r.Id);
            e.Property(r => r.Trigger).HasMaxLength(16).IsRequired();
            e.Property(r => r.State).HasMaxLength(16).IsRequired();
            e.Property(r => r.ErrorCode).HasMaxLength(64);
            e.Property(r => r.Error).HasMaxLength(1000);
            e.Property(r => r.LocalFile).HasMaxLength(1024);
            e.Property(r => r.OffsiteState).HasMaxLength(16).IsRequired();
            e.Property(r => r.OffsiteFile).HasMaxLength(1024);
            e.Property(r => r.OffsiteError).HasMaxLength(1000);
            e.HasIndex(r => new { r.PlanId, r.StartedAt });
            // 同一计划同一调度时间窗只执行一次（手动执行 WindowStart 为 NULL，可重复触发）。
            e.HasIndex(r => new { r.PlanId, r.WindowStart }).IsUnique();
            e.HasOne<BackupPlan>().WithMany().HasForeignKey(r => r.PlanId).OnDelete(DeleteBehavior.Cascade);
        });
        // 媒体域映射单独归档（表名/索引/列宽集中在 Infrastructure，领域实体不沾 EF 特性）。
        MediaModelConfiguration.Apply(b, prefix);
        ResourceWorkGraphConfiguration.Apply(b, prefix);
        PrimaryMetadataConfiguration.Apply(b, prefix);
        StandaloneProviderTextReaderEvidenceConfiguration.Apply(b, prefix);
        StandalonePosterReaderEvidenceConfiguration.Apply(b, prefix);
        MediaGraphConsumerGrantConfiguration.Apply(b, prefix);
    }
}
