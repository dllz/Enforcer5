using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Enforcer5.Data;
using Enforcer5.Helpers;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// Everything the bot keeps in memory, put back to how a fresh process starts. A class joins by having a
    /// <c>ResetForTests</c> that clears its own state and nobody else's: they are found by reflection, so there
    /// is no list to keep up to date. <c>BotStateTests</c> names the classes that keep state without one.
    /// </summary>
    internal static class BotState
    {
        private const string Reset = "ResetForTests";
        private const BindingFlags Declared = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public
            | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        /// <summary>
        /// Set by a scenario rather than learned by the bot, so a simulated restart leaves them alone: the
        /// pilot switch, the games source, the hooks, the command limits, the similarity thresholds and the group norms.
        /// </summary>
        private static readonly HashSet<Type> SetByScenarios = new()
        {
            typeof(Enforcer5.Detection.DetectionPilot), typeof(Enforcer5.Joins.WerewolfStats),
            typeof(Enforcer5.Actions.ActionHooks), typeof(CommandGate), typeof(Enforcer5.Detection.SimilarityTuning),
            typeof(MemberTrust)
        };

        internal static readonly IReadOnlyList<MethodInfo> Resets = typeof(Bot).Assembly.GetTypes()
            .Select(t => t.GetMethod(Reset, Declared)).Where(m => m != null)
            .OrderBy(m => m.DeclaringType.FullName, StringComparer.Ordinal).ToList();

        /// <summary>Before and after a test: everything.</summary>
        internal static void ResetAll() => Run(Resets);

        /// <summary>The process died: everything it had in memory is gone, what the scenario set up stays.</summary>
        internal static void Crash() => Run(Resets.Where(m => !SetByScenarios.Contains(m.DeclaringType)));

        /// <summary>The object a reset runs on: null for a static class, else the repository of that type in use.</summary>
        internal static object Target(MethodInfo reset) => reset.IsStatic ? null : typeof(Repositories)
            .GetProperties(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Select(p => p.GetValue(null)).FirstOrDefault(reset.DeclaringType.IsInstanceOfType);

        private static void Run(IEnumerable<MethodInfo> resets)
        {
            foreach (var reset in resets)
            {
                var target = Target(reset);
                if (!reset.IsStatic && target == null) continue; // a test put a fake in its place
                reset.Invoke(target, BindingFlags.DoNotWrapExceptions, null,
                    reset.GetParameters().Select(p => p.DefaultValue).ToArray(), null);
            }
        }
    }
}
