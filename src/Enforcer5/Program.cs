using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Enforcer5.Helpers;
using Enforcer5;
using Enforcer5.Handlers;
using Enforcer5.Storage;

namespace Enforcer5
{
    public class Program
    {
        internal static bool Running = true;
        internal static List<long> MessagesReceived = new List<long>();
        internal static List<long> MessagesProcessed = new List<long>();
        internal static List<long> MessagesSent = new List<long>();
        private static long _previousMessages, _previousMessagesTx, _previousMessagesRx;
        internal static float MessagePxPerSecond, MessageRxPerSecond, MessageTxPerSecond;
        internal static int NodeMessagesSent = 0;
        private static System.Threading.Timer _timer;
        private static System.Threading.Timer _tempbanJob;
        internal static List<Language> LangaugeList = new List<Language>();
        public static DateTime MaxTime = DateTime.MinValue;
        public static void Main(string[] args)
        {
            // The update path issues many concurrent Redis and Telegram calls. The default minimum
            // (= processor count) leaves the pool injecting only ~1-2 threads/sec once saturated,
            // which is what turned a burst of updates into SE.Redis timeouts after the migration.
            //
            // This is coupled to the raised Sync/AsyncTimeout in Redis.Start(): the ~330 remaining
            // blocking calls each hold their thread for up to that timeout, so if this line ever
            // goes away the longer timeout makes starvation worse, not better.
            if (!ThreadPool.SetMinThreads(200, 200))
                Console.Error.WriteLine("[WARN] ThreadPool.SetMinThreads was rejected; expect Redis timeouts under load.");

            // A faulted background task must never take the process down. Exceptions from the ~280
            // unawaited Redis writes land here; log them instead of leaving them silent.
            TaskScheduler.UnobservedTaskException += (sender, eventArgs) =>
            {
                eventArgs.SetObserved();
                ErrorReporter.Report(eventArgs.Exception?.Flatten(), "Unobserved task exception");
            };

            AppDomain.CurrentDomain.UnhandledException += (sender, eventArgs) =>
            {
                try
                {
                    var e = eventArgs.ExceptionObject as Exception;
                    var msg = $"[FATAL] {DateTime.UtcNow:u}\n{e?.Message}\n{e?.StackTrace}\n\n";
                    Console.Error.WriteLine(msg);
                    LogHelper.AppendLog(Path.Combine(Bot.LogDirectory, "error.log"), msg);
                    ErrorReporter.ReportFatal(e, eventArgs.IsTerminating ? "[FATAL] Unhandled exception, exiting" : "Unhandled exception");
                    if (eventArgs.IsTerminating)
                        Environment.Exit(5);
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine($"[FATAL] Unhandled exception handler failed: {e}");
                }
            };

            // Apply any staged update before touching Redis or Telegram.
            Updater.ApplyPendingUpdate();

            try { Console.Title = "Enforcer"; } catch (PlatformNotSupportedException) { }
            LogHelper.Info($"Enforcer starting, BaseDirectory={AppContext.BaseDirectory}");
            Bot.EnsureLanguageDirectory();
            Methods.IntialiseLanguages();

            // On Linux this process is always named "dotnet", so the guard would fire against any
            // other .NET app on the host. systemd already enforces a single instance there.
            if (!RegHelper.IsLinux &&
                Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName).Length > 1)
            {
                Environment.Exit(2);
            }

            var redisReady = Redis.Start();
            int count = 0;
            while (!redisReady)
            {
                Thread.Sleep(2000);
                redisReady = Redis.Start();
                if (count > 5)
                {
                    Console.Error.WriteLine("[FATAL] Could not reach Redis, exiting.");
                    Environment.Exit(1);
                }
                count++;
            }

            // Optional and additive: Redis stays the store the bot runs on. Started before Telegram
            // so the schema is usually ready by the first update, but nothing waits for it.
            PostgresStorage.Start(Bot.ShutdownToken);
            // Global bans live only in PostgreSQL: loaded once it is ready, then kept in memory.
            GlobalBans.Start(Bot.ShutdownToken);

            // Groups that muted the bot: people told in private, Daniel asked about leaving (Helpers/MutedGroups).
            MutedGroups.Start();
            // Bans, kicks, mutes and deletes: reloads what the journal holds from before a restart.
            Enforcement.EnforcementQueue.Start(Bot.ShutdownToken);
            // Log channel posts waiting from before a restart.
            Bot.Dispatch(() => LogQueue.StartAsync(), "LogQueue");

            // The model service for text and image vectors, when MlServiceUrl is set (Detection/Ml). Only reads the configuration;
            // before Bot.Initialize, whose startup notice says what it found.
            Detection.Ml.Embeddings.Start();

            // Werewolf games of people asking to join, when WerewolfApiKey is set (Joins).
            Joins.WerewolfStats.Start();
            // Join captchas nobody answered, for the log channel; those open before a restart too.
            Joins.JoinLog.Start(Bot.ShutdownToken);

            new Thread(() => Bot.Initialize().GetAwaiter().GetResult()) { IsBackground = true }.Start();
            new Thread(Bot.MonitorLanguageDirectory) { IsBackground = true }.Start();
            new Thread(Updater.MonitorUpdates) { IsBackground = true }.Start();
            CommandGate.StartPruning(Bot.ShutdownToken);
            // Each group's normal for the trust levels, from PostgreSQL once it is ready.
            MemberTrust.Start(Bot.ShutdownToken);
            // Raid detection, and raids still on from before a restart.
            Raids.RaidGuard.Start(Bot.ShutdownToken);
            // Filter rules whose trial ended: their admins are asked what to do with them.
            Detection.FilterTrials.Start(Bot.ShutdownToken);
            // Members set back to new, and the levels Detection learns from the admins' decisions.
            Detection.TrustOverrides.Start(Bot.ShutdownToken);
            // Accounts the admins joined as one person.
            Accounts.AccountLinks.Start(Bot.ShutdownToken);
            Detection.TrustLearning.Start(Bot.ShutdownToken);
            // Channel and website reputation, implicit labels and each group's retention, nightly.
            Detection.DetectionData.Start(Bot.ShutdownToken);
            // The groups' admin chats, where the bot talks to the admins and enforces nothing.
            Detection.AdminChats.Start(Bot.ShutdownToken);
            // Each group's bots: trusted, or removed (guest bots summoned and bots added by members).
            Detection.BotGuard.Start(Bot.ShutdownToken);
            // Edits being watched when the bot stopped: each for what is left of its 10 minutes (Detection/EditWatch).
            Bot.Dispatch(Detection.EditWatch.ResumeAsync, "EditWatch.Resume");
            Detection.EditWatch.Start(Bot.ShutdownToken);
            // The NSFW models, when NsfwModelPath names them (Detection/Images).
            Detection.Images.ImageScans.Start(Bot.ShutdownToken);
            // Says when a background queue stops moving (Helpers/QueueStatus).
            QueueStatus.Start(Bot.ShutdownToken);
            // Data recovered after a data loss: offered to each group's admins once a dev releases it.
            Recovery.RecoveryOffers.Start(Bot.ShutdownToken);
            // /batch: carries on with the batches that were running when the bot stopped.
            Actions.Batches.Start(Bot.ShutdownToken);
            // Private messages to people about their bans and kicks, those the other bot could not send too.
            Actions.MemberNotices.Start(Bot.ShutdownToken);
            // Warn changes queued in Redis while PostgreSQL was down: written once it is back (Helpers/WarnStore).
            (Data.Repositories.Warns as WarnStore)?.Start(Bot.ShutdownToken);
            // The tempban schedule: the old Redis one imported once, then changes queued while PostgreSQL is down.
            (Data.Repositories.Tempbans as TempbanStore)?.Start(Bot.ShutdownToken);
            // Who the bot muted: each group's old Redis keys imported on first use, changes queued while PostgreSQL is down.
            (Data.Repositories.Mutes as MuteStore)?.Start(Bot.ShutdownToken);
            // Who is authorized, elevated, exempt, ... in each group, and the global lists (Helpers/Roles).
            Roles.Start(Bot.ShutdownToken);
            // Groups that turned Enforcer's commands out of their / menu, and back (Helpers/GroupCommandMenus).
            GroupCommandMenus.Start(Bot.ShutdownToken);
            // Changes to groups' settings, welcomes, texts and extras queued while PostgreSQL was down (Helpers/GroupConfigs).
            GroupConfigs.Start(Bot.ShutdownToken);

            _timer = new Timer(TimerOnTick, null, 5000, 1000);
            var wait = TimeSpan.FromSeconds(30);
            _tempbanJob = new System.Threading.Timer(Methods.CheckTempBans, null, wait, wait);
            //now pause the main thread to let everything else run
            Thread.Sleep(-1);
        }

        private static void TimerOnTick(Object stateInfo)
        {
            try
            {
                var newMessages = Bot.MessagesProcessed - _previousMessages;
                _previousMessages = Bot.MessagesProcessed;
                MessagesProcessed.Insert(0, newMessages);
                if (MessagesProcessed.Count > 60)
                    MessagesProcessed.RemoveAt(60);
                MessagePxPerSecond = MessagesProcessed.Max();

                newMessages = (Bot.MessagesSent + NodeMessagesSent) - _previousMessagesTx;
                _previousMessagesTx = (Bot.MessagesSent + NodeMessagesSent);
                MessagesSent.Insert(0, newMessages);
                if (MessagesSent.Count > 60)
                    MessagesSent.RemoveAt(60);  
                MessageTxPerSecond = MessagesSent.Max();

                newMessages = Bot.MessagesReceived - _previousMessagesRx;
                _previousMessagesRx = Bot.MessagesReceived;
                MessagesReceived.Insert(0, newMessages);
                if (MessagesReceived.Count > 60)
                    MessagesReceived.RemoveAt(60);
                MessageRxPerSecond = MessagesProcessed.Max();
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Stats timer");
            }
        }
    }
}
