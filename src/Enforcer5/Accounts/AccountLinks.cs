using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Enforcer5.Models;
using Enforcer5.Storage;

namespace Enforcer5.Accounts
{
    /// <summary>
    /// Accounts that are one person in a group (Daniel, 2026-12-27): someone whose account was deleted and who came back
    /// with another. An admin joins them (/joinaccounts, or the answer to <see cref="AccountSuggestions"/>); nothing
    /// joins by itself. In that group the new account then goes on from the old one: its warns are added, and its
    /// messages and time count for trust (<see cref="MemberTrust"/>). Roles and exemptions are never carried over, and
    /// no other group is touched.
    /// <para>
    /// PostgreSQL holds the joins; memory answers MemberTrust, which runs on every message, and is reloaded every
    /// <see cref="ReloadEvery"/>, which is how the other edition's changes arrive.
    /// </para>
    /// </summary>
    internal static class AccountLinks
    {
        internal static readonly TimeSpan ReloadEvery = TimeSpan.FromMinutes(5);

        /// <summary>The most accounts followed back; no one has more.</summary>
        private const int MaxChain = 20;

        // By group and new account. Replaced whole, so a reader always sees one state.
        private static ImmutableDictionary<(long Chat, long New), AccountLink> _byNew = ImmutableDictionary<(long, long), AccountLink>.Empty;

        internal static void Start(CancellationToken stop) =>
            Bot.StartService(async ct =>
            {
                while (!ct.IsCancellationRequested)
                {
                    await ReloadAsync();
                    await Clock.WaitAsync(ReloadEvery, ct);
                }
            }, stop, "AccountLinks");

        /// <summary>Reads them all again; keeps what memory has when PostgreSQL does not answer.</summary>
        internal static async Task ReloadAsync()
        {
            if (!PostgresStorage.Ready) return;
            try
            {
                var before = _byNew;
                var all = await Repositories.AccountLinks.JoinedAsync();
                // A join made while this was reading wins; the next reload has it.
                Interlocked.CompareExchange(ref _byNew, all.ToImmutableDictionary(l => (l.ChatId, l.NewId)), before);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Loading the joined accounts");
            }
        }

        /// <summary>The accounts <paramref name="userId"/> had before in the group, latest first; usually none.</summary>
        internal static IReadOnlyList<long> Earlier(long chatId, long userId)
        {
            var links = _byNew;
            if (links.IsEmpty || !links.TryGetValue((chatId, userId), out var link)) return Array.Empty<long>();
            var earlier = new List<long>();
            while (link != null && earlier.Count < MaxChain)
            {
                earlier.Add(link.OldId);
                links.TryGetValue((chatId, link.OldId), out link);
            }
            return earlier;
        }

        /// <summary>Every other account of the same person in the group, the ones after <paramref name="userId"/> included.</summary>
        internal static IReadOnlyList<long> Others(long chatId, long userId)
        {
            var newest = userId;
            for (var i = 0; i < MaxChain && ContinuedBy(chatId, newest) is { } next; i++) newest = next.NewId;
            return new[] { newest }.Concat(Earlier(chatId, newest)).Where(id => id != userId).ToList();
        }

        private static AccountLink ContinuedBy(long chatId, long oldId) =>
            _byNew.Values.FirstOrDefault(l => l.ChatId == chatId && l.OldId == oldId);

        /// <summary>The join <paramref name="userId"/> is part of in the group: as the new account first, else as the old one.</summary>
        internal static AccountLink Of(long chatId, long userId) =>
            _byNew.TryGetValue((chatId, userId), out var link) ? link : ContinuedBy(chatId, userId);

        /// <summary>Whether the old account can still be continued by the new one: neither is taken, and it makes no circle.</summary>
        internal static bool CanJoin(long chatId, long oldId, long newId) =>
            oldId != newId && !_byNew.ContainsKey((chatId, newId)) && ContinuedBy(chatId, oldId) == null &&
            !Earlier(chatId, oldId).Contains(newId);

        /// <summary>
        /// Which of two accounts is the earlier one: the one that was active here less recently. The admin sees it and can
        /// turn it round.
        /// </summary>
        internal static (GroupAccount Old, GroupAccount New) Order(GroupAccount a, GroupAccount b) =>
            a.LastActiveUtc < b.LastActiveUtc || a.LastActiveUtc == b.LastActiveUtc && a.FirstSeenUtc <= b.FirstSeenUtc ? (a, b) : (b, a);

        /// <summary>Both accounts as seen in the group, or null when they cannot be joined: unknown here, or a bot.</summary>
        internal static async Task<(GroupAccount A, GroupAccount B)?> FindAsync(long chatId, long a, long b)
        {
            if (a == b) return null;
            var first = await Repositories.AccountLinks.AccountAsync(chatId, a);
            var second = await Repositories.AccountLinks.AccountAsync(chatId, b);
            return first == null || second == null || first.IsBot || second.IsBot ? null : (first, second);
        }

        /// <summary>Joins them as <paramref name="by"/> asked. Null when they cannot be (<see cref="CanJoin"/>, <see cref="FindAsync"/>).</summary>
        internal static async Task<AccountLink> JoinAsync(long chatId, long oldId, long newId, string source, long by)
        {
            if (!CanJoin(chatId, oldId, newId) || await FindAsync(chatId, oldId, newId) == null) return null;
            var counts = await Repositories.Warns.GetCountsAsync(chatId, oldId);
            var at = Clock.UtcNow;
            var link = await Repositories.AccountLinks.JoinAsync(chatId, oldId, newId, source,
                new CarriedWarns(counts.Warns, counts.Prewarns, counts.Media), by, at);
            if (link == null) return null;
            ImmutableInterlocked.AddOrUpdate(ref _byNew, (chatId, newId), link, (_, _) => link);
            await CarryAsync(link, WarnOperation.Add, by, at);
            return link;
        }

        /// <summary>Takes a join apart: the warns it added come off again. False when it was already.</summary>
        internal static async Task<bool> UndoAsync(AccountLink link, long by)
        {
            var at = Clock.UtcNow;
            var undone = await Repositories.AccountLinks.UndoAsync(link.LinkId, by, at);
            ImmutableInterlocked.TryRemove(ref _byNew, (link.ChatId, link.NewId), out _);
            if (undone) await CarryAsync(link, WarnOperation.Remove, by, at);
            return undone;
        }

        // The old account keeps its own counts: it is not used any more, and an undo leaves it as it was.
        private static async Task CarryAsync(AccountLink link, WarnOperation operation, long by, DateTime at)
        {
            foreach (var (kind, count) in new[]
                     {
                         (WarnKind.Warn, link.Carried.Warns), (WarnKind.Prewarn, link.Carried.Prewarns), (WarnKind.Media, link.Carried.Media)
                     })
            {
                if (count <= 0) continue;
                await Repositories.Warns.ApplyAsync(new WarnOp(link.ChatId, link.NewId, kind, operation, count)
                {
                    ActorId = by, Reason = operation == WarnOperation.Add ? "Joined accounts" : "Joined accounts undone",
                    Id = $"accounts:{link.LinkId}:{link.DecidedAtUtc.Ticks}:{operation}:{kind}", At = new DateTimeOffset(at, TimeSpan.Zero)
                });
            }
        }

        // What /auth, /elevate, /blockelevate, /disablewatch and /reportblock gave: named by the command that gives it again.
        private static readonly (RoleList List, string Command)[] Roles =
        {
            (RoleList.Authorized, "/auth"), (RoleList.Moderator, "/elevate"), (RoleList.ElevationBlocked, "/blockelevate"),
            (RoleList.Exempt, "/disablewatch"), (RoleList.ReportBlocked, "/reportblock")
        };

        /// <summary>The commands that set something for the account which a join does not carry over.</summary>
        internal static async Task<IReadOnlyList<string>> NotCarriedAsync(long chatId, long userId)
        {
            var commands = new List<string>();
            foreach (var (list, command) in Roles)
                if (await Helpers.Roles.ContainsAsync(chatId, list, userId)) commands.Add(command);
            return commands;
        }

        internal static void ResetForTests() => _byNew = ImmutableDictionary<(long, long), AccountLink>.Empty;
    }
}
