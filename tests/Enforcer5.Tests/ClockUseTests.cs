using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Enforcer5.Tests
{
    /// <summary>
    /// The bot tells the time and waits through <see cref="Enforcer5.Helpers.Clock"/>. Code on the system clock runs
    /// at its own pace in the harness, which then cannot move time past it or see it waiting.
    /// </summary>
    [TestClass]
    public class ClockUseTests
    {
        // How many uses of real time each file may have, and why. May only shrink.
        private static readonly Dictionary<string, int> RealTime = new()
        {
            ["Program.cs"] = 3,                             // starting and stopping the process
            ["Helpers/Updater.cs"] = 3,                     // copying an update before anything runs
            ["Helpers/LogHelper.cs"] = 4,                   // log lines carry the real time
            ["Helpers/ErrorReporter.cs"] = 1,               // reports a minute, also when the clock is simulated
            ["Helpers/QueueStatus.cs"] = 1,                 // the watchdog's own thread
            ["Helpers/Utilities.cs"] = 6,                   // the language folder, polling and WaitIdleAsync itself
            ["Helpers/HistoryWriter.cs"] = 1,               // PostgreSQL from here down: a simulated clock would jump over a query
            ["Helpers/PrincipalObserver.cs"] = 1,
            ["Helpers/GlobalBans.cs"] = 1,
            ["Helpers/GroupConfigs.cs"] = 1,
            ["Helpers/MuteStore.cs"] = 1,
            ["Helpers/Roles.cs"] = 1,
            ["Helpers/TempbanStore.cs"] = 1,
            ["Helpers/WarnStore.cs"] = 1,
            ["Storage/PostgresStorage.cs"] = 1,
            ["LanguageUpload/LanguagePublisher.cs"] = 3     // a lock file shared with the other edition
        };

        private static readonly Regex Use = new(@"\bDateTime(Offset)?\.(UtcNow|Now|Today)\b|\bTask\.Delay\(|\bThread\.Sleep\(");

        [TestMethod]
        public void OnlyTheListedFiles_UseRealTime()
        {
            var source = Path.Combine(TestEnvironment.RepoRoot, "src", "Enforcer5");
            var found = Directory.GetFiles(source, "*.cs", SearchOption.AllDirectories)
                .Select(f => (Name: Path.GetRelativePath(source, f).Replace('\\', '/'), File: f))
                .Where(f => !f.Name.StartsWith("bin/") && !f.Name.StartsWith("obj/"))
                .Select(f => (f.Name, Count: File.ReadLines(f.File).Select(l => l.TrimStart())
                    .Where(l => !l.StartsWith("//")).Sum(l => Use.Matches(l).Count)))
                .Where(f => f.Count > 0).ToDictionary(f => f.Name, f => f.Count);

            var wrong = found.Keys.Union(RealTime.Keys)
                .Select(n => (Name: n, Found: found.GetValueOrDefault(n), Allowed: RealTime.GetValueOrDefault(n)))
                .Where(f => f.Found != f.Allowed).OrderBy(f => f.Name, StringComparer.Ordinal)
                .Select(f => $"{f.Name}: {f.Found}, listed {f.Allowed}").ToList();
            Assert.AreEqual(0, wrong.Count, "Use Clock.UtcNow and Clock.Delay, or lower the number here:\n" + string.Join("\n", wrong));
        }
    }
}
