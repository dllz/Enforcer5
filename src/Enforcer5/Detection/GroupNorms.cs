using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Enforcer5.Storage;
using Telegram.Bot.Types;

namespace Enforcer5.Detection
{
    /// <summary>What a sign says in a group, from how many of its ordinary new members show it too.</summary>
    internal enum NormState
    {
        /// <summary>Few ordinary new members do it: it sets someone apart.</summary>
        Unusual,

        /// <summary>Common in this group: it says nothing about anyone.</summary>
        Common,

        /// <summary>Too few ordinary new members seen to tell.</summary>
        TooFew
    }

    /// <summary>How many of a group's ordinary and of its removed new members show a sign.</summary>
    internal sealed record SignShare(int Normal, int NormalOf, int Removed, int RemovedOf);

    /// <summary>
    /// What is normal in a group (Daniel, 2027-01-02): a sign that the group's ordinary new members show as well, such as
    /// posting right after joining, or media first in a media group, should not count against anyone.
    /// <para>
    /// <b>Only recorded for now.</b> The rule's numbers were picked on the data they were tested on, so each new member's sign
    /// gets in its evidence (<c>norm</c>) how common it is and what their score would be under the rule; nothing a group sees
    /// changes. It goes live only if, over 30 score reports decided after this was deployed, it would have dropped at least 3
    /// false ones and at most 1 confirmed one (<c>tools/tuning/norms.sql</c>).
    /// </para>
    /// <para>
    /// Ordinary: new members who posted in the last <see cref="Days"/> days, did not join in a raid and were not removed or
    /// muted. Removed: those an abuse decision was made about. Established members are no comparison for signs about joining.
    /// Only signs about what people commonly do are judged (<see cref="Judged"/>): a banned file, a raid or a copied admin
    /// name stays what it is however often it is seen.
    /// </para>
    /// </summary>
    internal static class GroupNorms
    {
        internal const double CommonFrom = 0.3;

        /// <summary>A common sign still counts when removed members show it this many times as often.</summary>
        internal const double RemovedTimes = 2;
        internal const int MinNormal = 20;
        internal const int MinRemoved = 5;
        internal const int Days = 60;
        internal static readonly TimeSpan RefreshEvery = TimeSpan.FromHours(24);
        internal static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(10);

        private static readonly HashSet<string> Judged = new()
        {
            SignCatalog.LinkOutside.Name, SignCatalog.MentionOutside.Name, SignCatalog.ForwardChannel.Name, SignCatalog.FirstPostMedia.Name,
            SignCatalog.PostedSoon.Name, SignCatalog.SameAsNewcomers.Name, SignCatalog.NameKeyword.Name, SignCatalog.BioLink.Name,
            SignCatalog.BioMention.Name, SignCatalog.PersonalChannel.Name
        };

        /// <summary>
        /// What is counted for <paramref name="sign"/>: a first post's media by its type, so photos can be common where files
        /// are not; null for a sign that is not judged.
        /// </summary>
        internal static string KeyOf(string sign, Message message) =>
            !Judged.Contains(sign) ? null
            : sign == SignCatalog.FirstPostMedia.Name && message != null ? $"{sign}:{MessageFingerprint.ContentTypeOf(message)}"
            : sign;

        /// <summary>The rule. Pure.</summary>
        internal static NormState Judge(SignShare share)
        {
            if (share.NormalOf < MinNormal) return NormState.TooFew;
            var normal = (double)share.Normal / share.NormalOf;
            if (normal < CommonFrom) return NormState.Unusual;
            return share.RemovedOf >= MinRemoved && (double)share.Removed / share.RemovedOf >= RemovedTimes * normal
                ? NormState.Unusual
                : NormState.Common;
        }

        private sealed record Known(GroupNorm Norm, DateTime FreshUntil);

        private static readonly ConcurrentDictionary<long, Known> Groups = new();

        private static async Task<GroupNorm> ForAsync(long chatId)
        {
            var now = Clock.UtcNow;
            if (Groups.TryGetValue(chatId, out var known) && known.FreshUntil > now) return known.Norm;
            try
            {
                var norm = await Repositories.DetectionData.NormAsync(chatId, new DateTimeOffset(now, TimeSpan.Zero) - TimeSpan.FromDays(Days),
                    (int)MessageSigns.SoonAfterJoining.TotalSeconds);
                Groups[chatId] = new Known(norm, now + RefreshEvery);
                return norm;
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Counting what is normal in {chatId}");
                Groups[chatId] = new Known(known?.Norm, now + RetryAfterFailure);
                return known?.Norm;
            }
        }

        /// <summary>
        /// What a new member's <paramref name="sign"/>, just added to their score, would have meant under the rule, for the
        /// record; null when that is not known. <c>score</c> leaves out common signs and those with too little to tell,
        /// <c>score_few</c> only the common ones. Called after the sign was acted on, so nothing waits for it.
        /// </summary>
        internal static async Task<JsonObject> DescribeAsync(long chatId, long userId, string sign, Message message, int reportAt)
        {
            if (!PostgresStorage.Ready) return null;
            var counted = MemberScores.Counted(chatId, userId); // before waiting: the score as this sign left it
            if (await ForAsync(chatId) is not { } norm) return null;
            int score = 0, scoreFew = 0;
            foreach (var hit in counted)
            {
                var hitKey = hit.NormKey ?? KeyOf(hit.Sign, null);
                var state = hitKey == null ? NormState.Unusual : Judge(norm.Of(hitKey));
                if (state == NormState.Unusual) score += hit.Weight;
                if (state != NormState.Common) scoreFew += hit.Weight;
            }
            var described = new JsonObject { ["score"] = score, ["score_few"] = scoreFew, ["report_at"] = reportAt };
            if (KeyOf(sign, message) is { } key)
            {
                var share = norm.Of(key);
                described["state"] = Judge(share) switch { NormState.Common => "common", NormState.TooFew => "few", _ => "unusual" };
                described["normal"] = share.Normal;
                described["normal_of"] = share.NormalOf;
                described["removed"] = share.Removed;
                described["removed_of"] = share.RemovedOf;
            }
            return described;
        }

        internal static void ResetForTests() => Groups.Clear();
    }

    /// <summary>A group's counts for <see cref="GroupNorms"/>, by key.</summary>
    internal sealed class GroupNorm
    {
        /// <summary>Everyone counted; those whose profile was looked up; those whose joining was seen.</summary>
        internal const string All = "*", Profiles = "*profile", Delays = "*delay";

        private readonly IReadOnlyDictionary<string, (int Normal, int Removed)> _counts;

        internal GroupNorm(IReadOnlyDictionary<string, (int Normal, int Removed)> counts)
        {
            _counts = counts;
        }

        internal SignShare Of(string key)
        {
            var of = _counts.GetValueOrDefault(
                key == SignCatalog.PostedSoon.Name ? Delays
                : key == SignCatalog.BioLink.Name || key == SignCatalog.BioMention.Name || key == SignCatalog.PersonalChannel.Name ? Profiles
                : All);
            var shown = _counts.GetValueOrDefault(key);
            return new SignShare(shown.Normal, of.Normal, shown.Removed, of.Removed);
        }
    }
}
