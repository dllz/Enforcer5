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
            if (update.Message.ReplyToMessage != null)
            {
                var msgid = update.Message.ReplyToMessage.MessageId;
                var chatid = update.Message.Chat.Id;
                var hash = $"flagged:{chatid}:{msgid}";
                var isReported = Redis.db.HashGetAsync(hash, "Solved").Result;
                if (!isReported.HasValue)
                {
                     Bot.SendReply(Methods.GetLocaleString(lang, "reportNotFound"), update.Message);
                    return;
                }
                int isReport;
                if (isReported.TryParse(out isReport) && isReport == 0)
                {
                    var solvedBy = update.Message.From.FirstName;
                    if (update.Message.From.Username != null)
                        solvedBy = $"{solvedBy} (@{update.Message.From.Username})";
                    var solvedAt = System.DateTime.UtcNow.ToString("hh:mm:ss dd-MM-yyyy");
                     Redis.db.HashSetAsync(hash, "SolvedAt", solvedAt);
                     Redis.db.HashSetAsync(hash, "solvedBy", solvedBy);
                     Redis.db.HashSetAsync(hash, "solvedById", update.Message.From.Id);
                     Redis.db.HashSetAsync(hash, "Solved", 1);
                    ReportHistory.Solved(chatid, msgid, update.Message.From);
                    var counter = int.Parse(Redis.db.HashGetAsync(hash, "#Admin").Result);
                    var reporter = Redis.db.HashGetAsync(hash, "Reporter").Result;
                    string text;
                    if (!reporter.HasValue)
                    {
                        text = Methods.GetLocaleString(lang, "solvedByReporter", $"{ShownWho(update.Message.From)} {Ids.Mark(update.Message.From.Id)}", solvedAt,
                            update.Message.Chat.Title, reporter);
                    }
                    else
                    {
                        text = Methods.GetLocaleString(lang, "solvedBy", $"{ShownWho(update.Message.From)} {Ids.Mark(update.Message.From.Id)}", solvedAt,
                            update.Message.Chat.Title);
                    }
                    for (int i = 0; i < counter; i++)
                    {
                        var json = Redis.db.HashGetAsync(hash, $"messageObject{i}").Result;
                        AdminNotification noti = new AdminNotification();
                        MemoryStream stream1 = new MemoryStream(Encoding.UTF8.GetBytes(json));
                        DataContractJsonSerializer ser = new DataContractJsonSerializer(noti.GetType());
                        noti = ser.ReadObject(stream1) as AdminNotification;
                        var link = Methods.GetChatMessageLink(chatid, noti.reportId.ToString());
                        if (!string.IsNullOrEmpty(link))
                        {
                            Bot.Api.EditMessageText(noti.adminChatId, noti.adminMsgId,
                            $"{text}\n{Methods.GetLocaleString(lang, "reportID", noti.reportId)}\n<a href=\"{link}\">View Report</a>", Telegram.Bot.Types.Enums.ParseMode.Html).Forget();
                        }
                        else
                        {
                            Bot.Api.EditMessageText(noti.adminChatId, noti.adminMsgId,
                             $"{text}\n{Methods.GetLocaleString(lang, "reportID", noti.reportId)}", Telegram.Bot.Types.Enums.ParseMode.Html).Forget();
                        }
                       
                    }
                     Bot.Send(Methods.GetLocaleString(lang, "markSolved"), chatid);
                    Service.LogCommand(update, update.Message.Text);
                }
                else if (isReported.TryParse(out isReport) && isReport == 1)
                {
                    var solvedTime = Redis.db.HashGetAsync(hash, "SolvedAt").Result;
                    var solvedBy = Redis.db.HashGetAsync(hash, "solvedBy").Result;
                     Bot.Send(Methods.GetLocaleString(lang, "alreadySolved", solvedTime, ShownSolvedBy(hash, solvedBy)), chatid);
                }
            }
            else if (args.Length == 2)
            {
                if (!string.IsNullOrEmpty(args[1]))
                {
                    int msgid;
                    if (int.TryParse(args[1], out msgid))
                    {
                        var chatid = update.Message.Chat.Id;
                        var hash = $"flagged:{chatid}:{msgid}";
                        var isReported = Redis.db.HashGetAsync(hash, "Solved").Result;
                        if (!isReported.HasValue)
                        {
                             Bot.SendReply(Methods.GetLocaleString(lang, "reportNotFound"), update.Message);
                            return;
                        }
                        int isReport;
                        if (isReported.TryParse(out isReport) && isReport == 0)
                        {
                            var solvedBy = update.Message.From.FirstName;
                            if (update.Message.From.Username != null)
                                solvedBy = $"{solvedBy} (@{update.Message.From.Username})";
                            var solvedAt = System.DateTime.UtcNow.ToString("hh:mm:ss dd-MM-yyyy");
                             Redis.db.HashSetAsync(hash, "SolvedAt", solvedAt);
                             Redis.db.HashSetAsync(hash, "solvedBy", solvedBy);
                             Redis.db.HashSetAsync(hash, "solvedById", update.Message.From.Id);
                             Redis.db.HashSetAsync(hash, "Solved", 1);
                            ReportHistory.Solved(chatid, msgid, update.Message.From);
                            var counter = int.Parse(Redis.db.HashGetAsync(hash, "#Admin").Result);
                            var reporter = Redis.db.HashGetAsync(hash, "Reporter").Result;
                            string text;
                            if (!reporter.HasValue)
                            {
                                text = Methods.GetLocaleString(lang, "solvedByReporter", $"{ShownWho(update.Message.From)} {Ids.Mark(update.Message.From.Id)}", solvedAt,
                                    update.Message.Chat.Title, reporter);
                            }
                            else
                            {
                                text = Methods.GetLocaleString(lang, "solvedBy", $"{ShownWho(update.Message.From)} {Ids.Mark(update.Message.From.Id)}", solvedAt,
                                    update.Message.Chat.Title);
                            }
                            for (int i = 0; i < counter; i++)
                            {
                                try
                                {
                                    var json = Redis.db.HashGetAsync(hash, $"messageObject{i}").Result;
                                    AdminNotification noti = new AdminNotification();
                                    MemoryStream stream1 = new MemoryStream(Encoding.UTF8.GetBytes(json));
                                    DataContractJsonSerializer ser = new DataContractJsonSerializer(noti.GetType());
                                    noti = ser.ReadObject(stream1) as AdminNotification;
                                    var link = Methods.GetChatMessageLink(chatid, noti.reportId.ToString());
                                    if (!string.IsNullOrEmpty(link))
                                    {
                                        Bot.Api.EditMessageText(noti.adminChatId, noti.adminMsgId,
                                        $"{text}\n{Methods.GetLocaleString(lang, "reportID", noti.reportId)}\n<a href=\"{link}\">View Report</a>", Telegram.Bot.Types.Enums.ParseMode.Html).Forget();
                                    }
                                    else
                                    {
                                        Bot.Api.EditMessageText(noti.adminChatId, noti.adminMsgId,
                                         $"{text}\n{Methods.GetLocaleString(lang, "reportID", noti.reportId)}", Telegram.Bot.Types.Enums.ParseMode.Html).Forget();
                                    }                                    
                                }
                                catch (Exception e)
                                {
                                    ErrorReporter.Report(e, $"Marking report {msgid} in {chatid} solved for admin {i}");
                                }
                            }                                                       
                             Bot.Send(Methods.GetLocaleString(lang, "markSolved"), chatid);
                            Service.LogCommand(update, update.Message.Text);
                        }
                        else if (isReported.TryParse(out isReport) && isReport == 1)
                        {
                            var solvedTime = Redis.db.HashGetAsync(hash, "SolvedAt").Result;
                            var solvedBy = Redis.db.HashGetAsync(hash, "solvedBy").Result;
                             Bot.Send(Methods.GetLocaleString(lang, "alreadySolved", solvedTime, ShownSolvedBy(hash, solvedBy)), chatid);
                        }
                    }
                    else
                    {
                         Bot.Send(Methods.GetLocaleString(lang, "incorrectArgument"), update.Message.Chat.Id);
                    }
                }
            }
            else
                 Bot.Send(Methods.GetLocaleString(lang, "solvedNoReply"), update.Message.Chat.Id);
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
                    var lang = Methods.GetGroupLanguage(user.User).Doc;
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
                        Message result;
                        if (!string.IsNullOrEmpty(username))
                        {
                            if (updateMessage.ReplyToMessage != null && replyFailure == false)
                            {
                                var solvedMenu = new Menu(2)
                                {
                                    Buttons = new List<InlineButton>
                                    {
                                        new InlineButton(Methods.GetLocaleString(lang, "ban"),
                                            $"banflag:{updateMessage.Chat.Id}:{updateMessage.ReplyToMessage.From.Id}:{repId}") { Style = ButtonStyles.Removes },
                                        new InlineButton(Methods.GetLocaleString(lang, "kick"),
                                            $"kickflag:{updateMessage.Chat.Id}:{updateMessage.ReplyToMessage.From.Id}:{repId}") { Style = ButtonStyles.Removes },
                                        new InlineButton(Methods.GetLocaleString(lang, "Warn"),
                                            $"warnflag:{updateMessage.Chat.Id}:{updateMessage.ReplyToMessage.From.Id}:{repId}"),
                                        new InlineButton(Methods.GetLocaleString(lang, "markSolved"),
                                            $"solveflag:{updateMessage.Chat.Id}:{repId}") { Style = ButtonStyles.Positive },
                                        new InlineButton(Methods.GetLocaleString(lang, "goToMessage"))
                                        {
                                            Url = Methods.GetChatMessageLink(updateMessage.Chat.Id, repId.ToString(), username: username)
                                        },
                                        new InlineButton(Methods.GetLocaleString(lang, "delete"),
                                            $"delflag:{updateMessage.Chat.Id}:{currentMsgId}:{repId}:{updateMessage.ReplyToMessage.From.Id}") { Style = ButtonStyles.Removes }
                                    }
                                };
                                result = Bot.Send(Methods.GetLocaleString(lang, "reportAdminReply", shownReporter, chatTitle, repId, updateMessage.Text),
                                    mod,
                                    Key.CreateMarkupFromMenu(solvedMenu));
                            }
                            else
                            {
                                var solvedMenu = new Menu(2)
                                {
                                    Buttons = new List<InlineButton>
                                    {
                                        new InlineButton(Methods.GetLocaleString(lang, "markSolved"),
                                            $"solveflag:{updateMessage.Chat.Id}:{repId}") { Style = ButtonStyles.Positive },
                                        new InlineButton(Methods.GetLocaleString(lang, "goToMessage"))
                                        {
                                            Url = Methods.GetChatMessageLink(updateMessage.Chat.Id, repId.ToString(), username: username)
                                        }
                                    }
                                };
                                // On a failed forward, still show the reporter's own text.
                                var reportText = replyFailure && !string.IsNullOrEmpty(updateMessage.Text)
                                    ? Methods.GetLocaleString(lang, "reportAdminReply", shownReporter, chatTitle, repId, updateMessage.Text)
                                    : Methods.GetLocaleString(lang, "reportAdmin", shownReporter, chatTitle, repId);
                                result = Bot.Send(reportText,
                                    mod
                                    , Key.CreateMarkupFromMenu(solvedMenu));
                            }
                        }
                        else
                        {
                            if (updateMessage.ReplyToMessage != null && replyFailure == false)
                            {
                                var solvedMenu = new Menu(2)
                                {
                                    Buttons = new List<InlineButton>
                                    {
                                        new InlineButton(Methods.GetLocaleString(lang, "ban"),
                                            $"banflag:{updateMessage.Chat.Id}:{updateMessage.ReplyToMessage.From.Id}:{repId}") { Style = ButtonStyles.Removes },
                                        new InlineButton(Methods.GetLocaleString(lang, "kick"),
                                            $"kickflag:{updateMessage.Chat.Id}:{updateMessage.ReplyToMessage.From.Id}:{repId}") { Style = ButtonStyles.Removes },
                                        new InlineButton(Methods.GetLocaleString(lang, "Warn"),
                                            $"warnflag:{updateMessage.Chat.Id}:{updateMessage.ReplyToMessage.From.Id}:{repId}"),
                                        new InlineButton(Methods.GetLocaleString(lang, "markSolved"),
                                            $"solveflag:{updateMessage.Chat.Id}:{repId}") { Style = ButtonStyles.Positive },
                                        new InlineButton(Methods.GetLocaleString(lang, "delete"),$"delflag:{updateMessage.Chat.Id}:{currentMsgId}:{repId}:{updateMessage.ReplyToMessage.From.Id}") { Style = ButtonStyles.Removes },
                                        !string.IsNullOrEmpty(groupLink) && !groupLink.ToLower().Equals("no")
                                            ? new InlineButton(Methods.GetLocaleString(lang, "goToChat"))
                                            {
                                                Url = Methods.GetChatMessageLink(updateMessage.Chat.Id, repId.ToString(), chatLink: groupLink)
                                            }
                                            : null
                                    }

                                };
                                result = Bot.Send(Methods.GetLocaleString(lang, "reportAdminReply", shownReporter, chatTitle, repId, updateMessage.Text),
                                    mod,
                                    Key.CreateMarkupFromMenu(solvedMenu));
                            }
                            else
                            {
                                var solvedMenu = new Menu(2)
                                {
                                    Buttons = new List<InlineButton>
                                    {
                                        new InlineButton(Methods.GetLocaleString(lang, "markSolved"),
                                            $"solveflag:{updateMessage.Chat.Id}:{repId}") { Style = ButtonStyles.Positive },
                                        !string.IsNullOrEmpty(groupLink) && !groupLink.ToLower().Equals("no")
                                            ? new InlineButton(Methods.GetLocaleString(lang, "goToChat"))
                                            {
                                                Url = Methods.GetChatMessageLink(updateMessage.Chat.Id, repId.ToString(), chatLink: groupLink)
                                            }
                                            : null
                                    }
                                };
                                // On a failed forward, still show the reporter's own text.
                                var reportText = replyFailure && !string.IsNullOrEmpty(updateMessage.Text)
                                    ? Methods.GetLocaleString(lang, "reportAdminReply", shownReporter, chatTitle, repId, updateMessage.Text)
                                    : Methods.GetLocaleString(lang, "reportAdmin", shownReporter, chatTitle, repId);
                                result = Bot.Send(reportText,
                                    mod,
                                    Key.CreateMarkupFromMenu(solvedMenu));
                            }
                        }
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
                 Bot.SendReply(Methods.GetLocaleString(groupLang, "reported", repId), chatId, repId);
            }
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
            var chatid = long.Parse(args[1]);
            var msgid = long.Parse(args[2]);
            var lang = Methods.GetGroupLanguage(chatid).Doc;
            var hash = $"flagged:{chatid}:{msgid}";
            var isReported = Redis.db.HashGetAsync(hash, "Solved").Result;
            if (!isReported.HasValue)
            {
                 Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "reportNotFound"), true).Forget();
                return;
            }
            int isReport;
            if (isReported.TryParse(out isReport) && isReport == 0)
            {
                var solvedBy = call.From.FirstName;
                if (call.From.Username != null)
                    solvedBy = $"{solvedBy} (@{call.From.Username})";
                var solvedAt = System.DateTime.UtcNow.ToString("hh:mm:ss dd-MM-yyyy");
                 Redis.db.HashSetAsync(hash, "SolvedAt", solvedAt);
                 Redis.db.HashSetAsync(hash, "solvedBy", solvedBy);
                 Redis.db.HashSetAsync(hash, "solvedById", call.From.Id);
                 Redis.db.HashSetAsync(hash, "Solved", 1);
                ReportHistory.Solved(chatid, msgid, call.From);
                var counter = long.Parse(Redis.db.HashGetAsync(hash, "#Admin").Result);
                var reporter = Redis.db.HashGetAsync(hash, "Reporter").Result;
                var repID = Redis.db.HashGetAsync(hash, "repID").Result;
                string text;
                if (!reporter.HasValue)
                {
                    text = Methods.GetLocaleString(lang, "solvedByReporter", $"{Commands.ShownWho(call.From)} {Ids.Mark(call.From.Id)}", solvedAt,
                        Ids.Mark(chatid), reporter);
                }
                else
                {
                    text = Methods.GetLocaleString(lang, "solvedBy", $"{Commands.ShownWho(call.From)} {Ids.Mark(call.From.Id)}", solvedAt,
                        Ids.Mark(chatid));
                }
                for (int i = 0; i < counter; i++)
                {
                    var json = Redis.db.HashGetAsync(hash, $"messageObject{i}").Result;
                    AdminNotification noti = new AdminNotification();
                    MemoryStream stream1 = new MemoryStream(Encoding.UTF8.GetBytes(json));
                    DataContractJsonSerializer ser = new DataContractJsonSerializer(noti.GetType());
                    noti = ser.ReadObject(stream1) as AdminNotification;
                    try
                    {
                        var link = Methods.GetChatMessageLink(chatid, repID);
                        if (!string.IsNullOrEmpty(link))
                        {
                            Bot.Api.EditMessageText(noti.adminChatId, noti.adminMsgId,
                       $"{text}\n{Methods.GetLocaleString(lang, "reportID", noti.reportId)}\n<a href=\"{link}\">View Report</a>", Telegram.Bot.Types.Enums.ParseMode.Html).Forget();
                        }
                        else
                        {
                            Bot.Api.EditMessageText(noti.adminChatId, noti.adminMsgId,
                       $"{text}\n{Methods.GetLocaleString(lang, "reportID", noti.reportId)}", Telegram.Bot.Types.Enums.ParseMode.Html).Forget();
                        }
                    }
                    catch (Exception e)
                    {
                        ErrorReporter.Report(e, $"Marking report {msgid} in {chatid} solved for admin {noti.adminChatId}");
                    }
                }
                 Bot.Api.AnswerCallbackQuery(call.Id,
                    Methods.GetLocaleString(lang, "markedAsSolved", call.From.FirstName, repID)).Forget();
                 Bot.Send(Methods.GetLocaleString(lang, "markedAsSolved", Ids.Mention(call.From.Id, call.From.FirstName), repID), chatid);
            }
            else if (isReported.TryParse(out isReport) && isReport == 1)
            {
                var solvedTime = Redis.db.HashGetAsync(hash, "SolvedAt").Result;
                var solvedBy = Redis.db.HashGetAsync(hash, "solvedBy").Result;
                 Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "alreadySolved", solvedTime, Commands.ShownSolvedBy(hash, solvedBy)), true).Forget();
            }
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
