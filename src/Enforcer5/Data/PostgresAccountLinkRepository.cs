using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Enforcer5.Storage;
using Npgsql;

namespace Enforcer5.Data
{
    /// <summary>Warns an old account's join added to the new one's.</summary>
    internal sealed record CarriedWarns(long Warns, long Prewarns, long Media)
    {
        internal static readonly CarriedWarns None = new(0, 0, 0);
    }

    /// <summary>Two accounts joined in a group: <see cref="NewId"/> continues <see cref="OldId"/>. Telegram ids.</summary>
    internal sealed record AccountLink(long LinkId, long ChatId, long OldId, long NewId, CarriedWarns Carried, DateTime DecidedAtUtc);

    /// <summary>An account as seen in one group.</summary>
    internal sealed record GroupAccount(long Id, bool IsBot, DateTime FirstSeenUtc, DateTime? LastMessageUtc, bool Left, bool Banned,
        long Messages, string Name, string Username)
    {
        /// <summary>When they were last known to be active here.</summary>
        internal DateTime LastActiveUtc => LastMessageUtc ?? FirstSeenUtc;
    }

    /// <summary>An account someone who just joined may have had before, and what the names say.</summary>
    /// <param name="NameHeldFor">How long it had the name they share; zero when it is only the username.</param>
    /// <param name="NameHolders">How many accounts seen in the group had that name, the joiner left out.</param>
    internal sealed record EarlierAccount(GroupAccount Account, bool SameUsername, bool SameName, TimeSpan NameHeldFor, int NameHolders);

    /// <summary>
    /// <c>group_account_links</c>: accounts that are one person in a group (Daniel, 2026-12-27), and the questions about
    /// it the admins answered. Only facts: the rules are in <c>Accounts/</c>.
    /// </summary>
    internal sealed class PostgresAccountLinkRepository
    {
        private readonly Func<PostgresDatabase> _database;

        internal PostgresAccountLinkRepository(Func<PostgresDatabase> database)
        {
            _database = database;
        }

        private PostgresDatabase Database => _database() ?? throw new InvalidOperationException("PostgreSQL is not ready.");

        private static DateTime Utc(DateTime at) => DateTime.SpecifyKind(at, DateTimeKind.Utc);

        /// <summary>Every join standing, in every group.</summary>
        internal async Task<IReadOnlyList<AccountLink>> JoinedAsync()
        {
            await using var connection = await Database.OpenConnectionAsync();
            return (await connection.QueryAsync<LinkRow>(SelectLinks + "WHERE l.status = 'joined'")).Select(r => r.ToLink()).ToList();
        }

        private const string SelectLinks = @"
SELECT l.link_id AS LinkId, c.telegram_chat_id AS ChatId, o.telegram_user_id AS OldId, n.telegram_user_id AS NewId,
       l.carried_warns AS Warns, l.carried_prewarns AS Prewarns, l.carried_media AS Media, l.decided_at AS DecidedAt
FROM group_account_links l
JOIN groups g ON g.group_id = l.group_id JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts o ON o.account_id = l.old_account_id
JOIN telegram_accounts n ON n.account_id = l.new_account_id
";

        private const string SelectAccounts = @"
SELECT a.telegram_user_id AS Id, a.is_bot AS IsBot, m.first_seen_at AS FirstSeen, m.last_message_at AS LastMessage,
       m.left_at IS NOT NULL AS HasLeft,
       EXISTS (SELECT 1 FROM sanctions s WHERE s.group_id = m.group_id AND s.account_id = m.account_id
               AND s.kind IN ('ban', 'tempban') AND s.status IN ('active', 'due')) AS Banned,
       m.message_count AS Messages, p.display_name AS Name, p.username AS Username
FROM group_members m
JOIN groups g ON g.group_id = m.group_id JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = m.account_id
LEFT JOIN telegram_account_profiles p ON p.account_id = a.account_id AND p.valid_to IS NULL
WHERE c.telegram_chat_id = @ChatId ";

        /// <summary>The account in the group; null when never seen there.</summary>
        internal async Task<GroupAccount> AccountAsync(long chatId, long userId)
        {
            await using var connection = await Database.OpenConnectionAsync();
            var row = await connection.QuerySingleOrDefaultAsync<AccountRow>(SelectAccounts + "AND a.telegram_user_id = @UserId",
                new { ChatId = chatId, UserId = userId });
            return row?.ToAccount();
        }

        /// <summary>
        /// The accounts seen in the group that had <paramref name="username"/> or the letters of <paramref name="name"/>,
        /// most recently active first. Names are compared by their letters only, so emoji and digits do not matter.
        /// </summary>
        internal async Task<IReadOnlyList<EarlierAccount>> EarlierAsync(long chatId, long userId, string name, string username, DateTime now)
        {
            await using var connection = await Database.OpenConnectionAsync();
            var found = (await connection.QueryAsync<(long Id, bool Username, bool Name, double HeldSeconds)>(@"
WITH me AS (SELECT lower(regexp_replace(COALESCE(@Name, ''), '[^[:alpha:]]', '', 'g')) AS letters)
SELECT a.telegram_user_id,
       COALESCE(bool_or(lower(p.username) = lower(@Username)), false),
       COALESCE(bool_or(x.same), false),
       COALESCE(sum(EXTRACT(epoch FROM COALESCE(p.valid_to, @Now) - p.valid_from)) FILTER (WHERE x.same), 0)::float8
FROM group_members m
JOIN groups g ON g.group_id = m.group_id JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = m.account_id
JOIN telegram_account_profiles p ON p.account_id = a.account_id
CROSS JOIN me
CROSS JOIN LATERAL (SELECT length(me.letters) >= 3
    AND lower(regexp_replace(p.display_name, '[^[:alpha:]]', '', 'g')) = me.letters AS same) x
WHERE c.telegram_chat_id = @ChatId AND a.telegram_user_id <> @UserId AND NOT a.is_bot
  AND (lower(p.username) = lower(@Username) OR x.same)
GROUP BY a.telegram_user_id",
                new { ChatId = chatId, UserId = userId, Name = name, Username = username, Now = now })).ToList();
            if (found.Count == 0) return Array.Empty<EarlierAccount>();
            var holders = found.Count(f => f.Name);
            var accounts = (await connection.QueryAsync<AccountRow>(SelectAccounts + "AND a.telegram_user_id = ANY(@Ids)",
                new { ChatId = chatId, Ids = found.Select(f => f.Id).ToArray() })).ToDictionary(a => a.Id);
            return found.Where(f => accounts.ContainsKey(f.Id))
                .Select(f => new EarlierAccount(accounts[f.Id].ToAccount(), f.Username, f.Name, TimeSpan.FromSeconds(Math.Max(0, f.HeldSeconds)), holders))
                .OrderByDescending(e => e.Account.LastActiveUtc).ToList();
        }

        /// <summary>
        /// Records that the admins are asked about the pair. False when they were before, in either direction, or either
        /// account is joined already: so each pair is asked about once, whichever edition gets there first.
        /// </summary>
        internal async Task<bool> SuggestAsync(long chatId, long oldId, long newId, DateTime at)
        {
            await using var connection = await Database.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var (group, old, @new) = await ResolveAsync(connection, transaction, chatId, oldId, newId);
            var inserted = await connection.ExecuteAsync(new CommandDefinition(@"
INSERT INTO group_account_links (group_id, old_account_id, new_account_id, status, source, created_at)
SELECT @Group, @Old, @New, 'suggested', 'suggestion', @At
WHERE NOT EXISTS (SELECT 1 FROM group_account_links WHERE group_id = @Group
    AND (old_account_id = @New AND new_account_id = @Old OR status = 'joined' AND (new_account_id = @New OR old_account_id = @Old)))
ON CONFLICT (group_id, old_account_id, new_account_id) DO NOTHING",
                new { Group = group, Old = old, New = @new, At = at }, transaction));
            await transaction.CommitAsync();
            return inserted == 1;
        }

        /// <summary>The admins said they are not the same person. A standing join is left alone.</summary>
        internal async Task DeclineAsync(long chatId, long oldId, long newId, long by, DateTime at)
        {
            await using var connection = await Database.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var (group, old, @new) = await ResolveAsync(connection, transaction, chatId, oldId, newId);
            var actor = await AccountIdAsync(connection, transaction, by);
            await connection.ExecuteAsync(new CommandDefinition(@"
UPDATE group_account_links SET status = 'declined', decided_by_account_id = @By, decided_at = @At
WHERE group_id = @Group AND old_account_id = @Old AND new_account_id = @New AND status <> 'joined'",
                new { Group = group, Old = old, New = @new, By = actor, At = at }, transaction));
            await transaction.CommitAsync();
        }

        /// <summary>
        /// Joins them. Null when either is joined to another account already, or the old one continues the new one
        /// through others (a circle).
        /// </summary>
        internal async Task<AccountLink> JoinAsync(long chatId, long oldId, long newId, string source, CarriedWarns carried, long by, DateTime at)
        {
            await using var connection = await Database.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var (group, old, @new) = await ResolveAsync(connection, transaction, chatId, oldId, newId);
            // One join at a time in a group, so the check for a circle holds.
            await connection.ExecuteAsync(new CommandDefinition("SELECT pg_advisory_xact_lock(hashtext('account_links'), hashtext(@Group::text))",
                new { Group = group }, transaction));
            var circle = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(@"
WITH RECURSIVE earlier(id) AS (
    SELECT @Old::bigint
    UNION
    SELECT l.old_account_id FROM group_account_links l JOIN earlier e ON l.new_account_id = e.id
    WHERE l.group_id = @Group AND l.status = 'joined')
SELECT EXISTS (SELECT 1 FROM earlier WHERE id = @New)", new { Group = group, Old = old, New = @new }, transaction));
            if (circle) return null;
            var actor = await AccountIdAsync(connection, transaction, by);
            long? link;
            try
            {
                link = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(@"
INSERT INTO group_account_links AS l (group_id, old_account_id, new_account_id, status, source, created_at,
    decided_by_account_id, decided_at, carried_warns, carried_prewarns, carried_media)
VALUES (@Group, @Old, @New, 'joined', @Source, @At, @By, @At, @Warns, @Prewarns, @Media)
ON CONFLICT (group_id, old_account_id, new_account_id) DO UPDATE SET status = 'joined', source = EXCLUDED.source,
    decided_by_account_id = EXCLUDED.decided_by_account_id, decided_at = EXCLUDED.decided_at,
    carried_warns = EXCLUDED.carried_warns, carried_prewarns = EXCLUDED.carried_prewarns, carried_media = EXCLUDED.carried_media
WHERE l.status <> 'joined'
RETURNING link_id",
                    new
                    {
                        Group = group, Old = old, New = @new, Source = source, At = at, By = actor,
                        carried.Warns, carried.Prewarns, carried.Media
                    }, transaction));
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                return null; // one of them is joined to another account
            }
            if (link == null) return null; // these two are joined already
            await transaction.CommitAsync();
            return new AccountLink(link.Value, chatId, oldId, newId, carried, at);
        }

        /// <summary>Undoes a join. False when it was not standing any more.</summary>
        internal async Task<bool> UndoAsync(long linkId, long by, DateTime at)
        {
            await using var connection = await Database.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var actor = await AccountIdAsync(connection, transaction, by);
            var undone = await connection.ExecuteAsync(new CommandDefinition(@"
UPDATE group_account_links SET status = 'undone', decided_by_account_id = @By, decided_at = @At
WHERE link_id = @Id AND status = 'joined'", new { Id = linkId, By = actor, At = at }, transaction));
            await transaction.CommitAsync();
            return undone == 1;
        }

        private static Task LockAsync(DbConnection connection, DbTransaction transaction) =>
            connection.ExecuteAsync(new CommandDefinition("SELECT pg_advisory_xact_lock(@Lock)",
                new { Lock = PostgresPrincipalRepository.PrincipalLock }, transaction));

        private static async Task<long> AccountIdAsync(DbConnection connection, DbTransaction transaction, long userId) =>
            (await PrincipalResolver.FindOrEnsureUserAsync(connection, transaction, userId, () => LockAsync(connection, transaction))).AccountId;

        private static async Task<(long Group, long Old, long New)> ResolveAsync(DbConnection connection, DbTransaction transaction,
            long chatId, long oldId, long newId) =>
            (await PrincipalResolver.FindOrEnsureGroupAsync(connection, transaction, chatId, PostgresBanHistoryRepository.ChatType(chatId),
                    () => LockAsync(connection, transaction)),
                await AccountIdAsync(connection, transaction, oldId), await AccountIdAsync(connection, transaction, newId));

        private sealed class LinkRow
        {
            public long LinkId { get; set; }
            public long ChatId { get; set; }
            public long OldId { get; set; }
            public long NewId { get; set; }
            public int Warns { get; set; }
            public int Prewarns { get; set; }
            public int Media { get; set; }
            public DateTime DecidedAt { get; set; }

            internal AccountLink ToLink() => new(LinkId, ChatId, OldId, NewId, new CarriedWarns(Warns, Prewarns, Media), Utc(DecidedAt));
        }

        private sealed class AccountRow
        {
            public long Id { get; set; }
            public bool IsBot { get; set; }
            public DateTime FirstSeen { get; set; }
            public DateTime? LastMessage { get; set; }
            public bool HasLeft { get; set; }
            public bool Banned { get; set; }
            public long Messages { get; set; }
            public string Name { get; set; }
            public string Username { get; set; }

            internal GroupAccount ToAccount() => new(Id, IsBot, Utc(FirstSeen), LastMessage is { } at ? Utc(at) : null, HasLeft, Banned,
                Messages, Name, Username);
        }
    }
}
