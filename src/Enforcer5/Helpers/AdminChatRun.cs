using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Telegram.Bot.Requests.Abstractions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5.Helpers
{
    /// <summary>
    /// A group's command, or the button under its answer, used in the group's admin chat (Daniel, 2026-12-27;
    /// <c>Handlers/AdminChatCommands</c>). The command itself runs as if it were typed in the group: its update says so,
    /// and everything it reads and changes is the group's. What it answers belongs in the admin chat, and while a run is
    /// on (it flows with the work) that is told apart by one rule: a reply to the command, and an edit or delete of what
    /// was sent there, go to the admin chat; everything else goes where it says. A notice about a member
    /// (<see cref="Bot.SendNotice"/>) goes to both.
    /// </summary>
    internal sealed class AdminChatRun : IDisposable
    {
        private static readonly AsyncLocal<AdminChatRun> Running = new();

        private readonly long _group;
        private readonly long _adminChat;
        private readonly int _command;
        private readonly ConcurrentDictionary<int, byte> _messages = new();
        private readonly bool _silent;
        private int _asked;
        private volatile bool _over;

        private AdminChatRun(long group, long adminChat, int command, int? message, bool silent)
        {
            _silent = silent;
            _asked = command;
            _group = group;
            _adminChat = adminChat;
            _command = command;
            if (message is { } id) _messages[id] = 0;
        }

        /// <param name="command">The message answered to: the command, or the one the button is under.</param>
        /// <param name="message">A message of the bot in the admin chat the work may edit.</param>
        /// <param name="silent">
        /// Nothing is said in the group (Daniel, 2026-12-27): what would be goes to the admin chat instead. The messages it
        /// leaves there are remembered (<see cref="WasSilentAsync"/>), so what their buttons do stays silent as well.
        /// </param>
        internal static AdminChatRun Begin(long group, long adminChat, int command, int? message = null, bool silent = false) =>
            Running.Value = new AdminChatRun(group, adminChat, command, message, silent);

        /// <summary>How long a silent action's buttons stay silent; warns are rarely taken off later.</summary>
        internal static readonly TimeSpan SilentFor = TimeSpan.FromDays(180);

        private static string SilentKey(long adminChat, int messageId) => $"adminchat:silent:{adminChat}:{messageId}";

        /// <summary>Whether the bot's message in the admin chat came from a silent run.</summary>
        internal static async Task<bool> WasSilentAsync(long adminChat, int messageId) =>
            (await Redis.db.StringGetAsync(SilentKey(adminChat, messageId))).HasValue;

        private static AdminChatRun Current => Running.Value is { _over: false } run ? run : null;

        public void Dispose()
        {
            _over = true; // also for work it left behind
            if (Running.Value == this) Running.Value = null;
        }

        private bool Holds(int messageId) => messageId == _command || _messages.ContainsKey(messageId);

        /// <summary>
        /// <paramref name="messageId"/> is one of the admin chat's too: what an earlier step there was asked from. Without
        /// it, it would be taken for whatever message has that number in the group.
        /// </summary>
        internal static void Include(int messageId)
        {
            if (Current is not { } run) return;
            run._messages[messageId] = 0;
            run._asked = messageId; // the question answered since is deleted; this stays
        }

        /// <summary>Whether a command of <paramref name="chatId"/> is being run from its admin chat.</summary>
        internal static bool Is(long chatId) => Current?._group == chatId;

        /// <summary>Whether the group is to be told as well: a run for it, and not a silent one.</summary>
        internal static bool TellGroup(long chatId) => Current is { _silent: false } run && run._group == chatId;

        /// <summary>Whether a silent run for the group is on: nobody but the admin chat and the log channel hears of it.</summary>
        internal static bool IsSilent(long chatId) => Current is { _silent: true } run && run._group == chatId;

        /// <summary>Where a message meant for <paramref name="chatId"/> goes: a silent run's never to the group.</summary>
        internal static long SendChat(long chatId) => Current is { _silent: true } run && run._group == chatId ? run._adminChat : chatId;

        /// <summary>What the log channel links to: where it was asked for in the admin chat. Null outside a run for the group.</summary>
        internal static (long Chat, long Message)? LogLink(long chatId) =>
            Current is { } run && run._group == chatId ? (run._adminChat, run._asked) : null;

        /// <summary>Where a kick's notice, posted later by the queue, goes: the admin chat (as a reply) for a silent one, else the group on its own.</summary>
        internal static (long? Chat, int? ReplyTo)? KickNotice(long chatId) =>
            Current is not { } run || run._group != chatId ? null : run._silent ? (run._adminChat, run._command) : (null, null);

        /// <summary>The chat to tell whoever is acting in: the admin chat during a run for the group, else the group.</summary>
        internal static long AnswerChat(long chatId) => Current is { } run && run._group == chatId ? run._adminChat : chatId;

        /// <summary>Where a reply to <paramref name="messageId"/> of <paramref name="chatId"/> goes.</summary>
        internal static long ReplyChat(long chatId, int messageId) =>
            Current is { } run && run._group == chatId && run.Holds(messageId) ? run._adminChat : chatId;

        /// <summary>Which chat <paramref name="messageId"/>, to be edited or deleted in <paramref name="chatId"/>, is in.</summary>
        internal static long MessageChat(long chatId, int messageId) =>
            Current is { } run && run._group == chatId && run.Holds(messageId) ? run._adminChat : chatId;

        /// <summary>Says <paramref name="text"/> in the admin chat too, for a command whose own message goes to the group; nothing outside a run, or in a silent one, whose message is there already.</summary>
        internal static void Echo(string text)
        {
            if (Current is { _silent: false } run) Bot.SendReply(text, run._adminChat, run._command);
        }

        private static readonly ConcurrentDictionary<Type, (PropertyInfo Chat, PropertyInfo Reply, PropertyInfo Message)> Properties = new();

        /// <summary>The gateway, for the calls made straight on the API: sends the request to the admin chat where it belongs.</summary>
        internal static void Redirect(object request)
        {
            if (Current is not { } run || request is not IChatTargetable { ChatId.Identifier: { } chat } || chat != run._group) return;
            var (target, reply, message) = Properties.GetOrAdd(request.GetType(), type =>
                (type.GetProperty("ChatId"), type.GetProperty("ReplyParameters"), type.GetProperty("MessageId")));
            var there = reply?.GetValue(request) is ReplyParameters { MessageId: { } to } && run.Holds(to) ||
                        message?.GetValue(request) is int id && run.Holds(id) ||
                        run._silent && FloodControl.LaneOf(((IRequest)request).MethodName) == Lane.Message && message == null;
            if (there && target?.CanWrite == true) target.SetValue(request, new ChatId(run._adminChat));
        }

        /// <summary>The gateway: a message the run sent to the admin chat, which it may edit later.</summary>
        internal static void Sent(object result)
        {
            if (Current is not { } run || result is not Message message || message.Chat?.Id != run._adminChat) return;
            run._messages[message.MessageId] = 0;
            if (run._silent) Redis.db.StringSetAsync(SilentKey(run._adminChat, message.MessageId), "1", SilentFor).Forget();
        }
    }
}
