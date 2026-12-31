using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Enforcer5.Attributes;
using Enforcer5.Helpers;
using Enforcer5.Models;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot;
#pragma warning disable CS4014
namespace Enforcer5
{
    public static partial class Commands
    {
        [Command(Trigger = "ping", Menu = Attributes.CommandMenu.Hidden)]
        public static void Ping(Update update, string[] args)
        {
            var lang = Methods.GetGroupLanguage(update.Message, false);
            try
            {                
                var ts = Clock.UtcNow - update.Message.Date;
                var send = Clock.UtcNow;
                var message = Methods.GetLocaleString(lang.Doc, "PingInfo", $"{ts:mm\\:ss\\.ff}\n{Program.MessagePxPerSecond} MAX IN | {Program.MessageTxPerSecond} MAX OUT");
                var result = Bot.Send(message, update.Message.Chat.Id);
                if (result == null) return; // not sent (muted, rate limited): nothing to edit
                var second  = Clock.UtcNow - send;
                message += "\n" + Methods.GetLocaleString(lang.Doc, "Ping2", $"{second:mm\\:ss\\.ff}");
                 Bot.Api.EditMessageText(update.Message.Chat.Id, result.MessageId, message).Forget();
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Answering ping");
                Methods.SendError($"{e.Message}\n{e.StackTrace}", update.Message, lang.Doc);
            }
        }

        [Command(Trigger = "getCommands", Menu = Attributes.CommandMenu.Hidden)]
        public static void GetCommands(Update update, string[] args)
        {
            var comList = string.Join("\n", Bot.Commands.Select(e => e.Trigger));
             Bot.SendReply(comList, update);
        }

        [Command(Trigger = "start", Menu = Attributes.CommandMenu.Private)]
        public static void BotStarted(Update update, string[] args)
        {
            // From a group's "Link admin chat" button: the bot was added to, or picked in, the admin chat.
            if (update.Message.Chat.Type is ChatType.Group or ChatType.Supergroup && args.Length > 1 &&
                args[1]?.StartsWith(Commands.AdminChatStart, StringComparison.OrdinalIgnoreCase) == true)
            {
                Commands.LinkAdminChat(update.Message, args[1].Substring(Commands.AdminChatStart.Length).Trim());
                return;
            }
            if (update.Message.Chat.Type == ChatType.Private)
            {
                if (!String.IsNullOrEmpty(args[1]))
                {
                    var cmd = args[1].Split('_')[0].ToLower();
                    long longGroup;
                    string group;
                    var lang = Methods.GetGroupLanguage(update.Message, false).Doc;

                    switch (cmd)
                    {
                        case "recovery":
                            // From the note in a group none of whose admins could be sent its data recovery offer.
                            Recovery.RecoveryOffers.StartAsync(update.Message, args[1].Substring(Recovery.RecoveryOffers.StartPrefix.Length))
                                .GetAwaiter().GetResult();
                            break;

                        case "pingme":
                            group = args[1].Split('_')[1];
                            if (long.TryParse(group, out longGroup))
                            {
                                Roles.Set(longGroup, Data.RoleList.PingMe, update.Message.From.Id, true, update.Message.From.Id);
                                Bot.SendReply(Methods.GetLocaleString(lang, "registerfortagall"), update);
                            }
                            else Bot.SendReply("Error: Wrong syntax!", update);
                            break;

                        case "rules":
                            group = args[1].Split('_')[1];
                            if (long.TryParse(group, out longGroup))
                            {
                                var rules = Methods.GetRules(longGroup, lang);
                                Bot.SendReply(rules, update);
                            }
                            else Bot.SendReply("Error: Wrong syntax!", update);
                            break;

                        case "adminlist":
                            group = args[1].Split('_')[1];
                            if (long.TryParse(group, out longGroup))
                            {
                                var admins = Methods.GetAdminList(longGroup, lang);
                                Bot.SendReply(admins, update);
                            }
                            else Bot.SendReply("Error: Wrong syntax!", update);
                            break;

                        case "menu":
                            // From the group's "open the menu" button: menu_{chat}.
                            if (long.TryParse(args[1].Substring(args[1].IndexOf('_') + 1), out longGroup))
                                Commands.MenuFromStart(update.Message, longGroup);
                            break;

                        case "about":
                            group = args[1].Split('_')[1];
                            if (long.TryParse(group, out longGroup))
                            {
                                var about = Methods.GetAbout(longGroup, lang);
                                Bot.SendReply(about, update);
                            }
                            else Bot.SendReply("Error: wrong syntax!", update);
                            break;
                    }   
                }
                else
                {
                    Redis.db.HashIncrementAsync("bot:general", "users");
                    Bot.Send(
                        "Welcome to Enforcer.\nPlease send /getCommands to get a command list.\n/help for more information", update);
                    Redis.db.HashSetAsync("bot:users", update.Message.From.Id, "xx");
                }
            }
        }

        /// <summary>What Enforcer keeps about groups and their members, and for how long (Detection step 6).</summary>
        [Command(Trigger = "privacy")]
        public static void Privacy(Update update, string[] args)
        {
            var lang = Methods.GetGroupLanguage(update.Message, false).Doc;
            Bot.SendReply(Methods.GetLocaleString(lang, "privacyText"), update);
        }

        [Command(Trigger = "helplist")]
        public static void HelpList(Update update, string[] args)
        {
            var lang = Methods.GetGroupLanguage(update.Message, false).Doc;
             Bot.SendReply(Methods.GetLocaleString(lang, "gethelplist", Methods.GetHelpList(Methods.GetGroupLanguage(Bot.ErrorChatId).Doc)), update);
        }

        [Command(Trigger = "help")]
        public static void Help(Update update, string[] args)
        {
            var command = -1;
            var request = "";
            var lang = Methods.GetGroupLanguage(update.Message, false).Doc;
            var sendToPm = Methods.SendInPm(update.Message, "Help");
            if (args.Length > 1)
            {
                if (!string.IsNullOrEmpty(args[1]))
                {
                    command = 0;
                    foreach (var mem in Bot.Commands)
                    {
                        if (args[1].ToLower().Equals(mem.Trigger.ToLower()))
                        {
                            request = mem.Trigger.ToLower();
                            command = 1;
                            string text;
                            try
                            {
                                text = Methods.GetLocaleString(lang, $"hcommand{request}", request);                                
                            }
                            catch (Exception e)
                            {
                                // Not an error yet: fall back to the error chat's language.
                                try
                                {
                                    lang = Methods.GetGroupLanguage(Bot.ErrorChatId).Doc;
                                    text = Methods.GetLocaleString(lang, $"hcommand{request}", request);
                                }
                                catch (Exception ep)
                                {
                                    // Every command should have hcommand help (LanguageFileTests).
                                    ErrorReporter.Report(ep, $"Help text for command {request}");
                                    text = Methods.GetLocaleString(lang, "helpOptionNotImplemented", request);
                                }
                            }
                            if (sendToPm)
                                Bot.SendPrivately(update, lang, text);
                            else
                                Bot.SendReply(text, update);
                            return;
                        }
                    }
                }
            }           
            if (command == -1)
            {
                if (sendToPm)
                {
                    Bot.SendPrivately(update, lang, Methods.GetLocaleString(lang, "helpNoRequest", Constants.announcementGroup),
                        Methods.GetLocaleString(lang, "gethelplist", Methods.GetHelpList(lang)));
                }
                else
                {
                    Bot.SendReply(Methods.GetLocaleString(lang, "helpNoRequest", Constants.announcementGroup), update);
                    Bot.SendReply(Methods.GetLocaleString(lang, "gethelplist", Methods.GetHelpList(lang)), update);
                }
                 
            }
            else if (command == 0)
            {
                request = args[1].ToLower();
                string text;
                string helpList = null;
                try
                {
                    text = Methods.GetLocaleString(lang, $"hcommand{request}", request);
                }

                catch (Exception e)
                {
                    // Not an error: the request is not a command, so there may be no help for it.
                    try
                    {
                        lang = Methods.GetGroupLanguage(Bot.ErrorChatId).Doc;
                        text = Methods.GetLocaleString(lang, $"hcommand{request}", request);
                    }
                    catch (Exception ep)
                    {
                        // Not an error: no help for this word, so show the help list instead.
                        text = Methods.GetLocaleString(lang, "helpNoRequest");
                        helpList = Methods.GetLocaleString(lang, "gethelplist", Methods.GetHelpList(lang));
                    }
                }
                // The help list first, then the answer, as before; in private both or neither (start me once).
                var texts = helpList == null ? new[] { text } : new[] { helpList, text };
                if (sendToPm)
                    Bot.SendPrivately(update, lang, texts);
                else
                    foreach (var t in texts) Bot.SendReply(t, update);
            }           
        }

        [Command(Trigger = "donate", Menu = Attributes.CommandMenu.Private)]
        public static void Donate(Update update, string[] args)
        {
            System.Xml.Linq.XDocument lang;
            try
            {
                lang = Methods.GetGroupLanguage(update.Message, false).Doc;
            }
            catch (NullReferenceException e)
            {
                // No language for this chat: fall back to the error chat's language.
                try
                {
                    lang = Methods.GetGroupLanguage(Bot.ErrorChatId).Doc;
                }
                catch (NullReferenceException exception)
                {
                    ErrorReporter.Report(exception, "Loading fallback language for donate");
                    return;
                }
            }
            var startMe = new Menu(1)
            {
                Buttons = new List<InlineButton>
                {
                    new InlineButton(Methods.GetLocaleString(lang, "donateWord"), url:$"https://paypal.me/stubbornrobot") { Style = ButtonStyles.Forward }
                }
            };
            Bot.SendReply(Methods.GetLocaleString(lang, "donate", "paypal.me/stubbornrobot or Bitcoin: 13QvBKfAattcSxSsW274fbgnKU5ASpnK3A"), update, keyboard:Key.CreateMarkupFromMenu(startMe));
        }

        [Command(Trigger = "unping", InGroupOnly = true, GroupAdminOnly = true)]
        public static void UntagOverride(Update update, string[] args)
        {
            long chatId = update.Message.Chat.Id;
            long userId = Methods.GetUserId(update, args);
            var lang = Methods.GetGroupLanguage(update.Message, false).Doc;
            Roles.Set(chatId, Data.RoleList.PingMe, userId, false, update.Message.From.Id);
            Bot.SendReply(Methods.GetLocaleString(lang, "unregisterfortagall"), update);
        }      

        [Command(Trigger = "pingme", InGroupOnly = true)]
        public static void TagMe(Update update, string[] args)
        {
            long chatId = update.Message.Chat.Id;
            var lang = Methods.GetGroupLanguage(update.Message, false).Doc;
            var button = new Menu(1)
            {
                Buttons = new List<InlineButton>(1)
                {
#if PREMIUM
                    new InlineButton("Register", url:$"t.me/enforcedbot?start=pingme_{chatId}") { Style = ButtonStyles.Forward }
#endif
#if NORMAL
                    new InlineButton("Register", url:$"t.me/enforcerbot?start=pingme_{chatId}") { Style = ButtonStyles.Forward }
#endif
                }
            };
            Bot.SendReply(Methods.GetLocaleString(lang, "registerfortagallclickme"), update, Key.CreateMarkupFromMenu(button));
        }

        [Command(Trigger = "pingall", InGroupOnly = true)]
        public static void TagAll(Update update, string[] args)
        {
            long chatId = update.Message.Chat.Id;            
            var lang = Methods.GetGroupLanguage(update.Message, false).Doc;
            long userId = update.Message.From.Id;
            var spamcheck = Redis.db.StringGetAsync($"chat:{ chatId}:spamList").Result;
            if(spamcheck.HasValue)
                return;
            var set = Roles.Members(chatId, Data.RoleList.PingMe);
            
            List<String> list = new List<string>();
            string templist = "";
            var count = 0;
            long num = 0;
            foreach (var mem in set)
            {
                num = mem;
                {
                    templist += $"<a href=\"tg://user?id={num}\">{Methods.GetName(num)}</a>, ";
                    count++;
                }
                if (count % 5 == 0 && count > 0)
                {
                    list.Add(templist);
                    templist = "";
                }
            }
            if (templist.Length > 0)
            {
                list.Add(templist);
            }
            if (set.Count > 0)
            {
                foreach (var toBeSent in list)
                {
                    Bot.Send($"{toBeSent} {Methods.GetLocaleString(lang, "tagallregistered", "")}", update);
                    Clock.Delay(TimeSpan.FromSeconds(1)).Wait();
                }
            }
            else
            {
                Bot.SendReply(Methods.GetLocaleString(lang, "tagallregisterednoone"), update);
            }
            Redis.db.StringSetAsync($"chat:{chatId}:spamList", "true", TimeSpan.FromMinutes(10));
        }

        [Command(Trigger = "unpingme", InGroupOnly = true)]
        public static void unTagMe(Update update, string[] args)
        {
            long chatId = update.Message.Chat.Id;
            long userId = update.Message.From.Id;
            var lang = Methods.GetGroupLanguage(update.Message, false).Doc;
            Roles.Set(chatId, Data.RoleList.PingMe, userId, false, userId);
            Bot.SendReply(Methods.GetLocaleString(lang, "unregisterfortagall"), update);
        }

        [Command(Trigger = "unpingall", InGroupOnly = true, GroupAdminOnly = true)]
        public static void unTagAll(Update update, string[] args)
        {
            long chatId = update.Message.Chat.Id;                    
            long userId = update.Message.From.Id;        
            foreach (var member in Roles.Members(chatId, Data.RoleList.PingMe))
                Roles.Set(chatId, Data.RoleList.PingMe, member, false, userId);
        }

    }
}
