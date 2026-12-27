using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Enforcer5.Attributes;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Enforcer5
{
    public static partial class Commands
    {
        /// <summary>The most joins, and the most names, one message lists.</summary>
        private const int HistoryLines = 15;
        private const int HistoryNameLength = 40;

        /// <summary>/history by reply, id or @username: the same as History under /user.</summary>
        [Command(Trigger = "history", InGroupOnly = true, GroupAdminOnly = true)]
        public static void History(Update update, string[] args)
        {
            var chat = update.Message.Chat;
            var lang = Methods.GetGroupLanguage(update.Message, true).Doc;
            long userId;
            try
            {
                userId = Methods.GetUserId(update, args);
            }
            catch (Exception e) when (e.Message is "UnableToResolveId" or "UnableToResolveUsername")
            {
                // Someone the bot has never seen, or a typo.
                Bot.SendReply(Methods.GetLocaleString(lang, "UnableToGetID"), update);
                return;
            }
            IReadOnlyList<string> texts;
            try
            {
                texts = UserHistoryTexts(chat.Id, userId, chat.Title, lang);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Showing a member's history");
                Bot.SendReply(Methods.GetLocaleString(lang, "failed"), update);
                return;
            }
            foreach (var text in texts) Bot.SendPrivately(update, lang, text);
            Service.LogCommand(update, update.Message.Text);
        }

        /// <summary>The history of the account, then of the same person's other accounts here (<see cref="Accounts.AccountLinks"/>), a message each.</summary>
        internal static IReadOnlyList<string> UserHistoryTexts(long chatId, long userId, string title, XDocument lang) =>
            new[] { userId }.Concat(Accounts.AccountLinks.Others(chatId, userId)).Take(5)
                .Select(id => UserHistoryText(Repositories.MemberHistory.GetAsync(chatId, id).GetAwaiter().GetResult(), id, title, lang)
                              + (id == userId ? LinkedAccountsText(chatId, userId, lang) : ""))
                .ToList();

        /// <summary>When someone joined the group and what they were called (Daniel, 2026-12-22), as an admin gets it in private.</summary>
        internal static string UserHistoryText(MemberHistory history, long userId, string title, XDocument lang)
        {
            static string When(DateTime utc) => Methods.ToDisplay(utc).ToString("yyyy-MM-dd HH:mm");
            static string Short(string text) => text == null || text.Length <= HistoryNameLength ? text : text[..HistoryNameLength].TrimEnd('\uD83C', '\uD83D', '\uD83E') + "…";
            var lines = new List<string>
            {
                Methods.GetLocaleString(lang, "userHistoryTitle", Ids.Named(userId, Short(history?.Names.FirstOrDefault()?.Name)), title ?? "")
            };
            void Section<T>(string key, IReadOnlyList<T> all, Func<T, string> line)
            {
                lines.Add("\n" + Methods.GetLocaleString(lang, key));
                if (all.Count == 0) lines.Add(Methods.GetLocaleString(lang, "userHistoryNone"));
                lines.AddRange(all.Take(HistoryLines).Select(e => $"• {line(e)}"));
                if (all.Count > HistoryLines) lines.Add(Methods.GetLocaleString(lang, "userHistoryMore", all.Count - HistoryLines));
            }
            string How(PastJoin join)
            {
                var by = join.AddedById is { } id ? Ids.Named(id, Short(join.AddedByName)) : null;
                return join.Source switch
                {
                    "added" when by != null => Methods.GetLocaleString(lang, "userHistoryAdded", by),
                    // A link with someone else behind it asked for approval (so stored before 2026-12-22).
                    "request" => Methods.GetLocaleString(lang, "userHistoryRequest"),
                    "link" when by != null => Methods.GetLocaleString(lang, "userHistoryRequest"),
                    "link" => Methods.GetLocaleString(lang, "userHistoryLink"),
                    _ => null
                };
            }
            Section("userHistoryJoins", history?.Joins ?? Array.Empty<PastJoin>(), j =>
                When(j.AtUtc) + (How(j) is { } how ? $": {how}" : "") + (string.IsNullOrEmpty(j.LinkName) ? "" : $" ({Short(j.LinkName).FormatHTML()})"));
            if (history?.LastLeftUtc is { } left) lines.Add(Methods.GetLocaleString(lang, "userHistoryLeft", When(left)));
            Section("userHistoryNames", history?.Names ?? Array.Empty<PastName>(), n =>
                $"{When(n.FromUtc)}: {Short(n.Name).FormatHTML()}" + (string.IsNullOrEmpty(n.Username) ? "" : $" (@{n.Username.TrimStart('@')})"));
            return string.Join("\n", lines);
        }
    }

    public static partial class CallBacks
    {
        /// <summary>History under /user: in private, since the group need not read it.</summary>
        [Callback(Trigger = "userhistory", GroupAdminOnly = true)]
        public static void UserHistory(CallbackQuery call, string[] args)
        {
            if (args.Length < 3 || !long.TryParse(args[2], out var userId)) return;
            var chatId = long.Parse(args[1]);
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            string answer;
            try
            {
                foreach (var text in Commands.UserHistoryTexts(chatId, userId, Commands.GroupTitle(chatId), lang))
                    Bot.Api.SendMessage(call.From.Id, text, ParseMode.Html,
                        linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true }).GetAwaiter().GetResult();
                answer = "botPm";
            }
            catch (Exception e) when (Bot.AsApiError(e)?.ErrorCode == 403)
            {
                answer = "startMe"; // never started the bot, or blocked it
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Showing a member's history");
                answer = "failed";
            }
            Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, answer), showAlert: answer != "botPm").Forget();
        }
    }
}
