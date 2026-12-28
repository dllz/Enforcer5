using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Enforcer5.Data;
using Enforcer5.Detection;
using Enforcer5.Helpers;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5
{
    /// <summary>
    /// /elevate by the creator or an authorized member asks first (Daniel, 2026-12-28): in the bot only, or as an admin in
    /// Telegram as well, which is offered when the bot may add admins and the person is a plain member. Only whoever typed
    /// the command can answer, for <see cref="WaitFor"/>. A plain admin's half-hour elevation is not asked about and never
    /// reaches Telegram.
    /// </summary>
    internal static class ElevationPrompt
    {
        internal const string Trigger = "elev";
        internal static readonly TimeSpan WaitFor = TimeSpan.FromMinutes(10);

        /// <param name="AskedIn">Where the question is: the group, or its admin chat.</param>
        internal sealed record Pending(long Group, string GroupTitle, long AskedIn, int CommandId, string Command, long ActorId,
            string ActorName, long TargetId);

        private static string Key(string token) => $"elevate:{token}";

        /// <summary>The creator, someone they authorized (/auth), or a global admin or dev: elevates for good.</summary>
        internal static bool MayElevateForGood(long chatId, long userId) =>
            IsStaff(userId) || Roles.Contains(chatId, RoleList.Authorized, userId) ||
            Bot.Api.GetChatMember(chatId, userId).GetAwaiter().GetResult().Status == ChatMemberStatus.Creator;

        /// <summary>Global admins and devs, who may also elevate themselves (Daniel, 2026-12-28).</summary>
        internal static bool IsStaff(long userId) => Methods.IsGlobalAdmin(userId) || Models.Constants.Devs.Contains(userId);

        internal static void Ask(Update update, long target)
        {
            var message = update.Message;
            var group = message.Chat.Id;
            var elevated = Roles.Contains(group, RoleList.Moderator, target);
            var telegram = message.Chat.Type == ChatType.Supergroup && TelegramAdmins.CanPromote(group, target);
            if (elevated && !telegram) return; // nothing left to give
            var pending = new Pending(group, message.Chat.Title, AdminChatRun.AnswerChat(group), message.MessageId, message.Text,
                message.From.Id, message.From.FirstName, target);
            var token = Guid.NewGuid().ToString("N")[..16];
            Redis.db.StringSetAsync(Key(token), JsonSerializer.Serialize(pending), WaitFor).GetAwaiter().GetResult();

            var lang = Methods.GetGroupLanguage(message, true).Doc;
            // The products' names, the same in every language.
            var buttons = new List<InlineKeyboardButton>();
            if (telegram) buttons.Add(new("👑 Telegram + Enforcer", $"{Trigger}:{token}:telegram"));
            if (!elevated) buttons.Add(new("🤖 Enforcer", $"{Trigger}:{token}:bot"));
            buttons[0].Style = ButtonStyles.Forward;
            buttons.Add(new(Methods.GetLocaleString(lang, "batchCancel"), $"{Trigger}:{token}:no"));
            var title = pending.AskedIn == group ? "" : $"<b>{(message.Chat.Title ?? "").FormatHTML()}</b>\n";
            Bot.SendReply($"{title}<code>{(message.Text ?? "").FormatHTML()}</code>\n👤 {Ids.NamedHtml(target, DetectionReports.StoredName(target))}",
                update, new InlineKeyboardMarkup(buttons.Select(b => new[] { b })));
        }

        /// <summary><c>elev:{token}:{telegram|bot|no}</c></summary>
        internal static void Pressed(CallbackQuery call, string[] args)
        {
            if (args.Length != 3 || call.Message == null || args[2] is not ("telegram" or "bot" or "no")) return;
            var shownIn = call.Message.Chat.Id;
            var lang = Methods.GetGroupLanguage(shownIn).Doc;
            var stored = Redis.db.StringGetAsync(Key(args[1])).GetAwaiter().GetResult();
            var pending = stored.HasValue ? JsonSerializer.Deserialize<Pending>(stored.ToString()) : null;
            if (pending != null && pending.ActorId != call.From.Id)
            {
                Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "warnReasonNotYours", pending.ActorName), true).Forget();
                return;
            }
            // Deleting it claims it: pressed twice, it runs once.
            if (pending == null || pending.AskedIn != shownIn || !Redis.db.KeyDeleteAsync(Key(args[1])).GetAwaiter().GetResult())
            {
                Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "warnReasonCancelled"), true).Forget();
                Bot.Api.EditMessageReplyMarkup(shownIn, call.Message.MessageId, null).Forget();
                return;
            }
            Bot.Api.AnswerCallbackQuery(call.Id).Forget();
            void Show(string text) => Bot.Edit(shownIn, call.Message.MessageId, text, null, ParseMode.Html).GetAwaiter().GetResult();
            if (args[2] == "no")
            {
                Show(Methods.GetLocaleString(lang, "warnReasonCancelled"));
                return;
            }
            var group = pending.Group;
            var fromAdminChat = shownIn != group;
            // Unlinked, or their own rights taken away, since it was typed.
            if (fromAdminChat && !AdminChats.GroupsOf(shownIn).Contains(group) || !MayElevateForGood(group, call.From.Id))
            {
                Show(Methods.GetLocaleString(lang, "userNotAdmin"));
                return;
            }
            // For the log channel's link.
            using var run = fromAdminChat ? AdminChatRun.Begin(group, shownIn, pending.CommandId, call.Message.MessageId) : null;
            Commands.ElevateForGood(group, pending.TargetId, call.From.Id);
            var text = Methods.GetLocaleString(Methods.GetGroupLanguage(group).Doc, "evlavated",
                Ids.Named(pending.TargetId, DetectionReports.StoredName(pending.TargetId)), Ids.Named(call.From.Id, call.From.FirstName));
            if (args[2] == "telegram") text += $"\nTelegram: {(TelegramAdmins.Promote(group, pending.TargetId) ? "✅" : "❌")}";
            Show(text);
            Service.LogCommand(group, call.From.Id, call.From.FirstName, pending.GroupTitle, pending.Command,
                Service.ArgTargetName(pending.TargetId), linkMessageId: pending.CommandId);
        }
    }

    public static partial class CallBacks
    {
        // Not GroupAdminOnly: someone authorized need not be an admin. Pressed checks who it is.
        [Attributes.Callback(Trigger = ElevationPrompt.Trigger)]
        public static void ElevateChoice(CallbackQuery call, string[] args) => ElevationPrompt.Pressed(call, args);
    }
}
