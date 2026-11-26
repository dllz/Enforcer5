using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Enforcer5.Storage;

namespace Enforcer5.Data
{
    internal sealed class PostgresAllowedContentRepository : IAllowedContentRepository
    {
        private readonly Func<PostgresDatabase> _database;

        internal PostgresAllowedContentRepository(Func<PostgresDatabase> database)
        {
            _database = database;
        }

        private PostgresDatabase Database => _database() ?? throw new InvalidOperationException("PostgreSQL is not ready.");

        public async Task<IReadOnlyList<AllowedItem>> AllowFromDetectionsAsync(long chatId, long userId, DateTimeOffset from,
            DateTimeOffset to, IReadOnlyList<string> signs, long actorId, DateTimeOffset at)
        {
            await using var connection = await Database.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await connection.ExecuteAsync(new CommandDefinition("SELECT pg_advisory_xact_lock(@Lock)",
                new { Lock = PostgresPrincipalRepository.PrincipalLock }, transaction));
            var actor = await PrincipalResolver.EnsureUserAsync(connection, transaction, actorId);
            var rows = await connection.QueryAsync<(string Sign, string TextHash, string MediaUniqueId)>(new CommandDefinition(@"
INSERT INTO allowed_content (group_id, sign, text_hash, media_unique_id, decided_by_account_id, allowed_at)
SELECT DISTINCT d.group_id, d.sign, d.text_hash, d.media_unique_id, @Actor, @At
FROM detections d
JOIN groups g ON g.group_id = d.group_id
JOIN telegram_chats c ON c.chat_id = g.chat_id
JOIN telegram_accounts a ON a.account_id = d.account_id
WHERE c.telegram_chat_id = @ChatId AND a.telegram_user_id = @UserId AND d.detected_at >= @From AND d.detected_at <= @To
  AND d.sign = ANY(@Signs) AND (d.text_hash IS NOT NULL OR d.media_unique_id IS NOT NULL)
ON CONFLICT (group_id, sign, text_hash, media_unique_id) DO NOTHING
RETURNING sign, text_hash, media_unique_id",
                new
                {
                    ChatId = chatId, UserId = userId, From = from.UtcDateTime, To = to.UtcDateTime, Signs = signs.ToArray(),
                    Actor = actor.AccountId, At = at.UtcDateTime
                }, transaction));
            await transaction.CommitAsync();
            return rows.Select(r => new AllowedItem(r.Sign, r.TextHash, r.MediaUniqueId)).ToList();
        }

        public async Task<IReadOnlyList<AllowedItem>> ForGroupAsync(long chatId)
        {
            await using var connection = await Database.OpenConnectionAsync();
            var rows = await connection.QueryAsync<(string Sign, string TextHash, string MediaUniqueId)>(new CommandDefinition(@"
SELECT x.sign, x.text_hash, x.media_unique_id
FROM allowed_content x
JOIN groups g ON g.group_id = x.group_id
JOIN telegram_chats c ON c.chat_id = g.chat_id
WHERE c.telegram_chat_id = @ChatId", new { ChatId = chatId }));
            return rows.Select(r => new AllowedItem(r.Sign, r.TextHash, r.MediaUniqueId)).ToList();
        }

        public async Task<IReadOnlyList<string>> MediaAllowedInAsync(string sign, int groups)
        {
            await using var connection = await Database.OpenConnectionAsync();
            return (await connection.QueryAsync<string>(new CommandDefinition(@"
SELECT media_unique_id FROM allowed_content
WHERE sign = @Sign AND media_unique_id IS NOT NULL
GROUP BY media_unique_id HAVING count(DISTINCT group_id) >= @Groups", new { Sign = sign, Groups = groups }))).ToList();
        }
    }
}
