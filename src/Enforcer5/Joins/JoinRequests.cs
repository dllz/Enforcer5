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
    /// <item>Everyone else gets a captcha in private, which Telegram allows for 5 minutes without them starting the bot.
    /// The right answer approves; <see cref="MaxTries"/> wrong ones decline, or leave it for the admins as the group chose.
    /// No answer, or a message that cannot be sent, leaves the request for the admins too.</item>
    /// </list>
    /// An open captcha is in Redis for those 5 minutes, so a restart loses none. Joins approved here still count for raid
    /// detection (<see cref="JoinEvent.ApprovedByBot"/>).
    /// </summary>
    internal static class JoinRequests
    {
        internal static readonly TimeSpan AnswerWithin = TimeSpan.FromMinutes(5);
        internal const int MaxTries = 2;
        /// <summary>Failed captchas within <see cref="FailMemory"/> after which asking again gets no new one: the admins decide.</summary>
        internal const int MaxFails = 3;
        internal static readonly TimeSpan FailMemory = TimeSpan.FromHours(1);
        /// <summary>Telegram takes 4096 characters; longer rules go in a message of their own.</summary>
        private const int MaxTogether = 3500;
        private static readonly LinkPreviewOptions NoPreview = new() { IsDisabled = true };

        /// <summary>An open captcha. <see cref="Token"/> ties the buttons to it: those of an earlier one do nothing.</summary>
        internal sealed record Open(string Token, string Type, int Right, int Tries, string Title);

        internal static string OpenKey(long chatId, long userId) => $"joincaptcha:{BanHistory.Edition}:{chatId}:{userId}";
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
            if (await Redis.db.StringSetAsync(key, BanHistory.Edition, AnswerWithin, When.NotExists)) return true;
            return await Redis.db.StringGetAsync(key) == BanHistory.Edition;
        }

        private static async Task DecideAsync(ChatJoinRequest request, GroupConfig config)
        {
            long chatId = request.Chat.Id, userId = request.From.Id;
            if (GlobalBans.Get(userId) != null && !await Roles.ContainsAsync(chatId, RoleList.Exempt, userId))
            {
                await AnswerAsync(chatId, userId, approve: false, "globally banned");
                return;
            }
            if (Raids.RaidGuard.IsActive(chatId))
            {
                LogHelper.Info($"Join request in {chatId} left for the admins: raid mode");
                return;
            }
            if (await MemberTrust.OfAsync(chatId, userId) != TrustLevel.New)
            {
                await AnswerAsync(chatId, userId, approve: true, "trusted here");
                return;
            }
            // An admin set them back to new here: neither other groups nor games make up for that.
            var untrusted = Detection.TrustOverrides.IsSet(chatId, userId);
            if (!untrusted && await EstablishedElsewhereAsync(chatId, userId))
            {
                await AnswerAsync(chatId, userId, approve: true, "established in another group");
                return;
            }
            var captcha = config.Captcha;
            var games = captcha.SkipGames > 0 || captcha.LowGames > 0 ? await WerewolfStats.GamesAsync(userId) : null;
            if (!untrusted && captcha.SkipGames > 0 && games >= captcha.SkipGames)
            {
                await AnswerAsync(chatId, userId, approve: true, "Werewolf games");
                return;
            }
            if ((long)await Redis.db.StringGetAsync(FailsKey(chatId, userId)) >= MaxFails)
            {
                LogHelper.Info($"Join request in {chatId} left for the admins: too many failed captchas");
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
            var captcha = CaptchaTypes.Create(type, config, lang, Random.Shared);
            var open = new Open(NewToken(), type, captcha.Right, 0, request.Chat.Title ?? "");
            await SaveAsync(chatId, userId, open);
            var text = Methods.GetLocaleString(lang, "captchaIntro", open.Title);
            try
            {
                var rules = config.Captcha.ShowRules ? config.Text(ContentKind.Rules) : null;
                if (!string.IsNullOrWhiteSpace(rules))
                {
                    if (rules.Length > MaxTogether)
                        await Bot.Api.SendMessage(request.UserChatId, rules, ParseMode.Html, linkPreviewOptions: NoPreview);
                    else
                        text += $"\n\n{rules}";
                }
                await Bot.Api.SendMessage(request.UserChatId, WithAsk(text, captcha), ParseMode.Html, linkPreviewOptions: NoPreview,
                    replyMarkup: Buttons(chatId, open, captcha));
                LogHelper.Info($"Join request in {chatId}: captcha {type} sent");
            }
            catch (Exception e)
            {
                // They blocked the bot, say. Nothing to answer: the admins decide.
                await Redis.db.KeyDeleteAsync(OpenKey(chatId, userId));
                if (TelegramErrors.IsExpected(e)) LogHelper.Info($"Join request in {chatId} left for the admins: no captcha could be sent");
                else ErrorReporter.Report(e, "Sending a join captcha");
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
                // Too late, or answered already: what the message says then stays, or says the admins decide.
                await ShowAsync(call.Message, Methods.GetLocaleString(lang, "captchaLeft"));
                return;
            }
            if (choice == open.Right)
            {
                await SolvedAsync(chatId, userId, call.Message, lang);
                return;
            }
            var config = await GroupConfigs.GetAsync(chatId);
            if (open.Tries + 1 >= MaxTries)
            {
                await FailedAsync(chatId, userId, config, call.Message, lang);
                return;
            }
            // A new one, not the same with one answer less.
            var captcha = CaptchaTypes.Create(open.Type, config, lang, Random.Shared);
            var again = open with { Token = NewToken(), Right = captcha.Right, Tries = open.Tries + 1 };
            await SaveAsync(chatId, userId, again);
            await ShowAsync(call.Message, WithAsk(Methods.GetLocaleString(lang, "captchaWrong"), captcha), Buttons(chatId, again, captcha));
        }

        /// <summary>
        /// The open captcha, taken out so only one of two answers pressed at once counts. Null when there is none, or
        /// <paramref name="token"/> is an older one's.
        /// </summary>
        private static async Task<Open> TakeAsync(long chatId, long userId, string token)
        {
            var key = OpenKey(chatId, userId);
            var stored = await Redis.db.StringGetAsync(key);
            if (stored.IsNullOrEmpty) return null;
            var open = JsonConvert.DeserializeObject<Open>(stored.ToString());
            if (open == null || open.Token != token) return null;
            return await Redis.db.KeyDeleteAsync(key) ? open : null;
        }

        private static async Task SaveAsync(long chatId, long userId, Open open) =>
            await Redis.db.StringSetAsync(OpenKey(chatId, userId), JsonConvert.SerializeObject(open), AnswerWithin, When.Always);

        private static async Task SolvedAsync(long chatId, long userId, Message message, XDocument lang)
        {
            // Raid mode came on while they were answering: the admins decide.
            var approved = !Raids.RaidGuard.IsActive(chatId) && await AnswerAsync(chatId, userId, approve: true, "captcha solved");
            await ShowAsync(message, Methods.GetLocaleString(lang, approved ? "captchaApproved" : "captchaLeft"));
        }

        private static async Task FailedAsync(long chatId, long userId, GroupConfig config, Message message, XDocument lang)
        {
            var fails = FailsKey(chatId, userId);
            await Redis.db.StringIncrementAsync(fails);
            await Redis.db.KeyExpireAsync(fails, FailMemory);
            var declined = config.Captcha.FailDeclines && await AnswerAsync(chatId, userId, approve: false, "captcha failed");
            if (!declined) LogHelper.Info($"Join request in {chatId} left for the admins: captcha failed");
            await ShowAsync(message, Methods.GetLocaleString(lang, declined ? "captchaDeclined" : "captchaLeft"));
        }

        /// <summary>
        /// Approves or declines, waiting out a 429 (the moderation lane answers it at once). False when Telegram refused:
        /// an admin was faster, they took the request back, or the bot lost the right.
        /// </summary>
        private static async Task<bool> AnswerAsync(long chatId, long userId, bool approve, string why)
        {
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
                    return false;
                }
            }
        }

        private static async Task ShowAsync(Message message, string text, InlineKeyboardMarkup buttons = null)
        {
            if (message == null) return;
            try
            {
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
