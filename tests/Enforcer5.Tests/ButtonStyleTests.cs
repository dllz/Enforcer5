using System.Collections.Generic;
using System.Linq;
using Enforcer5.Helpers;
using Enforcer5.Models;
using Enforcer5.Raids;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5.Tests
{
    /// <summary>The button colours (Daniel, 2026-12-21 and 2026-12-23): green main switch or positive, blue forward, red removes people, the rest plain.</summary>
    [TestClass]
    public class ButtonStyleTests
    {
        [TestMethod]
        public void On_IsGreen_Off_IsPlain()
        {
            Assert.AreEqual(KeyboardButtonStyle.Success, ButtonStyles.On(true));
            Assert.IsNull(ButtonStyles.On(false));
        }

        [TestMethod]
        public void Actions_ThatRemovePeople_AreRed_OthersPlain()
        {
            foreach (var removes in new[] { "kick", "ban", "tempban" })
                Assert.AreEqual(KeyboardButtonStyle.Danger, ButtonStyles.Action(removes), removes);
            foreach (var other in new[] { "warn", "mute", "report", "delete" })
                Assert.IsNull(ButtonStyles.Action(other), other);
            Assert.IsNull(ButtonStyles.Action(null));
            Assert.IsNull(ButtonStyles.Action("off"));
        }

        [TestMethod]
        public void Raid_OnlyLockAndBanStandOut_EndAndReleaseAreGreen()
        {
            Assert.AreEqual(KeyboardButtonStyle.Primary, RaidGuard.ButtonStyle("lock"));
            Assert.AreEqual(KeyboardButtonStyle.Danger, RaidGuard.ButtonStyle("ban"));
            Assert.AreEqual(KeyboardButtonStyle.Success, RaidGuard.ButtonStyle("end"));
            Assert.AreEqual(KeyboardButtonStyle.Success, RaidGuard.ButtonStyle("release"));
            Assert.IsNull(RaidGuard.ButtonStyle("mute"));
            Assert.IsNull(RaidGuard.ButtonStyle("ignore"));
        }

        [TestMethod]
        public void TheStyle_ReachesTelegramsButton_InEveryLayout()
        {
            var menu = new Menu(2, new List<InlineButton>
            {
                new("on", "a") { Style = ButtonStyles.Positive },
                new("plain", "b"),
                new("link", url: "https://t.me/x") { Style = ButtonStyles.Forward }
            });
            foreach (var markup in new[] { Key.CreateMarkupFromMenu(menu), Key.CreateMarkupFromMenus(menu) })
            {
                var buttons = markup.InlineKeyboard.SelectMany(r => r).ToArray();
                CollectionAssert.AreEqual(new KeyboardButtonStyle?[] { KeyboardButtonStyle.Success, null, KeyboardButtonStyle.Primary },
                    buttons.Select(b => b.Style).ToArray());
            }
        }
    }
}
