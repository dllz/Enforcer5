using System;

namespace Enforcer5.Models
{
    /// <summary>What becomes of a command or button someone sent (<see cref="CommandAccess"/>).</summary>
    internal enum Access
    {
        /// <summary>Carry it out.</summary>
        Run,

        /// <summary>Do nothing and say nothing.</summary>
        Ignore,

        /// <summary>Only the group's admins may: say so.</summary>
        NotAdmin,

        /// <summary>The bot is no admin here, so it can do nothing for the group's admins: say so, now and then.</summary>
        BotNotAdmin,

        /// <summary>It is about a message, and replies to none: say so.</summary>
        NeedsReply
    }

    /// <summary>
    /// Who sent a command and where. The rights that cost a lookup (Telegram's admin list, the role lists) are asked
    /// only when the command needs them.
    /// </summary>
    internal sealed record CommandSender
    {
        internal bool IsDev { get; init; }
        internal bool IsGlobalAdmin { get; init; }

        /// <summary>Admin of the group the command acts on.</summary>
        internal Func<bool> IsGroupAdmin { get; init; } = () => false;

        /// <summary>May upload language files, or was granted this one command (Helpers/BotSenderFilter).</summary>
        internal Func<bool> IsLanguageAdmin { get; init; } = () => false;

        internal bool InPrivate { get; init; }
        internal bool HasReply { get; init; }

        /// <summary>The bot may post here but is no admin (Helpers/BotRights).</summary>
        internal bool ExtraOnly { get; init; }
    }

    /// <summary>
    /// Whether a command or button is carried out for who sent it. Pure: Handlers/UpdateHandler finds the facts and acts
    /// on the answer. The order matters, since it decides which refusal is said.
    /// </summary>
    internal static class CommandAccess
    {
        /// <summary>A command typed with a slash.</summary>
        internal static Access Decide(Commands command, CommandSender sender)
        {
            if (command.DevOnly && !sender.IsDev) return Access.Ignore;
            if (sender.ExtraOnly && command.GroupAdminOnly) return Access.BotNotAdmin;
            if (command.GroupAdminOnly && !sender.IsGlobalAdmin && !sender.IsDev && !sender.IsGroupAdmin()) return Access.NotAdmin;
            if (command.InGroupOnly && sender.InPrivate) return Access.Ignore;
            if (command.RequiresReply && !sender.HasReply) return Access.NeedsReply;
            if (command.UploadAdmin && !sender.IsLanguageAdmin()) return Access.Ignore;
            if (command.GlobalAdminOnly && !sender.IsGlobalAdmin) return Access.Ignore;
            return Access.Run;
        }

        /// <summary>@admin and @pingall: as a command, but a bot that is no admin here says nothing.</summary>
        internal static Access DecideMention(Commands command, CommandSender sender)
        {
            var access = Decide(command, sender);
            return access == Access.BotNotAdmin ? Access.Ignore : access;
        }

        /// <summary>
        /// A button. <paramref name="group"/> is the group its data names, which <see cref="CommandSender.IsGroupAdmin"/> is
        /// about: anyone can send any data, so without one nobody is admin of it.
        /// </summary>
        internal static Access Decide(CallBacks button, CommandSender sender, long? group)
        {
            if (button.DevOnly && !sender.IsDev) return Access.Ignore;
            if (button.UploadAdmin && !sender.IsLanguageAdmin()) return Access.Ignore;
            if (button.GroupAdminOnly && (group == null || !sender.IsGlobalAdmin && !sender.IsDev && !sender.IsGroupAdmin())) return Access.NotAdmin;
            if (button.InGroupOnly && sender.InPrivate) return Access.Ignore;
            return Access.Run;
        }
    }
}
