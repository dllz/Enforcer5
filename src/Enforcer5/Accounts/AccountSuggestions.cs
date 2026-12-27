using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Enforcer5.Data;
using Enforcer5.Detection;
using Enforcer5.Helpers;
using Enforcer5.Storage;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5.Accounts
{
    /// <summary>
    /// Asks a group's admins whether someone who just joined is a member they know under an earlier account (Daniel,
    /// 2026-12-27), where Detection's reports go and only in its pilot groups. What counts, strongest first
    /// (<see cref="Judge"/>):
    /// <list type="number">
    /// <item>the same username, whatever became of the other account: only one account can have it at a time. Not proof
    /// (once free, anyone can take it), so an admin always decides;</item>
    /// <item>the same name, and the other account was deleted;</item>
    /// <item>the same name, long enough, held for a week and by nobody else here, and the other account left, was
    /// banned or has been silent for two weeks. People rename themselves for special games: those names are held
    /// briefly, by accounts still active.</item>
    /// </list>
    /// Each pair is asked about once, whichever edition sees the join first, and each joiner at most once in
    /// <see cref="AskEvery"/>.
    /// </summary>
    internal static class AccountSuggestions
    {
        internal const string Trigger = "accsug";

        internal static readonly TimeSpan AskEvery = TimeSpan.FromDays(60);
        internal static readonly TimeSpan NameHeld = TimeSpan.FromDays(7);
        internal static readonly TimeSpan Silent = TimeSpan.FromDays(14);
        internal static readonly TimeSpan KnownFor = TimeSpan.FromDays(1);
        internal const int NameLetters = 6;

        /// <summary>With this many messages here the joiner is known themselves, and the other account was if it had them.</summary>
        internal const int KnownMessages = 20;

        /// <summary>The most accounts Telegram is asked about for one join.</summary>
        private const int MaxLookups = 5;

        private static readonly TimeSpan SameJoin = TimeSpan.FromMinutes(2);
        private static readonly ConcurrentDictionary<(long Chat, long User), DateTime> Seen = new();

        /// <summary>What became of the other account.</summary>
        internal sealed record Standing(bool Deleted, bool Left, bool Banned, bool Admin);

        /// <summary>Someone joined; the same join seen as a message and as a member update is looked at once.</summary>
        internal static void OnJoin(long chatId, User person)
        {
            if (person == null || person.IsBot || !PostgresStorage.Ready || !DetectionPilot.Includes(chatId) || Raids.RaidGuard.Quiet(chatId)) return;
            var now = Clock.UtcNow;
            if (Seen.TryGetValue((chatId, person.Id), out var at) && now - at < SameJoin) return;
            Seen[(chatId, person.Id)] = now;
            if (Seen.Count > 5000)
                foreach (var old in Seen.Where(s => now - s.Value >= SameJoin).Select(s => s.Key).ToList()) Seen.TryRemove(old, out _);
            Bot.Dispatch(() => CheckAsync(chatId, person), "AccountSuggestions");
        }

        private static async Task CheckAsync(long chatId, User person)
        {
            try
            {
                if (AccountLinks.Of(chatId, person.Id) != null) return;
                var name = $"{person.FirstName} {person.LastName}".Trim();
                var now = Clock.UtcNow;
                // Someone first seen here today is no one's earlier account: raiders share names, and Telegram would be
                // asked about each of them.
                var earlier = (await Repositories.AccountLinks.EarlierAsync(chatId, person.Id, name, person.Username, now))
                    .Where(e => now - e.Account.FirstSeenUtc >= KnownFor).ToList();
                if (earlier.Count == 0 || Raids.RaidGuard.Quiet(chatId)) return;
                if (await Repositories.AccountLinks.AccountAsync(chatId, person.Id) is { } known && known.Messages >= KnownMessages) return;
                if (await Repositories.DetectionReports.LatestJoinQuestionAsync(chatId, person.Id, new DateTimeOffset(now - AskEvery, TimeSpan.Zero)) != null) return;

                (EarlierAccount Account, Standing Standing, int Strength) best = default;
                foreach (var candidate in earlier.OrderByDescending(e => e.SameUsername).Take(MaxLookups))
                {
                    var standing = await StandingAsync(chatId, candidate.Account);
                    var strength = Judge(candidate, standing, name.Count(char.IsLetter), now);
                    if (strength > best.Strength) best = (candidate, standing, strength);
                }
                if (best.Strength == 0) return;
                var old = best.Account.Account;
                if (!AccountLinks.CanJoin(chatId, old.Id, person.Id) || !await Repositories.AccountLinks.SuggestAsync(chatId, old.Id, person.Id, now)) return;

                var lang = Methods.GetGroupLanguage(chatId).Doc;
                var data = $"{Trigger}:{chatId}:{old.Id}:{person.Id}";
                var copies = await DetectionReports.SendAsync(chatId,
                    Text(lang, await DetectionReports.TitleAsync(chatId), person.Id, name, best.Account, best.Standing, best.Strength, now),
                    new InlineKeyboardMarkup(new[]
                    {
                        new[] { new InlineKeyboardButton(Methods.GetLocaleString(lang, "accSame"), $"{data}:yes") { Style = ButtonStyles.Positive } },
                        new[]
                        {
                            InlineKeyboardButton.WithCallbackData(Methods.GetLocaleString(lang, "accNotSame"), $"{data}:no"),
                            InlineKeyboardButton.WithCallbackData(Methods.GetLocaleString(lang, "ban"), $"{data}:ban")
                        }
                    }));
                await Repositories.DetectionReports.AddCopiesAsync(ReportKey.ForJoin(chatId, person.Id,
                    DateTimeOffset.FromUnixTimeSeconds(new DateTimeOffset(now, TimeSpan.Zero).ToUnixTimeSeconds())), copies);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Looking for an earlier account of {person.Id} in {chatId}");
            }
        }

        /// <summary>3 strong, 2 likely, 1 possible, 0 not worth asking about. Pure, for tests.</summary>
        internal static int Judge(EarlierAccount earlier, Standing standing, int letters, DateTime now)
        {
            if (earlier.SameUsername) return 3;
            if (!earlier.SameName || standing.Admin) return 0;
            if (standing.Deleted) return 2;
            var gone = standing.Left || standing.Banned || now - earlier.Account.LastActiveUtc >= Silent;
            return gone && letters >= NameLetters && earlier.NameHolders == 1 && earlier.NameHeldFor >= NameHeld &&
                   earlier.Account.Messages >= KnownMessages
                ? 1
                : 0;
        }

        /// <summary>
        /// What Telegram says of the account, with what is stored where it does not know them any more. A deleted account
        /// has no name left: Telegram answers with an empty one (139 stored on 2026-12-27, none with a username).
        /// </summary>
        private static async Task<Standing> StandingAsync(long chatId, GroupAccount account)
        {
            try
            {
                var member = await Bot.Api.GetChatMember(chatId, account.Id);
                return new Standing(string.IsNullOrWhiteSpace(member.User.FirstName) || member.User.FirstName == "Deleted Account",
                    member is ChatMemberLeft, member is ChatMemberBanned || account.Banned, member is ChatMemberAdministrator or ChatMemberOwner);
            }
            catch (Exception e)
            {
                // "member not found" and the like are answers too; anything else is reported, and what is stored decides.
                if (TelegramErrors.Classify(e) == TelegramErrorKind.Other) ErrorReporter.Report(e, $"Looking up {account.Id} in {chatId}");
                return new Standing(account.Name == "", account.Left, account.Banned, false);
            }
        }

        private static string Text(XDocument lang, string title, long newId, string newName, EarlierAccount earlier, Standing standing,
            int strength, DateTime now)
        {
            static string Mark(bool yes) => yes ? "✅" : "➖";
            var old = earlier.Account;
            // The current name of a deleted account is empty: the one they share says more.
            var oldName = !string.IsNullOrWhiteSpace(old.Name) ? old.Name : earlier.SameName ? newName : DetectionReports.StoredName(old.Id);
            return Methods.GetLocaleString(lang, "accSuggest", Ids.Named(newId, newName), title, Ids.Named(old.Id, oldName),
                new string('●', strength) + new string('○', 3 - strength), Mark(earlier.SameUsername), Mark(earlier.SameName),
                Mark(standing.Deleted), Mark(standing.Left), Mark(standing.Banned), Mark(newId > old.Id),
                (int)Math.Max(0, (now - old.LastActiveUtc).TotalDays));
        }

        internal static async Task PressAsync(CallbackQuery call, long chatId, long oldId, long newId, string answer)
        {
            var decision = answer switch { "yes" => "joined", "no" => "declined", "ban" => "ban", _ => null };
            if (decision == null) return;
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            var now = Clock.UtcNow;
            var asked = await Repositories.DetectionReports.LatestJoinQuestionAsync(chatId, newId, new DateTimeOffset(now - AskEvery, TimeSpan.Zero));
            if (asked == null)
            {
                await Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "reportGone"));
                return;
            }
            // Joined with /joinaccounts meanwhile, or one of them to another account.
            var already = AccountLinks.Of(chatId, newId) is { } link && link.OldId == oldId && link.NewId == newId;
            if (asked.Decision == null && decision == "joined" && !already && !AccountLinks.CanJoin(chatId, oldId, newId))
            {
                await Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "accRefused"), showAlert: true);
                return;
            }
            var (standing, by) = asked.Decision != null
                ? (asked.Decision, asked.DecidedBy)
                : await Repositories.DetectionReports.DecideAsync(asked.Key, decision, call.From.Id, new DateTimeOffset(now, TimeSpan.Zero));
            if (asked.Decision == null && standing == decision && by == call.From.Id)
                switch (decision)
                {
                    case "joined":
                        if (!already && await AccountLinks.JoinAsync(chatId, oldId, newId, "suggestion", call.From.Id) is { } joined)
                            Log(chatId, call.From, joined, call.Message);
                        break;
                    case "declined":
                        await Repositories.AccountLinks.DeclineAsync(chatId, oldId, newId, call.From.Id, now);
                        break;
                    case "ban":
                        Methods.BanUser(chatId, newId, lang, "Banned under another account", call.From.Id, stat: "ban");
                        break;
                }
            await Bot.Api.AnswerCallbackQuery(call.Id);
            var who = by is { } id ? Ids.Mention(id, DetectionReports.StoredName(id)) : "?";
            await DetectionReports.EditAsync(asked.Copies, Commands.AccountPair(oldId, newId) + "\n" + (standing switch
            {
                "joined" => Methods.GetLocaleString(lang, "accDone", who),
                "declined" => Methods.GetLocaleString(lang, "accDeclined", who),
                _ => DetectionReports.DecisionLine(lang, standing, by)
            }), null);
        }

        /// <summary>One line in the group's log channel for a join, as the command that does it.</summary>
        /// <param name="answered">What the admin pressed, linked to unless it is in their private chat.</param>
        internal static void Log(long chatId, User admin, AccountLink link, Message answered) =>
            Service.LogCommand(chatId, admin.Id, admin.FirstName, DetectionReports.TitleAsync(chatId).GetAwaiter().GetResult(),
                $"/joinaccounts {link.OldId} {link.NewId}", Ids.Named(link.NewId, DetectionReports.StoredName(link.NewId)),
                linkMessageId: answered?.MessageId, linkChatId: answered?.Chat.Id);

        internal static void ResetForTests() => Seen.Clear();
    }
}
