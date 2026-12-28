using System;

namespace Enforcer5.Storage
{
    // The PostgreSQL schema, introduced one domain at a time. Every entity here is copied
    // unchanged from the approved design on feature/postgres-migration (docs/storage-erd.md), so
    // later steps add tables beside these rather than reshaping them. Do not "simplify" a column
    // away because nothing reads it yet.

    internal sealed class UserEntity
    {
        public long UserId { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    internal sealed class TelegramAccountEntity
    {
        public long AccountId { get; set; }
        public long TelegramUserId { get; set; }
        public bool IsBot { get; set; }
        public DateTimeOffset FirstSeenAt { get; set; }
        public DateTimeOffset LastSeenAt { get; set; }
    }

    internal sealed class TelegramAccountProfileEntity
    {
        public long ProfileId { get; set; }
        public long AccountId { get; set; }
        public string DisplayName { get; set; }
        public string Username { get; set; }
        public string LanguageCode { get; set; }
        public DateTimeOffset ValidFrom { get; set; }
        public DateTimeOffset? ValidTo { get; set; }
    }

    internal sealed class UserIdentityLinkEntity
    {
        public long IdentityLinkId { get; set; }
        public long UserId { get; set; }
        public long AccountId { get; set; }
        public long? LinkedByUserId { get; set; }
        public long? UnlinkedByUserId { get; set; }
        public string Source { get; set; }
        public string Reason { get; set; }
        public DateTimeOffset LinkedAt { get; set; }
        public DateTimeOffset? UnlinkedAt { get; set; }
    }

    internal sealed class TelegramChatEntity
    {
        public long ChatId { get; set; }
        public long TelegramChatId { get; set; }
        public string ChatType { get; set; }
        public DateTimeOffset FirstSeenAt { get; set; }
        public DateTimeOffset LastSeenAt { get; set; }
    }

    internal sealed class GroupEntity
    {
        public long GroupId { get; set; }
        public long ChatId { get; set; }
        public string Title { get; set; }
        public string Username { get; set; }
        public string PublicLink { get; set; }
        public bool Active { get; set; }
        public long ObservedUserCount { get; set; }
        public DateTimeOffset? LastMessageAt { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    internal sealed class TelegramChatProfileEntity
    {
        public long ChatProfileId { get; set; }
        public long ChatId { get; set; }
        public string Title { get; set; }
        public string Username { get; set; }
        public DateTimeOffset ValidFrom { get; set; }
        public DateTimeOffset? ValidTo { get; set; }
    }

    /// <summary>
    /// One row per sanction. A new ban is a new row; lifting it sets <c>status</c> to
    /// <c>revoked</c> (an unban) or <c>completed</c> (a tempban that ran out) and fills
    /// <c>resolved_at</c>, so the rows for a group and account are its ban history.
    /// <para>
    /// <c>trigger_warning_event_id</c> is the warn that reached the group's maximum, for a max-warns
    /// ban. <c>report_id</c> is the report the sanction was taken from. <c>claimed_at</c>/<c>claimed_by</c>
    /// belong to the tempban expiry worker, which comes later; tempban expiry is still driven from Redis.
    /// </para>
    /// </summary>
    internal sealed class SanctionEntity
    {
        public long SanctionId { get; set; }
        public long GroupId { get; set; }
        public long AccountId { get; set; }
        public long? UserIdAtTime { get; set; }
        public long? ActorUserId { get; set; }
        public long? TriggerWarningEventId { get; set; }
        public long? ReportId { get; set; }
        public string Kind { get; set; }
        public string Status { get; set; }
        public string Reason { get; set; }
        public DateTimeOffset ImposedAt { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public DateTimeOffset? ResolvedAt { get; set; }
        public string Edition { get; set; }
        public DateTimeOffset? ClaimedAt { get; set; }
        public string ClaimedBy { get; set; }
        public string LegacyKey { get; set; }
    }

    /// <summary>
    /// A global ban: banned in every group Enforcer moderates, by a global admin. One row per ban;
    /// lifting it (<c>/unrekt</c>) sets <c>status</c> to <c>revoked</c> with <c>resolved_at</c> and
    /// <c>resolution_reason</c>, and at most one row per account is <c>active</c>. Since step 7 this
    /// table is what global bans run on; the old <c>globalBan:{id}</c> Redis hashes were imported
    /// once (<c>legacy_key</c>) and are no longer read or written.
    /// <para>
    /// <c>notified_at</c> is not in the approved design: when the support chat was last told that
    /// this banned account is there (Redis kept it as a <c>notified</c> field), so it is told once
    /// per ban.
    /// </para>
    /// </summary>
    internal sealed class GlobalSanctionEntity
    {
        public long GlobalSanctionId { get; set; }
        public long AccountId { get; set; }
        public long? UserIdAtTime { get; set; }
        public long? ActorUserId { get; set; }
        public string Kind { get; set; }
        public string Status { get; set; }
        public string Reason { get; set; }
        public DateTimeOffset ImposedAt { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public DateTimeOffset? ResolvedAt { get; set; }
        public string ResolutionReason { get; set; }
        public string LegacyKey { get; set; }
        public DateTimeOffset? NotifiedAt { get; set; }
    }

    /// <summary>
    /// A member's current and lifetime warn count of one type in one group: <c>standard</c>
    /// (<c>chat:{id}:warns</c> / <c>totalWarns</c>), <c>prewarning</c> (<c>prewarns</c>) or
    /// <c>media</c> (<c>mediawarn</c>).
    /// </summary>
    internal sealed class WarningBalanceEntity
    {
        public long GroupId { get; set; }
        public long UserId { get; set; }
        public string WarningType { get; set; }
        public long ActiveQuantity { get; set; }
        public long LifetimeQuantity { get; set; }
    }

    /// <summary>
    /// One change to a warn balance: <c>add</c>, <c>remove</c>, <c>reset</c> (or <c>decay</c>, which
    /// nothing makes yet), with who made it and why, and the report it was made from.
    /// </summary>
    internal sealed class WarningEventEntity
    {
        public long WarningEventId { get; set; }
        public long GroupId { get; set; }
        public long AccountId { get; set; }
        public long? UserIdAtTime { get; set; }
        public long? ActorUserId { get; set; }
        public long? ReportId { get; set; }
        public string WarningType { get; set; }
        public string Operation { get; set; }
        public long Quantity { get; set; }
        public string Reason { get; set; }
        public DateTimeOffset OccurredAt { get; set; }
        public string LegacyKey { get; set; }
    }

    /// <summary>
    /// A report made with /report, /admin or @admin: who reported whom (the target is known only
    /// when the report replied to a message), the report message and the reported message, and how
    /// it was resolved. The Telegram message ids of the copies sent to admins stay in Redis, as the
    /// approved design has it. The foreign keys to message_metadata in that design arrive with that
    /// table.
    /// </summary>
    internal sealed class ReportEntity
    {
        public long ReportId { get; set; }
        public long GroupId { get; set; }
        public long? ReporterUserId { get; set; }
        public long? ReporterAccountId { get; set; }
        public string ReporterDisplay { get; set; }
        public long? TargetUserId { get; set; }
        public long? TargetAccountId { get; set; }
        public string TargetDisplay { get; set; }
        public long? SolverUserId { get; set; }
        public string SolverDisplay { get; set; }
        public long ReportMessageId { get; set; }
        public long? TargetMessageId { get; set; }
        public string Status { get; set; }
        public string ResolutionAction { get; set; }
        public DateTimeOffset ReportedAt { get; set; }
        public DateTimeOffset? ResolvedAt { get; set; }
        public string LegacyKey { get; set; }
    }

    /// <summary>
    /// Every action an admin took from a report's buttons (delete, warn, kick, ban), several per
    /// report if need be. Not in the approved design: added in step 6 because a report is resolved
    /// only by its Solved button, and the actions taken before that would otherwise be lost (the
    /// design's single resolution_action holds one).
    /// </summary>
    internal sealed class ReportActionEntity
    {
        public long ReportActionId { get; set; }
        public long ReportId { get; set; }
        public long? ActorUserId { get; set; }
        public string Action { get; set; }
        public DateTimeOffset OccurredAt { get; set; }
    }

    // Raid building blocks (not in the approved design; added 2026-10 for raid detection and the
    // after-the-fact lookup: who joined with whom, from which link, saying what). See
    // docs/postgres-rollout.md, step 8.

    /// <summary>
    /// One member of one group as the bot has seen them: when first seen there, the latest join
    /// (how, and by whom if added), how many messages and when the first and last were. Counts start
    /// from the Redis message counter the first time a member is written, so existing members are
    /// not new. The basis of the trust levels.
    /// </summary>
    internal sealed class GroupMemberEntity
    {
        public long GroupId { get; set; }
        public long AccountId { get; set; }
        public DateTimeOffset FirstSeenAt { get; set; }
        public DateTimeOffset? JoinedAt { get; set; }
        public string JoinSource { get; set; }
        public string InviteLinkName { get; set; }
        public long? AddedByAccountId { get; set; }
        public long MessageCount { get; set; }
        public DateTimeOffset? FirstMessageAt { get; set; }
        public DateTimeOffset? LastMessageAt { get; set; }
        public DateTimeOffset? LeftAt { get; set; }
    }

    /// <summary>
    /// Every join: when, how (<c>link</c>, <c>added</c> by a member, <c>request</c> approved,
    /// <c>unknown</c> when only the service message was seen), the invite link (its name and the link
    /// itself, which belongs to the group) and who added them. Kept 180 days.
    /// </summary>
    internal sealed class GroupJoinEntity
    {
        public long JoinId { get; set; }
        public long GroupId { get; set; }
        public long AccountId { get; set; }
        public DateTimeOffset JoinedAt { get; set; }
        public string Source { get; set; }
        public string InviteLink { get; set; }
        public string InviteLinkName { get; set; }
        public long? AddedByAccountId { get; set; }
    }

    /// <summary>
    /// What a message was like, never what it said: its type, a hash of its normalised text, the
    /// id Telegram gives the same file everywhere, the script it was written in and its links. For
    /// each member's first messages, a sample after that, and everything during a raid
    /// (<c>sample_reason</c> <c>first</c>, <c>sample</c>, <c>raid</c>). Kept 30 days.
    /// </summary>
    internal sealed class MessageFingerprintEntity
    {
        public long FingerprintId { get; set; }
        public long GroupId { get; set; }
        public long AccountId { get; set; }
        public long TelegramMessageId { get; set; }
        public DateTimeOffset SentAt { get; set; }
        public string ContentType { get; set; }
        public string TextHash { get; set; }
        public string MediaUniqueId { get; set; }
        public string Script { get; set; }
        public int LinkCount { get; set; }
        public bool BareLink { get; set; }
        public string SampleReason { get; set; }
    }

    /// <summary>
    /// A group's normal, recomputed nightly from <see cref="GroupMemberEntity"/>: what an established
    /// member there looks like (messages and days, scaled to how active the group is) and how many
    /// join in a usual hour.
    /// </summary>
    internal sealed class GroupStatsEntity
    {
        public long GroupId { get; set; }
        public DateTimeOffset ComputedAt { get; set; }
        public int ActiveMembers { get; set; }
        public int MedianMessages { get; set; }
        public double MedianTenureDays { get; set; }
        public int EstablishedMessages { get; set; }
        public int EstablishedDays { get; set; }
        public double JoinsPerHour { get; set; }
    }

    /// <summary>
    /// One raid (or possible raid the admins were asked about), for telemetry and replay: how it
    /// started and ended, how bad it got, what was done and how fast. Kept 90 days.
    /// </summary>
    internal sealed class RaidIncidentEntity
    {
        public long IncidentId { get; set; }
        public string IncidentKey { get; set; }
        public long GroupId { get; set; }
        public string Edition { get; set; }
        public string Trigger { get; set; }
        public string PhaseReached { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset? ActivatedAt { get; set; }
        public DateTimeOffset? LockedAt { get; set; }
        public DateTimeOffset? EndedAt { get; set; }
        public string EndedBy { get; set; }
        public int PeakScore { get; set; }
        public string[] Reasons { get; set; }
        public int Joined { get; set; }
        public int Muted { get; set; }
        public int Banned { get; set; }
    }

    /// <summary>
    /// The timeline of a raid: joins, messages, signs, actions, 429s, at their offset from its start
    /// (negative for the joins that set it off). People are a hash that only means something within
    /// the incident (<c>actor</c>), never an account id; messages are their fingerprint, never text.
    /// </summary>
    internal sealed class RaidEventEntity
    {
        public long EventId { get; set; }
        public long IncidentId { get; set; }
        public long OffsetMs { get; set; }
        public string Kind { get; set; }
        public string Actor { get; set; }
        public string Detail { get; set; }
    }

    /// <summary>
    /// The columns of the approved <c>group_settings</c> that the automatic checks use (Detection v2
    /// step 2), with the design's types and constraints. Its other columns (welcome, reports, the
    /// private-only commands) arrive with their domains. The row's existence says the group's
    /// settings were imported from Redis; <c>version</c> goes up with every change of the group's
    /// detection settings, here or in <c>detection_policies</c> and <c>group_filters</c>.
    /// </summary>
    internal sealed class GroupSettingsEntity
    {
        public long GroupId { get; set; }
        public short MaximumWarnings { get; set; }
        public string WarningAction { get; set; }
        /// <summary>convert (prewarns become warns at the next warn) or half (two prewarns are a warn).</summary>
        public string PrewarnMode { get; set; }
        public int TempbanMinutes { get; set; }
        public int TempmuteMinutes { get; set; }
        public long Version { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }

        // The rest of the group's settings and its welcome (rollout step 15), with their own version and import
        // marker: the row itself says the detection settings were imported (step 10).
        public bool WelcomeEnabled { get; set; }
        public bool DeleteLastWelcome { get; set; }
        public bool ReportsEnabled { get; set; }
        public bool RulesPrivateOnly { get; set; }
        public bool AboutPrivateOnly { get; set; }
        public bool ModlistPrivateOnly { get; set; }
        public bool ExtraPrivateOnly { get; set; }
        public bool HelpPrivateOnly { get; set; }
        /// <summary>Enforcer's commands show in the group's / menu (Daniel, 2026-12-15); off gives the group an empty one.</summary>
        public bool CommandMenuEnabled { get; set; }
        /// <summary>People are told in private about their bans, tempbans and kicks (Daniel, 2026-12-28).</summary>
        public bool MemberNoticesEnabled { get; set; }
        public long? LogChatId { get; set; }
        public string WelcomeType { get; set; }
        public string WelcomeContent { get; set; }
        public string WelcomeMediaFileId { get; set; }
        public string WelcomeMediaFileOwnerEdition { get; set; }
        public long ConfigVersion { get; set; }
        public DateTimeOffset? ConfigImportedAt { get; set; }

        // Warn removal reasons (rollout step 17), part of the group's config: the mode as the number the menu cycles
        // through, the saved reasons (null: never edited, the language file's defaults apply), the recent ones newest first.
        public short WarnReasonMode { get; set; }
        public string[] WarnReasons { get; set; }
        public string[] RecentWarnReasons { get; set; }

        // The captcha for join requests (Daniel, 2026-12-22; Data/JoinCaptchaConfig, Joins/JoinRequests).
        public bool JoinCaptchaEnabled { get; set; }
        public string JoinCaptchaType { get; set; }
        public string JoinCaptchaLowType { get; set; }
        public int JoinCaptchaLowGames { get; set; }
        public int JoinCaptchaSkipGames { get; set; }
        public bool JoinCaptchaShowRules { get; set; }
        public bool JoinCaptchaFailDeclines { get; set; }
        /// <summary>The admins' own questions, as JSON; null for none.</summary>
        public string JoinCaptchaQuestions { get; set; }
    }

    /// <summary>A group's rules, about text, language or link (the approved design).</summary>
    internal sealed class GroupContentItemEntity
    {
        public long GroupId { get; set; }
        public string ContentType { get; set; }
        public string Content { get; set; }
    }

    /// <summary>A group's extra (#trigger): text, a file, or text with a GIF (the approved design).</summary>
    internal sealed class CustomCommandEntity
    {
        public long GroupId { get; set; }
        public string Trigger { get; set; }
        public string Content { get; set; }
        public string MediaType { get; set; }
        public string FileId { get; set; }
        public string FileOwnerEdition { get; set; }
        public string Caption { get; set; }
    }

    /// <summary>
    /// One automatic check of one group (Detection v2, docs/detection-design.md section 12): whether
    /// it is on, its action, its weight in the score, and its thresholds and lists as
    /// <c>settings</c>. Replaces the approved design's <c>group_flood_exceptions</c> and
    /// <c>group_media_policies</c> (Daniel, 2026-10-27).
    /// </summary>
    internal sealed class DetectionPolicyEntity
    {
        public long GroupId { get; set; }
        public string CheckKey { get; set; }
        public bool Enabled { get; set; }
        public string Action { get; set; }
        public short? Weight { get; set; }
        public string Settings { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    /// <summary>
    /// A rule of one group: a preset (Arabic script, right-to-left marks), a length rule (text,
    /// name), an admin's regex, or an entry of a blocklist (inline bots by username or regex,
    /// sticker packs by name). Replaces the approved design's <c>group_character_policies</c> and
    /// <c>group_length_policies</c>. <c>mode</c> trial records what a rule would do without acting.
    /// </summary>
    internal sealed class GroupFilterEntity
    {
        public long FilterId { get; set; }
        public long GroupId { get; set; }
        public string Target { get; set; }
        public string Kind { get; set; }
        public string Preset { get; set; }
        public string Pattern { get; set; }
        public int? MaxCharacters { get; set; }
        public int? MaxLines { get; set; }
        public string Action { get; set; }
        public bool Enabled { get; set; }
        public string Mode { get; set; }
        public DateTimeOffset? TrialUntil { get; set; }
        public long? CreatedByAccountId { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public long Hits { get; set; }

        /// <summary>When the admins were told the rule's trial is over (build step 7); cleared when the trial is extended.</summary>
        public DateTimeOffset? TrialNotifiedAt { get; set; }

        /// <summary>An admin's own rule: abuse (marked with /filter spam) or group, the default (step 7c).</summary>
        public string Category { get; set; }
    }

    /// <summary>
    /// A group in which this edition's bot gave its / menu an empty list, because the group turned the menu off
    /// (<c>group_settings.command_menu_enabled</c>; Helpers/CommandMenus). Telegram keeps a chat's menu until it is
    /// removed, so the row says which edition has to remove it when the group turns it back on.
    /// </summary>
    internal sealed class GroupCommandMenuEntity
    {
        public long GroupId { get; set; }
        public string Edition { get; set; }
        public DateTimeOffset HiddenAt { get; set; }
    }

    /// <summary>
    /// An admin of a group who does not want its Detection reports in private (design section 6).
    /// </summary>
    internal sealed class ReportAdminOptOutEntity
    {
        public long GroupId { get; set; }
        public long AccountId { get; set; }
        public DateTimeOffset OptedOutAt { get; set; }
    }

    /// <summary>
    /// What a group decided about a bot (Detection/BotGuard): <c>allowed</c> (an admin added or trusted it, or it
    /// was a member before the bot checks started) or <c>blocked</c> (a member added it, an admin untrusted it, or
    /// a member summoned it as a guest). A bot with no row is judged when it first posts.
    /// </summary>
    internal sealed class GroupBotEntity
    {
        public long GroupId { get; set; }
        public long AccountId { get; set; }
        public string Status { get; set; }
        public string Source { get; set; }
        public long? SetByAccountId { get; set; }
        public DateTimeOffset SetAt { get; set; }
    }

    /// <summary>
    /// A bot the bot's team decided about for every group (Detection/BotGuard, /globaltrustbot): <c>allowed</c>
    /// is left alone everywhere, as the game's bots are; <c>blocked</c> is removed from every group, whoever
    /// added or summoned it.
    /// </summary>
    /// <summary>
    /// The tempbans each edition still has to lift (rollout step 13): one row per member per group per edition, the
    /// latest tempban, by Telegram ids so it never waits for the principal rows. The expiry worker claims due rows
    /// (<see cref="ClaimedAt"/>, <see cref="ClaimedBy"/>) and deletes them once the unban went out.
    /// </summary>
    internal sealed class TempbanScheduleEntity
    {
        public string Edition { get; set; }
        public long TelegramChatId { get; set; }
        public long TelegramUserId { get; set; }
        public DateTimeOffset UntilAt { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public string Source { get; set; }
        public DateTimeOffset? ClaimedAt { get; set; }
        public string ClaimedBy { get; set; }
    }

    /// <summary>
    /// Who the bot muted in each group (rollout step 16), for /mutelist, /listmutedjoiners and /unmutenewjoiners: one row
    /// per member per group, the latest mute (<c>mute</c>, <c>tempmute</c> with <see cref="UntilAt"/>, or <c>joiner</c>
    /// from Mute On Join). By Telegram ids, as <c>tempban_schedule</c>, and shared by both editions, as the Redis keys it
    /// replaces were. Telegram enforces the mute; this is only the bot's list. <c>sanctions</c> stays the history.
    /// </summary>
    internal sealed class GroupMuteEntity
    {
        public long TelegramChatId { get; set; }
        public long TelegramUserId { get; set; }
        public string Kind { get; set; }
        public DateTimeOffset? UntilAt { get; set; }
        public DateTimeOffset MutedAt { get; set; }
        public string Source { get; set; }
    }

    /// <summary>An entitlement of a group: <c>premium</c> (the premium edition serves it), from the approved design.</summary>
    internal sealed class GroupEntitlementEntity
    {
        public long GroupId { get; set; }
        public string Entitlement { get; set; }
        public bool Enabled { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
    }

    /// <summary>A member authorized (/auth) or a moderator (/elevate by the creator) in a group, as a period.</summary>
    internal sealed class GroupRoleAssignmentEntity
    {
        public long AssignmentId { get; set; }
        public long GroupId { get; set; }
        public long UserId { get; set; }
        public string Role { get; set; }
        public DateTimeOffset AssignedAt { get; set; }
        public DateTimeOffset? RevokedAt { get; set; }
    }

    /// <summary>A member kept from elevating others (/blockelevate), as a period.</summary>
    internal sealed class GroupElevationBlockEntity
    {
        public long BlockId { get; set; }
        public long GroupId { get; set; }
        public long UserId { get; set; }
        public DateTimeOffset BlockedAt { get; set; }
        public DateTimeOffset? RevokedAt { get; set; }
    }

    /// <summary>
    /// A member's choices in a group: no @admin reports (/adminoff), may not report (/reportblock), exempt from the
    /// checks (/disablewatch), on /pingall's list (/pingme).
    /// </summary>
    internal sealed class GroupUserPreferenceEntity
    {
        public long GroupId { get; set; }
        public long UserId { get; set; }
        public bool AdminNotificationsDisabled { get; set; }
        public bool ReportsBlocked { get; set; }
        public bool WatchDisabled { get; set; }
        public bool TagAllSubscribed { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    /// <summary>A role everywhere, as a period: <c>language_admin</c> for now (developers and global admins are in code).</summary>
    internal sealed class GlobalRoleAssignmentEntity
    {
        public long AssignmentId { get; set; }
        public long UserId { get; set; }
        public string Role { get; set; }
        public DateTimeOffset AssignedAt { get; set; }
        public DateTimeOffset? RevokedAt { get; set; }
    }

    /// <summary>A group or a user the bot ignores and leaves (/bangroup), by Telegram id. Not in the approved design.</summary>
    internal sealed class BotBanEntity
    {
        public long TelegramId { get; set; }
        public DateTimeOffset BannedAt { get; set; }
        public long? BannedByAccountId { get; set; }
    }

    /// <summary>One-time imports from Redis that have run, so a restart never runs one again.</summary>
    internal sealed class StorageImportEntity
    {
        public string Name { get; set; }
        public DateTimeOffset DoneAt { get; set; }
        public string Details { get; set; }
    }

    internal sealed class GlobalBotEntity
    {
        public long AccountId { get; set; }
        public string Status { get; set; }
        public long? SetByAccountId { get; set; }
        public DateTimeOffset SetAt { get; set; }
    }

    /// <summary>
    /// Every bot added to a group or summoned into it as a guest, and every admin's trust or untrust, with who did
    /// it and whether they were an admin: who brings bots in, kept for the admins and for us.
    /// </summary>
    internal sealed class BotEventEntity
    {
        public long EventId { get; set; }
        public long GroupId { get; set; }
        public long BotAccountId { get; set; }
        public long? ActorAccountId { get; set; }
        public bool ActorWasAdmin { get; set; }
        public string Kind { get; set; }
        public string Action { get; set; }
        public string Edition { get; set; }
        public DateTimeOffset OccurredAt { get; set; }
    }

    /// <summary>
    /// Two accounts of one person in a group (Daniel, 2026-12-27): suggested to the admins, joined by one, declined ("not
    /// the same", never suggested again) or undone. One row per group and pair, for this group only:
    /// <c>user_identity_links</c> would join them everywhere, roles included. The <c>carried_</c> counts are the old
    /// account's warns added to the new one's, taken off again when it is undone.
    /// </summary>
    internal sealed class GroupAccountLinkEntity
    {
        public long LinkId { get; set; }
        public long GroupId { get; set; }
        public long OldAccountId { get; set; }
        public long NewAccountId { get; set; }
        public string Status { get; set; }
        public string Source { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public long? DecidedByAccountId { get; set; }
        public DateTimeOffset? DecidedAt { get; set; }
        public int CarriedWarns { get; set; }
        public int CarriedPrewarns { get; set; }
        public int CarriedMedia { get; set; }
    }

    /// <summary>
    /// A member an admin set back to new with /untrust (build step 7b): new in the group whatever their
    /// counts, until an admin restores them. <c>messages_at_set</c> is their message count then, so the
    /// bot can tell how much they talked since and offer to restore them.
    /// </summary>
    internal sealed class MemberTrustOverrideEntity
    {
        public long GroupId { get; set; }
        public long AccountId { get; set; }
        public long? SetByAccountId { get; set; }
        public DateTimeOffset SetAt { get; set; }
        public long MessagesAtSet { get; set; }
        public DateTimeOffset? RestorePromptedAt { get; set; }
    }

    /// <summary>
    /// A change Detection made to a group's levels from its admins' decisions (build step 7b): the
    /// established level (messages and days) or the score at which members are reported. <c>from</c> and
    /// <c>to</c> are the group's learned values, null meaning the usual one. <c>applied</c> is false for a
    /// change only proposed while the group was watching. Kept so the admins can see and undo it.
    /// </summary>
    internal sealed class DetectionAdjustmentEntity
    {
        public long AdjustmentId { get; set; }
        public long GroupId { get; set; }
        public string Kind { get; set; }
        public string Reason { get; set; }
        public int? FromValue { get; set; }
        public int? FromDays { get; set; }
        public int? ToValue { get; set; }
        public int? ToDays { get; set; }
        public long? AccountId { get; set; }
        public long? LabelId { get; set; }
        public bool Applied { get; set; }
        public DateTimeOffset? UndoneAt { get; set; }
        public long? UndoneByAccountId { get; set; }
        public string Edition { get; set; }
        public DateTimeOffset MadeAt { get; set; }
        /// <summary>Kind sign: the sign whose setting changed (Daniel, 2026-11-26).</summary>
        public string Sign { get; set; }
        /// <summary>Kind sign: the setting it replaced (JSON), what Undo puts back.</summary>
        public string FromPolicy { get; set; }
    }

    /// <summary>
    /// Content an admin said was fine in a group (False report on a Detection report; Daniel, 2026-11-26): the same file or
    /// text no longer sets <see cref="Sign"/> off there, for anyone. A file marked fine for <c>image_nsfw</c> in two groups is
    /// fine everywhere. Never the text: its hash, as in <c>detections</c>.
    /// </summary>
    internal sealed class AllowedContentEntity
    {
        public long AllowedId { get; set; }
        public long GroupId { get; set; }
        public string Sign { get; set; }
        public string TextHash { get; set; }
        public string MediaUniqueId { get; set; }
        public long? DecidedByAccountId { get; set; }
        public DateTimeOffset AllowedAt { get; set; }
    }

    /// <summary>
    /// One copy of a Detection report or a filter's end-of-trial notice, sent to an admin in private or
    /// to the group's admin chat (design section 6). A report is the group, the member and when it was
    /// opened (<c>opened_at</c>); a notice the group, the rule and when it was sent. The first decision
    /// is written on every copy, so whichever is pressed later shows it and every copy is edited to say
    /// it.
    /// </summary>
    internal sealed class ReportCopyEntity
    {
        public long CopyId { get; set; }
        public long GroupId { get; set; }
        public string Kind { get; set; }
        public long? AccountId { get; set; }
        public long? FilterId { get; set; }
        public long? AdjustmentId { get; set; }
        public DateTimeOffset OpenedAt { get; set; }
        public long ChatId { get; set; }
        public long MessageId { get; set; }
        public string Edition { get; set; }
        public DateTimeOffset SentAt { get; set; }
        public string Decision { get; set; }
        public long? DecidedByAccountId { get; set; }
        public DateTimeOffset? DecidedAt { get; set; }
    }

    /// <summary>
    /// One sign that fired for a member (Detection v2, design section 12), with the member's state at
    /// that moment and what was done, or would have been done in observe mode. The message's type, a hash of
    /// its text and the file's unique id; its text (<c>message_text</c>) only for as long as a report can show
    /// it (Daniel, 2026-11-06). <c>outcome</c> is what an admin (or
    /// the bot) then decided about the member, from <c>member_labels</c> (<c>label_id</c>): the
    /// training data.
    /// </summary>
    internal sealed class DetectionEntity
    {
        public long DetectionId { get; set; }
        public long GroupId { get; set; }
        public long? AccountId { get; set; }
        public string Sign { get; set; }
        public string Phase { get; set; }
        public int Weight { get; set; }
        public int ScoreBefore { get; set; }
        public int ScoreAfter { get; set; }
        public string Action { get; set; }
        public bool Deleted { get; set; }
        public bool Reported { get; set; }
        public string Mode { get; set; }
        public long? MessageId { get; set; }
        public string MessageType { get; set; }
        public string TextHash { get; set; }
        public string MediaUniqueId { get; set; }
        public string TrustLevel { get; set; }
        public long? MemberMessages { get; set; }
        public DateTimeOffset? MemberSince { get; set; }
        public string Evidence { get; set; }
        public string Edition { get; set; }
        public DateTimeOffset DetectedAt { get; set; }
        public string Outcome { get; set; }
        public long? LabelId { get; set; }
        public long? DecidedByAccountId { get; set; }
        public DateTimeOffset? DecidedAt { get; set; }

        /// <summary>abuse or group (step 7c): what the sign is about, as the group's settings said then.</summary>
        public string Category { get; set; }

        /// <summary>For a sign that compares (alike texts, alike names; step 13): how alike, 0 to 1.</summary>
        public float? Similarity { get; set; }

        /// <summary>
        /// The text of the message it fired on, hidden links written out (<c>Detection.FlaggedText</c>): what a report's Show
        /// messages sends. Cleared by the nightly retention once no report can show it.
        /// </summary>
        public string MessageText { get; set; }

        /// <summary>What the report said about it (the chats mentioned, the links): shown again after a restart. Cleared with the text.</summary>
        public string Detail { get; set; }
    }

    /// <summary>
    /// A decision about a member: a ban, kick, mute, warn or delete, or its undoing, with who took it
    /// and how (<c>source</c>: command, button, report, app for the Telegram app itself, auto for the
    /// bot's own checks). It is what Detection learns a group's rules from. <c>missed</c> is an
    /// admin's decision no sign fired before; <c>undone_at</c> is set when it was taken back.
    /// <c>label_key</c> makes a decision both editions saw one row.
    /// </summary>
    internal sealed class MemberLabelEntity
    {
        public long LabelId { get; set; }
        public long GroupId { get; set; }
        public long? AccountId { get; set; }
        public string Label { get; set; }
        public string Action { get; set; }
        public string Source { get; set; }
        public long? DecidedByAccountId { get; set; }
        public long? MessageId { get; set; }
        public string MessageType { get; set; }
        public string TextHash { get; set; }
        public string MediaUniqueId { get; set; }
        public string Reason { get; set; }
        public bool? Missed { get; set; }
        public DateTimeOffset? UndoneAt { get; set; }
        public long? UndoneByLabelId { get; set; }
        public string LabelKey { get; set; }
        public string Edition { get; set; }
        public DateTimeOffset DecidedAt { get; set; }

        /// <summary>
        /// abuse, group, or null when not known (step 7c): from the reason the admin gave, else the signs seen in
        /// the day before, a warn being a group rule. Only abuse says anything about trust.
        /// </summary>
        public string Category { get; set; }
    }

    /// <summary>
    /// What Detection's profile lookup (getChat on a member, design section 7, build step 11) found about an
    /// account: flags only (<c>bio_link</c>, <c>bio_mention</c>, <c>personal_channel</c>, ...), never the bio text,
    /// and the id of their personal channel. One row per account, updated at each lookup (at most daily). The
    /// account id is nullable so the row can be anonymised in place (design section 12).
    /// </summary>
    internal sealed class AccountProfileFlagsEntity
    {
        public long ProfileFlagsId { get; set; }
        public long? AccountId { get; set; }
        public string[] Flags { get; set; }
        public long? PersonalChannelId { get; set; }
        public string BioScript { get; set; }
        public DateTimeOffset CheckedAt { get; set; }
    }

    /// <summary>
    /// A public channel or group a member pointed at (their bio, personal channel, a forward, a mention or a link),
    /// as getChat showed it (build step 11): its public id and username, flags about its description, and its
    /// member count. Never its title or description text. Shared by every group; looked up at most once a day.
    /// </summary>
    internal sealed class ChannelProfileEntity
    {
        public long TelegramChatId { get; set; }
        public string ChatType { get; set; }
        public string Username { get; set; }
        public string[] Flags { get; set; }
        public int? MemberCount { get; set; }
        public long? LinkedChatId { get; set; }
        public DateTimeOffset CheckedAt { get; set; }
    }

    /// <summary>
    /// A file banned in a group (design section 3, build step 12): an admin's, by banning or kicking someone with a reply to
    /// it, with Ban on a Detection report about it, or with /block; or the bot's (<c>source</c> auto), by banning or
    /// kicking someone on its own over a message that had it, lifted again by an admin's unban of that member. Posting it again (the same <c>file_unique_id</c>)
    /// is the <c>banned_media</c> sign, which deletes it. Never the file itself. <c>pdq_hash</c> is for the near-copy
    /// check that comes with the ML step.
    /// </summary>
    internal sealed class BannedMediaEntity
    {
        public long GroupId { get; set; }
        public string MediaUniqueId { get; set; }
        public string MediaType { get; set; }
        public byte[] PdqHash { get; set; }
        public long? AddedByAccountId { get; set; }
        public string Source { get; set; }
        public DateTimeOffset AddedAt { get; set; }
    }

    /// <summary>
    /// A comparison that came close but stayed under its threshold (design section 11, build step 13): what a lower
    /// threshold would have caught, so thresholds can be replayed against the admins' decisions later. Kept apart from
    /// <c>detections</c> so it never counts as a sign (scores, reports, missed decisions, what a decision was about).
    /// Once per member, sign and day. Never the text or the name compared.
    /// </summary>
    internal sealed class DetectionNearMissEntity
    {
        public long NearMissId { get; set; }
        public long GroupId { get; set; }
        public long? AccountId { get; set; }
        public string Sign { get; set; }
        public float Similarity { get; set; }
        public float Threshold { get; set; }
        public string Evidence { get; set; }
        public string Edition { get; set; }
        public DateTimeOffset DetectedAt { get; set; }
    }

    /// <summary>
    /// What a new member looked like (design section 12, build step 14): features at joining, at their first post, and
    /// while they were new, for learning which members turn out to be spammers. One row per member and group, written
    /// while they are new (not established, approved or an admin). Never names, text or ids other than the member's own,
    /// which retention removes. <c>account_id_range</c> is the Telegram id in steps of 100 million, roughly how old the
    /// account is; <c>active_hours</c> is a bit per UTC hour they were seen in (a time-zone hint).
    /// </summary>
    internal sealed class MemberSignalEntity
    {
        public long SignalId { get; set; }
        public long GroupId { get; set; }
        public long? AccountId { get; set; }
        public int? AccountIdRange { get; set; }
        public bool? HasUsername { get; set; }
        public bool? IsPremium { get; set; }
        public string LanguageCode { get; set; }
        public string NameScript { get; set; }
        public int? NameLetters { get; set; }
        public bool? NameEmoji { get; set; }
        public bool? NameDigits { get; set; }
        public bool? NameStaffWord { get; set; }
        public bool? NameLookalikes { get; set; }
        public string[] ProfileFlags { get; set; }
        public DateTimeOffset? JoinedAt { get; set; }
        public string JoinSource { get; set; }
        public string InviteLinkName { get; set; }
        public bool? AddedByMember { get; set; }
        public bool JoinedDuringRaid { get; set; }
        public DateTimeOffset? FirstPostAt { get; set; }
        public string FirstPostType { get; set; }
        public int? FirstPostDelaySeconds { get; set; }
        public int Links { get; set; }
        public int Mentions { get; set; }
        public int Forwards { get; set; }
        public int ActiveHours { get; set; }
        public int MaxScore { get; set; }
        public DateTimeOffset FirstSeenAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    /// <summary>
    /// A public channel or group (<c>kind</c> channel, <c>value</c> its id) or a website (<c>kind</c> domain, <c>value</c>
    /// the host) a new member pointed at in a group: by their bio, personal channel, a forward, a mention or a link (build
    /// step 14). What channel and domain reputation are counted from. Retention removes the account id.
    /// </summary>
    internal sealed class MemberPointerEntity
    {
        public long PointerId { get; set; }
        public long GroupId { get; set; }
        public long? AccountId { get; set; }
        public string Kind { get; set; }
        public string Value { get; set; }
        public DateTimeOffset FirstSeenAt { get; set; }
        public DateTimeOffset LastSeenAt { get; set; }
    }

    /// <summary>
    /// How the members who pointed at a channel turned out, across groups (design section 8, build step 14), recounted
    /// each night from <c>member_pointers</c> and the decisions: members removed or muted for something other than a
    /// group's own rules (or globally banned), members found fine, and in how many groups.
    /// </summary>
    internal sealed class ChannelReputationEntity
    {
        public long ChannelId { get; set; }
        public int BadMembers { get; set; }
        public int FineMembers { get; set; }
        public int BadGroups { get; set; }
        public int Groups { get; set; }
        public DateTimeOffset LastSeenAt { get; set; }
        public DateTimeOffset ComputedAt { get; set; }
    }

    /// <summary>As <see cref="ChannelReputationEntity"/>, for a website by its host.</summary>
    internal sealed class DomainReputationEntity
    {
        public string Domain { get; set; }
        public int BadMembers { get; set; }
        public int FineMembers { get; set; }
        public int BadGroups { get; set; }
        public int Groups { get; set; }
        public DateTimeOffset LastSeenAt { get; set; }
        public DateTimeOffset ComputedAt { get; set; }
    }

    /// <summary>
    /// Data recovered for a group after a data loss (the Redis loss of 2026-08-22 to 2026-10-26, read back from the
    /// log channels), offered to its admins before anything is written (<c>Recovery/RecoveryOffers</c>). Nothing is
    /// applied until an admin taps Apply; an offer nobody answers expires and applies nothing. <c>held</c> until a dev
    /// releases the batch, then <c>released</c> until an edition in the group sends it (<c>sent</c>), then decided.
    /// <c>copies</c> are the messages it was sent as, by <c>edition</c> (the one whose buttons they carry):
    /// [{"chat": id, "message": id}].
    /// </summary>
    internal sealed class RecoveryOfferEntity
    {
        public long OfferId { get; set; }
        public long GroupId { get; set; }
        public string Batch { get; set; }
        public DateTimeOffset PeriodFrom { get; set; }
        public DateTimeOffset PeriodTo { get; set; }
        public string Status { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? ReleasedAt { get; set; }
        public DateTimeOffset? SentAt { get; set; }
        public string Edition { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public long? DecidedByAccountId { get; set; }
        public DateTimeOffset? DecidedAt { get; set; }
        public string Copies { get; set; }
    }

    /// <summary>
    /// One change of a <see cref="RecoveryOfferEntity"/> that admins can untick: a member's warns (one or more stored
    /// counts), or one setting or list entry. <c>changes</c> are the stored values it sets, each with the value the
    /// recovery started from ([{"type": "hash|set|str", "key", "field", "before", "after"}]); <c>evidence</c> the
    /// log channel posts it was read from ([{"at", "log", "post", "what"}]). <c>outcome</c> once decided:
    /// applied, partly (some values had changed meanwhile), skipped (all had), unticked or declined.
    /// </summary>
    internal sealed class RecoveryItemEntity
    {
        public long OfferId { get; set; }
        public int Position { get; set; }
        public string Kind { get; set; }
        public long? AccountId { get; set; }
        public string Changes { get; set; }
        public string Evidence { get; set; }
        public bool Selected { get; set; }
        public string Outcome { get; set; }
        public string Result { get; set; }
    }

    /// <summary>
    /// An admin's /batch (<c>Actions/Batches</c>): one command (<c>kind</c>: ban, tempban, ...) run on a list of
    /// members, one at a time, by the edition that took it. <c>status</c>: running until every item is done, then
    /// done, or stopped (the Stop button, or the admin who asked no longer an admin). At most one running per group.
    /// </summary>
    internal sealed class BatchEntity
    {
        public long BatchId { get; set; }
        public long GroupId { get; set; }
        public string Edition { get; set; }
        public string Kind { get; set; }
        public string Reason { get; set; }
        public int? DurationMinutes { get; set; }
        public string CommandText { get; set; }
        public long RequestedByAccountId { get; set; }
        public long ConfirmedByAccountId { get; set; }
        public string Status { get; set; }
        public int? ProgressMessageId { get; set; }
        public int Skipped { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
    }

    /// <summary>
    /// One member of a <see cref="BatchEntity"/>, by Telegram user id (a list may name thousands nobody has
    /// seen yet). <c>outcome</c> null until it ran: done (or queued), refused (<c>detail</c>: why Telegram said
    /// no), blocked (<c>detail</c>: the rule), nothing (nothing to do), skipped (not run: the batch stopped).
    /// </summary>
    internal sealed class BatchItemEntity
    {
        public long BatchId { get; set; }
        public int Position { get; set; }
        public long TelegramUserId { get; set; }
        public string Outcome { get; set; }
        public string Detail { get; set; }
        public DateTimeOffset? DoneAt { get; set; }

        /// <summary>Left out by the preview (an admin, or nothing to do): kept to say who, never run.</summary>
        public bool LeftOut { get; set; }
    }

    /// <summary>
    /// What the NSFW models made of one image (Daniel, 2026-11-05; <see cref="Enforcer5.Detection.Images.ImageScans"/>), by its
    /// <c>file_unique_id</c> and the models' version: the same sticker or photo is scored once for every group and both
    /// editions. Never the image. <c>kind</c> is where it was first seen: photo, sticker, thumbnail, profile_photo or channel_post.
    /// </summary>
    internal sealed class MediaScoreEntity
    {
        public string MediaUniqueId { get; set; }
        public string Model { get; set; }
        public string Kind { get; set; }
        public float Nsfw { get; set; }
        public string Part { get; set; }
        public float PartScore { get; set; }
        /// <summary>Every exposed part NudeNet scored, as JSON {part: score}; <c>part</c> is the surest of them.</summary>
        public string Parts { get; set; }
        public DateTimeOffset ScoredAt { get; set; }
    }

    /// <summary>
    /// A custom emoji the bot looked up (getCustomEmojiStickers), shared by every group and both editions: a message only
    /// carries the emoji's id, so this is how its pack is known (blocked emoji packs) and whether it was scored. The
    /// file id is not kept: it is different for each bot.
    /// </summary>
    internal sealed class CustomEmojiEntity
    {
        public string CustomEmojiId { get; set; }
        /// <summary>Lowercase, as packs are compared; null for an emoji in no pack.</summary>
        public string SetName { get; set; }
        public string FileUniqueId { get; set; }
        /// <summary>static, video or animated.</summary>
        public string Format { get; set; }
        /// <summary>Its NSFW score by <see cref="Model"/>; null while not scored.</summary>
        public float? Nsfw { get; set; }
        public string Model { get; set; }
        public DateTimeOffset SeenAt { get; set; }
    }

    /// <summary>
    /// A custom emoji pack found NSFW, in every group (Daniel, 2026-11-09): one of its emoji scored NSFW, or a dev marked it.
    /// A group with the NSFW check on bans it as soon as it is posted there, without scoring. A dev's clear keeps the row.
    /// </summary>
    internal sealed class NsfwEmojiSetEntity
    {
        public string SetName { get; set; }
        /// <summary>The emoji that flagged it; null when a dev marked it.</summary>
        public string CustomEmojiId { get; set; }
        public float? Nsfw { get; set; }
        public string Model { get; set; }
        /// <summary>auto or dev.</summary>
        public string Source { get; set; }
        public DateTimeOffset FlaggedAt { get; set; }
        public DateTimeOffset? ClearedAt { get; set; }
        public long? ClearedByAccountId { get; set; }
    }

    /// <summary>
    /// One look at a member's profile images (Daniel, 2026-11-05; <see cref="Enforcer5.Detection.NsfwSigns"/>): every profile
    /// photo and the photos of their personal channel's latest posts, when they joined or first posted in a group with the
    /// check on, or from a dev's /nsfwscan (<c>source</c> eval). The highest scores, how many images, and the one that
    /// flagged it; for the evals against <c>member_labels</c> and to look each member up once a day. Never the images.
    /// </summary>
    internal sealed class ProfileScanEntity
    {
        public long ScanId { get; set; }
        public long? GroupId { get; set; }
        public long AccountId { get; set; }
        public string Source { get; set; }
        public string Model { get; set; }
        public int Photos { get; set; }
        public int ChannelPosts { get; set; }
        public int Scored { get; set; }
        public float MaxNsfw { get; set; }
        public string MaxPart { get; set; }
        public float MaxPartScore { get; set; }
        public bool Flagged { get; set; }
        public string FlaggedMedia { get; set; }
        public DateTimeOffset ScannedAt { get; set; }
    }
}
