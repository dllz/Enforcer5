using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Enforcer5.Detection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// Detection's pilot (Daniel, 2026-11-02): it works only in groups Daniel is in. Elsewhere the new signs are not
    /// looked for and nothing is reported or recorded, while the old checks and the filters work as before.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [TestCategory("Detection")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class DetectionPilotScenarios
    {
        [TestCleanup]
        public void Cleanup() => DetectionPilot.ResetForTests();

        private static async Task<HarnessChat> StartAsync()
        {
            var chat = await HarnessChat.StartAsync();
            DetectionPilot.ResetForTests(everywhere: false);
            // Live at once, so a sign would act and report.
            await chat.ChangeSettingsAsync(p => p with
            {
                Engine = p.Engine with { ObserveUntil = chat.Clock.GetUtcNow().AddMinutes(-1) },
                Filters = p.Filters.WithPreset("invite_link", "delete"),
                TextLength = new LengthSettings(true, 100, 50, "kick")
            });
            return chat;
        }

        private static async Task<string[]> SignsAsync(HarnessChat chat)
        {
            await DetectionRecorder.FlushAsync();
            await chat.SettleAsync();
            await using var connection = await chat.Database.OpenConnectionAsync();
            return (await connection.QueryAsync<string>("SELECT sign FROM detections ORDER BY detection_id")).ToArray();
        }

        private static bool Reported(HarnessChat chat, HarnessUser admin) =>
            chat.Telegram.SentMessages.Any(m => m.Chat.Id == admin.Id && m.Text?.StartsWith("🛡") == true);

        [TestMethod]
        public async Task WithoutDaniel_NoSignIsLookedFor_ButTheOldChecksAndFiltersWork()
        {
            await using var chat = await StartAsync();
            var admin = chat.Add("Boss", MemberState.Administrator, lastName: "Person");
            var copy = chat.Add("Воss", lastName: "Person"); // Cyrillic В and о
            var spammer = chat.Add("Spammer");
            var talker = chat.Add("Talker");

            await chat.JoinAsync(copy);
            await chat.SendAsync(spammer, "come and join our club at t.me/+cheapfollowers today");
            await chat.SendAsync(talker, new string('a', 150));

            Assert.IsFalse(Reported(chat, admin), "no Detection report");
            CollectionAssert.DoesNotContain(await SignsAsync(chat), "name_impersonation");
            Assert.AreEqual(0, chat.Telegram.MessagesFrom(chat.ChatId, spammer.Id).Count, "the filter still deletes");
            Assert.AreEqual(MemberState.Left, chat.Telegram.GetMember(chat.ChatId, talker.Id), "the length check still kicks");
            Assert.AreEqual(0, chat.Errors.Count, string.Join("\n", chat.Errors));
        }

        [TestMethod]
        public async Task WithDaniel_DetectionWorks_FromTheMomentHeJoins()
        {
            await using var chat = await StartAsync();
            var admin = chat.Add("Boss", MemberState.Administrator, lastName: "Person");
            var first = chat.Add("Воss", lastName: "Person");
            var second = chat.Add("Bоss", lastName: "Person");
            await chat.JoinAsync(first);
            Assert.IsFalse(Reported(chat, admin));

            var daniel = chat.Add("Daniel", MemberState.Left, id: DetectionPilot.Owner);
            chat.Deliver(chat.MemberJoined(daniel));
            await chat.SettleAsync();
            await chat.JoinAsync(second);

            Assert.IsTrue(Reported(chat, admin), "a report once Daniel is in the group");
            CollectionAssert.Contains(await SignsAsync(chat), "name_impersonation");
            Assert.IsTrue(DetectionPilot.Includes(chat.ChatId));
        }

        [TestMethod]
        public async Task AllowDetection_KeepsItWithoutDaniel_AfterARestart_UntilTakenAway()
        {
            await using var chat = await HarnessChat.StartAsync();
            DetectionPilot.ResetForTests(everywhere: false);
            var admin = chat.Add("Boss", MemberState.Administrator, lastName: "Person");
            var member = chat.Add("Member");
            var dev = chat.Add("Dev", id: Enforcer5.Models.Constants.Devs[0]);
            chat.Telegram.SetMember(chat.ChatId, DetectionPilot.Owner, MemberState.Left);
            await chat.SendAsync(member, $"/allowdetection {chat.ChatId}");
            Assert.IsFalse(await DetectionPilot.IncludesAsync(chat.ChatId), "devs only");

            await chat.SendAsync(dev, "/allowdetection");
            StringAssert.Contains(chat.LastBotMessage.Text, "group's id");
            await chat.SendAsync(dev, $"/allowdetection {chat.ChatId}");
            StringAssert.Contains(chat.LastBotMessage.Text, "on for good");
            Assert.IsFalse(chat.LastBotMessage.Text.Contains("not an admin"));
            var engine = DetectionSettings.For(chat.ChatId).Engine;
            Assert.IsFalse(engine.Observing(chat.Clock.GetUtcNow()), "live at once");
            Assert.IsTrue(engine.For("image_nsfw").Enabled && engine.For("profile_nsfw").Enabled);
            Assert.AreEqual((AiModes.Live, AiModes.Live), (engine.AiText, engine.AiImage));

            await chat.CrashAndRestartAsync();
            DetectionPilot.ResetForTests(everywhere: false);
            await Enforcer5.Helpers.Roles.LoadAsync();
            Assert.IsTrue(DetectionPilot.Includes(chat.ChatId));
            Assert.AreEqual(AiModes.Live, DetectionSettings.For(chat.ChatId).Engine.AiText);
            await chat.JoinAsync(chat.Add("Воss", lastName: "Person"));
            Assert.IsTrue(Reported(chat, admin), "it works without Daniel");
            await chat.SendAsync(dev, "/detectiongroups");
            StringAssert.Contains(chat.LastBotMessage.Text, chat.ChatId.ToString());

            await chat.AdvanceAsync(System.TimeSpan.FromMinutes(1));
            await chat.SendAsync(dev, $"/disallowdetection {chat.ChatId}");
            Assert.IsFalse(await DetectionPilot.IncludesAsync(chat.ChatId));
            Assert.IsTrue(DetectionSettings.For(chat.ChatId).Engine.For("image_nsfw").Enabled, "the settings are kept");

            await chat.SendAsync(dev, "/allowdetection -1007778889990");
            chat.Telegram.SetBotMember(-1007778889991);
            await chat.SendAsync(dev, "/allowdetection -1007778889991");
            StringAssert.Contains(chat.LastBotMessage.Text, "not an admin");
            Assert.AreEqual(0, chat.Errors.Count, string.Join("\n", chat.Errors));
        }

        [TestMethod]
        public async Task AGroupDanielIsAlreadyIn_IsAskedOnce_AndIncluded()
        {
            await using var chat = await StartAsync();
            chat.Add("Daniel", MemberState.Member, id: DetectionPilot.Owner);

            Assert.IsTrue(await DetectionPilot.IncludesAsync(chat.ChatId));
            var asked = chat.Telegram.Accepted.Count(c => c.Method == "getChatMember" && c.UserId == DetectionPilot.Owner);
            Assert.IsTrue(await DetectionPilot.IncludesAsync(chat.ChatId));
            Assert.AreEqual(asked, chat.Telegram.Accepted.Count(c => c.Method == "getChatMember" && c.UserId == DetectionPilot.Owner),
                "believed, not asked again");
        }
    }
}
