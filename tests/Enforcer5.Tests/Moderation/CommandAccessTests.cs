using System;
using Enforcer5.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Enforcer5.Tests.Moderation
{
    [TestClass]
    public class CommandAccessTests
    {
        private static readonly CommandSender Member = new() { HasReply = true };
        private static readonly CommandSender Admin = Member with { IsGroupAdmin = () => true };
        private static readonly CommandSender Dev = Member with { IsDev = true };
        private static readonly CommandSender GlobalAdmin = Member with { IsGlobalAdmin = true };

        private static Models.Commands Cmd(bool admin = false, bool dev = false, bool global = false, bool upload = false,
            bool group = false, bool reply = false) => new()
        {
            Trigger = "test", GroupAdminOnly = admin, DevOnly = dev, GlobalAdminOnly = global, UploadAdmin = upload,
            InGroupOnly = group, RequiresReply = reply
        };

        [TestMethod]
        public void AnyoneRunsAnOpenCommand() => Assert.AreEqual(Access.Run, CommandAccess.Decide(Cmd(), Member with { HasReply = false }));

        [TestMethod]
        public void AnAdminCommand_IsForAdminsGlobalAdminsAndDevs()
        {
            Assert.AreEqual(Access.NotAdmin, CommandAccess.Decide(Cmd(admin: true), Member));
            foreach (var sender in new[] { Admin, Dev, GlobalAdmin })
                Assert.AreEqual(Access.Run, CommandAccess.Decide(Cmd(admin: true), sender));
        }

        [TestMethod]
        public void StaffCommands_AreIgnoredSilentlyForEveryoneElse()
        {
            Assert.AreEqual(Access.Ignore, CommandAccess.Decide(Cmd(dev: true), Admin));
            Assert.AreEqual(Access.Ignore, CommandAccess.Decide(Cmd(dev: true), GlobalAdmin));
            Assert.AreEqual(Access.Run, CommandAccess.Decide(Cmd(dev: true), Dev));
            Assert.AreEqual(Access.Ignore, CommandAccess.Decide(Cmd(global: true), Dev), "being a dev is not enough");
            Assert.AreEqual(Access.Run, CommandAccess.Decide(Cmd(global: true), GlobalAdmin));
            Assert.AreEqual(Access.Ignore, CommandAccess.Decide(Cmd(upload: true), Admin));
            Assert.AreEqual(Access.Run, CommandAccess.Decide(Cmd(upload: true), Member with { IsLanguageAdmin = () => true }));
        }

        [TestMethod]
        public void WhichRefusalIsSaid_WhenSeveralApply()
        {
            var noReply = Member with { HasReply = false };
            Assert.AreEqual(Access.NotAdmin, CommandAccess.Decide(Cmd(admin: true, reply: true), noReply));
            Assert.AreEqual(Access.NeedsReply, CommandAccess.Decide(Cmd(admin: true, reply: true), Admin with { HasReply = false }));
            Assert.AreEqual(Access.NeedsReply, CommandAccess.Decide(Cmd(upload: true, reply: true), noReply));
            Assert.AreEqual(Access.Ignore, CommandAccess.Decide(Cmd(group: true, reply: true), noReply with { InPrivate = true }));
        }

        [TestMethod]
        public void WhereTheBotIsNoAdmin_AdminCommandsAreRefused_EvenForDevs()
        {
            Assert.AreEqual(Access.BotNotAdmin, CommandAccess.Decide(Cmd(admin: true), Dev with { ExtraOnly = true }));
            Assert.AreEqual(Access.BotNotAdmin, CommandAccess.Decide(Cmd(admin: true), Member with { ExtraOnly = true }));
            Assert.AreEqual(Access.Run, CommandAccess.Decide(Cmd(), Member with { ExtraOnly = true }));
            Assert.AreEqual(Access.Ignore, CommandAccess.DecideMention(Cmd(admin: true), Admin with { ExtraOnly = true }));
            Assert.AreEqual(Access.NotAdmin, CommandAccess.DecideMention(Cmd(admin: true), Member));
        }

        [TestMethod]
        public void RightsThatCostALookup_AreAskedOnlyWhenNeeded()
        {
            var sender = Member with
            {
                IsGroupAdmin = () => throw new InvalidOperationException(), IsLanguageAdmin = () => throw new InvalidOperationException()
            };
            Assert.AreEqual(Access.Run, CommandAccess.Decide(Cmd(group: true, reply: true), sender));
            Assert.AreEqual(Access.Run, CommandAccess.Decide(Cmd(admin: true), sender with { IsDev = true }));
        }

        [TestMethod]
        public void AnAdminButton_NeedsAGroupInItsData()
        {
            var button = new Models.CallBacks { Trigger = "test", GroupAdminOnly = true };
            Assert.AreEqual(Access.NotAdmin, CommandAccess.Decide(button, Dev, null), "nobody is admin of no group");
            Assert.AreEqual(Access.NotAdmin, CommandAccess.Decide(button, Member, -1001));
            foreach (var sender in new[] { Admin, Dev, GlobalAdmin })
                Assert.AreEqual(Access.Run, CommandAccess.Decide(button, sender, -1001));
            Assert.AreEqual(Access.Run, CommandAccess.Decide(new Models.CallBacks(), Member, null));
            Assert.AreEqual(Access.Ignore, CommandAccess.Decide(new Models.CallBacks { InGroupOnly = true }, Member with { InPrivate = true }, null));
            Assert.AreEqual(Access.Ignore, CommandAccess.Decide(new Models.CallBacks { UploadAdmin = true }, Admin, null));
        }
    }
}
