using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Enforcer5.Helpers;
using Newtonsoft.Json;
using StackExchange.Redis;
using Telegram.Bot.Types;

namespace Enforcer5.Joins
{
    /// <summary>
    /// The log channel's line for each request to join: let in, declined or left for the admins, and why (Daniel,
    /// 2026-12-27). Written once the request is decided; a first wrong answer decides nothing and is not logged.
    /// <para>
    /// Nobody answering is no event, so whoever has a captcha open is in a Redis hash with when to log it
    /// (<see cref="NoAnswerAfter"/>; they may still answer long after), and <see cref="Start"/>'s loop logs those still in it
    /// by then, also after a restart. Someone an admin let in meanwhile is
    /// taken out (<see cref="JoinedAsync"/>); Telegram does not tell when an admin declines, so that one is still logged.
    /// </para>
    /// </summary>
    internal static class JoinLog
    {
        internal const string Solved = "joinLogSolved", TrustedHere = "joinLogTrusted", Established = "joinLogEstablished", Games = "joinLogGames",
            DeclinedWrong = "joinLogDeclinedWrong", DeclinedBanned = "joinLogDeclinedBanned",
            LeftWrong = "joinLogLeftWrong", LeftNoAnswer = "joinLogLeftNoAnswer", LeftUnreachable = "joinLogLeftUnreachable",
            LeftTooMany = "joinLogLeftTooMany", LeftRaid = "joinLogLeftRaid";

        internal static readonly string[] All =
        {
            Solved, TrustedHere, Established, Games, DeclinedWrong, DeclinedBanned, LeftWrong, LeftNoAnswer, LeftUnreachable, LeftTooMany, LeftRaid
        };

        /// <summary>When the admins hear that nobody answered yet. The captcha stays open (<see cref="JoinRequests.AnswerWithin"/>).</summary>
        internal static readonly TimeSpan NoAnswerAfter = TimeSpan.FromMinutes(5);
        /// <summary>After that, so an answer in its last moment is handled first.</summary>
        private static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan Idle = TimeSpan.FromHours(1);
        private static CancellationTokenSource _wake = new();

        private sealed record Waiting(long ChatId, long UserId, string Name, DateTime Due);

        private static string WaitingKey => $"joincaptcha:{BanHistory.Edition}:waiting";
        private static string Field(long chatId, long userId) => $"{chatId}:{userId}";

        /// <summary>Posts <paramref name="outcome"/> (one of <see cref="All"/>) to the group's log channel, if it has one.</summary>
        internal static void Write(long chatId, User user, string outcome) => Write(chatId, user.Id, NameOf(user), outcome);

        private static void Write(long chatId, long userId, string name, string outcome) =>
            Service.LogBotAction(chatId, Methods.GetLocaleString(Methods.GetGroupLanguage(chatId).Doc, outcome), userId, name);

        private static string NameOf(User user) => string.Join(" ", new[] { user.FirstName, user.LastName }.Where(n => !string.IsNullOrWhiteSpace(n)));

        /// <summary>A captcha was opened: logged as not answered when nothing takes it out in time.</summary>
        internal static async Task OpenedAsync(long chatId, User user)
        {
            var waiting = new Waiting(chatId, user.Id, NameOf(user), Clock.UtcNow + NoAnswerAfter + Grace);
            await Redis.db.HashSetAsync(WaitingKey, Field(chatId, user.Id), JsonConvert.SerializeObject(waiting));
            Interlocked.Exchange(ref _wake, new CancellationTokenSource()).Cancel();
        }

        /// <summary>The captcha was answered, or could not be sent. False when it was logged as not answered before.</summary>
        internal static Task<bool> ClosedAsync(long chatId, long userId) => Redis.db.HashDeleteAsync(WaitingKey, Field(chatId, userId));

        /// <summary>They are in, so nobody waits for their answer: an open captcha (an admin was faster) is over.</summary>
        internal static async Task JoinedAsync(long chatId, long userId)
        {
            // Also when it was logged as not answered: it stays open after that.
            await Redis.db.HashDeleteAsync(WaitingKey, Field(chatId, userId));
            await Redis.db.KeyDeleteAsync(JoinRequests.OpenKey(chatId, userId));
        }

        /// <summary>Logs the captchas nobody answered in time, each once.</summary>
        internal static void Start(CancellationToken stop) =>
            Bot.StartService(async ct =>
            {
                while (!ct.IsCancellationRequested)
                {
                    // Before the hash is read: a captcha opened after that ends the wait.
                    var wake = Volatile.Read(ref _wake);
                    var next = await LogDueAsync();
                    using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, wake.Token);
                    try
                    {
                        await Clock.WaitAsync(next ?? Idle, both.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // A captcha was opened.
                    }
                }
            }, stop, "JoinLog");

        /// <summary>How long until the next one ends; null when none is open.</summary>
        private static async Task<TimeSpan?> LogDueAsync()
        {
            var now = Clock.UtcNow;
            DateTime? next = null;
            foreach (var entry in await Redis.db.HashGetAllAsync(WaitingKey) ?? Array.Empty<HashEntry>())
            {
                var waiting = JsonConvert.DeserializeObject<Waiting>(entry.Value.ToString());
                if (waiting.Due > now)
                {
                    if (next == null || waiting.Due < next) next = waiting.Due;
                }
                // Only whoever takes it out logs it.
                else if (await Redis.db.HashDeleteAsync(WaitingKey, entry.Name))
                    Write(waiting.ChatId, waiting.UserId, waiting.Name, LeftNoAnswer);
            }
            return next - now;
        }
    }
}
