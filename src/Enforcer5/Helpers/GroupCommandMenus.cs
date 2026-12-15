using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Enforcer5.Data;
using Enforcer5.Storage;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace Enforcer5.Helpers
{
    /// <summary>
    /// A group may turn Enforcer's commands out of its / menu (/menu, <see cref="ConfigFlag.CommandMenu"/>; Daniel,
    /// 2026-12-15). The bot then gives that one group an empty menu: Telegram looks at a chat's own menu before the
    /// all-groups and all-admins ones (<see cref="CommandMenus"/>), and an empty one shows nothing, for members and
    /// admins alike (tried on a test bot, 2026-12-15). Removing it brings the normal menus back.
    /// <para>
    /// Each edition is its own bot with its own menus, and a group changes the setting in one of them, so each edition
    /// records where it hid its menu (<c>group_command_menus</c>) and catches up every <see cref="Every"/>: at once for
    /// a change made through it, within minutes for one made through the other. Telegram keeps a chat's menu, so a
    /// restart sets nothing again.
    /// </para>
    /// </summary>
    internal static class GroupCommandMenus
    {
        internal static TimeSpan Every = TimeSpan.FromMinutes(5);

        private static PostgresCommandMenuRepository Repository => Repositories.CommandMenus;

        internal static void Start(CancellationToken stop) =>
            Bot.StartService(async ct =>
            {
                while (!ct.IsCancellationRequested)
                {
                    await CatchUpAsync();
                    await Clock.WaitAsync(Every, ct);
                }
            }, stop, "GroupCommandMenus");

        /// <summary>Every group whose menu is not yet as it wants it in this edition, or only <paramref name="chatId"/>.</summary>
        internal static async Task CatchUpAsync(long? chatId = null)
        {
            if (!PostgresStorage.Ready) return;
            try
            {
                foreach (var change in await Repository.PendingAsync(chatId))
                    await ApplyAsync(change);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, chatId == null ? "Catching up the groups' / menus" : $"Changing the / menu of {chatId}");
            }
        }

        /// <summary>The group's setting changed through this edition: its menu follows now rather than at the next round.</summary>
        internal static void Changed(long chatId) => Bot.Dispatch(() => CatchUpAsync(chatId), "GroupCommandMenus.Changed");

        /// <summary>
        /// The bot was added to the group: whatever it did to the menu there before may be gone with it, so it is set
        /// again if the group wants it hidden.
        /// </summary>
        internal static void Added(long chatId) => Bot.Dispatch(async () =>
        {
            if (!PostgresStorage.Ready) return;
            try
            {
                await Repository.ForgetAsync(chatId);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Forgetting the / menu of {chatId}");
                return;
            }
            await CatchUpAsync(chatId);
        }, "GroupCommandMenus.Added");

        private static async Task ApplyAsync(CommandMenuChange change)
        {
            var scope = BotCommandScope.Chat(change.ChatId);
            try
            {
                if (change.Hide) await Bot.Api.SetMyCommands(Array.Empty<BotCommand>(), scope);
                else await Bot.Api.DeleteMyCommands(scope);
            }
            catch (Exception e)
            {
                switch (TelegramErrors.Classify(e))
                {
                    case TelegramErrorKind.ChatGone:
                    case TelegramErrorKind.Migrated:
                        // Not in the group (this edition never was, or was removed): nothing to hide or show there.
                        // Added sets it again if the bot comes back.
                        LogHelper.Info($"GroupCommandMenus: {change.ChatId} not reachable ({TelegramErrors.Find(e)?.Message})");
                        break;
                    case TelegramErrorKind.RateLimited:
                        return; // the next round tries again
                    default:
                        ErrorReporter.Report(e, $"{(change.Hide ? "Hiding" : "Showing")} the / menu of {change.ChatId}");
                        return;
                }
            }
            if (change.Hide) await Repository.MarkHiddenAsync(change.GroupId);
            else await Repository.MarkShownAsync(change.GroupId);
            LogHelper.Info($"GroupCommandMenus: {(change.Hide ? "hid" : "showed")} the / menu in {change.ChatId}");
        }
    }
}
