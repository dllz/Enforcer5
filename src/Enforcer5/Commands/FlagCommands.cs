using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using Enforcer5.Actions;
using Enforcer5.Attributes;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Enforcer5.Models;
using Newtonsoft.Json;
using StackExchange.Redis;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;
using Telegram.Bot;
#pragma warning disable CS4014
namespace Enforcer5
{
    public static partial class Commands
    {
        [Command(Trigger = "admin", InGroupOnly = true)]
        public static void Admin(Update update, string[] args)
        {
            if (Methods.IsGroupAdmin(update))
            {
                return;
            }
            var blocked = Roles.Contains(update.Message.Chat.Id, Data.RoleList.ReportBlocked, update.Message.From.Id);
            if (blocked)
                return;
            // An edit the Detection rules flagged, reported by a member: deleted for safety, whatever the reports setting.
            if (update.Message.ReplyToMessage != null)
                Detection.EditWatch.OnMemberReport(update.Message.Chat.Id, update.Message.ReplyToMessage, update.Message.From.Id);
            // Reports off (the menu's toggle; it never worked before rollout step 15).
            if (!GroupConfigs.For(update.Message.Chat.Id).Flag(ConfigFlag.Reports))
                return;
            var lang = Methods.GetGroupLanguage(update.Message, true).Doc;
            if (update.Message.ReplyToMessage != null)
            {
                var alreadyFlagged = Redis.db.HashExistsAsync($"flaggedReply:{update.Message.Chat.Id}:{update.Message.ReplyToMessage.MessageId}", "reported").Result;
                if (alreadyFlagged)
                {
                     Bot.SendReply(Methods.GetLocaleString(lang, "alreadyFlagged"), update.Message);
                    return;
                }
                 Redis.db.HashSetAsync($"flaggedReply:{update.Message.Chat.Id}:{update.Message.ReplyToMessage.MessageId}", "reported", "true");
                if (update.Message.ReplyToMessage.From.Id == Bot.Me.Id)
                {
                    return;
                }
                if (!update.Message.ReplyToMessage.From.IsBot &&
                    Methods.IsGroupAdmin(update.Message.ReplyToMessage.From.Id, update.Message.Chat.Id))
                {
                    return;
                }
            }
            var mods = GetModId(update.Message.Chat.Id);
            var repId = update.Message.MessageId;
            var msgId = update.Message.MessageId;
            var isReply = false;
            if (update.Message.ReplyToMessage != null)
            {
                isReply = true;
                msgId = update.Message.ReplyToMessage.MessageId;
            }
            var reporter = update.Message.From.FirstName;
            var username = update.Message.Chat.Username;
            if (update.Message.From.Username != null)
            {
                reporter = $"{reporter} (@{update.Message.From.Username})";
            }            
             SendToAdmins(mods, update.Message.Chat.Id, msgId, reporter, isReply, update.Message.Chat.Title, update.Message, repId, username, lang);
            Service.LogCommand(update, update.Message.Text);
        }

        [Command(Trigger = "admins", InGroupOnly = true, Menu = Attributes.CommandMenu.Hidden)]
        public static void Admins(Update update, string[] args) => Admin(update, args);

        [Command(Trigger = "report", InGroupOnly = true)]
        public static void Report(Update update, string[] args) => Admin(update, args);

        [Command(Trigger = "adminoff", InGroupOnly = true, GroupAdminOnly = true)]
        public static void AdminOff(Update update, string[] args)
        {
            var lang = Methods.GetGroupLanguage(update.Message, true).Doc;
            var userId = Methods.GetUserId(update, args);
            var chatId = update.Message.Chat.Id;
             Roles.Set(chatId, Data.RoleList.AdminReportsOff, userId, true, update.Message.From.Id);
             Bot.SendReply(Methods.GetLocaleString(lang, "off"), update);
        }
        [Command(Trigger = "adminon", InGroupOnly = true, GroupAdminOnly = true)]
        public static void AdminOn(Update update, string[] args)
        {
            var lang = Methods.GetGroupLanguage(update.Message,true).Doc;
            var userId = Methods.GetUserId(update, args);
            var chatId = update.Message.Chat.Id;
             Roles.Set(chatId, Data.RoleList.AdminReportsOff, userId, false, update.Message.From.Id);
             Bot.SendReply(Methods.GetLocaleString(lang, "on"), update);
        }

        [Command(Trigger = "solved", InGroupOnly = true, GroupAdminOnly = true)]
        public static void Solved(Update update, string[] args)
        {
            var lang = Methods.GetGroupLanguage(update.Message,true).Doc;
            var chatId = update.Message.Chat.Id;
            int reportId;
            if (update.Message.ReplyToMessage != null)
                reportId = update.Message.ReplyToMessage.MessageId;
            else if (args.Length == 2)
            {
                if (string.IsNullOrEmpty(args[1])) return;
                if (!int.TryParse(args[1], out reportId))
                {
                    Bot.Send(Methods.GetLocaleString(lang, "incorrectArgument"), chatId);
                    return;
                }
            }
            else
            {
                Bot.Send(Methods.GetLocaleString(lang, "solvedNoReply"), chatId);
                return;
            }
            switch (Solve(chatId, reportId, update.Message.From, update.Message.Chat.Title, lang))
            {
                case SolveOutcome.NotFound:
                    Bot.SendReply(Methods.GetLocaleString(lang, "reportNotFound"), update.Message);
                    break;
                case SolveOutcome.Solved:
                    Bot.Send(Methods.GetLocaleString(lang, "markSolved"), chatId);
                    Service.LogCommand(update, update.Message.Text);
                    break;
                case SolveOutcome.AlreadySolved:
                    Bot.Send(AlreadySolved(chatId, reportId, lang), chatId);
                    break;
            }
        }

        internal enum SolveOutcome { NotFound, Solved, AlreadySolved }

        /// <summary>Marks the report made by message <paramref name="reportId"/> solved, and says so on every admin's copy.</summary>
        internal static SolveOutcome Solve(long chatId, int reportId, User by, string title, XDocument lang)
        {
            var hash = $"flagged:{chatId}:{reportId}";
            var stored = Redis.db.HashGetAsync(hash, "Solved").Result;
            if (!stored.HasValue) return SolveOutcome.NotFound;
            if (stored.TryParse(out int solved) && solved != 0) return SolveOutcome.AlreadySolved;

            var solvedBy = by.Username != null ? $"{by.FirstName} (@{by.Username})" : by.FirstName;
            var solvedAt = Clock.UtcNow.ToString("hh:mm:ss dd-MM-yyyy");
            Redis.db.HashSetAsync(hash, "SolvedAt", solvedAt);
            Redis.db.HashSetAsync(hash, "solvedBy", solvedBy);
            Redis.db.HashSetAsync(hash, "solvedById", by.Id);
            Redis.db.HashSetAsync(hash, "Solved", 1);
            ReportHistory.Solved(chatId, reportId, by);
            if (!ReportStatus.Solved(chatId, reportId, by, solvedAt)) EditOldCopies(chatId, reportId, by, solvedAt, title, lang);
            return SolveOutcome.Solved;
        }

        internal static string AlreadySolved(long chatId, int reportId, XDocument lang)
        {
            var hash = $"flagged:{chatId}:{reportId}";
            return Methods.GetLocaleString(lang, "alreadySolved", Redis.db.HashGetAsync(hash, "SolvedAt").Result,
                ShownSolvedBy(hash, Redis.db.HashGetAsync(hash, "solvedBy").Result));
        }

        // A report ReportStatus does not follow: older than it keeps them, or from before it (2026-12-31).
        private static void EditOldCopies(long chatId, int reportId, User by, string solvedAt, string title, XDocument lang)
        {
            var hash = $"flagged:{chatId}:{reportId}";
            if (!Redis.db.HashGetAsync(hash, "#Admin").Result.TryParse(out int count)) return;
            var text = $"{Methods.GetLocaleString(lang, "solvedBy", $"{ShownWho(by)} {Ids.Mark(by.Id)}", solvedAt, title ?? "")}\n" +
                       Methods.GetLocaleString(lang, "reportID", reportId);
            var link = Methods.GetChatMessageLink(chatId, reportId.ToString());
            if (!string.IsNullOrEmpty(link)) text += $"\n<a href=\"{link}\">View Report</a>";
            Bot.Dispatch(async () =>
            {
                for (var i = 0; i < count; i++)
                {
                    try
                    {
                        var json = (await Redis.db.HashGetAsync(hash, $"messageObject{i}")).ToString();
                        if (string.IsNullOrEmpty(json)) continue;
                        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
                        var copy = (AdminNotification)new DataContractJsonSerializer(typeof(AdminNotification)).ReadObject(stream);
                        await ReportStatus.SlotAsync();
                        await Detection.DetectionReports.PacedAsync(() => Bot.Api.EditMessageText(copy.adminChatId, copy.adminMsgId, text,
                            Telegram.Bot.Types.Enums.ParseMode.Html));
                    }
                    catch (Exception e)
                    {
                        ErrorReporter.Report(e, $"Marking report {reportId} in {chatId} solved for admin {i}");
                    }
                }
            }, "SolvedOldCopies");
        }

        [Command(Trigger = "reporton", InGroupOnly = true, GroupAdminOnly = true, RequiresReply = true)]
        public static void ReportOn(Update update, string[] args)
        {
            var lang = Methods.GetGroupLanguage(update.Message, true).Doc;
            var userId = Methods.GetUserId(update, args);
            Roles.Set(update.Message.Chat.Id, Data.RoleList.ReportBlocked, userId, false, update.Message.From.Id);
             Bot.SendReply(Methods.GetLocaleString(lang, "userUnblocked"), update);
            Service.LogCommand(update, update.Message.Text);
        }
        [Command(Trigger = "reportoff", InGroupOnly = true, GroupAdminOnly = true, RequiresReply = true)]
        public static void ReportOff(Update update, string[] args)
        {
            var lang = Methods.GetGroupLanguage(update.Message,true).Doc;
            var userId = Methods.GetUserId(update, args);
            Roles.Set(update.Message.Chat.Id, Data.RoleList.ReportBlocked, userId, true, update.Message.From.Id);
             Bot.SendReply(Methods.GetLocaleString(lang, "userBlocked"), update);
            Service.LogCommand(update, update.Message.Text);
        }

        /// <summary>"Name (@username)" with the name a mention, unescaped (a language argument). Never store it.</summary>
        internal static string ShownWho(User user) =>
            Ids.Mention(user.Id, user.FirstName) + (user.Username != null ? $" (@{user.Username})" : "");

        // A stored "solved by" as shown: a mention when its id was stored with it (since 2026-11-04).
        internal static string ShownSolvedBy(string hash, RedisValue solvedBy)
        {
            var id = Redis.db.HashGetAsync(hash, "solvedById").Result;
            return id.TryParse(out long userId) ? Ids.Mention(userId, solvedBy) : solvedBy.ToString();
        }

        private static void SendToAdmins(List<ChatMember> mods, long chatId, int msgId, string reporter, bool isReply, string chatTitle, Message updateMessage, int repId, string username, XDocument groupLang)
        {
            // reporter is stored plain with the report; the admins see them as a mention.
            var shownReporter = ShownWho(updateMessage.From);
            var sendMessageIds = new List<int>();
            var modsSentTo = new List<long>();
            var count = 0;
            var groupLink = GroupConfigs.For(chatId).Text(ContentKind.Link);
            // Before the first copy goes out: an admin may act on it while the others still get theirs.
            var tracked = ReportStatus.Open(updateMessage);
            foreach (var user in mods)
            {
                if (user != null)
                {
                    // Telegram forbids bots messaging other bots, so a bot promoted to admin
                    // can never receive a report - forwarding to it always throws "Forbidden".
                    if (user.User.IsBot)
                    {
                        continue;
                    }
                    var language = Methods.GetGroupLanguage(user.User);
                    var lang = language.Doc;
                    var mod = user.User.Id;
                    if (Roles.Contains(chatId, Data.RoleList.AdminReportsOff, mod))
                    {
                        continue;
                    }
                    try
                    {
                        // Scoped per-admin: falling back to repId on a failed forward must not
                        // leak into the next admin's attempt, or every admin after the first
                        // failure gets the wrong message id forwarded to them.
                        var currentMsgId = msgId;
                        var replyFailure = false;
                        try
                        {
                            var resulted = Bot.Api.ForwardMessage(mod, chatId, currentMsgId).Result;
                        }
                        catch (Exception e)
                        {
                            currentMsgId = repId;
                            replyFailure = true;
                            // Handled by the fallback below. 403: the admin has not started the
                            // bot or blocked it; 400: the message cannot be forwarded (protected
                            // content, deleted). Anything else is unexpected.
                            var api = Bot.AsApiError(e);
                            if (api?.ErrorCode != 403 && api?.ErrorCode != 400)
                                ErrorReporter.Report(e, $"Forwarding report {repId} in {chatId} to admin {mod}");
                        }
                        if (replyFailure && updateMessage.ReplyToMessage != null)
                        {
                            // Can't forward (deleted, protected content, etc.) - the Update
                            // payload already has the flagged message's content in hand, so
                            // send that as text instead of leaving the admin with no context.
                            var originalContent = !string.IsNullOrEmpty(updateMessage.ReplyToMessage.Text)
                                ? updateMessage.ReplyToMessage.Text
                                : updateMessage.ReplyToMessage.Caption;
                            if (!string.IsNullOrEmpty(originalContent))
                            {
                                Bot.Send($"Could not forward the original message, here is the text:\n{originalContent.FormatHTML()}", mod);
                            }
                        }
                        var actionable = updateMessage.ReplyToMessage != null && !replyFailure;
                        // Capped, so the status above it still fits in one message.
                        var reported = updateMessage.Text is { Length: > MaxReportText } longText ? longText[..MaxReportText] + "…" : updateMessage.Text;
                        // On a failed forward, still show the reporter's own text.
                        var reportText = actionable || replyFailure && !string.IsNullOrEmpty(reported)
                            ? Methods.GetLocaleString(lang, "reportAdminReply", shownReporter, chatTitle, repId, reported)
                            : Methods.GetLocaleString(lang, "reportAdmin", shownReporter, chatTitle, repId);
                        var (shownText, markup, copy) = ReportStatus.Compose(tracked, language, reportText,
                            ReportMenu(lang, updateMessage, repId, currentMsgId, actionable, username, groupLink));
                        var result = Bot.Send(shownText, mod, markup);
                        if (result != null) ReportStatus.Sent(tracked, copy, result);
                        if (result != null)
                        {
                            var nme = $"flagged:{chatId}:{repId}";
                            var noti = new AdminNotification();
                            noti.hash = nme;
                            noti.chatId = chatId;
                            noti.chatMsgId = currentMsgId;
                            noti.reportId = repId;
                            noti.adminChatId = result.Chat.Id;
                            noti.adminMsgId = result.MessageId;
                            MemoryStream stream1 = new MemoryStream();
                            DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(AdminNotification));
                            ser.WriteObject(stream1, noti);
                            byte[] json = stream1.ToArray();
                            var text = Encoding.UTF8.GetString(json, 0, json.Length);
                            Redis.db.HashSetAsync(nme, $"messageObject{count}", text);
                            count++;
                        }
                    }
                    catch (Exception e)
                    {
                        ErrorReporter.Report(e, $"Sending report {repId} in {chatId} to admin {mod}");
                    }
                }
                
            }
            var hash = $"flagged:{chatId}:{repId}";
            var time = System.DateTime.UtcNow.ToString("hh:mm:ss dd-MM-yyyy");
            var alreadyReported = Redis.db.HashGetAsync(hash, "Solved");
            var ids = sendMessageIds.ToArray();
            var chats = modsSentTo.ToArray();
            for (int i = 0; i < modsSentTo.Count; i++)
            {
                 Redis.db.HashSetAsync(hash, $"Message{i}", ids[i]);
                 Redis.db.HashSetAsync(hash, $"adminID{i}", chats[i]);
            }
            if (alreadyReported.Result.IsNullOrEmpty)
            {
                ReportHistory.Reported(updateMessage);
                Redis.db.HashSetAsync(hash, "Solved", 0);
                Redis.db.HashSetAsync(hash, "Created", time);
                Redis.db.HashSetAsync(hash, "#Admin", count);
                Redis.db.HashSetAsync(hash, "Reporter", reporter);
                Redis.db.HashSetAsync(hash, "repID", repId);
            }
            if (count > 0)
            {
                ReportStatus.Confirmed(tracked, Bot.SendReply(Methods.GetLocaleString(groupLang, "reported", repId), chatId, repId));
            }
        }

        private const int MaxReportText = 3000;

        // The buttons under a report; actionable: about a message the admin was shown.
        private static InlineKeyboardMarkup ReportMenu(XDocument lang, Message report, int repId, int messageId, bool actionable,
            string username, string groupLink)
        {
            var chatId = report.Chat.Id;
            var menu = new Menu(2);
            var memberId = report.ReplyToMessage?.From?.Id;
            if (actionable)
            {
                menu.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "ban"), $"banflag:{chatId}:{memberId}:{repId}") { Style = ButtonStyles.Removes });
                menu.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "kick"), $"kickflag:{chatId}:{memberId}:{repId}"));
                menu.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "Warn"), $"warnflag:{chatId}:{memberId}:{repId}"));
            }
            menu.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "markSolved"), $"solveflag:{chatId}:{repId}") { Style = ButtonStyles.Positive });
            if (!string.IsNullOrEmpty(username))
                menu.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "goToMessage"))
                    { Url = Methods.GetChatMessageLink(chatId, repId.ToString(), username: username) });
            if (actionable)
                menu.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "delete"), $"delflag:{chatId}:{messageId}:{repId}:{memberId}"));
            if (string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(groupLink) && !groupLink.ToLower().Equals("no"))
                menu.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "goToChat"))
                    { Url = Methods.GetChatMessageLink(chatId, repId.ToString(), chatLink: groupLink) });
            return Key.CreateMarkupFromMenu(menu);
        }

        private static List<ChatMember> GetModId(long id)
        {
            var res = AdminDirectory.Get(id) ?? Bot.Api.GetChatAdministrators(id).Result;
            return res.ToList();
        }
    }

    public static partial class CallBacks
    {
        [Callback(Trigger = "banflag", GroupAdminOnly = true)]
        public static void BanFlag(CallbackQuery call, string[] args)
        {
            var grouplang = Methods.GetGroupLanguage(call.Message,true).Doc;
            var userLang = Methods.GetGroupLanguage(call.Message, false).Doc;
            var chatId = long.Parse(args[1]);
            var userId = long.Parse(args[2]);
            var report = FindReport(chatId, args, userId, null);
            // The ban also ends any tempban they had (ActionEffects): this button used to leave it, so they
            // were unbanned when it ran out (issue #24).
            var res = Methods.BanUser(chatId, userId, grouplang, "Reported", call.From.Id, report: report, stat: "ban",
                banListReason: Methods.GetLocaleString(grouplang, "inlineBan"), banListName: userId.ToString());
            if (res) ReportHistory.Acted(report, ReportAction.Banned, call.From.Id);
            if (res)
            {
                var nick = Ids.Named(userId, Redis.db.HashGetAsync($"user:{userId}", "name").Result);
                var admin = Ids.Named(call.From.Id, call.From.FirstName);
                Bot.Send(Methods.GetLocaleString(grouplang, "SuccesfulBan", nick, admin), chatId);
                Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(userLang, "userBanned")).Forget();
            }
        }

        [Callback(Trigger = "kickflag", GroupAdminOnly = true)]
        public static void KickFlag(CallbackQuery call, string[] args)
        {
            var lang = Methods.GetGroupLanguage(call.Message,true).Doc;
            var userlang = Methods.GetGroupLanguage(call.Message, false).Doc;
            var chatId = long.Parse(args[1]);
            var userId = long.Parse(args[2]);
            var report = FindReport(chatId, args, userId, null);
            var res = Methods.KickUser(chatId, userId, lang, "Reported", call.From.Id, report: report, stat: "kick");
            if (res) ReportHistory.Acted(report, ReportAction.Kicked, call.From.Id);
            // The group hears it from the kick's own message (KickNotices), edited once they can rejoin.
            if (res) Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(userlang, "userKicked"));
        }

        [Callback(Trigger = "warnflag", GroupAdminOnly = true)]
        public static void WarnFlag(CallbackQuery call, string[] args)
        {
            var chatId = long.Parse(args[1]);
            var userId = long.Parse(args[2]);
            var callId = call.Id;
            var callFromId = call.From.Id;
            var nick = Ids.Named(userId, Redis.db.HashGetAsync($"user:{userId}", "name").Result);
            Commands.Warn(userId, chatId, targetnick: nick, callbackid: callId, callbackfromid: callFromId, actorId: callFromId,
                report: FindReport(chatId, args, userId, null));
        }

        /// <summary>
        /// The report a button belongs to. Buttons carry the report's message id as a fourth part
        /// since the report history began; older ones name the member or message instead.
        /// </summary>
        private static ReportRef FindReport(long chatId, string[] args, long? targetUserId, long? targetMessageId) =>
            ReportHistory.Find(chatId,
                args.Length > 3 && long.TryParse(args[3], out var reportMessageId) ? reportMessageId : null,
                targetUserId, targetMessageId);

        [Callback(Trigger = "solveflag", GroupAdminOnly = true)]
        public static void SolveFlag(CallbackQuery call, string[] args)
        {            
            var chatId = long.Parse(args[1]);
            var reportId = int.Parse(args[2]);
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            switch (Commands.Solve(chatId, reportId, call.From, Service.GetCachedGroupTitle(chatId), lang))
            {
                case Commands.SolveOutcome.NotFound:
                    Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "reportNotFound"), true).Forget();
                    break;
                case Commands.SolveOutcome.Solved:
                    Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "markedAsSolved", call.From.FirstName, reportId)).Forget();
                    Bot.Send(Methods.GetLocaleString(lang, "markedAsSolved", Ids.Mention(call.From.Id, call.From.FirstName), reportId), chatId);
                    break;
                case Commands.SolveOutcome.AlreadySolved:
                    Bot.Api.AnswerCallbackQuery(call.Id, Commands.AlreadySolved(chatId, reportId, lang), true).Forget();
                    break;
            }
        }

        /// <summary>I'm on it: the other admins see who deals with the report (<see cref="ReportStatus"/>).</summary>
        [Callback(Trigger = ReportStatus.TakeTrigger, GroupAdminOnly = true)]
        public static void TakeFlag(CallbackQuery call, string[] args)
        {
            var chatId = long.Parse(args[1]);
            var taken = args.Length > 2 && int.TryParse(args[2], out var reportId) && ReportStatus.Take(chatId, reportId, call.From);
            var lang = Methods.GetGroupLanguage(call.From).Doc;
            Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, taken ? "reportDone" : "reportGone"), !taken).Forget();
        }

        [Callback(Trigger = "delflag", GroupAdminOnly = true)]
        public static void DeleteFlag(CallbackQuery call, string[] args)
        {
            var chatid = long.Parse(args[1]);
            var msgid = int.Parse(args[2]);
            var report = FindReport(chatid, args, null, msgid);
            // Buttons from before the member's id was added to them say nothing about whom: no decision then.
            var memberId = args.Length > 4 && long.TryParse(args[4], out var member) ? member : 0;
            var result = ActionSeam.Run(new ActionRequest
            {
                Kind = ActionKind.Delete, ChatId = chatid, MessageId = msgid, TargetId = memberId,
                ActorId = call.From.Id, Source = ActionSource.Report
            });
            if (!result.Succeeded)
            {
                // Said in the popup; it used to escape as an exception, leaving the button spinning. The queue
                // reports to the error chat whatever it did not expect.
                Bot.Api.AnswerCallbackQuery(call.Id, result.Outcome == ActionOutcome.Blocked && !string.IsNullOrEmpty(result.BlockMessage)
                    ? result.BlockMessage
                    : Methods.GetLocaleString(Methods.GetGroupLanguage(chatid).Doc,
                        result.Refusal == Enforcement.Refusal.BotNotAdmin ? "botNotAdmin" : "Error", result.Refusal.ToString()), true).Forget();
                return;
            }
            ReportHistory.Acted(report, ReportAction.Deleted, call.From.Id);
            var lang = Methods.GetGroupLanguage(chatid).Doc;
            Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "messageDeleted")).Forget();
        }
    }
}
