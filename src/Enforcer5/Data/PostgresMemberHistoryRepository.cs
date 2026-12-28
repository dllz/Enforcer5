using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Enforcer5.Storage;

namespace Enforcer5.Data
{
    /// <summary>One time someone joined the group. <see cref="AddedById"/>: who added them, or let them in through a link that asks.</summary>
    internal sealed record PastJoin(DateTime AtUtc, string Source, string LinkName, long? AddedById, string AddedByName);

    /// <summary>A name and username someone had, from when the bot first saw it.</summary>
    internal sealed record PastName(DateTime FromUtc, string Name, string Username);

    /// <summary>A member's joins of one group and their names, newest first.</summary>
    internal sealed record MemberHistory(IReadOnlyList<PastJoin> Joins, DateTime? LastLeftUtc, IReadOnlyList<PastName> Names);

    /// <summary>Reads what is stored about a member over time (/user, History; Daniel, 2026-12-22).</summary>
    internal sealed class PostgresMemberHistoryRepository
    {
        private static readonly TimeSpan SameJoin = TimeSpan.FromMinutes(2);

        private readonly Func<PostgresDatabase> _database;

        internal PostgresMemberHistoryRepository(Func<PostgresDatabase> database)
        {
            _database = database;
        }

        /// <summary>The language of the user's Telegram app when the bot last saw one, or null.</summary>
        internal async Task<string> LanguageCodeAsync(long telegramUserId)
        {
            var database = _database() ?? throw new InvalidOperationException("PostgreSQL is not ready.");
            await using var connection = await database.OpenConnectionAsync();
            return await connection.QueryFirstOrDefaultAsync<string>(@"
SELECT p.language_code FROM telegram_account_profiles p JOIN telegram_accounts a ON a.account_id = p.account_id
WHERE a.telegram_user_id = @UserId AND p.valid_to IS NULL", new { UserId = telegramUserId });
        }

        /// <summary>Whether the account is known to be a bot; false for one never seen.</summary>
        internal async Task<bool> IsBotAsync(long telegramUserId)
        {
            var database = _database() ?? throw new InvalidOperationException("PostgreSQL is not ready.");
            await using var connection = await database.OpenConnectionAsync();
            return await connection.QueryFirstOrDefaultAsync<bool>(
                "SELECT is_bot FROM telegram_accounts WHERE telegram_user_id = @UserId", new { UserId = telegramUserId });
        }

        /// <summary>
        /// Null for someone never seen in this group: their names were seen elsewhere, and are not for its admins.
        /// </summary>
        internal async Task<MemberHistory> GetAsync(long telegramChatId, long telegramUserId)
        {
            var database = _database() ?? throw new InvalidOperationException("PostgreSQL is not ready.");
            await using var connection = await database.OpenConnectionAsync();
            var member = await connection.QuerySingleOrDefaultAsync<MemberRow>(@"
SELECT m.group_id AS GroupId, m.account_id AS AccountId, m.left_at AS LeftAt
FROM group_members m JOIN groups g ON g.group_id = m.group_id JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = m.account_id
WHERE c.telegram_chat_id = @ChatId AND a.telegram_user_id = @UserId", new { ChatId = telegramChatId, UserId = telegramUserId });
            if (member == null) return null;
            var joins = await connection.QueryAsync<JoinRow>(@"
SELECT j.joined_at AS At, j.source AS Source, j.invite_link_name AS LinkName, a.telegram_user_id AS AddedById, p.display_name AS AddedByName
FROM group_joins j LEFT JOIN telegram_accounts a ON a.account_id = j.added_by_account_id
LEFT JOIN telegram_account_profiles p ON p.account_id = a.account_id AND p.valid_to IS NULL
WHERE j.group_id = @GroupId AND j.account_id = @AccountId ORDER BY j.joined_at", member);
            var names = await connection.QueryAsync<NameRow>(@"
SELECT valid_from AS At, display_name AS Name, username AS Username FROM telegram_account_profiles
WHERE account_id = @AccountId ORDER BY valid_from", member);
            return new MemberHistory(
                Joins(joins.Select(j => new PastJoin(Utc(j.At), j.Source, j.LinkName, j.AddedById, j.AddedByName))),
                member.LeftAt is { } left ? Utc(left) : null,
                Names(names.Select(n => new PastName(Utc(n.At), n.Name, n.Username))));
        }

        /// <summary>
        /// Since when <paramref name="memberId"/> is known in the group (null: not yet), and every name
        /// <paramref name="otherId"/> has had, oldest first. For a name two people share (Detection/NameSigns).
        /// </summary>
        internal async Task<(DateTime? MemberSince, IReadOnlyList<PastName> OtherNames)> SharedNameAsync(long telegramChatId,
            long memberId, long otherId)
        {
            var database = _database() ?? throw new InvalidOperationException("PostgreSQL is not ready.");
            await using var connection = await database.OpenConnectionAsync();
            var since = await connection.QuerySingleOrDefaultAsync<DateTime?>(@"
SELECT m.first_seen_at
FROM group_members m JOIN groups g ON g.group_id = m.group_id JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = m.account_id
WHERE c.telegram_chat_id = @ChatId AND a.telegram_user_id = @UserId", new { ChatId = telegramChatId, UserId = memberId });
            var names = await connection.QueryAsync<NameRow>(@"
SELECT p.valid_from AS At, p.display_name AS Name, p.username AS Username
FROM telegram_account_profiles p JOIN telegram_accounts a ON a.account_id = p.account_id
WHERE a.telegram_user_id = @UserId ORDER BY p.valid_from", new { UserId = otherId });
            return (since is { } at ? Utc(at) : null, names.Select(n => new PastName(Utc(n.At), n.Name, n.Username)).ToList());
        }

        /// <summary>
        /// Newest first, each join once: Telegram reports one both as a message and as a member update, and only the
        /// latter says how. From oldest first.
        /// </summary>
        internal static IReadOnlyList<PastJoin> Joins(IEnumerable<PastJoin> stored)
        {
            var joins = new List<PastJoin>();
            foreach (var join in stored)
            {
                if (joins.Count == 0 || join.AtUtc - joins[^1].AtUtc > SameJoin) joins.Add(join);
                else if (joins[^1].Source == "unknown") joins[^1] = join with { AtUtc = joins[^1].AtUtc };
            }
            joins.Reverse();
            return joins;
        }

        /// <summary>Newest first, without the rows where only the language changed. From oldest first.</summary>
        internal static IReadOnlyList<PastName> Names(IEnumerable<PastName> stored)
        {
            var names = new List<PastName>();
            foreach (var name in stored)
                if (names.Count == 0 || names[^1].Name != name.Name ||
                    !string.Equals(names[^1].Username, name.Username, StringComparison.OrdinalIgnoreCase)) names.Add(name);
            names.Reverse();
            return names;
        }

        private static DateTime Utc(DateTime at) => DateTime.SpecifyKind(at, DateTimeKind.Utc);

        private sealed class MemberRow
        {
            public long GroupId { get; set; }
            public long AccountId { get; set; }
            public DateTime? LeftAt { get; set; }
        }

        private sealed class JoinRow
        {
            public DateTime At { get; set; }
            public string Source { get; set; }
            public string LinkName { get; set; }
            public long? AddedById { get; set; }
            public string AddedByName { get; set; }
        }

        private sealed class NameRow
        {
            public DateTime At { get; set; }
            public string Name { get; set; }
            public string Username { get; set; }
        }
    }
}
