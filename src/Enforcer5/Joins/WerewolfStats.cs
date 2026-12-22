using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Enforcer5.Helpers;

namespace Enforcer5.Joins
{
    /// <summary>
    /// How many Black Werewolf games someone played, from <c>GET /player/{id}/stats</c> of blackwolf_api with our own key
    /// (<c>WerewolfApiKey</c>, X-API-Key). Null when it is not known (no key, the API down or slower than
    /// <see cref="Timeout"/>): the person then gets the group's captcha. Answers are kept for <see cref="KeepFor"/>.
    /// </summary>
    internal static class WerewolfStats
    {
        internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
        internal static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(30);
        private const int MaxKept = 10_000;

        private static readonly ConcurrentDictionary<long, (int Games, DateTime Until)> Kept = new();

        /// <summary>Asks the API; null when no key is set. Settable for tests.</summary>
        internal static Func<long, CancellationToken, Task<int>> Source { get; set; }

        internal static void Start()
        {
            var key = RegHelper.GetRegValue("WerewolfApiKey");
            if (key == null)
            {
                LogHelper.Info("Join captcha: WerewolfApiKey is not set, so Werewolf games are not known");
                return;
            }
            Source = Client(RegHelper.GetRegValue("WerewolfApiUrl") ?? "https://api.blackwerewolf.com", key);
        }

        internal static Func<long, CancellationToken, Task<int>> Client(string url, string key, HttpMessageHandler handler = null)
        {
            var http = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
            http.BaseAddress = new Uri(url.TrimEnd('/') + "/");
            http.DefaultRequestHeaders.Add("X-API-Key", key);
            return async (userId, cancel) =>
            {
                using var response = await http.GetAsync($"player/{userId}/stats", cancel);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"The Werewolf API answered {(int)response.StatusCode}", null, response.StatusCode);
                return Parse(await response.Content.ReadAsStringAsync(cancel));
            };
        }

        /// <summary><c>gamesPlayed</c>; an empty answer is someone who never played.</summary>
        internal static int Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return 0;
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Null ? 0 : document.RootElement.GetProperty("gamesPlayed").GetInt32();
        }

        internal static async Task<int?> GamesAsync(long userId)
        {
            var source = Source;
            if (source == null) return null;
            var now = Clock.UtcNow;
            if (Kept.TryGetValue(userId, out var kept) && kept.Until > now) return kept.Games;
            try
            {
                using var cancel = new CancellationTokenSource(Timeout);
                var games = await source(userId, cancel.Token);
                if (Kept.Count >= MaxKept)
                    foreach (var old in Kept.Where(k => k.Value.Until <= now).Select(k => k.Key).ToList()) Kept.TryRemove(old, out _);
                if (Kept.Count < MaxKept) Kept[userId] = (games, now + KeepFor);
                return games;
            }
            catch (OperationCanceledException)
            {
                // Slow, not broken: they get the captcha.
                LogHelper.Info("Join captcha: the Werewolf API did not answer in time");
                return null;
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Asking the Werewolf API for a player's games");
                return null;
            }
        }

        internal static void ResetForTests()
        {
            Kept.Clear();
            Source = null;
        }
    }
}
