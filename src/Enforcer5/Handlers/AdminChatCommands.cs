using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Xml.Linq;
using Enforcer5.Detection;
using Enforcer5.Helpers;
using Enforcer5.Models;
using StackExchange.Redis;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5.Handlers
{
    /// <summary>
    /// The group's commands in its admin chat (Daniel, 2026-12-27): they run on the group and answer in the admin chat
    /// (<see cref="AdminChatRun"/>), for the group's own admins, whoever is admin of the chat itself. With several groups
    /// linked, the bot asks which. What hits a member, and a settings reset, is confirmed first by the admin who typed it;
    /// the notice of a ban, kick, mute or warn is posted in the group as well. The member is named by id, @username or
    /// mention: a reply here points at another admin or at the bot, never at who is meant.
    /// </summary>
    internal static class AdminChatCommands
    {
        internal const string Trigger = "acmd";
        internal static readonly TimeSpan WaitFor = TimeSpan.FromMinutes(10);

        private static HashSet<string> Set(params string[] triggers) => new(triggers, StringComparer.OrdinalIgnoreCase);

        /// <summary>The admin chat's own: linking it, its extras (the group's are sent too), and commands about no group.</summary>
        internal static readonly HashSet<string> Own = Set("start", "extra", "extradel", "extralist", "joinaccounts", "unjoinaccounts",
            "id", "support", "privacy", "help", "helplist", "ping", "getCommands", "stickerinfo", "whois", "langcode", "donate",
            "validatelanguages", "getlanguage", "uploadlanguage");

        /// <summary>About a message in the group, or for its members: used there.</summary>
        internal static readonly HashSet<string> GroupOnly = Set("delmsg", "s", "d", "info", "report", "admin", "admins", "solved",
            "pingall", "pingme", "unpingme", "kickme", "clearkeys", "batch");

        /// <summary>Asked about first.</summary>
        internal static readonly HashSet<string> Confirmed = Set("ban", "tempban", "kick", "mute", "tempmute", "warn", "prewarn", "resetSettings");

        /// <summary>
        /// Of those, the ones the group is told about: also offered silently (Daniel, 2026-12-27), told only in the admin
        /// chat and the log channel.
        /// </summary>
        internal static readonly HashSet<string> Announced = Set("ban", "tempban", "kick", "mute", "tempmute", "warn", "prewarn");

        /// <summary>About someone: without a name they would act on whoever types them.</summary>
        internal static readonly HashSet<string> NeedTarget = Set("ban", "tempban", "kick", "mute", "tempmute", "warn", "prewarn", "unban",
            "unmute", "removewarn", "resetwarns", "status", "user", "history", "check", "media", "getuser", "disablewatch", "enablewatch",
            "elevate", "deelevate", "auth", "deauth", "blockelevate", "unblockelevate", "reporton", "reportoff");

        /// <summary>The buttons under those commands' answers that only work on a message in their group.</summary>
        private static readonly HashSet<string> Buttons = Set("resetwarns", "removewarn", "resetPrewarns", "removePrewarn",
            "userbuttonresetwarn", "userbuttonremwarns", "userbuttonbanuser", "userbuttonwarnuser", "usermediaremwarns",
            "usermediaresetwarn", WarnRemovals.ReasonCallback);

        /// <summary>A command waiting for its group or its confirmation.</summary>
        internal sealed record Pending(long AdminChat, long AdminId, string AdminName, string AdminUsername, string AdminLanguage,
            int MessageId, string Text, long? Group);

        private static string Key(string token) => $"adminchat:cmd:{token}";

        /// <summary>
        /// An admin of the group. Not whoever posts anonymously in the admin chat: that is an admin of that chat, and
        /// <see cref="Methods.IsGroupAdmin(long, long)"/> takes Telegram's placeholder for them as one anywhere.
        /// </summary>
        internal static bool IsGroupsAdmin(long userId, long group) => userId != Decisions.AnonymousAdmin && Methods.IsGroupAdmin(userId, group);

        private static bool MayUse(long userId, long group) =>
            Constants.Devs.Contains(userId) || Methods.IsGlobalAdmin(userId) || IsGroupsAdmin(userId, group);

        /// <summary>A group's command, typed in its admin chat.</summary>
        internal static void Typed(Message message, Models.Commands command)
        {
            var chatId = message.Chat.Id;
            var chatLang = Methods.GetGroupLanguage(message, true).Doc;
            var groups = AdminChats.GroupsOf(chatId).Where(g => MayUse(message.From.Id, g)).ToList();
            if (groups.Count == 0)
            {
                Bot.SendReply(Methods.GetLocaleString(chatLang, "userNotAdmin"), message);
                return;
            }
            var text = WithMentionsAsIds(message);
            if (NeedTarget.Contains(command.Trigger) && Commands.SplitTarget(Argument(text)).Target == null && !IsChannelId(Argument(text)))
            {
                Bot.SendReply(Methods.GetLocaleString(chatLang, "UnableToGetID"), message);
                return;
            }
            var pending = new Pending(chatId, message.From.Id, message.From.FirstName, message.From.Username, message.From.LanguageCode,
                message.MessageId, text, null);
            if (groups.Count == 1)
            {
                Continue(pending with { Group = groups[0] }, command, null);
                return;
            }
            var token = Save(pending);
            Bot.SendReply(Methods.GetLocaleString(chatLang, "menuChooseGroupText"), chatId, message.MessageId, new InlineKeyboardMarkup(groups.Select(g =>
                new[] { InlineKeyboardButton.WithCallbackData(DetectionReports.TitleAsync(g).GetAwaiter().GetResult(), $"{Trigger}:{token}:{g}") })));
        }

        /// <summary>The group is known: asks for the confirmation, or runs it. <paramref name="shown"/>: the bot's question so far.</summary>
        private static void Continue(Pending pending, Models.Commands command, Message shown)
        {
            var group = pending.Group.Value;
            var lang = Methods.GetGroupLanguage(group).Doc;
            // Not an admin there, it can do none of this (extra-only mode).
            if (BotRights.IsAdminAsync(group).GetAwaiter().GetResult() == false)
            {
                Show(pending, shown, Methods.GetLocaleString(lang, "botNotAdmin"));
                return;
            }
            if (!Confirmed.Contains(command.Trigger))
            {
                if (shown != null) Show(pending, shown, Described(pending));
                Run(pending, command);
                return;
            }
            var token = Save(pending);
            var buttons = new List<InlineKeyboardButton>
            {
                new(Methods.GetLocaleString(lang, "batchRun"), $"{Trigger}:{token}:run") { Style = ButtonStyles.Removes },
                InlineKeyboardButton.WithCallbackData(Methods.GetLocaleString(lang, "batchCancel"), $"{Trigger}:{token}:no")
            };
            if (Announced.Contains(command.Trigger)) buttons.Insert(1, InlineKeyboardButton.WithCallbackData(Methods.GetLocaleString(lang, "adminChatSilent"), $"{Trigger}:{token}:silent"));
            Show(pending, shown, Described(pending), new InlineKeyboardMarkup(buttons.Select(b => new[] { b })));
        }

        /// <summary><c>acmd:{token}:{group|run|silent|no}</c>: only for the admin who typed the command, still one of the group's.</summary>
        internal static void Pressed(CallbackQuery call)
        {
            var parts = call.Data.Split(':');
            if (parts.Length != 3 || call.Message == null) return;
            var chatLang = Methods.GetGroupLanguage(call.Message.Chat.Id).Doc;
            var stored = Redis.db.StringGetAsync(Key(parts[1])).GetAwaiter().GetResult();
            var pending = stored.HasValue ? JsonSerializer.Deserialize<Pending>(stored.ToString()) : null;
            if (pending != null && pending.AdminId != call.From.Id)
            {
                Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(chatLang, "warnReasonNotYours", pending.AdminName), true).Forget();
                return;
            }
            // Deleting it claims it: pressed twice, it runs once.
            if (pending == null || pending.AdminChat != call.Message.Chat.Id || !Redis.db.KeyDeleteAsync(Key(parts[1])).GetAwaiter().GetResult())
            {
                Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(chatLang, "warnReasonCancelled"), true).Forget();
                Bot.Api.EditMessageReplyMarkup(call.Message.Chat.Id, call.Message.MessageId, null).Forget();
                return;
            }
            Bot.Api.AnswerCallbackQuery(call.Id).Forget();
            if (parts[2] == "no")
            {
                Show(pending, call.Message, Methods.GetLocaleString(chatLang, "warnReasonCancelled"));
                return;
            }
            var confirmed = parts[2] is "run" or "silent";
            if (!confirmed && pending.Group == null && long.TryParse(parts[2], out var chosen)) pending = pending with { Group = chosen };
            var command = Find(pending.Text);
            // Unlinked, or no admin any more since it was typed.
            if (pending.Group is not { } group || command == null || !AdminChats.GroupsOf(pending.AdminChat).Contains(group) || !MayUse(call.From.Id, group))
            {
                Show(pending, call.Message, Methods.GetLocaleString(chatLang, "userNotAdmin"));
                return;
            }
            if (!confirmed)
            {
                Continue(pending, command, call.Message);
                return;
            }
            var silent = parts[2] == "silent" && Announced.Contains(command.Trigger);
            Show(pending, call.Message, Described(pending) + (silent ? " 🤫" : ""));
            Run(pending, command, silent);
        }

        /// <summary>Runs it as if it were typed in the group, answered in the admin chat.</summary>
        private static void Run(Pending pending, Models.Commands command, bool silent = false)
        {
            var group = pending.Group.Value;
            var update = new Update
            {
                Message = new Message
                {
                    Id = pending.MessageId, Date = Clock.UtcNow, Chat = GroupChat(group), Text = pending.Text,
                    From = new User { Id = pending.AdminId, FirstName = pending.AdminName, Username = pending.AdminUsername, LanguageCode = pending.AdminLanguage }
                }
            };
            var before = ErrorReporter.Current;
            // A command of this admin in the group, also when a button confirmed it: for the log channel and the labels.
            ErrorReporter.Current = ErrorContext.From(update);
            using var run = AdminChatRun.Begin(group, pending.AdminChat, pending.MessageId, silent: silent);
            try
            {
                Interlocked.Increment(ref Bot.CommandsReceived);
                command.Method.Invoke(update, new[] { command.Trigger, Argument(pending.Text) });
            }
            catch (Exception e) when (e.Message == "UnableToResolveUsername")
            {
                // Someone the bot has never seen, or a typo.
                Bot.SendReply(Methods.GetLocaleString(Methods.GetGroupLanguage(group).Doc, "UnableToGetID"), update);
            }
            finally
            {
                ErrorReporter.Current = before;
            }
        }

        /// <summary>
        /// A button under the answer to such a command, pressed by an admin of the group in its data (already checked):
        /// runs <paramref name="handle"/> with the button as if it were in the group. False when it is no such button.
        /// </summary>
        internal static bool Button(CallbackQuery call, string trigger, long? group, Action<CallbackQuery> handle)
        {
            if (group is not { } chatId || call.Message is not { } message || !Buttons.Contains(trigger) ||
                !AdminChats.GroupsOf(message.Chat.Id).Contains(chatId)) return false;
            using var run = AdminChatRun.Begin(chatId, message.Chat.Id, message.MessageId, message.MessageId, Silent(message.Chat.Id, message.MessageId));
            handle(new CallbackQuery
            {
                Id = call.Id, From = call.From, Data = call.Data, ChatInstance = call.ChatInstance,
                Message = new Message
                {
                    Id = message.MessageId, Date = message.Date, Chat = GroupChat(chatId), From = message.From, Text = message.Text,
                    Entities = message.Entities, ReplyMarkup = message.ReplyMarkup
                }
            });
            return true;
        }

        /// <summary>A typed reason for taking a warn off, replying to the bot's question in the admin chat.</summary>
        internal static void Reason(Message message)
        {
            foreach (var group in AdminChats.GroupsOf(message.Chat.Id))
            {
                var question = message.ReplyToMessage.MessageId;
                if (Data.Repositories.WarnReasons.GetPendingAsync(group, question).GetAwaiter().GetResult() == null) continue;
                if (!IsGroupsAdmin(message.From.Id, group)) return;
                using var run = AdminChatRun.Begin(group, message.Chat.Id, message.MessageId, question, Silent(message.Chat.Id, question));
                WarnRemovals.AnswerFromReply(new Message
                {
                    Id = message.MessageId, Date = message.Date, Chat = GroupChat(group), From = message.From, Text = message.Text,
                    ReplyToMessage = message.ReplyToMessage
                });
                return;
            }
        }

        // ------------------------------------------------------------------ helpers

        private static bool Silent(long adminChat, int messageId) => AdminChatRun.WasSilentAsync(adminChat, messageId).GetAwaiter().GetResult();

        private static Chat GroupChat(long group)
        {
            var chat = ChatDetails.GetAsync(group).GetAwaiter().GetResult();
            return new Chat { Id = group, Type = chat?.Type ?? ChatType.Supergroup, Title = chat?.Title, Username = chat?.Username };
        }

        private static string Save(Pending pending)
        {
            var token = Guid.NewGuid().ToString("N")[..16];
            Redis.db.StringSetAsync(Key(token), JsonSerializer.Serialize(pending), WaitFor).GetAwaiter().GetResult();
            return token;
        }

        private static void Show(Pending pending, Message shown, string text, InlineKeyboardMarkup buttons = null)
        {
            if (shown == null) Bot.SendReply(text, pending.AdminChat, pending.MessageId, buttons);
            else Bot.Edit(pending.AdminChat, shown.MessageId, text, buttons, ParseMode.Html).GetAwaiter().GetResult();
        }

        /// <summary>The group, the command as typed and who it is about.</summary>
        private static string Described(Pending pending)
        {
            var text = $"<b>{DetectionReports.TitleAsync(pending.Group.Value).GetAwaiter().GetResult().FormatHTML()}</b>\n<code>{pending.Text.FormatHTML()}</code>";
            if (!NeedTarget.Contains(Find(pending.Text)?.Trigger ?? "") || Commands.SplitTarget(Argument(pending.Text)).Target is not { } target) return text;
            try
            {
                var id = long.TryParse(target, out var given) ? given : Methods.ResolveIdFromusername(target);
                return $"{text}\n👤 {Ids.NamedHtml(id, DetectionReports.StoredName(id))}";
            }
            catch (Exception e) when (e.Message == "UnableToResolveUsername")
            {
                // A channel, or someone the bot does not know: the command itself says so.
                return text;
            }
        }

        private static Models.Commands Find(string text) => Bot.Commands.FirstOrDefault(c =>
            string.Equals(c.Trigger, CommandAddress.Parse(Word(text), Bot.Me.Username).Trigger, StringComparison.OrdinalIgnoreCase));

        private static string Word(string text) => text.Split(' ', 2)[0][1..].Trim();

        private static string Argument(string text) => text.Split(' ', 2) is { Length: 2 } parts ? parts[1] : null;

        private static bool IsChannelId(string argument) => argument?.TrimStart().StartsWith("-100") == true;

        /// <summary>The command's text with mentions of members without a username as their ids: the words alone name nobody.</summary>
        internal static string WithMentionsAsIds(Message message)
        {
            var text = message.Text;
            foreach (var mention in (message.Entities ?? Array.Empty<MessageEntity>())
                     .Where(e => e.Type == MessageEntityType.TextMention && e.User != null).OrderByDescending(e => e.Offset))
                if (mention.Offset + mention.Length <= text.Length)
                    text = text.Remove(mention.Offset, mention.Length).Insert(mention.Offset, mention.User.Id.ToString());
            return text;
        }
    }
}

namespace Enforcer5
{
    public static partial class CallBacks
    {
        [Attributes.Callback(Trigger = Handlers.AdminChatCommands.Trigger)]
        public static void AdminChatCommand(CallbackQuery call, string[] args) => Handlers.AdminChatCommands.Pressed(call);
    }
}
