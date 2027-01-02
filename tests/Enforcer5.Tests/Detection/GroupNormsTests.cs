using System.Collections.Generic;
using Enforcer5.Detection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types;

namespace Enforcer5.Tests.Detection
{
    /// <summary>The group-norm rule (Daniel, 2027-01-02), which is only recorded for now.</summary>
    [TestClass]
    public class GroupNormsTests
    {
        [TestMethod]
        [DataRow(19, 19, 0, 0, nameof(NormState.TooFew))]
        [DataRow(5, 20, 0, 0, nameof(NormState.Unusual))]
        [DataRow(6, 20, 0, 0, nameof(NormState.Common))]
        [DataRow(6, 20, 3, 5, nameof(NormState.Unusual), DisplayName = "twice as common among removed members")]
        [DataRow(6, 20, 2, 5, nameof(NormState.Common))]
        [DataRow(6, 20, 4, 4, nameof(NormState.Common), DisplayName = "too few removed members to go by")]
        public void Judge(int normal, int normalOf, int removed, int removedOf, string expected) =>
            Assert.AreEqual(expected, GroupNorms.Judge(new SignShare(normal, normalOf, removed, removedOf)).ToString());

        [TestMethod]
        public void FirstMedia_IsCountedByType_AndBannedThingsAreNotJudged()
        {
            var photo = new Message { Photo = new[] { new PhotoSize { FileId = "p", FileUniqueId = "u" } } };
            Assert.AreEqual("first_post_media:photo", GroupNorms.KeyOf("first_post_media", photo));
            Assert.AreEqual("posted_soon", GroupNorms.KeyOf("posted_soon", photo));
            foreach (var sign in new[] { "banned_media", "name_impersonation", "joined_during_raid", "channel_reputation", "image_nsfw", "flood" })
                Assert.IsNull(GroupNorms.KeyOf(sign, photo), sign);
        }

        [TestMethod]
        public void Shares_AreOfThoseWhoseProfileOrJoiningWasSeen()
        {
            var norm = new GroupNorm(new Dictionary<string, (int, int)>
            {
                ["*"] = (100, 10), ["*profile"] = (50, 5), ["*delay"] = (40, 4), ["posted_soon"] = (20, 1), ["bio_link"] = (25, 2)
            });
            Assert.AreEqual(new SignShare(20, 40, 1, 4), norm.Of("posted_soon"));
            Assert.AreEqual(new SignShare(25, 50, 2, 5), norm.Of("bio_link"));
            Assert.AreEqual(new SignShare(0, 100, 0, 10), norm.Of("link_outside"));
        }
    }
}
