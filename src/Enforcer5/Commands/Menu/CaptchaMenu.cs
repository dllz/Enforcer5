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
                Row("captchaFailButton", "captchaFail", Methods.GetLocaleString(lang, captcha.FailDeclines ? "captchaFail_decline" : "captchaFail_leave"),
                    captcha.FailDeclines ? ButtonStyles.Removes : null, "fail");
            }
            var back = new Menu(1);
            back.Buttons.Add(new InlineButton(Methods.GetLocaleString(lang, "backButton"), $"back:{chatId}"));
            return Key.CreateMarkupFromMenus(menu, back);
        }
    }

    public static partial class CallBacks
    {
        [Callback(Trigger = "captchamenu", GroupAdminOnly = true)]
        public static void CaptchaMenu(CallbackQuery call, string[] args)
        {
            var chatId = long.Parse(args[1]);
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

        private static void RedrawCaptchaMenu(CallbackQuery call, long chatId, XDocument lang) =>
            Bot.Api.EditMessageText(call.From.Id, call.Message.MessageId, Methods.GetLocaleString(lang, "joinCaptchaMenu"), ParseMode.Html,
                replyMarkup: Commands.GenCaptchaMenu(chatId, lang)).Forget();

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
