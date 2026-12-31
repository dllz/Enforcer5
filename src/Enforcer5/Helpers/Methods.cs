using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Enforcer5.Actions;
using Enforcer5.Data;
using Enforcer5.Enforcement;
using Enforcer5.Helpers;
using Enforcer5.Models;
using Newtonsoft.Json;
using StackExchange.Redis;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
#pragma warning disable CS4014
namespace Enforcer5.Helpers
{
    public static class Methods
    {
        private static TimeZoneInfo _displayZone;

        /// <summary>
        /// Current time in the configured display timezone (DisplayTimeZone, default Europe/Amsterdam).
        /// For display only - all scheduling and expiry logic uses UTC.
        /// </summary>
        public static DateTime DisplayNow() => ToDisplay(DateTime.UtcNow);

        /// <summary><paramref name="utc"/> in the display timezone (DisplayTimeZone). For display only.</summary>
        public static DateTime ToDisplay(DateTime utc)
        {
            if (_displayZone == null)
            {
                var id = RegHelper.GetRegValue("DisplayTimeZone") ?? "Europe/Amsterdam";
                try
                {
                    _displayZone = TimeZoneInfo.FindSystemTimeZoneById(id);
                }
                catch (Exception e)
                {
                    ErrorReporter.Report(e, $"Unknown DisplayTimeZone '{id}', falling back to UTC");
                    _displayZone = TimeZoneInfo.Utc;
                }
            }
            return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), _displayZone);
        }

        /// <summary>The link of a public group; null for a private one.</summary>
        internal static string PublicLink(Chat chat) =>
            string.IsNullOrEmpty(chat.Username) ? null : $"https://t.me/{chat.Username}";

        public static string GetChatMessageLink(long chatId, string messageId, string chatLink = null, string username = null)
        {
            var stringId = chatId.ToString();
            var idArray = stringId.ToCharArray();
            if(idArray[0] == '-' && idArray[1] == '1' && idArray[2] == '0' && idArray[3] == '0')
            {
                stringId = stringId.Substring(4);
                return $"https://t.me/c/{stringId}/{messageId}";
            }
            if(username != null)
            {
                return $"http://t.me/{username}/{messageId}";
            }
            if(chatLink != null)
            {
                return chatLink;
            }
            return "";           
        }

        /// <summary>
        /// Kicks the user (a ban lifted straight away) and records it in the sanction history.
        /// <paramref name="actorId"/> is the admin who asked for it, null when Enforcer acts on its
        /// own; <paramref name="trigger"/> is the warn that reached the maximum, for a max-warns kick.
        /// <paramref name="record"/> false leaves it out of the history (/kickme); <paramref name="report"/>
        /// is the report it was taken from.
        /// </summary>
        internal static bool KickUser(long chatId, long userId, XDocument doc, string reason = null, long? actorId = null,
            WarningRef trigger = null, bool record = true, ReportRef report = null, ActionSource? source = null,
            string stat = null, string logLine = null)
        {
            // A ban lifted at once, through the enforcement queue: two calls, retried until Telegram
            // has taken them. It used to be a ban, up to ten membership checks and ten unbans.
            var result = ActionSeam.Run(new ActionRequest
            {
                Kind = ActionKind.Kick, ChatId = chatId, TargetId = userId, ActorId = actorId,
                Source = source ?? SourceOf(actorId, report), Reason = reason, Trigger = trigger, Report = report,
                Record = record, Stat = stat, Log = ActionLogEntry.Bot(logLine)
            });
            return Answered(result.Enforcement, chatId, doc, "cannotbanadmin");
        }

        /// <summary>
        /// The source of an action whose caller did not give one: worked out from the update being handled
        /// (<see cref="ActionSources.Derive"/>). The bot's own checks pass theirs.
        /// </summary>
        private static ActionSource SourceOf(long? actorId, ReportRef report) =>
            ActionSources.Derive(ErrorReporter.Current?.Update, actorId, report != null);

        /// <summary>
        /// Tells the chat why a job was refused, as the code calling Telegram directly used to, and
        /// says whether it went through (or certainly will). <paramref name="targetIsAdminKey"/> is
        /// the string for "that is an admin"; null says nothing.
        /// </summary>
        private static bool Answered(EnforcementResult result, long chatId, XDocument doc, string targetIsAdminKey, bool quiet = false)
        {
            if (result.Succeeded) return true;
            if (quiet) return false;
            switch (result.Refusal)
            {
                case Refusal.BotNotAdmin:
                    // Removed, or muted (it then leaves unless it is an admin): nothing to say there. Otherwise at most
                    // every 3 hours, for every way it comes up (Daniel, 2026-11-06; it was every 10 minutes).
                    var toldIn = AdminChatRun.AnswerChat(chatId);
                    if (toldIn == chatId && (BotRights.CannotPost(chatId) || !MutedGroups.MayTellNotAdmin(chatId))) break;
                    Bot.Send(GetLocaleString(doc, "botNotAdmin"), toldIn);
                    break;
                case Refusal.TargetIsAdmin:
                    if (targetIsAdminKey != null) Bot.Send(GetLocaleString(doc, targetIsAdminKey), AdminChatRun.AnswerChat(chatId));
                    break;
                case Refusal.NotFound:
                    // The person is not (or no longer) in the chat: nothing to tell.
                    break;
                case Refusal.Blocked:
                    // An action hook's own words, if it had any.
                    if (!string.IsNullOrEmpty(result.Error?.Message)) Bot.Send(result.Error.Message, AdminChatRun.AnswerChat(chatId));
                    break;
                default:
                    if (result.Error != null) SendError(result.Error, AdminChatRun.AnswerChat(chatId), doc);
                    break;
            }
            return false;
        }

        // Not async void: an exception escaping one of these would reach the thread pool unhandled
        // and terminate the process. Neither method ever awaited anything.
        public static void SendError(string exception, Message updateMessage, XDocument doc)
        {
            try
            {
                 Bot.SendReply(GetLocaleString(doc, "Error", exception), updateMessage);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Sending an error reply");
            }
        }

        public static void SendError(Exception exceptionInnerException, long chatid, XDocument doc)
        {
            // A 429 means the chat is rate limited: posting about it would only add to that. An expected refusal (no
            // rights, removed, message gone: TelegramErrors) is said where it is handled, in the group's language, or
            // needs no words; Telegram's English text for it was posted into groups until 2026-11-06.
            if (TelegramErrors.Classify(exceptionInnerException) != TelegramErrorKind.Other) return;
            object[] arguments =
                {
                    exceptionInnerException.Message
                };
            try
            {
                 Bot.Send(GetLocaleString(doc, "Error", arguments), chatid);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Sending an error message to {chatid}");
            }
        }
        public static string FormatHTML(this string str)
        {
            return str?.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        public static Language GetGroupLanguage(User user) =>
            LanguageForCode(Program.LangaugeList, user.LanguageCode) ?? Program.LangaugeList.FirstOrDefault(x => x.Name == "English");

        /// <summary>
        /// The language file for a Telegram language code ("de", "pt-br", "zh-hans"): the file with that exact code, else
        /// one with the same primary code ("zh" of "zh-hans" finds "zh-yue-hk"), the shortest code first so a plain variant
        /// wins over a regional one. Null when none fits. Files without a code are skipped: the Mandarin and Spanish files had
        /// none, and matching on them threw for every "zh" and "zh-hans" user (2026-11-05). Pure, for tests.
        /// </summary>
        internal static Language LanguageForCode(IEnumerable<Language> languages, string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return null;
            code = code.Trim().ToLowerInvariant();
            var coded = languages.Where(l => !string.IsNullOrEmpty(l.IEFT)).ToList();
            var exact = coded.FirstOrDefault(l => l.IEFT == code);
            if (exact != null) return exact;
            static string Primary(string c) => c.Split('-', '_')[0];
            var primary = Primary(code);
            return coded.Where(l => Primary(l.IEFT) == primary).OrderBy(l => l.IEFT.Length).FirstOrDefault();
        }

        /// <summary>
        /// chat id -> configured language name (null when unset). This lookup used to be a blocking
        /// Redis read on nearly every handler path, several times per message.
        ///
        /// Entries expire so the other edition stays visible: normal and premium are separate
        /// processes against the same Redis, and a group running both would otherwise never see a
        /// language change made through the other bot. A local write updates the entry immediately.
        /// </summary>
        private static readonly ConcurrentDictionary<long, (string Name, DateTime Expires)> _chatLanguage =
            new ConcurrentDictionary<long, (string, DateTime)>();

        private static readonly TimeSpan LanguageCacheTtl = TimeSpan.FromMinutes(5);

        private static bool TryGetCachedLanguage(long chatId, out string name)
        {
            name = null;
            if (!_chatLanguage.TryGetValue(chatId, out var entry)) return false;
            if (entry.Expires < DateTime.UtcNow) return false;
            name = entry.Name;
            return true;
        }

        // One entry per chat the bot has ever seen. Bounded for the same reason the migration
        // caches are - nothing else evicts from it. Size is tracked with a counter because
        // ConcurrentDictionary.Count takes every bucket lock, and this is a hot path.
        private const int LanguageCacheLimit = 100000;
        private static int _chatLanguageCount;

        internal static void ResetForTests()
        {
            _chatLanguage.Clear();
            Volatile.Write(ref _chatLanguageCount, 0);
        }

        private static string CacheLanguage(long chatId, RedisValue value)
        {
            var name = value.HasValue ? value.ToString() : null;
            var entry = (name, DateTime.UtcNow.Add(LanguageCacheTtl));
            if (_chatLanguage.ContainsKey(chatId))
            {
                _chatLanguage[chatId] = entry; // refresh in place, no growth
            }
            else if (Volatile.Read(ref _chatLanguageCount) < LanguageCacheLimit &&
                     _chatLanguage.TryAdd(chatId, entry))
            {
                Interlocked.Increment(ref _chatLanguageCount);
            }
            return name;
        }

        private static string ReadChatLanguage(long chatId)
        {
            // A group's language is in its config (PostgreSQL since rollout step 15, in memory); a private chat's stays
            // in Redis for now.
            if (chatId < 0) return GroupConfigs.For(chatId).Text(ContentKind.Language);
            if (TryGetCachedLanguage(chatId, out var cached)) return cached;
            return CacheLanguage(chatId, Redis.db.StringGetAsync($"chat:{chatId}:language").Result);
        }

        internal static async Task<string> ReadChatLanguageAsync(long chatId)
        {
            if (chatId < 0) return (await GroupConfigs.GetAsync(chatId)).Text(ContentKind.Language);
            if (TryGetCachedLanguage(chatId, out var cached)) return cached;
            return CacheLanguage(chatId, await Redis.db.StringGetAsync($"chat:{chatId}:language"));
        }

        /// <summary>Maps a stored language name onto the in-memory snapshot, falling back to English.</summary>
        internal static Language ResolveLanguage(string name)
        {
            if (!string.IsNullOrEmpty(name))
            {
                var res = Program.LangaugeList.FirstOrDefault(x => x.Name == name);
                if (res != null) return res;
            }
            return Program.LangaugeList.FirstOrDefault(x => x.Name == "English");
        }

        public static Language GetGroupLanguage(Message uMessage, bool InGroupOnly)
        {
            if (InGroupOnly)
            {
                return ResolveLanguage(ReadChatLanguage(uMessage.Chat.Id));
            }
            else if (uMessage.From.LanguageCode != null)
            {
                return LanguageForCode(Program.LangaugeList, uMessage.From.LanguageCode) ?? GetGroupLanguage(uMessage.Chat.Id);
            }
            else
            {
                return ResolveLanguage(ReadChatLanguage(uMessage.Chat.Id));
            }

        }



        /// <summary>
        /// The commands /help and /helplist name: every hcommand string of <paramref name="file"/>, without the dev-only
        /// commands (Daniel, 2026-11-05: players saw /recovery, /nsfwscan and the like). /help on one of those still answers.
        /// </summary>
        internal static string GetHelpList(XDocument file) =>
            string.Join("\n", HelpKeys(file).Where(trigger => !DevOnlyTriggers.Contains(trigger)));

        /// <summary>Every command <paramref name="file"/> has an hcommand string for.</summary>
        internal static IEnumerable<string> HelpKeys(XDocument file) =>
            file.Descendants("string").Select(x => x.Attribute("key").Value).Where(k => k.Contains("hcommand"))
                .Select(k => k.Substring(k.IndexOf("hcommand", StringComparison.Ordinal) + "hcommand".Length));

        /// <summary>The triggers of the dev-only commands, lower case. Their help is English only (English.xml).</summary>
        internal static readonly HashSet<string> DevOnlyTriggers = new(
            typeof(Commands).GetMethods()
                .SelectMany(m => m.GetCustomAttributes(typeof(Attributes.Command), false).Cast<Attributes.Command>())
                .Where(c => c.DevOnly).Select(c => c.Trigger.ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);

        public static Language GetGroupLanguage(long chatId)
        {
            return ResolveLanguage(ReadChatLanguage(chatId));
        }

        /// <summary>Async twin for the update hot path; usually served from the cache.</summary>
        internal static async Task<Language> GetGroupLanguageAsync(long chatId)
        {
            return ResolveLanguage(await ReadChatLanguageAsync(chatId));
        }

        public static void IntialiseLanguages()
        {
            var languages = new List<Language>();
            foreach (var language in Directory.GetFiles(Bot.LanguageDirectory, "*.xml"))
            {
                Console.WriteLine($"Adding language {language}");
                try
                {
                    languages.Add(new Language(language));
                }
                catch (Exception e)
                {
                    ErrorReporter.Report(e, $"Loading language file {language}");
                }
            }
            if (!languages.Any(x => x.Name == "English"))
                throw new InvalidOperationException($"No valid English language file found in {Bot.LanguageDirectory}");
            Interlocked.Exchange(ref Program.LangaugeList, languages);
            Console.WriteLine($"{languages.Count} languages added");
        }

        /// Gets the matching language string and formats it with parameters
        /// </summary>
        /// <param name="file">The XML File</param>
        /// <param name="key">The XML Key of the string needed</param>
        /// <param name="args">Any arguments to fill the strings {0} {n}</param>
        /// <returns></returns>

        public static string GetLocaleString(XDocument file, string key, params object[] args)
        {
            if (args.Length > 0)
            {
                try
                {
                    for (int i = 0; i < args.Length; i++)
                    {
                        args[i] = args[i].ToString().FormatHTML();
                    }
                }   
                catch (Exception e)
                {
                    ErrorReporter.Report(e, $"Formatting arguments for string {key}");
                }
            }
            try
            {
                var stringsers = file.Descendants("string");
                XElement strings = null;
                foreach (var entry in stringsers)
                {
                    if (entry.Attribute("key").Value.Equals(key))
                    {
                        strings = entry;
                    }
                }
                if (strings != null)
                {
                    var values = strings.Descendants("value");
                    var step1 = String.Format(values.FirstOrDefault().Value, args);
                    step1 = step1.Replace("\\n", Environment.NewLine);
                    return step1;
                }
                else
                {
                    throw new Exception($"Error getting string {key} with parameters {(args != null && args.Length > 0 ? args.Aggregate((a, b) => a + "," + b.ToString()) : "none")}");
                }
            }
            catch (Exception e)
            {
                // Not an error yet: the key may simply be untranslated, so fall back to English.
                // If that fails too, the throw below names the key and the caller reports it.
                try
                {
                    //try the english string to be sure
                    var strings =
                        Program.LangaugeList.FirstOrDefault(x => x.Name == "English").Doc.Descendants("string").FirstOrDefault(x => x.Attribute("key")?.Value == key);
                    var values = strings?.Descendants("value");
                    if (values != null)
                    {
                        // ReSharper disable once AssignNullToNotNullAttribute
                        var step1 = String.Format(values.FirstOrDefault().Value, args);
                        step1 = step1.Replace("\\n", Environment.NewLine);
                        return step1;
                    }
                    else
                        throw new Exception("Cannot load english string for fallback");
                }
                catch
                {
                    throw new Exception(
                        $"Error getting string {key} with parameters {(args != null && args.Length > 0 ? args.Aggregate((a, b) => a + "," + b.ToString()) : "none")}",
                        e);
                }
            }
        }

        public static string GetLocaleStringNoFormat(XDocument file, string key, params object[] args)
        {
            try
            {
                var strings = file.Descendants("string").FirstOrDefault(x => x.Attribute("key")?.Value == key);
                if (strings != null)
                {
                    var values = strings.Descendants("value");
                    var step1 = String.Format(values.FirstOrDefault().Value, args);
                    step1 = step1.Replace("\\n", Environment.NewLine);
                    return step1;
                }
                else
                {
                    throw new Exception($"Error getting string {key} with parameters {(args != null && args.Length > 0 ? args.Aggregate((a, b) => a + "," + b.ToString()) : "none")}");
                }
            }
            catch (Exception e)
            {
                // Not an error yet: the key may simply be untranslated, so fall back to English.
                // If that fails too, the throw below names the key and the caller reports it.
                try
                {
                    //try the english string to be sure
                    var strings =
                        Program.LangaugeList.FirstOrDefault(x => x.Name == "English").Doc.Descendants("string").FirstOrDefault(x => x.Attribute("key")?.Value == key);
                    var values = strings?.Descendants("value");
                    if (values != null)
                    {
                        // ReSharper disable once AssignNullToNotNullAttribute
                        var step1 = String.Format(values.FirstOrDefault().Value, args);
                        step1 = step1.Replace("\\n", Environment.NewLine);
                        return step1;
                    }
                    else
                        throw new Exception("Cannot load english string for fallback");
                }
                catch
                {
                    throw new Exception(
                        $"Error getting string {key} with parameters {(args != null && args.Length > 0 ? args.Aggregate((a, b) => a + "," + b.ToString()) : "none")}",
                        e);
                }
            }
        }

        public static string GetNick(Message msg, string[] args, bool sender = false, long userid = 0)
        {
            if (sender)
            {
                return Ids.Named(msg.From.Id, msg.From.FirstName);
            }
            if (msg.ReplyToMessage != null)
            {
                return Ids.Named(msg.ReplyToMessage.From.Id, msg.ReplyToMessage.From.FirstName);
            }
            if (userid != 0)
            {
                return Ids.Named(userid, Redis.db.HashGetAsync($"user:{userid}", "name").Result);
            }
            else
            {
                return "Enforcer";
            }
        }

        public static string GetNick(Message msg, string[] args, long userid = 0, bool sender = false)
        {
            if (sender)
            {
                return Ids.Named(msg.From.Id, msg.From.FirstName);
            }
            if (msg.ReplyToMessage != null)
            {
                return Ids.Named(msg.ReplyToMessage.From.Id, msg.ReplyToMessage.From.FirstName);
            }
            if (userid != 0)
            {
                return Ids.Named(userid, Redis.db.HashGetAsync($"user:{userid}", "name").Result);
            }
            else
            {
                return "Enforcer";
            }
        }

        /// <summary>
        /// The member a command named by argument (an id, a mention or an @username), per update, so
        /// <see cref="Commands.Service.LogCommand(Update, string)"/> can log who it was about. Without it the
        /// log channel only had the command text, and a post like "/warn @name" could not be matched to a
        /// member once the username changed (the 2026 Redis recovery lost warns that way).
        /// </summary>
        private static readonly ConditionalWeakTable<Update, StrongBox<long>> ArgTargets = new();

        internal static long? ArgTarget(Update update) =>
            update != null && ArgTargets.TryGetValue(update, out var box) ? box.Value : null;

        public static long GetUserId(Update update, string[] args)
        {
            var id = ResolveUserId(update, args, out var fromArgs);
            if (fromArgs) ArgTargets.AddOrUpdate(update, new StrongBox<long>(id));
            return id;
        }

        private static long ResolveUserId(Update update, string[] args, out bool fromArgs)
        {
            fromArgs = false;
            if (update.Message.NewChatMember != null)
            {
                return update.Message.NewChatMember.Id;
            }
            if (update.Message.ReplyToMessage != null)
            {
                return update.Message.ReplyToMessage.From.Id;
            }
            if (args.Length == 2)
            {
                
                if (!string.IsNullOrEmpty(args[1]))
                {
                    fromArgs = true;
                    long id;
                    if (long.TryParse(args[1], out id))
                    {
                        return id;
                    }
                    if (args[1].Contains(' ') && long.TryParse(args[1].Split(' ')[0], out id))
                    {
                        return id;
                    }
                    var username = (update.Message.Entities ?? Array.Empty<MessageEntity>()).Where(x => x.Type == MessageEntityType.TextMention).ToArray();
                    if (username.Length > 0)
                    {
                        return username[0].User.Id;
                    }

                    return ResolveIdFromusername(args[1], update.Message.Chat.Id);
                }
                else
                {
                    return update.Message.From.Id;
                }
            }
            else
            {
                return update.Message.From.Id;
            }
        }

        public static string GetName(long userid)
        {
            return ((string)Redis.db.HashGetAsync($"user:{userid}", "name").Result).FormatHTML();
        }

        public static long ResolveIdFromusername(string s, long chatId = 0)
        {
            if (!s.StartsWith("@"))
                throw new Exception("UnableToResolveUsername");
            s = s.ToLower();
            if (s.Contains(' ')) s = s.Split(' ')[0];
            var userid = Redis.db.HashGetAsync($"bot:usernames", s).Result;
            var id = 0L;
            if (long.TryParse(userid.ToString(), out id))
            {
                return id;
            }
            else
            {
                throw new Exception("UnableToResolveUsername");
            }
        }

        public static void SaveBan(long userId, string banType)
        {
            Redis.db.HashIncrementAsync($"ban:{userId}", banType);
        }

        public static bool IsGroupAdmin(Update update)
        {
            return IsGroupAdmin(update.Message.From.Id, update.Message.Chat.Id);
        }

        /// <summary>
        /// An admin of the group by Telegram (<see cref="AdminDirectory"/>, at most a minute old and
        /// updated at once when someone is promoted or demoted), or elevated there by an admin
        /// (<c>chat:{group}:adminses:{user}</c> = true, written by /elevate). Anonymous admins post as
        /// GroupAnonymousBot, which counts.
        /// </summary>
        public static bool IsGroupAdmin(long user, long group) => IsGroupAdminAsync(user, group).GetAwaiter().GetResult();

        /// <inheritdoc cref="IsGroupAdmin(long, long)"/>
        internal static async Task<bool> IsGroupAdminAsync(long user, long group)
        {
            if (user == 1087968824) return true;
            // Only "true" means anything: older code also cached "false" here for five minutes, and
            // /deelevate wrote a permanent "false" that hid a real admin promoted later.
            var elevated = await Redis.db.StringGetAsync($"chat:{group}:adminses:{user}");
            if (elevated.Equals("true")) return true;
            // Elevated for good (a moderator, PostgreSQL since rollout step 14): adminses is only its cache.
            if (await Roles.ContainsAsync(group, RoleList.Moderator, user)) return true;
            try
            {
                if (await AdminDirectory.IsAdminAsync(group, user) is { } known) return known;
                // Telegram has never listed the admins here: ask about this one member.
                var member = await Bot.Api.GetChatMember(group, user);
                return member.Status is ChatMemberStatus.Administrator or ChatMemberStatus.Creator;
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Checking whether {user} is admin in {group}");
                return false;
            }
        }

        /// <summary>
        /// Who may run the bot in the group: its admins, and global admins and devs in every group (Daniel, 2026-12-28).
        /// For what someone asks the bot to do; whom the checks leave alone is <see cref="IsGroupAdmin(long, long)"/>.
        /// </summary>
        internal static bool MayManage(long user, long group) =>
            IsGlobalAdmin(user) || Constants.Devs.Contains(user) || IsGroupAdmin(user, group);

        public static bool IsGlobalAdmin(long id)
        {
            return Constants.GlobalAdmins.Contains(id);
        }

        public static string GetAdminList(Message message, XDocument lang)
        {
            return GetAdminList(message.Chat.Id, lang);
        }

        public static string GetAdminList(long groupid, XDocument lang)
        {
            // Names only, never mentions: a list of every admin must not notify every admin (Daniel, 2026-11-30); and it may
            // be sent in private, where the gateway would link them.
            var chatAdmins = AdminDirectory.Get(groupid) ?? Bot.Api.GetChatAdministrators(groupid).Result;
            string creater = "Unknown";
            string adminList = "";
            foreach (var member in chatAdmins)
            {
                if (member.Status.Equals(ChatMemberStatus.Administrator))
                {
                    adminList = $"{adminList}\n{member.User.FirstName}";
                }
                else if (member.Status.Equals(ChatMemberStatus.Creator))
                {
                    creater = member.User.FirstName;
                }
            }
            return Methods.GetLocaleString(lang, "adminList", creater, adminList);
        }

        public static string GetAbout(long chatId, XDocument lang)
        {
            var about = GroupConfigs.For(chatId).Text(ContentKind.About);
            if (about != null)
            {
                return GetLocaleStringNoFormat(lang, "about", about);
            }
            else
            {
                return GetLocaleString(lang, "noAbout");
            }
        }

        public static string  GetRules(long chatId, XDocument lang)
        {
            var rules = GroupConfigs.For(chatId).Text(ContentKind.Rules);
            if (rules != null)
            {
                return GetLocaleStringNoFormat(lang, "rules", rules);
            }
            else
            {
                return GetLocaleString(lang, "noRules");
            }
        }

        public static bool SendInPm(Message updateMessage, string rules)
        {
            var config = GroupConfigs.For(updateMessage.Chat.Id);
            return rules switch
            {
                "Rules" => config.Flag(ConfigFlag.RulesPrivate),
                "About" => config.Flag(ConfigFlag.AboutPrivate),
                "Modlist" => config.Flag(ConfigFlag.ModlistPrivate),
                "Extra" => config.Flag(ConfigFlag.ExtraPrivate),
                "Help" => config.Flag(ConfigFlag.HelpPrivate),
                _ => throw new ArgumentOutOfRangeException(nameof(rules), rules, null)
            };
        }

        public static T[] RemoveAt<T>(T[] source, int index)
        {
            T[] dest = new T[source.Length - 1];
            if (index > 0)
                Array.Copy(source, 0, dest, 0, index);

            if (index < source.Length - 1)
                Array.Copy(source, index + 1, dest, index, source.Length - index - 1);

            return dest;
        }

        public static string GetUserInfo(long userid, long? chatId, string chatTitle, XDocument lang)
        {
            var inGroup = chatId is < 0; // a private chat has a positive id, no title and no warns
            var hash = $"ban:{userid}";
            var banInfo = Redis.db.HashGetAllAsync(hash).Result;
            var completedList = new List<string>();
            // Without a group section the text could be empty, which Telegram refuses.
            if (!inGroup) completedList.Add(GetLocaleString(lang, "userInfoGlobal"));
            completedList.AddRange(banInfo.
                Select(member => GetLocaleString(lang, $"get{member.Name.ToString().ToLower()}", member.Value)));
            if (inGroup)
            {
                completedList.Add(GetLocaleString(lang, "userinfoGroup", chatTitle));
                var counts = Data.Repositories.Warns.GetCountsAsync(chatId.Value, userid).GetAwaiter().GetResult();
                completedList.Add(GetLocaleString(lang, "getgroupwarn", counts.Warns));
                // Redis kept no lifetime count for some members; /user showed their count then, as it does.
                completedList.Add(GetLocaleString(lang, "getgrouptotalwarn", Math.Max(counts.Lifetime, counts.Warns)));
                completedList.Add(GetLocaleString(lang, "getMediaWarn", counts.Media));
                completedList.Add(GetLocaleString(lang, "getPreWarn", counts.Prewarns));
            }
            
            return string.Join("\n", completedList);
        }

        /// <summary>
        /// Enforces the global ban list. This was previously `async void` with its Redis reads
        /// sitting outside the try, so a Redis timeout escaped onto the thread pool as an unhandled
        /// exception and terminated the process. Reads now come from the message context and the
        /// whole body is guarded.
        /// </summary>
        /// <summary>
        /// Bans a globally banned member: the sender of a message, or everyone added in a join
        /// message. The group's watch list (/disablewatch) lets a globally banned member stay, by
        /// design: for a join that is the joiner's own entry, so a watched member cannot bring a
        /// globally banned account in; it has to be put on the watch list by id first.
        /// </summary>
        internal static async Task IsRekt(MessageContext ctx)
        {
            var update = ctx.Update;
            if (update.Message.Chat.Type != ChatType.Supergroup)
                return;

            try
            {
                var joiners = update.Message.NewChatMembers;
                if (joiners is { Length: > 0 })
                {
                    // Each one, not only the first: adding a normal account first let the rest in.
                    foreach (var joiner in joiners)
                    {
                        var ban = GlobalBans.Get(joiner.Id);
                        if (ban == null) continue;
                        // The joiner's own watch entry, not the adder's (which is what ctx.Watched is).
                        if (await Roles.ContainsAsync(ctx.ChatId, RoleList.Exempt, joiner.Id)) continue;
                        EnforceGlobalBan(ctx, joiner.Id, joiner.FirstName, ban);
                    }
                    return;
                }

                if (ctx.Watched) return;
                if (ctx.GlobalBan == null) return;
                EnforceGlobalBan(ctx, update.Message.From.Id, update.Message.From.FirstName, ctx.GlobalBan);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Checking global bans in {update.Message.Chat.Id}");
            }
        }

        private static void EnforceGlobalBan(MessageContext ctx, long id, string name, GlobalBanRecord ban)
        {
            var update = ctx.Update;
            var reason = ban.Reason;
            if (update.Message.Chat.Id == Constants.SupportId)
            {
                // Once per ban: a new ban after an unban is told again.
                if (!ban.NotifiedAt.HasValue)
                {
                    // Mark notified only after the notice has gone out; setting it here would
                    // suppress the record forever if the dispatched send never ran.
                    Bot.DispatchAction(() =>
                    {
                        Bot.Send($"{Ids.NamedHtml(id, name)} has a global ban record.\nDetails: {reason.FormatHTML()}", update);
                        GlobalBans.MarkNotifiedAsync(id).GetAwaiter().GetResult();
                    }, "IsRekt");
                }
                return;
            }

            Console.WriteLine($"Global ban triggered by :{name} reason: {reason}");
            var lang = ctx.Lang;

            Bot.DispatchAction(() =>
            {
                try
                {
                    // A known spammer: their messages go in the same call as the ban.
                    var temp = BanUser(update.Message.Chat.Id, id, lang, $"Global ban: {reason}", revokeMessages: true,
                        source: ActionSource.GlobalBan, stat: "ban");
                    if (temp)
                    {
                        Bot.Send(GetLocaleString(lang, "globalBan", Ids.Mention(id, name), reason, Constants.supportUsernameWithAt), update);
                        Bot.Send($"{Ids.NamedHtml(id, name)} has been banned for {reason.FormatHTML()} and notified in {Ids.Mark(update.Message.Chat.Id)} {update.Message.Chat.Title.FormatHTML()}", Constants.Devs[0]);
                    }
                }
                catch (AggregateException e)
                {
                    if (e.InnerExceptions[0].Message.Equals("Bad Request: Not enough rights to kick/unban chat member"))
                    {
                        Bot.Send(GetLocaleString(lang, "botNotAdmin"), update.Message.Chat.Id);
                        return;
                    }
                    ErrorReporter.Report(e, $"Enforcing global ban of {id} in {update.Message.Chat.Id}");
                    Methods.SendError(e.InnerExceptions[0], update.Message.Chat.Id, lang);
                }
            }, "IsRekt");
        }

        /// <summary>
        /// Bans the user and records it in the ban history. <paramref name="actorId"/> is the admin
        /// who asked for it; leave it null when Enforcer acts on its own. <paramref name="trigger"/> is
        /// the warn that reached the maximum, for a max-warns ban. <paramref name="stat"/> is the counter of
        /// their ban record; <paramref name="banListReason"/> and <paramref name="banListName"/> what /status
        /// shows (see <see cref="ActionRequest"/>).
        /// </summary>
        internal static bool BanUser(long chatId, long userId, XDocument doc, string reason = null, long? actorId = null,
            WarningRef trigger = null, ReportRef report = null, bool revokeMessages = false, ActionSource? source = null,
            string stat = null, string banListReason = null, string banListName = null, string logLine = null)
        {
            // revokeMessages: the same call deletes everything they posted in the chat, for spammers.
            var result = ActionSeam.Run(new ActionRequest
            {
                Kind = ActionKind.Ban, ChatId = chatId, TargetId = userId, ActorId = actorId,
                Source = source ?? SourceOf(actorId, report), Reason = reason, Trigger = trigger, Report = report,
                RevokeMessages = revokeMessages, Stat = stat, BanListReason = banListReason, BanListName = banListName,
                Log = ActionLogEntry.Bot(logLine)
            });
            return Answered(result.Enforcement, chatId, doc, "cannotbanadmin");
        }

        /// <summary>
        /// Deletes a message because an admin asked (/delmsg, /d): a decision about its author, unless it is
        /// the admin's own. False, after telling the group why (the bot may not delete), when it was refused.
        /// </summary>
        internal static bool DeleteForAdmin(Message message, long actorId, ActionSource source)
        {
            var chatId = message.Chat.Id;
            var result = ActionSeam.Run(new ActionRequest
            {
                Kind = ActionKind.Delete, ChatId = chatId, MessageId = message.MessageId, About = message,
                // A post made as a channel has a placeholder sender: nobody to decide about.
                TargetId = message.SenderChat == null ? message.From?.Id ?? 0 : 0,
                ActorId = actorId, Source = source
            });
            return Answered(result.Enforcement, chatId, GetGroupLanguage(chatId).Doc, null);
        }

        /// <summary>Tempbans the user until <paramref name="untilDateTime"/> (UTC); see BanUser.</summary>
        internal static bool TempBanUser(long chatId, long userId, DateTime untilDateTime, XDocument doc,
            string reason = null, long? actorId = null, ActionSource? source = null, string stat = null, string logLine = null)
        {
            var result = ActionSeam.Run(new ActionRequest
            {
                Kind = ActionKind.TempBan, ChatId = chatId, TargetId = userId, ActorId = actorId,
                Source = source ?? SourceOf(actorId, null), Reason = reason, UntilUtc = untilDateTime, Stat = stat,
                Log = ActionLogEntry.Bot(logLine)
            });
            return Answered(result.Enforcement, chatId, doc, "cannotbanadmin");
        }

        // The timer fires every 30s and the scan is not instant. Without this, a slow run simply
        // overlaps the next one and they pile up.
        private static int _checkingTempBans;

        internal static void CheckTempBans(object obj)
        {
            if (Interlocked.CompareExchange(ref _checkingTempBans, 1, 0) != 0) return;
            try
            {
                foreach (var entry in Repositories.Tempbans.DueAsync(Clock.UtcNow).GetAwaiter().GetResult())
                {
                    try
                    {
                        if (!UnbanUser(entry.ChatId, entry.UserId, GetGroupLanguage(entry.ChatId).Doc, source: ActionSource.Expiry))
                        {
                            // Telegram lifts a tempban at its until date by itself, and the schedule
                            // forgets it below, so it has ended even when this unban failed.
                            BanHistory.Unbanned(entry.ChatId, entry.UserId, BanEnd.Expired, null);
                            MemberNotices.Expired(entry.ChatId, entry.UserId);
                        }
                        Repositories.Tempbans.RemoveAsync(entry).GetAwaiter().GetResult();
                    }
                    catch (Exception e)
                    {
                        ErrorReporter.Report(e, $"Lifting tempban {entry}");
                    }
                }
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Checking tempbans");
            }
            finally
            {
                Interlocked.Exchange(ref _checkingTempBans, 0);
            }
        }

        public static DateTime FromUnixTime(this long unixTime)
        {
            var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            return epoch.AddSeconds(unixTime);
        }

        /// <summary>
        /// Lifts the user's ban and closes it in the ban history: as unbanned by
        /// <paramref name="actorId"/>, or as expired when a tempban ran out (<see cref="ActionSource.Expiry"/>).
        /// </summary>
        internal static bool UnbanUser(long chatId, long userId, XDocument doc, long? actorId = null,
            ActionSource? source = null)
        {
            var result = ActionSeam.Run(new ActionRequest
            {
                Kind = ActionKind.Unban, ChatId = chatId, TargetId = userId, ActorId = actorId,
                Source = source ?? SourceOf(actorId, null)
            });
            return Answered(result.Enforcement, chatId, doc, null);
        }
        public static string GetMediaId(Message msg)
        {
            if (msg.ReplyToMessage != null)
            {
                if (msg.ReplyToMessage.Photo != null)
                {
                    return msg.ReplyToMessage.Photo.Last().FileId;
                }
                if (msg.ReplyToMessage.Document != null)
                {
                    return msg.ReplyToMessage.Document.FileId;
                }

                if (msg.ReplyToMessage.Voice != null)
                {
                    return msg.ReplyToMessage.Voice.FileId;
                }
                if (msg.ReplyToMessage.Sticker != null)
                {
                    return msg.ReplyToMessage.Sticker?.FileId;
                }
                if (msg.ReplyToMessage.Video != null)
                {
                    return msg.ReplyToMessage.Video.FileId;
                }
                if (msg.ReplyToMessage.Audio != null)
                {
                    return msg.ReplyToMessage.Audio.FileId;
                }
                if (msg.ReplyToMessage.Text != null)
                {
                    return msg.ReplyToMessage.MessageId.ToString();
                }
                if (msg.ReplyToMessage.VideoNote != null)
                {
                    return msg.ReplyToMessage.VideoNote.FileId;
                }              
                else
                {
                    return "unknown";
                }

            }
            else
            {
                if (msg.Photo != null)
                {
                    return msg.Photo.Last().FileId;
                }
                if (msg.VideoNote != null)
                {
                    return msg.VideoNote.FileId;
                }
                if (msg.Document != null)
                {
                    return msg.Document.FileId;
                }

                if (msg.Voice != null)
                {
                    return msg.Voice.FileId;
                }
                if (msg.Sticker != null)
                {
                    return msg.Sticker?.FileId;
                }
                if (msg.Video != null)
                {
                    return msg.Video.FileId;
                }
                if (msg.Audio != null)
                {
                    return msg.Audio.FileId;
                }
                if (msg.Text != null)
                {
                    return msg.MessageId.ToString();
                }                
                else
                {
                    return "unknown";
                }

            }
        }

        public static string RLEDecode(string input)
        {
            var runLengthEncodedString = new StringBuilder();
            var baseString = input;

            var radix = 0;

            for (var i = 0; i < baseString.Length; i++)
            {
                if (char.IsNumber(baseString[i]))
                {
                    radix++;
                }
                else
                {
                    if (radix > 0)
                    {
                        var valueRepeat = Convert.ToInt64(baseString.Substring(i - radix, radix));

                        for (var j = 0; j < valueRepeat; j++)
                        {
                            runLengthEncodedString.Append(baseString[i]);
                        }

                        radix = 0;
                    }
                    else if (radix == 0)
                    {
                        runLengthEncodedString.Append(baseString[i]);
                    }
                }
            }

            if (!HasChar(runLengthEncodedString))
            {
                throw new Exception("\r\nCan't to decode! Input string has the wrong syntax. There isn't any char (e.g. 'a'->'z') in your input string, there was/were only number(s).\r\n");
            }

            return runLengthEncodedString.ToString();
        }

        private static bool HasChar(StringBuilder input)
        {
            for (var i = 0; i < input.Length; i++)
            {
                if (char.IsLetter(input[i]))
                {
                    return true;
                }
            }

            return false;
        }


        public static string GetMediaType(Message msg)
        {
            if (msg.Photo != null)
            {
                return "photo";
            }
            if (msg.Document != null)
            {
                if (msg.Document.MimeType.Equals("video/mp4"))
                {
                    return "gif";
                }
                else
                {
                    return "file";
                }
            }
            if (msg.Voice != null)
            {
                return "voice";
            }           
            if (msg.Sticker != null)
            {
                return "sticker";
            }
            if (msg.Video != null)
            {
                return "video";
            }
            if (msg.Audio != null)
            {
                return "audio";
            }
            if (msg.Text != null)
            {
                return "text";
            }
            if (msg.VideoNote != null)
            {
                return "videoNote";
            }
            else
            {
                return "unknown";
            }
        }

        public static string GetContentType(Message msg)
        {
            if (msg.Type == null) return "unknown";
            switch (msg.Type)
            {
                case MessageType.Text:
                       var text = msg.Text;
                    var entities = msg.Entities ?? Array.Empty<MessageEntity>();
                    var link = entities.Where(x => x.Type == MessageEntityType.Url).ToArray();
                    if (link.Length > 0)
                        return "link";
                    link = entities.Where(x => x.Type == MessageEntityType.TextLink).ToArray();
                    if (link.Length > 0)
                        return "link";
                    return "text";
                    break;
                case MessageType.Photo:
                    return "image";
                    break;
                // Telegram.Bot 22.x reports GIFs as Animation; 13.x reported them as a video/mp4
                // Document, which is all the branch below handles.
                case MessageType.Animation:
                    return "gif";
                case MessageType.Document:
                    if (msg.Document.MimeType == null) return "unknown";
                    if (msg.Document.MimeType.Equals("video/mp4"))
                    {
                        return "gif";
                    }
                    else
                    {
                        return "file";
                    }
                    break;
                case MessageType.Voice:
                    return "voice";
                    break;
                case MessageType.Sticker:
                    return "sticker";
                    break;
                case MessageType.Video:
                    return "video";
                    break;
                case MessageType.Audio:
                    return "audio";
                    break;
                case MessageType.Contact:
                    return "contact";
                    break; 
                    case MessageType.VideoNote:
                        return "videoNote";
                        break;               
                default:
                    return "unknown";
                    break;
            }
        }

        public static bool IsBanned(long chatId, long userId)
        {
            var hash = $"chat:{chatId}:banned";
            var res = Redis.db.SetContainsAsync(hash, userId).Result;
            return res;
        }

        internal static Language SelectLanguage(string command, string[] args, ref InlineKeyboardMarkup menu, bool addAllbutton = true)
        {
            var langs = Program.LangaugeList;
            var isBase = args[4] == "base";
            if (isBase)
            {
                var variants = langs.Where(x => x.Base == args[2]).ToList();
                if (variants.Count() > 1)
                {
                    var buttons = new List<InlineKeyboardButton>();
                    buttons.AddRange(variants.Select(x => new InlineKeyboardButton(x.Base, $"{command}:{args[1]}:{x.Base}:{x.Base}:v")));
                    if (addAllbutton)
                        buttons.Insert(0, new InlineKeyboardButton("All", $"{command}:{args[1]}:{args[2]}:All:v"));

                    var twoMenu = new List<InlineKeyboardButton[]>();
                    for (var i = 0; i < buttons.Count; i++)
                    {
                        if (buttons.Count - 1 == i)
                        {
                            twoMenu.Add(new[] { buttons[i] });
                        }
                        else
                            twoMenu.Add(new[] { buttons[i], buttons[i + 1] });
                        i++;
                    }
                    menu = new InlineKeyboardMarkup(twoMenu.ToArray());

                    return null;
                }
                else
                    return variants.First();
            }
            else
            {
                return langs.First(x => x.Base == args[2]);
            }
        }

        public static bool IsLangAdmin(long id)
        {
            return Roles.Contains(0, RoleList.LanguageAdmin, id);
        }

        public static bool IsGroupAdmin(CallbackQuery update)
        {
            return IsGroupAdmin(update.Message.From.Id, update.Message.Chat.Id);
        }

        public static void SetGroupLang(string newLang, long chatId)
        {
            if (chatId < 0)
            {
                GroupConfigs.Change(chatId, ConfigChange.SetContent(ContentKind.Language, newLang));
                return;
            }
            Redis.db.StringSetAsync($"chat:{chatId}:language", newLang);
            _chatLanguage[chatId] = (newLang, DateTime.UtcNow.Add(LanguageCacheTtl));
        }

        // Removed: the scheduled 45-minute self-restart. It existed because the old Windows host
        // needed an external supervisor to babysit the process; systemd's Restart=always covers it.

        /// <summary>What new groups get (Service.GenerateSettings), and what a group without a usable stored maximum gets.</summary>
        internal const int DefaultMaxWarns = 5;

        /// <summary>
        /// Warns that trigger the group's warn action. A missing, unreadable or non-positive value is
        /// the default: it used to read as 0, so the first warn (an automatic one too) was the last.
        /// </summary>
        internal static int MaxWarns(long chatId) => Detection.DetectionSettings.For(chatId).Warns.MaxWarns;

        /// <summary>The old <c>warnsettings</c> value read as above; used by the import.</summary>
        internal static int MaxWarns(StackExchange.Redis.RedisValue stored) =>
            int.TryParse(stored.ToString(), out var max) && max > 0 ? max : DefaultMaxWarns;

        /// <summary>What reaching the group's maximum of warns does: "kick" or "ban".</summary>
        internal static string WarnAction(long chatId) => Detection.DetectionSettings.For(chatId).Warns.Action;

        /// <summary>Prewarns are half a warn in this group (two make a warn) rather than turning into warns at the next warn.</summary>
        internal static bool PrewarnIsHalf(long chatId) => Detection.DetectionSettings.For(chatId).Warns.PrewarnIsHalf;

        public static int GetGroupTempbanTime(long chatId) => Detection.DetectionSettings.For(chatId).TempbanMinutes;

        /// <summary>Capped when stored: past Telegram's limit the mute would silently become permanent.</summary>
        public static int GetGroupTempMuteTime(long chatId) => Detection.DetectionSettings.For(chatId).TempmuteMinutes;

        public static object GetUsername(long id)
        {
            var username = Redis.db.HashGetAsync($"user:{id}", "username").Result;
            if (username.HasValue)
                return username.ToString();
            return "No username found";
        }

        /// <summary>
        /// Mutes the user for good. On failure tells the chat why, except for Mute On Join
        /// (<see cref="ActionSource.MuteOnJoin"/>), which would otherwise post an error on every join.
        /// </summary>
        /// <para><paramref name="actorId"/> is the admin who asked; null when Enforcer acts on its own.</para>
        internal static bool MuteUser(long chatId, long userId, XDocument doc, string reason = null, long? actorId = null,
            ActionSource? source = null, string logLine = null)
        {
            var result = ActionSeam.Run(new ActionRequest
            {
                Kind = ActionKind.Mute, ChatId = chatId, TargetId = userId, ActorId = actorId,
                Source = source ?? SourceOf(actorId, null), Reason = reason, Log = ActionLogEntry.Bot(logLine)
            });
            return Restricted(result.Enforcement, "Mute", chatId, userId, doc, "cannotmuteadmin",
                quiet: result.Applied.Source == ActionSource.MuteOnJoin);
        }

        /// <summary>Mutes the user until <paramref name="untilDateTime"/> (UTC), when Telegram lifts it.</summary>
        internal static bool TempMuteUser(long chatId, long userId, DateTime untilDateTime, XDocument doc,
            string reason = null, long? actorId = null, ActionSource? source = null, string logLine = null)
        {
            var result = ActionSeam.Run(new ActionRequest
            {
                Kind = ActionKind.TempMute, ChatId = chatId, TargetId = userId, ActorId = actorId,
                Source = source ?? SourceOf(actorId, null), Reason = reason, UntilUtc = untilDateTime,
                Log = ActionLogEntry.Bot(logLine)
            });
            return Restricted(result.Enforcement, "Tempmute", chatId, userId, doc, "cannottempmuteadmin");
        }

        /// <summary>Lifts any mute. <paramref name="quiet"/> leaves reporting failures to the caller.</summary>
        internal static bool UnmuteUser(long chatId, long userId, XDocument doc, bool quiet = false, long? actorId = null,
            ActionSource? source = null)
        {
            var result = ActionSeam.Run(new ActionRequest
            {
                Kind = ActionKind.Unmute, ChatId = chatId, TargetId = userId, ActorId = actorId,
                Source = source ?? SourceOf(actorId, null)
            });
            return Restricted(result.Enforcement, "Unmute", chatId, userId, doc, "cannotmuteadmin", quiet);
        }

        private static bool Restricted(EnforcementResult result, string what, long chatId, long userId, XDocument doc,
            string targetIsAdminKey, bool quiet = false)
        {
            if (result.Succeeded) return true;
            // The queue reported anything unexpected; an expected refusal (bot not admin, target is
            // admin) is a group setup issue, not a bug.
            LogHelper.Error($"{what} failed in {chatId} for {userId}: {result.Refusal} {result.Error?.Message}");
            return Answered(result, chatId, doc, targetIsAdminKey, quiet);
            return false;
        }
    }
}
