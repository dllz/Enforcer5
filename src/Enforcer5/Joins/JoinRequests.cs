using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Xml.Linq;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Enforcer5.Models;
using Newtonsoft.Json;
using StackExchange.Redis;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5.Joins
{
    /// <summary>
    /// People asking to join a group that turned the join captcha on (Daniel, 2026-12-22). Telegram sends a
    /// <c>chat_join_request</c> when the group approves new members, or for a link that asks, and the bot may invite users.
    /// <list type="number">
    /// <item>Globally banned: declined.</item>
    /// <item>Raid mode on: left for the admins; the bot lets nobody in.</item>
    /// <item>Trusted here, established in another group, or enough Werewolf games: approved.</item>
    /// <item>Everyone else gets a captcha in private, which Telegram allows for 5 minutes without them starting the bot;
    /// the message sent then stays, and they may answer it for <see cref="AnswerWithin"/> (Daniel, 2026-12-30).
    /// The right answer approves; <see cref="MaxTries"/> wrong ones decline, or leave it for the admins as the group chose.
    /// No answer, or a message that cannot be sent, leaves the request for the admins too.</item>
    /// </list>
    /// An open captcha is in Redis for that long, so a restart loses none. Joins approved here still count for raid
    /// detection (<see cref="JoinEvent.ApprovedByBot"/>). What became of each request is in the log channel (<see cref="JoinLog"/>).
    /// </summary>
    internal static class JoinRequests
    {
        internal static readonly TimeSpan AnswerWithin = TimeSpan.FromHours(12);
        /// <summary>How long one edition keeps a request to itself, and a token counts as answered.</summary>
        private static readonly TimeSpan Briefly = TimeSpan.FromMinutes(5);
        internal const int MaxTries = 2;
        /// <summary>Failed captchas within <see cref="FailMemory"/> after which asking again gets no new one: the admins decide.</summary>
        internal const int MaxFails = 3;
        internal static readonly TimeSpan FailMemory = TimeSpan.FromHours(1);
        /// <summary>Telegram takes 4096 characters; longer rules go in a message of their own.</summary>
        private const int MaxTogether = 3500;
        private static readonly LinkPreviewOptions NoPreview = new() { IsDisabled = true };

        /// <summary>An open captcha. <see cref="Token"/> ties the buttons to it: those of an earlier one do nothing.</summary>
        /// <param name="Unlogged">Whether the log channel has yet to hear that nobody answered (<see cref="JoinLog"/>).</param>
        internal sealed record Open(string Token, string Type, int Right, int Tries, string Title, string Code = null, bool Unlogged = true);

        internal static string OpenKey(long chatId, long userId) => $"joincaptcha:{BanHistory.Edition}:{chatId}:{userId}";
        /// <summary>The group whose image captcha the person last got: they type its code in private, which names no group.</summary>
        internal static string TypingKey(long userId) => $"joincaptcha:{BanHistory.Edition}:typing:{userId}";
        private static string AnsweredKey(string token) => $"joincaptcha:{BanHistory.Edition}:answered:{token}";
        // Shared by both editions, so a group with both bots gets one captcha.
        internal static string ClaimKey(long chatId, long userId) => $"joinclaim:{chatId}:{userId}";
        internal static string FailsKey(long chatId, long userId) => $"joinfails:{chatId}:{userId}";

        internal static async Task OnRequestAsync(ChatJoinRequest request)
        {
            try
            {
                var chatId = request.Chat.Id;
                if (request.Chat.Type is not (ChatType.Group or ChatType.Supergroup)) return;
                if (!await Handlers.UpdateHandler.ServesAsync(chatId) || Detection.AdminChats.IsAdminChat(chatId)) return;
                if (await Roles.ContainsAsync(0, RoleList.BotBanned, chatId)) return;
                var config = await GroupConfigs.GetAsync(chatId);
                if (!config.Captcha.Enabled || !await ClaimAsync(chatId, request.From.Id)) return;
                await DecideAsync(request, config);
            }
            catch (Exception e)
            {
                // The request stays with Telegram, for the admins.
                ErrorReporter.Report(e, "Handling a join request");
            }
        }

        private static async Task<bool> ClaimAsync(long chatId, long userId)
        {
            var key = ClaimKey(chatId, userId);
            if (await Redis.db.StringSetAsync(key, BanHistory.Edition, Briefly, When.NotExists)) return true;
            return await Redis.db.StringGetAsync(key) == BanHistory.Edition;
        }

        private static async Task DecideAsync(ChatJoinRequest request, GroupConfig config)
        {
            long chatId = request.Chat.Id, userId = request.From.Id;
            if (GlobalBans.Get(userId) != null && !await Roles.ContainsAsync(chatId, RoleList.Exempt, userId))
            {
                if (await AnswerAsync(chatId, userId, approve: false, "globally banned")) await JoinLog.WriteAsync(chatId, request.From, JoinLog.DeclinedBanned);
                return;
            }
            if (Raids.RaidGuard.IsActive(chatId))
            {
                LogHelper.Info($"Join request in {chatId} left for the admins: raid mode");
                await JoinLog.WriteAsync(chatId, request.From, JoinLog.LeftRaid);
                return;
            }
            if (await MemberTrust.OfAsync(chatId, userId) != TrustLevel.New)
            {
                if (await AnswerAsync(chatId, userId, approve: true, "trusted here", JoinLog.TrustedHere)) await JoinLog.WriteAsync(chatId, request.From, JoinLog.TrustedHere);
                return;
            }
            // An admin set them back to new here: neither other groups nor games make up for that.
            var untrusted = Detection.TrustOverrides.IsSet(chatId, userId);
            if (!untrusted && await EstablishedElsewhereAsync(chatId, userId))
            {
                if (await AnswerAsync(chatId, userId, approve: true, "established in another group", JoinLog.Established)) await JoinLog.WriteAsync(chatId, request.From, JoinLog.Established);
                return;
            }
            var captcha = config.Captcha;
            var games = captcha.SkipGames > 0 || captcha.LowGames > 0 ? await WerewolfStats.GamesAsync(userId) : null;
            if (!untrusted && captcha.SkipGames > 0 && games >= captcha.SkipGames)
            {
                if (await AnswerAsync(chatId, userId, approve: true, "Werewolf games", JoinLog.Games)) await JoinLog.WriteAsync(chatId, request.From, JoinLog.Games);
                return;
            }
            if ((long)await Redis.db.StringGetAsync(FailsKey(chatId, userId)) >= MaxFails)
            {
                LogHelper.Info($"Join request in {chatId} left for the admins: too many failed captchas");
                await JoinLog.WriteAsync(chatId, request.From, JoinLog.LeftTooMany);
                return;
            }
            // Games not known: the usual captcha.
            var type = games < captcha.LowGames ? captcha.LowType : captcha.Type;
            await AskAsync(request, config, type);
        }

        private static async Task<bool> EstablishedElsewhereAsync(long chatId, long userId)
        {
            if (!Storage.PostgresStorage.Ready) return false;
            try
            {
                return await Repositories.RaidCapture.EstablishedElsewhereAsync(chatId, userId);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Looking up a join request's other groups");
                return false;
            }
        }

        private static async Task AskAsync(ChatJoinRequest request, GroupConfig config, string type)
        {
            long chatId = request.Chat.Id, userId = request.From.Id;
            var lang = LanguageOf(request.From, chatId);
            var captcha = CaptchaTypes.Create(type, config, lang, Methods.GetGroupLanguage(chatId).Doc, Random.Shared);
            var open = new Open(NewToken(), type, captcha.Right, 0, request.Chat.Title ?? "", captcha.Code);
            await SaveAsync(chatId, request.From, open);
            await JoinLog.RememberAsync(chatId, userId, JoinLog.LetInEarly);
            var rules = captcha.Rules ?? (config.Captcha.ShowRules ? config.Text(ContentKind.Rules) : null);
            if (await SendAsync(request.UserChatId, chatId, request.From, open, captcha, Methods.GetLocaleString(lang, "captchaIntro", open.Title), rules))
                LogHelper.Info($"Join request in {chatId}: captcha {type} sent");
        }

        /// <summary>
        /// Sends the captcha under <paramref name="lead"/> and the rules, in a message of their own when they are long or an
        /// image follows. False when it could not be sent: there is nothing to answer then, and the admins decide.
        /// </summary>
        private static async Task<bool> SendAsync(long to, long chatId, User user, Open open, Captcha captcha, string lead, string rules)
        {
            try
            {
                var text = lead;
                if (!string.IsNullOrWhiteSpace(rules))
                {
                    if (rules.Length > MaxTogether || captcha.Code != null)
                        await Bot.Api.SendMessage(to, rules, ParseMode.Html, linkPreviewOptions: NoPreview);
                    else
                        text += $"\n\n{rules}";
                }
                if (captcha.Code != null)
                {
                    using var image = new System.IO.MemoryStream(CaptchaImage.Draw(captcha.Code, Random.Shared));
                    await Bot.Api.SendPhoto(to, InputFile.FromStream(image, "captcha.png"), WithAsk(text, captcha), ParseMode.Html);
                }
                else
                    await Bot.Api.SendMessage(to, WithAsk(text, captcha), ParseMode.Html, linkPreviewOptions: NoPreview,
                        replyMarkup: Buttons(chatId, open, captcha));
                return true;
            }
            catch (Exception e)
            {
                // They blocked the bot, say.
                await Redis.db.KeyDeleteAsync(OpenKey(chatId, user.Id));
                await JoinLog.ClosedAsync(chatId, user.Id);
                await JoinLog.WriteAsync(chatId, user, JoinLog.LeftUnreachable);
                if (TelegramErrors.IsExpected(e)) LogHelper.Info($"Join request in {chatId} left for the admins: no captcha could be sent");
                else ErrorReporter.Report(e, "Sending a join captcha");
                return false;
            }
        }

        private static string WithAsk(string text, Captcha captcha) => captcha.Ask.Length == 0 ? text : $"{text}\n\n{captcha.Ask}";

        private static InlineKeyboardMarkup Buttons(long chatId, Open open, Captcha captcha)
        {
            var menu = new Menu(captcha.Choices.Count == 1 ? 1 : captcha.Choices.Count == 8 ? 4 : 3);
            for (var i = 0; i < captcha.Choices.Count; i++)
                menu.Buttons.Add(new InlineButton(captcha.Choices[i], $"joincaptcha:{chatId}:{open.Token}:{i}")
                {
                    Style = captcha.Choices.Count == 1 ? ButtonStyles.Forward : null
                });
            return Key.CreateMarkupFromMenu(menu);
        }

        /// <summary>An answer's button, in the private chat.</summary>
        internal static async Task OnPressAsync(CallbackQuery call, long chatId, string token, int choice)
        {
            var userId = call.From.Id;
            var lang = LanguageOf(call.From, chatId);
            var open = await TakeAsync(chatId, userId, token);
            if (open == null)
            {
                await StaleAsync(call.Message, chatId, userId, token, lang);
                return;
            }
            await AnsweredAsync(chatId, call.From, open, choice == open.Right, call.Message, lang);
        }

        /// <summary>
        /// A press that answers nothing. A second tap on an answered captcha changes nothing: the message already shows
        /// what came of it, or the next question. One that was replaced, or of someone who is in, only loses its buttons.
        /// Otherwise it was too late, and the admins decide.
        /// </summary>
        private static async Task StaleAsync(Message shown, long chatId, long userId, string token, XDocument lang)
        {
            if (await Redis.db.KeyExistsAsync(AnsweredKey(token))) return;
            if (await Redis.db.KeyExistsAsync(OpenKey(chatId, userId)) || await IsInAsync(chatId, userId))
                await RemoveButtonsAsync(shown);
            else
                await ShowAsync(shown, userId, Methods.GetLocaleString(lang, "captchaLeft"));
        }

        private static async Task<bool> IsInAsync(long chatId, long userId)
        {
            try
            {
                return (await Bot.Api.GetChatMember(chatId, userId)).IsInChat;
            }
            catch (Exception e) when (Bot.AsApiError(e) != null)
            {
                return false; // not known: they are told the admins decide
            }
        }

        private static async Task RemoveButtonsAsync(Message shown)
        {
            if (shown == null) return;
            try
            {
                await Bot.Api.EditMessageReplyMarkup(shown.Chat.Id, shown.MessageId);
            }
            catch (Exception e) when (Bot.AsApiError(e)?.ErrorCode is 400 or 403)
            {
                // Expected: they are gone already, or the person blocked the bot.
            }
        }

        /// <summary>Whether a private message may be the code of an image captcha; a cheap test before <see cref="OnTypedAsync"/>.</summary>
        internal static bool MayBeCode(Message message) =>
            message.Chat.Type == ChatType.Private && CaptchaImage.Typed(message.Text) != null;

        /// <summary>The code of an image captcha, typed in private.</summary>
        internal static async Task OnTypedAsync(Message message)
        {
            var userId = message.From.Id;
            var group = await Redis.db.StringGetAsync(TypingKey(userId));
            if (!group.TryParse(out long chatId)) return;
            var open = await TakeAsync(chatId, userId, token: null);
            if (open == null) return;
            await AnsweredAsync(chatId, message.From, open, CaptchaImage.Typed(message.Text) == open.Code, null, LanguageOf(message.From, chatId));
        }

        /// <param name="shown">The captcha's message, changed into what comes next; null for an image, which gets a new message.</param>
        private static async Task AnsweredAsync(long chatId, User user, Open open, bool right, Message shown, XDocument lang)
        {
            var userId = user.Id;
            Task Say(string key) => ShowAsync(shown, userId, Methods.GetLocaleString(lang, key));
            var config = await GroupConfigs.GetAsync(chatId);
            if (right)
            {
                // Hours may have passed since they asked: banned everywhere, or the group turned the captcha off.
                if (GlobalBans.Get(userId) != null && !await Roles.ContainsAsync(chatId, RoleList.Exempt, userId))
                {
                    if (await AnswerAsync(chatId, userId, approve: false, "globally banned")) await JoinLog.WriteAsync(chatId, user, JoinLog.DeclinedBanned);
                    await Say("captchaLeft");
                    return;
                }
                if (!config.Captcha.Enabled)
                {
                    await Say("captchaLeft");
                    return;
                }
                // Raid mode came on while they were answering: the admins decide.
                var raid = Raids.RaidGuard.IsActive(chatId);
                var approved = !raid && await AnswerAsync(chatId, userId, approve: true, "captcha solved", JoinLog.Solved);
                if (raid || approved) await JoinLog.WriteAsync(chatId, user, raid ? JoinLog.LeftRaid : JoinLog.Solved);
                await Say(approved ? "captchaApproved" : "captchaLeft");
                return;
            }
            if (open.Tries + 1 >= MaxTries)
            {
                await Say(await FailedAsync(chatId, user, config) ? "captchaDeclined" : "captchaLeft");
                return;
            }
            // A new one, not the same with one answer less.
            var captcha = CaptchaTypes.Create(open.Type, config, lang, Methods.GetGroupLanguage(chatId).Doc, Random.Shared);
            var again = open with { Token = NewToken(), Right = captcha.Right, Tries = open.Tries + 1, Code = captcha.Code };
            await SaveAsync(chatId, user, again);
            var wrong = Methods.GetLocaleString(lang, "captchaWrong");
            if (shown != null && captcha.Code == null && (captcha.Rules?.Length ?? 0) <= MaxTogether)
            {
                if (captcha.Rules != null) wrong += $"\n\n{captcha.Rules}";
                await ShowAsync(shown, userId, WithAsk(wrong, captcha), Buttons(chatId, again, captcha));
                return;
            }
            if (shown != null) await ShowAsync(shown, userId, wrong); // its buttons go
            await SendAsync(userId, chatId, user, again, captcha, wrong, captcha.Rules);
        }

        /// <summary>
        /// The open captcha, taken out so only one of two answers pressed at once counts. Null when there is none, or
        /// <paramref name="token"/> is an older one's; a null token is a typed code, for an image only.
        /// </summary>
        private static async Task<Open> TakeAsync(long chatId, long userId, string token)
        {
            var key = OpenKey(chatId, userId);
            var stored = await Redis.db.StringGetAsync(key);
            if (stored.IsNullOrEmpty) return null;
            var open = JsonConvert.DeserializeObject<Open>(stored.ToString());
            if (open == null || (token == null ? open.Code == null : open.Token != token)) return null;
            // Before it is gone, so a second tap never finds neither (StaleAsync).
            await Redis.db.StringSetAsync(AnsweredKey(open.Token), 1, Briefly, When.Always);
            if (!await Redis.db.KeyDeleteAsync(key)) return null;
            return open with { Unlogged = await JoinLog.ClosedAsync(chatId, userId) };
        }

        private static async Task SaveAsync(long chatId, User user, Open open)
        {
            await Redis.db.StringSetAsync(OpenKey(chatId, user.Id), JsonConvert.SerializeObject(open), AnswerWithin, When.Always);
            if (open.Code != null) await Redis.db.StringSetAsync(TypingKey(user.Id), chatId, AnswerWithin, When.Always);
            if (open.Unlogged) await JoinLog.OpenedAsync(chatId, user);
        }

        /// <summary>Counts the failure; true when the request was declined, false when it is left for the admins.</summary>
        private static async Task<bool> FailedAsync(long chatId, User user, GroupConfig config)
        {
            var fails = FailsKey(chatId, user.Id);
            await Redis.db.StringIncrementAsync(fails);
            await Redis.db.KeyExpireAsync(fails, FailMemory);
            if (config.Captcha.FailDeclines)
            {
                // Refused: the request is gone, or an admin was faster. Nothing to log then.
                if (!await AnswerAsync(chatId, user.Id, approve: false, "captcha failed")) return false;
                await JoinLog.WriteAsync(chatId, user, JoinLog.DeclinedWrong);
                return true;
            }
            await JoinLog.WriteAsync(chatId, user, JoinLog.LeftWrong);
            LogHelper.Info($"Join request in {chatId} left for the admins: captcha failed");
            return false;
        }

        /// <summary>
        /// Approves or declines, waiting out a 429 (the moderation lane answers it at once). False when Telegram refused:
        /// an admin was faster, they took the request back, or the bot lost the right.
        /// </summary>
        private static async Task<bool> AnswerAsync(long chatId, long userId, bool approve, string why, string outcome = null)
        {
            // Before the approval: the welcome follows it at once.
            if (approve) await JoinLog.RememberAsync(chatId, userId, outcome);
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (approve) await Bot.Api.ApproveChatJoinRequest(chatId, userId);
                    else await Bot.Api.DeclineChatJoinRequest(chatId, userId);
                    LogHelper.Info($"Join request in {chatId} {(approve ? "approved" : "declined")}: {why}");
                    await Redis.db.KeyDeleteAsync(ClaimKey(chatId, userId));
                    return true;
                }
                catch (Exception e) when (Bot.AsApiError(e) is { ErrorCode: 429 } flood && attempt < 4)
                {
                    await Clock.Delay(TimeSpan.FromSeconds(Math.Clamp(flood.Parameters?.RetryAfter ?? 1, 1, 60)));
                }
                catch (Exception e) when (Bot.AsApiError(e) is { ErrorCode: 400 or 403 } refused)
                {
                    LogHelper.Info($"Join request in {chatId} not {(approve ? "approved" : "declined")}: {refused.Message}");
                    // Not let in by the bot, so the welcome must not say so.
                    if (approve) await JoinLog.ForgetAsync(chatId, userId);
                    return false;
                }
            }
        }

        private static async Task ShowAsync(Message message, long userId, string text, InlineKeyboardMarkup buttons = null)
        {
            try
            {
                if (message == null)
                {
                    await Bot.Api.SendMessage(userId, text, ParseMode.Html);
                    return;
                }
                await Bot.Api.EditMessageText(message.Chat.Id, message.MessageId, text, ParseMode.Html, replyMarkup: buttons);
            }
            catch (Exception e) when (Bot.AsApiError(e)?.ErrorCode is 400 or 403)
            {
                // Expected: the text is there already (pressed twice), or they blocked the bot.
            }
        }

        private static XDocument LanguageOf(User user, long chatId) =>
            (user.LanguageCode == null ? Methods.GetGroupLanguage(chatId) : Methods.GetGroupLanguage(user)).Doc;

        private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
    }
}
