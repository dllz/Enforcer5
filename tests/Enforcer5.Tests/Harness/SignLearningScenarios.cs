using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Enforcer5.Data;
using Enforcer5.Detection;
using Enforcer5.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// Signs the admins keep marking as false reports step down one level a night, with Undo (Daniel, 2026-11-26); late edits
    /// by established members are only scored by default. Needs the test database for the scenarios.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [TestCategory("Detection")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class SignLearningScenarios
    {
        private static readonly SignDefinition Noisy = SignCatalog.AddForTests("test_noisy", 1, "mute", report: true);

        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        private static Message[] Learned(HarnessChat chat, HarnessUser admin) =>
            chat.Telegram.SentMessages.Where(m => m.Chat.Id == admin.Id && m.Text?.StartsWith("🧠") == true).ToArray();

        private static async Task<SignPolicy> Policy(HarnessChat chat, string sign) =>
            (await new PostgresDetectionSettingsRepository(() => chat.Database).LoadAsync(chat.ChatId)).Engine.For(sign);

        private static Task GoLive(HarnessChat chat) =>
            chat.ChangeSettingsAsync(p => p with { Engine = p.Engine with { ObserveUntil = chat.Clock.GetUtcNow().AddMinutes(-1) } });

        /// <summary><paramref name="fine"/> members the sign acted on marked fine on its report, <paramref name="bad"/> banned from it.</summary>
        private static async Task Decide(HarnessChat chat, HarnessUser admin, int fine, int bad)
        {
            for (var i = 0; i < fine + bad; i++)
            {
                var member = chat.Add($"Member{chat.Telegram.NextMessageId()}");
                var message = await chat.SendAsync(member, "hi " + i);
                var outcome = await DetectionEngine.HitAsync(chat.ChatId, member.Id, message, new SignHit(Noisy.Name));
                Assert.IsNotNull(outcome, $"hit {i}");
                Assert.IsTrue(outcome.Reported, $"reported {i}: {outcome}");
                await chat.AdvanceAsync(TimeSpan.FromSeconds(10)); // reports to one admin are paced
                var reports = chat.Telegram.SentMessages.Where(m => m.Chat.Id == admin.Id && m.Text?.StartsWith("🛡") == true).ToList();
                Assert.AreEqual(i + 1, reports.Count, "one report per member");
                var report = reports.Last();
                var decision = i < fine ? "fine" : "ban";
                var data = report.ReplyMarkup.InlineKeyboard.SelectMany(r => r).Single(b => b.CallbackData?.EndsWith($":{decision}") == true).CallbackData;
                await chat.PressDataAsync(admin, report, data);
                await chat.SettleAsync();
            }
            await HistoryWriter.FlushAsync();
            await DetectionRecorder.FlushAsync();
        }

        private static async Task Night(HarnessChat chat)
        {
            await TrustLearning.NightlyAsync(anyHour: true);
            await chat.SettleAsync();
        }

        [TestMethod]
        public void StepDown_GoesOneLevelAtATime_AndStopsAtScoring()
        {
            var acting = new SignPolicy(true, "ban", 3, Delete: true, Report: true);
            var deleting = SignLearning.StepDown(acting);
            Assert.AreEqual((2, "report", true, true), (SignLearning.Level(deleting), deleting.Action, deleting.Delete, deleting.Report));
            var reporting = SignLearning.StepDown(deleting);
            Assert.AreEqual((1, false), (SignLearning.Level(reporting), reporting.Delete));
            var scoring = SignLearning.StepDown(reporting);
            Assert.AreEqual((0, "score", false), (SignLearning.Level(scoring), scoring.Action, scoring.Report));
            Assert.IsNull(SignLearning.StepDown(scoring));
            Assert.IsNull(SignLearning.StepDown(SignPolicy.Off));
            Assert.AreEqual(1, SignLearning.Level(SignLearning.StepDown(new SignPolicy(true, "mute", 1, Report: true))));
        }

        [TestMethod]
        public void MostlyFalse_NeedsFiveFalseReports_AndFewConfirmations()
        {
            Assert.IsFalse(SignLearning.MostlyFalse(4, 0));
            Assert.IsTrue(SignLearning.MostlyFalse(5, 0));
            Assert.IsTrue(SignLearning.MostlyFalse(5, 2));
            Assert.IsFalse(SignLearning.MostlyFalse(5, 3));
            Assert.IsFalse(SignLearning.Learnable("filter:arabic"));
            Assert.IsTrue(SignLearning.Learnable(SignCatalog.EditLate.Name));
        }

        [TestMethod]
        public async Task ASignMostlyMarkedFalse_StepsDown_TellsTheAdmins_AndUndoPutsItBack()
        {
            await using var chat = await HarnessChat.StartAsync();
            await GoLive(chat);
            var admin = chat.Add("Admin", MemberState.Administrator);
            await Decide(chat, admin, fine: 5, bad: 1);

            await Night(chat);

            var lowered = await Policy(chat, Noisy.Name);
            Assert.AreEqual(("report", 1), (lowered.Action, SignLearning.Level(lowered)), "mute → report");
            var notice = Learned(chat, admin).Single();
            StringAssert.Contains(notice.Text, "test_noisy");
            StringAssert.Contains(notice.Text, "5 reports");

            // The next night needs new false reports: the old ones were counted.
            await chat.AdvanceAsync(TimeSpan.FromDays(1));
            await Night(chat);
            Assert.AreEqual(1, SignLearning.Level(await Policy(chat, Noisy.Name)));

            await chat.PressAsync(admin, notice, $"{TrustLearning.Trigger}:");
            Assert.AreEqual("mute", (await Policy(chat, Noisy.Name)).Action, "Undo is the first button");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ASignAdminsConfirm_IsLeftAlone()
        {
            await using var chat = await HarnessChat.StartAsync();
            await GoLive(chat);
            var admin = chat.Add("Admin", MemberState.Administrator);
            await Decide(chat, admin, fine: 5, bad: 3);

            await Night(chat);

            Assert.AreEqual("mute", (await Policy(chat, Noisy.Name)).Action);
            Assert.AreEqual(0, Learned(chat, admin).Length);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task LateEdits_ByEstablishedMembers_AreOnlyScoredByDefault_AndTheMenuCanReportThemAgain()
        {
            await using var chat = await HarnessChat.StartAsync();
            await GoLive(chat);
            var admin = chat.Add("Admin", MemberState.Administrator);
            var regular = chat.Add("Regular");
            chat.Hashes[$"{chat.ChatId}:users:{regular.Id}", "msgs"] = "500";
            var newcomer = chat.Add("Newcomer");
            var sign = SignCatalog.EditLate.Name;

            var quiet = await DetectionEngine.HitAsync(chat.ChatId, regular.Id, await chat.SendAsync(regular, "a"), new SignHit(sign));
            var loud = await DetectionEngine.HitAsync(chat.ChatId, newcomer.Id, await chat.SendAsync(newcomer, "b"), new SignHit(sign));
            Assert.AreEqual((false, "score"), (quiet.Reported, quiet.Action), "established: only scored");
            Assert.AreEqual((true, true), (loud.Reported, loud.Deleted), "new: reported and deleted");

            await chat.ChangeSettingsAsync(p => p with
            {
                Engine = p.Engine with
                {
                    Signs = new Dictionary<string, SignPolicy>(p.Engine.Signs) { [sign] = p.Engine.For(sign) with { QuietEstablished = false } }
                }
            });
            var reported = await DetectionEngine.HitAsync(chat.ChatId, regular.Id, await chat.SendAsync(regular, "c"), new SignHit(sign));
            Assert.IsTrue(reported.Reported, "an admin turned reports back on");
            Assert.IsFalse((await Policy(chat, sign)).QuietEstablished, "and it is kept");
            await chat.SettleAsync();
            AssertNoErrors(chat);
        }
    }
}
