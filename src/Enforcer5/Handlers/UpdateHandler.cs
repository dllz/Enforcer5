using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Enforcer5.Actions;
using Enforcer5.Helpers;
using Enforcer5.Models;
using StackExchange.Redis;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.InlineQueryResults;
using Telegram.Bot.Types.ReplyMarkups;
using Telegram.Bot;

#pragma warning disable CS4014 // Because this call is not ed, execution of the current method continues before the call is completed
namespace Enforcer5.Handlers
{

    internal static class UpdateHandler
    {
        /// <summary>
        /// Entry point for the update consumers. The consumer awaits this, so the work it covers is
        /// what bounds concurrency - which is why only Redis-bound work is awaited here. Callbacks
        /// and inline queries run blocking Telegram handlers, so they go to the action pool.
        /// </summary>
        internal static async Task RouteAsync(Update update, DateTime receivedAt)
        {
            if (IsChannelDirectMessages(update)) return;
            switch (update.Type)
            {
                case UpdateType.CallbackQuery:
                    PrincipalObserver.Observe(update);
                    Bot.DispatchInteractive(() => HandleCallback(update.CallbackQuery), "HandleCallback");
                    break;
                case UpdateType.InlineQuery:
                    PrincipalObserver.Observe(update);
                    Bot.DispatchInteractive(() => HandleInlineQuery(update.InlineQuery), "HandleInlineQuery");
                    break;
                case UpdateType.EditedMessage:
                    // A post edited into spam after it got past the checks: raid detection sees it again.
                    var edited = update.EditedMessage;
                    if (edited?.From == null || edited.Chat.Type is not (ChatType.Group or ChatType.Supergroup)) return;
                    if (Detection.AdminChats.IsAdminChat(edited.Chat.Id)) return; // nothing is checked in an admin chat
                    if (await BotRights.IsAdminAsync(edited.Chat.Id) == false) return; // extra-only: nothing is moderated
                    if (!BotSenderFilter.Accept(edited))
                    {
                        // Another bot's post edited: checked like a member's when its posts are (Detection/BotGuard).
                        switch (await Detection.BotGuard.JudgeAsync(edited))
                        {
                            case Detection.BotVerdict.Remove:
                                Detection.BotGuard.Remove(edited);
                                return;
                            case Detection.BotVerdict.Ignore:
                                return;
                        }
                    }
                    var editCtx = await MessageContext.BuildAsync(new Update { Id = update.Id, Message = edited }, receivedAt);
                    if (!editCtx.Complete) return;
                    // The edit rules, for posts of any age: an old post edited is the attack they are for.
                    Bot.Dispatch(() => Detection.EditCheck.OnEditAsync(editCtx), "EditCheck");
                    // The filters and the newcomer signs on what it says now.
                    Detection.FilterCheck.OnMessage(editCtx);
                    Detection.MessageSigns.OnMessage(editCtx);
                    Detection.NameSigns.OnMessage(editCtx);
                    Detection.BannedMedia.OnMessage(editCtx);
                    Detection.NsfwSigns.OnMessage(editCtx);
                    Detection.EmojiCheck.OnMessage(editCtx);
                    Detection.SimilarToBanned.OnMessage(editCtx);
                    if (edited.Date.ToUniversalTime() < Bot.StartTime.AddDays(-2)) return; // too old for raid detection
                    await Raids.RaidGuard.OnMessageAsync(editCtx, edited: true);
                    break;
                case UpdateType.MyChatMember:
                    // The bot's own status or rights changed: the admin list is asked again, and jobs
                    // waiting for the rights are tried now rather than at the next probe.
                    if (update.MyChatMember?.Chat is { } changed)
                    {
                        // Removed, muted, or let post again (Helpers/BotRights).
                        BotRights.OnMyChatMember(update.MyChatMember);
                        AdminDirectory.Forget(changed.Id);
                        // Added to the group (again): its / menu is hidden there if the group turned it off.
                        if (update.MyChatMember.OldChatMember is ChatMemberLeft or ChatMemberBanned &&
                            update.MyChatMember.NewChatMember is not (ChatMemberLeft or ChatMemberBanned))
                            GroupCommandMenus.Added(changed.Id);
                        if (update.MyChatMember.NewChatMember is ChatMemberAdministrator { CanRestrictMembers: true })
                            Enforcement.EnforcementQueue.RightsChanged(changed.Id);
                    }
                    break;
                case UpdateType.ChatMember:
                    // Joins and leaves, with the invite link used: for raid detection and its capture.
                    PrincipalObserver.Observe(update);
                    if (update.ChatMember?.Chat is { } memberChat && Detection.AdminChats.IsAdminChat(memberChat.Id)) break;
                    MemberEvents.FromChatMember(update.ChatMember);
                    break;
                case UpdateType.ChatJoinRequest:
                    // Off the consumer: it asks the Werewolf API and Telegram.
                    Bot.Dispatch(() => Joins.JoinRequests.OnRequestAsync(update.ChatJoinRequest), "JoinRequest");
                    break;
                default:
                    if (update.Message == null) return;
                    // A basic group upgraded to a supergroup: its data moves to the new id (Helpers/GroupMigration).
                    if (update.Message.MigrateToChatId != null || update.Message.MigrateFromChatId != null)
                        GroupMigration.OnMessage(update.Message);
                    if ((update.Message?.Date.ToUniversalTime() ?? DateTime.MinValue) < Bot.StartTime.AddMinutes(-2))
                        return; //toss it
                    // Other bots' messages (Bot-to-Bot Communication Mode, guest bots) never run commands; in a group
                    // they are checked like a member's, or removed (Detection/BotGuard). Trusted bots are people here.
                    await HandleUpdate(update, receivedAt, fromBot: !BotSenderFilter.Accept(update.Message));
                    break;
            }
        }

        /// <summary>
        /// The direct messages chat of a channel the bot is in. It looks like a supergroup, but nobody can be banned there
        /// (only in the channel) and a post needs a topic, so the bot does nothing in it.
        /// </summary>
        private static bool IsChannelDirectMessages(Update update)
        {
            var chat = update.Message?.Chat ?? update.EditedMessage?.Chat ?? update.CallbackQuery?.Message?.Chat ??
                       update.ChatMember?.Chat ?? update.MyChatMember?.Chat ?? update.ChatJoinRequest?.Chat;
            return chat?.IsDirectMessages == true;
        }

        private static void Log(Update update, string text, Models.Commands command = null)
        {
            // journald already timestamps each line, so log content only.
            var latency = (DateTime.UtcNow - update.Message.Date.ToUniversalTime()).ToString(@"mm\:ss\.ff");
            var from = update.Message.From.FirstName;

            if (text.Equals("text"))
            {
                var name = command?.Method.GetMethodInfo().Name ?? "";
                Console.WriteLine($"{name} {latency} {from} -> [{update.Message.Chat.Title} {update.Message.Chat.Id}]");
            }
            else if (text.Equals("chatMember"))
            {
                Console.WriteLine($"{latency} {from} -> [{update.Message.NewChatMember?.FirstName} {update.Message.NewChatMember?.Id}]");
            }
            else if (text.Equals("extra"))
            {
                Console.WriteLine($"{latency} {from} -> [{update.Message.Chat.Title} {update.Message.Chat.Id}]");
            }
        }
        private static void Log(CallbackQuery update, Models.CallBacks command = null)
        {
            var name = command?.Method.GetMethodInfo().Name ?? "";
            Console.WriteLine($"{name} {update.Message?.From?.FirstName} -> [{update.From.FirstName} {update.From.Id}]");
        }

        private static void Log(InlineQuery update, string text, Models.Queries command = null)
        {
            var name = command?.Method?.GetMethodInfo().Name ?? "";
            Console.WriteLine($"{name} Query: {text} [{update.From.FirstName} {update.From.Id}]");
        }

        private static async Task HandleUpdate(Update update, DateTime receivedAt, bool fromBot = false)
        {
            {
                // Another bot in private: nothing for us.
                if (fromBot && update.Message.Chat.Type == ChatType.Private) return;
                // Another edition's group: a bot's message is no reason to say so, or to leave.
                if (fromBot && !await ServesAsync(update.Message.Chat.Id)) return;
#if PREMIUM
                if (update.Message.Chat.Type != ChatType.Private && !await PremiumServesAsync(update.Message))
                    return;
#endif
                if (fromBot)
                {
                    switch (await Detection.BotGuard.JudgeAsync(update.Message))
                    {
                        case Detection.BotVerdict.Ignore:
                            return;
                        case Detection.BotVerdict.Remove:
                            PrincipalObserver.Observe(update);
                            Detection.BotGuard.Remove(update.Message);
                            return;
                    }
                }

                // Both ban checks in one pipelined batch, before we spend anything else on this chat.
                // In memory once the lists are loaded (Helpers/Roles).
                var bannedGroup = await Roles.ContainsAsync(0, Data.RoleList.BotBanned, update.Message.Chat.Id);
                if (bannedGroup || await Roles.ContainsAsync(0, Data.RoleList.BotBanned, update.Message.From.Id))
                {
                    if (update.Message.Chat.Type != ChatType.Private && bannedGroup)
                    {
                        Bot.Api.LeaveChat(update.Message.Chat.Id).Forget();
                    }
                    return;
                }

                // Names, titles and last-seen times for PostgreSQL; an in-memory write, flushed once a minute.
                PrincipalObserver.Observe(update);

                var background = new List<Task>();
                Interlocked.Increment(ref Bot.MessagesProcessed);

                try
                {
                    if (update.Message == null)
                    {
                        return;
                    }

                    // One batch for everything the per-message handlers need. Individual reads are
                    // allowed to fail: a timeout on one settings hash must not discard the whole
                    // update, which would silently drop commands.
                    var ctx = await MessageContext.BuildAsync(update, receivedAt);

                    // A group's admin chat: the bot is there to talk to the admins, never to moderate. Only
                    // commands, which run on the group (AdminChatCommands), and extras (Detection/AdminChats).
                    if (ctx.IsGroup && Detection.AdminChats.IsAdminChat(update.Message.Chat.Id))
                    {
                        CollectNames(update.Message);
                        if (update.Message.Type == MessageType.Text &&
                            (update.Message.Text.StartsWith("/") || update.Message.Text.StartsWith("#")))
                            Bot.DispatchInteractive(() => ExecuteTextCommands(update, adminChat: true), "ExecuteTextCommands");
                        else if (WarnRemovals.MayBeReasonReply(update.Message, Bot.Me.Id))
                            Bot.DispatchInteractive(() => AdminChatCommands.Reason(update.Message), "AdminChatWarnReason");
                        return;
                    }

                    // Not an admin here, but may post: extra-only mode (Daniel, 2026-11-06). Nothing is moderated or
                    // detected (it could not act on it); members' commands, extras and welcomes still work; an admin
                    // command is answered botNotAdmin at most every 3 hours (ExecuteTextCommands). Muted as well, it
                    // leaves (Helpers/MutedGroups). Not known yet (after a restart, or an hour of quiet): it waits for
                    // the admin list rather than taking itself for an admin (Daniel, 2026-12-15).
                    var extraOnly = ctx.IsGroup && await BotRights.IsAdminAsync(update.Message.Chat.Id) == false;

                    // Joins and leaves first, so raid detection counts this join before anything acts on it.
                    if (ctx.IsGroup && (update.Message.NewChatMembers?.Length > 0 || update.Message.LeftChatMember != null))
                        MemberEvents.FromServiceMessage(update.Message);

                    // Stats and commands run regardless; moderation only on a context we fully read.
                    // A bot's posts make no member of it: no counts, so no trust from them.
                    if (!fromBot) background.Add(CollectStats(ctx));
                    // Who is around, for the edits watched after it (Detection/EditAudience).
                    if (ctx.IsGroup) Detection.EditAudience.Saw(update.Message);
                    // Replies about a report, for its copies in the admins' private chats (Helpers/ReportStatus).
                    if (ctx.IsGroup && !fromBot) ReportStatus.OnMessage(update.Message);

                    var moderate = ctx.IsGroup && ctx.Complete && !extraOnly;
                    if (moderate)
                    {
                        // First, because a post made as a channel carries Telegram's shared
                        // placeholder as its sender: the per-user filters below would count every
                        // channel poster as one user, and try to ban that placeholder.
                        switch (OnMessage.ChannelPost(ctx))
                        {
                            case ChannelPostDecision.Remove:
                            case ChannelPostDecision.RemoveUnlessLinked:
                                return; // being deleted; the finally still awaits CollectStats
                            case ChannelPostDecision.Exempt:
                                moderate = false;
                                break;
                        }
                    }
                    if (moderate)
                    {
                        background.Add(Methods.IsRekt(ctx));
                        // Bots are left out of flood, games post fast (Daniel, 2026-10-31); the length checks
                        // that run with it still apply.
                        if (!fromBot) background.Add(OnMessage.AntiFlood(ctx));
                        else if (!ctx.Watched) OnMessage.AntiLength(ctx);
                        background.Add(Raids.RaidGuard.OnMessageAsync(ctx));

                        // Ahead of the type switch, because most inline bot traffic is GIFs and
                        // any type can be sent via a bot. A blocked bot's message, or a sticker from
                        // a blocked pack, is being deleted, so nothing below should act on it; the
                        // finally still awaits the work queued above.
                        if (OnMessage.BlockedInlineBot(ctx) || OnMessage.BlockedStickerSet(ctx)) return;
                        // An admin used an inline bot the group has not trusted: ask whether to (Detection/BotTrustPrompt).
                        if (update.Message.ViaBot != null && !fromBot) Detection.BotTrustPrompt.OnInlinePost(update.Message);

                        // Text, captions and the sender's name, for every kind of message.
                        if (update.Message.Type != MessageType.NewChatMembers) Detection.FilterCheck.OnMessage(ctx);
                        // What a media post was, so an edit that swaps it can be seen (Detection step 8).
                        Detection.EditCheck.Record(ctx);
                        // Links, mentions and forwards from new members, and the same post from several (step 9).
                        Detection.MessageSigns.OnMessage(ctx);
                        // A name that copies an admin or a bot, or claims to be staff, changed since joining (step 10).
                        Detection.NameSigns.OnMessage(ctx);
                        // A file an admin banned here, posted again (step 12).
                        Detection.BannedMedia.OnMessage(ctx);
                        // Nudity in a photo or sticker, where the group turned the check on (Detection/NsfwSigns).
                        Detection.NsfwSigns.OnMessage(ctx);
                        // Custom emoji: from a pack banned here, or NSFW (Detection/EmojiCheck).
                        Detection.EmojiCheck.OnMessage(ctx);
                        // Like a message or file that got someone removed, by the model service's vectors (step 15).
                        Detection.SimilarToBanned.OnMessage(ctx);
                    }

                    // The group an admin picked for the settings menu (/menu in private).
                    if (update.Message.ChatShared != null && update.Message.Chat.Type == ChatType.Private)
                    {
                        var shared = update.Message;
                        Bot.DispatchInteractive(() => Commands.MenuForSharedChat(shared), "MenuForSharedChat");
                    }

                    switch (update.Message.Type)
                    {
                        case MessageType.Unknown:
                            break;
                        case MessageType.Text:
                            if (moderate)
                            {
                                background.Add(OnMessage.CheckMedia(ctx));
                            }

                            // Test the prefix here so an ordinary chat line costs nothing; only a
                            // real command pays for a dispatch. The handlers are synchronous and
                            // can block behind Telegram, so they never run on a consumer.
                            var text = update.Message.Text;

                            // Another bot runs no commands and answers nothing (BotSenderFilter).
                            if (fromBot) break;

                            // The code of a join captcha's image, typed in private (Joins/JoinRequests).
                            if (Joins.JoinRequests.MayBeCode(update.Message))
                            {
                                var typed = update.Message;
                                Bot.Dispatch(() => Joins.JoinRequests.OnTypedAsync(typed), "JoinCaptchaCode");
                            }

                            // An admin's own captcha question or an invite link to check, asked for by the menu (Commands/Menu/CaptchaMenu).
                            if (update.Message.Chat.Type == ChatType.Private && !text.StartsWith("/"))
                            {
                                var question = update.Message;
                                Bot.DispatchInteractive(() => {
                                    Commands.CaptchaQuestionTyped(question);
                                    Commands.CaptchaLinkTyped(question);
                                }, "CaptchaQuestion");
                            }

                            // A typed warn removal reason. The cheap test runs inline; the Redis
                            // lookup only for replies to the bot, and off the consumer.
                            if (ctx.IsGroup && WarnRemovals.MayBeReasonReply(update.Message, Bot.Me.Id))
                            {
                                var reply = update.Message;
                                Bot.DispatchInteractive(() => WarnRemovals.AnswerFromReply(reply), "WarnReasonReply");
                            }

                            if (text.StartsWith("/") || text.StartsWith("#") ||
                                text.StartsWith("@admin") || text.StartsWith("@pingall"))
                            {
                                Bot.DispatchInteractive(() => ExecuteTextCommands(update, extraOnly: extraOnly), "ExecuteTextCommands");
                            }
                            break;
                        case MessageType.Photo:
                        case MessageType.Animation:
                        case MessageType.Audio:
                        case MessageType.Video:
                        case MessageType.Voice:
                        case MessageType.Document:
                        case MessageType.Sticker:
                        case MessageType.Location:
                        case MessageType.Contact:
                        case MessageType.Venue:
                            if (moderate)
                            {
                                background.Add(OnMessage.CheckMedia(ctx));
                            }
                            break;
                        case MessageType.NewChatMembers:
                            if (update.Message.NewChatMembers != null && update.Message.NewChatMembers.Length > 0)
                            {
                                Bot.DispatchAction(() => HandleNewChatMembers(ctx, extraOnly), "HandleNewChatMembers");
                            }
                            break;
                        case MessageType.Game:
                            break;
                        default:
                            break;
                    }
                }
                catch (Exception ex)
                {
                    ErrorReporter.Report(ex, "HandleUpdate");
                }
                finally
                {
                    // Awaiting here is what makes the consumer pool a real concurrency limit -
                    // without it we would be back to unbounded fan-out.
                    try
                    {
                        await Task.WhenAll(background);
                    }
                    catch (Exception e)
                    {
                        ErrorReporter.Report(e, "Message handler");
                    }
                }
            }
        }

        /// <summary>
        /// The blocking command-dispatch path, unchanged apart from logging inline instead of
        /// spawning a task per log line. Runs on the pool via Task.Run.
        /// </summary>
        private static void ExecuteTextCommands(Update update, bool adminChat = false, bool extraOnly = false)
        {
            // Not in an admin chat: a reply there points at none of the group's messages.
            if (!adminChat && update.Message.ReplyToMessage != null && update.Message.Chat.Type != ChatType.Private &&
                CommandChain.Split(update.Message.Text, Bot.Me.Username) is { } chain)
            {
                ExecuteChain(update, chain, extraOnly);
                return;
            }
            if (update.Message.Text.StartsWith("/"))
            {
                var args = GetParameters(update.Message.Text);
                var address = CommandAddress.Parse(args[0], Bot.Me.Username);
                if (!address.ForMe) return; // /cmd@otherbot
                args[0] = address.Trigger;
                var command = Bot.Commands.FirstOrDefault(
                    x => String.Equals(x.Trigger, args[0], StringComparison.CurrentCultureIgnoreCase));
                if (command != null && !AnswersHere(command, address, update.Message.Chat.Id)) return;
                if (command != null && adminChat && !AdminChatCommands.Own.Contains(command.Trigger) &&
                    !command.DevOnly && !command.GlobalAdminOnly && !command.UploadAdmin)
                {
                    if (!CommandGate.Admit(update.Message)) return;
                    if (AdminChatCommands.GroupOnly.Contains(command.Trigger)) AnswerAdminChat(update.Message);
                    else AdminChatCommands.Typed(update.Message, command);
                    Log(update, "text", command);
                    return;
                }
                if (command != null)
                {
                    // Esme (the relay bot) may run the language upload, and nothing else a bot could.
                    var granted = BotSenderFilter.IsGrantedCommand(update.Message.From.Id, command.Trigger);
                    // Every known command passes the limiter; unknown ones cost nothing and do nothing.
                    if (!CommandGate.Admit(update.Message))
                    {
                        return;
                    }
                    if (command.DevOnly && !Constants.Devs.Contains(update.Message.From.Id))
                    {
                        return;
                    }
                    if (extraOnly && command.GroupAdminOnly)
                    {
                        // Not an admin here: admin commands do nothing, and say so at most every 3 hours.
                        if (MutedGroups.MayTellNotAdmin(update.Message.Chat.Id))
                            Bot.SendReply(Methods.GetLocaleString(Methods.GetGroupLanguage(update.Message, true).Doc, "botNotAdmin"),
                                update.Message);
                        return;
                    }
                    if (command.GroupAdminOnly && !Methods.IsGroupAdmin(update) &
                        !Methods.IsGlobalAdmin(update.Message.From.Id) & !Constants.Devs.Contains(update.Message.From.Id) &&
                        // These act on the linked group: its admins may, whoever is admin of the chat itself.
                        !(adminChat && Commands.AccountCommandNames.Contains(command.Trigger) &&
                          Detection.AdminChats.GroupsOf(update.Message.Chat.Id).Any(g => Methods.IsGroupAdmin(update.Message.From.Id, g))))
                    {
                        Bot.SendReply(
                            Methods.GetLocaleString(Methods.GetGroupLanguage(update.Message, true).Doc,
                                "userNotAdmin"), update.Message);
                        return;
                    }
                    if (Constants.Devs.Contains(update.Message.From.Id) & (command.GroupAdminOnly | command.DevOnly))
                    {
                        Service.LogDevCommand(update, update.Message.Text);
                    }

                    if (command.InGroupOnly && update.Message.Chat.Type == ChatType.Private)
                    {
                        return;
                    }
                    if (command.RequiresReply && update.Message.ReplyToMessage == null)
                    {
                        var lang = Methods.GetGroupLanguage(update.Message, true);
                        Bot.SendReply(Methods.GetLocaleString(lang.Doc, "noReply"), update);
                        return;
                    }
                    if (command.UploadAdmin && !granted && !Methods.IsLangAdmin(update.Message.From.Id))
                    {
                        return;
                    }
                    if (command.GlobalAdminOnly && !Methods.IsGlobalAdmin(update.Message.From.Id))
                    {
                        return;
                    }
                    Interlocked.Increment(ref Bot.CommandsReceived);
                    try
                    {
                        command.Method.Invoke(update, args);
                    }
                    catch (Exception e) when (e.Message == "UnableToResolveUsername")
                    {
                        // Someone the bot has never seen, or a typo, in a command that does not answer it itself.
                        Bot.SendReply(Methods.GetLocaleString(Methods.GetGroupLanguage(update.Message, true).Doc, "UnableToGetID"),
                            update.Message);
                    }
                    Log(update, "text", command);
                }
            }
            else if (update.Message.Text.StartsWith("#"))
            {
                string[] args = new string[1];
                args[0] = update.Message.Text;
                if (update.Message.Chat.Type == ChatType.Private)
                {
                    return;
                }
                if (!CommandGate.Admit(update.Message))
                {
                    return;
                }
                Log(update, "extra");
                Commands.SendExtra(update, args);
            }
            else if (adminChat)
            {
                return; // @admin and @pingall: the admins are already here
            }
            else if (update.Message.Text.StartsWith("@admin") | update.Message.Text.StartsWith("@pingall"))
            {
                var args = GetParameters(update.Message.Text);
                var address = CommandAddress.Parse(args[0], Bot.Me.Username);
                if (!address.ForMe) return;
                args[0] = address.Trigger;
                var command = Bot.Commands.FirstOrDefault(
                    x => String.Equals(x.Trigger, args[0], StringComparison.CurrentCultureIgnoreCase));
                if (command != null)
                {
                    Log(update, "text", command);
                    // A burst of reports is a sign of a raid, whether or not this one gets through.
                    if (update.Message.Chat.Type != ChatType.Private)
                        Raids.RaidGuard.OnReport(update.Message.Chat.Id);
                    if (!CommandGate.Admit(update.Message))
                    {
                        return;
                    }
                    if (command.DevOnly & !Constants.Devs.Contains((long)update.Message.From.Id))
                    {
                        return;
                    }
                    if (extraOnly && command.GroupAdminOnly) return;
                    if (command.GroupAdminOnly & !Methods.IsGroupAdmin(update) &
                        !Methods.IsGlobalAdmin(update.Message.From.Id))
                    {
                        Bot.SendReply(
                            Methods.GetLocaleString(Methods.GetGroupLanguage(update.Message, true).Doc,
                                "userNotAdmin"), update.Message);
                        return;
                    }
                    if (command.InGroupOnly & update.Message.Chat.Type == ChatType.Private)
                    {
                        return;
                    }
                    if (command.RequiresReply & update.Message.ReplyToMessage == null)
                    {
                        var lang = Methods.GetGroupLanguage(update.Message, true);
                        Bot.SendReply(Methods.GetLocaleString(lang.Doc, "noReply"), update);
                        return;
                    }
                    if (command.GlobalAdminOnly & !Methods.IsGlobalAdmin(update.Message.From.Id))
                    {
                        return;
                    }
                    Interlocked.Increment(ref Bot.CommandsReceived);
                    command.Method.Invoke(update, args);
                }
            }
        }

        private static readonly System.Reflection.MethodInfo CloneMethod =
            typeof(object).GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        /// <summary>
        /// Runs each command of a chain (<see cref="CommandChain"/>) as a message of its own with the same reply: its own
        /// rights check, cost, answer and log line. One that fails does not stop the next.
        /// </summary>
        private static void ExecuteChain(Update update, IReadOnlyList<string> chain, bool extraOnly)
        {
            var before = ErrorReporter.Current;
            try
            {
                foreach (var text in chain)
                {
                    var message = (Message)CloneMethod.Invoke(update.Message, null);
                    message.Text = text;
                    message.Entities = null; // their places are the whole text's; the reply says who is meant
                    var part = new Update { Id = update.Id, Message = message };
                    ErrorReporter.Current = ErrorContext.From(part); // what the log channel and the labels read
                    try
                    {
                        ExecuteTextCommands(part, extraOnly: extraOnly);
                    }
                    catch (Exception e)
                    {
                        ErrorReporter.Report(e, "A command in a chain");
                    }
                }
            }
            finally
            {
                ErrorReporter.Current = before;
            }
        }

        /// <summary>A command that only works in the group itself, in an admin chat: says what the bot is for here.</summary>
        private static void AnswerAdminChat(Message message)
        {
            var lang = Methods.GetGroupLanguage(message, true).Doc;
            var titles = Detection.AdminChats.GroupsOf(message.Chat.Id)
                .Select(g => ChatDetails.GetAsync(g).GetAwaiter().GetResult()?.Title ?? g.ToString());
            Bot.SendReply(Methods.GetLocaleString(lang, "adminChatMode", string.Join(", ", titles)), message);
        }

        /// <summary>Names and usernames of who posts, so @mentions resolve; nothing is counted in an admin chat.</summary>
        private static void CollectNames(Message message)
        {
            try
            {
                if (message.From == null) return;
                Redis.db.HashSetAsync($"user:{message.From.Id}", "name", message.From.FirstName);
                if (message.From.Username != null)
                {
                    Redis.db.HashSetAsync("bot:usernames", $"@{message.From.Username.ToLower()}", message.From.Id);
                    Redis.db.HashSetAsync($"user:{message.From.Id}", "username", $"@{message.From.Username.ToLower()}");
                }
                Redis.db.HashSetAsync($"chat:{message.Chat.Id}:details", "name", message.Chat.Title);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "CollectNames");
            }
        }

        /// <summary>
        /// Whether this edition acts in the group, asking nothing and changing nothing: the premium edition only in
        /// premium groups and their admin chats, the normal one everywhere. For updates that are not a member's
        /// message (member updates, other bots), where <c>PremiumServesAsync</c>'s notice would be wrong.
        /// </summary>
        internal static async Task<bool> ServesAsync(long chatId)
        {
#if PREMIUM
            if (await Roles.ContainsAsync(0, Data.RoleList.Premium, chatId)) return true;
            foreach (var group in Detection.AdminChats.GroupsOf(chatId))
                if (await Roles.ContainsAsync(0, Data.RoleList.Premium, group)) return true;
            return false;
#else
            await Task.CompletedTask;
            return true;
#endif
        }

#if PREMIUM
        /// <summary>What the premium edition says before it leaves a group that is not premium.</summary>
        internal static string NoLongerActive =>
            "This bot only works in Enforcer Premium groups, so it is leaving this one. Please add @enforcerbot instead: " +
            $"it has the same features. News and updates: @{Constants.announcementGroup}";

        /// <summary>
        /// Whether the premium edition serves this group: a premium group, or the admin chat of one. Otherwise it
        /// says it is no longer active and leaves, except right after it was added, so the /start of a "Link admin
        /// chat" button (which follows the join) can link the chat; that /start is handled here.
        /// </summary>
        private static async Task<bool> PremiumServesAsync(Message message)
        {
            var chatId = message.Chat.Id;
            if (await Roles.ContainsAsync(0, Data.RoleList.Premium, chatId)) return true;
            foreach (var group in Detection.AdminChats.GroupsOf(chatId))
                if (await Roles.ContainsAsync(0, Data.RoleList.Premium, group)) return true;

            // Added just now: wait for the link's /start rather than leaving at once.
            if (message.NewChatMembers?.Any(m => m.Id == Bot.Me.Id) == true) return false;
            if (message.Text is { } text && text.StartsWith("/"))
            {
                var args = GetParameters(text);
                var address = CommandAddress.Parse(args[0], Bot.Me.Username);
                if (address.ForMe && string.Equals(address.Trigger, "start", StringComparison.OrdinalIgnoreCase) &&
                    args[1]?.StartsWith(Commands.AdminChatStart, StringComparison.OrdinalIgnoreCase) == true)
                {
                    var token = args[1].Substring(Commands.AdminChatStart.Length).Trim();
                    Bot.DispatchInteractive(() => Commands.LinkAdminChat(message, token), "LinkAdminChat");
                    return false;
                }
            }

            // Just started, and what says so is not read yet: this may be a premium group's admin chat. Wait for that
            // rather than leave (it left one after the deploy of 2026-12-27).
            if (!Detection.AdminChats.Loaded || !Roles.Loaded) return false;

            // Fires for every message from a non-premium group, so it must not occupy a consumer.
            Bot.DispatchAction(() =>
            {
                Bot.Send(NoLongerActive, chatId);
                Bot.Api.LeaveChat(chatId).Forget();
            }, "PremiumNotice");
            return false;
        }
#endif

        /// <summary>Join handling. Blocking throughout, so it runs on the bounded action pool.</summary>
        private static void HandleNewChatMembers(MessageContext ctx, bool extraOnly)
        {
            var update = ctx.Update;
            try
            {
                // No longer skipped for someone throttled for command spam: that skipped Mute On Join
                // and the join checks for exactly the accounts most likely to be spammers.
                Log(update, "chatMember");
                var chatId = update.Message.Chat.Id;
                var joiners = update.Message.NewChatMembers ?? Array.Empty<User>();
                // Extra-only (not an admin here, as HandleUpdate found): the welcome, nothing that would act on the newcomers.
                foreach (var joiner in joiners) ForgetTempban(chatId, joiner.Id);
                if (!extraOnly)
                {
                    Detection.FilterCheck.OnJoin(ctx);
                    Detection.MessageSigns.OnJoin(ctx);
                    Detection.ProfileSigns.OnJoin(ctx);
                    Detection.NsfwSigns.OnJoin(ctx);
                }
                if (joiners.Any(j => j.Id == Bot.Me.Id))
                {
                    Service.BotAdded(update.Message);
                }
                else
                {
                    try
                    {
                        Service.Welcome(update.Message);
                    }
                    catch (Exception e)
                    {
                        // A welcome that could not go out (no media rights, the last welcome not deletable) must not
                        // keep Mute On Join from the newcomers below, as it did before 2026-11-06.
                        if (!TelegramErrors.IsExpected(e)) ErrorReporter.Report(e, "Welcome");
                    }
                    // Everyone added in one go, not just the first: a mass add is how a raid gets
                    // round Mute On Join.
                    var muteOnJoin = (ctx.Policy ?? Detection.DetectionSettings.For(chatId)).MuteOnJoin;
                    var lang = ctx.Lang ?? Methods.GetGroupLanguage(chatId).Doc;
                    if (muteOnJoin && !extraOnly)
                    {
                        foreach (var joiner in joiners)
                            Methods.MuteUser(chatId, joiner.Id, lang, source: ActionSource.MuteOnJoin);
                    }
                }
#if PREMIUM
                if (!extraOnly && (update.Message.Chat.Id == -1001060486754 | update.Message.Chat.Id == -1001030085238) && update.Message.NewChatMembers.Length > 1)
                {
                    for (int i = 0; i < update.Message.NewChatMembers.Length; i++)
                    {
                        Detection.DetectionEngine.Checked(chatId, update.Message.NewChatMembers[i].Id, null, Detection.SignCatalog.MassAdd,
                            "tempban", evidence: new { added = update.Message.NewChatMembers.Length, by = update.Message.From.Id });
                        try
                        {
                            // No pause between them: the enforcement queue and the gateway pace the calls.
                            bool res = Commands.Tempban(update.Message.NewChatMembers[i].Id, update.Message.Chat.Id, 60, message: $"User: {Ids.Mark(update.Message.NewChatMembers[i].Id)} has been tempbanned for an hour as they were added by {Ids.Mark(update.Message.From.Id)}", reason: "Added in a mass add", source: ActionSource.Detection);
                        }
                        catch (Exception e)
                        {
                            ErrorReporter.Report(e, "Tempbanning a mass-added member");
                        }
                    }
                    Detection.DetectionEngine.Checked(chatId, update.Message.From.Id, update.Message, Detection.SignCatalog.MassAdd,
                        "tempban", evidence: new { added = update.Message.NewChatMembers.Length, adder = true });
                    try
                    {
                        bool res = Commands.Tempban(update.Message.From.Id, update.Message.Chat.Id, 120, message: $"User: {Ids.Mark(update.Message.From.Id)} has been tempbanned for 2 hours as they added to many members", reason: "Mass-added members", source: ActionSource.Detection);
                    }
                    catch (Exception e)
                    {
                        ErrorReporter.Report(e, "Tempbanning a mass-adder");
                    }
                }
#endif
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "NewChatMembers");
            }
        }

        /// <summary>
        /// Someone tempbanned here is back (an admin let them in early): their tempban is forgotten, so the
        /// expiry check does not act on them later and /tempbans no longer lists them.
        /// </summary>
        private static void ForgetTempban(long chatId, long userId)
        {
            var had = (Data.Repositories.Tempbans as TempbanStore)?.MayHave(chatId, userId) != false;
            Data.Repositories.Tempbans.CancelAsync(chatId, userId).GetAwaiter().GetResult();
            if (had) Actions.MemberNotices.Forgotten(chatId, userId);
        }

        // The one-time Redis settings migrations (lenghtUpdate3, lenghtUpdate, dbUpdate:lenghtUpdate, dbUpdate:lenghtUpdat4)
        // went with rollout steps 12 and 15: the settings and warn counts are in PostgreSQL, and the import reads the old
        // keys as those migrations left them (a missing Help is "yes", as the last of them would have set it).
        private static async Task CollectStats(MessageContext ctx)
        {
            var updateMessage = ctx.Message;
            try
            {
                //Console.WriteLine("Collecting Stats");
                Redis.db.HashIncrementAsync("bot:general", "messages");
                Redis.db.HashSetAsync($"user:{updateMessage.From.Id}", "name", updateMessage.From.FirstName);            
                if (updateMessage?.From?.Username != null)
                {
                    Redis.db.HashSetAsync("bot:usernames", $"@{updateMessage.From.Username.ToLower()}", updateMessage.From.Id);                                   
                    Redis.db.HashSetAsync($"user:{updateMessage.From.Id}", "username", $"@{updateMessage.From.Username.ToLower()}");
                }
                if (updateMessage?.ForwardFrom?.Username != null)
                {
                    Redis.db.HashSetAsync("bot:usernames", $"@{updateMessage.ForwardFrom.Username.ToLower()}", updateMessage.ForwardFrom.Id);                    
                    Redis.db.HashSetAsync($"user:{updateMessage.ForwardFrom.Id}", "username", $"@{updateMessage.ForwardFrom.Username.ToLower()}");
                }
                // An inline bot never posts itself: without this, /trustbot @gifbot could not find it.
                if (updateMessage?.ViaBot?.Username != null)
                    Redis.db.HashSetAsync("bot:usernames", $"@{updateMessage.ViaBot.Username.ToLower()}", updateMessage.ViaBot.Id);
                if (updateMessage?.Chat.Type != ChatType.Private)
                {
                    Redis.db.HashSetAsync($"chat:{updateMessage.Chat.Id}:details", "name", updateMessage.Chat.Title);
                    if (updateMessage?.From != null)
                    {
                        Redis.db.HashIncrementAsync($"chat:{updateMessage.From.Id}", "msgs");
                        // Messages they wrote here: a join or leave is not one (it made every joiner
                        // one message closer to established).
                        if (updateMessage.NewChatMembers == null && updateMessage.LeftChatMember == null)
                        {
                            var member = $"{updateMessage.Chat.Id}:users:{updateMessage.From.Id}";
                            var count = await Redis.db.HashIncrementAsync(member, "msgs");
                            // When they first talked here, for the trust levels. Only known for members
                            // whose first message comes after this was added; for the others, their
                            // count says they are not new.
                            if (count == 1)
                            {
                                _ = Redis.db.HashSetAsync(member, "first", Clock.UtcNow.ToUnixTime(), When.NotExists);
                                // Media as a first post, a first post soon after joining (Detection step 9).
                                if (ctx.Complete)
                                {
                                    Detection.MessageSigns.OnFirstPost(ctx);
                                    // Their bio and personal channel, if they are new (step 11).
                                    Detection.ProfileSigns.OnFirstPost(ctx);
                                    // Their profile photos and personal channel, where the NSFW check is on.
                                    Detection.NsfwSigns.OnFirstPost(ctx);
                                }
                            }
                            RaidCapture.Message(updateMessage, count);
                        }
                        Redis.db.HashSetAsync($"chat:{updateMessage.Chat.Id}:userlast", updateMessage.From.Id, System.DateTime.Now.Ticks);
                        Redis.db.StringSetAsync($"chat:{updateMessage.Chat.Id}:chatlast", DateTime.Now.Ticks);
                    }
                }
            }
            catch (Exception e)
            {
                // Never Bot.Send from here: this runs per message, so a systematic fault used to
                // produce one send per message, hit 429, and sleep pool threads for a minute.
                // ErrorReporter is safe: it is throttled and never blocks.
                ErrorReporter.Report(e, "CollectStats");
            }
        }
           
        /// <summary>
        /// Whether this edition answers <paramref name="command"/> here. A plain /uploadlanguage in the
        /// translators group reaches both bots if both are in it; only premium answers, so one file is not
        /// reviewed twice. Addressed to a bot (/uploadlanguage@enforcerbot), that bot answers.
        /// </summary>
        internal static bool AnswersHere(Models.Commands command, CommandAddress address, long chatId, bool premium = IsPremium) =>
            premium || address.Addressed || chatId != Constants.TranslatorsId ||
            !string.Equals(command.Trigger, "uploadlanguage", StringComparison.OrdinalIgnoreCase);

#if PREMIUM
        private const bool IsPremium = true;
#else
        private const bool IsPremium = false;
#endif

        private static string[] GetParameters(string input)
        {
            if (input.Length == 0)
            {
                return new string[] {"", null};
            }
            return input.Contains(" ") ? new[] { input.Substring(1, input.IndexOf(" ")).Trim(), input.Substring(input.IndexOf(" ") + 1) } : new[] { input.Substring(1).Trim(), null };
        }
        private static string[] GetInlineParameters(string input)
        {
            if (input.Length == 0)
            {
                return new string[] { "", null };
            }
            return input.Contains(" ") ? new[] { input.Substring(0, input.IndexOf(" ")).Trim(), input.Substring(input.IndexOf(" ") + 1) } : new[] { input, null };
        }
        /// <summary>The group a button's data names (<c>trigger:chatId:…</c>), or null.</summary>
        internal static long? CallbackChat(string[] args) =>
            args.Length >= 2 && long.TryParse(args[1], out var chatId) && chatId != 0 ? chatId : null;

        /// <summary>
        /// The group a button acts on when it belongs to the message it is under, or null when its data names
        /// another one: the admin check was on the group in the data, so an admin of one group could otherwise
        /// act on the group they press in. Handlers of such buttons must use this, never the message's chat.
        /// </summary>
        internal static long? OwnCallbackChat(CallbackQuery call, string[] args) =>
            CallbackChat(args) is { } chatId && call.Message?.Chat.Id == chatId ? chatId : null;

        private static string[] GetCallbackParameters(string input)
        {
            return input.Split(':');
        }

        internal static Message Send(string message, long id,
            InlineKeyboardMarkup customMenu = null, ParseMode parseMode = ParseMode.Html)
        {
            return Bot.Send(message, id, customMenu, parseMode);
        }

        internal static void HandleInlineQuery(InlineQuery q)
        {
            try
            {
                var query = q.Query;
                var com = GetInlineParameters(query);
                var results = new List<InlineQueryResultArticle>();
                var userLang = Methods.GetGroupLanguage(q.From).Doc;
                
                Models.Queries matchedTrigger = null;
                if(!string.IsNullOrEmpty(com[0]))
                {
                    try
                    {
                        matchedTrigger = Bot.Queries.First(x => x.Trigger.Contains(com[0]));
                    }
                    catch (InvalidOperationException)
                    {
                        // No inline query matches; handled as an unknown query below.
                    }                   
                }
                if (matchedTrigger == null)
                    matchedTrigger = new Models.Queries()
                    {
                        Trigger = ""
                    };
               var optionDictionary = new Dictionary<string, string>();
                Log(q, query, matchedTrigger);
                if (string.IsNullOrEmpty(matchedTrigger.Trigger) && !string.IsNullOrEmpty(com[0]))
                {
                    var helpArticles = InlineMethods.GetHelpArticles(com[0], userLang);
                    foreach (var help in helpArticles)
                    {
                        var des = new string(help.details.Take(50).ToArray());
                        results.Add(new InlineQueryResultArticle
                        {
                            Description = $"{des}...",
                            Title = $"{help.name}",
                            Id = help.name,
                            InputMessageContent = new InputTextMessageContent
                            {
                                LinkPreviewOptions = new LinkPreviewOptions { IsDisabled = true },
                                MessageText = help.details,
                                ParseMode = ParseMode.Html
                            }
                        });
                    }
                }
                else
                {

                    if (!string.IsNullOrEmpty(matchedTrigger.Trigger))
                    {
                        results = matchedTrigger.Method.Invoke(q.From, com, userLang);
                    }
                    else
                    {
                        var choices = Bot.Queries.Where(x => x.Trigger.ToLower().Contains(query.ToLower()));
                        foreach (var choice in choices)
                        {
                            results.Add(new InlineQueryResultArticle()
                            {
                                Description = Methods.GetLocaleString(userLang, $"{choice.Trigger}Description"),
                                Title = $"{choice.Title}",
                                Id = choice.Trigger,
                                InputMessageContent = new InputTextMessageContent()
                                {
                                    LinkPreviewOptions = new LinkPreviewOptions { IsDisabled = true },
                                    MessageText = Methods.GetLocaleString(userLang, "typeMore"),
                                    ParseMode = ParseMode.None
                                }
                            });
                        }
                    }
                }
                var menu = results.Take(50).Cast<InlineQueryResult>().ToArray();
                Bot.Api.AnswerInlineQuery(q.Id, menu, 0).Wait();

            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Inline query");
            }
        }

        // Not async void: it never awaited anything, and an escaping exception would have taken the
        // process down. Runs on the pool via RouteAsync.
        public static void HandleCallback(CallbackQuery update)
        {
            var callback = update.Data;
            if (!string.IsNullOrEmpty(callback))
            {

                try
                {
                    //if ((update.Message?.Date ?? DateTime.MinValue) < Bot.StartTime.AddMinutes(-20))
                    //    return; //toss it
                    var args = GetCallbackParameters(update.Data);
                    args[0] = args[0].Replace("@" + Bot.Me.Username, "");
                    //check for the command
                    // Console.WriteLine("Looking for command");
                    var callbacks = Bot.CallBacks.FirstOrDefault(
                        x =>
                            String.Equals(x.Trigger, args[0],
                                StringComparison.CurrentCultureIgnoreCase));
                    if (callbacks != null)
                    {                                               
                        if (!CommandGate.Admit(update))
                        {
                            return;
                        }
                        if (callbacks.DevOnly & !Constants.Devs.Contains(update.From.Id))
                        {
                            return;
                        }
                        if (callbacks.UploadAdmin & !Methods.IsLangAdmin(update.From.Id))
                        {
                            return;
                        }
                        long? logGroup = null;
                        if (callbacks.GroupAdminOnly)
                        {
                            // Anyone can send any data for a button: without a group to be admin of, nobody
                            // gets through (an empty id used to skip this check).
                            var raid = string.Equals(callbacks.Trigger, "raid", StringComparison.OrdinalIgnoreCase);
                            if (CallbackChat(args) is not { } adminOf || !Methods.MayManage(update.From.Id, adminOf))
                            {
                                if (raid && update.Message != null)
                                    Bot.Api.AnswerCallbackQuery(update.Id, Regex.Replace(Methods.GetLocaleString(
                                        Methods.GetGroupLanguage(update.Message.Chat.Id).Doc, "userNotAdmin"), "<[^>]+>", ""), true).Forget();
                                return;
                            }
                            logGroup = adminOf;
                        }
                        if (callbacks.InGroupOnly & update.Message.Chat.Type == ChatType.Private)
                        {
                            return;
                        }
                        Interlocked.Increment(ref Bot.CommandsReceived);
                        Log(update, callbacks);
                        // The menu as the admin saw it: the redraw may replace the message's keyboard.
                        var shown = (update.Message?.ReplyMarkup, update.Message?.Text);
                        var capture = MenuCapture.Begin();
                        var inAdminChat = false;
                        try
                        {
                            // Under an answer in the admin chat: as if it were in the group.
                            inAdminChat = AdminChatCommands.Button(update, callbacks.Trigger, logGroup, call => callbacks.Method.Invoke(call, args));
                            if (!inAdminChat)
                                callbacks.Method.Invoke(update, args);
                        }
                        catch (Exception e)
                        {
                            ErrorReporter.Report(e, $"Callback {callbacks.Trigger}");
                        }
                        finally
                        {
                            MenuCapture.End();
                        }
                        // After the button has done its work, and queued (LogQueue): a busy log channel
                        // never holds up the menu.
                        if (logGroup is { } group)
                            Service.LogCallback(group, update.From, update.Data, update.Message, shown, capture.Markup, inAdminChat);
                    }
                }
                catch (Exception e)
                {
                    ErrorReporter.Report(e, "Callback");
                }
            }
        }
    }
}



