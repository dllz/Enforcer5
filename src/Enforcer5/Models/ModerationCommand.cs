using System;
using Enforcer5.Actions;
using Telegram.Bot.Types;

namespace Enforcer5.Models
{
    /// <summary>Who a /tempban names (<see cref="ModerationCommand.TempbanTarget"/>).</summary>
    internal enum NamedBy
    {
        /// <summary>Nobody: nothing to do.</summary>
        Nobody,

        /// <summary>The author of the message replied to, or an id: <c>UserId</c> has it.</summary>
        Id,

        /// <summary>An @username, still to be looked up: <c>Username</c> has it.</summary>
        Username,

        /// <summary>Something that is neither an id nor a @username.</summary>
        Unreadable
    }

    internal readonly record struct NamedMember(NamedBy By, long UserId = 0, string Username = null);

    /// <summary>What the group is told about a warn (<see cref="ModerationCommand.AnswerTo"/>).</summary>
    internal enum WarnAnswer
    {
        /// <summary>Nothing happened (an admin, the bot, blocked): no warn is announced.</summary>
        None,

        /// <summary>A prewarn, with its count.</summary>
        Prewarn,

        /// <summary>Where a prewarn is half a warn: two became a warn, below the limit.</summary>
        PrewarnMadeWarn,

        /// <summary>As <see cref="PrewarnMadeWarn"/>, and that warn reached the limit.</summary>
        PrewarnReachedLimit,

        /// <summary>A warn, with its count.</summary>
        Warn,

        /// <summary>A warn that reached the limit: what followed is said instead of the count.</summary>
        ReachedLimit
    }

    /// <summary>
    /// What an admin's moderation command asks for, read from the message alone. Pure: Commands/BanCommands looks names
    /// up, acts and answers.
    /// </summary>
    internal static class ModerationCommand
    {
        /// <summary>What the admin typed after the command, else the text of the message it replied to. Null when neither.</summary>
        internal static string Reason(Message command, string[] args) =>
            args.Length > 1 && !string.IsNullOrEmpty(args[1]) ? args[1] : command.ReplyToMessage?.Text;

        /// <summary>
        /// Whether a command about <paramref name="userId"/> is passed over in silence: the bot itself, and the admin
        /// themselves, which is also who a command that names nobody comes out as.
        /// </summary>
        internal static bool IsPassedOver(long userId, long adminId, long botId) => userId == botId || userId == adminId;

        /// <summary>Who a /tempban is about: by reply its author, and the argument is the length; else its first word.</summary>
        internal static NamedMember TempbanTarget(Message command, string argument)
        {
            if (command.ReplyToMessage != null) return new NamedMember(NamedBy.Id, command.ReplyToMessage.From.Id);
            if (ChannelPosts.FirstWord(argument) is not { } user) return new NamedMember(NamedBy.Nobody);
            if (user.StartsWith('@')) return new NamedMember(NamedBy.Username, Username: user);
            return long.TryParse(user, out var id) ? new NamedMember(NamedBy.Id, id) : new NamedMember(NamedBy.Unreadable);
        }

        /// <summary>
        /// How long a /tempban or /tempmute lasts: as typed, or the group's own length (asked only then) when none was.
        /// Null for a length that cannot be read or is out of range (<see cref="Duration"/>).
        /// </summary>
        internal static TimeSpan? Length(Message command, string argument, Func<int> groupMinutes) =>
            Duration.TryParse(Duration.AfterTarget(command, argument), out var typed) switch
            {
                DurationParseResult.Ok => typed,
                DurationParseResult.Empty => TimeSpan.FromMinutes(groupMinutes()),
                _ => null
            };

        /// <summary>Which answer a warn or prewarn gets.</summary>
        internal static WarnAnswer AnswerTo(ActionResult result, bool prewarn)
        {
            if (!result.Succeeded) return WarnAnswer.None;
            var limit = result.Escalation != null;
            if (!prewarn) return limit ? WarnAnswer.ReachedLimit : WarnAnswer.Warn;
            if (!result.BecameWarn) return WarnAnswer.Prewarn;
            return limit ? WarnAnswer.PrewarnReachedLimit : WarnAnswer.PrewarnMadeWarn;
        }
    }
}
