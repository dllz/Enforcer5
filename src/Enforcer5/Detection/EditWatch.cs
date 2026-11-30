using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Enforcer5.Helpers;
using Enforcer5.Storage;
using Telegram.Bot.Types;

namespace Enforcer5.Detection
{
    /// <summary>
    /// What happens after an edit the rules flagged (Daniel, 2026-11-30; <see cref="EditCheck.Decide"/>):
    /// <list type="bullet">
    /// <item>a member reports the edited post (/report or @admin in reply to it), then or later: <c>edit_reported</c>, which
    /// deletes it for safety (the group's choice, on by default) and adds to the member's report;</item>
    /// <item>a risky edit to a recent post (a clean swap, a link added) is watched for <see cref="Window"/>: when at least
    /// <see cref="SeenBy"/> trusted members (established, approved or admins) posted in the group since and nobody reported
    /// it, it was seen and left at its score; otherwise nobody was around, and <c>edit_unseen</c> asks the admins to look.</item>
    /// </list>
    /// Watches are kept in memory and found again after a restart from <c>detections</c> (evidence <c>watch</c>); who posted
    /// before the restart is not, so a resumed watch only counts who posted since.
    /// </summary>
    internal static class EditWatch
    {
        internal static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
        internal const int SeenBy = 2;

        /// <summary>How long a flagged edit can still be reported into deletion: Telegram keeps a member's edits open 48 hours.</summary>
        internal static readonly TimeSpan ReportableFor = TimeSpan.FromDays(3);

        /// <summary>How often the service looks for watches that are over: they end at most this late.</summary>
        internal static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);

        private sealed class Pending
        {
            internal long ChatId;
            internal long MessageId;
            internal DateTime Due;
            internal long UserId;
            internal Message Message;
            internal DateTime EditedAt;
            internal bool Done;
        }

        private static readonly ConcurrentDictionary<(long Chat, long Message), Pending> Watches = new();
        private static readonly TimeSpan Idle = TimeSpan.FromHours(1);
        private static CancellationTokenSource _wake = new();

        private static void WakeUp() => Interlocked.Exchange(ref _wake, new CancellationTokenSource()).Cancel();
        private static readonly ConcurrentDictionary<(long Chat, long Message), (long UserId, DateTime At)> FlaggedPosts = new();
        private static readonly ConcurrentDictionary<(long Chat, long Message), byte> Reported = new();

        /// <summary>An edit the rules flagged: a member's report of the post can delete it.</summary>
        internal static void Flagged(long chatId, long messageId, long userId)
        {
            var now = Clock.UtcNow;
            FlaggedPosts[(chatId, messageId)] = (userId, now);
            if (FlaggedPosts.Count > 50_000)
                foreach (var (key, value) in FlaggedPosts)
                    if (now - value.At > ReportableFor) FlaggedPosts.TryRemove(key, out _);
        }

        /// <summary>Ends the watches that are over, every <see cref="Tick"/>.</summary>
        internal static void Start(CancellationToken stop) =>
            Bot.StartService(async ct =>
            {
                while (!ct.IsCancellationRequested)
                {
                    await EndDueAsync();
                    // A long wait while nothing is watched (most of the time); a new watch ends it.
                    if (!Watches.IsEmpty)
                    {
                        await Clock.WaitAsync(Tick, ct);
                        continue;
                    }
                    var wake = _wake;
                    using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, wake.Token);
                    try
                    {
                        if (Watches.IsEmpty) await Clock.WaitAsync(Idle, both.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // A watch started.
                    }
                }
            }, stop, "EditWatch");

        /// <summary>Starts watching an edit to a recent post; see the class.</summary>
        internal static void Watch(long chatId, long userId, Message message, DateTime editedAt)
        {
            Watches[(chatId, message.MessageId)] = new Pending
            {
                ChatId = chatId, MessageId = message.MessageId, Due = editedAt + Window, UserId = userId, Message = message, EditedAt = editedAt
            };
            WakeUp();
        }

        internal static async Task EndDueAsync()
        {
            var now = Clock.UtcNow;
            foreach (var (key, pending) in Watches)
            {
                if (pending.Due > now) continue;
                lock (pending)
                {
                    if (pending.Done) continue;
                    pending.Done = true;
                }
                Watches.TryRemove(key, out _);
                await EndAsync(pending);
            }
        }

        private static async Task EndAsync(Pending pending)
        {
            var (chatId, messageId) = (pending.ChatId, pending.MessageId);
            try
            {
                var seen = await SeenAsync(chatId, pending.EditedAt, pending.UserId);
                if (seen >= SeenBy) return;
                var lang = Methods.GetGroupLanguage(chatId).Doc;
                var hit = new SignHit(SignCatalog.EditUnseen.Name, System.Text.Json.JsonSerializer.Serialize(new { seen_by = seen }))
                {
                    Detail = Methods.GetLocaleStringNoFormat(lang, "editUnseenDetail"),
                    MessageId = messageId,
                    Delete = false
                };
                await DetectionEngine.HitAsync(chatId, pending.UserId, pending.Message, hit);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Watching an edit in {chatId}");
            }
        }

        /// <summary>How many trusted members other than the editor posted since the edit, up to <see cref="SeenBy"/>.</summary>
        private static async Task<int> SeenAsync(long chatId, DateTime since, long editor)
        {
            var seen = 0;
            foreach (var userId in EditAudience.PostersSince(chatId, since, editor))
            {
                if (AdminDirectory.IsKnownAdmin(chatId, userId) ||
                    await MemberTrust.OfAsync(chatId, userId) is TrustLevel.Established or TrustLevel.Approved or TrustLevel.Admin)
                    seen++;
                if (seen >= SeenBy) break;
            }
            return seen;
        }

        /// <summary>
        /// A member reported <paramref name="reported"/> (/report or @admin in reply to it): when it is an edit the rules
        /// flagged, it is deleted for safety (the group's setting) and the admins' report says so. Once per post.
        /// </summary>
        internal static void OnMemberReport(long chatId, Message reported, long reporterId)
        {
            if (reported?.From == null || reported.From.Id == reporterId || reported.From.IsBot) return;
            Bot.Dispatch(async () =>
            {
                try
                {
                    var key = (chatId, (long)reported.MessageId);
                    long? author = FlaggedPosts.TryGetValue(key, out var flagged) && Clock.UtcNow - flagged.At <= ReportableFor
                        ? flagged.UserId
                        : null;
                    if (author == null && PostgresStorage.Ready)
                        author = await Data.Repositories.DetectionLog.EditedAuthorAsync(chatId, reported.MessageId,
                            new DateTimeOffset(Clock.UtcNow - ReportableFor, TimeSpan.Zero));
                    if (author != reported.From.Id) return;
                    if (!Reported.TryAdd(key, 0)) return;
                    if (Reported.Count > 50_000) Reported.Clear();
                    if (Watches.TryRemove(key, out var pending)) lock (pending) pending.Done = true;

                    var lang = Methods.GetGroupLanguage(chatId).Doc;
                    var policy = await DetectionSettings.GetAsync(chatId);
                    var delete = policy.Engine.For(SignCatalog.EditReported.Name).Delete;
                    var hit = new SignHit(SignCatalog.EditReported.Name)
                    {
                        Detail = Methods.GetLocaleStringNoFormat(lang, delete ? "editReportedDetail" : "editReportedKeptDetail")
                    };
                    await DetectionEngine.HitAsync(chatId, reported.From.Id, reported, hit);
                }
                catch (Exception e)
                {
                    ErrorReporter.Report(e, $"A member's report of an edited post in {chatId}");
                }
            }, "EditWatch.Report");
        }

        /// <summary>After a restart: the watches that were running, each for what was left of its 10 minutes.</summary>
        internal static async Task ResumeAsync()
        {
            if (!PostgresStorage.Ready) return;
            try
            {
                var now = Clock.UtcNow;
                var open = await Data.Repositories.DetectionLog.OpenEditWatchesAsync(new DateTimeOffset(now - Window, TimeSpan.Zero),
                    BanHistory.Edition);
                foreach (var (chatId, userId, messageId, at) in open)
                {
                    var key = (chatId, messageId);
                    if (Watches.ContainsKey(key)) continue;
                    FlaggedPosts.TryAdd(key, (userId, at.UtcDateTime));
                    // Who posted before the restart is gone: counted from now.
                    Watches[key] = new Pending
                    {
                        ChatId = chatId, MessageId = messageId, Due = at.UtcDateTime + Window, UserId = userId, EditedAt = now
                    };
                    WakeUp();
                }
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Resuming the edits being watched");
            }
        }

        internal static void ResetForTests()
        {
            Watches.Clear();
            FlaggedPosts.Clear();
            Reported.Clear();
        }
    }
}
