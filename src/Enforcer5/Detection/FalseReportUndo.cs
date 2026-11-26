using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Enforcer5.Actions;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Enforcer5.Models;
using Enforcer5.Storage;

namespace Enforcer5.Detection
{
    /// <summary>
    /// What a False report on a Detection report, or Ignore on a raid alert or link report, takes back (Daniel, 2026-11-26):
    /// the bot was wrong about the member, so what it did to them on its own is undone, as done by the admin who said so.
    /// <list type="bullet">
    /// <item>The bot's own decisions only (labels of source auto or raid, no admin; a raid's Ignore only raid mode's, by their reasons), from <c>member_labels</c>: a ban or
    /// tempban is lifted, a mute or tempmute lifted (not when a ban is lifted too: Telegram lets them back with the group's
    /// own permissions), each of the bot's warns taken off. A kick has nothing left to undo: they can rejoin.</item>
    /// <item>An admin who banned, kicked or muted them since: their decision stands, nothing restrictive is undone.</item>
    /// <item>Deleted messages cannot be brought back.</item>
    /// </list>
    /// Through the action seam, so the labels say <c>unban</c>, <c>unmute</c>, <c>unwarn</c> and learning sees the bot's
    /// decision taken back. Needs PostgreSQL; without it nothing is undone. Never throws.
    /// </summary>
    internal static class FalseReportUndo
    {
        internal const string Reason = "False report";

        /// <summary>
        /// The reasons raid mode gives its own bans and mutes (<see cref="Raids.RaidGuard"/>): they are labelled <c>auto</c> as
        /// everything the bot does on its own, so these tell them apart. Its quarantine of joiners is no decision and has no label:
        /// the Ignore releases it itself.
        /// </summary>
        internal static readonly string[] RaidReasons = { Raids.RaidGuard.BanReason, Raids.RaidGuard.SuspectReason };

        /// <summary>What was undone.</summary>
        internal sealed record Summary(bool Unbanned, bool Unmuted, int Warns, bool Kicked, bool AdminStands)
        {
            internal static readonly Summary None = new(false, false, 0, false, false);

            internal bool Any => Unbanned || Unmuted || Warns > 0 || Kicked || AdminStands;

            /// <summary>The report's line about it, in the group's language, as HTML; null when nothing was there to undo.</summary>
            internal string Text(XDocument lang, bool deleted)
            {
                var parts = new List<string>();
                if (Unbanned) parts.Add(Methods.GetLocaleString(lang, "undoneUnbanned"));
                if (Unmuted) parts.Add(Methods.GetLocaleString(lang, "undoneUnmuted"));
                if (Warns > 0) parts.Add(Methods.GetLocaleString(lang, "undoneWarns", Warns));
                if (Kicked && !Unbanned) parts.Add(Methods.GetLocaleString(lang, "undoneKicked"));
                if (AdminStands) parts.Add(Methods.GetLocaleString(lang, "undoneAdminStands"));
                if (deleted) parts.Add(Methods.GetLocaleString(lang, "undoneDeleted"));
                return parts.Count == 0 ? null : Methods.GetLocaleStringNoFormat(lang, "undoneLine", string.Join(", ", parts));
            }
        }

        /// <summary>
        /// Takes back what the bot did on its own to <paramref name="userId"/> in <paramref name="chatId"/> since
        /// <paramref name="since"/>, as <paramref name="actor"/> from <paramref name="source"/>.
        /// </summary>
        /// <param name="raidOnly">Only raid mode's own actions (a raid's Ignore: the admin judged the raid, not the other checks).</param>
        internal static async Task<Summary> UndoAsync(long chatId, long userId, DateTimeOffset since, long actor, ActionSource source,
            bool raidOnly = false)
        {
            if (chatId > 0 || userId <= 0 || !PostgresStorage.Ready) return Summary.None;
            try
            {
                // The bot's decisions are written behind the actions, and the Fine before this.
                await HistoryWriter.FlushAsync();
                var (actions, adminActed) = await Repositories.DetectionLog.BotActionsSinceAsync(chatId, userId, since, raidOnly ? RaidReasons : null);
                return Plan(actions, adminActed) is var plan && plan.Any ? Apply(chatId, userId, actor, source, plan) : plan;
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Undoing what the bot did to {userId} in {chatId} after a false report");
                return Summary.None;
            }
        }

        /// <summary>What to undo, from the bot's decisions not yet taken back (oldest first). Pure, for tests.</summary>
        internal static Summary Plan(IReadOnlyList<string> actions, bool adminActed)
        {
            var banned = !adminActed && actions.Any(a => a is "ban" or "tempban");
            var muted = !adminActed && !banned && actions.Any(a => a is "mute" or "tempmute");
            var warns = actions.Count(a => a == "warn");
            var kicked = !adminActed && actions.Contains("kick");
            var stands = adminActed && actions.Any(a => a is "ban" or "tempban" or "kick" or "mute" or "tempmute");
            return new Summary(banned, muted, warns, kicked, stands);
        }

        private static Summary Apply(long chatId, long userId, long actor, ActionSource source, Summary plan)
        {
            ActionRequest Request(ActionKind kind) => new()
            {
                Kind = kind, ChatId = chatId, TargetId = userId, ActorId = actor, Source = source, Reason = Reason, WarnKind = WarnKind.Warn
            };
            var unbanned = plan.Unbanned && ActionSeam.Run(Request(ActionKind.Unban)).Succeeded;
            var unmuted = plan.Unmuted && ActionSeam.Run(Request(ActionKind.Unmute)).Succeeded;
            var warns = 0;
            for (var i = 0; i < plan.Warns; i++)
            {
                var result = ActionSeam.Run(Request(ActionKind.RemoveWarn));
                if (!result.Succeeded || result.Outcome == ActionOutcome.NothingToDo) break;
                warns++;
            }
            return plan with { Unbanned = unbanned, Unmuted = unmuted, Warns = warns };
        }
    }
}
