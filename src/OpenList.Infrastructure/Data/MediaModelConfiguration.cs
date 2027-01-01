using Microsoft.EntityFrameworkCore;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Data;

/// <summary>
/// 媒体域（<see cref="OpenList.Media"/>）的 EF Core 映射配置。
/// <para>
/// 从 <see cref="OpenListDbContext.OnModelCreating"/> 里抽出来的原因有两个：
/// 一是让上下文本身只保留「有哪些 DbSet」这一层信息，映射细节按领域归档；
/// 二是媒体域现在有独立的契约程序集（<c>OpenList.Media.Domain</c>），
/// 表名/索引/列宽这类持久化知识集中在 Infrastructure，避免领域实体被 EF 特性污染。
/// </para>
/// <para>
/// 表名沿用 <c>{prefix}media_*</c> 约定（与迁移 AddMediaSchema / AddMediaCollections 一致），
/// 表结构不因本次拆分发生任何变化。
/// </para>
/// </summary>
internal static class MediaModelConfiguration
{
    /// <summary>把媒体域的九个实体映射进模型。<paramref name="prefix"/> 为全局表前缀。</summary>
    public static void Apply(ModelBuilder b, string prefix)
    {
        MediaTextIndex.Configure(b,prefix);
        b.Entity<MediaLibrary>(e =>
        {
            e.ToTable(prefix + "media_libraries");
            e.HasKey(l => l.Id);
            e.HasIndex(l => l.Path).IsUnique();
            e.Property(l => l.RootIdentity).HasMaxLength(32).IsConcurrencyToken();
            e.HasIndex(l => l.RootIdentity).IsUnique();
            e.Property(l => l.RootVersion).IsConcurrencyToken();
            e.Ignore(l => l.ScrapeRules);
        });
        b.Entity<MediaLibraryRootDraft>(e =>
        {
            e.ToTable(prefix + "media_library_root_drafts");
            e.HasKey(r => r.Id);
            e.HasIndex(r => r.Path).IsUnique();
            e.HasIndex(r => r.LibraryId);
            e.HasOne<MediaLibrary>().WithMany().HasForeignKey(r => r.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaRootPilot>(e =>
        {
            e.ToTable(prefix + "media_root_pilots");
            e.HasKey(r => r.DraftId);
            e.Property(r => r.DraftId).ValueGeneratedNever();
            e.Property(r => r.Generation).HasMaxLength(32).IsConcurrencyToken();
            e.Property(r => r.CanonicalGeneration).HasMaxLength(32);
            e.Property(r => r.ReservationIdentity).HasMaxLength(32);
            e.Property(r => r.PrimaryIdentity).HasMaxLength(32);
            e.Property(r => r.ConfigurationDigest).HasMaxLength(64);
            e.Property(r => r.RuntimeDigest).HasMaxLength(64);
            e.Property(r => r.ContractDigest).HasMaxLength(64);
            e.HasIndex(r => r.LibraryId);
            e.HasOne<MediaLibraryRootDraft>().WithOne().HasForeignKey<MediaRootPilot>(r => r.DraftId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaRootPilotFile>(e =>
        {
            e.ToTable(prefix + "media_root_pilot_files");
            e.HasKey(r => new { r.DraftId, r.Ordinal });
            e.Property(r => r.RelativePath).HasMaxLength(8192);
            e.HasOne<MediaRootPilot>().WithMany().HasForeignKey(r => r.DraftId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaContentDraft>(e =>
        {
            e.ToTable(prefix + "media_content_drafts");
            e.HasKey(r => r.LibraryId);
            e.Property(r => r.LibraryId).ValueGeneratedNever();
            e.Property(r => r.PrimaryIdentity).HasMaxLength(32);
            e.Property(r => r.Revision).IsConcurrencyToken();
            e.HasOne<MediaLibrary>().WithOne().HasForeignKey<MediaContentDraft>(r => r.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaContentDraftRule>(e =>
        {
            e.ToTable(prefix + "media_content_draft_rules");
            e.HasKey(r => new { r.LibraryId, r.RuleKey });
            e.Property(r => r.RuleKey).HasMaxLength(64);
            e.Property(r => r.Scope).HasMaxLength(16);
            e.Property(r => r.RootIdentity).HasMaxLength(32);
            e.Property(r => r.RelativePath).HasMaxLength(8192);
            e.Property(r => r.FileGeneration).HasMaxLength(32);
            e.Property(r => r.Category).HasMaxLength(64);
            e.Property(r => r.Grade).HasMaxLength(16);
            e.Property(r => r.Visibility).HasMaxLength(16);
            e.Property(r => r.Review).HasMaxLength(16);
            e.HasIndex(r => new { r.LibraryId, r.RootDraftId, r.Scope });
            e.HasIndex(r => new { r.LibraryId, r.FileId });
            e.HasOne<MediaContentDraft>().WithMany().HasForeignKey(r => r.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaContentProjection>(e =>
        {
            e.ToTable(prefix + "media_content_projections");
            e.HasKey(r => r.LibraryId);
            e.Property(r => r.LibraryId).ValueGeneratedNever();
            e.Property(r => r.ProjectionId).HasMaxLength(32).IsConcurrencyToken();
            e.Property(r => r.Fingerprint).HasMaxLength(64);
            e.HasOne<MediaLibrary>().WithOne().HasForeignKey<MediaContentProjection>(r => r.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaContentProjectionRow>(e =>
        {
            e.ToTable(prefix + "media_content_projection_rows");
            e.HasKey(r => new { r.LibraryId, r.ItemId, r.FileId });
            e.Property(r => r.RootIdentity).HasMaxLength(32);
            e.Property(r => r.Generation).HasMaxLength(32);
            e.Property(r => r.Path).HasMaxLength(8192);
            e.Property(r => r.Category).HasMaxLength(64);
            e.Property(r => r.Grade).HasMaxLength(16);
            e.Property(r => r.Visibility).HasMaxLength(16);
            e.Property(r => r.Review).HasMaxLength(16);
            e.Property(r => r.Candidate).HasMaxLength(16);
            e.Property(r => r.Reason).HasMaxLength(32);
            e.HasIndex(r => new { r.LibraryId, r.FileId });
            e.HasOne<MediaContentProjection>().WithMany().HasForeignKey(r => r.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaContentPublication>(e =>
        {
            e.ToTable(prefix + "media_content_publications");
            e.HasKey(r => r.LibraryId);
            e.Property(r => r.LibraryId).ValueGeneratedNever();
            e.Property(r => r.PublicationId).HasMaxLength(32).IsConcurrencyToken();
            e.Property(r => r.PrimaryIdentity).HasMaxLength(32);
            e.Property(r => r.SourceProof).HasMaxLength(64);
            e.Property(r => r.EvidenceDigest).HasMaxLength(64);
            e.HasOne<MediaLibrary>().WithOne().HasForeignKey<MediaContentPublication>(r => r.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });
        // Durable guard/history deliberately do not cascade with the serving header
        // or a deleted library. A missing current record must not unlock old content.
        b.Entity<MediaContentPublicationState>(e =>
        {
            e.ToTable(prefix + "media_content_publication_states");
            e.HasKey(r => r.LibraryId);
            e.Property(r => r.LibraryId).ValueGeneratedNever();
            e.Property(r => r.PublicationId).HasMaxLength(32).IsConcurrencyToken();
            e.Property(r => r.Epoch).IsConcurrencyToken();
            e.Property(r => r.ArchiveDigest).HasMaxLength(64);
        });
        b.Entity<MediaContentPublicationHistory>(e =>
        {
            e.ToTable(prefix + "media_content_publication_histories");
            e.HasKey(r => new { r.LibraryId, r.Revision });
            e.Property(r => r.PublicationId).HasMaxLength(32);
            e.Property(r => r.PublicationDigest).HasMaxLength(64);
            e.Property(r => r.ArchiveDigest).HasMaxLength(64);
            e.HasIndex(r => r.PublicationId).IsUnique();
        });
        b.Entity<MediaContentSidecarManifest>(e =>
        {
            e.ToTable(prefix + "media_content_sidecar_manifests");
            e.HasKey(r => r.LibraryId);
            e.Property(r => r.LibraryId).ValueGeneratedNever();
            e.Property(r => r.PublicationId).HasMaxLength(32);
            e.Property(r => r.EvidenceDigest).HasMaxLength(64);
            e.Property(r => r.EvidenceJson).HasMaxLength(1048576);
            e.HasOne<MediaContentPublication>().WithOne().HasForeignKey<MediaContentSidecarManifest>(r => r.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaContentPersonArtworkManifest>(e =>
        {
            e.ToTable(prefix + "media_content_person_artwork_manifests");
            e.HasKey(r => r.LibraryId);
            e.Property(r => r.LibraryId).ValueGeneratedNever();
            e.Property(r => r.PublicationId).HasMaxLength(32);
            e.Property(r => r.EvidenceDigest).HasMaxLength(64);
            e.Property(r => r.EvidenceJson).HasMaxLength(1048576);
            e.HasOne<MediaContentPublication>().WithOne().HasForeignKey<MediaContentPersonArtworkManifest>(r => r.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaContentTransportManifest>(e =>
        {
            e.ToTable(prefix + "media_content_transport_manifests");
            e.HasKey(r => r.LibraryId);
            e.Property(r => r.LibraryId).ValueGeneratedNever();
            e.Property(r => r.PublicationId).HasMaxLength(32);
            e.Property(r => r.EvidenceDigest).HasMaxLength(64);
            e.Property(r => r.EvidenceJson).HasMaxLength(1048576);
            e.HasOne<MediaContentPublication>().WithOne().HasForeignKey<MediaContentTransportManifest>(r => r.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaContentLargePlaybackManifest>(e =>
        {
            e.ToTable(prefix + "media_content_large_playback_manifests");
            e.HasKey(r => r.LibraryId);
            e.Property(r => r.LibraryId).ValueGeneratedNever();
            e.Property(r => r.PublicationId).HasMaxLength(32);
            e.Property(r => r.EvidenceDigest).HasMaxLength(64);
            e.Property(r => r.EvidenceJson).HasMaxLength(1048576);
            e.HasOne<MediaContentPublication>().WithOne().HasForeignKey<MediaContentLargePlaybackManifest>(r => r.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaContentSpriteManifest>(e =>
        {
            e.ToTable(prefix + "media_content_sprite_manifests");
            e.HasKey(r => r.LibraryId);
            e.Property(r => r.LibraryId).ValueGeneratedNever();
            e.Property(r => r.PublicationId).HasMaxLength(32);
            e.Property(r => r.EvidenceDigest).HasMaxLength(64);
            e.Property(r => r.EvidenceJson).HasMaxLength(1048576);
            e.HasOne<MediaContentPublication>().WithOne().HasForeignKey<MediaContentSpriteManifest>(r => r.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaContentArtworkManifest>(e =>
        {
            e.ToTable(prefix + "media_content_artwork_manifests");
            e.HasKey(r => r.LibraryId);
            e.Property(r => r.LibraryId).ValueGeneratedNever();
            e.Property(r => r.PublicationId).HasMaxLength(32);
            e.Property(r => r.EvidenceDigest).HasMaxLength(64);
            e.Property(r => r.EvidenceJson).HasMaxLength(1048576);
            e.HasOne<MediaContentPublication>().WithOne().HasForeignKey<MediaContentArtworkManifest>(r => r.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaContentPublishedRow>(e =>
        {
            e.ToTable(prefix + "media_content_published_rows");
            e.HasKey(r => new { r.LibraryId, r.ItemId, r.FileId });
            e.Property(r => r.RootIdentity).HasMaxLength(32);
            e.Property(r => r.Generation).HasMaxLength(32);
            e.Property(r => r.Path).HasMaxLength(8192);
            e.Property(r => r.Audience).HasMaxLength(16);
            e.HasIndex(r => new { r.LibraryId, r.FileId });
            e.HasOne<MediaContentPublication>().WithMany().HasForeignKey(r => r.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaOperation>(e =>
        {
            e.ToTable(prefix + "media_operations");
            e.HasKey(p => p.Id);
            e.HasIndex(p => new { p.LibraryId, p.State, p.Kind });
            e.Property(p => p.State).IsConcurrencyToken();
            e.HasOne<MediaLibrary>().WithMany().HasForeignKey(p => p.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });
        // 批量整理：批次 → 分组 → 明细三级；预览只落记录，确认 / 撤销按明细状态推进。
        b.Entity<MediaOrganizeBatch>(e =>
        {
            e.ToTable(prefix + "media_organize_batches");
            e.HasKey(p => p.Id);
            e.HasIndex(p => new { p.LibraryId, p.State, p.Id });
            e.Property(p => p.Revision).IsConcurrencyToken();
            e.Property(p => p.Pattern).HasMaxLength(400);
            e.HasOne<MediaLibrary>().WithMany().HasForeignKey(p => p.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaOrganizeGroup>(e =>
        {
            e.ToTable(prefix + "media_organize_groups");
            e.HasKey(p => p.Id);
            e.HasIndex(p => new { p.BatchId, p.Ordinal });
            e.Property(p => p.Label).HasMaxLength(300);
            e.Property(p => p.Reason).HasMaxLength(64);
            e.HasOne<MediaOrganizeBatch>().WithMany().HasForeignKey(p => p.BatchId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaOrganizeItem>(e =>
        {
            e.ToTable(prefix + "media_organize_items");
            e.HasKey(p => p.Id);
            e.HasIndex(p => new { p.BatchId, p.GroupId });
            e.HasIndex(p => p.Source);
            e.Property(p => p.Role).HasMaxLength(16);
            e.Property(p => p.Storage).HasMaxLength(64);
            e.Property(p => p.StorageVersion).HasMaxLength(128);
            e.Property(p => p.Error).HasMaxLength(300);
            e.HasOne<MediaOrganizeGroup>().WithMany().HasForeignKey(p => p.GroupId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<PlaybackMarks>(e =>
        {
            e.ToTable(prefix + "media_playback_marks");
            e.HasKey(p => new { p.UserId, p.FileId });
            e.Property(p => p.Version).IsConcurrencyToken();
            e.HasOne<MediaFile>().WithMany().HasForeignKey(p => p.FileId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ExtractionIssue>(e =>
        {
            e.ToTable(prefix + "media_extraction_issues");
            e.HasKey(p => p.Id);
            e.HasIndex(p => new { p.RunId, p.Reviewed });
            e.Property(p => p.Reviewed).IsConcurrencyToken();
            e.HasOne<LibraryExtractionRun>().WithMany().HasForeignKey(p => p.RunId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<LibraryProfile>(e =>
        {
            e.ToTable(prefix + "media_library_profiles");
            e.HasKey(p => p.LibraryId);
            e.Property(p => p.Revision).IsConcurrencyToken();
            e.HasOne<MediaLibrary>().WithOne().HasForeignKey<LibraryProfile>(p => p.LibraryId)
                .OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<LibraryExtractionRun>(e =>
        {
            e.ToTable(prefix + "media_extraction_runs");
            e.Property(p => p.Version).IsConcurrencyToken();
            e.HasIndex(p => new { p.State, p.Id });
            e.HasOne<MediaLibrary>().WithMany().HasForeignKey(p => p.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<LibraryFieldChange>(e =>
        {
            e.ToTable(prefix + "media_field_changes");
            e.HasKey(p => new { p.RunId, p.ItemId, p.Key });
            e.HasOne<LibraryExtractionRun>().WithMany().HasForeignKey(p => p.RunId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<LibraryFieldValue>(e =>
        {
            e.ToTable(prefix + "media_field_values");
            e.HasKey(p => new { p.ItemId, p.Key });
            e.HasIndex(p => new { p.Key, p.Numeric });
            e.HasOne<MediaPerson>().WithMany().HasForeignKey(p => p.PersonId).OnDelete(DeleteBehavior.SetNull);
            e.Property(p => p.Value).IsConcurrencyToken();
            e.Property(p => p.Locked).IsConcurrencyToken();
            e.Property(p => p.Revision).IsConcurrencyToken();
            e.HasOne<MediaItem>().WithMany().HasForeignKey(p => p.ItemId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaScanLog>(e =>
        {
            e.ToTable(prefix + "media_scan_logs");
            e.HasKey(s => s.Id);
            e.HasIndex(s => s.LibraryId);
            e.HasIndex(s => new { s.LibraryId, s.RunId });
        });
        b.Entity<EpisodeDownload>(e =>
        {
            e.ToTable(prefix + "episode_downloads");
            e.HasIndex(x => new { x.UserId, x.RequestId }).IsUnique();
            e.HasIndex(x => new { x.LibraryId, x.ItemId, x.Season, x.Episode, x.Stage });
            e.HasIndex(x => new { x.ItemId, x.Season, x.Episode }).IsUnique().HasFilter("\"Stage\" <> 'completed'");
        });
        b.Entity<MediaDecision>(e =>
        {
            e.ToTable(prefix + "media_decisions");
            e.HasIndex(x => new { x.UserId, x.RequestId }).IsUnique();
        });
        b.Entity<MediaMaintenanceEvidence>(e =>
        {
            e.ToTable(prefix + "media_maintenance_evidence");
            e.HasOne<MediaItem>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MediaItem>(e =>
        {
            e.ToTable(prefix + "media_items", t => t.HasCheckConstraint("CK_x_media_items_work_origin_path", """("WorkOrigin" = 0 AND "DirectoryPath" IS NOT NULL) OR ("WorkOrigin" = 1 AND "DirectoryPath" IS NULL)"""));
            e.HasKey(i => i.Id);
            e.Property(i => i.WorkOrigin).HasDefaultValue(MediaWorkOrigin.Directory);
            e.HasIndex(i => i.SourceRootDraftId);
            e.Property(i => i.SourceRootIdentity).HasMaxLength(32);
            e.Property(i => i.SourceRootGeneration).HasMaxLength(32);
            e.HasIndex(i => i.LibraryId);
            e.HasIndex(i => new { i.LibraryId, i.DirectoryPath }).IsUnique();
            e.HasIndex(i => i.TmdbId);
            // 番号域：番号是主检索键，片商/系列是聚合维度（各建普通索引）。
            e.HasIndex(i => i.Code);
            e.HasIndex(i => i.StudioId);
            e.HasIndex(i => i.SeriesId);
            // 元数据来源（local/tmdb）有按值筛选的查询路径（批量刮削只挑 Pending 的库来源条目），列宽取最小够用。
            e.Property(i => i.MetadataProvider).HasMaxLength(32);
            // 番号形如 "MIDE-883"，64 足够容纳 FC2 等长编号。
            e.Property(i => i.Code).HasMaxLength(64);
            // 题材是「列在库、集合在内存」：GenresJson 是唯一映射列，
            // 实体上的 Genres 是它的强类型只读视图（NotMapped）。
            e.Ignore(i => i.Genres);
        });
        b.Entity<MediaFile>(e =>
        {
            e.ToTable(prefix + "media_files");
            e.HasKey(f => f.Id);
            e.HasIndex(f => f.SourceRootDraftId);
            e.Property(f => f.SourceRootIdentity).HasMaxLength(32);
            e.Property(f => f.SourceRootGeneration).HasMaxLength(32);
            e.HasIndex(f => f.ItemId);
            e.HasIndex(f => new { f.ItemId, f.Availability });
            e.HasIndex(f => f.Path).IsUnique();
            // 存量行在迁移时必须默认「参与刮削」，否则升级后所有文件都会被当成已关闭。
            e.Property(f => f.ScrapeEnabled).HasDefaultValue(true);
        });
        b.Entity<MediaPerson>(e =>
        {
            e.ToTable(prefix + "media_persons");
            e.HasKey(p => p.Id);
            e.HasIndex(p => p.Name);
            e.HasIndex(p => new { p.Name, p.TmdbId }).IsUnique();
        });
        b.Entity<MediaItemPerson>(e =>
        {
            e.ToTable(prefix + "media_item_persons");
            e.HasKey(r => r.Id);
            e.HasIndex(r => r.ItemId);
            e.HasIndex(r => r.PersonId);
            e.HasIndex(r => new { r.ItemId, r.PersonId, r.Role }).IsUnique();
        });
        b.Entity<UserMediaState>(e =>
        {
            e.ToTable(prefix + "user_media_states");
            e.HasKey(s => s.Id);
            e.HasIndex(s => new { s.UserId, s.ItemId }).IsUnique();
        });
        b.Entity<UserMediaFileState>(e =>
        {
            e.ToTable(prefix + "user_media_file_states");
            e.HasKey(s => s.Id);
            // 一个用户对一个文件只有一行：心跳与显式写回都走 upsert，唯一索引是幂等的唯一保证。
            e.HasIndex(s => new { s.UserId, s.FileId }).IsUnique();
            // 条目详情页要一次取全这个条目的所有文件状态。
            e.HasIndex(s => new { s.UserId, s.ItemId });
            // 音轨/字幕轨偏好是「流下标」或语言标签，64 足够（"a:2"/"zh-Hans"/"sub:ass:0"）。
            e.Property(s => s.AudioTrack).HasMaxLength(64);
            e.Property(s => s.SubtitleTrack).HasMaxLength(64);
        });
        b.Entity<MediaWatchSession>(e =>
        {
            e.ToTable(prefix + "media_watch_sessions");
            e.HasKey(s => s.Id);
            // 上报是幂等的：同一个客户端 token 反复打过来只能落到同一行。
            // 唯一索引是这条幂等的**唯一**保证 —— 没有它，两个并发心跳会各插一行，
            // 观看时长就被算了两遍。
            e.HasIndex(s => new { s.UserId, s.Token }).IsUnique();
            // 历史与逐日统计都按 (用户, 时间) 扫
            e.HasIndex(s => new { s.UserId, s.StartedAt });
            e.HasIndex(s => s.ItemId);
            e.Property(s => s.Token).HasMaxLength(64);
            e.Property(s => s.SourceRootGeneration).HasMaxLength(32);
        });
        b.Entity<MediaPlaylist>(e =>
        {
            e.ToTable(prefix + "media_playlists");
            e.HasKey(p => p.Id);
            e.HasIndex(p => p.UserId);
        });
        b.Entity<MediaPlaylistItem>(e =>
        {
            e.ToTable(prefix + "media_playlist_items");
            e.HasKey(i => i.Id);
            e.HasIndex(i => i.PlaylistId);
            // 同一个条目在一个列表里只允许出现一次；位置唯一保证重排不会撞号。
            e.HasIndex(i => new { i.PlaylistId, i.ItemId }).IsUnique();
            e.HasIndex(i => new { i.PlaylistId, i.Position }).IsUnique();
        });
        b.Entity<MediaStudio>(e =>
        {
            e.ToTable(prefix + "media_studios");
            e.HasKey(s => s.Id);
            // 名称即自然键：扫描/刮削按名取或建，唯一索引兜底防并发重复。
            e.HasIndex(s => s.Name).IsUnique();
            e.Property(s => s.Name).HasMaxLength(256);
        });
        b.Entity<MediaSeries>(e =>
        {
            e.ToTable(prefix + "media_series");
            e.HasKey(s => s.Id);
            e.HasIndex(s => s.Name).IsUnique();
            e.Property(s => s.Name).HasMaxLength(256);
        });
        b.Entity<MediaFollow>(e =>
        {
            e.ToTable(prefix + "media_follows");
            e.HasKey(f => f.Id);
            // 一个人只关注一次：重复点「关注」走幂等，不靠前端判断。
            e.HasIndex(f => f.PersonId).IsUnique();
        });
        b.Entity<MediaFollowEntry>(e =>
        {
            e.ToTable(prefix + "media_follow_entries");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.FollowId);
            // 检查任务做差集的依据：同一人物同一外部作品只落一行。
            e.HasIndex(x => new { x.PersonId, x.ExternalId }).IsUnique();
            // 更新流按「首次见到」倒序翻页。
            e.HasIndex(x => x.FirstSeenAt);
            e.Property(x => x.MediaType).HasMaxLength(16);
            e.Property(x => x.ExternalId).HasMaxLength(64);
            e.Property(x => x.Title).HasMaxLength(512);
            e.Property(x => x.ReleaseDate).HasMaxLength(32);
        });
        b.Entity<MediaTag>(e =>
        {
            e.ToTable(prefix + "media_tags");
            e.HasKey(t => t.Id);
            // 名称即自然键：建标签 / 合并目标都按名称解析，唯一索引兜底防并发重复。
            e.HasIndex(t => t.Name).IsUnique();
            e.Property(t => t.Name).HasMaxLength(128);
        });
        b.Entity<MediaItemTag>(e =>
        {
            e.ToTable(prefix + "media_item_tags");
            e.HasKey(r => r.Id);
            e.HasIndex(r => r.ItemId);
            e.HasIndex(r => r.TagId);
            // 一个条目挂同一个标签只有一行：设置标签走「差集」而不是盲目追加。
            e.HasIndex(r => new { r.ItemId, r.TagId }).IsUnique();
        });
        b.Entity<MediaDownload>(e =>
        {
            e.ToTable(prefix + "media_downloads");
            e.HasKey(d => d.Id);
            e.HasIndex(d => d.ItemId);
            e.HasIndex(d => d.WantId);
            // 轮询任务只扫「还在下载器里」的行。
            e.HasIndex(d => d.Status);
            e.Property(d => d.Tool).HasMaxLength(32);
            e.Property(d => d.TaskId).HasMaxLength(128);
            e.Property(d => d.Title).HasMaxLength(512);
        });
        b.Entity<MediaWant>(e =>
        {
            e.ToTable(prefix + "media_wants");
            e.HasKey(w => w.Id);
            // 同一部作品只想看一次：重复点「想看」幂等。
            e.HasIndex(w => new { w.MediaType, w.ExternalId }).IsUnique();
            e.HasIndex(w => w.ItemId);
            e.Property(w => w.MediaType).HasMaxLength(16);
            e.Property(w => w.ExternalId).HasMaxLength(64);
            e.Property(w => w.Title).HasMaxLength(512);
            e.Property(w => w.ReleaseDate).HasMaxLength(32);
        });
        // RSS 订阅入库（0.9.4）：来源与候选；同订阅内去重键唯一，重复拉取 / 并发检查只落一行。
        b.Entity<MediaRssSubscription>(e =>
        {
            e.ToTable(prefix + "media_rss_subscriptions");
            e.HasKey(s => s.Id);
            e.HasIndex(s => s.Url).IsUnique();
            e.HasIndex(s => s.Enabled);
            e.Property(s => s.Name).HasMaxLength(200).IsRequired();
            e.Property(s => s.Url).HasMaxLength(1024).IsRequired();
            e.Property(s => s.IncludeKeywords).HasMaxLength(2000);
            e.Property(s => s.ExcludeKeywords).HasMaxLength(2000);
            e.Property(s => s.DownloadTool).HasMaxLength(32);
            e.Property(s => s.StagingDirectory).HasMaxLength(1024);
            e.Property(s => s.Preset).HasMaxLength(16).IsRequired();
            e.Property(s => s.Pattern).HasMaxLength(400);
            e.Property(s => s.CursorKey).HasMaxLength(512);
            e.Property(s => s.LastError).HasMaxLength(500);
        });
        b.Entity<MediaRssCandidate>(e =>
        {
            e.ToTable(prefix + "media_rss_candidates");
            e.HasKey(c => c.Id);
            e.HasIndex(c => new { c.SubscriptionId, c.DedupeKey }).IsUnique();
            e.HasIndex(c => new { c.SubscriptionId, c.State });
            e.HasIndex(c => c.MediaKey);
            e.Property(c => c.EntryGuid).HasMaxLength(512);
            e.Property(c => c.DedupeKey).HasMaxLength(512).IsRequired();
            e.Property(c => c.Link).HasMaxLength(1024);
            e.Property(c => c.Title).HasMaxLength(500).IsRequired();
            e.Property(c => c.EnclosureUrl).HasMaxLength(2048);
            e.Property(c => c.TitleKey).HasMaxLength(300);
            e.Property(c => c.MediaTitle).HasMaxLength(300);
            e.Property(c => c.Version).HasMaxLength(32);
            e.Property(c => c.MediaKey).HasMaxLength(400);
            e.Property(c => c.State).HasMaxLength(32).IsRequired();
            e.Property(c => c.Reason).HasMaxLength(64);
            e.Property(c => c.Error).HasMaxLength(500);
            e.Property(c => c.DownloadTool).HasMaxLength(32);
            e.Property(c => c.StagingDirectory).HasMaxLength(1024);
            e.Property(c => c.StageDirectory).HasMaxLength(1024);
            e.Property(c => c.DownloadTaskId).HasMaxLength(128);
            e.Property(c => c.StageSignature).HasMaxLength(128);
            e.Property(c => c.ScanPurpose).HasMaxLength(16);
            e.HasOne<MediaRssSubscription>().WithMany().HasForeignKey(c => c.SubscriptionId).OnDelete(DeleteBehavior.Cascade);
        });
        // Jellyfin 客户端验证记录（0.9.3）：只供管理台留档，不参与播放 / 认证决策。
        b.Entity<JellyfinClientRecord>(e =>
        {
            e.ToTable(prefix + "jellyfin_clients");
            e.HasKey(r => r.Id);
            e.Property(r => r.Client).HasMaxLength(100).IsRequired();
            e.Property(r => r.Version).HasMaxLength(64).IsRequired();
            e.Property(r => r.Platform).HasMaxLength(120).IsRequired();
            e.Property(r => r.Device).HasMaxLength(160).IsRequired();
            e.Property(r => r.Sample).HasMaxLength(300).IsRequired();
            e.Property(r => r.ServerCommit).HasMaxLength(64).IsRequired();
            e.Property(r => r.Result).HasMaxLength(16).IsRequired();
            e.Property(r => r.Steps).HasMaxLength(4000).IsRequired();
            e.Property(r => r.Notes).HasMaxLength(2000);
        });
    }
}
