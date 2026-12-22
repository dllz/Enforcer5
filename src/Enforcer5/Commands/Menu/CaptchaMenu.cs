using System;
using System.Linq;
using System.Xml.Linq;
using Enforcer5.Attributes;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Enforcer5.Joins;
using Enforcer5.Models;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5
{
    public static partial class Commands
    {
        /// <summary>The games limits the menu goes through; 0 is off.</summary>
        internal static readonly int[] CaptchaSkipSteps = { 0, 10, 25, 50, 100, 250, 500 };
        internal static readonly int[] CaptchaLowSteps = { 0, 1, 5, 10, 25 };

        /// <summary>The join captcha's screen (Daniel, 2026-12-22; <see cref="JoinRequests"/>).</summary>
        internal static InlineKeyboardMarkup GenCaptchaMenu(long chatId, XDocument lang)
        {
            var config = GroupConfigs.For(chatId);
            var captcha = config.Captcha;
            var menu = new Menu(2);
            void Row(string label, string info, string value, KeyboardButtonStyle? style, string what)
            {
                menu.Buttons.Add(MenuInfo.Label(Methods.GetLocaleString(lang, label), chatId, info, what));
                menu.Buttons.Add(new InlineButton(value, $"captchaset:{chatId}:{what}") { Style = style });
            }
            string OnOff(bool on) => Methods.GetLocaleString(lang, on ? "on" : "off");
            string Type(string type) => Methods.GetLocaleString(lang, $"captchaType_{CaptchaTypes.Usable(type, config)}");
            string Games(int games) => games == 0 ? OnOff(false) : games.ToString();
            Row("joinCaptchaButton", "captchaOn", OnOff(captcha.Enabled), ButtonStyles.On(captcha.Enabled), "on");
            if (captcha.Enabled)
            {
                Row("captchaTypeButton", "captchaType", Type(captcha.Type), null, "type");
                Row("captchaSkipButton", "captchaGames", Games(captcha.SkipGames), null, "skip");
                Row("captchaLowGamesButton", "captchaGames", Games(captcha.LowGames), null, "low");
                if (captcha.LowGames > 0) Row("captchaLowTypeButton", "captchaType", Type(captcha.LowType), null, "lowtype");
                if (!string.IsNullOrWhiteSpace(config.Text(ContentKind.Rules)))
                    Row("captchaRulesButton", "captchaRules", OnOff(captcha.ShowRules), ButtonStyles.On(captcha.ShowRules), "rules");
                if (CaptchaTypes.Quiz == captcha.Type || captcha.LowGames > 0 && CaptchaTypes.Quiz == captcha.LowType || captcha.Questions.Count > 0)
                {
                    menu.Buttons.Add(MenuInfo.Label(Methods.GetLocaleString(lang, "captchaQuestionsButton"), chatId, "captchaQuestions"));
                    menu.Buttons.Add(new InlineButton($"{captcha.Questions.Count} / {CaptchaQuestion.MaxQuestions}", $"captchaquestions:{chatId}"));
                }
                Row("captchaFailButton", "captchaFail", Methods.GetLocaleString(lang, captcha.FailDeclines ? "captchaFail_decline" : "captchaFail_leave"),
                    captcha.FailDeclines ? ButtonStyles.Removes : null, "fail");
            }
            var back = new Menu(1);
            back.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "captchaGuideButton"), $"captchaguide:{chatId}") { Style = ButtonStyles.Forward });
            back.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "captchaCheckButton"), $"captchalink:{chatId}:check"));
            back.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "captchaMakeButton"), $"captchalink:{chatId}:make"));
            back.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "backButton"), $"back:{chatId}"));
            return Key.CreateMarkupFromMenus(menu, back);
        }

        private static readonly TimeSpan QuestionWait = TimeSpan.FromMinutes(15);

        /// <summary>The group an admin is writing a captcha question for, in private where members do not see the answers.</summary>
        internal static string QuestionKey(long userId) => $"captchaquestion:{BanHistory.Edition}:{userId}";

        /// <summary>The group an admin was asked an invite link for, to check it.</summary>
        internal static string LinkKey(long userId) => $"captchalink:{BanHistory.Edition}:{userId}";

        internal static void AwaitCaptchaLink(long userId, long chatId)
        {
            Redis.db.KeyDeleteAsync(QuestionKey(userId)).GetAwaiter().GetResult(); // one thing asked for at a time
            Redis.db.StringSetAsync(LinkKey(userId), chatId, QuestionWait, StackExchange.Redis.When.Always).GetAwaiter().GetResult();
        }

        /// <summary>A private text that is not a command: the link to check, when the menu asked this admin for one.</summary>
        internal static void CaptchaLinkTyped(Message message)
        {
            var userId = message.From.Id;
            if (!Redis.db.StringGetAsync(LinkKey(userId)).GetAwaiter().GetResult().TryParse(out long chatId)) return;
            if (!Methods.IsGroupAdmin(userId, chatId)) return;
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            var code = JoinSetup.CodeOf(message.Text);
            if (code == null)
            {
                Bot.Send(Methods.GetLocaleString(lang, "captchaLinkAsk"), userId);
                return;
            }
            Redis.db.KeyDeleteAsync(LinkKey(userId)).GetAwaiter().GetResult();
            var kind = JoinSetup.KindAsync(code, JoinSetup.UsedAsync(chatId).GetAwaiter().GetResult()).GetAwaiter().GetResult();
            Bot.Send(JoinSetup.Describe(kind, lang), userId);
        }

        internal static string CaptchaMenuText(long chatId, XDocument lang)
        {
            var status = JoinSetup.StatusAsync(chatId, lang).GetAwaiter().GetResult();
            var text = Methods.GetLocaleString(lang, "joinCaptchaMenu");
            return status.Length == 0 ? text : $"{text}\n\n{status}";
        }

        /// <summary>How to set the group up, for the kind of group it is (both when Telegram does not say).</summary>
        internal static string CaptchaGuideText(long chatId, XDocument lang)
        {
            var details = ChatDetails.GetAsync(chatId).GetAwaiter().GetResult();
            var parts = new System.Collections.Generic.List<string> { Methods.GetLocaleString(lang, "captchaGuide") };
            if (details?.Username != null || details == null) parts.Add(Methods.GetLocaleString(lang, "captchaGuidePublic"));
            if (details?.Username == null) parts.Add(Methods.GetLocaleString(lang, "captchaGuidePrivate"));
            parts.Add(Methods.GetLocaleString(lang, "captchaGuideTest"));
            return string.Join("\n\n", parts);
        }

        internal static void AwaitCaptchaQuestion(long userId, long chatId) =>
            Redis.db.StringSetAsync(QuestionKey(userId), chatId, QuestionWait, StackExchange.Redis.When.Always).GetAwaiter().GetResult();

        /// <summary>A private text that is not a command: the question, when the menu asked this admin for one.</summary>
        internal static void CaptchaQuestionTyped(Message message)
        {
            var userId = message.From.Id;
            if (!Redis.db.StringGetAsync(QuestionKey(userId)).GetAwaiter().GetResult().TryParse(out long chatId)) return;
            if (!Methods.IsGroupAdmin(userId, chatId)) return;
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            var question = CaptchaQuestion.Parse(message.Text);
            if (question == null)
            {
                Bot.Send(Methods.GetLocaleString(lang, "captchaQuestionBad"), userId);
                return;
            }
            Redis.db.KeyDeleteAsync(QuestionKey(userId)).GetAwaiter().GetResult();
            var captcha = GroupConfigs.For(chatId).Captcha;
            if (captcha.Questions.Count < CaptchaQuestion.MaxQuestions &&
                !GroupConfigs.TryChange(chatId, ConfigChange.SetCaptcha(captcha with { Questions = captcha.Questions.Add(question) })))
            {
                Bot.Send(Methods.GetLocaleString(lang, "failed"), userId);
                return;
            }
            Bot.Send(CaptchaQuestionsText(chatId, lang), userId, GenCaptchaQuestionsMenu(chatId, lang));
        }

        /// <summary>The group's questions with their answers, the right one marked.</summary>
        internal static string CaptchaQuestionsText(long chatId, XDocument lang) =>
            string.Join("\n\n", new[] { Methods.GetLocaleString(lang, "captchaQuestionsMenu") }.Concat(
                GroupConfigs.For(chatId).Captcha.Questions.Select((q, i) =>
                    $"{i + 1}. <b>{q.Question.FormatHTML()}</b>\n" + string.Join("\n", q.Answers.Select((a, n) => $"{(n == 0 ? "✅" : "▫️")} {a.FormatHTML()}")))));

        internal static InlineKeyboardMarkup GenCaptchaQuestionsMenu(long chatId, XDocument lang)
        {
            var questions = GroupConfigs.For(chatId).Captcha.Questions;
            var remove = new Menu(5);
            for (var i = 0; i < questions.Count; i++)
                remove.Buttons.Add(new InlineButton($"🗑 {i + 1}", $"captchaquestions:{chatId}:del:{i}:{questions.Count}") { Style = ButtonStyles.Removes });
            var rest = new Menu(1);
            if (questions.Count < CaptchaQuestion.MaxQuestions)
                rest.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "captchaQuestionAdd"), $"captchaquestions:{chatId}:add") { Style = ButtonStyles.Forward });
            rest.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "backButton"), $"captchamenu:{chatId}"));
            return questions.Count == 0 ? Key.CreateMarkupFromMenu(rest) : Key.CreateMarkupFromMenus(remove, rest);
        }
    }

    public static partial class CallBacks
    {
        [Callback(Trigger = "captchamenu", GroupAdminOnly = true)]
        public static void CaptchaMenu(CallbackQuery call, string[] args)
        {
            var chatId = long.Parse(args[1]);
            // Opened, perhaps after changing something in Telegram: as it is now, not as remembered.
            try
            {
                ChatDetails.Remember(Bot.Api.GetChat(chatId).GetAwaiter().GetResult());
            }
            catch (Exception e)
            {
                if (!TelegramErrors.IsExpected(e)) ErrorReporter.Report(e, "Reading the group for the captcha menu");
            }
            RedrawCaptchaMenu(call, chatId, Methods.GetGroupLanguage(chatId).Doc);
        }

        [Callback(Trigger = "captchaset", GroupAdminOnly = true)]
        public static void CaptchaSet(CallbackQuery call, string[] args)
        {
            if (args.Length < 3) return;
            var chatId = long.Parse(args[1]);
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            var config = GroupConfigs.For(chatId);
            var captcha = config.Captcha;
            static int Step(int[] steps, int now) => steps.FirstOrDefault(s => s > now, steps[0]);
            var changed = args[2] switch
            {
                "on" => captcha with { Enabled = !captcha.Enabled },
                "type" => captcha with { Type = CaptchaTypes.Next(captcha.Type, config) },
                "lowtype" => captcha with { LowType = CaptchaTypes.Next(captcha.LowType, config) },
                "skip" => captcha with { SkipGames = Step(Commands.CaptchaSkipSteps, captcha.SkipGames) },
                "low" => captcha with { LowGames = Step(Commands.CaptchaLowSteps, captcha.LowGames) },
                "rules" => captcha with { ShowRules = !captcha.ShowRules },
                "fail" => captcha with { FailDeclines = !captcha.FailDeclines },
                _ => null
            };
            if (changed == null) return;
            if (!GroupConfigs.TryChange(chatId, ConfigChange.SetCaptcha(changed)))
            {
                Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "failed")).Forget();
                return;
            }
            RedrawCaptchaMenu(call, chatId, lang);
            Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "settingChanged")).Forget();
        }

        /// <summary>The admins' own questions: listed, one removed (:del:{number}:{count shown}), or a new one asked for (:add).</summary>
        [Callback(Trigger = "captchaquestions", GroupAdminOnly = true)]
        public static void CaptchaQuestions(CallbackQuery call, string[] args)
        {
            var chatId = long.Parse(args[1]);
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            if (args.Length == 3 && args[2] == "add")
            {
                Redis.db.KeyDeleteAsync(Commands.LinkKey(call.From.Id)).GetAwaiter().GetResult();
                Commands.AwaitCaptchaQuestion(call.From.Id, chatId);
                Bot.Api.AnswerCallbackQuery(call.Id).Forget();
                Bot.Send(Methods.GetLocaleString(lang, "captchaQuestionAsk"), call.From.Id);
                return;
            }
            var captcha = GroupConfigs.For(chatId).Captcha;
            // Only as listed on the menu they pressed: after another removal the numbers mean other questions.
            if (args.Length == 5 && args[2] == "del" && int.TryParse(args[3], out var index) && args[4] == captcha.Questions.Count.ToString() &&
                index >= 0 && index < captcha.Questions.Count &&
                !GroupConfigs.TryChange(chatId, ConfigChange.SetCaptcha(captcha with { Questions = captcha.Questions.RemoveAt(index) })))
            {
                Bot.Api.AnswerCallbackQuery(call.Id, Methods.GetLocaleString(lang, "failed")).Forget();
                return;
            }
            Bot.Api.EditMessageText(call.From.Id, call.Message.MessageId, Commands.CaptchaQuestionsText(chatId, lang), ParseMode.Html,
                replyMarkup: Commands.GenCaptchaQuestionsMenu(chatId, lang)).Forget();
        }

        private static void RedrawCaptchaMenu(CallbackQuery call, long chatId, XDocument lang) =>
            Bot.Api.EditMessageText(call.From.Id, call.Message.MessageId, Commands.CaptchaMenuText(chatId, lang), ParseMode.Html,
                linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true },
                replyMarkup: Commands.GenCaptchaMenu(chatId, lang)).Forget();

        [Callback(Trigger = "captchaguide", GroupAdminOnly = true)]
        public static void CaptchaGuide(CallbackQuery call, string[] args)
        {
            var chatId = long.Parse(args[1]);
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            var back = new Menu(1);
            back.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "backButton"), $"captchamenu:{chatId}"));
            Bot.Api.EditMessageText(call.From.Id, call.Message.MessageId, Commands.CaptchaGuideText(chatId, lang), ParseMode.Html,
                replyMarkup: Key.CreateMarkupFromMenu(back)).Forget();
        }

        /// <summary>Asks for a link to check, or makes one that asks (nothing else about the group's links changes).</summary>
        [Callback(Trigger = "captchalink", GroupAdminOnly = true)]
        public static void CaptchaLink(CallbackQuery call, string[] args)
        {
            if (args.Length < 3) return;
            var chatId = long.Parse(args[1]);
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            Bot.Api.AnswerCallbackQuery(call.Id).Forget();
            if (args[2] == "check")
            {
                Commands.AwaitCaptchaLink(call.From.Id, chatId);
                Bot.Send(Methods.GetLocaleString(lang, "captchaLinkAsk"), call.From.Id);
            }
            else if (args[2] == "make")
            {
                var link = JoinSetup.MakeLinkAsync(chatId).GetAwaiter().GetResult();
                Bot.Send(link == null ? Methods.GetLocaleString(lang, "captchaSetupNoInvite")
                    : $"{Methods.GetLocaleString(lang, "captchaLinkMade")}\n{link}", call.From.Id);
            }
        }

        /// <summary>Someone asking to join answers their captcha (not an admin's button).</summary>
        [Callback(Trigger = "joincaptcha")]
        public static void JoinCaptcha(CallbackQuery call, string[] args)
        {
            if (args.Length < 4 || !long.TryParse(args[1], out var chatId) || !int.TryParse(args[3], out var choice)) return;
            Bot.Api.AnswerCallbackQuery(call.Id).Forget();
            JoinRequests.OnPressAsync(call, chatId, args[2], choice).GetAwaiter().GetResult();
        }
    }
}
