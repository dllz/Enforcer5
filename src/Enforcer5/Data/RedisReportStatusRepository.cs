using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Enforcer5.Helpers;
using Newtonsoft.Json;
using StackExchange.Redis;

namespace Enforcer5.Data
{
    /// <summary>The member reports whose private copies are kept up to date (<see cref="ReportStatus"/>), for a restart.</summary>
    internal interface IReportStatusRepository
    {
        Task SaveAsync(TrackedReport report);

        Task RemoveAsync(long chatId, int reportId);

        Task<IReadOnlyList<TrackedReport>> LoadAsync();
    }

    /// <summary>
    /// Redis layout: <c>reportstatus:{edition}</c>, a hash with field <c>{chat}:{report message}</c> and the report as JSON. The
    /// whole hash expires <see cref="ReportStatus.Keep"/> after the last write; older reports in it are removed as new ones come.
    /// </summary>
    internal sealed class RedisReportStatusRepository : IReportStatusRepository
    {
        private readonly Func<IDatabase> _database;
        private readonly string _key;

        internal RedisReportStatusRepository(Func<IDatabase> database, string edition)
        {
            _database = database;
            _key = Key(edition);
        }

        internal static string Key(string edition) => $"reportstatus:{edition}";

        private static string Field(long chatId, int reportId) => $"{chatId}:{reportId}";

        public Task SaveAsync(TrackedReport report)
        {
            // Serialised and handed to Redis before this returns: the caller holds the report's lock, so writes stay in order.
            var saved = _database().HashSetAsync(_key, Field(report.ChatId, report.ReportId), JsonConvert.SerializeObject(report));
            var expires = _database().KeyExpireAsync(_key, ReportStatus.Keep);
            return Task.WhenAll(saved, expires);
        }

        public Task RemoveAsync(long chatId, int reportId) => _database().HashDeleteAsync(_key, Field(chatId, reportId));

        public async Task<IReadOnlyList<TrackedReport>> LoadAsync() =>
            (await _database().HashGetAllAsync(_key) ?? Array.Empty<HashEntry>())
            .Select(e => JsonConvert.DeserializeObject<TrackedReport>(e.Value.ToString())).Where(r => r != null).ToList();
    }
}
