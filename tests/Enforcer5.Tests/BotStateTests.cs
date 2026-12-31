using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Enforcer5.Helpers;
using Enforcer5.Tests.Harness;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Enforcer5.Tests
{
    /// <summary>What a class keeps in memory must be resettable, or one test leaks into the next.</summary>
    [TestClass]
    public class BotStateTests
    {
        /// <summary>
        /// Concurrent collections that cannot leak from one test into the next: worked out from their key alone
        /// (a type's properties, a compiled pattern, a lock per name), the running work, which every test waits
        /// for, and the connection pools per connection string.
        /// </summary>
        private static readonly string[] NotState =
        {
            "Enforcer5.Detection.FilterRegex",
            "Enforcer5.Helpers.AdminChatRun",
            "Enforcer5.Helpers.Bot",
            "Enforcer5.Helpers.Ids",
            "Enforcer5.Helpers.InlineBotPattern",
            "Enforcer5.Helpers.LogHelper",
            "Enforcer5.Helpers.TelegramGateway",
            "Enforcer5.LanguageUpload.BatchStore",
            "Enforcer5.Storage.PostgresDatabase"
        };

        [TestMethod]
        public void EveryReset_CanBeRun()
        {
            Assert.IsTrue(BotState.Resets.Count > 50, "The resets were not found.");
            foreach (var reset in BotState.Resets)
            {
                Assert.IsTrue(reset.GetParameters().All(p => p.IsOptional), $"{reset.DeclaringType}: a reset takes no required arguments.");
                Assert.IsTrue(reset.IsStatic || BotState.Target(reset) != null, $"{reset.DeclaringType} is not in Repositories, so nothing resets it.");
            }
        }

        [TestMethod]
        public void EveryClassWithState_HasAReset()
        {
            var resettable = BotState.Resets.Select(m => m.DeclaringType).ToHashSet();
            var without = typeof(Bot).Assembly.GetTypes()
                .Where(t => t.Namespace?.StartsWith("Enforcer5") == true && !t.Namespace.Contains("Migrations"))
                .Where(t => !t.IsDefined(typeof(CompilerGeneratedAttribute)) && !resettable.Contains(t))
                .Where(t => t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Any(IsState))
                .Select(t => t.FullName).OrderBy(n => n, StringComparer.Ordinal).ToList();

            var added = without.Except(NotState).ToList();
            var gone = NotState.Except(without).ToList();
            Assert.AreEqual(0, added.Count, "Give these a ResetForTests that clears their static state:\n" + string.Join("\n", added));
            Assert.AreEqual(0, gone.Count, "Take these off NotState:\n" + string.Join("\n", gone));
        }

        // A dictionary that something adds to while running; lookup tables are readonly and filled where declared,
        // which cannot be told apart by type, so only the concurrent ones count.
        private static bool IsState(FieldInfo field) =>
            !field.IsLiteral && !field.IsDefined(typeof(ThreadStaticAttribute))
            && field.FieldType.Namespace == "System.Collections.Concurrent";
    }
}
