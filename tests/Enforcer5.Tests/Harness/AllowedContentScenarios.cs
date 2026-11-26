using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Enforcer5.Detection;
using Enforcer5.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// What a False report teaches about content (Daniel, 2026-11-26): the same text or file no longer sets the content signs
    /// off in that group, for anyone; a file marked fine for NSFW in two groups is fine everywhere; a file the bot deleted
    /// as banned media is no longer banned there. Needs the test database.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [TestCategory("Detection")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class AllowedContentScenarios
    {
        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        private static Task Setup(HarnessChat chat, string sign) =>
            chat.ChangeSettingsAsync(p => p with
            {
                Engine = p.Engine with
                {
                    ObserveUntil = chat.Clock.GetUtcNow().AddMinutes(-1),
                    Signs = new Dictionary<string, SignPolicy>(p.Engine.Signs) { [sign] = new SignPolicy(true, "report", 1, Report: true) }
                }
            });

        private static async Task FalseReport(HarnessChat chat, HarnessUser admin)
        {
            var report = chat.Telegram.SentMessages.Last(m => m.Chat.Id == admin.Id && m.Text?.StartsWith("🛡") == true);
            var data = report.ReplyMarkup.InlineKeyboard.SelectMany(r => r).Single(b => b.CallbackData?.EndsWith(":fine") == true).CallbackData;
            await chat.PressDataAsync(admin, report, data);
            await chat.SettleAsync();
            await HistoryWriter.FlushAsync();
        }

        private static async Task<DetectionOutcome> Hit(HarnessChat chat, HarnessUser user, Message message, string sign)
        {
            var outcome = await DetectionEngine.HitAsync(chat.ChatId, user.Id, message, new SignHit(sign));
            await chat.SettleAsync();
            return outcome;
        }

        [TestMethod]
        public async Task AFalseReport_AllowsTheSameText_ForEveryoneInTheGroup()
        {
            await using var chat = await HarnessChat.StartAsync();
            var sign = SignCatalog.SameAsNewcomers.Name;
            await Setup(chat, sign);
            var admin = chat.Add("Admin", MemberState.Administrator);
            var first = chat.Add("First");
            var posted = await chat.SendAsync(first, "Hello everyone, glad to be here!");
            Assert.IsNotNull(await Hit(chat, first, posted, sign));

            await FalseReport(chat, admin);

            var second = chat.Add("Second");
            Assert.IsNull(await Hit(chat, second, await chat.SendAsync(second, "Hello everyone, glad to be here!"), sign), "the same text is fine here");
            Assert.IsNotNull(await Hit(chat, second, await chat.SendAsync(second, "Buy cheap followers now"), sign), "another text is not");

            await chat.CrashAndRestartAsync();
            var third = chat.Add("Third");
            Assert.IsNull(await Hit(chat, third, await chat.SendAsync(third, "Hello everyone, glad to be here!"), sign), "also after a restart");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task AFileFineForNsfw_InTwoGroups_IsFineEverywhere()
        {
            await using var chat = await HarnessChat.StartAsync();
            var sign = SignCatalog.ImageNsfw.Name;
            var second = chat.Group(-1004440001);
            var third = chat.Group(-1004440002);
            foreach (var group in new[] { chat, second, third })
                await group.ChangeSettingsAsync(p => p with
                {
                    Engine = p.Engine with
                    {
                        ObserveUntil = chat.Clock.GetUtcNow().AddMinutes(-1),
                        Signs = new Dictionary<string, SignPolicy>(p.Engine.Signs) { [sign] = new SignPolicy(true, "report", 3, Report: true) }
                    }
                });

            async Task<HarnessUser> FlagAndFine(HarnessChat group, string name)
            {
                var admin = group.Add($"{name} admin", MemberState.Administrator);
                var member = group.Add(name);
                var photo = await group.PostAsync(group.Photo(member, uniqueId: "swimsuit"));
                Assert.IsNotNull(await Hit(group, member, photo, sign));
                await FalseReport(group, admin);
                return member;
            }

            await FlagAndFine(chat, "One");
            var other = third.Add("Elsewhere");
            Assert.IsNotNull(await Hit(third, other, await third.PostAsync(third.Photo(other, uniqueId: "swimsuit")), sign),
                "fine in one group only");
            await FlagAndFine(second, "Two");
            var again = chat.Add("Again");
            Assert.IsNull(await Hit(chat, again, await chat.PostAsync(chat.Photo(again, uniqueId: "swimsuit")), sign), "fine where it was marked");
            var anyone = third.Add("Anyone");
            Assert.IsNull(await Hit(third, anyone, await third.PostAsync(third.Photo(anyone, uniqueId: "swimsuit")), sign), "fine everywhere now");
            Assert.IsNotNull(await Hit(third, anyone, await third.PostAsync(third.Photo(anyone, uniqueId: "other")), sign), "another file is not");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task AFalseReport_OnBannedMedia_LiftsTheFilesBan()
        {
            await using var chat = await HarnessChat.StartAsync();
            await chat.ChangeSettingsAsync(p => p with { Engine = p.Engine with { ObserveUntil = chat.Clock.GetUtcNow().AddMinutes(-1) } });
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            BannedMedia.Add(chat.ChatId, "meme", "photo", admin.Id, "command");
            await HistoryWriter.FlushAsync();
            await chat.PostAsync(chat.Photo(member, uniqueId: "meme"));
            await chat.SettleAsync();
            Assert.AreEqual(true, BannedMedia.Contains(chat.ChatId, "meme"));

            await FalseReport(chat, admin);

            Assert.AreEqual(false, BannedMedia.Contains(chat.ChatId, "meme"));
            AssertNoErrors(chat);
        }
    }
}
