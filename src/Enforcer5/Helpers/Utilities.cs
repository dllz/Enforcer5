using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Xml.Linq;
using Enforcer5.Handlers;
using Enforcer5.Helpers;
using Enforcer5.Models;
using Newtonsoft.Json;
using StackExchange.Redis;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.InlineQueryResults;
using Telegram.Bot.Types.ReplyMarkups;
using System.Linq;
using Telegram.Bot.Types.Payments;

#pragma warning disable CS0168
namespace Enforcer5.Helpers
{
    internal static class Bot
    {
        internal static string TelegramAPIKey;
        /// <summary>
        /// The Telegram client. An interface so the group-chat harness in the tests can stand in for
        /// Telegram; every call is an extension method over ITelegramBotClient.SendRequest anyway.
        /// </summary>
        public static ITelegramBotClient Api;

        /// <summary>Pacing and 429 state for <see cref="Api"/>; see <see cref="TelegramGateway"/>.</summary>
        internal static FloodControl Flood = new FloodControl();

        /// <summary>
        /// Points <see cref="Api"/> at <paramref name="client"/>, behind the gateway that keeps the bot
        /// under Telegram's limits, with fresh flood state. The test harness calls it with its fake.
        /// </summary>
        internal static void UseClient(ITelegramBotClient client)
        {
            var flood = new FloodControl();
            flood.Flooded += OnFlooded;
            Flood = flood;
            Api = new TelegramGateway(client, flood);
        }

        // Every 429 Telegram sends us. The log has each one; the error chat gets them summed up,
        // since ErrorReporter files all 429s under one key.
        private static void OnFlooded(Lane lane, string method, string chat, int seconds)
        {
            LogHelper.Info($"429 on {method} ({lane}) in {(chat.Length == 0 ? "the whole bot" : chat)}: paused {seconds}s");
            FloodSignal.Publish(lane, chat, Clock.UtcNow.AddSeconds(seconds));
            Raids.RaidTelemetry.RateLimited(lane, chat, seconds);
        }
        /// <summary>Downloads files users send to the bot. Set up next to <see cref="Api"/>.</summary>
        internal static ITelegramFileDownloader Files;
        private static readonly HttpClient FileHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        public static User Me;
        public static DateTime StartTime = DateTime.UtcNow;
        public static bool Running = true;
        public static long CommandsReceived = 0;
        public static long MessagesProcessed = 0;
        public static long MessagesReceived = 0;
        public static long TotalPlayers = 0;
        public static long TotalGames = 0;
        public static Random R = new Random();
        public static int MessagesSent = 0;
        public static bool testing = false;
        public static string CurrentStatus = "";
        internal static string RootDirectory
        {
            get
            {
                var path = AppContext.BaseDirectory;;
                return Path.GetDirectoryName(path);
            }
        }
        internal delegate void ChatCommandMethod(Update u, string[] args);
        internal delegate void ChatCallbackMethod(CallbackQuery u, string[] args);
        internal delegate List<InlineQueryResultArticle> InlineQuery(User user, string[] args, XDocument lang);
        internal static HashSet<Models.Commands> Commands = new HashSet<Models.Commands>();
        internal static HashSet<Models.CallBacks> CallBacks = new HashSet<Models.CallBacks>();
        internal static HashSet<Models.Queries> Queries = new HashSet<Models.Queries>();
        internal static string LanguageDirectory => RegHelper.GetPath("LanguagesPath", "Languages");
        internal static string TempLanguageDirectory => RegHelper.GetPath("TempLanguageFilesPath", "TempLanguageFiles");
        internal static string LogDirectory => RegHelper.GetPath("LogPath", "Logs");

        internal static void EnsureLanguageDirectory()
        {
            var bundledDirectory = Path.Combine(AppContext.BaseDirectory, "Languages");
            var languageDirectory = LanguageDirectory;
            Directory.CreateDirectory(languageDirectory);

            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var usesBundledDirectory = string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(bundledDirectory)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(languageDirectory)),
                comparison);

            if (!usesBundledDirectory && Directory.Exists(bundledDirectory))
            {
                foreach (var sourceFile in Directory.GetFiles(bundledDirectory, "*.xml"))
                {
                    var destinationFile = Path.Combine(languageDirectory, Path.GetFileName(sourceFile));
                    if (File.Exists(destinationFile)) continue;

                    var tempFile = Path.Combine(
                        languageDirectory,
                        $".{Path.GetFileName(sourceFile)}.{Guid.NewGuid():N}.tmp");
                    try
                    {
                        File.Copy(sourceFile, tempFile);
                        try
                        {
                            File.Move(tempFile, destinationFile);
                        }
                        catch (IOException) when (File.Exists(destinationFile))
                        {
                        }
                    }
                    finally
                    {
                        if (File.Exists(tempFile)) File.Delete(tempFile);
                    }
                }
            }

            var englishFile = Path.Combine(languageDirectory, "English.xml");
            if (!File.Exists(englishFile))
                throw new FileNotFoundException($"Required language file not found: {englishFile}", englishFile);
        }

        internal static void MonitorLanguageDirectory()
        {
            // Seed from the current contents. Starting at null made the first tick always compare
            // unequal, so every start re-parsed all the XML five seconds in - right into the
            // restart burst.
            string state = null;
            try { state = GetLanguageDirectoryState(); } catch (Exception e) { ErrorReporter.Report(e, "Reading the language directory"); }

            while (true)
            {
                Thread.Sleep(5000);
                try
                {
                    var currentState = GetLanguageDirectoryState();
                    if (currentState == state) continue;
                    Methods.IntialiseLanguages();
                    state = currentState;
                    LogHelper.Info("Languages reloaded from the shared directory");
                }
                catch (Exception e)
                {
                    ErrorReporter.Report(e, "Failed to reload languages");
                }
            }
        }

        private static string GetLanguageDirectoryState()
        {
            return string.Join("\n", Directory.GetFiles(LanguageDirectory, "*.xml")
                .OrderBy(path => path, StringComparer.Ordinal)
                .Select(path =>
                {
                    var file = new FileInfo(path);
                    return $"{file.Name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
                }));
        }

        /// <summary>Chat that startup notices and unhandled errors are reported to.</summary>
        internal static long ErrorChatId => RegHelper.GetLong("ErrorChatId") ?? Constants.Devs[0];

        /// <summary>Redis key holding the last processed update id. Separate per edition.</summary>
#if PREMIUM
        private const string OffsetKey = "bot:last_Premium_update";
#else
        private const string OffsetKey = "bot:last_update";
#endif

        private static readonly CancellationTokenSource _receiverCts = new CancellationTokenSource();
        internal static CancellationToken ShutdownToken => _receiverCts.Token;

        /// <summary>
        /// Stops polling, then lets the queued updates finish before the caller exits. Cancelling
        /// the consumers outright would discard whatever is still queued, and the offset has
        /// already advanced past it.
        /// </summary>
        internal static void StopReceiving()
        {
            _receiverCts.Cancel();
            _updates.Writer.TryComplete();
            try
            {
                Task.WhenAll(_consumers).Wait(TimeSpan.FromSeconds(15));
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Drain on shutdown failed");
            }
            // What was observed since the last minute's flush; FlushAsync never throws.
            PrincipalObserver.FlushAsync().Wait(TimeSpan.FromSeconds(10));
        }

        /// <summary>
        /// Updates are handed to a bounded queue and drained by a fixed set of async consumers.
        /// Previously every update spawned unbounded thread-pool work, so a restart burst starved
        /// the pool instead of degrading. A full queue now blocks the poll loop, which is the
        /// back-pressure we want.
        /// </summary>
        private const int UpdateConsumers = 32;

        // Deliberately modest. The offset advances when an update is received, so anything still
        // queued at a hard kill is lost - a smaller queue bounds that window while still smoothing
        // a restart burst.
        private const int UpdateQueueDepth = 200;

        // Carries when we received the update, so staleness checks in the handlers measure
        // Telegram-to-us latency rather than however long it then sat in this queue.
        private static readonly Channel<(Update Update, DateTime ReceivedAt)> _updates =
            Channel.CreateBounded<(Update, DateTime)>(
            new BoundedChannelOptions(UpdateQueueDepth)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = true
            });

        // Assigned once, before polling starts, so StopReceiving cannot enumerate it mid-build.
        private static Task[] _consumers = Array.Empty<Task>();

        private static void StartUpdateConsumers()
        {
            var started = new Task[UpdateConsumers];
            for (var i = 0; i < UpdateConsumers; i++)
                started[i] = Task.Run(ConsumeUpdatesAsync);
            _consumers = started;
        }

        /// <summary>
        /// Drains the update queue. The loop is supervised: a consumer that dies and is not
        /// replaced silently reduces throughput, and losing all of them would leave the process
        /// alive but deaf, which is worse than crashing. Nothing in here is allowed to escape.
        /// </summary>
        private static async Task ConsumeUpdatesAsync()
        {
            while (true)
            {
                try
                {
                    // No token: once the writer is completed this returns false and we exit
                    // cleanly, having drained whatever was still queued.
                    while (await _updates.Reader.WaitToReadAsync())
                    {
                        while (_updates.Reader.TryRead(out var queued))
                        {
                            // Flows into everything this update dispatches, so any error report
                            // can say which chat and command it came from.
                            ErrorReporter.Current = ErrorContext.From(queued.Update);
                            try
                            {
                                await UpdateHandler.RouteAsync(queued.Update, queued.ReceivedAt);
                            }
                            catch (Exception e)
                            {
                                ErrorReporter.Report(e, $"Update {queued.Update?.Id}");
                            }
                            finally
                            {
                                Interlocked.Increment(ref _updatesHandled);
                            }
                        }
                    }
                    return; // channel completed and empty
                }
                catch (Exception e)
                {
                    ErrorReporter.Report(e, "Update consumer faulted, restarting");
                    // Guard against a fault that reproduces immediately turning this into a spin.
                    try { await Task.Delay(1000); } catch { }
                }
            }
        }

        // Blocking, Telegram-facing work is bounded separately from update routing. If the
        // consumers awaited it, a rate-limited chat could park all of them, fill the queue, and
        // stop the poll loop for every chat at once.
        //
        // Two gates, deliberately. Enforcement can hold a permit for a minute (Bot.Send sleeps out
        // a 429; KickUser makes many blocking calls), so it must not share with work a user is
        // waiting on: Telegram discards an unanswered inline query after about ten seconds, and a
        // callback leaves the button spinning. Sharing one gate would let a single raided group
        // stall every command, button and inline query bot-wide.
        private static readonly Gate _actionGate = new Gate(32);
        private static readonly Gate _interactiveGate = new Gate(64);

        /// <summary>A dispatch gate and its books for /queues: how much work waits for a permit, how much went through.</summary>
        private sealed class Gate
        {
            internal readonly SemaphoreSlim Permits;
            internal readonly int Size;
            internal int Waiting;
            internal long Done;

            internal Gate(int size)
            {
                Size = size;
                Permits = new SemaphoreSlim(size);
            }

            internal QueueStatus.Reading Read()
            {
                var waiting = Volatile.Read(ref Waiting);
                var done = Interlocked.Read(ref Done);
                return new QueueStatus.Reading(waiting, done, $"{Size - Permits.CurrentCount} of {Size} busy, {waiting} waiting, {done} done");
            }
        }

        private static long _updatesHandled;

        /// <summary>The update queue and the two dispatch gates, for /queues and the watchdog (Helpers/QueueStatus).</summary>
        internal static readonly QueueStatus[] QueueStatuses =
        {
            QueueStatus.Watch("updates", () =>
            {
                var waiting = _updates.Reader.Count;
                var handled = Interlocked.Read(ref _updatesHandled);
                return new QueueStatus.Reading(waiting, handled, $"{waiting} waiting (of {UpdateQueueDepth}), {handled} handled");
            }),
            QueueStatus.Watch("actions", () => _actionGate.Read()),
            QueueStatus.Watch("interactive", () => _interactiveGate.Read()),
        };

        /// <summary>
        /// Runs blocking enforcement on the pool without holding up an update consumer, capped so
        /// a raid cannot spawn unbounded concurrent kicks. Fire-and-forget; never throws.
        /// </summary>
        internal static void DispatchAction(Action work, [CallerMemberName] string name = "")
        {
            Run(_actionGate, work, name);
        }

        /// <summary>
        /// As DispatchAction, but for work a user is actively waiting on - commands, callbacks and
        /// inline queries. Separate gate so an enforcement backlog cannot starve it.
        /// </summary>
        internal static void DispatchInteractive(Action work, [CallerMemberName] string name = "")
        {
            Run(_interactiveGate, work, name);
        }

        // Work started by Run, Dispatch and StartService that has not finished yet. Lets the test
        // harness wait until everything an update set off is done; costs one interlocked add per
        // dispatch.
        private static int _inFlight;

        /// <summary>
        /// One piece of dispatched work, for the harness's bookkeeping. Work that ends while a wait
        /// it started is still pending (a Telegram call it did not await, waiting for its slot) stays
        /// counted until that wait is over, so the harness never takes the waiting call for nothing.
        /// </summary>
        internal sealed class WorkUnit
        {
            private int _outstanding;
            private bool _ended;

            internal WorkUnit(string name)
            {
                Name = name;
                Live[this] = 0;
            }

            /// <summary>What dispatched it, for the harness's timeout message.</summary>
            internal string Name { get; }

            /// <summary>Waiting on the clock now.</summary>
            internal bool Waiting => Volatile.Read(ref _outstanding) > 0;

            /// <summary>Keeps the work counted as running until <see cref="WaitEnded"/>, even after it ends.</summary>
            internal void WaitStarted()
            {
                lock (this)
                {
                    if (_ended && _outstanding == 0) Interlocked.Increment(ref _inFlight);
                    _outstanding++;
                }
            }

            internal void WaitEnded()
            {
                lock (this)
                {
                    _outstanding--;
                    if (_ended && _outstanding == 0) Interlocked.Decrement(ref _inFlight);
                }
            }

            internal void End()
            {
                lock (this)
                {
                    _ended = true;
                    if (_outstanding == 0) Interlocked.Decrement(ref _inFlight);
                }
                Live.TryRemove(this, out _);
            }
        }

        // Every piece of dispatched work not yet finished, for the harness's timeout message.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<WorkUnit, byte> Live = new();

        /// <summary>What dispatched work is still running (not waiting on the clock), by name.</summary>
        internal static string Busy()
        {
            return string.Join(", ", Live.Keys.Where(u => !u.Waiting).GroupBy(u => u.Name).Select(g => $"{g.Key} x{g.Count()}"));
        }

        // Set inside dispatched work, so Clock can count it as parked while it waits on the clock.
        private static readonly AsyncLocal<WorkUnit> _unit = new AsyncLocal<WorkUnit>();

        /// <summary>True inside work started by Run, Dispatch or StartService.</summary>
        internal static bool InDispatch => _unit.Value != null;

        /// <summary>The dispatched work this flow belongs to, or null.</summary>
        internal static WorkUnit CurrentWork => _unit.Value;

        /// <summary>
        /// Runs <paramref name="branches"/> at once from dispatched work and waits for all of them. Each counts as work
        /// of its own and the caller as waiting: branches waiting under one count would hide work that still runs, and
        /// the harness would move its clock on too early. Use it instead of Task.WhenAll when the branches wait.
        /// </summary>
        internal static async Task<T[]> AllAsync<T>(IReadOnlyCollection<Func<Task<T>>> branches, [CallerMemberName] string name = "")
        {
            if (branches.Count == 0) return Array.Empty<T>();
            var left = branches.Count;
            Clock.Park();
            return await Task.WhenAll(branches.Select(async branch =>
            {
                Interlocked.Increment(ref _inFlight);
                var unit = new WorkUnit(name);
                _unit.Value = unit;
                try
                {
                    return await branch();
                }
                finally
                {
                    // The caller runs again before the last branch stops counting, so there is no moment between.
                    if (Interlocked.Decrement(ref left) == 0) Clock.Unpark();
                    unit.End();
                }
            }).ToList());
        }

        // Background loops started by StartService; they never finish while the bot runs.
        private static int _services;

        /// <summary>Dispatched work that has not finished, background loops left out. For the harness.</summary>
        internal static int PendingWork => Volatile.Read(ref _inFlight) - Volatile.Read(ref _services);

        /// <summary>Dispatched work started and not finished, background loops included. For the harness.</summary>
        internal static int InFlight => Volatile.Read(ref _inFlight);

        /// <summary>
        /// Waits until no dispatched work is running: everything still in flight is waiting on the
        /// clock (<see cref="Clock.Parked"/>). For the test harness, which then moves its clock on.
        /// </summary>
        internal static async Task WaitIdleAsync(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            // The counts are exact at every moment for work that is dispatched (counted before it is dispatched,
            // and a wait stops being parked inside the timer, or the continuation of the task, that ends it), and a
            // continuation queued but not yet run shows in the thread pool's queue. What neither shows is a moment
            // inside code that has not been dispatched: an await the caller did not keep, a thread just woken. So
            // idle must hold twice, QuietFor apart.
            // The harness waits here thousands of times (each tick of a background loop in a simulated week), so it
            // spins rather than sleeps: Task.Delay(1) took over a millisecond, which made a simulated day cost 6 s.
            var spins = 0;
            while (true)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException(
                        $"{Volatile.Read(ref _inFlight)} dispatched tasks still running, {Clock.Parked} of them waiting on the clock; busy: {Busy()}");
                if (Idle())
                {
                    var quiet = Stopwatch.StartNew();
                    while (quiet.Elapsed < QuietFor) Thread.SpinWait(20);
                    if (Idle()) return;
                }
                if (++spins < 200) await Task.Yield();
                else await Task.Delay(1);
            }
        }

        // How long idle must last to count, in WaitIdleAsync.
        private static readonly TimeSpan QuietFor = TimeSpan.FromMicroseconds(100);

        private static bool Idle() =>
            Volatile.Read(ref _inFlight) <= Clock.Parked && ThreadPool.PendingWorkItemCount == 0;

        /// <summary>
        /// Starts a long-running background loop (the enforcement queue's worker, for one). It
        /// counts as dispatched work for its whole life, so the harness sees it as busy unless it is
        /// waiting on <see cref="Clock"/>. Never throws; a loop that faults is reported and restarted.
        /// </summary>
        internal static void StartService(Func<CancellationToken, Task> loop, CancellationToken stop, [CallerMemberName] string name = "")
        {
            Interlocked.Increment(ref _inFlight);
            Interlocked.Increment(ref _services);
            var unit = new WorkUnit(name);
            _ = Task.Run(async () =>
            {
                _unit.Value = unit;
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        try
                        {
                            await loop(stop);
                            return;
                        }
                        catch (OperationCanceledException) when (stop.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception e)
                        {
                            ErrorReporter.Report(e, "Background loop faulted, restarting", name, "");
                            await Clock.WaitAsync(TimeSpan.FromSeconds(1), stop);
                        }
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _services);
                    unit.End();
                }
            });
        }

        private static void Run(Gate counted, Action work, string name)
        {
            var gate = counted.Permits;
            Interlocked.Increment(ref _inFlight);
            var unit = new WorkUnit(name);
            _ = Task.Run(async () =>
            {
                _unit.Value = unit;
                try
                {
                    try
                    {
                        // Waiting for a permit is waiting on whoever holds it: when they are all
                        // waiting on the clock, so is this.
                        if (!gate.Wait(0))
                        {
                            Interlocked.Increment(ref counted.Waiting);
                            Clock.Park();
                            try { await gate.WaitAsync(); }
                            finally
                            {
                                Clock.Unpark();
                                Interlocked.Decrement(ref counted.Waiting);
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        ErrorReporter.Report(e, "could not be queued", name, "");
                        return;
                    }
                    try
                    {
                        work();
                    }
                    catch (Exception e)
                    {
                        ErrorReporter.Report(e, null, name, "");
                    }
                    finally
                    {
                        gate.Release();
                        Interlocked.Increment(ref counted.Done);
                    }
                }
                finally
                {
                    unit.End();
                }
            });
        }

        /// <summary>
        /// Fire-and-forget background work that can never take the process down. Replaces the
        /// `new Task(...).Start()` idiom, which scheduled on TaskScheduler.Current rather than the
        /// pool and left exceptions to escape through async void.
        ///
        /// Do not add an Action overload: a lambda whose body returns Task binds to either, and
        /// picking Action would silently drop the task - the async void trap again. Wrap sync work
        /// as `() => { work(); return Task.CompletedTask; }` at the call site instead.
        /// </summary>
        internal static void Dispatch(Func<Task> work, [CallerMemberName] string name = "")
        {
            Interlocked.Increment(ref _inFlight);
            var unit = new WorkUnit(name);
            _ = Task.Run(async () =>
            {
                _unit.Value = unit;
                try
                {
                    await work();
                }
                catch (Exception e)
                {
                    ErrorReporter.Report(e, null, name, "");
                }
                finally
                {
                    unit.End();
                }
            });
        }


        /// <summary>
        /// Binds the [Command], [Callback] and [Query] methods by reflection. Idempotent, so the
        /// test harness can call it without Initialize.
        /// </summary>
        internal static void BindHandlers()
        {
            Commands.Clear();
            CallBacks.Clear();
            Queries.Clear();
            //load the commands list
            foreach (var m in typeof(Commands).GetMethods())
            {
                var c = new Models.Commands();
                foreach (var a in m.GetCustomAttributes(true))
                {
                    if (a is Attributes.Command)
                    {
                        var ca = a as Attributes.Command;
                        c.Blockable = ca.Blockable;
                        c.DevOnly = ca.DevOnly;
                        c.GlobalAdminOnly = ca.GlobalAdminOnly;
                        c.GroupAdminOnly = ca.GroupAdminOnly;
                        c.Trigger = ca.Trigger;
                        c.Method = (ChatCommandMethod)m.CreateDelegate(typeof(ChatCommandMethod));
                        c.InGroupOnly = ca.InGroupOnly;
                        c.RequiresReply = ca.RequiresReply;
                        c.UploadAdmin = ca.UploadAdmin;
                        Commands.Add(c);
                    }
                }
            }
            //loadCallbackQuries
            foreach (var m in typeof(CallBacks).GetMethods())
            {
                var c = new Models.CallBacks();
                foreach (var a in m.GetCustomAttributes(true))
                {
                    if (a is Attributes.Callback)
                    {
                        var ca = a as Attributes.Callback;
                        c.Blockable = ca.Blockable;
                        c.DevOnly = ca.DevOnly;
                        c.GlobalAdminOnly = ca.GlobalAdminOnly;
                        c.GroupAdminOnly = ca.GroupAdminOnly;
                        c.Trigger = ca.Trigger;
                        c.Method = (ChatCallbackMethod)m.CreateDelegate(typeof(ChatCallbackMethod));
                        c.InGroupOnly = ca.InGroupOnly;
                        c.RequiresReply = ca.RequiresReply;
                        c.UploadAdmin = ca.UploadAdmin;
                        CallBacks.Add(c);
                    }
                }
            }

            foreach (var m in typeof(Queries).GetMethods())
            {
                var c = new Models.Queries();
                foreach (var a in m.GetCustomAttributes(true))
                {
                    if (a is Attributes.Query)
                    {
                        var ca = a as Attributes.Query;
                        c.Trigger = ca.Trigger;
                        c.DefaultResponse = ca.DefaultResponse;
                        c.Description = ca.Description;
                        c.Title = ca.Title;
                        c.Method = (InlineQuery) m.CreateDelegate(typeof(InlineQuery));
                        Queries.Add(c);
                    }
                }
            }
        }

        public static async Task Initialize(string updateid = null)
        {
#if PREMIUM
            TelegramAPIKey = RegHelper.GetRequired("EnforcerPremiumAPI");
#else
            TelegramAPIKey = RegHelper.GetRequired("EnforcerAPI");
#endif
            var serverUrl = RegHelper.GetRegValue("TelegramServerUrl");
            // RetryCount stays 0: 429s are handled by the gateway, per chat and lane, not by the
            // client sleeping inside a request.
            var client = string.IsNullOrEmpty(serverUrl)
                ? new TelegramBotClient(TelegramAPIKey)
                : new TelegramBotClient(new TelegramBotClientOptions(TelegramAPIKey, serverUrl));
            UseClient(client);
            Files = new TelegramFileDownloader(client, FileHttp,
                TelegramFileDownloader.ResolveFileBaseUrl(RegHelper.GetRegValue("TelegramFileUrl"), serverUrl),
                TelegramAPIKey);

            Me = await Api.GetMe();
            try { Console.Title = $"Enforcer {Me.Username}"; } catch (PlatformNotSupportedException) { }
            LogHelper.Info($"Connected as @{Me.Username}");
            StartTime = DateTime.UtcNow;

            // Resume from the offset we persisted, so a restart neither reprocesses nor skips updates.
            long offset;
            var storedOffset = Redis.db.StringGetAsync(OffsetKey).Result;
            if (!storedOffset.HasValue || !long.TryParse(storedOffset.ToString(), out offset))
                offset = 0;

            LogHelper.Info($"Database offset is {offset}");
            // What is switched on, so a missing setting is seen at the first restart (Detection/Ml).
            Send($"Bot Started:\n{Methods.DisplayNow():hh:mm:ss dd-MM-yyyy}\n{Detection.Ml.Embeddings.Describe().FormatHTML()}", ErrorChatId);
            BindHandlers();
            // The menus Telegram shows, from the commands' attributes; in the background, never in the way.
            Dispatch(CommandMenus.SyncAndReportAsync, "CommandMenus");
            // Reports being followed from before a restart, before the first reply about one comes in.
            await ReportStatus.LoadAsync();

            // Now we can start receiving. ReceiveAsync runs the long-polling loop until cancelled;
            // it restarts internally on transient errors, so no watchdog timer is needed.
            LogHelper.Info($"Starting ID = {offset + 1}");
            var receiverOptions = new ReceiverOptions
            {
                Offset = (int)(offset + 1),
                AllowedUpdates = new[]
                {
                    UpdateType.Message,
                    // Posts edited into spam, for raid detection.
                    UpdateType.EditedMessage,
                    // Joins and leaves with the invite link used; only sent to admins. Raid detection.
                    UpdateType.ChatMember,
                    // The bot's own status and rights, to know at once when an admin fixes them.
                    UpdateType.MyChatMember,
                    // People asking to join; only sent when the bot may invite users (Joins/JoinRequests).
                    UpdateType.ChatJoinRequest,
                    UpdateType.CallbackQuery,
                    UpdateType.InlineQuery,
                    UpdateType.PreCheckoutQuery,
                    UpdateType.ShippingQuery
                }
            };

            StartUpdateConsumers();
            await Api.ReceiveAsync(new EnforcerUpdateHandler(), receiverOptions, ShutdownToken);
        }

        /// <summary>
        /// Queues polled updates for the consumer pool. Replaces the 13.x
        /// OnUpdate/OnInlineQuery/OnCallbackQuery event model.
        /// </summary>
        private sealed class EnforcerUpdateHandler : IUpdateHandler
        {
            public async Task HandleUpdateAsync(ITelegramBotClient botClient, Update update, CancellationToken cancellationToken)
            {
                // Persist the offset here, on the receive thread, so it advances in order. Writing it
                // from the consumers would let a later id land before an earlier update finished and
                // a restart would then skip work.
                Redis.db.StringSetAsync(OffsetKey, update.Id);

                // Blocks the poll loop when the queue is full - that back-pressure is the point.
                // No token: an OperationCanceledException here escapes ReceiveAsync and Initialize,
                // reaching the unhandled handler as a terminating fault, so a planned shutdown
                // would exit(5) and look like a crash to DeployBot. Writer completion ends this.
                try
                {
                    // UTC, like Message.Date: the flood and length checks measure the difference.
                    // DateTime.Now was local time, so on a server not on UTC every message looked
                    // hours old and those checks never ran.
                    await _updates.Writer.WriteAsync((update, Clock.UtcNow), CancellationToken.None);
                }
                catch (ChannelClosedException)
                {
                    // shutting down
                }
            }

            public Task HandleErrorAsync(ITelegramBotClient botClient, Exception exception, HandleErrorSource source,
                CancellationToken cancellationToken)
            {
                ErrorReporter.Report(exception, $"Polling [{source}]");

                // A failing poll must not turn into a tight loop.
                if (source == HandleErrorSource.PollingError)
                    return Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                return Task.CompletedTask;
            }
        }

        internal static void ReplyToCallback(CallbackQuery query, string text = null, bool edit = true, bool showAlert = false, InlineKeyboardMarkup replyMarkup = null)
        {
            //first answer the callback
            Bot.Api.AnswerCallbackQuery(query.Id, edit ? null : text, showAlert).Forget();
            //edit the original message
            if (edit)
                Edit(query, text, replyMarkup);
        }

        internal static Task<Message> Edit(CallbackQuery query, string text, InlineKeyboardMarkup replyMarkup = null)
        {
            return Edit(query.Message.Chat.Id, query.Message.MessageId, text, replyMarkup);
        }

        /// <summary>Replaces a message's text. Plain text unless <paramref name="parseMode"/> says otherwise.</summary>
        internal static Task<Message> Edit(long id, int msgId, string text, InlineKeyboardMarkup replyMarkup = null,
            ParseMode parseMode = ParseMode.None)
        {
            Interlocked.Increment(ref MessagesSent);
            return Bot.Api.EditMessageText(id, msgId, text, parseMode, replyMarkup: replyMarkup);
        }

        /// <summary>
        /// Unwraps the ApiRequestException from a blocking call's AggregateException, if there is one.
        /// Every send path here is synchronous (.Result), so Telegram errors arrive wrapped.
        /// </summary>
        internal static ApiRequestException AsApiError(Exception e)
        {
            if (e is ApiRequestException direct) return direct;
            if (e is AggregateException agg)
                return agg.InnerExceptions.OfType<ApiRequestException>().FirstOrDefault();
            return e?.InnerException as ApiRequestException;
        }

        /// <summary>True when Telegram rejected the send because the bot cannot reach that user or chat.</summary>
        internal static bool IsUnreachable(ApiRequestException api) =>
            api != null && TelegramErrors.Classify(api) == TelegramErrorKind.ChatGone;

        /// <summary>
        /// True for a failure that is an expected outcome rather than an error (TelegramErrors): no rights, removed,
        /// message gone. A send helper drops the message without reporting it; BotRights has already taken note.
        /// </summary>
        internal static bool IsExpected(Exception e)
        {
            var kind = TelegramErrors.Classify(e);
            return kind != TelegramErrorKind.Other && kind != TelegramErrorKind.RateLimited;
        }

        /// <summary>True for a 429, Telegram's or one the gateway answered itself.</summary>
        internal static bool IsRateLimited(ApiRequestException api) => api?.ErrorCode == 429;

        /// <summary>True when the message body failed Telegram's HTML/Markdown parser.</summary>
        internal static bool IsParseFailure(ApiRequestException api)
        {
            return api != null && api.ErrorCode == 400 && api.Message.Contains("can't parse entities");
        }

        private static Message CatchSend(string message, long id, InlineKeyboardMarkup customMenu = null,
            ParseMode parsemode = ParseMode.None, int messageId = -1)
        {
            Message result = null;
            try
            {
                Interlocked.Increment(ref MessagesSent);
                result = Bot.Api.SendMessage(id, message, parsemode,
                    replyParameters: messageId == -1 ? null : new ReplyParameters { MessageId = messageId },
                    replyMarkup: customMenu).Result;
            }
            catch (Exception e) when (IsRateLimited(AsApiError(e)))
            {
                // Rate limited: logged by the gateway, nothing more to do for a fallback send.
            }
            catch (Exception e) when (IsExpected(e))
            {
                // No rights, removed, blocked: an expected outcome, BotRights took note in the gateway.
            }
            catch (Exception e)
            {
                // ErrorReporter talks to the API directly, so this cannot recurse.
                ErrorReporter.Report(e, $"CatchSend to {id} failed");
            }
            return result;
        }

        internal static Message SendToPm(string message, long pmId, long chatId, InlineKeyboardMarkup menu = null,
            ParseMode parseMode = ParseMode.Html, int messageId = -1)
        {
            Message result = null;
            try
            {
                result = Send(message, pmId, menu, parseMode);
            }
            catch (Exception e) when (IsUnreachable(AsApiError(e)))
            {
                // The user has not started the bot (or has blocked it) - point them at it in the group.
                StartMe(chatId, messageId);
                result = null;
            }
            catch (Exception e)
            {
                if (!IsExpected(e)) ErrorReporter.Report(e, $"SendToPm to {pmId} failed, sending in the group instead");
                result = CatchSend(message, chatId, menu, parseMode, messageId);
            }
            return result;
        }

        /// <summary>"You need to start the bot first", with the Start me button, in the group (a reply to <paramref name="messageId"/>).</summary>
        internal static void StartMe(long chatId, int messageId = -1)
        {
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            var startMe = new Menu(1)
            {
                Buttons = new List<InlineButton>
                {
                    new InlineButton(Methods.GetLocaleString(lang, "StartMe"), url:$"https://t.me/{Bot.Me.Username}") { Style = ButtonStyles.Forward }
                }
            };
            if (messageId <= 0)
                Bot.Send(Methods.GetLocaleString(lang, "botNotStarted"), chatId, Key.CreateMarkupFromMenu(startMe));
            else
                Bot.SendReply(Methods.GetLocaleString(lang, "botNotStarted"), chatId, messageId, Key.CreateMarkupFromMenu(startMe));
        }

        /// <summary>
        /// Sends <paramref name="texts"/> to the sender in private, in order, and in a group then says so ("botPm", in
        /// <paramref name="lang"/>) only when they arrived (Daniel, 2026-11-30: a member who had not started the bot got
        /// "start me" and "I have sent you the message" at once). Not started: only "start me", and the rest is not tried.
        /// True when everything arrived in private.
        /// </summary>
        internal static bool SendPrivately(Update update, System.Xml.Linq.XDocument lang, params string[] texts)
        {
            var from = update.Message.From.Id;
            foreach (var text in texts)
            {
                var sent = SendToPm(text, update);
                // Null: not started ("start me" was said); in the group: Telegram refused the private message.
                if (sent == null || sent.Chat.Id != from) return false;
            }
            if (update.Message.Chat.Type != ChatType.Private)
                Bot.SendReply(Methods.GetLocaleString(lang, "botPm"), update);
            return true;
        }

        /// <summary>
        /// Whether <paramref name="userId"/> can be written to in private: a typing notice, which a user who never started
        /// the bot (or blocked it) refuses. For what is not sent through <see cref="SendToPm(string, long, long, InlineKeyboardMarkup, ParseMode, int)"/>
        /// (an extra's file). Anything else Telegram says counts as reachable: the send itself will tell.
        /// </summary>
        internal static bool CanWriteTo(long userId)
        {
            try
            {
                Api.SendChatAction(userId, ChatAction.Typing).GetAwaiter().GetResult();
                return true;
            }
            catch (Exception e) when (IsUnreachable(AsApiError(e)))
            {
                // Expected: they have not started the bot.
                return false;
            }
            catch (Exception e)
            {
                if (!IsExpected(e)) ErrorReporter.Report(e, $"Checking whether {userId} started the bot");
                return true;
            }
        }

        internal static Message SendToPm(string message, Update update, InlineKeyboardMarkup menu = null,
            ParseMode parseMode = ParseMode.Html)
        {
            return SendToPm(message, update.Message.From.Id, update.Message.Chat.Id, menu, parseMode,
                update.Message.MessageId);
        }

        /// <param name="plainText">
        /// Sent unformatted instead of <paramref name="message"/> if Telegram cannot parse the latter, for a
        /// message whose markup would otherwise show as raw tags (a welcome's link to the new member).
        /// </param>
        internal static Message Send(string message, long id,
            InlineKeyboardMarkup customMenu = null, ParseMode parseMode = ParseMode.Html, [CallerMemberName]string parentMethod = "",
            string plainText = null)
        {
            id = AdminChatRun.SendChat(id);
            Message result = null;
            try
            {
                Interlocked.Increment(ref MessagesSent);
                result = Api.SendMessage(id, message, parseMode,
                    linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true },
                    replyMarkup: customMenu).Result;
            }
            catch (Exception e)
            {
                var api = AsApiError(e);

                if (IsRateLimited(api))
                {
                    // The gateway already waited out a short 429 and tried once more. Never sleep
                    // here: that held an enforcement permit for up to a minute.
                    Announcements.Defer(id, message, parseMode, customMenu);
                    result = null;
                }
                else if (IsParseFailure(api))
                {
                    // Send it unformatted rather than losing the message entirely.
                    result = CatchSend(plainText ?? message, id, customMenu, ParseMode.None);
                }
                else if (api != null && api.Message.Contains("message is too long"))
                {
                    result = SendInChunks(message, id);
                }
                else if (IsUnreachable(api))
                {
                    // SendToPm needs to know so it can prompt the user to start the bot.
                    if (parentMethod.Equals("SendToPm")) throw;
                    result = null;
                }
                else if (IsExpected(e))
                {
                    // Muted, no media rights, topic closed, message gone: dropped. BotRights took note in the gateway.
                    result = null;
                }
                else
                {
                    ErrorReporter.Report(e, $"Send to {id} failed");
                    result = null;
                }
            }
            return result;
        }

        /// <summary>
        /// Splits an over-long message on line boundaries and sends each part.
        /// Returns the last message sent, or null if nothing went out.
        /// </summary>
        private static Message SendInChunks(string message, long id, int replyToMessageId = -1)
        {
            const int MaxLength = 4000; // Telegram's limit is 4096; leave room for formatting.
            Message last = null;
            var lines = message.Split('\n');
            var chunk = new StringBuilder();

            foreach (var line in lines)
            {
                if (chunk.Length + line.Length + 1 > MaxLength && chunk.Length > 0)
                {
                    last = CatchSend(chunk.ToString(), id, messageId: replyToMessageId);
                    chunk.Clear();
                }
                chunk.Append(line).Append('\n');
            }
            if (chunk.Length > 0)
                last = CatchSend(chunk.ToString(), id, messageId: replyToMessageId);

            return last;
        }
        internal static Message Send(string message, Update chatUpdate,
            InlineKeyboardMarkup customMenu = null, ParseMode parseMode = ParseMode.Html, [CallerMemberName]string parentMethod = "")
        {
            var id = chatUpdate.Message.Chat.Id;
            return Send(message, id, customMenu, parseMode, parentMethod);
        }

        internal static Message SendReply(string message, Message msg, [CallerMemberName]string parentMethod = "")
        {
            return SendReply(message, msg.Chat.Id, msg.MessageId, parentMethod: parentMethod);
        }
        internal static Message SendReply(string message, long chatid, int msgid, InlineKeyboardMarkup keyboard = null, [CallerMemberName]string parentMethod = "")
        {
            // Here too, not only in the gateway: a message put off by a rate limit is sent again by its chat.
            chatid = AdminChatRun.ReplyChat(chatid, msgid);
            Interlocked.Increment(ref MessagesSent);
            Message result = null;
            try
            {
                result = Api.SendMessage(chatid, message, ParseMode.Html,
                    replyParameters: new ReplyParameters { MessageId = msgid },
                    linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true },
                    replyMarkup: keyboard).Result;
            }
            catch (Exception e)
            {
                var api = AsApiError(e);

                if (IsRateLimited(api))
                {
                    Announcements.Defer(chatid, message, ParseMode.Html, keyboard);
                    result = null;
                }
                else if (IsParseFailure(api))
                {
                    result = CatchSend(message, chatid, keyboard, ParseMode.None, msgid);
                }
                else if (api != null && api.Message.Contains("message is too long"))
                {
                    result = SendInChunks(message, chatid, msgid);
                }
                else if (IsUnreachable(api))
                {
                    if (parentMethod.Equals("SendToPm")) throw;
                    result = null;
                }
                else if (IsExpected(e))
                {
                    // Muted, topic closed, ...: dropped. A deleted message being replied to no longer fails: the
                    // gateway sends every reply with allow_sending_without_reply.
                    result = null;
                }
                else
                {
                    ErrorReporter.Report(e, $"SendReply to {chatid} failed");
                    result = null;
                }
            }
            return result;
        }
        /// <summary>
        /// What a command did to a member (banned, muted, warned, ...): a reply to it. Run from the admin chat, the notice
        /// goes to the group, with its buttons, and the admin chat is told too; run silently, only the admin chat is.
        /// </summary>
        internal static void SendNotice(string message, Update command, InlineKeyboardMarkup keyboard = null)
        {
            var chatId = command.Message.Chat.Id;
            var tellGroup = AdminChatRun.TellGroup(chatId);
            if (tellGroup) Send(message, chatId, keyboard);
            SendReply(message, command, tellGroup ? null : keyboard);
        }

        internal static Message SendReply(string message, Update msg,[CallerMemberName]string parentMethod = "")
        {            
            return SendReply(message, msg.Message.Chat.Id, msg.Message.MessageId, parentMethod:parentMethod);
        }
        internal static Message SendReply(string message, Update msg, InlineKeyboardMarkup keyboard, [CallerMemberName]string parentMethod = "")
        {
            return SendReply(message, msg.Message.Chat.Id, msg.Message.MessageId, keyboard, parentMethod);
        }

        // ---------------------------------------------------------------------------------------
        // Async twins of the send helpers, for the update hot path. The sync versions above stay
        // for the command handlers, which are offloaded to the pool anyway. Calling a blocking
        // Send from an async handler would park a consumer for the whole Telegram round-trip and
        // undo the point of the conversion.
        // ---------------------------------------------------------------------------------------

        private static async Task<Message> CatchSendAsync(string message, long id, InlineKeyboardMarkup customMenu = null,
            ParseMode parsemode = ParseMode.None, int messageId = -1)
        {
            try
            {
                Interlocked.Increment(ref MessagesSent);
                return await Api.SendMessage(id, message, parsemode,
                    replyParameters: messageId == -1 ? null : new ReplyParameters { MessageId = messageId },
                    replyMarkup: customMenu);
            }
            catch (Exception e) when (IsRateLimited(AsApiError(e)))
            {
                // Rate limited: logged by the gateway, nothing more to do for a fallback send.
                return null;
            }
            catch (Exception e) when (IsExpected(e))
            {
                // No rights, removed, blocked: an expected outcome, BotRights took note in the gateway.
                return null;
            }
            catch (Exception e)
            {
                // ErrorReporter talks to the API directly, so this cannot recurse.
                ErrorReporter.Report(e, $"CatchSendAsync to {id} failed");
                return null;
            }
        }

        internal static async Task<Message> SendAsync(string message, long id,
            InlineKeyboardMarkup customMenu = null, ParseMode parseMode = ParseMode.Html)
        {
            id = AdminChatRun.SendChat(id);
            try
            {
                Interlocked.Increment(ref MessagesSent);
                return await Api.SendMessage(id, message, parseMode,
                    linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true },
                    replyMarkup: customMenu);
            }
            catch (Exception e)
            {
                var api = AsApiError(e);

                if (IsRateLimited(api))
                {
                    Announcements.Defer(id, message, parseMode, customMenu);
                    return null;
                }
                if (IsParseFailure(api))
                {
                    // Send it unformatted rather than losing the message entirely.
                    return await CatchSendAsync(message, id, customMenu, ParseMode.None);
                }
                if (IsExpected(e))
                {
                    // Removed, muted, blocked: dropped. BotRights took note in the gateway.
                    return null;
                }

                ErrorReporter.Report(e, $"SendAsync to {id} failed");
                return null;
            }
        }

        internal static Task<Message> SendAsync(string message, Update chatUpdate,
            InlineKeyboardMarkup customMenu = null, ParseMode parseMode = ParseMode.Html)
        {
            return SendAsync(message, chatUpdate.Message.Chat.Id, customMenu, parseMode);
        }


        /// <summary>
        /// Deletes a message through the enforcement queue. True once it is gone or certain to go;
        /// a message already gone counts as deleted. Throws when the bot may not delete it, as it
        /// always did.
        /// </summary>
        public static Boolean DeleteMessage(long chatId, int msgid)
        {
            chatId = AdminChatRun.MessageChat(chatId, msgid);
            var result = Enforcement.EnforcementQueue.Run(Enforcement.EnforcementJob.Delete(chatId, msgid));
            if (result.Succeeded) return true;
            // Refused without asking Telegram (the bot lacks its rights there): said the way Telegram would, so callers
            // and the error reporter treat it as the expected outcome it is.
            throw result.Error ?? (result.Refusal == Enforcement.Refusal.BotNotAdmin
                ? new KnownRefusalException("Bad Request: not enough rights to delete messages (known to the bot)", 400)
                : new InvalidOperationException($"Deleting {msgid} in {chatId}: {result.Refusal}"));
        }

        public static void DeleteLastWelcomeMessage(long ChatId, int msgid)
        {
            int lastWelcomeMessageId = (int)Redis.db.StringGetAsync($"chat:{ChatId}:lastwelcome").Result;
            // The bot may not delete there (extra-only): the old welcome stays, and nothing fails.
            if (GroupConfigs.For(ChatId).Flag(Data.ConfigFlag.DeleteLastWelcome) && BotRights.MayDelete(ChatId) != false)
            {
                
                Redis.db.StringSetAsync($"chat:{ChatId}:lastwelcome", $"{msgid}");
                DeleteMessage(ChatId, lastWelcomeMessageId);
            }  
        }

        public static void SendInvoice(long userId, string title, string description, string callbackKey, LabeledPrice[] labeledPrices)
        {
            try
            {
                Api.SendInvoice(userId, title, description,
                    payload: Guid.NewGuid().ToString(),
                    currency: Constants.paymentCurrency,
                    prices: labeledPrices,
                    providerToken: Constants.PaymentProviderToken,
                    needEmail: true).Wait();
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Failed to send invoice to {userId}");
                Bot.CatchSend("Sorry, something went wrong creating your invoice. Please try again.", userId);
            }
        }

    }

    internal static class Redis
    {
        private static ConnectionMultiplexer _redis;
        private static IDatabase _db;

        /// <summary>
        /// Connection is established lazily by Start(). It must not happen in a static field
        /// initializer: a failure there surfaces as a TypeInitializationException from whichever
        /// unrelated line first touches this class, with nothing logged.
        /// </summary>
        public static IDatabase db
        {
            get
            {
                if (_db == null)
                    throw new InvalidOperationException("Redis.Start() must succeed before the database is used.");
                return _db;
            }
        }

        /// <summary>Points Redis.db at a stand-in, for the test harness. Never called by the bot.</summary>
        internal static void UseForTests(IDatabase database) => _db = database;

        public static void SaveRedis()
        {
            var endpoint = _redis.GetEndPoints().FirstOrDefault();
            if (endpoint == null) return;
            _redis.GetServer(endpoint).Save(SaveType.BackgroundSave);
        }

        public static bool Start()
        {
            try
            {
                if (_redis == null || !_redis.IsConnected)
                {
                    var connectionString = RegHelper.GetRequired("RedisConnection");
                    var options = ConfigurationOptions.Parse(connectionString);
                    var password = RegHelper.GetRegValue("RedisPassword");
                    if (!string.IsNullOrEmpty(password))
                        options.Password = password;
                    options.AllowAdmin = true;          // required for the BGSAVE in SaveRedis()
                    options.AbortOnConnectFail = false; // survive Redis restarting under us

                    // Supply timeouts only where the connection string is silent, so operator tuning
                    // in the systemd unit still wins. The 5s SE.Redis default is too tight for a
                    // shared instance under a restart burst.
                    var declared = new HashSet<string>(
                        connectionString.Split(',')
                            .Select(part => part.Split('=')[0].Trim())
                            .Where(name => name.Length > 0),
                        StringComparer.OrdinalIgnoreCase);

                    if (!declared.Contains("connectTimeout")) options.ConnectTimeout = 15000;
                    if (!declared.Contains("syncTimeout")) options.SyncTimeout = 15000;
                    if (!declared.Contains("asyncTimeout")) options.AsyncTimeout = 15000;
                    if (!declared.Contains("connectRetry")) options.ConnectRetry = 3;
                    if (!declared.Contains("keepAlive")) options.KeepAlive = 60;
                    options.ReconnectRetryPolicy = new ExponentialRetry(1000);

                    // The instance is shared with blackwolf; without this CLIENT LIST cannot tell
                    // the consumers apart.
                    if (!declared.Contains("name"))
#if PREMIUM
                        options.ClientName = "enforcer-premium";
#else
                        options.ClientName = "enforcer-normal";
#endif

                    _redis = ConnectionMultiplexer.Connect(options);
                    _db = _redis.GetDatabase(Constants.EnforcerDb);
                }

                return _db.StringSet("testWrite", "trying");
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Redis connection failed");
                return false;
            }
        }
    }
}
