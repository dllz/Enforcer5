using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Enforcer5.Joins;
using Enforcer5.Raids;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// People asking to join a group with the join captcha on (Joins/JoinRequests; Daniel, 2026-12-22). Needs the test
    /// database.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class JoinCaptchaScenarios
    {
        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        private static async Task<HarnessChat> StartAsync(Func<JoinCaptchaConfig, JoinCaptchaConfig> change = null)
        {
            var chat = await HarnessChat.StartAsync();
            var member = chat.Add("Regular");
            await chat.SendAsync(member, "hello"); // the group's settings are imported on its first use
            var captcha = new JoinCaptchaConfig { Enabled = true, LowType = "sum" };
            await GroupConfigs.ChangeAsync(chat.ChatId, ConfigChange.SetCaptcha(change?.Invoke(captcha) ?? captcha));
            return chat;
        }

        private static HarnessUser Stranger(HarnessChat chat) => chat.Add("Stranger", MemberState.Left);

        private static bool IsIn(HarnessChat chat, HarnessUser user) => chat.Telegram.GetMember(chat.ChatId, user.Id) == MemberState.Member;
        private static bool Waits(HarnessChat chat, HarnessUser user) => chat.Telegram.WaitsToJoin(chat.ChatId, user.Id);
        private static bool GotCaptcha(HarnessChat chat, HarnessUser user) => chat.Telegram.SentMessages.Any(m => m.Chat.Id == user.Id);

        private static async Task<JoinRequests.Open> OpenAsync(HarnessChat chat, HarnessUser user) =>
            Newtonsoft.Json.JsonConvert.DeserializeObject<JoinRequests.Open>(
                (await Redis.db.StringGetAsync(JoinRequests.OpenKey(chat.ChatId, user.Id))).ToString());

        private static async Task AnswerAsync(HarnessChat chat, HarnessUser user, bool right)
        {
            var open = await OpenAsync(chat, user);
            var choice = right ? open.Right : open.Right == 0 ? 1 : 0;
            await chat.PressAsync(user, chat.Telegram.LastMessageTo(user.Id), $"joincaptcha:{chat.ChatId}:{open.Token}:{choice}");
        }

        [TestMethod]
        public async Task Off_TheRequestIsLeftAlone()
        {
            await using var chat = await StartAsync(c => c with { Enabled = false });
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            Assert.IsTrue(Waits(chat, user));
            Assert.IsFalse(GotCaptcha(chat, user));
            AssertNoErrors(chat);
        }

        [TestMethod]
        [DataRow("button")]
        [DataRow("sum")]
        [DataRow("emoji")]
        [DataRow("quiz")]
        public async Task TheRightAnswer_LetsThemIn(string type)
        {
            await using var chat = await StartAsync(c => c with { Type = type });
            chat.Telegram.ParsesHtml = true;
            await GroupConfigs.ChangeAsync(chat.ChatId, ConfigChange.SetContent(ContentKind.Rules, "<b>Rules</b>\nBe kind\n<i>No\nspam</i>"));
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            Assert.IsTrue(Waits(chat, user), "not before they answered");
            await AnswerAsync(chat, user, right: true);
            Assert.IsTrue(IsIn(chat, user));
            var message = chat.Telegram.LastMessageTo(user.Id);
            StringAssert.Contains(message.Text, "You are in");
            Assert.IsNull(message.ReplyMarkup);
            AssertNoErrors(chat);
        }

        private static Message Typed(HarnessUser user, HarnessChat chat, string text) => new Message
        {
            Id = chat.Telegram.NextMessageId(), Chat = new Chat { Id = user.Id, Type = ChatType.Private }, From = user.ToUser(),
            Date = chat.Clock.UtcNow, Text = text
        };

        [TestMethod]
        public async Task TheImage_IsAnsweredByTypingItsCode_WithOneMoreTry()
        {
            await using var chat = await StartAsync(c => c with { Type = "image", ShowRules = true });
            await GroupConfigs.ChangeAsync(chat.ChatId, ConfigChange.SetContent(ContentKind.Rules, "Be kind"));
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            Assert.AreEqual(1, chat.Telegram.Accepted.Count(c => c.Method == "sendPhoto" && c.ChatId == user.Id));
            Assert.AreEqual("Be kind", chat.Telegram.LastMessageTo(user.Id).Text);
            await chat.PostAsync(Typed(user, chat, "hello?"));
            Assert.AreEqual(0, (await OpenAsync(chat, user)).Tries, "not a code");

            var first = await OpenAsync(chat, user);
            await chat.PostAsync(Typed(user, chat, first.Code == "11111" ? "22222" : "11111"));
            var second = await OpenAsync(chat, user);
            Assert.AreEqual(1, second.Tries);
            Assert.AreEqual(2, chat.Telegram.Accepted.Count(c => c.Method == "sendPhoto" && c.ChatId == user.Id));
            // Persian digits, with spaces.
            await chat.PostAsync(Typed(user, chat, string.Join(" ", second.Code.Select(c => (char)('\u06F0' + c - '0')))));
            Assert.IsTrue(IsIn(chat, user));
            StringAssert.Contains(chat.Telegram.LastMessageTo(user.Id).Text, "You are in");
            AssertNoErrors(chat);
        }

        [TestMethod]
        [DataRow(100)]
        [DataRow(3800)]
        public async Task TheQuiz_HidesANewWordInTheRules_ForEachTry(int length)
        {
            await using var chat = await StartAsync(c => c with { Type = "quiz" });
            await GroupConfigs.ChangeAsync(chat.ChatId, ConfigChange.SetContent(ContentKind.Rules, "Be kind\n" + new string('x', length)));
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            string Shown() => string.Join("\n", chat.Telegram.SentMessages.Where(m => m.Chat.Id == user.Id).Select(m => m.Text));
            async Task<string> Word()
            {
                var open = await OpenAsync(chat, user);
                return chat.Telegram.LastMessageTo(user.Id).ReplyMarkup.InlineKeyboard.SelectMany(r => r).ElementAt(open.Right).Text;
            }
            StringAssert.Contains(Shown(), $"The word to join is: {await Word()}");
            await AnswerAsync(chat, user, right: false);
            StringAssert.Contains(Shown(), $"The word to join is: {await Word()}");
            await AnswerAsync(chat, user, right: true);
            Assert.IsTrue(IsIn(chat, user));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task AnAdminsOwnQuestion_IsWrittenInPrivate_AskedInTheQuiz_AndRemoved()
        {
            await using var chat = await StartAsync(c => c with { Type = "quiz" });
            chat.Telegram.ParsesHtml = true;
            await GroupConfigs.ChangeAsync(chat.ChatId, ConfigChange.SetContent(ContentKind.Rules, "No links"));
            var admin = chat.Add("Admin", MemberState.Administrator);
            await chat.AdvanceAsync(TimeSpan.FromSeconds(61)); // the admin list is asked for again
            await chat.SendAsync(admin, "/menu");
            var menu = chat.Telegram.LastMessageTo(admin.Id);
            await chat.PressAsync(admin, menu, $"captchamenu:{chat.ChatId}");
            await chat.PressAsync(admin, menu, $"captchaquestions:{chat.ChatId}");
            await chat.PressAsync(admin, menu, $"captchaquestions:{chat.ChatId}:add");
            await chat.PostAsync(Typed(admin, chat, "Are links allowed?"));
            StringAssert.Contains(chat.Telegram.LastMessageTo(admin.Id).Text, "did not work");
            await chat.PostAsync(Typed(admin, chat, "Are <links> allowed?\nNo\nYes\nOnly & on Sunday"));
            GroupConfigs.ResetForTests();
            Assert.AreEqual("No", GroupConfigs.For(chat.ChatId).Captcha.Questions.Single().Answers[0]);
            await chat.PostAsync(Typed(admin, chat, "Another?\nA\nB"));
            Assert.AreEqual(1, GroupConfigs.For(chat.ChatId).Captcha.Questions.Count, "only when asked for");

            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            var shown = chat.Telegram.LastMessageTo(user.Id);
            StringAssert.Contains(shown.Text, "No links");
            StringAssert.Contains(shown.Text, "Are &lt;links&gt; allowed?");
            var open = await OpenAsync(chat, user);
            Assert.AreEqual("No", shown.ReplyMarkup.InlineKeyboard.SelectMany(r => r).ElementAt(open.Right).Text);
            await AnswerAsync(chat, user, right: true);
            Assert.IsTrue(IsIn(chat, user));

            await chat.PressAsync(admin, chat.Telegram.LastMessageTo(admin.Id), $"captchaquestions:{chat.ChatId}:del:0:1");
            Assert.AreEqual(0, GroupConfigs.For(chat.ChatId).Captcha.Questions.Count);
            AssertNoErrors(chat);
        }

        [TestMethod]
        [DataRow("Q\nA", false)]
        [DataRow("Q\nA\na", false)]
        [DataRow("Q\nA\nB\nC\nD\nE\nF\nG", false)]
        [DataRow(" Q \n\nA\n B", true)]
        public void AQuestion_NeedsTwoToSixDifferentAnswers(string text, bool good) =>
            Assert.AreEqual(good, CaptchaQuestion.Parse(text) != null);

        [TestMethod]
        public void TheQuiz_HidesAWordOfTheGroupsLanguage_AndAsksInThePersons()
        {
            static System.Xml.Linq.XDocument File(string name) =>
                System.Xml.Linq.XDocument.Load(System.IO.Path.Combine(TestEnvironment.RepoRoot, "translations", name));
            var german = File("Deutsch.xml");
            var spanish = File("Spanish.xml");
            var rules = "Sei nett\nKeine Werbung";
            var config = GroupConfig.NewGroup with { Content = GroupConfig.NewGroup.Content.Add(ContentKind.Rules, rules) };
            var captcha = CaptchaTypes.Create("quiz", config, spanish, german, new Random(1));
            StringAssert.Contains(captcha.Rules, $"Das Wort zum Beitreten ist: {captcha.Choices[captcha.Right]}");
            CollectionAssert.IsSubsetOf(captcha.Choices.ToArray(), CaptchaTypes.QuizWords(german, rules).ToArray());
            StringAssert.Contains(captcha.Ask, "Lee las reglas");
        }

        [TestMethod]
        public void TheQuiz_NeverUsesAWordOfTheRules()
        {
            if (!Program.LangaugeList.Any()) Methods.IntialiseLanguages();
            var lang = Program.LangaugeList.First(l => l.Name == "English").Doc;
            var words = CaptchaTypes.QuizWords(lang, "No TIGER pictures, no coffee.");
            Assert.IsFalse(words.Contains("tiger") || words.Contains("coffee"));
            Assert.IsTrue(words.Contains("maple"));
        }

        [TestMethod]
        public void EveryLanguage_HasPlentyOfDifferentQuizWords()
        {
            foreach (var file in System.IO.Directory.GetFiles(System.IO.Path.Combine(TestEnvironment.RepoRoot, "translations"), "*.xml")
                         .Append(TestEnvironment.EnglishXmlPath))
            {
                var doc = System.Xml.Linq.XDocument.Load(file);
                Assert.IsTrue(doc.Descendants("string").Any(s => (string)s.Attribute("key") == "captchaQuizWords"), file);
                var words = CaptchaTypes.QuizWords(doc, "");
                Assert.IsTrue(words.Count >= 95, $"{file}: {words.Count}");
                Assert.AreEqual(words.Count, words.Distinct(StringComparer.OrdinalIgnoreCase).Count(), file);
            }
        }

        [TestMethod]
        public async Task TheQuiz_WithoutRules_IsASum()
        {
            await using var chat = await StartAsync(c => c with { Type = "quiz" });
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            StringAssert.Contains(chat.Telegram.LastMessageTo(user.Id).Text, "What is");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public void EveryCaptcha_HasOneRightAnswerAmongDifferentOnes()
        {
            if (!Program.LangaugeList.Any()) Methods.IntialiseLanguages();
            var lang = Program.LangaugeList.First(l => l.Name == "English").Doc;
            var config = GroupConfig.NewGroup with { Content = GroupConfig.NewGroup.Content.Add(ContentKind.Rules, "One\nTwo") };
            var random = new Random(1);
            var images = 0;
            foreach (var type in CaptchaTypes.For(config))
                for (var i = 0; i < 200; i++)
                {
                    var captcha = CaptchaTypes.Create(type, config, lang, lang, random);
                    if (captcha.Code != null)
                    {
                        Assert.AreEqual(CaptchaImage.Length, captcha.Code.Length);
                        images++;
                        continue;
                    }
                    Assert.IsTrue(captcha.Right >= 0 && captcha.Right < captcha.Choices.Count);
                    Assert.AreEqual(captcha.Choices.Count, captcha.Choices.Distinct().Count());
                }
            Assert.IsTrue(images > 200, "random picks images too");
            Assert.IsTrue(CaptchaImage.Draw("0123456789"[..5], random).Length > 1000);
            if (Environment.GetEnvironmentVariable("CAPTCHA_SAMPLES") is { } folder)
                for (var i = 0; i < 6; i++)
                    System.IO.File.WriteAllBytes(System.IO.Path.Combine(folder, $"captcha{i}.png"), CaptchaImage.Draw(new[] { "01234", "56789", "83690", "17425", "66899", "35271" }[i], random));
        }

        [TestMethod]
        public async Task TwoWrongAnswers_Decline_AndTheFirstOneGetsANewCaptcha()
        {
            await using var chat = await StartAsync();
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            var first = await OpenAsync(chat, user);
            await AnswerAsync(chat, user, right: false);
            Assert.IsTrue(Waits(chat, user));
            var second = await OpenAsync(chat, user);
            Assert.AreNotEqual(first.Token, second.Token);
            await AnswerAsync(chat, user, right: false);
            Assert.IsFalse(Waits(chat, user));
            Assert.IsFalse(IsIn(chat, user));
            Assert.IsTrue(chat.Telegram.Accepted.Any(c => c.Method == "declineChatJoinRequest"));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task WrongAnswers_AreLeftForTheAdmins_WhenTheGroupChoseThat()
        {
            await using var chat = await StartAsync(c => c with { FailDeclines = false });
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            await AnswerAsync(chat, user, right: false);
            await AnswerAsync(chat, user, right: false);
            Assert.IsTrue(Waits(chat, user));
            StringAssert.Contains(chat.Telegram.LastMessageTo(user.Id).Text, "admins will decide");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task AskingAgainAndAgain_StopsGettingCaptchas()
        {
            await using var chat = await StartAsync();
            var user = Stranger(chat);
            for (var i = 0; i < JoinRequests.MaxFails; i++)
            {
                await chat.AskToJoinAsync(user);
                await AnswerAsync(chat, user, right: false);
                await AnswerAsync(chat, user, right: false);
                await chat.AdvanceAsync(TimeSpan.FromSeconds(10));
            }
            var sent = chat.Telegram.SentMessages.Count(m => m.Chat.Id == user.Id);
            await chat.AskToJoinAsync(user);
            Assert.AreEqual(sent, chat.Telegram.SentMessages.Count(m => m.Chat.Id == user.Id));
            Assert.IsTrue(Waits(chat, user), "the admins decide");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TooLate_ARightAnswerLetsNobodyIn()
        {
            await using var chat = await StartAsync();
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            var open = await OpenAsync(chat, user);
            await chat.AdvanceAsync(JoinRequests.AnswerWithin + TimeSpan.FromSeconds(1));
            await chat.PressAsync(user, chat.Telegram.LastMessageTo(user.Id), $"joincaptcha:{chat.ChatId}:{open.Token}:{open.Right}");
            Assert.IsTrue(Waits(chat, user));
            StringAssert.Contains(chat.Telegram.LastMessageTo(user.Id).Text, "admins will decide");
            AssertNoErrors(chat);
        }

        private static string Data(HarnessChat chat, JoinRequests.Open open, bool right) =>
            $"joincaptcha:{chat.ChatId}:{open.Token}:{(right ? open.Right : open.Right == 0 ? 1 : 0)}";

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task HoursLater_TheCaptchaCanStillBeAnswered(bool firstRight)
        {
            await using var chat = await StartLoggedAsync();
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            await chat.AdvanceAsync(TimeSpan.FromHours(11));
            if (!firstRight)
            {
                await AnswerAsync(chat, user, right: false);
                await chat.AdvanceAsync(PastTheEnd);
            }
            await AnswerAsync(chat, user, right: true);
            Assert.IsTrue(IsIn(chat, user));
            await AssertLoggedAsync(chat, user, "no answer in 5 minutes", "approved: solved the captcha");
            AssertNoErrors(chat);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task ADoubleTap_CountsOnce_AndKeepsWhatTheFirstShowed(bool right)
        {
            await using var chat = await StartAsync();
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            var data = Data(chat, await OpenAsync(chat, user), right);
            var message = chat.Telegram.LastMessageTo(user.Id);
            chat.DeliverPress(user, message, data);
            chat.DeliverPress(user, message, data);
            await chat.CompleteAsync();
            await chat.PressDataAsync(user, message, data);
            var shown = chat.Telegram.LastMessageTo(user.Id);
            if (right)
            {
                Assert.IsTrue(IsIn(chat, user));
                StringAssert.Contains(shown.Text, "You are in");
            }
            else
            {
                StringAssert.Contains(shown.Text, "One more try");
                Assert.IsNotNull(shown.ReplyMarkup);
                await AnswerAsync(chat, user, right: true);
                Assert.IsTrue(IsIn(chat, user));
            }
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task AskingAgain_AnOldCaptchaOnlyLosesItsButtons()
        {
            await using var chat = await StartAsync();
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            var old = await OpenAsync(chat, user);
            var message = chat.Telegram.LastMessageTo(user.Id);
            await chat.AskToJoinAsync(user);
            await chat.PressDataAsync(user, message, Data(chat, old, right: true));
            Assert.IsTrue(Waits(chat, user));
            Assert.IsNull(message.ReplyMarkup);
            StringAssert.Contains(message.Text, "You asked to join");
            await AnswerAsync(chat, user, right: true);
            Assert.IsTrue(IsIn(chat, user));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task LetInByAnAdmin_AfterTheNoAnswerLine_ClosesTheCaptcha()
        {
            await using var chat = await StartLoggedAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            var open = await OpenAsync(chat, user);
            await chat.AdvanceAsync(PastTheEnd);
            chat.Deliver(chat.MemberJoined(user, null, addedBy: admin, viaRequest: true));
            await chat.CompleteAsync();
            Assert.IsFalse((await Redis.db.StringGetAsync(JoinRequests.OpenKey(chat.ChatId, user.Id))).HasValue);
            var message = chat.Telegram.LastMessageTo(user.Id);
            await chat.PressDataAsync(user, message, Data(chat, open, right: true));
            Assert.IsNull(message.ReplyMarkup);
            StringAssert.Contains(message.Text, "You asked to join");
            await AssertLoggedAsync(chat, user, "no answer in 5 minutes");
            AssertNoErrors(chat);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task BannedEverywhereOrTurnedOffMeanwhile_ARightAnswerLetsNobodyIn(bool banned)
        {
            await using var chat = await StartAsync();
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            if (banned) await GlobalBans.BanAsync(user.Id, "spam", 1);
            else await GroupConfigs.ChangeAsync(chat.ChatId, ConfigChange.SetCaptcha(new JoinCaptchaConfig { Enabled = false }));
            await AnswerAsync(chat, user, right: true);
            Assert.IsFalse(IsIn(chat, user));
            Assert.AreEqual(!banned, Waits(chat, user), "declined when banned, else left for the admins");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task SomeoneElsesPress_DoesNothing()
        {
            await using var chat = await StartAsync();
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            var open = await OpenAsync(chat, user);
            var other = Stranger(chat);
            await chat.PressDataAsync(other, chat.Telegram.LastMessageTo(user.Id), $"joincaptcha:{chat.ChatId}:{open.Token}:{open.Right}");
            Assert.IsTrue(Waits(chat, user));
            Assert.IsNotNull(await OpenAsync(chat, user));
        }

        [TestMethod]
        public async Task WerewolfGames_SkipTheCaptcha_OrMakeItHarder()
        {
            await using var chat = await StartAsync(c => c with { Type = "button", LowType = "emoji", LowGames = 5, SkipGames = 50 });
            var games = 50;
            WerewolfStats.Source = (_, _) => Task.FromResult(games);
            var veteran = Stranger(chat);
            await chat.AskToJoinAsync(veteran);
            Assert.IsTrue(IsIn(chat, veteran));
            Assert.IsFalse(GotCaptcha(chat, veteran));

            games = 49;
            var player = Stranger(chat);
            await chat.AskToJoinAsync(player);
            Assert.AreEqual("button", (await OpenAsync(chat, player)).Type);

            games = 4;
            var newcomer = Stranger(chat);
            await chat.AskToJoinAsync(newcomer);
            Assert.AreEqual("emoji", (await OpenAsync(chat, newcomer)).Type);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TheApiDown_TheyGetTheUsualCaptcha()
        {
            await using var chat = await StartAsync(c => c with { Type = "button", LowType = "emoji" });
            WerewolfStats.Source = (_, _) => throw new HttpRequestException("down");
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            Assert.AreEqual("button", (await OpenAsync(chat, user)).Type);
            Assert.IsTrue(chat.Errors.Single().Contains("Werewolf API"));
        }

        [TestMethod]
        public async Task TrustedHere_IsLetInAtOnce()
        {
            await using var chat = await StartAsync();
            var user = Stranger(chat);
            await chat.RoleAsync(RoleList.Authorized, user.Id);
            await chat.AskToJoinAsync(user);
            Assert.IsTrue(IsIn(chat, user));
            Assert.IsFalse(GotCaptcha(chat, user));
            AssertNoErrors(chat);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task EstablishedInAnotherGroup_IsLetInAtOnce_UnlessBannedThere(bool banned)
        {
            await using var chat = await StartLoggedAsync();
            var other = chat.Group(-1009990001);
            var user = other.Add("Veteran");
            await other.SendAsync(user, "hello");
            await using (var connection = await chat.Database.OpenConnectionAsync())
            {
                var changed = await connection.ExecuteAsync(@"
UPDATE group_members m SET message_count = 500, first_seen_at = now() - interval '90 days'
FROM telegram_accounts a WHERE a.account_id = m.account_id AND a.telegram_user_id = @Id;
INSERT INTO group_stats (group_id, computed_at, active_members, median_messages, median_tenure_days, established_messages, established_days, joins_per_hour)
SELECT m.group_id, now(), 20, 100, 30, 100, 30, 0 FROM group_members m JOIN telegram_accounts a USING (account_id) WHERE a.telegram_user_id = @Id;",
                    new { user.Id });
                Assert.AreEqual(2, changed);
                if (banned)
                    await connection.ExecuteAsync(@"
INSERT INTO sanctions (group_id, account_id, kind, status, imposed_at, edition)
SELECT m.group_id, m.account_id, 'ban', 'active', now(), 'normal' FROM group_members m JOIN telegram_accounts a USING (account_id)
WHERE a.telegram_user_id = @Id", new { user.Id });
            }
            await chat.AskToJoinAsync(user);
            Assert.AreEqual(!banned, IsIn(chat, user));
            Assert.AreEqual(banned, GotCaptcha(chat, user));
            await chat.AdvanceAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(!banned, chat.Telegram.SentMessages.Any(m => m.Chat.Id == LogChannel && m.Text.Contains("established in another group")));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task GloballyBanned_IsDeclined()
        {
            await using var chat = await StartAsync();
            var user = Stranger(chat);
            await GlobalBans.BanAsync(user.Id, "spam", 1);
            await chat.AskToJoinAsync(user);
            Assert.IsFalse(Waits(chat, user));
            Assert.IsFalse(IsIn(chat, user));
            Assert.IsFalse(GotCaptcha(chat, user));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task RaidMode_LetsNobodyIn_NotEvenWithTheRightAnswer()
        {
            await using var chat = await StartAsync();
            var early = Stranger(chat);
            await chat.AskToJoinAsync(early);
            RaidGuard.Activate(chat.ChatId, RaidActions.Quarantine, "test", null);
            await chat.CompleteAsync();
            await AnswerAsync(chat, early, right: true);
            Assert.IsTrue(Waits(chat, early));

            var late = Stranger(chat);
            WerewolfStats.Source = (_, _) => Task.FromResult(1000);
            await chat.AskToJoinAsync(late);
            Assert.IsTrue(Waits(chat, late));
            Assert.IsFalse(GotCaptcha(chat, late));
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("https://t.me/+AbCdEfGh...")]
        public async Task ApprovedByTheBot_IsNotVettedForRaids_ApprovedByAnAdminIs(string link)
        {
            await using var chat = await StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var bot = new HarnessUser(HarnessChat.BotUser.Id, "Enforcer", IsBot: true);
            RaidGuard.Activate(chat.ChatId, RaidActions.Quarantine, "test", null);
            await chat.CompleteAsync();
            var solver = Stranger(chat);
            chat.Deliver(chat.MemberJoined(solver, link, addedBy: bot, viaRequest: true));
            var vetted = Stranger(chat);
            chat.Deliver(chat.MemberJoined(vetted, link, addedBy: admin, viaRequest: true));
            await chat.CompleteAsync();
            Assert.AreEqual(MemberState.Restricted, chat.Telegram.GetMember(chat.ChatId, solver.Id));
            Assert.AreEqual(MemberState.Member, chat.Telegram.GetMember(chat.ChatId, vetted.Id));
        }

        [TestMethod]
        public async Task ACaptchaThatCannotBeSent_LeavesItToTheAdmins()
        {
            await using var chat = await StartAsync();
            var user = Stranger(chat);
            chat.Telegram.SetNotStarted(user.Id);
            await chat.AskToJoinAsync(user);
            Assert.IsTrue(Waits(chat, user));
            Assert.IsFalse((await Redis.db.StringGetAsync(JoinRequests.OpenKey(chat.ChatId, user.Id))).HasValue);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task A429OnTheApproval_IsWaitedOut()
        {
            await using var chat = await StartAsync();
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            chat.Telegram.StartStorm(c => c.Method == "approveChatJoinRequest", TimeSpan.FromSeconds(5), 5);
            await AnswerAsync(chat, user, right: true);
            Assert.IsTrue(IsIn(chat, user));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ARestart_KeepsTheOpenCaptcha()
        {
            await using var chat = await StartAsync();
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            await chat.CrashAndRestartAsync();
            await AnswerAsync(chat, user, right: true);
            Assert.IsTrue(IsIn(chat, user));
            AssertNoErrors(chat);
        }

        [TestMethod]
        [DataRow(100, 1)]
        [DataRow(3800, 2)]
        public async Task TheRulesComeFirst_LongOnesInAMessageOfTheirOwn(int length, int messages)
        {
            await using var chat = await StartAsync(c => c with { ShowRules = true });
            await GroupConfigs.ChangeAsync(chat.ChatId, ConfigChange.SetContent(ContentKind.Rules, "Be kind" + new string('!', length)));
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            var sent = chat.Telegram.SentMessages.Where(m => m.Chat.Id == user.Id).ToList();
            Assert.AreEqual(messages, sent.Count);
            StringAssert.Contains(sent[0].Text, "Be kind");
            await AnswerAsync(chat, user, right: true);
            Assert.IsTrue(IsIn(chat, user));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TheMenu_TurnsItOnAndChangesIt_AndPostgresKeepsIt()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            await chat.SendAsync(admin, "/menu");
            var menu = chat.Telegram.LastMessageTo(admin.Id);
            await chat.PressAsync(admin, menu, $"captchamenu:{chat.ChatId}");
            await chat.PressAsync(admin, menu, $"captchaset:{chat.ChatId}:on");
            await chat.AdvanceAsync(TimeSpan.FromSeconds(10));
            await chat.PressAsync(admin, menu, $"captchaset:{chat.ChatId}:type");
            await chat.PressAsync(admin, menu, $"captchaset:{chat.ChatId}:skip");
            await chat.AdvanceAsync(TimeSpan.FromSeconds(10));
            await chat.PressAsync(admin, menu, $"captchaset:{chat.ChatId}:low");
            await chat.PressAsync(admin, menu, $"captchaset:{chat.ChatId}:fail");
            GroupConfigs.ResetForTests();
            var captcha = GroupConfigs.For(chat.ChatId).Captcha;
            Assert.AreEqual(new JoinCaptchaConfig { Enabled = true, Type = "emoji", SkipGames = 100, LowGames = 5, FailDeclines = false }, captcha);

            var member = chat.Add("Member");
            await chat.PressAsync(member, menu, $"captchaset:{chat.ChatId}:on");
            Assert.IsTrue(GroupConfigs.For(chat.ChatId).Captcha.Enabled, "admins only");
            AssertNoErrors(chat);
        }

        private static async Task<(HarnessUser Admin, Message Menu)> OpenMenuAsync(HarnessChat chat)
        {
            var admin = chat.Add("Admin", MemberState.Administrator);
            await chat.AdvanceAsync(TimeSpan.FromSeconds(61)); // the admin list is asked for again
            await chat.SendAsync(admin, "/menu");
            var menu = chat.Telegram.LastMessageTo(admin.Id);
            await chat.PressAsync(admin, menu, $"captchamenu:{chat.ChatId}");
            return (admin, menu);
        }

        [TestMethod]
        public async Task TheMenu_SaysHowTheGroupIsSetUp_AsItIsNow()
        {
            await using var chat = await StartAsync();
            chat.Telegram.ParsesHtml = true;
            chat.Telegram.BotCanInvite = false;
            chat.Telegram.SetPublic(chat.ChatId, "harness", joinByRequest: false);
            var (admin, menu) = await OpenMenuAsync(chat);
            StringAssert.Contains(menu.Text, "can't invite users");
            StringAssert.Contains(menu.Text, "Approve New Members is off");
            await chat.PressAsync(admin, menu, $"captchaguide:{chat.ChatId}");
            StringAssert.Contains(menu.Text, "Public group");
            Assert.IsFalse(menu.Text.Contains("Private group"));

            chat.Telegram.BotCanInvite = true;
            chat.Telegram.SetPublic(chat.ChatId, "harness", joinByRequest: true);
            await chat.AdvanceAsync(TimeSpan.FromSeconds(61));
            await chat.PressAsync(admin, menu, $"captchamenu:{chat.ChatId}");
            StringAssert.Contains(menu.Text, "✅ Enforcer can invite users");
            StringAssert.Contains(menu.Text, "Approve New Members is on");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task Links_AreKnownByTheJoinsThroughThem_AndCheckedWhenSent()
        {
            await using var chat = await StartAsync();
            chat.Telegram.ParsesHtml = true;
            var approver = chat.Add("Approver", MemberState.Administrator);
            chat.Deliver(chat.MemberJoined(chat.Add("A", MemberState.Left), "https://t.me/+AskingLi...", "Asking", approver, viaRequest: true));
            chat.Deliver(chat.MemberJoined(chat.Add("B", MemberState.Left), "https://t.me/+DirectLi...", "Old <link>"));
            await chat.CompleteAsync();
            await chat.AdvanceAsync(TimeSpan.FromMinutes(2)); // the capture is written once a minute
            await GroupConfigs.ChangeAsync(chat.ChatId, ConfigChange.SetContent(ContentKind.Link, "https://t.me/+DirectLinkOfThisGroup"));
            JoinSetup.Page = code => Task.FromResult(code.StartsWith("Dead") ? "<div class=\"tgme_page\"></div>" : "<div class=\"tgme_page_title\">x</div>");

            var (admin, menu) = await OpenMenuAsync(chat);
            StringAssert.Contains(menu.Text, "Private group");
            StringAssert.Contains(menu.Text, "Saved link (/setlink): ⚠️ It lets people in");
            StringAssert.Contains(menu.Text, "• Old &lt;link&gt; t.me/+DirectLi...");
            Assert.IsFalse(menu.Text.Contains("AskingLi"));

            foreach (var (link, says) in new[]
                     {
                         ("https://t.me/+AskingLinkOfThisGroup", "It asks"), ("t.me/joinchat/DirectLinkOfThisGroup", "without asking"),
                         ("https://t.me/+DeadLinkOfThisGroup", "no longer works"), ("https://t.me/+NobodyUsedThisOne", "Can't tell")
                     })
            {
                await chat.AdvanceAsync(TimeSpan.FromSeconds(10));
                await chat.PressAsync(admin, menu, $"captchalink:{chat.ChatId}:check");
                await chat.PostAsync(Typed(admin, chat, link));
                StringAssert.Contains(chat.Telegram.LastMessageTo(admin.Id).Text, says);
            }
            var sent = chat.Telegram.SentMessages.Count;
            await chat.PostAsync(Typed(admin, chat, "https://t.me/+AskingLinkOfThisGroup"));
            Assert.AreEqual(sent, chat.Telegram.SentMessages.Count, "only when asked for");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ALinkThatAsks_IsMade_UnlessTheBotMayNot()
        {
            await using var chat = await StartAsync();
            var (admin, menu) = await OpenMenuAsync(chat);
            await chat.PressAsync(admin, menu, $"captchalink:{chat.ChatId}:make");
            StringAssert.Contains(chat.Telegram.LastMessageTo(admin.Id).Text, "https://t.me/+MadeByTheBot1234");
            var made = (Telegram.Bot.Requests.CreateChatInviteLinkRequest)chat.Telegram.Accepted.Single(c => c.Method == "createChatInviteLink").Request;
            Assert.IsTrue(made.CreatesJoinRequest);
            chat.Telegram.BotCanInvite = false;
            await chat.PressAsync(admin, menu, $"captchalink:{chat.ChatId}:make");
            StringAssert.Contains(chat.Telegram.LastMessageTo(admin.Id).Text, "can't invite users");
            AssertNoErrors(chat);
        }

        private const long LogChannel = -1009990077;

        private static async Task<HarnessChat> StartLoggedAsync(Func<JoinCaptchaConfig, JoinCaptchaConfig> change = null)
        {
            var chat = await StartAsync(change);
            await GroupConfigs.ChangeAsync(chat.ChatId, ConfigChange.SetLogChat(LogChannel));
            return chat;
        }

        /// <summary>The log channel says exactly this about requests so far, each line with who it is about.</summary>
        private static async Task AssertLoggedAsync(HarnessChat chat, HarnessUser user, params string[] lines)
        {
            await chat.AdvanceAsync(TimeSpan.FromSeconds(5)); // the log posts are paced
            var logged = chat.Telegram.SentMessages.Where(m => m.Chat.Id == LogChannel && m.Text.Contains("Join request")).Select(m => m.Text).ToList();
            Assert.AreEqual(lines.Length, logged.Count, string.Join("\n", logged));
            for (var i = 0; i < lines.Length; i++)
            {
                StringAssert.Contains(logged[i], lines[i]);
                StringAssert.Contains(logged[i], user.Id.ToString());
                StringAssert.Contains(logged[i], "Stranger");
            }
        }

        private static readonly TimeSpan PastTheEnd = JoinLog.NoAnswerAfter + TimeSpan.FromMinutes(1);

        [TestMethod]
        public async Task TheLog_SaysSolved_Once()
        {
            await using var chat = await StartLoggedAsync();
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            await AnswerAsync(chat, user, right: false);
            await AssertLoggedAsync(chat, user); // one more try: nothing is decided
            await AnswerAsync(chat, user, right: true);
            await chat.AdvanceAsync(PastTheEnd);
            await AssertLoggedAsync(chat, user, "approved: solved the captcha");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TheLog_SaysWhyNoCaptchaWasNeeded()
        {
            await using var chat = await StartLoggedAsync();
            WerewolfStats.Source = (_, _) => Task.FromResult(50);
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            await AssertLoggedAsync(chat, user, "approved: enough Werewolf games");
            await chat.RoleAsync(RoleList.Authorized, user.Id);
            await chat.AskToJoinAsync(user);
            await AssertLoggedAsync(chat, user, "enough Werewolf games", "approved: already trusted in this group");
            AssertNoErrors(chat);
        }

        [TestMethod]
        [DataRow(true, "declined: two wrong answers")]
        [DataRow(false, "left for the admins: two wrong answers")]
        public async Task TheLog_SaysTwoWrongAnswers(bool declines, string says)
        {
            await using var chat = await StartLoggedAsync(c => c with { FailDeclines = declines });
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            await AnswerAsync(chat, user, right: false);
            await AnswerAsync(chat, user, right: false);
            await chat.AdvanceAsync(PastTheEnd);
            await AssertLoggedAsync(chat, user, says);
            AssertNoErrors(chat);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task TheLog_SaysNoAnswer_AlsoAfterARestart(bool restart)
        {
            await using var chat = await StartLoggedAsync();
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            if (restart) await chat.CrashAndRestartAsync();
            await chat.AdvanceAsync(JoinLog.NoAnswerAfter - TimeSpan.FromSeconds(20));
            await AssertLoggedAsync(chat, user);
            await chat.AdvanceAsync(PastTheEnd);
            await AssertLoggedAsync(chat, user, "left for the admins: no answer in 5 minutes");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TheLog_AnAnswerInTheLastSecond_IsAnAnswer()
        {
            await using var chat = await StartLoggedAsync();
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            await chat.AdvanceAsync(JoinLog.NoAnswerAfter - TimeSpan.FromSeconds(1));
            await AnswerAsync(chat, user, right: true);
            Assert.IsTrue(IsIn(chat, user));
            await chat.AdvanceAsync(PastTheEnd);
            await AssertLoggedAsync(chat, user, "approved: solved the captcha");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TheLog_SaysNothing_WhenAnAdminLetThemInMeanwhile()
        {
            await using var chat = await StartLoggedAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            chat.Deliver(chat.MemberJoined(user, null, addedBy: admin, viaRequest: true));
            await chat.CompleteAsync();
            await chat.AdvanceAsync(PastTheEnd);
            await AssertLoggedAsync(chat, user);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TheLog_SaysWhenTheCaptchaCouldNotBeSent()
        {
            await using var chat = await StartLoggedAsync();
            var user = Stranger(chat);
            chat.Telegram.SetNotStarted(user.Id);
            await chat.AskToJoinAsync(user);
            await chat.AdvanceAsync(PastTheEnd);
            await AssertLoggedAsync(chat, user, "left for the admins: the captcha could not be sent");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TheLog_SaysGloballyBanned()
        {
            await using var chat = await StartLoggedAsync();
            var user = Stranger(chat);
            await GlobalBans.BanAsync(user.Id, "spam", 1);
            await chat.AskToJoinAsync(user);
            await AssertLoggedAsync(chat, user, "declined: globally banned");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TheLog_SaysTooManyFailed()
        {
            await using var chat = await StartLoggedAsync();
            var user = Stranger(chat);
            await Redis.db.StringIncrementAsync(JoinRequests.FailsKey(chat.ChatId, user.Id), JoinRequests.MaxFails);
            await chat.AskToJoinAsync(user);
            await AssertLoggedAsync(chat, user, "left for the admins: too many failed captchas");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TheLog_SaysRaidMode_InTheDigest()
        {
            await using var chat = await StartLoggedAsync();
            RaidGuard.Activate(chat.ChatId, RaidActions.Quarantine, "test", null);
            await chat.CompleteAsync();
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            await chat.AdvanceAsync(LogDigest.Every + TimeSpan.FromSeconds(5));
            await AssertLoggedAsync(chat, user, "left for the admins: raid mode is on");
        }

        private static async Task<HarnessChat> StartWelcomingAsync(string type = "custom", string gif = null, string content = "Hello $name",
            Func<JoinCaptchaConfig, JoinCaptchaConfig> change = null)
        {
            var chat = await StartAsync(change);
            await GroupConfigs.ChangeAsync(chat.ChatId, ConfigChange.SetFlag(ConfigFlag.Welcome, true));
            await GroupConfigs.ChangeAsync(chat.ChatId, ConfigChange.SetWelcome(new WelcomeConfig(type, content, gif, gif == null ? null : BanHistory.Edition)));
            return chat;
        }

        /// <summary>The welcome <paramref name="user"/> gets when they come in, as Telegram tells of it.</summary>
        private static async Task<string> WelcomeAsync(HarnessChat chat, HarnessUser user, bool asked = true)
        {
            // Texts and GIF captions, as they were sent.
            string[] Sent() => chat.Telegram.Accepted.Where(c => c.ChatId == chat.ChatId)
                .Select(c => c.Request switch
                {
                    Telegram.Bot.Requests.SendMessageRequest m => m.Text,
                    Telegram.Bot.Requests.SendDocumentRequest d => d.Caption ?? "",
                    _ => null
                }).Where(t => t != null).ToArray();
            var before = Sent().Length;
            chat.Deliver(chat.MemberJoined(user, asked ? null : "https://t.me/+AbCdEfGh...", viaRequest: asked));
            await chat.CompleteAsync();
            await chat.AdvanceAsync(TimeSpan.FromSeconds(5));
            var sent = Sent().Skip(before).ToArray();
            Assert.AreEqual(1, sent.Length, string.Join("\n", sent));
            return sent[0];
        }

        [TestMethod]
        [DataRow("custom", null, "Hello $name", "Hello")]
        [DataRow("custom", "GIF-ID", "Hello $name", "Hello")]
        [DataRow("composed", null, "no", "Stranger")]
        [DataRow("composed", null, "r", "Stranger")]
        [DataRow("media", "GIF-ID", null, "")]
        public async Task TheWelcome_EndsWithHowTheRequestWent(string type, string gif, string content, string starts)
        {
            await using var chat = await StartWelcomingAsync(type, gif, content);
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            await AnswerAsync(chat, user, right: true);
            var welcome = await WelcomeAsync(chat, user);
            StringAssert.Contains(welcome, starts);
            StringAssert.EndsWith(welcome, "approved: solved the captcha");
            AssertNoErrors(chat);
        }

        [TestMethod]
        [DataRow("early", "Let in by an admin before finishing the captcha")]
        [DataRow("oneWrong", "Let in by an admin before finishing the captcha")]
        [DataRow("noAnswer", "left for the admins: no answer in 5 minutes")]
        [DataRow("twoWrong", "left for the admins: two wrong answers")]
        [DataRow("tooMany", "left for the admins: too many failed captchas in the last hour")]
        [DataRow("unreachable", "left for the admins: the captcha could not be sent")]
        [DataRow("games", "approved: enough Werewolf games")]
        public async Task TheWelcome_SaysWhyAnAdminHadToDecide(string what, string says)
        {
            await using var chat = await StartWelcomingAsync(change: c => c with { FailDeclines = false });
            var user = Stranger(chat);
            if (what == "tooMany") await Redis.db.StringIncrementAsync(JoinRequests.FailsKey(chat.ChatId, user.Id), JoinRequests.MaxFails);
            if (what == "unreachable") chat.Telegram.SetNotStarted(user.Id);
            if (what == "games") WerewolfStats.Source = (_, _) => Task.FromResult(1000);
            await chat.AskToJoinAsync(user);
            if (what is "oneWrong" or "twoWrong") await AnswerAsync(chat, user, right: false);
            if (what == "twoWrong") await AnswerAsync(chat, user, right: false);
            if (what == "noAnswer") await chat.AdvanceAsync(PastTheEnd);
            StringAssert.EndsWith(await WelcomeAsync(chat, user), says);
            AssertNoErrors(chat);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task TheWelcome_OfSomeoneWhoDidNotAsk_SaysNothingOfAnEarlierRequest(bool askedBefore)
        {
            await using var chat = await StartWelcomingAsync();
            var user = Stranger(chat);
            if (askedBefore) await chat.AskToJoinAsync(user);
            var welcome = await WelcomeAsync(chat, user, asked: false);
            Assert.IsFalse(welcome.Contains("admin") || welcome.Contains("captcha"), welcome);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task AWelcomeWithNoRoomForTheLine_StillGoesOut()
        {
            await using var chat = await StartWelcomingAsync(gif: "GIF-ID", content: new string('x', 1000));
            var user = Stranger(chat);
            await chat.AskToJoinAsync(user);
            await AnswerAsync(chat, user, right: true);
            Assert.AreEqual(new string('x', 1000), await WelcomeAsync(chat, user));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public void EveryLanguage_HasTheLogLines()
        {
            foreach (var file in System.IO.Directory.GetFiles(System.IO.Path.Combine(TestEnvironment.RepoRoot, "translations"), "*.xml")
                         .Append(TestEnvironment.EnglishXmlPath))
            {
                var keys = System.Xml.Linq.XDocument.Load(file).Descendants("string").Select(s => (string)s.Attribute("key")).ToHashSet();
                CollectionAssert.IsSubsetOf(JoinLog.All.Append(JoinLog.LetInEarly).ToArray(), keys.ToArray(), file);
            }
        }

        private sealed class Answers : HttpMessageHandler
        {
            internal string Path, Key;
            internal string Body = "";
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                Path = request.RequestUri!.AbsolutePath;
                Key = request.Headers.GetValues("X-API-Key").Single();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body) });
            }
        }

        [TestMethod]
        public async Task TheApiClient_AsksWithTheKey_AndReadsTheGames()
        {
            var api = new Answers { Body = "{\"gamesPlayed\":12,\"gamesWon\":3}" };
            var ask = WerewolfStats.Client("https://api.example/", "key", api);
            Assert.AreEqual(12, await ask(42, default));
            Assert.AreEqual("/player/42/stats", api.Path);
            Assert.AreEqual("key", api.Key);
            api.Body = "";
            Assert.AreEqual(0, await ask(42, default), "never played");
        }
    }
}
