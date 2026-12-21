using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using Enforcer5.Helpers;
using Enforcer5.Raids;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5.Detection
{
    /// <summary>
    /// An admin used a bot the group has not trusted (posted through an inline bot, or called a guest bot that answered):
    /// the bot replies asking whether to trust it in this group, with Trust and Not now (Daniel, 2026-11-30). At most once a
    /// week per group and bot, whatever was answered; recorded as <c>bot_events</c> kind <c>asked</c>, read back on
    /// <see cref="BotGuard.ReloadAsync"/> so a restart does not ask again. Trust is <see cref="BotGuard.TrustAsync"/> with
    /// source <c>asked</c>: this group only, premium or not, like the Trust button under a report.
    /// Not asked: our own bots, bots trusted here or everywhere, admin bots, bots the group or a dev removed, in a linked
    /// admin chat, during a raid alert or raid mode, or where the bot cannot post.
    /// </summary>
    internal static class BotTrustPrompt
    {
        internal const string Trigger = "btrust";
        internal static readonly TimeSpan AskEvery = TimeSpan.FromDays(7);

        private static readonly ConcurrentDictionary<(long Chat, long Bot), DateTime> Asked = new();
        // The bots' names as asked about, for the answer to a press; an inline bot's name is stored nowhere else.
        private static readonly ConcurrentDictionary<long, string> Names = new();

        /// <summary>A post an admin sent through an inline bot (<see cref="Message.ViaBot"/>).</summary>
        internal static void OnInlinePost(Message message)
        {
            var bot = message.ViaBot;
            if (bot == null || !bot.IsBot || message.IsAutomaticForward) return;
            var chatId = message.Chat.Id;
            // An anonymous admin posts as the group itself; any other sender chat is a channel, never an admin.
            if (message.SenderChat != null && message.SenderChat.Id != chatId) return;
            var admin = message.SenderChat == null ? message.From : null;
            Bot.Dispatch(async () =>
            {
                if (admin != null && await AdminDirectory.IsAdminAsync(chatId, admin.Id) != true) return;
                await AskAsync(chatId, bot, admin, message.MessageId);
            }, "BotTrustPrompt.Inline");
        }

        /// <summary>A guest bot's answer to an admin who called it (<see cref="BotGuard.JudgeAsync"/>).</summary>
        internal static void OnGuestAnswer(Message answer, User caller) =>
            Bot.Dispatch(() => AskAsync(answer.Chat.Id, answer.From, caller, answer.MessageId), "BotTrustPrompt.Guest");

        private static async Task AskAsync(long chatId, User bot, User admin, int replyTo)
        {
            try
            {
                if (BotGuard.IsKnown(bot) || bot.Id == Bot.Me?.Id) return;
                // Asked this week: nothing below is worth a lookup (IsTrustedHereAsync can ask Telegram).
                if (Asked.TryGetValue((chatId, bot.Id), out var asked) && Clock.UtcNow - asked < AskEvery) return;
                if (AdminChats.IsAdminChat(chatId) || RaidGuard.Quiet(chatId) || BotRights.CannotPost(chatId)) return;
                if (BotGuard.IsBlockedHere(chatId, bot.Id) || await BotGuard.IsTrustedHereAsync(chatId, bot)) return;
                if (!Claim(chatId, bot.Id, Clock.UtcNow)) return;
                await BotGuard.RecordEventAsync(chatId, bot.Id, admin?.Id, true, "asked", "none");

                var lang = Methods.GetGroupLanguage(chatId).Doc;
                var name = BotName(bot);
                Names[bot.Id] = name;
                var data = $"{Trigger}:{chatId}:{bot.Id}";
                var keyboard = new InlineKeyboardMarkup(new[]
                {
                    new InlineKeyboardButton(Methods.GetLocaleString(lang, "botTrustAskYes"), $"{data}:yes") { Style = ButtonStyles.Positive },
                    InlineKeyboardButton.WithCallbackData(Methods.GetLocaleString(lang, "botTrustAskNo"), $"{data}:no"),
                });
                Bot.SendReply(Methods.GetLocaleString(lang, "botTrustAsk", name), chatId, replyTo, keyboard);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Asking whether to trust bot {bot.Id} in {chatId}");
            }
        }

        /// <summary>Trust or Not now: <c>btrust:{chat}:{bot}:{yes|no}</c>. Only the group's admins get here.</summary>
        internal static async Task PressAsync(CallbackQuery call, long chatId, long botId, bool trust)
        {
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            var message = call.Message;
            if (!trust)
            {
                await Bot.Api.AnswerCallbackQuery(call.Id);
                if (message != null) Bot.DeleteMessage(chatId, message.MessageId);
                return;
            }
            var name = Names.TryGetValue(botId, out var known) ? known : DetectionReports.StoredName(botId);
            if (BotGuard.IsBlockedHere(chatId, botId))
            {
                await Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "botTrustAskBlocked", name), showAlert: true);
                if (message != null) Bot.DeleteMessage(chatId, message.MessageId);
                return;
            }
            if (!BotGuard.IsChosenHere(chatId, botId))
                await BotGuard.TrustAsync(chatId, botId, call.From.Id, source: "asked");
            await Bot.Api.AnswerCallbackQuery(call.Id);
            if (message != null)
                await Bot.Edit(chatId, message.MessageId,
                    Methods.GetLocaleString(lang, "botTrustAskDone", name, call.From.FirstName), parseMode: ParseMode.Html);
        }

        private static string BotName(User bot) => bot.Username != null ? $"@{bot.Username}" : bot.FirstName ?? bot.Id.ToString();

        /// <summary>True when the group was not asked about the bot in the last week.</summary>
        private static bool Claim(long chatId, long botId, DateTime now)
        {
            var key = (chatId, botId);
            while (true)
            {
                if (Asked.TryAdd(key, now)) return true;
                if (!Asked.TryGetValue(key, out var at)) continue;
                if (now - at < AskEvery) return false;
                if (Asked.TryUpdate(key, now, at)) return true;
            }
        }

        /// <summary>The questions asked in the last week, from PostgreSQL; the later time wins.</summary>
        internal static void Load(IReadOnlyList<(long ChatId, long BotId, DateTimeOffset At)> asked)
        {
            var cutoff = Clock.UtcNow - AskEvery;
            foreach (var key in Asked.Keys)
                if (Asked.TryGetValue(key, out var at) && at < cutoff) Asked.TryRemove(key, out _);
            foreach (var (chatId, botId, at) in asked)
                Asked.AddOrUpdate((chatId, botId), at.UtcDateTime, (_, old) => old > at.UtcDateTime ? old : at.UtcDateTime);
        }

        internal static void ResetForTests()
        {
            Asked.Clear();
            Names.Clear();
        }
    }
}
