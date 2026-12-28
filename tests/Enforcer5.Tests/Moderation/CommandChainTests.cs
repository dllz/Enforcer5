using Enforcer5.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Enforcer5.Tests.Moderation
{
    [TestClass]
    public class CommandChainTests
    {
        [TestMethod]
        [DataRow("/ban /d", "/ban|/d")]
        [DataRow("/ban spamming links /d", "/ban spamming links|/d")]
        [DataRow("/ban /d spamming", "/ban spamming|/d")]
        [DataRow("/tempmute 2h /s /delmsg", "/s|/tempmute 2h|/delmsg")]
        [DataRow("/BAN@enforcerbot\n/D@EnforcerBot", "/BAN@enforcerbot|/d")]
        [DataRow("/d /s", "/s|/d")]
        [DataRow("/warn /d /delmsg /d", "/warn|/d")]
        [DataRow("/delmsg /d", "/d")]
        public void AChain_IsSplit_SavingFirst_DeletingLast(string text, string expected) =>
            Assert.AreEqual(expected, string.Join("|", CommandChain.Split(text, "enforcerbot")));

        [TestMethod]
        [DataRow("/ban")]
        [DataRow("/ban spamming")]
        [DataRow("/warn next time I /ban you")]
        [DataRow("/warn or I will /ban")]
        [DataRow("/warn /mute")]
        [DataRow("/warn using /d is for admins")]
        [DataRow("/ban /d@otherbot")]
        [DataRow("/ban@otherbot /d")]
        [DataRow("/setrules no spam /d")]
        [DataRow("ban /d")]
        [DataRow("/ban /")]
        [DataRow(null)]
        public void AnythingElse_IsOneCommand(string text) => Assert.IsNull(CommandChain.Split(text, "enforcerbot"));
    }
}
