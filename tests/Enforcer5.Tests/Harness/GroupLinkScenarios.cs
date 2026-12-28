using System.Threading.Tasks;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Enforcer5.Tests.Harness
{
    /// <summary>/link and /setlink: the public link unless an admin saved another. Needs the test database.</summary>
    [TestClass]
    [TestCategory("Harness")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class GroupLinkScenarios
    {
        private const string Public = "https://t.me/harnessgroup";
        private const string Invite = "https://t.me/+abcdefgh";

        private static string Saved(HarnessChat chat) => GroupConfigs.For(chat.ChatId).Text(ContentKind.Link);

        private static string S(HarnessChat chat, string key) =>
            Methods.GetLocaleString(Methods.GetGroupLanguage(chat.ChatId).Doc, key);

        private static async Task<string> SayAsync(HarnessChat chat, HarnessUser from, string text)
        {
            await chat.AdvanceAsync(System.TimeSpan.FromMinutes(1)); // clear of the command limits
            var before = chat.Replies.Count;
            await chat.SendAsync(from, text);
            Assert.AreEqual(before + 1, chat.Replies.Count, text);
            return chat.LastBotMessage.Text;
        }

        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        [TestMethod]
        public async Task PublicGroup_ShowsItsPublicLink_UntilAnAdminSavesAnother()
        {
            await using var chat = await HarnessChat.StartAsync(username: "harnessgroup");
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            StringAssert.Contains(await SayAsync(chat, member, "/link"), $"\"{Public}\"");

            await SayAsync(chat, admin, $"/setlink {Invite}");
            Assert.AreEqual(Invite, Saved(chat));
            StringAssert.Contains(await SayAsync(chat, member, "/link"), $"\"{Invite}\"");

            await SayAsync(chat, admin, "/setlink no");
            Assert.IsNull(Saved(chat));
            StringAssert.Contains(await SayAsync(chat, member, "/link"), $"\"{Public}\"");

            await SayAsync(chat, admin, "/setlink");
            Assert.AreEqual(Public, Saved(chat));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task PublicGroup_AReply_StillGivesTheMessagesLink()
        {
            await using var chat = await HarnessChat.StartAsync(username: "harnessgroup");
            var member = chat.Add("Member");
            var post = await chat.SendAsync(member, "hello");
            await chat.SendAsync(member, "/link", replyTo: post);
            Assert.AreEqual($"{Public}/{post.MessageId}", chat.LastBotMessage.Text);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task PrivateGroup_HasOnlyTheLinkAnAdminSaved()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            Assert.AreEqual(S(chat, "linkMissing"), await SayAsync(chat, admin, "/link"));
            Assert.AreEqual(S(chat, "NoLinkInputed"), await SayAsync(chat, admin, "/setlink"));

            await SayAsync(chat, admin, $"/setlink {Invite}");
            StringAssert.Contains(await SayAsync(chat, admin, "/link"), $"\"{Invite}\"");
            await SayAsync(chat, admin, "/setlink no");
            Assert.AreEqual(S(chat, "linkMissing"), await SayAsync(chat, admin, "/link"));
            AssertNoErrors(chat);
        }
    }
}
