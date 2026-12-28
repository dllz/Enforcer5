using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Enforcer5.Models;
using Enforcer5.Storage;
using Newtonsoft.Json;
using StackExchange.Redis;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5.Actions
{
    internal enum NoticeKind { Ban, Tempban, Kick, Ended, List, Unpin }

    /// <summary>
    /// A private message to someone about what was done to them, waiting to be sent. It carries the group's name and link,
    /// since the bot that sends it may not be in the group.
    /// </summary>
    internal sealed record MemberNotice
    {
        public string Id { get; init; }
        public NoticeKind Kind { get; init; }
        public long UserId { get; init; }
        public long ChatId { get; init; }
        public string Title { get; init; }
        /// <summary>Kick and Ended: where they can join again, when the group has a link to give.</summary>
        public string Link { get; init; }
        /// <summary>What the admin gave as the reason; null when the bot acted on its own.</summary>
        public string Reason { get; init; }
        /// <summary>Tempban: when it ends (UTC).</summary>
        public DateTime? UntilUtc { get; init; }
        /// <summary>The language of their Telegram app, when known; else the group's language is used.</summary>
        public string LanguageCode { get; init; }
        /// <summary>List: send one when they have none yet. Otherwise only one that is there is brought up to date.</summary>
        public bool Create { get; init; }
        /// <summary>Unpin: the message.</summary>
        public int MessageId { get; init; }
        /// <summary>The other bot could not write to them and passed it on; it is not passed back.</summary>
        public bool HandedOver { get; init; }
        public DateTime CreatedUtc { get; init; }
        public long Sequence { get; init; }
    }

    /// <summary>
    /// Tells people in private about their bans, tempbans and kicks, and when a ban ended (Daniel, 2026-12-28). On for every
    /// group; <see cref="ConfigFlag.MemberNotices"/> (/menu) turns it off for one. Tempbans also show in a pinned list with
    /// timers (<see cref="TempbanList"/>).
    /// <list type="bullet">
    /// <item>Nothing is said about raids, global bans, /batch, /kickme and silent actions from an admin chat. No admin is
    /// named, and a reason is only given when an admin typed the command.</item>
    /// <item>A bot can only write to someone who started it. The bot that acted tries first and otherwise hands the notice to
    /// the other edition, through that one's queue in Redis: each process has only its own token.</item>
    /// <item>The queue (<c>membernotices:{edition}</c>) survives a restart. It is sent one at a time, at most 10 a second, so
    /// groups keep most of the bot's messages; after a 429 from Telegram they all wait. One older than an hour is dropped.</item>
    /// <item>Redis is only the messenger (Daniel, 2026-12-28): when it is lost, what was waiting is not sent again, and the
    /// list is found again through Telegram.</item>
    /// </list>
    /// </summary>
    internal static class MemberNotices
    {
        internal static readonly TimeSpan DroppedAfter = TimeSpan.FromHours(1);
        /// <summary>How soon a notice the other bot handed over is seen; this bot's own are sent at once.</summary>
        internal static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan Between = TimeSpan.FromMilliseconds(100);
        private const int MaxReason = 500;

        private static readonly Dictionary<long, DateTime> NotBefore = new();
        private static DateTime _pausedUntil;
        private static CancellationTokenSource _wake = new();
        private static long _sequence;

        internal static string OtherEdition => BanHistory.Edition == "premium" ? "normal" : "premium";

        internal static string QueueKey(string edition) => $"membernotices:{edition}";

        // ------------------------------------------------------------------ what happened

        /// <summary>An action ended (<see cref="ActionSeam"/>). Never waits, never throws.</summary>
        internal static void After(ActionResult result)
        {
            var request = result.Applied;
            if (!result.Succeeded || request.TargetId <= 0) return;
            NoticeKind? kind = request.Kind switch
            {
                ActionKind.Ban => NoticeKind.Ban,
                ActionKind.TempBan => NoticeKind.Tempban,
                ActionKind.Kick => NoticeKind.Kick,
                ActionKind.Unban => NoticeKind.Ended,
                _ => null
            };
            if (kind == null) return;
            // Asked here: a silent run is known by the flow of the work, and is over by the time the notice is sent.
            var tell = Tells(request) && !AdminChatRun.IsSilent(request.ChatId);
            if (kind == NoticeKind.Kick && !tell) return;
            var reason = request.Source == ActionSource.Command && request.ActorId != null ? Shorten(request.Reason) : null;
            Bot.Dispatch(() => AddAsync(kind.Value, request.ChatId, request.TargetId, request.UntilUtc, reason, tell), "MemberNotices");
        }

        /// <summary>A tempban ran out, but the bot could not lift it itself: Telegram did at its end.</summary>
        internal static void Expired(long chatId, long userId) =>
            Bot.Dispatch(() => AddAsync(NoticeKind.Ended, chatId, userId, null, null, tell: true), "MemberNotices");

        /// <summary>Their tempban was forgotten because they are back: only the list changes.</summary>
        internal static void Forgotten(long chatId, long userId) =>
            Bot.Dispatch(() => AddAsync(NoticeKind.Ended, chatId, userId, null, null, tell: false), "MemberNotices");

        private static bool Tells(ActionRequest request) =>
            request.Record && request.Source switch
            {
                ActionSource.Raid or ActionSource.GlobalBan or ActionSource.MuteOnJoin or ActionSource.Batch => false,
                // An unban nobody asked for is housekeeping.
                ActionSource.Auto => request.Kind != ActionKind.Unban,
                _ => true
            };

        private static string Shorten(string reason)
        {
            reason = Ids.Strip(reason)?.Trim();
            return string.IsNullOrEmpty(reason) ? null : reason.Length > MaxReason ? reason[..(MaxReason - 1)] + "…" : reason;
        }

        private static async Task AddAsync(NoticeKind kind, long chatId, long userId, DateTime? until, string reason, bool tell)
        {
            MemberNotice notice = null;
            try
            {
                if (tell && GroupConfigs.For(chatId).Flag(ConfigFlag.MemberNotices) && !await IsBotAsync(userId))
                {
                    var (title, link) = await GroupAsync(chatId, withLink: kind is NoticeKind.Kick or NoticeKind.Ended);
                    notice = new MemberNotice
                    {
                        Kind = kind, ChatId = chatId, UserId = userId, Title = title, Link = link, Reason = reason, UntilUtc = until,
                        LanguageCode = await LanguageCodeAsync(userId)
                    };
                    await QueueAsync(BanHistory.Edition, notice);
                }
                // The new tempban's list follows once its notice arrived, from the bot that could send it.
                if (kind != NoticeKind.Kick && (notice == null || kind != NoticeKind.Tempban)) await TempbanList.ChangedAsync(userId, chatId);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Queueing the {kind} notice for {userId} in {chatId}");
                // Redis is not there: once, directly, without the other bot.
                if (notice != null && e is RedisException or TimeoutException)
                {
                    try
                    {
                        await SendAsync(notice);
                    }
                    catch (Exception again) when (TelegramErrors.IsExpected(again))
                    {
                        // Not started, blocked, or a 429: nothing keeps it without Redis.
                    }
                }
            }
        }

        private static async Task<(string Title, string Link)> GroupAsync(long chatId, bool withLink)
        {
            var title = Service.GetCachedGroupTitle(chatId);
            if (!withLink && title.Length > 0) return (title, null);
            var details = await ChatDetails.GetAsync(chatId);
            if (title.Length == 0) title = details?.Title ?? chatId.ToString();
            // As /link: the one an admin saved goes before the public one.
            var link = GroupConfigs.For(chatId).Text(ContentKind.Link);
            if (string.IsNullOrEmpty(link) || link == "no")
                link = string.IsNullOrEmpty(details?.Username) ? null : $"https://t.me/{details.Username}";
            return (title, withLink && IsLink(link) ? link : null);
        }

        internal static bool IsLink(string link) =>
            link != null && !link.Any(char.IsWhiteSpace) && Uri.TryCreate(link, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" && link.Contains("://") && uri.Host.Contains('.');

        /// <summary>A banned bot is not told. Not known: false, and Telegram refuses the message if it is one.</summary>
        private static async Task<bool> IsBotAsync(long userId)
        {
            try
            {
                return PostgresStorage.Ready && await Repositories.MemberHistory.IsBotAsync(userId);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Reading whether {userId} is a bot for a notice");
                return false;
            }
        }

        internal static async Task<string> LanguageCodeAsync(long userId)
        {
            try
            {
                return PostgresStorage.Ready ? await Repositories.MemberHistory.LanguageCodeAsync(userId) : null;
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Reading the language of {userId} for a notice");
                return null;
            }
        }

        // ------------------------------------------------------------------ the queue

        internal static async Task QueueAsync(string edition, MemberNotice notice)
        {
            notice = notice with
            {
                // One list update per person waits at a time: it is built when it is sent.
                Id = notice.Kind == NoticeKind.List ? $"list:{notice.UserId}:{notice.Create}" : Guid.NewGuid().ToString("N"),
                CreatedUtc = Clock.UtcNow, Sequence = Interlocked.Increment(ref _sequence)
            };
            await Redis.db.HashSetAsync(QueueKey(edition), notice.Id, JsonConvert.SerializeObject(notice));
            if (edition == BanHistory.Edition) Interlocked.Exchange(ref _wake, new CancellationTokenSource()).Cancel();
        }

        /// <summary>Passes the notice on to the other bot; false when it came from there.</summary>
        internal static async Task<bool> HandOverAsync(MemberNotice notice)
        {
            if (notice.HandedOver) return false;
            await QueueAsync(OtherEdition, notice with { HandedOver = true });
            return true;
        }

        internal static void Start(CancellationToken stop) =>
            Bot.StartService(async ct =>
            {
                while (!ct.IsCancellationRequested)
                {
                    // Before the queue is read: a notice added after that ends the wait.
                    var wake = Volatile.Read(ref _wake);
                    var wait = await SendQueuedAsync();
                    using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, wake.Token);
                    try
                    {
                        await Clock.WaitAsync(wait, both.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // Something was added.
                    }
                }
            }, stop, "MemberNotices");

        internal static void ResetForTests()
        {
            NotBefore.Clear();
            _pausedUntil = default;
        }

        /// <summary>Sends what waits, oldest first; returns how long until it is worth looking again.</summary>
        private static async Task<TimeSpan> SendQueuedAsync()
        {
            if (_pausedUntil > Clock.UtcNow) return _pausedUntil - Clock.UtcNow;
            var key = QueueKey(BanHistory.Edition);
            var waiting = (await Redis.db.HashGetAllAsync(key) ?? Array.Empty<HashEntry>())
                .Select(e => JsonConvert.DeserializeObject<MemberNotice>(e.Value.ToString()))
                .OrderBy(n => n.CreatedUtc).ThenBy(n => n.Sequence).ToList();
            foreach (var user in NotBefore.Where(n => n.Value <= Clock.UtcNow).Select(n => n.Key).ToList()) NotBefore.Remove(user);
            foreach (var notice in waiting)
            {
                if (NotBefore.ContainsKey(notice.UserId)) continue; // theirs stay in order
                if (Clock.UtcNow - notice.CreatedUtc > DroppedAfter)
                {
                    await Redis.db.HashDeleteAsync(key, notice.Id);
                    LogHelper.Info($"Member notice {notice.Kind} for {notice.UserId}: dropped, waited too long");
                    continue;
                }
                // A list update that comes in while this one is made must not be deleted with it.
                var list = notice.Kind == NoticeKind.List;
                if (list) await Redis.db.HashDeleteAsync(key, notice.Id);
                try
                {
                    await DeliverAsync(notice);
                    if (!list) await Redis.db.HashDeleteAsync(key, notice.Id);
                }
                catch (Exception e) when (TelegramErrors.Classify(e) == TelegramErrorKind.RateLimited)
                {
                    if (list) await PutBackAsync(key, notice);
                    var error = TelegramErrors.Find(e);
                    var again = Clock.UtcNow.AddSeconds(Math.Max(1, error?.Parameters?.RetryAfter ?? 5));
                    if (error is not LocalRateLimitException)
                    {
                        // Telegram's own, in a private chat: the bot as a whole sends too much. Asking for the next person
                        // would only be refused as well.
                        _pausedUntil = again;
                        return again - Clock.UtcNow;
                    }
                    NotBefore[notice.UserId] = again;
                }
                catch (Exception e) when (list && !PostgresStorage.Ready)
                {
                    // The tempbans cannot be read now: the list as soon as they can.
                    LogHelper.Info($"Member notice {notice.Kind} for {notice.UserId}: PostgreSQL is away ({e.Message})");
                    NotBefore[notice.UserId] = Clock.UtcNow + CheckEvery;
                    await PutBackAsync(key, notice);
                }
                catch (Exception e) when (e is not RedisException)
                {
                    ErrorReporter.Report(e, $"Sending the {notice.Kind} notice to {notice.UserId}");
                    if (!list) await Redis.db.HashDeleteAsync(key, notice.Id);
                }
                await Clock.Delay(Between);
            }
            var next = NotBefore.Count == 0 ? CheckEvery : NotBefore.Values.Min() - Clock.UtcNow;
            return next < Between ? Between : next < CheckEvery ? next : CheckEvery;
        }

        private static Task PutBackAsync(string key, MemberNotice notice) =>
            Redis.db.HashSetAsync(key, notice.Id, JsonConvert.SerializeObject(notice), When.NotExists);

        private static async Task DeliverAsync(MemberNotice notice)
        {
            switch (notice.Kind)
            {
                case NoticeKind.List:
                    await TempbanList.UpdateAsync(notice);
                    return;
                case NoticeKind.Unpin:
                    await TempbanList.RemoveAsync(notice.UserId, notice.MessageId);
                    return;
            }
            try
            {
                await SendAsync(notice);
            }
            catch (Exception e) when (TelegramErrors.Classify(e) == TelegramErrorKind.ChatGone)
            {
                // Expected: they never started this bot, or blocked it.
                LogHelper.Info($"Member notice {notice.Kind} for {notice.UserId}: " +
                               (await HandOverAsync(notice) ? "not reachable, handed to the other bot" : "not reachable by either bot"));
                return;
            }
            LogHelper.Info($"Member notice {notice.Kind} for {notice.UserId}: sent");
            if (notice.Kind == NoticeKind.Tempban)
                await QueueAsync(BanHistory.Edition, new MemberNotice
                {
                    Kind = NoticeKind.List, UserId = notice.UserId, ChatId = notice.ChatId, LanguageCode = notice.LanguageCode, Create = true
                });
        }

        // ------------------------------------------------------------------ the message

        internal static XDocument LanguageOf(string code, long chatId) =>
            (Methods.LanguageForCode(Program.LangaugeList, code) ?? Methods.GetGroupLanguage(chatId)).Doc;

        internal static string Text(MemberNotice notice, XDocument lang)
        {
            var text = Methods.GetLocaleString(lang, notice.Kind switch
            {
                NoticeKind.Kick => "noticeKicked",
                NoticeKind.Ended => "noticeEnded",
                _ => "noticeBanned"
            }, notice.Title);
            if (notice.Kind == NoticeKind.Tempban && notice.UntilUtc is { } until) text += "\n" + TempbanList.Ends(until, lang);
            if (notice.Reason != null) text += "\n" + Methods.GetLocaleString(lang, "noticeReason", notice.Reason);
            return text;
        }

        private static async Task SendAsync(MemberNotice notice)
        {
            var lang = LanguageOf(notice.LanguageCode, notice.ChatId);
            var join = notice.Link == null ? null
                : new InlineKeyboardMarkup(InlineKeyboardButton.WithUrl(
                    // A button is plain text: the title as it is.
                    Methods.GetLocaleStringNoFormat(lang, "noticeJoin", notice.Title), notice.Link));
            Task<Message> Send(InlineKeyboardMarkup buttons) => Bot.Api.SendMessage(notice.UserId, Text(notice, lang), ParseMode.Html,
                linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true }, replyMarkup: buttons);
            try
            {
                await Send(join);
            }
            catch (Exception e) when (join != null && TelegramErrors.Classify(e) == TelegramErrorKind.Other &&
                                      TelegramErrors.Find(e)?.Message.Contains("url", StringComparison.OrdinalIgnoreCase) == true)
            {
                // The link an admin saved is not one Telegram takes.
                await Send(null);
            }
        }
    }
}
