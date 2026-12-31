using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Enforcer5.Actions
{
    /// <summary>
    /// Someone's running tempbans in every group of both bots, as one pinned message in their private chat (Daniel,
    /// 2026-12-28). The times are Telegram's own (<c>tg-time</c>), which the app counts down and shows in their time zone, so
    /// it is only edited when a tempban starts or ends.
    /// <para>
    /// It is always built from the schedule in PostgreSQL. Redis only knows which bot holds it and its message id
    /// (<c>membernotices:list:{user}</c>), since only that bot can edit it. When that is lost, the bot looks at what is
    /// pinned in the chat and takes its own list over again.
    /// </para>
    /// </summary>
    internal static class TempbanList
    {
        private const int MaxShown = 25;
        private static readonly TimeSpan KeptAfterLast = TimeSpan.FromDays(1);

        internal static string HeldKey(long userId) => $"membernotices:list:{userId}";

        private sealed record Held(string Edition, int MessageId)
        {
            internal bool Ours => Edition == BanHistory.Edition;
        }

        private static async Task<Held> HeldAsync(long userId)
        {
            var parts = (await Redis.db.StringGetAsync(HeldKey(userId))).ToString()?.Split(':');
            return parts?.Length == 2 && int.TryParse(parts[1], out var id) ? new Held(parts[0], id) : null;
        }

        private static Task HoldAsync(long userId, int messageId, IReadOnlyList<UserTempban> tempbans)
        {
            var kept = tempbans.Max(t => t.UntilUtc) - Clock.UtcNow + KeptAfterLast;
            return Redis.db.StringSetAsync(HeldKey(userId), $"{BanHistory.Edition}:{messageId}",
                kept < TimeSpan.FromDays(400) ? kept : TimeSpan.FromDays(400));
        }

        /// <summary>Their tempbans changed: the list, if they have one, is brought up to date by the bot that holds it.</summary>
        internal static async Task ChangedAsync(long userId, long chatId)
        {
            if (await HeldAsync(userId) is not { } held) return;
            await MemberNotices.QueueAsync(held.Edition, new MemberNotice
            {
                Kind = NoticeKind.List, UserId = userId, ChatId = chatId, LanguageCode = await MemberNotices.LanguageCodeAsync(userId)
            });
        }

        /// <summary>Running tempbans from both editions, one per group, soonest first.</summary>
        private static async Task<IReadOnlyList<UserTempban>> TempbansAsync(long userId)
        {
            var all = new List<UserTempban>();
            foreach (var repository in Repositories.TempbansOfBothEditions)
                all.AddRange(await repository.OfUserAsync(userId, Clock.UtcNow));
            return all.GroupBy(t => t.ChatId).Select(g => g.MaxBy(t => t.UntilUtc)).OrderBy(t => t.UntilUtc).ToList();
        }

        // ------------------------------------------------------------------ the text

        /// <summary>"Ends in 3 hours (Mon 28.12.26, 21:40)": both parts filled in by their app.</summary>
        internal static string Ends(DateTime untilUtc, XDocument lang)
        {
            // Put in afterwards: GetLocaleString escapes what it is given.
            const string Left = "\u0001", At = "\u0002";
            return Methods.GetLocaleString(lang, "noticeEnds", Left, At).Replace(Left, Time(untilUtc, "r")).Replace(At, Time(untilUtc, "wdt"));
        }

        /// <summary>A time the Telegram app fills in: <c>r</c> counts ("3 minutes ago"), <c>wdt</c> is the date and time.</summary>
        internal static string Time(DateTime utc, string format)
        {
            var unix = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();
            // What an app too old for the tag shows.
            var plain = utc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";
            // A few old tempbans end centuries from now, which Telegram has no date for.
            return unix > int.MaxValue ? plain : $"<tg-time unix=\"{unix}\" format=\"{format}\">{plain}</tg-time>";
        }

        private static string Text(IReadOnlyList<UserTempban> tempbans, XDocument lang)
        {
            if (tempbans.Count == 0) return Methods.GetLocaleString(lang, "noticeNone");
            var groups = tempbans.Take(MaxShown).Select(t =>
            {
                var title = Service.GetCachedGroupTitle(t.ChatId);
                return $"<b>{(title.Length > 0 ? title : t.ChatId.ToString()).FormatHTML()}</b>\n{Ends(t.UntilUtc, lang)}";
            });
            return Methods.GetLocaleString(lang, "noticeListTitle") + "\n\n" + string.Join("\n\n", groups) +
                   (tempbans.Count > MaxShown ? "\n\n…" : "");
        }

        // ------------------------------------------------------------------ keeping it

        /// <summary>
        /// Brings the list up to date, or sends the first one. Throws what Telegram says about a rate limit, so the
        /// notice is tried again.
        /// </summary>
        internal static async Task UpdateAsync(MemberNotice notice)
        {
            var userId = notice.UserId;
            var held = await HeldAsync(userId);
            if (held is { Ours: false })
            {
                if (!notice.HandedOver)
                {
                    await MemberNotices.QueueAsync(held.Edition, notice);
                    return;
                }
                held = null; // the other bot could not
            }
            if (held == null && !notice.Create) return;
            var tempbans = await TempbansAsync(userId);
            var lang = MemberNotices.LanguageOf(notice.LanguageCode, notice.ChatId);
            try
            {
                var messageId = held?.MessageId ?? await PinnedAsync(userId);
                if (messageId is { } there && await EditAsync(userId, there, Text(tempbans, lang)))
                {
                    if (tempbans.Count > 0)
                    {
                        await HoldAsync(userId, there, tempbans);
                        return;
                    }
                    await UnpinAsync(userId, there);
                    await Redis.db.KeyDeleteAsync(HeldKey(userId));
                    return;
                }
                if (tempbans.Count == 0)
                {
                    await Redis.db.KeyDeleteAsync(HeldKey(userId));
                    return;
                }
                var sent = await Bot.Api.SendMessage(userId, Text(tempbans, lang), ParseMode.Html,
                    linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true }, disableNotification: true);
                await HoldAsync(userId, sent.MessageId, tempbans);
                await PinAsync(userId, sent.MessageId);
            }
            catch (Exception e) when (TelegramErrors.Classify(e) == TelegramErrorKind.ChatGone)
            {
                // They blocked this bot since: the other one takes over, with a list of its own.
                if (held != null) await Redis.db.KeyDeleteAsync(HeldKey(userId));
                if (tempbans.Count > 0) await MemberNotices.HandOverAsync(notice with { Create = true });
            }
        }

        /// <summary>
        /// /mytempbans: a new list, pinned instead of the one before, whichever bot had that. Sent as every private answer
        /// is, so someone in a group who never started the bot is told to.
        /// </summary>
        internal static async Task ShowAsync(Update update, XDocument lang)
        {
            var userId = update.Message.From.Id;
            var tempbans = await TempbansAsync(userId);
            var before = await HeldAsync(userId);
            before ??= await PinnedAsync(userId) is { } lost ? new Held(BanHistory.Edition, lost) : null;
            var sent = Bot.SendToPm(Text(tempbans, lang), update);
            if (sent == null || sent.Chat.Id != userId) return;
            if (update.Message.Chat.Type != ChatType.Private) Bot.SendReply(Methods.GetLocaleString(lang, "botPm"), update);

            if (tempbans.Count > 0)
            {
                await HoldAsync(userId, sent.MessageId, tempbans);
                await PinAsync(userId, sent.MessageId);
            }
            else await Redis.db.KeyDeleteAsync(HeldKey(userId));
            if (before == null) return;
            if (before.Ours) await RemoveAsync(userId, before.MessageId);
            else
                await MemberNotices.QueueAsync(before.Edition,
                    new MemberNotice { Kind = NoticeKind.Unpin, UserId = userId, MessageId = before.MessageId });
        }

        /// <summary>Takes an old list away: deleted, or only unpinned when it is too old for that.</summary>
        internal static async Task RemoveAsync(long userId, int messageId)
        {
            try
            {
                await Bot.Api.DeleteMessage(userId, messageId);
            }
            catch (Exception e) when (TelegramErrors.Classify(e) is not TelegramErrorKind.RateLimited)
            {
                // Older than 48 hours, gone, or they blocked the bot.
                await UnpinAsync(userId, messageId);
            }
        }

        // Their list, when Redis no longer knows it: the newest pinned message, if this bot wrote it and it is a list.
        private static async Task<int?> PinnedAsync(long userId)
        {
            try
            {
                var pinned = (await Bot.Api.GetChat(userId)).PinnedMessage;
                return pinned != null && pinned.From?.Id == Bot.Me.Id && IsList(pinned.Text) ? pinned.MessageId : null;
            }
            catch (Exception e) when (TelegramErrors.IsExpected(e))
            {
                return null; // not started: sending says so
            }
        }

        private static bool IsList(string text) =>
            text != null && Program.LangaugeList.Any(l =>
                CommandMenus.Plain(l.Doc, "noticeListTitle") is { } title && Service.PlainText(text).StartsWith(Service.PlainText(title), StringComparison.Ordinal));

        // False: it is gone, a new one is needed.
        private static async Task<bool> EditAsync(long userId, int messageId, string text)
        {
            try
            {
                await Bot.Api.EditMessageText(userId, messageId, text, ParseMode.Html,
                    linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true });
                return true;
            }
            catch (Exception e) when (TelegramErrors.Classify(e) == TelegramErrorKind.MessageGone)
            {
                return TelegramErrors.Find(e).Message.Contains("not modified", StringComparison.OrdinalIgnoreCase);
            }
        }

        private static async Task PinAsync(long userId, int messageId)
        {
            try
            {
                await Bot.Api.PinChatMessage(userId, messageId, disableNotification: true);
            }
            catch (Exception e)
            {
                // The list is there all the same.
                if (!TelegramErrors.IsExpected(e)) ErrorReporter.Report(e, $"Pinning the tempban list of {userId}");
            }
        }

        private static async Task UnpinAsync(long userId, int messageId)
        {
            try
            {
                await Bot.Api.UnpinChatMessage(userId, messageId);
            }
            catch (Exception e)
            {
                // They unpinned or deleted it, or blocked the bot.
                if (!TelegramErrors.IsExpected(e)) ErrorReporter.Report(e, $"Unpinning the tempban list of {userId}");
            }
        }
    }
}
