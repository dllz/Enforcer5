using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Enforcer5.Actions;
using Enforcer5.Attributes;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Enforcer5.Models;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
using Telegram.Bot;


namespace Enforcer5
{
    public static partial class Commands
    {
        [Command(Trigger = "about", InGroupOnly = true)]
        public static void About(Update update, string[] args)
        {
            var lang = Methods.GetGroupLanguage(update.Message,true).Doc;
            var chatId = update.Message.Chat.Id;
            var text = Methods.GetAbout(chatId, lang);
            if (Methods.SendInPm(update.Message, "About"))
            {
                Bot.SendPrivately(update, Methods.GetGroupLanguage(update.Message, false).Doc, text);
            }
            else
            {
                Bot.SendReply(text, update);
            }
        }
        [Command(Trigger = "rules", InGroupOnly = true)]
        public static void Rules(Update update, string[] args)
        {
            var lang = Methods.GetGroupLanguage(update.Message,true).Doc;
            var text = Methods.GetRules(update.Message.Chat.Id, lang);
            if (Methods.SendInPm(update.Message, "Rules"))
            {
                Bot.SendPrivately(update, Methods.GetGroupLanguage(update.Message, false).Doc, text);
            }
            else
            {
                Bot.SendReply(text, update);
            }
        }
        [Command(Trigger = "adminlist", InGroupOnly = true)]
        public static void AdminList(Update update, string[] args)
        {
            var lang = Methods.GetGroupLanguage(update.Message,true).Doc;
            var text = Methods.GetAdminList(update.Message, lang);
            var mods = Roles.Members(update.Message.Chat.Id, Data.RoleList.Moderator)
                // Not mentions: the list must not notify them (Daniel, 2026-11-30); the id stays copyable.
                .Select(mod => $"{Methods.FormatHTML(((string)Redis.db.HashGetAsync($"user:{mod}", "name").Result) ?? mod.ToString())} ({Ids.Mark(mod)})").ToList();
            if (mods.Count > 0)
            {
                text = $"{text}\n{Methods.GetLocaleString(lang, "currentMods")}{string.Join("\n", mods)}";
            }
            if (Methods.SendInPm(update.Message, "Modlist"))
            {
                Bot.SendPrivately(update, Methods.GetGroupLanguage(update.Message, false).Doc, text);
            }
            else
            {
                Bot.SendReply(text, update);
            }
        }

        [Command(Trigger = "clearkeys", InGroupOnly = true, Menu = Attributes.CommandMenu.GroupAdmins)]
        public static void ClearKeyboard(Update update, string[] args)
        {
            Bot.Api.SendMessage(update.Message.Chat.Id, "Clearing keyboards",
                replyMarkup: new ReplyKeyboardRemove()).Forget();
        }

        [Command(Trigger = "s", InGroupOnly = true, RequiresReply = true, Menu = Attributes.CommandMenu.Hidden)]
        public static void SaveMessage(Update update, string[] args)
        {
            if (update.Message.ReplyToMessage != null)
            {
                var msgID = update.Message.ReplyToMessage.MessageId;
                var saveTo = update.Message.From.Id;
                var chat = update.Message.Chat.Id;
                try
                {
                    var res = Bot.Api.ForwardMessage(saveTo, chat, msgID, disableNotification: true).Result;
                }
                catch (AggregateException e)
                {
                    if (e.Message.Contains("bot can't initiate") || e.Message.Contains("bot was blocked"))
                    {
                        var lang = Methods.GetGroupLanguage(chat).Doc;
                        var startMe = new Menu(1)
                        {
                            Buttons = new List<InlineButton>
                            {
                                new InlineButton(Methods.GetLocaleString(lang, "StartMe"),
                                    url: $"https://t.me/{Bot.Me.Username}") { Style = ButtonStyles.Forward }
                            }
                        };
                        Bot.SendReply(Methods.GetLocaleString(lang, "botNotStarted"), chat, update.Message.MessageId, Key.CreateMarkupFromMenu(startMe));

                    }
                    else if (e.Message.Contains("MESSAGE_ID_INVALID"))
                    {
                        return;
                    }
                    else
                    {
                        ErrorReporter.Report(e, "Forwarding saved message to PM");
                        var lang = Methods.GetGroupLanguage(update.Message, false).Doc;
                        Methods.SendError($"{e.InnerExceptions[0]}\n{e.StackTrace}", update.Message, lang);
                    }
                }
            }
        }

        [Command(Trigger = "d", InGroupOnly = true, RequiresReply = true, Menu = Attributes.CommandMenu.Hidden)]
        public static void DeleteOwnMessage(Update update, string[] args)
        {
            var chatId = update.Message.Chat.Id;
            var own = update.Message.From.Id == update.Message.ReplyToMessage.From?.Id;
            if (own || Methods.MayManage(update.Message.From.Id, chatId))
            {
                // An admin deleting someone else's post decided about them (Detection learns from it) and is
                // logged; the seam leaves one's own post out of both.
                if (!Methods.DeleteForAdmin(update.Message.ReplyToMessage, update.Message.From.Id, ActionSource.Command)) return;
                try
                {
                    Bot.DeleteMessage(chatId, update.Message.MessageId);
                }
                catch (Exception e)
                {
                    // The post itself went: the right is there, so a failure here is unexpected.
                    ErrorReporter.Report(e, $"Deleting the /d command {update.Message.MessageId}");
                }
            }
        }

        [Command(Trigger = "id")]
        public static void GetId(Update update, string[] args)
        {
            long id;
            string user = "";
            string name;
            var isUser = update.Message.ReplyToMessage != null; // a person's name is a mention; a group's title is not
            if (update.Message.ReplyToMessage != null)
            {
                if (update.Message.ReplyToMessage.ForwardFrom != null)
                {
                    id = update.Message.ReplyToMessage.ForwardFrom.Id;
                    name = update.Message.ReplyToMessage.ForwardFrom.FirstName;
                    if (!string.IsNullOrEmpty(update.Message.ReplyToMessage.ForwardFrom.LastName))
                        name = $"{name} {update.Message.ReplyToMessage.ForwardFrom.LastName}";
                    if (!string.IsNullOrEmpty(update.Message.ReplyToMessage.ForwardFrom.Username))
                        user = update.Message.ReplyToMessage.ForwardFrom.Username;
                }
                else
                {
                    id = update.Message.ReplyToMessage.From.Id;
                    name = update.Message.ReplyToMessage.From.FirstName;
                    if (!string.IsNullOrEmpty(update.Message.ReplyToMessage.From.LastName))
                        name = $"{name} {update.Message.ReplyToMessage.From.LastName}";
                    if (!string.IsNullOrEmpty(update.Message.ReplyToMessage.From.Username))
                        user = update.Message.ReplyToMessage.From.Username;
                }
            }
            else
            {
                id = update.Message.Chat.Id;
                name = update.Message.Chat.Title;
                if (!string.IsNullOrEmpty(update.Message.Chat.Username))
                    user = update.Message.Chat.Username;
            }
            var shown = isUser ? Ids.MentionHtml(id, name) : name.FormatHTML();
            if (!string.IsNullOrEmpty(user))
            {
                try
                {
                    Bot.SendReply($"{Ids.Mark(id)}\n{shown}\n@{user}", update.Message);
                }
                catch (AggregateException e)
                {
                    ErrorReporter.Report(e, "Replying with id");
                    var lang = Methods.GetGroupLanguage(update.Message,false).Doc;
                    Methods.SendError($"{e.InnerExceptions[0]}\n{e.StackTrace}", update.Message, lang);
                }
            }
            else
            {
                try
                {
                    Bot.SendReply($"{Ids.Mark(id)}\n{shown}", update.Message);
                }
                catch (AggregateException e)
                {
                    ErrorReporter.Report(e, "Replying with id");
                    var lang = Methods.GetGroupLanguage(update.Message,false).Doc;
                    Methods.SendError($"{e.InnerExceptions[0]}\n{e.StackTrace}", update.Message, lang);
                }
            }
        }

        [Command(Trigger = "support")]
        public static void Support(Update update, string[] args)
        {
            int msgToReplyTo;
            if (update.Message.ReplyToMessage != null)
            {
                msgToReplyTo = update.Message.ReplyToMessage.MessageId;
            }
            else
            {
                msgToReplyTo = update.Message.MessageId;
            }
            string text;
            if (update.Message.Chat.Id != Constants.SupportId)
            {
                var lang = Methods.GetGroupLanguage(update.Message, false).Doc;
                text = Methods.GetLocaleString(lang, "Support", Constants.supportUsername);
            }
            else text = "This is the support group. Please ask your questions here :)";
            Bot.SendReply(text, update.Message.Chat.Id, msgToReplyTo);
        }

        [Command(Trigger = "me", Menu = Attributes.CommandMenu.Private)]
        public static void Me(Update update, string[] args)
        {
            var lang = Methods.GetGroupLanguage(update.Message,false).Doc;
            try
            {
                var userid = update.Message.From.Id;
                var text = Methods.GetUserInfo(userid, update.Message.Chat.Id, update.Message.Chat.Title, lang);
                Bot.SendPrivately(update, lang, text);
            }
            catch (AggregateException e)
            {
                ErrorReporter.Report(e, "Sending user info to PM");
                Methods.SendError($"{e.InnerExceptions[0].Message}\n{e.StackTrace}", update.Message, lang);
            }
        }

        [Command(Trigger = "link", InGroupOnly = true)]
        public static void Link(Update update, string[] args)
        {
            var lang = Methods.GetGroupLanguage(update.Message, true).Doc;

            if (update.Message.ReplyToMessage != null && update.Message.Chat.Type == ChatType.Supergroup && !string.IsNullOrEmpty(update.Message.Chat.Username))
            {
                Bot.SendReply($"https://t.me/{update.Message.Chat.Username}/{update.Message.ReplyToMessage.MessageId}", update.Message);
            }
            else
            {
                var link = GroupConfigs.For(update.Message.Chat.Id).Text(ContentKind.Link);
                // The link an admin saved goes before the public one.
                if (string.IsNullOrEmpty(link) || link == "no") link = Methods.PublicLink(update.Message.Chat);
                if (link == null)
                {
                    Bot.SendReply(Methods.GetLocaleString(lang, "linkMissing"), update);
                }
                else
                {
                    Bot.SendReply($"<a href=\"{link}\">{update.Message.Chat.Title}</a>", update);
                }
            }
        }

        public static void SendExtra(Update update, string[] args)
        {
            var lang = Methods.GetGroupLanguage(update.Message,true).Doc;
            // The group's extras (its config since rollout step 15); in a group's admin chat, the group's work too, the
            // admin chat's own first.
            var extra = GroupConfigs.For(update.Message.Chat.Id).Extra(args[0]);
            foreach (var group in Detection.AdminChats.GroupsOf(update.Message.Chat.Id))
            {
                if (extra != null) break;
                extra = GroupConfigs.For(group).Extra(args[0]);
            }
            if (extra == null)
                return;
            // As the old hash held it: the text, or "###file_id!{type}###:{id}" for a file.
            var text = extra.Raw;
            var fileId = extra.IsFile ? extra.FileId : "";
            var specialMethod = extra.IsFile ? extra.MediaType : "";
            // A text's GIF.
            var hasMedia = extra.IsFile ? null : extra.FileId;
            var repId = update.Message.MessageId;
            if (update.Message.ReplyToMessage != null)
            {
                repId = update.Message.ReplyToMessage.MessageId;
            }
            var chatId = update.Message.Chat.Id;
            if (Methods.SendInPm(update.Message, "Extra") && update.Message.Chat.Type != ChatType.Private)
            {
                // To whoever it is for (the member replied to, else the sender), and "sent" only once it can arrive: a
                // member who never started the bot gets "start me" instead (Daniel, 2026-11-30).
                var to = update.Message.ReplyToMessage?.From is { IsBot: false } them ? them.Id : update.Message.From.Id;
                if (!Bot.CanWriteTo(to))
                {
                    Bot.StartMe(chatId, repId);
                    return;
                }
                Bot.SendReply(Methods.GetLocaleString(lang, "botPm"), chatId, repId);
                chatId = to;
                repId = 0;
            }
          
            if (string.IsNullOrEmpty(fileId) && string.IsNullOrEmpty(hasMedia))
            {
                Bot.SendReply(text, chatId, repId);
            }
            else
            {
                try
                {
                    if (!string.IsNullOrEmpty(specialMethod))
                    {
                        var caption = extra.Caption;
                        switch (specialMethod)
                        {
                            case "voice":
                                Bot.Api.SendVoice(chatId, InputFile.FromFileId(fileId),
                                    replyParameters: new ReplyParameters { MessageId = repId }).Forget();
                                break;
                            case "video":
                                if (!string.IsNullOrEmpty(caption))
                                {
                                    Bot.Api.SendVideo(chatId, InputFile.FromFileId(fileId), caption: caption,
                                        replyParameters: new ReplyParameters { MessageId = repId }).Forget();
                                }
                                else
                                {
                                    Bot.Api.SendVideo(chatId, InputFile.FromFileId(fileId),
                                        replyParameters: new ReplyParameters { MessageId = repId }).Forget();
                                }
                                break;
                            case "photo":
                                if (!string.IsNullOrEmpty(caption))
                                {
                                    Bot.Api.SendPhoto(chatId, InputFile.FromFileId(fileId), caption,
                                        replyParameters: new ReplyParameters { MessageId = repId }).Forget();
                                }
                                else
                                {
                                    Bot.Api.SendPhoto(chatId, InputFile.FromFileId(fileId),
                                        replyParameters: new ReplyParameters { MessageId = repId }).Forget();
                                }
                                break;

                            case "videoNote":
                                    Bot.Api.SendVideoNote(chatId, InputFile.FromFileId(fileId),
                                        replyParameters: new ReplyParameters { MessageId = repId }).Forget();
                                break;
                            case "gif":
                                // Its caption, if one was saved with it (the old check for one never matched).
                                Bot.Api.SendDocument(chatId, InputFile.FromFileId(fileId), caption,
                                    replyParameters: new ReplyParameters { MessageId = repId }).Forget();
                                break;
                            default:
                                // A file's caption, if one was saved (it was kept but never sent); a sticker takes none.
                                Bot.Api.SendDocument(chatId, InputFile.FromFileId(fileId), specialMethod == "sticker" ? null : caption,
                                    replyParameters: new ReplyParameters { MessageId = repId }).Forget();
                                break;
                        }
                    }
                    else if (!string.IsNullOrEmpty(hasMedia))
                    {
                        Bot.Api.SendDocument(chatId, InputFile.FromFileId(hasMedia), text,
                            replyParameters: new ReplyParameters { MessageId = repId }).Forget();
                    }
                    else
                    {
                        Bot.Api.SendDocument(chatId, InputFile.FromFileId(hasMedia),
                            replyParameters: new ReplyParameters { MessageId = repId }).Forget();
                    }
                }
                catch (ApiRequestException e)
                {
                    ErrorReporter.Report(e, "Sending extra media");
                    Methods.SendError($"Extra corrupted please recreate it, Error message for dev: {e.Message}", update.Message, lang);
                }
            }
        }

        [Command(Trigger = "info", RequiresReply = true, Menu = Attributes.CommandMenu.Groups)]
        public static void GetMessageInfo(Update update, string[] args)
        {
            if (update.Message.ReplyToMessage != null)
            {
                DateTime date;
                long id;
                string name;
                string lastname;
                string message;
                string language;
                string username;
                if(update.Message.ReplyToMessage.ForwardDate.HasValue)
                {
                    id = update.Message.ReplyToMessage.ForwardFrom.Id;
                    name = update.Message.ReplyToMessage.ForwardFrom.FirstName;
                    lastname = update.Message.ReplyToMessage.ForwardFrom.LastName;
                    language = update.Message.ReplyToMessage.ForwardFrom.LanguageCode;
                    username = update.Message.ReplyToMessage.ForwardFrom.Username;
                    message = update.Message.ReplyToMessage.Text;
                    date = update.Message.ReplyToMessage.ForwardDate.Value;
                } else
                {
                    id = update.Message.ReplyToMessage.From.Id;
                    name = update.Message.ReplyToMessage.From.FirstName;
                    lastname = update.Message.ReplyToMessage.From.LastName;
                    language = update.Message.ReplyToMessage.From.LanguageCode;
                    username = update.Message.ReplyToMessage.From.Username;
                    message = update.Message.ReplyToMessage.Text;
                    date = update.Message.ReplyToMessage.Date;
                }
                var msg = $"<b>Message:</b> {message.FormatHTML()}\n<b>Name:</b> {Ids.MentionHtml(id, $"{name} {lastname}".Trim())} (@{username} / {Ids.Mark(id)})\n<b>Language:</b> {language}\n<b>Time:</b> {date.ToString("r")}";
                Bot.SendReply(msg, update);
            
            }
        }
    }
}
