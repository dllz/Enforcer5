using System;
using Enforcer5.Helpers;

namespace Enforcer5.Data
{
    /// <summary>
    /// The one place that decides which store backs each repository. Commands are bound by
    /// reflection as static methods, so there is no constructor to inject through; they and the
    /// update path take their repositories from here instead. Moving a repository to another
    /// database means changing the line below and nothing else. Settable so a test can substitute
    /// a fake.
    /// </summary>
    internal static class Repositories
    {
        // The group's detection settings (PostgreSQL, cached; see Detection/DetectionSettings). The
        // Redis implementations are only read by the import (Detection/LegacySettings).
        internal static IInlineBotBlockRepository InlineBotBlocks { get; set; } =
            new PolicyInlineBotBlockRepository();

        internal static IStickerSetBlockRepository StickerSetBlocks { get; set; } =
            new PolicyStickerSetBlockRepository();

        // PostgreSQL (rollout step 12), with changes queued in Redis while it is down (Helpers/WarnStore). A member's
        // first change starts from the old Redis hashes (LegacyWarnCounts), which nothing writes any more.
        private static readonly PostgresWarnRepository WarnTable =
            new(() => Storage.PostgresStorage.Database, new LegacyWarnCounts(() => Redis.db));

        internal static IWarnRepository Warns { get; set; } =
            new WarnStore(WarnTable, () => Redis.db, Enforcer5.Helpers.BanHistory.Edition, () => Storage.PostgresStorage.Ready);

        // The mode and the saved and recent reasons are the group's config (PostgreSQL, rollout step 17, Helpers/GroupConfigs);
        // the removals waiting for a reason stay in Redis, expiring with their question.
        internal static IWarnReasonRepository WarnReasons { get; set; } =
            new WarnReasonRepository(() => Redis.db);

        internal static IChannelPostRepository ChannelPosts { get; set; } =
            new PolicyChannelPostRepository(() => Redis.db);

        // PostgreSQL (rollout step 16), shared by both editions, with changes queued in Redis while it is down
        // (Helpers/MuteStore). Each group's old Redis keys are read once, for its import (LegacyMutes).
        internal static IMuteRepository Mutes { get; set; } = new MuteStore(
            new PostgresMuteRepository(() => Storage.PostgresStorage.Database), new LegacyMutes(() => Redis.db),
            () => Redis.db, Enforcer5.Helpers.BanHistory.Edition, () => Storage.PostgresStorage.Ready);

        // PostgreSQL. Only used once PostgresStorage is ready; see Helpers/HistoryWriter.
        internal static IBanHistoryRepository BanHistory { get; set; } =
            new PostgresBanHistoryRepository(() => Storage.PostgresStorage.Database);

        internal static IWarningHistoryRepository WarningHistory { get; set; } = WarnTable;

        internal static IReportHistoryRepository ReportHistory { get; set; } =
            new PostgresReportHistoryRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL only, no Redis copy: global bans run on it. Read through Helpers/GlobalBans.
        internal static IGlobalBanRepository GlobalBans { get; set; } =
            new PostgresGlobalBanRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL. Fed by Helpers/PrincipalObserver once PostgresStorage is ready.
        internal static IPrincipalRepository Principals { get; set; } =
            new PostgresPrincipalRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL. Fed by Helpers/RaidCapture once PostgresStorage is ready.
        internal static PostgresMemberHistoryRepository MemberHistory { get; set; } =
            new(() => Storage.PostgresStorage.Database);

        // PostgreSQL. Which accounts are one person in a group (Accounts/AccountLinks).
        internal static PostgresAccountLinkRepository AccountLinks { get; set; } =
            new(() => Storage.PostgresStorage.Database);

        internal static IRaidCaptureRepository RaidCapture { get; set; } =
            new PostgresRaidCaptureRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL. What Detection learns from: detections and decisions (Detection/Decisions).
        internal static IDetectionLogRepository DetectionLog { get; set; } =
            new PostgresDetectionLogRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL. Content admins marked fine on a report (Detection/AllowedContent).
        internal static IAllowedContentRepository AllowedContent { get; set; } =
            new PostgresAllowedContentRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL. Detection reports to admins, their copies and decisions (Detection/DetectionReports).
        internal static IDetectionReportRepository DetectionReports { get; set; } =
            new PostgresDetectionReportRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL. What Detection learns a group's levels from, and members set back to new (Detection/TrustLearning).
        internal static IDetectionLearningRepository DetectionLearning { get; set; } =
            new PostgresDetectionLearningRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL. What the profile and channel lookups found: flags only (Detection/Profiles).
        internal static IProfileRepository Profiles { get; set; } =
            new PostgresProfileRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL. The files admins banned in each group (Detection/BannedMedia).
        internal static IBannedMediaRepository BannedMedia { get; set; } =
            new PostgresBannedMediaRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL. Images' NSFW scores and the looks at members' profile images (Detection/Images, NsfwSigns).
        internal static IImageScoreRepository MediaScores { get; set; } =
            new PostgresImageScoreRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL. Custom emoji looked up from Telegram and the emoji packs found NSFW, shared by every group (Detection/CustomEmojis).
        internal static ICustomEmojiRepository CustomEmoji { get; set; } =
            new PostgresCustomEmojiRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL with pgvector. Text and image vectors for similar_to_banned (Detection/SimilarToBanned, Detection/Ml).
        internal static IEmbeddingRepository Embeddings { get; set; } =
            new PostgresEmbeddingRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL. New members' features, what they pointed at, reputation, retention (Detection/MemberData, Reputation).
        internal static IDetectionDataRepository DetectionData { get; set; } =
            new PostgresDetectionDataRepository(() => Storage.PostgresStorage.Database);

        internal static IRaidTelemetryRepository RaidTelemetry { get; set; } =
            new PostgresRaidTelemetryRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL. The admin chats groups linked for their reports (Detection/AdminChats).
        internal static IAdminChatRepository AdminChats { get; set; } =
            new PostgresAdminChatRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL. Each group's bots: allowed or blocked, and who added or summoned them (Detection/BotGuard).
        internal static IGroupBotRepository GroupBots { get; set; } =
            new PostgresGroupBotRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL. Data recovered after a data loss, offered to each group's admins (Recovery/RecoveryOffers).
        internal static IRecoveryRepository Recovery { get; set; } =
            new PostgresRecoveryRepository(() => Storage.PostgresStorage.Database);

        // Redis. The stored values a recovery offer sets once admins apply it.
        internal static IRecoveryValues RecoveryValues { get; set; } = new RedisRecoveryValues(() => Redis.db);

        // PostgreSQL. The /batch runs (Actions/Batches).
        internal static IBatchRepository Batches { get; set; } =
            new PostgresBatchRepository(() => Storage.PostgresStorage.Database);

        // PostgreSQL. Each group's settings, welcome, texts and extras (rollout step 15), through Helpers/GroupConfigs.
        internal static PostgresGroupConfigRepository GroupConfigTable { get; set; } =
            new(() => Storage.PostgresStorage.Database, Enforcer5.Helpers.BanHistory.Edition);

        // PostgreSQL. Where this edition hid a group's / menu (Helpers/GroupCommandMenus).
        internal static PostgresCommandMenuRepository CommandMenus { get; set; } =
            new(() => Storage.PostgresStorage.Database, Enforcer5.Helpers.BanHistory.Edition);

        // Redis. Why a member is banned, for /status.
        internal static IBanListRepository BanList { get; set; } = new RedisBanListRepository(() => Redis.db);

        // PostgreSQL (rollout step 13), per edition, with changes queued in Redis while it is down (Helpers/TempbanStore).
        // The old Redis schedule is read once, for the import.
        internal static ITempbanRepository Tempbans { get; set; } = new TempbanStore(
            new PostgresTempbanRepository(() => Storage.PostgresStorage.Database, Enforcer5.Helpers.BanHistory.Edition),
#if PREMIUM
            new LegacyTempbans(() => Redis.db, "tempbannedPremium"),
#else
            new LegacyTempbans(() => Redis.db, "tempbanned"),
#endif
            () => Redis.db, () => Storage.PostgresStorage.Ready);

        /// <summary>
        /// Both editions' tempbans, this one's first: the inline <c>tempban</c> query shows a user theirs from
        /// either bot. Only read.
        /// </summary>
        internal static ITempbanRepository[] TempbansOfBothEditions { get; set; } =
        {
            Tempbans,
            new PostgresTempbanRepository(() => Storage.PostgresStorage.Database,
                Enforcer5.Helpers.BanHistory.Edition == "premium" ? "normal" : "premium")
        };

        /// <summary>Posts Detection deleted, for their reports (a cache, 24 hours).</summary>
        internal static IDeletedPostRepository DeletedPosts { get; set; } = new RedisDeletedPostRepository(() => Redis.db);

        // Redis, 48 hours. How each member report is going, for its private copies (Helpers/ReportStatus).
        internal static IReportStatusRepository ReportStatus { get; set; } =
            new RedisReportStatusRepository(() => Redis.db, Enforcer5.Helpers.BanHistory.Edition);

        internal static ISlowLaneRepository SlowLane { get; set; } =
            new RedisSlowLaneRepository(() => Redis.db, TimeSpan.FromHours(24));

        // Per edition: each carries out its own jobs. See Enforcement/EnforcementQueue.
        internal static IEnforcementJournal EnforcementJournal { get; set; } =
            new RedisEnforcementJournal(() => Redis.db, Enforcer5.Helpers.BanHistory.Edition);

        /// <summary>Log channel posts not yet sent (<see cref="Enforcer5.Helpers.LogQueue"/>).</summary>
        internal static ILogJournal LogJournal { get; set; } =
            new RedisLogJournal(() => Redis.db, Enforcer5.Helpers.BanHistory.Edition);
    }
}
