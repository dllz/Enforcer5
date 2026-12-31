using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Enforcer5.Actions;
using Enforcer5.Data;
using Enforcer5.Models;
using Newtonsoft.Json;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5.Helpers
{
    internal enum ReportState
    {
        /// <summary>No admin has done anything yet.</summary>
        New,
        /// <summary>An admin pressed I'm on it, or wrote in the report's reply chain.</summary>
        Taken,
        /// <summary>An admin asked someone a question, not answered yet.</summary>
        Asked,
        /// <summary>The person asked posted without replying: it may be the answer.</summary>
        MaybeAnswered,
        /// <summary>Someone replied to the admin.</summary>
        Answered,
        /// <summary>An admin did something to the reported member.</summary>
        Acted,
        Solved
    }

    /// <summary>A button as sent, kept so an edit can show it again.</summary>
    internal sealed record ReportButton(string Text, string Data, string Url, KeyboardButtonStyle? Style);

    /// <summary>The report as one admin has it in private.</summary>
    internal sealed class ReportStatusCopy
    {
        public long ChatId { get; set; }
        public int MessageId { get; set; }
        /// <summary>The name of the language it is written in.</summary>
        public string Language { get; set; }
        /// <summary>The report's own text, below the status.</summary>
        public string Text { get; set; }
        public List<List<ReportButton>> Buttons { get; set; } = new();
        /// <summary>What it shows now: an edit that changes nothing is not made.</summary>
        public string Shown { get; set; }
        /// <summary>Edits refused because the message is gone (or, once, was not changed).</summary>
        public int Refused { get; set; }
    }

    /// <summary>Someone who wrote in a report's reply chain.</summary>
    internal sealed record ChainPost(long UserId, string Name, bool Admin);

    /// <summary>One /report or @admin and how it is going. Changed under its own lock.</summary>
    internal sealed class TrackedReport
    {
        public long ChatId { get; set; }
        public int ReportId { get; set; }
        public string Title { get; set; }
        /// <summary>The reported member (or channel), when the report was a reply.</summary>
        public long? TargetId { get; set; }
        public int? TargetMessageId { get; set; }
        public DateTime OpenedUtc { get; set; }

        public ReportState State { get; set; }
        public DateTime ChangedUtc { get; set; }
        public long AdminId { get; set; }
        public string AdminName { get; set; }
        public string AdminUsername { get; set; }
        /// <summary>Acted: the string that says what was done.</summary>
        public string ActionKey { get; set; }
        /// <summary>Solved: when, as shown.</summary>
        public string SolvedAt { get; set; }

        // The latest question an admin asked, and what came back.
        public int? QuestionMessageId { get; set; }
        public DateTime QuestionUtc { get; set; }
        public ChainPost Asker { get; set; }
        public ChainPost Asked { get; set; }
        public string Question { get; set; }
        public bool AnswerWaited { get; set; }
        public ChainPost Answerer { get; set; }
        public string Answer { get; set; }

        /// <summary>The newest message in the chain.</summary>
        public int? LatestMessageId { get; set; }
        /// <summary>The messages of the chain; a reply to one of them belongs to it. Null for the bot's own.</summary>
        public Dictionary<int, ChainPost> Chain { get; set; } = new();
        public List<ReportStatusCopy> Copies { get; set; } = new();

        /// <summary>Goes up with every change; behind it, <see cref="ShownVersion"/> says the copies are out of date.</summary>
        public int Version { get; set; }
        public int ShownVersion { get; set; }

        [JsonIgnore] internal DateTime LastEditUtc;
        [JsonIgnore] internal DateTime DueUtc = DateTime.MaxValue;
        [JsonIgnore] internal readonly SemaphoreSlim Editing = new(1, 1);
    }

    /// <summary>
    /// Keeps the private copies of a /report or @admin up to date (Daniel, 2026-12-31), so each admin sees whether someone is on
    /// it, what it waits for, and can step in: who took it, the question they asked and whether it was answered, what was done.
    /// <list type="bullet">
    /// <item>The reply chain starts at the report, the bot's "Reported!" and admins' replies to the reported message. Telegram
    /// only names the message a reply is to, so every reply to a message of the chain joins it.</item>
    /// <item>An admin's reply with a question mark is a question. When the person asked posts within <see cref="AnswerWithin"/>
    /// without replying, that is shown as a possible answer.</item>
    /// <item>An edit notifies nobody, so the admin who asked gets one private message when the reply comes.</item>
    /// <item>Edits: <see cref="Soon"/> after someone takes the report, acts or solves it, otherwise at most once per
    /// <see cref="EditEvery"/> per report; all of them <see cref="Between"/> apart, a fifth of what the bot may send. None
    /// during a raid except for a solved report; they are made when it ends.</item>
    /// <item>Kept for <see cref="Keep"/>, in memory and in Redis, with the short quotes.</item>
    /// </list>
    /// Nothing here holds up a message or an action, and a failure is reported, never thrown.
    /// </summary>
    internal static class ReportStatus
    {
        internal const string TakeTrigger = "takeflag";
        internal static readonly TimeSpan Keep = TimeSpan.FromHours(48);
        internal static readonly TimeSpan AnswerWithin = TimeSpan.FromMinutes(10);
        internal static readonly TimeSpan Soon = TimeSpan.FromSeconds(1);
        internal static readonly TimeSpan EditEvery = TimeSpan.FromSeconds(30);
        internal static readonly TimeSpan Between = TimeSpan.FromMilliseconds(200);
        private const int MaxQuote = 150;

        private static readonly ConcurrentDictionary<long, ConcurrentDictionary<int, TrackedReport>> Reports = new();
        private static readonly object SlotLock = new();
        private static DateTime _nextSlot;

        // ------------------------------------------------------------------ a report is sent

        /// <summary>A report about to be sent to the admins; replies and actions count from now.</summary>
        internal static TrackedReport Open(Message report)
        {
            Prune();
            var target = report.ReplyToMessage;
            var tracked = new TrackedReport
            {
                ChatId = report.Chat.Id, ReportId = report.MessageId, Title = report.Chat.Title, OpenedUtc = Clock.UtcNow,
                ChangedUtc = Clock.UtcNow, TargetId = target?.SenderChat?.Id ?? target?.From?.Id, TargetMessageId = target?.MessageId
            };
            tracked.Chain[report.MessageId] = Post(report, admin: false);
            Reports.GetOrAdd(tracked.ChatId, _ => new())[tracked.ReportId] = tracked;
            return tracked;
        }

        /// <summary>The text and buttons a copy is sent with: the status above <paramref name="text"/>.</summary>
        internal static (string Text, InlineKeyboardMarkup Markup, ReportStatusCopy Copy) Compose(TrackedReport report, Language lang,
            string text, InlineKeyboardMarkup markup)
        {
            var copy = new ReportStatusCopy
            {
                Language = lang.Name, Text = text,
                Buttons = markup.InlineKeyboard.Select(row => row.Select(b => new ReportButton(b.Text, b.CallbackData, b.Url, b.Style)).ToList()).ToList()
            };
            lock (report)
            {
                var (shown, buttons) = Render(report, copy);
                copy.Shown = Fingerprint(shown, buttons);
                return (shown, buttons, copy);
            }
        }

        internal static void Sent(TrackedReport report, ReportStatusCopy copy, Message sent)
        {
            lock (report)
            {
                copy.ChatId = sent.Chat.Id;
                copy.MessageId = sent.MessageId;
                report.Copies.Add(copy);
                // Something may have happened while the copies went out one by one, and this one not say it.
                var (text, buttons) = Render(report, copy);
                if (copy.Shown != Fingerprint(text, buttons)) report.ShownVersion = report.Version - 1;
                Save(report);
            }
            if (report.Version != report.ShownVersion) Schedule(report, soon: true);
        }

        /// <summary>The bot's "Reported!" in the group: replies to it are about the report.</summary>
        internal static void Confirmed(TrackedReport report, Message confirmation)
        {
            if (confirmation == null) return;
            lock (report)
            {
                report.Chain[confirmation.MessageId] = null;
                Save(report);
            }
        }

        // ------------------------------------------------------------------ what happens

        /// <summary>A new group message from a person. Costs one lookup in a group without a report.</summary>
        internal static void OnMessage(Message message)
        {
            if (message?.From == null || !Reports.TryGetValue(message.Chat.Id, out var here) || here.IsEmpty) return;
            var text = message.Text ?? message.Caption ?? "";
            // Commands say what they did through the action seam.
            if (text.StartsWith('/')) return;
            foreach (var report in here.Values)
            {
                if (message.MessageId <= report.ReportId || Clock.UtcNow - report.OpenedUtc > Keep) continue;
                var parent = message.ReplyToMessage?.MessageId;
                bool inChain, toTarget, maybe;
                lock (report)
                {
                    inChain = parent is { } p && report.Chain.ContainsKey(p);
                    toTarget = !inChain && parent != null && parent == report.TargetMessageId;
                    maybe = parent == null && report.AnswerWaited && report.State is ReportState.Asked or ReportState.Taken &&
                            report.Asked?.UserId == message.From.Id && message.SenderChat == null &&
                            Clock.UtcNow - report.QuestionUtc <= AnswerWithin;
                    // At once, so a reply to this one is seen as part of the chain; who wrote it is filled in below.
                    if (inChain) report.Chain[message.MessageId] = Post(message, admin: false);
                }
                if (inChain || toTarget) Bot.Dispatch(() => RepliedAsync(report, message, parent.Value, text, toTarget), "ReportStatus.Reply");
                else if (maybe) MaybeAnswered(report, message, text);
            }
        }

        private static async Task RepliedAsync(TrackedReport report, Message message, int parentId, string text, bool toTarget)
        {
            var admin = message.SenderChat?.Id == message.Chat.Id ||
                        message.SenderChat == null && await Methods.IsGroupAdminAsync(message.From.Id, message.Chat.Id);
            // Anyone may reply to the reported message about anything; an admin who does is dealing with it.
            if (toTarget && !admin) return;
            var post = Post(message, admin);
            ChainPost tell = null;
            var soon = false;
            lock (report)
            {
                report.Chain.TryGetValue(parentId, out var parent);
                if (toTarget) parent = Post(message.ReplyToMessage, admin: false);
                // The bot's "Reported!" answers the reporter.
                else if (parent == null) report.Chain.TryGetValue(report.ReportId, out parent);
                report.Chain[message.MessageId] = post;
                if (!(report.LatestMessageId > message.MessageId)) report.LatestMessageId = message.MessageId;

                if (admin)
                {
                    var asks = parent is { Admin: false } && parent.UserId != post.UserId && IsQuestion(text);
                    if (asks)
                    {
                        report.QuestionMessageId = message.MessageId;
                        report.QuestionUtc = Clock.UtcNow;
                        (report.Asker, report.Asked, report.Question) = (post, parent, Quote(text));
                        report.AnswerWaited = true;
                        (report.Answerer, report.Answer) = (null, null);
                    }
                    if (report.State != ReportState.Solved && (asks || report.State != ReportState.Acted))
                    {
                        soon = report.State == ReportState.New || report.AdminId != post.UserId;
                        // The admin who waits for an answer adding something still waits.
                        if (asks || report.State is not ReportState.Asked || report.AdminId != post.UserId)
                            Now(report, asks ? ReportState.Asked : ReportState.Taken, message.From, post.Name);
                    }
                }
                else
                {
                    var answers = report.QuestionMessageId != null &&
                                  (parentId == report.QuestionMessageId || report.AnswerWaited && post.UserId == report.Asked?.UserId);
                    if (answers && report.AnswerWaited)
                    {
                        report.AnswerWaited = false;
                        tell = report.Asker;
                    }
                    if (answers || !report.AnswerWaited && parent is { Admin: true })
                    {
                        (report.Answerer, report.Answer) = (post, Quote(text));
                        // A reply to something else an admin said: that question has nothing to do with it.
                        if (!answers) (report.QuestionMessageId, report.Question, report.Asker) = (null, null, parent);
                        if (report.State is not (ReportState.Acted or ReportState.Solved))
                        {
                            report.State = ReportState.Answered;
                            report.ChangedUtc = Clock.UtcNow;
                        }
                    }
                }
                Changed(report);
            }
            Schedule(report, soon);
            if (tell != null) await TellAsync(report, tell, post, Quote(text), message.MessageId);
        }

        private static void MaybeAnswered(TrackedReport report, Message message, string text)
        {
            lock (report)
            {
                report.State = ReportState.MaybeAnswered;
                report.ChangedUtc = Clock.UtcNow;
                (report.Answerer, report.Answer) = (Post(message, admin: false), Quote(text));
                report.Chain[message.MessageId] = report.Answerer;
                report.LatestMessageId = message.MessageId;
                Changed(report);
            }
            Schedule(report, soon: false);
        }

        /// <summary>An action ended (<see cref="ActionSeam"/>): what an admin did to a reported member. Never waits, never throws.</summary>
        internal static void After(ActionResult result)
        {
            var request = result.Applied;
            if (!result.Succeeded || request.ActorId is not { } actor || !Reports.TryGetValue(request.ChatId, out var here)) return;
            // The warn that led to it says it, below.
            if (request.Source == ActionSource.Escalation) return;
            var key = KeyOf(result.Escalation is { Succeeded: true } escalation ? escalation.Applied.Kind : request.Kind);
            if (key == null) return;
            try
            {
                foreach (var report in here.Values)
                {
                    if (Clock.UtcNow - report.OpenedUtc > Keep) continue;
                    var about = report.TargetId is { } target && target == request.TargetId ||
                                request.Kind == ActionKind.Delete && report.TargetMessageId == request.MessageId;
                    if (!about) continue;
                    lock (report)
                    {
                        if (report.State == ReportState.Solved) continue;
                        // Deleting the message after a ban does not hide the ban.
                        if (request.Kind == ActionKind.Delete && report.State == ReportState.Acted) continue;
                        report.ActionKey = key;
                        Now(report, ReportState.Acted, null, NameOf(request.ChatId, actor), actor);
                        Changed(report);
                    }
                    Schedule(report, soon: true);
                }
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Showing the {request.Kind} of {request.TargetId} on the reports of {request.ChatId}");
            }
        }

        private static string KeyOf(ActionKind kind) => kind switch
        {
            ActionKind.Ban or ActionKind.TempBan or ActionKind.BanChannel => "reportDecided_ban",
            ActionKind.Kick => "reportDecided_kick",
            ActionKind.Mute or ActionKind.TempMute => "reportDecided_mute",
            ActionKind.Warn => "reportDecided_warn",
            ActionKind.Prewarn => "reportDecided_prewarn",
            ActionKind.Delete => "reportDecided_delete",
            ActionKind.Unban or ActionKind.Unmute or ActionKind.RemoveWarn or ActionKind.ResetWarns or ActionKind.UnbanChannel =>
                "reportDecided_undo",
            _ => null
        };

        /// <summary>I'm on it. False when the report is no longer followed, or solved.</summary>
        internal static bool Take(long chatId, int reportId, User admin)
        {
            if (Find(chatId, reportId) is not { } report) return false;
            lock (report)
            {
                if (report.State == ReportState.Solved) return false;
                if (report.State == ReportState.Taken && report.AdminId == admin.Id) return true;
                Now(report, ReportState.Taken, admin, admin.FirstName);
                Changed(report);
            }
            Schedule(report, soon: true);
            return true;
        }

        /// <summary>The report was marked solved: every copy says so. False when it is not followed (any more).</summary>
        internal static bool Solved(long chatId, int reportId, User admin, string solvedAt)
        {
            if (Find(chatId, reportId) is not { } report) return false;
            lock (report)
            {
                report.SolvedAt = solvedAt;
                Now(report, ReportState.Solved, admin, admin.FirstName);
                Changed(report);
            }
            Schedule(report, soon: true);
            return true;
        }

        private static TrackedReport Find(long chatId, int reportId) =>
            Reports.TryGetValue(chatId, out var here) && here.TryGetValue(reportId, out var report) &&
            Clock.UtcNow - report.OpenedUtc <= Keep ? report : null;

        private static void Now(TrackedReport report, ReportState state, User admin, string name, long? id = null)
        {
            report.State = state;
            report.ChangedUtc = Clock.UtcNow;
            report.AdminId = admin?.Id ?? id ?? 0;
            report.AdminName = name;
            report.AdminUsername = admin?.Username;
        }

        private static void Changed(TrackedReport report)
        {
            report.Version++;
            Save(report);
        }

        private static void Save(TrackedReport report) =>
            Repositories.ReportStatus.SaveAsync(report).Forget($"Keeping the status of report {report.ReportId} in {report.ChatId}");

        private static string NameOf(long chatId, long userId) =>
            AdminDirectory.Known(chatId)?.FirstOrDefault(m => m.User.Id == userId)?.User.FirstName ?? Detection.DetectionReports.StoredName(userId);

        private static ChainPost Post(Message message, bool admin) => message.SenderChat != null
            ? new ChainPost(message.SenderChat.Id, message.SenderChat.Title, admin)
            : new ChainPost(message.From?.Id ?? 0, message.From?.FirstName, admin);

        internal static bool IsQuestion(string text) => text != null && text.AsSpan().IndexOfAny('?', '؟', '？') >= 0;

        /// <summary>A short, single-line piece of a message; null for one without text.</summary>
        internal static string Quote(string text)
        {
            text = string.Join(' ', (Ids.Strip(text) ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
            if (text.Length == 0) return null;
            if (text.Length <= MaxQuote) return text;
            var end = char.IsHighSurrogate(text[MaxQuote - 1]) ? MaxQuote - 1 : MaxQuote;
            return text[..end] + "…";
        }

        // ------------------------------------------------------------------ what the copies say

        private static XDocument Doc(string language) =>
            (Program.LangaugeList.FirstOrDefault(l => l.Name == language) ?? Program.LangaugeList.First(l => l.Name == "English")).Doc;

        private static (string Text, InlineKeyboardMarkup Markup) Render(TrackedReport report, ReportStatusCopy copy)
        {
            var lang = Doc(copy.Language);
            var link = report.LatestMessageId is { } latest ? Methods.GetChatMessageLink(report.ChatId, latest.ToString()) : null;
            var go = string.IsNullOrEmpty(link)
                ? null
                : InlineKeyboardButton.WithUrl(Methods.GetLocaleString(lang, "reportGoToLatest"), link);
            var quotes = Quotes(report);
            if (report.State == ReportState.Solved)
            {
                var who = Ids.Mention(report.AdminId, report.AdminName) + (report.AdminUsername != null ? $" (@{report.AdminUsername})" : "") +
                          $" {Ids.Mark(report.AdminId)}";
                var solved = "✅ " + Methods.GetLocaleString(lang, "solvedBy", who, report.SolvedAt, report.Title ?? "") + quotes + "\n" +
                             Methods.GetLocaleString(lang, "reportID", report.ReportId);
                var reported = Methods.GetChatMessageLink(report.ChatId, report.ReportId.ToString());
                if (!string.IsNullOrEmpty(reported)) solved += $"\n<a href=\"{reported}\">View Report</a>";
                return (solved, go == null ? null : new InlineKeyboardMarkup(go));
            }
            var rows = copy.Buttons.Select(row => row.Select(b => new InlineKeyboardButton(b.Text)
            {
                CallbackData = b.Data, Url = b.Url, Style = b.Style
            }).ToList()).ToList();
            var last = new List<InlineKeyboardButton>
            {
                InlineKeyboardButton.WithCallbackData(Methods.GetLocaleString(lang, "reportTake"), $"{TakeTrigger}:{report.ChatId}:{report.ReportId}")
            };
            if (go != null) last.Add(go);
            rows.Add(last);
            return (Line(report, lang) + quotes + "\n\n" + copy.Text, new InlineKeyboardMarkup(rows));
        }

        private static string Line(TrackedReport report, XDocument lang)
        {
            // Telegram's app counts the time up itself, so it needs no edits. Put in afterwards: arguments are escaped.
            const string At = "\u0001";
            var admin = Ids.Mention(report.AdminId, report.AdminName);
            var line = report.State switch
            {
                ReportState.New => Methods.GetLocaleString(lang, "reportNobody"),
                ReportState.Taken => Methods.GetLocaleString(lang, "reportOnIt", admin, At),
                ReportState.Asked => Methods.GetLocaleString(lang, "reportAsked", admin, Who(report.Asked), At),
                ReportState.MaybeAnswered => Methods.GetLocaleString(lang, "reportMaybeAnswered", Who(report.Answerer), Who(report.Asker), At),
                ReportState.Answered => Methods.GetLocaleString(lang, "reportAnswered", Who(report.Answerer), Who(report.Asker), At),
                _ => Methods.GetLocaleString(lang, report.ActionKey, admin) + " · " + At
            };
            return line.Replace(At, TempbanList.Time(report.ChangedUtc, "r"));
        }

        private static string Quotes(TrackedReport report)
        {
            var quotes = new StringBuilder();
            if (report.Question != null) quotes.Append(QuoteHtml(report.Asker, report.Question));
            if (report.Answer != null) quotes.Append(QuoteHtml(report.Answerer, report.Answer));
            return quotes.ToString();
        }

        private static string QuoteHtml(ChainPost who, string text) =>
            $"\n<blockquote>{Ids.MentionHtml(who.UserId, who.Name)}: {text.FormatHTML()}</blockquote>";

        private static string Who(ChainPost post) => Ids.Mention(post?.UserId ?? 0, post?.Name);

        private static string Fingerprint(string text, InlineKeyboardMarkup markup) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text + "\n" +
                string.Join("\n", markup?.InlineKeyboard.SelectMany(r => r).Select(b => b.Text + b.Url) ?? Array.Empty<string>()))));

        // ------------------------------------------------------------------ edits

        private static void Schedule(TrackedReport report, bool soon)
        {
            DateTime due;
            lock (report)
            {
                var now = Clock.UtcNow;
                due = now + Soon;
                if (!soon && report.LastEditUtc + EditEvery > due) due = report.LastEditUtc + EditEvery;
                if (report.DueUtc <= due) return; // the edit that waits already shows this too
                report.DueUtc = due;
            }
            Bot.Dispatch(async () =>
            {
                await Clock.Delay(due - Clock.UtcNow);
                await EditAsync(report, due);
            }, "ReportStatus.Edit");
        }

        private static async Task EditAsync(TrackedReport report, DateTime due)
        {
            if (!report.Editing.Wait(0))
            {
                // Whoever holds it may be waiting on the clock: parked, so simulated time can move on.
                Clock.Park();
                try
                {
                    await report.Editing.WaitAsync();
                }
                finally
                {
                    Clock.Unpark();
                }
            }
            try
            {
                int version;
                List<ReportStatusCopy> copies;
                lock (report)
                {
                    if (report.DueUtc == due) report.DueUtc = DateTime.MaxValue;
                    if (report.Version == report.ShownVersion) return;
                    // RaidEnded makes it.
                    if (report.State != ReportState.Solved && Raids.RaidGuard.Quiet(report.ChatId)) return;
                    version = report.Version;
                    report.LastEditUtc = Clock.UtcNow;
                    copies = report.Copies.ToList();
                }
                foreach (var copy in copies) await EditCopyAsync(report, copy);
                lock (report)
                {
                    report.ShownVersion = Math.Max(report.ShownVersion, version);
                    Save(report);
                }
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Updating the copies of report {report.ReportId} in {report.ChatId}");
            }
            finally
            {
                report.Editing.Release();
            }
        }

        private static async Task EditCopyAsync(TrackedReport report, ReportStatusCopy copy)
        {
            await SlotAsync();
            string text, fingerprint;
            InlineKeyboardMarkup markup;
            // Rendered when its turn comes: a report solved meanwhile is never put back.
            lock (report)
            {
                (text, markup) = Render(report, copy);
                fingerprint = Fingerprint(text, markup);
                if (fingerprint == copy.Shown) return;
            }
            try
            {
                await Detection.DetectionReports.PacedAsync(() => Bot.Api.EditMessageText(copy.ChatId, copy.MessageId, text, ParseMode.Html,
                    replyMarkup: markup, linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true }));
                lock (report) (copy.Shown, copy.Refused) = (fingerprint, 0);
            }
            catch (Exception e)
            {
                var kind = TelegramErrors.Classify(e);
                lock (report)
                    // The admin blocked the bot, or deleted the message. The latter reads like "not modified", so it gets another try.
                    if (kind == TelegramErrorKind.ChatGone || kind == TelegramErrorKind.MessageGone && ++copy.Refused >= 2)
                        report.Copies.Remove(copy);
                if (kind is not (TelegramErrorKind.ChatGone or TelegramErrorKind.MessageGone))
                    ErrorReporter.Report(e, $"Updating a copy of report {report.ReportId} in {report.ChatId}");
            }
        }

        /// <summary>Waits for the next of the turns every report's edits and messages share.</summary>
        internal static Task SlotAsync()
        {
            lock (SlotLock)
            {
                var now = Clock.UtcNow;
                var slot = _nextSlot > now ? _nextSlot : now;
                _nextSlot = slot + Between;
                return Clock.Delay(slot - now);
            }
        }

        /// <summary>One private message to the admin who asked: an edit does not notify them.</summary>
        private static async Task TellAsync(TrackedReport report, ChainPost asker, ChainPost answerer, string answer, int messageId)
        {
            ReportStatusCopy copy;
            // Only someone who gets the reports: not an anonymous admin, nor one who turned them off.
            lock (report) copy = report.Copies.FirstOrDefault(c => c.ChatId == asker.UserId);
            if (copy == null) return;
            try
            {
                var lang = Doc(copy.Language);
                var text = Methods.GetLocaleString(lang, "reportAnswerNotice", Who(answerer), report.ReportId);
                if (answer != null) text += QuoteHtml(answerer, answer);
                var link = Methods.GetChatMessageLink(report.ChatId, messageId.ToString());
                await SlotAsync();
                await Detection.DetectionReports.PacedAsync(() => Bot.Api.SendMessage(copy.ChatId, text, ParseMode.Html,
                    replyParameters: new ReplyParameters { MessageId = copy.MessageId },
                    linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true },
                    replyMarkup: string.IsNullOrEmpty(link)
                        ? null
                        : new InlineKeyboardMarkup(InlineKeyboardButton.WithUrl(Methods.GetLocaleString(lang, "goToMessage"), link))));
            }
            catch (Exception e)
            {
                // Expected outcomes (blocked) only go to the log.
                ErrorReporter.Report(e, $"Telling an admin about a reply on report {report.ReportId} in {report.ChatId}");
            }
        }

        /// <summary>A raid is over: the edits held back during it.</summary>
        internal static void RaidEnded(long chatId)
        {
            if (!Reports.TryGetValue(chatId, out var here)) return;
            foreach (var report in here.Values.Where(r => r.Version != r.ShownVersion)) Schedule(report, soon: false);
        }

        // ------------------------------------------------------------------ keeping them

        private static void Prune()
        {
            foreach (var (chatId, here) in Reports)
                foreach (var (id, report) in here)
                    if (Clock.UtcNow - report.OpenedUtc > Keep && here.TryRemove(id, out _))
                        Repositories.ReportStatus.RemoveAsync(chatId, id).Forget($"Forgetting report {id} in {chatId}");
        }

        /// <summary>The reports followed before a restart, and the edits that had not been made yet.</summary>
        internal static async Task LoadAsync()
        {
            try
            {
                foreach (var report in await Repositories.ReportStatus.LoadAsync())
                {
                    if (!Reports.GetOrAdd(report.ChatId, _ => new()).TryAdd(report.ReportId, report)) continue;
                    if (Clock.UtcNow - report.OpenedUtc <= Keep && report.Version != report.ShownVersion) Schedule(report, soon: false);
                }
                Prune();
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Loading the reports being followed");
            }
        }

        internal static void ResetForTests()
        {
            Reports.Clear();
            lock (SlotLock) _nextSlot = default;
        }
    }
}
