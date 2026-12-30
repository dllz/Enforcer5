using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Enforcer5.Data;
using StackExchange.Redis;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Enforcer5.Helpers
{
    /// <summary>
    /// Joins and leaves, from both places Telegram reports them: the "joined" service message (not
    /// sent in large groups, or where the group hides them) and the member update (needs the bot to
    /// be an admin; says which invite link was used and whether a join request was approved). The
    /// same join seen both ways within two minutes is raised once, with what the member update says.
    /// </summary>
    internal static class MemberEvents
    {
        private static readonly TimeSpan SameJoin = TimeSpan.FromMinutes(2);
        private static readonly ConcurrentDictionary<(long Chat, long User), (DateTime At, bool Detailed)> RecentJoins = new();
        private static DateTime _nextPrune;

        /// <summary>A join, raised once per join; raid detection listens.</summary>
        internal static event Action<JoinEvent> Joined;

        /// <summary>
        /// A join already raised without detail turned out to be an approved join request (the member
        /// update came after the service message): raid detection takes it back.
        /// </summary>
        internal static event Action<JoinEvent> Vetted;

        /// <summary>The service message for members joining or leaving.</summary>
        internal static void FromServiceMessage(Message message)
        {
            try
            {
                var at = RaidCapture.Utc(message.Date);
                foreach (var user in message.NewChatMembers ?? Array.Empty<User>())
                {
                    if (user.Id == Bot.Me?.Id) continue;
                    // A bot added: logged with who added it, banned unless an admin did (Detection/BotGuard).
                    if (user.IsBot) Detection.BotGuard.Joined(message.Chat.Id, user, message.From?.Id != user.Id ? message.From : null);
                    // Names that copy an admin or a bot of the group, or claim to be staff (Detection step 10).
                    Detection.NameSigns.OnJoin(message.Chat.Id, user);
                    // Someone the group knows under an earlier account.
                    Accounts.AccountSuggestions.OnJoin(message.Chat.Id, user);
                    var addedBy = message.From != null && message.From.Id != user.Id ? message.From.Id : (long?)null;
                    Detection.MemberData.Joined(message.Chat.Id, user, at, addedBy.HasValue ? "added" : "unknown", null, addedBy.HasValue);
                    Join(new JoinEvent(message.Chat.Id, user.Id, at, addedBy.HasValue ? "added" : "unknown", null, null, addedBy), false);
                }
                if (message.LeftChatMember is { } left && left.Id != Bot.Me?.Id)
                    RaidCapture.Left(message.Chat.Id, left.Id, at);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Reading a join service message");
            }
        }

        /// <summary>A member update (chat_member): joins, leaves, approved join requests.</summary>
        internal static void FromChatMember(ChatMemberUpdated update)
        {
            try
            {
                var user = update.NewChatMember?.User;
                if (user == null || user.Id == Bot.Me?.Id || update.Chat.Type == ChatType.Private) return;
                var at = RaidCapture.Utc(update.Date);
                var wasIn = IsIn(update.OldChatMember);
                var isIn = IsIn(update.NewChatMember);
                // Promoted or demoted: the admin list is right at once, not within the minute.
                if (update.NewChatMember is ChatMemberAdministrator or ChatMemberOwner)
                    AdminDirectory.Promoted(update.Chat.Id, update.NewChatMember);
                else if (update.OldChatMember is ChatMemberAdministrator or ChatMemberOwner)
                {
                    AdminDirectory.Demoted(update.Chat.Id, user.Id);
                    _ = Redis.db.KeyDeleteAsync($"chat:{update.Chat.Id}:adminses:{user.Id}", CommandFlags.FireAndForget);
                }
                // Daniel joining or leaving moves the group in or out of Detection's pilot.
                Detection.DetectionPilot.Seen(update.Chat.Id, update.NewChatMember);
                // What Telegram said about a bot here (member, admin) is out of date.
                if (user.IsBot) GroupBots.Forget(update.Chat.Id, user.Id);
                // An admin's ban, kick or mute made in the Telegram app: history and Detection.
                Detection.Decisions.FromChatMember(update);
                // A mute lifted, by us or by hand: the queue no longer takes them as muted.
                if (update.OldChatMember is ChatMemberRestricted && update.NewChatMember is not ChatMemberRestricted)
                    Enforcement.EnforcementQueue.ForgetMute(update.Chat.Id, user.Id);
                // Banned: by someone else, a kick of theirs never lifts it; by this bot with no job of the queue
                // left to do it, a kick's ban that Telegram applied after its unban, checked now (2026-11-12).
                if (update.NewChatMember is ChatMemberBanned && update.OldChatMember is not ChatMemberBanned)
                {
                    if (update.From?.Id == Bot.Me?.Id) Enforcement.EnforcementQueue.BannedByUs(update.Chat.Id, user.Id);
                    else Enforcement.EnforcementQueue.BannedElsewhere(update.Chat.Id, user.Id);
                }
                if (!wasIn && isIn)
                {
                    if (user.IsBot)
                        Detection.BotGuard.Joined(update.Chat.Id, user, update.From?.Id != user.Id ? update.From : null);
                    // Big groups get no service message for a join, so no welcome from it.
                    else Service.WelcomeFromMemberUpdate(update.Chat, user, update.From);
                    Detection.NameSigns.OnJoin(update.Chat.Id, user);
                    Accounts.AccountSuggestions.OnJoin(update.Chat.Id, user);
                    Bot.Dispatch(() => Joins.JoinLog.JoinedAsync(update.Chat.Id, user.Id), "JoinLog.Joined");
                    // via_join_request is only for a request made without a link: one through a link that asks says so on
                    // the link, and comes from whoever approved it (22 such links on prod counted as plain ones, 2026-12-22).
                    var asked = update.ViaJoinRequest || update.InviteLink?.CreatesJoinRequest == true;
                    if (!asked) Bot.Dispatch(() => Joins.JoinLog.ForgetAsync(update.Chat.Id, user.Id), "JoinLog.Forget");
                    var addedBy = update.From != null && update.From.Id != user.Id && !asked ? update.From.Id : (long?)null;
                    var source = asked ? "request"
                        : update.InviteLink != null ? "link"
                        : addedBy.HasValue ? "added"
                        : "unknown";
                    Detection.MemberData.Joined(update.Chat.Id, user, at, source, update.InviteLink?.Name, addedBy.HasValue);
                    Join(new JoinEvent(update.Chat.Id, user.Id, at, source, update.InviteLink?.InviteLink, update.InviteLink?.Name, addedBy)
                    {
                        ApprovedByBot = asked && update.From?.Id == Bot.Me?.Id
                    }, true);
                }
                else if (wasIn && !isIn)
                {
                    RaidCapture.Left(update.Chat.Id, user.Id, at);
                }
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Reading a member update");
            }
        }

        private static bool IsIn(ChatMember member) => member switch
        {
            ChatMemberOwner or ChatMemberAdministrator or ChatMemberMember => true,
            ChatMemberRestricted r => r.IsMember,
            _ => false
        };

        private static void Join(JoinEvent join, bool detailed)
        {
            var now = Clock.UtcNow;
            PruneIfDue(now);
            var key = (join.ChatId, join.UserId);
            var seenBefore = RecentJoins.TryGetValue(key, out var seen) && now - seen.At <= SameJoin;
            RecentJoins[key] = (now, detailed || seenBefore && seen.Detailed);
            // Capture keeps both and merges them itself; raid detection hears each join once.
            RaidCapture.Joined(join.ChatId, join.UserId, join.At, join.Source,
                join.InviteLink == null ? null : new ChatInviteLink { InviteLink = join.InviteLink, Name = join.InviteLinkName },
                join.AddedBy);
            if (seenBefore)
            {
                if (detailed && !seen.Detailed && join.Source == "request" && !join.ApprovedByBot)
                {
                    try { Vetted?.Invoke(join); }
                    catch (Exception e) { ErrorReporter.Report(e, "Join listener"); }
                }
                return;
            }
            // When they joined, for the trust levels when PostgreSQL is not there. Only for someone who never talked
            // here: a rejoin keeps their history, or a long-standing member was new again for weeks (#28).
            _ = RecordJoinedAsync(join);
            try
            {
                Joined?.Invoke(join);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Join listener");
            }
        }

        private static async Task RecordJoinedAsync(JoinEvent join)
        {
            try
            {
                var key = $"{join.ChatId}:users:{join.UserId}";
                if (await Redis.db.HashExistsAsync(key, "msgs")) return;
                await Redis.db.HashSetAsync(key, "joined", join.At.ToUnixTimeSeconds());
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Recording a join");
            }
        }

        private static void PruneIfDue(DateTime now)
        {
            if (now < _nextPrune) return;
            _nextPrune = now.AddMinutes(1);
            foreach (var stale in RecentJoins.Where(p => now - p.Value.At > SameJoin).Select(p => p.Key).ToList())
                RecentJoins.TryRemove(stale, out _);
        }

        internal static void ResetForTests() => RecentJoins.Clear();
    }
}
