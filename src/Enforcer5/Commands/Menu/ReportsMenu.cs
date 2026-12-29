using System;
using System.Linq;
using System.Security.Cryptography;
using System.Xml.Linq;
using Enforcer5.Attributes;
using Enforcer5.Detection;
using Enforcer5.Helpers;
using Enforcer5.Models;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5
{
    public static partial class Commands
    {
        /// <summary>How long a "link admin chat" button works (design section 6).</summary>
        internal static readonly TimeSpan AdminChatLinkFor = TimeSpan.FromMinutes(10);

        internal const string AdminChatStart = "adminchat_";

        internal static string AdminChatTokenKey(string token) => $"detect:adminchat:{token}";

        /// <summary>
        /// The Reports screen (design section 6, build step 7): where the group's Detection reports go, its
        /// admin chat, and whether the admin looking gets them in private.
        /// </summary>
        internal static string ReportsMenuText(long chatId, long adminId, XDocument lang)
        {
            var engine = DetectionSettings.For(chatId).Engine;
            var adminChat = engine.AdminChatId is { } linked
                ? ChatDetails.GetAsync(linked).GetAwaiter().GetResult()?.Title ?? linked.ToString()
                : Methods.GetLocaleString(lang, "reportsNoAdminChat");
            var optedOut = DetectionReports.OptedOutAsync(chatId).GetAwaiter().GetResult().Contains(adminId);
            return Methods.GetLocaleString(lang, "reportsMenu", Methods.GetLocaleString(lang, $"reportsTo_{engine.ReportTo}"), adminChat,
                Methods.GetLocaleString(lang, optedOut ? "reportsYouOff" : "reportsYouOn"));
        }

        internal static InlineKeyboardMarkup GenReportsMenu(long chatId, long adminId, XDocument lang)
        {
            var engine = DetectionSettings.For(chatId).Engine;
            var optedOut = DetectionReports.OptedOutAsync(chatId).GetAwaiter().GetResult().Contains(adminId);
            var menu = new Menu(1);
            menu.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "reportsToButton",
                Methods.GetLocaleString(lang, $"reportsTo_{engine.ReportTo}")), $"reportsto:{chatId}"));
            menu.Buttons.Add(engine.AdminChatId == null
                ? new InlineButton(Methods.GetLocaleString(lang, "reportsLinkButton"), $"reportslink:{chatId}") { Style = KeyboardButtonStyle.Primary }
                : new InlineButton(Methods.GetLocaleString(lang, "reportsUnlinkButton"), $"reportsunlink:{chatId}") { Style = KeyboardButtonStyle.Danger });
            menu.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "reportsMeButton",
                    Methods.GetLocaleString(lang, optedOut ? "off" : "on")), $"reportsme:{chatId}"));
            menu.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "backButton"), $"detectionmenu:{chatId}"));
            return Key.CreateMarkupFromMenu(menu);
        }

        /// <summary>
        /// A chat stopped being a group's admin chat. The premium edition is only there for the link, so it leaves,
        /// quietly, unless the chat is a premium group itself or still another premium group's admin chat. The normal
        /// edition stays and treats it as a group again.
        /// </summary>
        internal static void LeaveUnlinkedAdminChat(long chat)
        {
#if PREMIUM
            try
            {
                if (Roles.Contains(0, Data.RoleList.Premium, chat)) return;
                if (AdminChats.GroupsOf(chat).Any(g => Roles.Contains(0, Data.RoleList.Premium, g))) return;
                Bot.Api.LeaveChat(chat).GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                // Already gone (400/403): nothing to leave.
                if (Bot.AsApiError(e)?.ErrorCode is not (400 or 403))
                    ErrorReporter.Report(e, $"Leaving {chat}, no longer an admin chat");
            }
#endif
        }

        /// <summary>
        /// /start adminchat_{token} in a group: the bot was added to (or picked in) a chat from a group's
        /// "Link admin chat" button. The token works once, for 10 minutes, and whoever sent it must be an
        /// admin of both chats.
        /// </summary>
        internal static void LinkAdminChat(Message message, string token)
        {
            var chat = message.Chat.Id;
            var lang = Methods.GetGroupLanguage(message, true).Doc;
            var key = AdminChatTokenKey(token);
            var stored = Redis.db.StringGetAsync(key).GetAwaiter().GetResult();
            var parts = stored.HasValue ? stored.ToString().Split(':') : Array.Empty<string>();
            if (parts.Length != 2 || !long.TryParse(parts[0], out var group))
            {
                Bot.SendReply(Methods.GetLocaleString(lang, "adminChatLinkExpired"), message);
                return;
            }
            var from = message.From?.Id ?? 0;
            if (group == chat)
            {
                Bot.SendReply(Methods.GetLocaleString(lang, "adminChatSame"), message);
                return;
            }
            if (!Methods.MayManage(from, group) || !Methods.MayManage(from, chat))
            {
                // The link stays usable: whoever tried may just have been someone else in the chat.
                Bot.SendReply(Methods.GetLocaleString(lang, "adminChatNotAdmin"), message);
                return;
            }
            // Once only: of two uses at the same moment, one deletes it.
            if (!Redis.db.KeyDeleteAsync(key).GetAwaiter().GetResult())
            {
                Bot.SendReply(Methods.GetLocaleString(lang, "adminChatLinkExpired"), message);
                return;
            }
            var previous = DetectionSettings.For(group).Engine.AdminChatId;
            var saved = DetectionSettings.TryUpdate(group, p => p with
            {
                Engine = p.Engine with
                {
                    AdminChatId = chat,
                    // Linking a chat is asking for the reports there.
                    ReportTo = p.Engine.ReportTo == EngineSettings.ToAdmins ? EngineSettings.ToAdminChat : p.Engine.ReportTo
                }
            });
            if (saved == null)
            {
                Bot.SendReply(Methods.GetLocaleString(lang, "failed"), message);
                return;
            }
            AdminChats.Linked(group, chat);
            if (previous is { } old && old != chat) LeaveUnlinkedAdminChat(old);
            var title = ChatDetails.GetAsync(group).GetAwaiter().GetResult()?.Title ?? group.ToString();
            Bot.SendReply(Methods.GetLocaleString(lang, "adminChatLinked", title), message);
            Service.LogCommand(group, from, message.From?.FirstName, title, $"/start {AdminChatStart}", chat.ToString());
        }
    }

    public static partial class CallBacks
    {
        private static void ShowReportsMenu(CallbackQuery call, long chatId, XDocument lang) =>
            Bot.Api.EditMessageText(call.From.Id, call.Message.MessageId, Commands.ReportsMenuText(chatId, call.From.Id, lang),
                ParseMode.Html, replyMarkup: Commands.GenReportsMenu(chatId, call.From.Id, lang)).GetAwaiter().GetResult();

        [Callback(Trigger = "reportsmenu", GroupAdminOnly = true)]
        public static void ReportsMenu(CallbackQuery call, string[] args)
        {
            var chatId = long.Parse(args[1]);
            ShowReportsMenu(call, chatId, Methods.GetGroupLanguage(chatId).Doc);
        }

        /// <summary>Admins in private, the admin chat, or both.</summary>
        [Callback(Trigger = "reportsto", GroupAdminOnly = true)]
        public static void ReportsTo(CallbackQuery call, string[] args)
        {
            var chatId = long.Parse(args[1]);
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            if (DetectionSettings.TryUpdate(chatId, p => p with
                {
                    Engine = p.Engine with { ReportTo = Next(p.Engine.ReportTo, EngineSettings.ReportChoices) }
                }) == null)
            {
                Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "failed")).Forget();
                return;
            }
            Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "settingChanged")).Forget();
            ShowReportsMenu(call, chatId, lang);
        }

        /// <summary>The admin pressing it gets the group's reports in private, or not.</summary>
        [Callback(Trigger = "reportsme", GroupAdminOnly = true)]
        public static void ReportsMe(CallbackQuery call, string[] args)
        {
            var chatId = long.Parse(args[1]);
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            var optedOut = DetectionReports.OptedOutAsync(chatId).GetAwaiter().GetResult().Contains(call.From.Id);
            if (!DetectionReports.SetOptedOut(chatId, call.From.Id, !optedOut))
            {
                Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "failed")).Forget();
                return;
            }
            Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "settingChanged")).Forget();
            ShowReportsMenu(call, chatId, lang);
        }

        /// <summary>A one-time link that adds the bot to the admin chat, or picks it if the bot is there.</summary>
        [Callback(Trigger = "reportslink", GroupAdminOnly = true)]
        public static void ReportsLink(CallbackQuery call, string[] args)
        {
            var chatId = long.Parse(args[1]);
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
            Redis.db.StringSetAsync(Commands.AdminChatTokenKey(token), $"{chatId}:{call.From.Id}", Commands.AdminChatLinkFor)
                .GetAwaiter().GetResult();
            var menu = new Menu(1);
            menu.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "reportsPickChatButton"))
            {
                Url = $"https://t.me/{Bot.Me.Username}?startgroup={Commands.AdminChatStart}{token}",
                Style = KeyboardButtonStyle.Primary
            });
            menu.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "backButton"), $"reportsmenu:{chatId}"));
            Bot.Api.EditMessageText(call.From.Id, call.Message.MessageId,
                Methods.GetLocaleString(lang, "reportsLinkText", (int)Commands.AdminChatLinkFor.TotalMinutes),
                replyMarkup: Key.CreateMarkupFromMenu(menu)).GetAwaiter().GetResult();
        }

        [Callback(Trigger = "reportsunlink", GroupAdminOnly = true)]
        public static void ReportsUnlink(CallbackQuery call, string[] args)
        {
            var chatId = long.Parse(args[1]);
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            var adminChat = DetectionSettings.For(chatId).Engine.AdminChatId;
            if (DetectionSettings.TryUpdate(chatId, p => p with { Engine = p.Engine with { AdminChatId = null } }) == null)
            {
                Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "failed")).Forget();
                return;
            }
            AdminChats.Unlinked(chatId);
            if (adminChat is { } left) Commands.LeaveUnlinkedAdminChat(left);
            Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "settingChanged")).Forget();
            ShowReportsMenu(call, chatId, lang);
        }

        /// <summary>Ban, Mute, Warn, Prewarn, False report (fine), Handled by bot, Trust @bot, Ignore source, Show deleted post or Show messages under a Detection report: dreport:{chat}:{user}:{opened}:{decision|trustbot|ignore|show|texts}.</summary>
        [Callback(Trigger = DetectionReports.Trigger, GroupAdminOnly = true)]
        public static void DetectionReportButton(CallbackQuery call, string[] args)
        {
            if (args.Length < 5 || !long.TryParse(args[2], out var userId) || !long.TryParse(args[3], out var opened)) return;
            if (args[4] == "show")
                DetectionReports.ShowAsync(call, long.Parse(args[1]), userId, opened).GetAwaiter().GetResult();
            else if (args[4] == "texts")
                DetectionReports.ShowMessagesAsync(call, long.Parse(args[1]), userId, opened).GetAwaiter().GetResult();
            else if (args[4] == "ignore")
                DetectionReports.IgnoreSourceAsync(call, long.Parse(args[1]), userId, opened).GetAwaiter().GetResult();
            else if (args[4] is "ban" or "mute" or "warn" or "prewarn" or "fine" or "handled" or "trustbot")
                DetectionReports.PressAsync(call, long.Parse(args[1]), userId, opened, args[4]).GetAwaiter().GetResult();
        }

        /// <summary>Trust or Not now under the question asked after an admin used a bot: btrust:{chat}:{bot}:{yes|no}.</summary>
        [Callback(Trigger = BotTrustPrompt.Trigger, GroupAdminOnly = true)]
        public static void BotTrustPromptButton(CallbackQuery call, string[] args)
        {
            if (args.Length < 4 || !long.TryParse(args[1], out var chatId) || !long.TryParse(args[2], out var botId) ||
                args[3] is not ("yes" or "no")) return;
            BotTrustPrompt.PressAsync(call, chatId, botId, args[3] == "yes").GetAwaiter().GetResult();
        }

        /// <summary>Make live, 7 more days or Delete under a filter's end-of-trial notice: ftrial:{chat}:{filter}:{sent}:{decision}.</summary>
        [Callback(Trigger = FilterTrials.Trigger, GroupAdminOnly = true)]
        public static void FilterTrialButton(CallbackQuery call, string[] args)
        {
            if (args.Length < 5 || !long.TryParse(args[2], out var filterId) || !long.TryParse(args[3], out var sent) ||
                args[4] is not ("live" or "extend" or "delete")) return;
            FilterTrials.PressAsync(call, long.Parse(args[1]), filterId, sent, args[4]).GetAwaiter().GetResult();
        }
    }
}
