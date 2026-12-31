using System;
using Telegram.Bot.Types;

namespace Enforcer5.Models
{
    /// <summary>What a member's /report or @admin leads to (<see cref="ReportDecisions"/>).</summary>
    internal enum ReportIntake
    {
        /// <summary>It goes to the admins.</summary>
        Send,

        /// <summary>The message was reported before: say so.</summary>
        AlreadyReported,

        /// <summary>Nothing to report: the bot's own message, or an admin's. Reporting it again says it was.</summary>
        Drop
    }

    /// <summary>What /solved is about.</summary>
    internal enum SolvedTarget
    {
        Report,

        /// <summary>Nothing after the command: nothing is said.</summary>
        Nothing,

        /// <summary>Not a report's number.</summary>
        Unreadable
    }

    /// <summary>What an admin's private copy of a report shows.</summary>
    /// <param name="Actionable">It is about a message the admin was shown: ban, kick, warn and delete are offered.</param>
    /// <param name="WithText">The reporter's own text is quoted: nothing else shows it.</param>
    /// <param name="AboutMessageId">The message shown: the one reported, or the report itself when that could not be forwarded.</param>
    internal readonly record struct AdminCopy(bool Actionable, bool WithText, int AboutMessageId);

    /// <summary>What the buttons under a report offer besides solving it.</summary>
    internal enum ReportLink
    {
        None,

        /// <summary>A public group: straight to the message.</summary>
        ToMessage,

        /// <summary>A private group with an invite link set: to the chat.</summary>
        ToChat
    }

    /// <summary>The decisions about reports. Pure: Commands/FlagCommands reads, sends and stores.</summary>
    internal static class ReportDecisions
    {
        /// <summary>The most of a reporter's text a copy quotes, so the status above it still fits in one message.</summary>
        internal const int MaxText = 3000;

        /// <summary>
        /// Whether a report about a message is taken. <paramref name="aboutAdmin"/>: its author is an admin of the group,
        /// asked only when it matters; other bots are reported even as admins.
        /// </summary>
        internal static ReportIntake Intake(User author, bool reportedBefore, Func<bool> aboutAdmin, long botId)
        {
            if (reportedBefore) return ReportIntake.AlreadyReported;
            if (author.Id == botId || !author.IsBot && aboutAdmin()) return ReportIntake.Drop;
            return ReportIntake.Send;
        }

        /// <summary>The report /solved is about: the message replied to, else the number typed.</summary>
        internal static SolvedTarget Solved(Message command, string argument, out int reportId)
        {
            reportId = command.ReplyToMessage?.MessageId ?? 0;
            if (command.ReplyToMessage != null) return SolvedTarget.Report;
            if (string.IsNullOrEmpty(argument)) return SolvedTarget.Nothing;
            return int.TryParse(argument, out reportId) ? SolvedTarget.Report : SolvedTarget.Unreadable;
        }

        /// <summary>What a copy shows, once it is known whether the message could be <paramref name="forwarded"/> to the admin.</summary>
        internal static AdminCopy Copy(Message report, bool forwarded)
        {
            var actionable = report.ReplyToMessage != null && forwarded;
            return new AdminCopy(actionable, actionable || !forwarded && !string.IsNullOrEmpty(report.Text),
                forwarded ? report.ReplyToMessage?.MessageId ?? report.MessageId : report.MessageId);
        }

        /// <summary>The reported message's text, for an admin it could not be forwarded to. Null when there is none to send.</summary>
        internal static string TextInstead(Message report, bool forwarded)
        {
            if (forwarded || report.ReplyToMessage is not { } about) return null;
            var text = !string.IsNullOrEmpty(about.Text) ? about.Text : about.Caption;
            return string.IsNullOrEmpty(text) ? null : text;
        }

        internal static string Quoted(string text) => text is { Length: > MaxText } ? text[..MaxText] + "…" : text;

        /// <summary>Which link a copy gets. A group's stored link can be the word "no": switched off.</summary>
        internal static ReportLink Link(string username, string groupLink) =>
            !string.IsNullOrEmpty(username) ? ReportLink.ToMessage
            : !string.IsNullOrEmpty(groupLink) && !groupLink.ToLower().Equals("no") ? ReportLink.ToChat
            : ReportLink.None;
    }
}
