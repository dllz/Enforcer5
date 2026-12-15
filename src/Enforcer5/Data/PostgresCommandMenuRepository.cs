using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Enforcer5.Storage;

namespace Enforcer5.Data
{
    /// <summary>A group whose / menu this edition has to change: hide it (the group turned it off) or show it again.</summary>
    internal sealed record CommandMenuChange(long GroupId, long ChatId, bool Hide);

    /// <summary>
    /// Where each edition gave a group's / menu an empty list (<c>group_command_menus</c>), against what the groups want
    /// (<c>group_settings.command_menu_enabled</c>; Helpers/GroupCommandMenus, Daniel, 2026-12-15).
    /// </summary>
    internal sealed class PostgresCommandMenuRepository
    {
        private readonly Func<PostgresDatabase> _database;
        private readonly string _edition;

        internal PostgresCommandMenuRepository(Func<PostgresDatabase> database, string edition)
        {
            _database = database;
            _edition = edition;
        }

        private PostgresDatabase Database =>
            _database() ?? throw new InvalidOperationException("PostgreSQL is not ready.");

        /// <summary>
        /// The groups whose menu is not yet as they want it in this edition: turned off and not hidden, or hidden and turned
        /// on again. Only <paramref name="chatId"/> when given.
        /// </summary>
        internal async Task<IReadOnlyList<CommandMenuChange>> PendingAsync(long? chatId = null, int limit = 50)
        {
            await using var connection = await Database.OpenConnectionAsync();
            var rows = await connection.QueryAsync<CommandMenuChange>(new CommandDefinition(@"
SELECT s.group_id AS GroupId, tc.telegram_chat_id AS ChatId, true AS Hide
FROM group_settings s
JOIN groups g ON g.group_id = s.group_id
JOIN telegram_chats tc ON tc.chat_id = g.chat_id
WHERE NOT s.command_menu_enabled AND s.config_imported_at IS NOT NULL
  AND (@Chat::bigint IS NULL OR tc.telegram_chat_id = @Chat)
  AND NOT EXISTS (SELECT 1 FROM group_command_menus m WHERE m.group_id = s.group_id AND m.edition = @Edition)
UNION ALL
SELECT m.group_id, tc.telegram_chat_id, false
FROM group_command_menus m
JOIN group_settings s ON s.group_id = m.group_id
JOIN groups g ON g.group_id = m.group_id
JOIN telegram_chats tc ON tc.chat_id = g.chat_id
WHERE m.edition = @Edition AND s.command_menu_enabled
  AND (@Chat::bigint IS NULL OR tc.telegram_chat_id = @Chat)
LIMIT @Limit", new { Chat = chatId, Edition = _edition, Limit = limit }));
            return rows.ToList();
        }

        /// <summary>This edition hid the group's menu (or the group cannot be reached, which needs nothing more either).</summary>
        internal async Task MarkHiddenAsync(long groupId)
        {
            await using var connection = await Database.OpenConnectionAsync();
            await connection.ExecuteAsync(new CommandDefinition(@"
INSERT INTO group_command_menus (group_id, edition) VALUES (@GroupId, @Edition) ON CONFLICT DO NOTHING",
                new { GroupId = groupId, Edition = _edition }));
        }

        /// <summary>
        /// This edition's menu in the group is the normal one again; also when the bot is added to the group anew, so it
        /// hides the menu again there if the group wants it hidden.
        /// </summary>
        internal async Task MarkShownAsync(long groupId)
        {
            await using var connection = await Database.OpenConnectionAsync();
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM group_command_menus WHERE group_id = @GroupId AND edition = @Edition",
                new { GroupId = groupId, Edition = _edition }));
        }

        /// <summary><see cref="MarkShownAsync"/> by the group's Telegram id; nothing when it has no group row.</summary>
        internal async Task ForgetAsync(long chatId)
        {
            await using var connection = await Database.OpenConnectionAsync();
            await connection.ExecuteAsync(new CommandDefinition(@"
DELETE FROM group_command_menus m USING groups g, telegram_chats tc
WHERE m.group_id = g.group_id AND tc.chat_id = g.chat_id AND tc.telegram_chat_id = @Chat AND m.edition = @Edition",
                new { Chat = chatId, Edition = _edition }));
        }
    }
}
