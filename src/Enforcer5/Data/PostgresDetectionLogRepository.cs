using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Enforcer5.Detection;
using Enforcer5.Storage;

namespace Enforcer5.Data
{
    internal sealed class PostgresDetectionLogRepository : IDetectionLogRepository
    {
        /// <summary>A decision sets the outcome of the member's detections from this long before it.</summary>
        internal static readonly TimeSpan DecisionLooksBack = TimeSpan.FromHours(24);

        /// <summary>The decisions that are an admin's own, as opposed to the bot's.</summary>
        internal static readonly string[] AdminSources = { "command", "button", "report", "app" };

        /// <summary>
        /// Whether a sign <c>x</c> says a decision about message <paramref name="messageId"/> was about abuse: it was seen on
        /// that message, or it was enough for the bot to report, delete or act. One that only added to the score, on another
        /// message, says nothing: a friendly kick four hours after a "same as newcomers" was abuse, and what it replied to
        /// bad in every group (Daniel, 2026-12-29).
        /// </summary>
        private static string SaysAbuse(string x, string messageId) =>
            $"({x}.category = 'abuse' AND ({x}.message_id = {messageId} OR {x}.mode <> 'trial' AND " +
            $"({x}.reported OR {x}.deleted OR {x}.action NOT IN ('none', 'score'))))";

        private readonly Func<PostgresDatabase> _database;

        internal PostgresDetectionLogRepository(Func<PostgresDatabase> database)
        {
            _database = database;
        }

        private PostgresDatabase Database => _database() ?? throw new InvalidOperationException("PostgreSQL is not ready.");

        private static DateTime Utc(DateTimeOffset at) => at.UtcDateTime;

        public async Task<int> WriteDetectionsAsync(IReadOnlyList<DetectionRecord> detections)
        {
            if (detections.Count == 0) return 0;
            await using var connection = await Database.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            // The lock RecordLabelAsync takes: written at the same moment, each would miss the other and the
            // decision would never be linked to the signs before it.
            await connection.ExecuteAsync(new CommandDefinition("SELECT pg_advisory_xact_lock(@Lock)",
                new { Lock = PostgresPrincipalRepository.PrincipalLock }, transaction));
            // Accounts and groups the principal flush has not written yet are skipped, as raid capture does.
            var ids = (await connection.QueryAsync<long>(new CommandDefinition(@"
WITH input AS (
    SELECT * FROM unnest(@Chats, @Users, @Signs, @Phases, @Weights, @Before, @After, @Actions, @Deleted, @Reported,
        @Modes, @MessageIds, @MessageTypes, @TextHashes, @MediaIds, @Trust, @Messages, @Since, @Evidence, @Editions, @At, @Categories,
        @Similarities, @Texts, @Details)
    AS i(chat, usr, sign, phase, weight, score_before, score_after, action, deleted, reported, mode, message_id,
        message_type, text_hash, media_unique_id, trust_level, member_messages, member_since, evidence, edition, at, category,
        similarity, message_text, detail)
)
INSERT INTO detections (group_id, account_id, sign, phase, weight, score_before, score_after, action, deleted, reported,
    mode, message_id, message_type, text_hash, media_unique_id, trust_level, member_messages, member_since, evidence,
    edition, detected_at, category, similarity, message_text, detail, label_id)
SELECT g.group_id, a.account_id, i.sign, i.phase, i.weight, i.score_before, i.score_after, i.action, i.deleted, i.reported,
    i.mode, i.message_id, i.message_type, i.text_hash, i.media_unique_id, i.trust_level, i.member_messages, i.member_since,
    CAST(i.evidence AS jsonb), i.edition, i.at, i.category, i.similarity, i.message_text, i.detail,
    -- A decision made before this was written (detections are written once a minute).
    (SELECT l.label_id FROM member_labels l
     WHERE l.group_id = g.group_id AND l.account_id = a.account_id AND l.label = 'bad'
       AND l.decided_at >= i.at AND l.decided_at < i.at + @LooksBack
     ORDER BY l.decided_at LIMIT 1)
FROM input i
JOIN telegram_chats c ON c.telegram_chat_id = i.chat
JOIN groups g ON g.chat_id = c.chat_id
LEFT JOIN telegram_accounts a ON a.telegram_user_id = i.usr
WHERE i.usr IS NULL OR a.account_id IS NOT NULL
RETURNING detection_id",
                new
                {
                    Chats = detections.Select(d => d.ChatId).ToArray(),
                    Users = detections.Select(d => d.UserId == 0 ? (long?)null : d.UserId).ToArray(),
                    Signs = detections.Select(d => d.Sign).ToArray(),
                    Phases = detections.Select(d => d.Phase).ToArray(),
                    Weights = detections.Select(d => d.Weight).ToArray(),
                    Before = detections.Select(d => d.ScoreBefore).ToArray(),
                    After = detections.Select(d => d.ScoreAfter).ToArray(),
                    Actions = detections.Select(d => d.Action).ToArray(),
                    Deleted = detections.Select(d => d.Deleted).ToArray(),
                    Reported = detections.Select(d => d.Reported).ToArray(),
                    Modes = detections.Select(d => d.Mode).ToArray(),
                    MessageIds = detections.Select(d => d.MessageId).ToArray(),
                    MessageTypes = detections.Select(d => d.MessageType).ToArray(),
                    TextHashes = detections.Select(d => d.TextHash).ToArray(),
                    MediaIds = detections.Select(d => d.MediaUniqueId).ToArray(),
                    Trust = detections.Select(d => d.TrustLevel).ToArray(),
                    Messages = detections.Select(d => d.MemberMessages).ToArray(),
                    Since = detections.Select(d => d.MemberSince?.UtcDateTime).ToArray(),
                    Evidence = detections.Select(d => d.Evidence).ToArray(),
                    Editions = detections.Select(d => d.Edition).ToArray(),
                    At = detections.Select(d => Utc(d.At)).ToArray(),
                    Categories = detections.Select(d => d.Category).ToArray(),
                    Similarities = detections.Select(d => (float?)d.Similarity).ToArray(),
                    Texts = detections.Select(d => d.Text).ToArray(),
                    Details = detections.Select(d => d.Detail).ToArray(),
                    LooksBack = DecisionLooksBack
                }, transaction))).ToArray();

            if (ids.Length > 0)
            {
                await connection.ExecuteAsync(new CommandDefinition($@"
UPDATE detections d SET outcome = CASE WHEN l.undone_at IS NOT NULL THEN 'undone' ELSE l.action END,
    decided_at = l.decided_at, decided_by_account_id = l.decided_by_account_id
FROM member_labels l
WHERE d.label_id = l.label_id AND d.detection_id = ANY(@Ids);
UPDATE member_labels SET missed = FALSE
WHERE missed AND label_id IN (SELECT label_id FROM detections WHERE detection_id = ANY(@Ids) AND label_id IS NOT NULL);
-- A sign written after the decision it came before tells what the decision was about: abuse wins, and a
-- group rule fills in what was not known. A reason that named abuse made it abuse already.
UPDATE member_labels l SET category = CASE WHEN d.abuse THEN 'abuse' ELSE COALESCE(l.category, 'group') END
FROM (SELECT x.label_id, coalesce(bool_or({SaysAbuse("x", "m.message_id")}), false) AS abuse, bool_or(x.category = 'group') AS own_rule
      FROM detections x JOIN member_labels m ON m.label_id = x.label_id
      WHERE x.detection_id = ANY(@Ids) AND x.category IS NOT NULL GROUP BY x.label_id) d
WHERE l.label_id = d.label_id AND l.category IS DISTINCT FROM 'abuse' AND (d.abuse OR d.own_rule);",
                    new { Ids = ids }, transaction));
            }
            await transaction.CommitAsync();
            return ids.Length;
        }

        public async Task<int> WriteNearMissesAsync(IReadOnlyList<NearMissRecord> nearMisses)
        {
            if (nearMisses.Count == 0) return 0;
            await using var connection = await Database.OpenConnectionAsync();
            return await connection.ExecuteAsync(@"
INSERT INTO detection_near_misses (group_id, account_id, sign, similarity, threshold, evidence, edition, detected_at)
SELECT g.group_id, a.account_id, i.sign, i.similarity, i.threshold, CAST(i.evidence AS jsonb), i.edition, i.at
FROM unnest(@Chats, @Users, @Signs, @Similarities, @Thresholds, @Evidence, @Editions, @At)
    AS i(chat, usr, sign, similarity, threshold, evidence, edition, at)
JOIN telegram_chats c ON c.telegram_chat_id = i.chat
JOIN groups g ON g.chat_id = c.chat_id
JOIN telegram_accounts a ON a.telegram_user_id = i.usr",
                new
                {
                    Chats = nearMisses.Select(n => n.ChatId).ToArray(),
                    Users = nearMisses.Select(n => n.UserId).ToArray(),
                    Signs = nearMisses.Select(n => n.Sign).ToArray(),
                    Similarities = nearMisses.Select(n => (float)Math.Clamp(n.Similarity, 0, 1)).ToArray(),
                    Thresholds = nearMisses.Select(n => (float)n.Threshold).ToArray(),
                    Evidence = nearMisses.Select(n => n.Evidence).ToArray(),
                    Editions = nearMisses.Select(n => n.Edition).ToArray(),
                    At = nearMisses.Select(n => Utc(n.At)).ToArray()
                });
        }

        private const string InGroup = @"
  AND (@ChatId IS NULL OR x.group_id = (SELECT g.group_id FROM groups g JOIN telegram_chats c ON c.chat_id = g.chat_id
                                         WHERE c.telegram_chat_id = @ChatId))";

        private sealed class SignStatRow
        {
            public string Sign { get; set; }
            public long Hits { get; set; }
            public long Members { get; set; }
            public long Groups { get; set; }
            public long Removed { get; set; }
            public long Muted { get; set; }
            public long Fined { get; set; }
            public long Undone { get; set; }
            public long NearMisses { get; set; }
        }

        public async Task<IReadOnlyList<SignStat>> SignRecordAsync(long? chatId, DateTimeOffset since)
        {
            await using var connection = await Database.OpenConnectionAsync();
            var rows = await connection.QueryAsync<SignStatRow>(@"
WITH hits AS (
    SELECT x.sign, count(*) AS hits, count(DISTINCT x.account_id) AS members, count(DISTINCT x.group_id) AS groups,
           count(DISTINCT x.account_id) FILTER (WHERE x.outcome IN ('ban', 'kick', 'tempban')) AS removed,
           count(DISTINCT x.account_id) FILTER (WHERE x.outcome IN ('mute', 'tempmute')) AS muted,
           count(DISTINCT x.account_id) FILTER (WHERE x.outcome = 'fine') AS fined,
           count(DISTINCT x.account_id) FILTER (WHERE x.outcome = 'undone') AS undone
    FROM detections x
    WHERE x.detected_at >= @Since AND x.mode IN ('live', 'observe')" + InGroup + @"
    GROUP BY x.sign),
near AS (
    SELECT x.sign, count(*) AS near_misses FROM detection_near_misses x
    WHERE x.detected_at >= @Since" + InGroup + @"
    GROUP BY x.sign)
SELECT COALESCE(h.sign, n.sign) AS Sign, COALESCE(h.hits, 0) AS Hits, COALESCE(h.members, 0) AS Members,
       COALESCE(h.groups, 0) AS Groups, COALESCE(h.removed, 0) AS Removed, COALESCE(h.muted, 0) AS Muted,
       COALESCE(h.fined, 0) AS Fined, COALESCE(h.undone, 0) AS Undone, COALESCE(n.near_misses, 0) AS NearMisses
FROM hits h FULL JOIN near n ON n.sign = h.sign
ORDER BY 2 DESC, 1", new { ChatId = chatId, Since = Utc(since) });
            return rows.Select(r => new SignStat(r.Sign, r.Hits, r.Members, r.Groups, r.Removed, r.Muted, r.Fined, r.Undone, r.NearMisses))
                .ToList();
        }

        public async Task<(long Missed, long Decisions)> MissedAsync(long? chatId, DateTimeOffset since)
        {
            await using var connection = await Database.OpenConnectionAsync();
            return await connection.QuerySingleAsync<(long, long)>(@"
SELECT count(*) FILTER (WHERE x.missed), count(*)
FROM member_labels x
WHERE x.label = 'bad' AND x.decided_at >= @Since AND x.missed IS NOT NULL
  AND x.action IN ('ban', 'tempban', 'kick', 'mute', 'tempmute', 'delete')" + InGroup,
                new { ChatId = chatId, Since = Utc(since) });
        }

        private sealed class BucketRow
        {
            public string Sign { get; set; }
            public string Kind { get; set; }
            public double From { get; set; }
            public long Count { get; set; }
            public long Bad { get; set; }
            public long Fine { get; set; }
        }

        public async Task<IReadOnlyList<SimilarityBucket>> SimilarityBucketsAsync(DateTimeOffset since)
        {
            await using var connection = await Database.OpenConnectionAsync();
            // A near miss's member was bad when an admin removed or muted them within 30 days after it.
            var rows = await connection.QueryAsync<BucketRow>(@"
WITH compared AS (
    SELECT d.sign, 'hit' AS kind, d.similarity,
           d.outcome IN ('ban', 'kick', 'tempban', 'mute', 'tempmute', 'delete', 'handled') AS bad,
           d.outcome IN ('fine', 'undone') AS fine
    FROM detections d
    WHERE d.similarity IS NOT NULL AND d.detected_at >= @Since AND d.mode IN ('live', 'observe')
    UNION ALL
    SELECT n.sign, 'near', n.similarity,
           EXISTS (SELECT 1 FROM member_labels l WHERE l.group_id = n.group_id AND l.account_id = n.account_id AND l.label = 'bad'
                     AND l.undone_at IS NULL AND l.action IN ('ban', 'kick', 'tempban', 'mute', 'tempmute', 'delete', 'handled')
                     AND l.decided_at >= n.detected_at AND l.decided_at < n.detected_at + interval '30 days'),
           EXISTS (SELECT 1 FROM member_labels l WHERE l.group_id = n.group_id AND l.account_id = n.account_id
                     AND (l.action = 'fine' OR l.undone_at IS NOT NULL)
                     AND l.decided_at >= n.detected_at AND l.decided_at < n.detected_at + interval '30 days')
    FROM detection_near_misses n
    WHERE n.detected_at >= @Since AND n.account_id IS NOT NULL)
SELECT sign AS Sign, kind AS Kind, floor(similarity * 10) / 10.0 AS ""From"", count(*) AS Count,
       count(*) FILTER (WHERE bad) AS Bad, count(*) FILTER (WHERE fine AND NOT bad) AS Fine
FROM compared GROUP BY 1, 2, 3 ORDER BY 1, 3, 2", new { Since = Utc(since) });
            return rows.Select(r => new SimilarityBucket(r.Sign, r.Kind, r.From, r.Count, r.Bad, r.Fine)).ToList();
        }

        public async Task<IReadOnlyList<MemberScores.Hit>> RecentHitsAsync(long chatId, long userId, DateTimeOffset since)
        {
            await using var connection = await Database.OpenConnectionAsync();
            var rows = await connection.QueryAsync<(string Sign, int Weight, DateTime At, long? MessageId, bool Deleted, string Detail)>(new CommandDefinition(@"
SELECT d.sign, d.weight, d.detected_at, d.message_id, d.deleted, d.detail
FROM detections d
JOIN groups g ON g.group_id = d.group_id
JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = d.account_id
WHERE c.telegram_chat_id = @ChatId AND a.telegram_user_id = @UserId AND d.detected_at >= @Since
  AND d.score_after > d.score_before
ORDER BY d.detected_at",
                new { ChatId = chatId, UserId = userId, Since = Utc(since) }));
            return rows.Select(r => new MemberScores.Hit(r.Sign, r.Weight, DateTime.SpecifyKind(r.At, DateTimeKind.Utc), r.MessageId,
                r.Detail, r.Deleted)).ToList();
        }

        public async Task<IReadOnlyList<(string Name, string Username)>> RecentMemberNamesAsync(long chatId, DateTimeOffset since, int limit)
        {
            await using var connection = await Database.OpenConnectionAsync();
            var rows = await connection.QueryAsync<(string Name, string Username)>(new CommandDefinition(@"
SELECT p.display_name, p.username
FROM group_members m
JOIN groups g ON g.group_id = m.group_id
JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = m.account_id
JOIN telegram_account_profiles p ON p.account_id = m.account_id AND p.valid_to IS NULL
WHERE c.telegram_chat_id = @ChatId AND NOT a.is_bot
  AND GREATEST(m.last_message_at, m.joined_at, m.first_seen_at) >= @Since
ORDER BY GREATEST(m.last_message_at, m.joined_at, m.first_seen_at) DESC
LIMIT @Limit", new { ChatId = chatId, Since = Utc(since), Limit = limit }));
            return rows.ToList();
        }

        public async Task<(long Members, long Actions)> ObservedAsync(long chatId)
        {
            await using var connection = await Database.OpenConnectionAsync();
            return await connection.QuerySingleAsync<(long, long)>(new CommandDefinition(@"
SELECT count(DISTINCT d.account_id) FILTER (WHERE d.reported),
       count(*) FILTER (WHERE d.deleted OR d.action IN ('warn', 'mute', 'tempmute', 'kick', 'tempban', 'ban'))
FROM detections d
JOIN groups g ON g.group_id = d.group_id
JOIN telegram_chats c ON c.chat_id = g.chat_id
WHERE c.telegram_chat_id = @ChatId AND d.mode = 'observe'", new { ChatId = chatId }));
        }

        public async Task<IReadOnlyDictionary<string, (long Hits, long Removed)>> SignStatsAsync(long chatId, IReadOnlyList<string> signs)
        {
            await using var connection = await Database.OpenConnectionAsync();
            var rows = await connection.QueryAsync<(string Sign, long Hits, long Removed)>(new CommandDefinition(@"
SELECT d.sign, count(*), count(DISTINCT d.account_id) FILTER (WHERE d.outcome IN ('ban', 'kick', 'tempban'))
FROM detections d
JOIN groups g ON g.group_id = d.group_id
JOIN telegram_chats c ON c.chat_id = g.chat_id
WHERE c.telegram_chat_id = @ChatId AND d.sign = ANY(@Signs)
GROUP BY d.sign", new { ChatId = chatId, Signs = signs.ToArray() }));
            return rows.ToDictionary(r => r.Sign, r => (r.Hits, r.Removed));
        }

        public async Task<RecordedLabel> RecordLabelAsync(LabelEvent label)
        {
            await using var connection = await Database.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await connection.ExecuteAsync(new CommandDefinition("SELECT pg_advisory_xact_lock(@Lock)",
                new { Lock = PostgresPrincipalRepository.PrincipalLock }, transaction));
            if (label.Key != null && await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                    "SELECT EXISTS (SELECT 1 FROM member_labels WHERE label_key = @Key)", new { label.Key }, transaction)))
                return null; // the other edition saw it first

            var group = await PrincipalResolver.EnsureGroupAsync(connection, transaction, label.ChatId,
                chatType: PostgresBanHistoryRepository.ChatType(label.ChatId));
            var target = await PrincipalResolver.EnsureUserAsync(connection, transaction, label.UserId);
            long? actor = null;
            if (label.ActorId.HasValue)
                actor = (await PrincipalResolver.EnsureUserAsync(connection, transaction, label.ActorId.Value)).AccountId;
            var at = Utc(label.At);
            var adminDecision = AdminSources.Contains(label.Source);
            // What it was about (step 7c): the admin's reason first, then the signs of the day before that say so (abuse
            // wins; SaysAbuse), a warn being a group's own rule; not known otherwise.
            var category = label.ReasonIsAbuse ? SignCategory.Abuse : await connection.ExecuteScalarAsync<string>(new CommandDefinition($@"
SELECT CASE
    WHEN bool_or({SaysAbuse("d", "@MessageId")}) THEN 'abuse'
    WHEN bool_or(d.category = 'group') OR @Warn THEN 'group'
END
FROM (SELECT category, message_id, mode, reported, deleted, action FROM detections
      WHERE group_id = @GroupId AND account_id = @AccountId AND detected_at > @At - @LooksBack AND detected_at <= @At
      UNION ALL SELECT NULL, NULL, NULL, NULL, NULL, NULL) d",
                new { group.GroupId, target.AccountId, At = at, LooksBack = DecisionLooksBack, Warn = label.Action is "warn" or "prewarn",
                    label.MessageId },
                transaction));

            var labelId = await connection.ExecuteScalarAsync<long>(new CommandDefinition(@"
INSERT INTO member_labels (group_id, account_id, label, action, source, decided_by_account_id, message_id, message_type,
    text_hash, media_unique_id, reason, missed, label_key, edition, decided_at, category)
VALUES (@GroupId, @AccountId, @Label, @Action, @Source, @Actor, @MessageId, @MessageType, @TextHash, @MediaUniqueId,
    @Reason,
    CASE WHEN @Label = 'bad' AND @AdminDecision THEN NOT EXISTS (
        SELECT 1 FROM detections d WHERE d.group_id = @GroupId AND d.account_id = @AccountId
          AND d.detected_at > @At - @LooksBack AND d.detected_at <= @At) END,
    @Key, @Edition, @At, @Category)
RETURNING label_id",
                new
                {
                    group.GroupId, target.AccountId, label.Label, label.Action, label.Source, Actor = actor,
                    label.MessageId, label.MessageType, label.TextHash, label.MediaUniqueId, label.Reason,
                    AdminDecision = adminDecision, label.Key, label.Edition, At = at, LooksBack = DecisionLooksBack, Category = category
                }, transaction));

            if (label.Label is "bad" or "fine")
            {
                // The member's detections from the day before it that no decision had reached yet. An admin's decision also
                // takes over those the bot's own decision reached (what Detection or raid mode did on its own): a False report
                // says the bot was wrong, a ban that it was right, which is what learning must see (Daniel, 2026-11-26).
                await connection.ExecuteAsync(new CommandDefinition(@"
UPDATE detections SET label_id = @LabelId, outcome = @Action, decided_at = @At, decided_by_account_id = @Actor
WHERE group_id = @GroupId AND account_id = @AccountId
  AND (label_id IS NULL OR (CAST(@Actor AS bigint) IS NOT NULL AND label_id IN (
      SELECT b.label_id FROM member_labels b
      WHERE b.group_id = @GroupId AND b.account_id = @AccountId AND b.decided_by_account_id IS NULL AND b.source IN ('auto', 'raid'))))
  AND detected_at > @At - @LooksBack AND detected_at <= @At",
                    new
                    {
                        LabelId = labelId, label.Action, At = at, Actor = actor, group.GroupId, target.AccountId,
                        LooksBack = DecisionLooksBack
                    },
                    transaction));
            }
            string lifted = null;
            if (label.Label == "undo" && UndoneActions(label.Action) is { } undone)
            {
                // The latest decision this takes back, and the detections it had reached. A ban the bot took on its own
                // that banned the member's file (source auto) is taken back with it: the file is lifted too. A file an
                // admin banned (source ban, report, command) stays, whoever's ban it came with.
                lifted = await connection.ExecuteScalarAsync<string>(new CommandDefinition(@"
WITH taken_back AS (
    UPDATE member_labels SET undone_at = @At, undone_by_label_id = @LabelId
    WHERE label_id = (
        SELECT label_id FROM member_labels
        WHERE group_id = @GroupId AND account_id = @AccountId AND label = 'bad' AND undone_at IS NULL
          AND action = ANY(@Undone) AND decided_at <= @At
        ORDER BY decided_at DESC, label_id DESC LIMIT 1)
    RETURNING label_id, source, media_unique_id),
undone_detections AS (
    UPDATE detections SET outcome = 'undone' WHERE label_id IN (SELECT label_id FROM taken_back))
DELETE FROM banned_media b USING taken_back t
WHERE t.source = 'auto' AND b.group_id = @GroupId AND b.source = 'auto' AND b.media_unique_id = t.media_unique_id
RETURNING b.media_unique_id",
                    new { At = at, LabelId = labelId, group.GroupId, target.AccountId, Undone = undone }, transaction));
            }
            await transaction.CommitAsync();
            return new RecordedLabel(labelId, category, lifted);
        }

        public async Task<IReadOnlyList<(string Signs, DateTimeOffset At)>> FinesAsync(long chatId, long userId, DateTimeOffset since)
        {
            await using var connection = await Database.OpenConnectionAsync();
            var rows = await connection.QueryAsync<(string Signs, DateTime At)>(new CommandDefinition(@"
SELECT l.reason, l.decided_at
FROM member_labels l
JOIN groups g ON g.group_id = l.group_id
JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = l.account_id
WHERE c.telegram_chat_id = @ChatId AND a.telegram_user_id = @UserId AND l.action = 'fine' AND l.decided_at >= @Since
ORDER BY l.decided_at", new { ChatId = chatId, UserId = userId, Since = Utc(since) }));
            return rows.Select(r => (r.Signs, new DateTimeOffset(DateTime.SpecifyKind(r.At, DateTimeKind.Utc)))).ToList();
        }

        public async Task<IReadOnlyList<(string Sign, int Count, long? MessageId, bool Deleted, string Detail)>> SignsSinceAsync(long chatId,
            long userId, DateTimeOffset since)
        {
            await using var connection = await Database.OpenConnectionAsync();
            var rows = await connection.QueryAsync<(string Sign, long Count, long? MessageId, bool? Deleted, string Detail)>(new CommandDefinition(@"
SELECT d.sign, count(*), (array_agg(d.message_id ORDER BY d.detected_at DESC) FILTER (WHERE d.message_id IS NOT NULL))[1],
       (array_agg(d.deleted ORDER BY d.detected_at DESC) FILTER (WHERE d.message_id IS NOT NULL))[1],
       (array_agg(d.detail ORDER BY d.detected_at DESC) FILTER (WHERE d.detail IS NOT NULL))[1]
FROM detections d
JOIN groups g ON g.group_id = d.group_id
JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = d.account_id
WHERE c.telegram_chat_id = @ChatId AND a.telegram_user_id = @UserId AND d.detected_at >= @Since AND d.mode = 'live'
  AND (d.score_after > d.score_before OR d.reported)
GROUP BY d.sign ORDER BY min(d.detected_at)", new { ChatId = chatId, UserId = userId, Since = Utc(since) }));
            return rows.Select(r => (r.Sign, (int)r.Count, r.MessageId, r.Deleted == true, r.Detail)).ToList();
        }

        public async Task<IReadOnlyList<SimilarSource>> SimilarSourcesAsync(long chatId, long userId, DateTimeOffset from, DateTimeOffset to)
        {
            await using var connection = await Database.OpenConnectionAsync();
            var rows = await connection.QueryAsync<(string Kind, string Ref, long ChatId, long? MessageId)>(new CommandDefinition(@"
SELECT d.evidence->>'kind', d.evidence->>'reference', (d.evidence->>'reference_chat')::bigint, max((d.evidence->>'reference_message')::bigint)
FROM detections d
JOIN groups g ON g.group_id = d.group_id
JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = d.account_id
WHERE c.telegram_chat_id = @ChatId AND a.telegram_user_id = @UserId AND d.detected_at >= @From AND d.detected_at < @To
  AND d.sign = 'similar_to_banned' AND d.mode = 'live' AND d.evidence->>'reference' IS NOT NULL AND d.evidence->>'reference_chat' IS NOT NULL
GROUP BY 1, 2, 3 ORDER BY max(d.detected_at) DESC", new { ChatId = chatId, UserId = userId, From = Utc(from), To = Utc(to) }));
            return rows.Select(r => new SimilarSource(r.Kind, r.Ref, r.ChatId, r.MessageId)).ToList();
        }

        public async Task<IReadOnlyList<FlaggedMessage>> FlaggedAsync(long chatId, long userId, DateTimeOffset from, DateTimeOffset to)
        {
            await using var connection = await Database.OpenConnectionAsync();
            var rows = await connection.QueryAsync<(string Sign, DateTime At, long? MessageId, string Text, string Detail)>(new CommandDefinition(@"
SELECT d.sign, d.detected_at, d.message_id, d.message_text, d.detail
FROM detections d
JOIN groups g ON g.group_id = d.group_id
JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = d.account_id
WHERE c.telegram_chat_id = @ChatId AND a.telegram_user_id = @UserId AND d.detected_at >= @From AND d.detected_at < @To
  AND d.message_text IS NOT NULL
ORDER BY d.detected_at
LIMIT @Limit", new { ChatId = chatId, UserId = userId, From = Utc(from), To = Utc(to), Limit = FlaggedLimit }));
            return rows.Select(r => new FlaggedMessage(r.Sign, new DateTimeOffset(DateTime.SpecifyKind(r.At, DateTimeKind.Utc)), r.MessageId,
                r.Text, r.Detail)).ToList();
        }

        public async Task<IReadOnlyList<string>> NsfwEmojiSetsAsync(long chatId, long userId, DateTimeOffset from, DateTimeOffset to)
        {
            await using var connection = await Database.OpenConnectionAsync();
            return (await connection.QueryAsync<string>(new CommandDefinition(@"
SELECT DISTINCT s.name
FROM detections d
JOIN groups g ON g.group_id = d.group_id
JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = d.account_id
CROSS JOIN LATERAL jsonb_array_elements_text(d.evidence->'sets') AS s(name)
WHERE c.telegram_chat_id = @ChatId AND a.telegram_user_id = @UserId AND d.detected_at >= @From AND d.detected_at < @To
  AND d.sign = 'image_nsfw' AND d.evidence->>'kind' = 'custom_emoji' AND jsonb_typeof(d.evidence->'sets') = 'array'",
                new { ChatId = chatId, UserId = userId, From = Utc(from), To = Utc(to) }))).ToList();
        }

        /// <summary>The most flagged messages one Show messages reads.</summary>
        internal const int FlaggedLimit = 200;

        public async Task<(long BotId, string Username)?> ViaBotSinceAsync(long chatId, long userId, DateTimeOffset since)
        {
            await using var connection = await Database.OpenConnectionAsync();
            var row = await connection.QueryFirstOrDefaultAsync<(long? BotId, string Username)>(new CommandDefinition(@"
SELECT (d.evidence->>'via_bot')::bigint, d.evidence->>'via_bot_username'
FROM detections d
JOIN groups g ON g.group_id = d.group_id
JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = d.account_id
WHERE c.telegram_chat_id = @ChatId AND a.telegram_user_id = @UserId AND d.detected_at >= @Since AND d.mode = 'live'
  AND (d.score_after > d.score_before OR d.reported) AND d.evidence->>'via_bot' IS NOT NULL
ORDER BY d.detected_at DESC LIMIT 1", new { ChatId = chatId, UserId = userId, Since = Utc(since) }));
            return row.BotId is { } id ? (id, row.Username) : null;
        }

        public async Task<long?> EditedAuthorAsync(long chatId, long messageId, DateTimeOffset since)
        {
            await using var connection = await Database.OpenConnectionAsync();
            return await connection.QueryFirstOrDefaultAsync<long?>(new CommandDefinition(@"
SELECT a.telegram_user_id
FROM detections d
JOIN groups g ON g.group_id = d.group_id
JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = d.account_id
WHERE c.telegram_chat_id = @ChatId AND d.detected_at >= @Since AND d.message_id = @MessageId
  AND d.sign IN ('edit_swap', 'edit_late')
ORDER BY d.detected_at DESC LIMIT 1", new { ChatId = chatId, MessageId = messageId, Since = Utc(since) }));
        }

        private sealed class WatchRow
        {
            public long ChatId { get; set; }
            public long UserId { get; set; }
            public long MessageId { get; set; }
            public DateTime At { get; set; }
        }

        public async Task<IReadOnlyList<(long ChatId, long UserId, long MessageId, DateTimeOffset At)>> OpenEditWatchesAsync(
            DateTimeOffset since, string edition)
        {
            await using var connection = await Database.OpenConnectionAsync();
            var rows = await connection.QueryAsync<WatchRow>(new CommandDefinition(@"
SELECT c.telegram_chat_id AS ChatId, a.telegram_user_id AS UserId, d.message_id AS MessageId, d.detected_at AS At
FROM detections d
JOIN groups g ON g.group_id = d.group_id
JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = d.account_id
WHERE d.sign IN ('edit_swap', 'edit_late') AND d.detected_at >= @Since AND d.edition = @Edition
  AND d.message_id IS NOT NULL AND d.evidence->>'watch' = 'true'
  AND NOT EXISTS (SELECT 1 FROM detections f WHERE f.group_id = d.group_id AND f.message_id = d.message_id
                  AND f.sign IN ('edit_unseen', 'edit_reported') AND f.detected_at >= d.detected_at)",
                new { Since = Utc(since), Edition = edition }));
            return rows.Select(r => (r.ChatId, r.UserId, r.MessageId, new DateTimeOffset(DateTime.SpecifyKind(r.At, DateTimeKind.Utc)))).ToList();
        }

        public async Task<IReadOnlyList<string>> MediaOfSignAsync(long chatId, long userId, string sign, DateTimeOffset from, DateTimeOffset to)
        {
            await using var connection = await Database.OpenConnectionAsync();
            return (await connection.QueryAsync<string>(new CommandDefinition(@"
SELECT DISTINCT d.media_unique_id
FROM detections d
JOIN groups g ON g.group_id = d.group_id
JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = d.account_id
WHERE c.telegram_chat_id = @ChatId AND a.telegram_user_id = @UserId AND d.sign = @Sign AND d.media_unique_id IS NOT NULL
  AND d.detected_at >= @From AND d.detected_at <= @To",
                new { ChatId = chatId, UserId = userId, Sign = sign, From = Utc(from), To = Utc(to) }))).ToList();
        }

        public async Task<(IReadOnlyList<string> Actions, bool AdminActed)> BotActionsSinceAsync(long chatId, long userId, DateTimeOffset since,
            IReadOnlyList<string> reasons = null)
        {
            await using var connection = await Database.OpenConnectionAsync();
            var rows = (await connection.QueryAsync<(string Action, bool Admin)>(new CommandDefinition(@"
SELECT l.action, l.decided_by_account_id IS NOT NULL
FROM member_labels l
JOIN groups g ON g.group_id = l.group_id
JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = l.account_id
WHERE c.telegram_chat_id = @ChatId AND a.telegram_user_id = @UserId AND l.decided_at >= @Since AND l.label = 'bad'
  AND ((l.decided_by_account_id IS NULL AND l.source IN ('auto', 'raid') AND l.undone_at IS NULL
        AND (@Reasons::text[] IS NULL OR l.reason = ANY(@Reasons))
        AND l.action IN ('ban', 'tempban', 'kick', 'mute', 'tempmute', 'warn'))
       OR (l.decided_by_account_id IS NOT NULL AND l.action IN ('ban', 'tempban', 'kick', 'mute', 'tempmute')))
ORDER BY l.decided_at, l.label_id", new { ChatId = chatId, UserId = userId, Since = Utc(since), Reasons = reasons?.ToArray() }))).ToList();
            return (rows.Where(r => !r.Admin).Select(r => r.Action).ToList(), rows.Any(r => r.Admin));
        }

        /// <summary>The decisions an undo takes back.</summary>
        internal static string[] UndoneActions(string undo) => undo switch
        {
            "unban" => new[] { "ban", "tempban", "kick" },
            "unmute" => new[] { "mute", "tempmute" },
            "unwarn" => new[] { "warn" },
            _ => null
        };
    }
}
