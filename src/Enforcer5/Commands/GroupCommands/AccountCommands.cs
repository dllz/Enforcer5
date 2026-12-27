using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Enforcer5.Accounts;
using Enforcer5.Attributes;
using Enforcer5.Data;
using Enforcer5.Detection;
using Enforcer5.Helpers;
using Enforcer5.Storage;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5
{
    public static partial class Commands
    {
        /// <summary>The commands that work in a group's admin chat for the group's admins, whoever is admin of the chat itself.</summary>
        internal static readonly HashSet<string> AccountCommandNames = new(StringComparer.OrdinalIgnoreCase) { "joinaccounts", "unjoinaccounts" };

        /// <summary>
        /// /joinaccounts: two accounts are one person in this group (Daniel, 2026-12-27; <see cref="AccountLinks"/>).
        /// By reply with the other's id or @username, or with two of them; also in the group's admin chat. Shows what
        /// it does first.
        /// </summary>
        [Command(Trigger = "joinaccounts", InGroupOnly = true, GroupAdminOnly = true)]
        public static void JoinAccounts(Update update, string[] args)
        {
            var lang = Methods.GetGroupLanguage(update.Message, true).Doc;
            if (AccountsNamed(update, args, lang) is not { } ids) return;
            if (ids.Count != 2)
            {
                Bot.SendReply(Methods.GetLocaleString(lang, "accUsage"), update);
                return;
            }
            Guarded(update, lang, "Joining accounts", () =>
            {
                // In an admin chat of several groups: those this admin runs and both accounts were seen in.
                var groups = GroupsFor(update.Message)
                    .Where(g => AccountLinks.FindAsync(g, ids[0], ids[1]).GetAwaiter().GetResult() != null).ToList();
                if (groups.Count == 0)
                {
                    Bot.SendReply(Methods.GetLocaleString(lang, "accRefused"), update);
                    return;
                }
                if (groups.Count > 1)
                {
                    Bot.SendReply(Methods.GetLocaleString(lang, "menuChooseGroupText"), update, new InlineKeyboardMarkup(groups.Select(g => new[]
                    {
                        InlineKeyboardButton.WithCallbackData(DetectionReports.TitleAsync(g).GetAwaiter().GetResult(), $"{CallBacks.AccountJoin}:{g}:{ids[0]}:{ids[1]}:show")
                    })));
                    return;
                }
                var (text, buttons) = AccountPreview(groups[0], ids[0], ids[1], lang);
                Bot.SendReply(text, update, buttons);
            });
        }

        /// <summary>/unjoinaccounts: takes the join of either account apart.</summary>
        [Command(Trigger = "unjoinaccounts", InGroupOnly = true, GroupAdminOnly = true)]
        public static void UnjoinAccounts(Update update, string[] args)
        {
            var lang = Methods.GetGroupLanguage(update.Message, true).Doc;
            if (AccountsNamed(update, args, lang) is not { } ids) return;
            Guarded(update, lang, "Undoing joined accounts", () =>
            {
                var link = GroupsFor(update.Message).SelectMany(g => ids.Select(id => AccountLinks.Of(g, id))).FirstOrDefault(l => l != null);
                if (link == null || !AccountLinks.UndoAsync(link, update.Message.From.Id).GetAwaiter().GetResult())
                {
                    Bot.SendReply(Methods.GetLocaleString(lang, "accNotJoined"), update);
                    return;
                }
                Bot.SendReply(AccountPair(link.OldId, link.NewId) + "\n" +
                              Methods.GetLocaleString(lang, "accUndone", Ids.Mention(update.Message.From.Id, update.Message.From.FirstName)), update);
                Service.LogCommand(link.ChatId, link.NewId, update);
            });
        }

        /// <summary>The groups an accounts command is about: this one, or in an admin chat those the sender is an admin of.</summary>
        private static IReadOnlyList<long> GroupsFor(Message message) =>
            AdminChats.IsAdminChat(message.Chat.Id)
                ? AdminChats.GroupsOf(message.Chat.Id).Where(g => Handlers.AdminChatCommands.IsGroupsAdmin(message.From.Id, g)).ToList()
                : new[] { message.Chat.Id };

        /// <summary>
        /// The accounts named: who is replied to, then ids, @usernames and mentions. Null when one is unknown, which was
        /// answered.
        /// </summary>
        private static IReadOnlyList<long> AccountsNamed(Update update, string[] args, XDocument lang)
        {
            var ids = new List<long>();
            // Not a post as a channel or the group, nor the bot's own message (a report in the admin chat).
            if (update.Message.ReplyToMessage is { SenderChat: null, From: { IsBot: false } } reply) ids.Add(reply.From.Id);
            var mentions = (update.Message.Entities ?? Array.Empty<MessageEntity>())
                .Where(e => e.Type == MessageEntityType.TextMention && e.User != null).Select(e => e.User.Id).ToList();
            foreach (var word in (args[1] ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (long.TryParse(word, out var id))
                {
                    ids.Add(id);
                    continue;
                }
                if (!word.StartsWith('@')) continue; // a mention's name, taken from the entity
                try
                {
                    ids.Add(Methods.ResolveIdFromusername(word));
                }
                catch (Exception e) when (e.Message == "UnableToResolveUsername")
                {
                    // Someone the bot has never seen, or a typo.
                    Bot.SendReply(Methods.GetLocaleString(lang, "UnableToGetID"), update);
                    return null;
                }
            }
            return ids.Concat(mentions).Distinct().ToList();
        }

        private static void Guarded(Update update, XDocument lang, string what, Action action)
        {
            try
            {
                if (!PostgresStorage.Ready) throw new InvalidOperationException("PostgreSQL is not ready.");
                action();
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, what);
                Bot.SendReply(Methods.GetLocaleString(lang, "failed"), update);
            }
        }

        /// <summary>"👥 old → new", unescaped names made mentions by the gateway.</summary>
        internal static string AccountPair(long oldId, long newId) =>
            $"👥 {Ids.NamedHtml(oldId, DetectionReports.StoredName(oldId))} → {Ids.NamedHtml(newId, DetectionReports.StoredName(newId))}";

        /// <summary>What joining the two does, with Same person, turn round and Cancel. The refusal alone when they cannot be joined.</summary>
        /// <param name="ordered">The first is the old one because the admin said so; else the less recently active one is.</param>
        internal static (string Text, InlineKeyboardMarkup Buttons) AccountPreview(long chatId, long a, long b, XDocument lang, bool ordered = false)
        {
            if (AccountLinks.FindAsync(chatId, a, b).GetAwaiter().GetResult() is not { } found)
                return (Methods.GetLocaleString(lang, "accRefused"), null);
            var (old, @new) = ordered ? found : AccountLinks.Order(found.A, found.B);
            if (!AccountLinks.CanJoin(chatId, old.Id, @new.Id)) return (Methods.GetLocaleString(lang, "accRefused"), null);
            var warns = Repositories.Warns.GetCountsAsync(chatId, old.Id).GetAwaiter().GetResult();
            var messages = MemberTrust.CountsAsync(chatId, old.Id).GetAwaiter().GetResult().Messages;
            var roles = AccountLinks.NotCarriedAsync(chatId, old.Id).GetAwaiter().GetResult();
            var data = $"{CallBacks.AccountJoin}:{chatId}:{old.Id}:{@new.Id}";
            return (AccountPair(old.Id, @new.Id) + "\n" + Methods.GetLocaleString(lang, "accPreview",
                    DetectionReports.TitleAsync(chatId).GetAwaiter().GetResult(), warns.Warns, warns.Prewarns, warns.Media, messages,
                    roles.Count == 0 ? "-" : string.Join(", ", roles)),
                new InlineKeyboardMarkup(new[]
                {
                    new[] { new InlineKeyboardButton(Methods.GetLocaleString(lang, "accSame"), $"{data}:yes") { Style = ButtonStyles.Positive } },
                    new[]
                    {
                        InlineKeyboardButton.WithCallbackData("🔄", $"{CallBacks.AccountJoin}:{chatId}:{@new.Id}:{old.Id}:turn"),
                        InlineKeyboardButton.WithCallbackData(Methods.GetLocaleString(lang, "warnReasonCancel"), $"{data}:no")
                    }
                }));
        }

        /// <summary>The line for /user: the person's other accounts here; empty for none.</summary>
        internal static string LinkedAccountsText(long chatId, long userId, XDocument lang)
        {
            var others = AccountLinks.Others(chatId, userId);
            return others.Count == 0 ? "" : "\n" + Methods.GetLocaleString(lang, "accLinked",
                string.Join(", ", others.Select(id => Ids.Named(id, DetectionReports.StoredName(id)))));
        }
    }

    public static partial class CallBacks
    {
        internal const string AccountJoin = "accjoin";

        /// <summary>
        /// The buttons of /joinaccounts: <c>accjoin:{group}:{old}:{new}:{show|turn|yes|no}</c>. In the group or its admin
        /// chat, so the group is the one in the data, which the presser is an admin of; both accounts are checked again.
        /// </summary>
        [Callback(Trigger = AccountJoin, GroupAdminOnly = true)]
        public static void AccountJoinPressed(CallbackQuery call, string[] args)
        {
            var parts = call.Data.Split(':');
            if (parts.Length != 5 || !long.TryParse(parts[2], out var oldId) || !long.TryParse(parts[3], out var newId)) return;
            var chatId = long.Parse(parts[1]);
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            string text;
            InlineKeyboardMarkup buttons = null;
            switch (parts[4])
            {
                case "show":
                case "turn":
                    (text, buttons) = Commands.AccountPreview(chatId, oldId, newId, lang, ordered: parts[4] == "turn");
                    break;
                case "yes":
                    var link = AccountLinks.JoinAsync(chatId, oldId, newId, "command", call.From.Id).GetAwaiter().GetResult();
                    text = link == null
                        ? Methods.GetLocaleString(lang, "accRefused")
                        : Commands.AccountPair(oldId, newId) + "\n" +
                          Methods.GetLocaleString(lang, "accDone", Ids.Mention(call.From.Id, call.From.FirstName));
                    if (link != null) AccountSuggestions.Log(chatId, call.From, link, call.Message);
                    break;
                case "no":
                    text = Methods.GetLocaleString(lang, "warnReasonCancelled");
                    break;
                default:
                    return;
            }
            Bot.Api.AnswerCallbackQuery(call.Id).Forget();
            if (call.Message != null)
                Bot.Edit(call.Message.Chat.Id, call.Message.MessageId, text, buttons, ParseMode.Html).GetAwaiter().GetResult();
        }

        /// <summary>The answer to whether a new member is someone known: <c>accsug:{group}:{old}:{new}:{yes|no|ban}</c>.</summary>
        [Callback(Trigger = AccountSuggestions.Trigger, GroupAdminOnly = true)]
        public static void AccountSuggestionPressed(CallbackQuery call, string[] args)
        {
            var parts = call.Data.Split(':');
            if (parts.Length != 5 || !long.TryParse(parts[2], out var oldId) || !long.TryParse(parts[3], out var newId)) return;
            AccountSuggestions.PressAsync(call, long.Parse(parts[1]), oldId, newId, parts[4]).GetAwaiter().GetResult();
        }
    }
}
