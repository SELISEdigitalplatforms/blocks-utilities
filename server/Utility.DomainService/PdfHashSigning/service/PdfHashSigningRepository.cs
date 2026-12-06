using System.Collections.Concurrent;
using Blocks.Genesis;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using Utility.DomainService.PdfHashSigning.Entities;
using Utility.DomainService.Shared.Utilities;

namespace Utility.DomainService.PdfHashSigning.service
{
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public sealed class PdfHashSigningRepository : IPdfHashSigningRepository
    {
        public const string JobsCollection = "PdfHashSigningJobs";
        public const string RecordsCollection = "PdfHashSignatureRecords";
        public const string JobExpiryIndexName = "completed_ttl";
        public static readonly TimeSpan JobRetention = TimeSpan.FromDays(30);

        private readonly ILogger<PdfHashSigningRepository> _logger;
        private readonly IDbContextProvider _dbContextProvider;

        // Per tenant database, as the Drive repository does for its single one: whoever gets there
        // first creates the indexes, everyone else awaits the same attempt, a failure is retried.
        private readonly ConcurrentDictionary<string, Task> _indexes = new(StringComparer.Ordinal);

        public PdfHashSigningRepository(ILogger<PdfHashSigningRepository> logger, IDbContextProvider dbContextProvider)
        {
            _logger = logger;
            _dbContextProvider = dbContextProvider;
        }

        public async Task<bool> SaveJobAsync(PdfHashSigningJob job, string? tenantId = null)
        {
            ArgumentNullException.ThrowIfNull(job);
            try
            {
                var tid = Tenant(tenantId);
                await EnsureIndexesAsync(tid);
                var filter = Builders<PdfHashSigningJob>.Filter.Eq(j => j.Id, job.Id);
                await Jobs(tid).ReplaceOneAsync(filter, job, new ReplaceOptions { IsUpsert = true });
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in SaveJobAsync for request {RequestId}", LogSanitizer.Scrub(job.Id));
                return false;
            }
        }

        public async Task<List<PdfHashSigningJob>> GetJobsAsync(IEnumerable<string> requestIds, string? tenantId = null)
        {
            ArgumentNullException.ThrowIfNull(requestIds);
            var ids = requestIds.ToList();
            if (ids.Count == 0)
            {
                return [];
            }

            try
            {
                return await Jobs(Tenant(tenantId)).Find(Builders<PdfHashSigningJob>.Filter.In(j => j.Id, ids)).ToListAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in GetJobsAsync for {Count} request(s)", ids.Count);
                return [];
            }
        }

        public async Task<bool> UpdateJobIfCurrentRunAsync(PdfHashSigningJob job, string? tenantId = null)
        {
            ArgumentNullException.ThrowIfNull(job);
            try
            {
                var filter = Builders<PdfHashSigningJob>.Filter.And(
                    Builders<PdfHashSigningJob>.Filter.Eq(j => j.Id, job.Id),
                    Builders<PdfHashSigningJob>.Filter.Eq(j => j.RunId, job.RunId));
                var result = await Jobs(Tenant(tenantId)).ReplaceOneAsync(filter, job);
                if (result.MatchedCount == 0)
                {
                    _logger.LogInformation(
                        "UpdateJobIfCurrentRunAsync: Run {RunId} of request {RequestId} was superseded; its write was discarded",
                        LogSanitizer.Scrub(job.RunId),
                        LogSanitizer.Scrub(job.Id));
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in UpdateJobIfCurrentRunAsync for request {RequestId}", LogSanitizer.Scrub(job.Id));
                return false;
            }
        }

        public async Task<bool> InsertRecordsAsync(IReadOnlyCollection<PdfHashSignatureRecord> records, string? tenantId = null)
        {
            ArgumentNullException.ThrowIfNull(records);
            if (records.Count == 0)
            {
                return true;
            }

            try
            {
                var tid = Tenant(tenantId);
                await EnsureIndexesAsync(tid);
                await Records(tid).InsertManyAsync(records);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in InsertRecordsAsync for request {RequestId}", LogSanitizer.Scrub(records.First().RequestId));
                return false;
            }
        }

        public async Task<List<PdfHashSignatureRecord>> GetRecordsAsync(string requestId, string? tenantId = null)
        {
            try
            {
                return await Records(Tenant(tenantId)).Find(Builders<PdfHashSignatureRecord>.Filter.Eq(r => r.RequestId, requestId)).ToListAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in GetRecordsAsync for request {RequestId}", LogSanitizer.Scrub(requestId));
                return [];
            }
        }

        private static string Tenant(string? tenantId) => tenantId ?? BlocksContext.GetContext()?.TenantId ?? string.Empty;

        private IMongoCollection<PdfHashSigningJob> Jobs(string tenantId) =>
            _dbContextProvider.GetDatabase(tenantId).GetCollection<PdfHashSigningJob>(JobsCollection);

        private IMongoCollection<PdfHashSignatureRecord> Records(string tenantId) =>
            _dbContextProvider.GetDatabase(tenantId).GetCollection<PdfHashSignatureRecord>(RecordsCollection);

        private Task EnsureIndexesAsync(string tenantId)
        {
            if (_indexes.TryGetValue(tenantId, out var pending) && !pending.IsFaulted)
            {
                return pending;
            }

            pending = CreateIndexesAsync(tenantId);
            _indexes[tenantId] = pending;
            return pending;
        }

        private async Task CreateIndexesAsync(string tenantId)
        {
            // Mongo's TTL monitor skips documents whose field is missing or null, so a job that is
            // still queued or running never expires; only CompletedDate starts the clock.
            await Jobs(tenantId).Indexes.CreateOneAsync(new CreateIndexModel<PdfHashSigningJob>(
                Builders<PdfHashSigningJob>.IndexKeys.Ascending(j => j.CompletedDate),
                new CreateIndexOptions { ExpireAfter = JobRetention, Name = JobExpiryIndexName }));

            await Records(tenantId).Indexes.CreateOneAsync(new CreateIndexModel<PdfHashSignatureRecord>(
                Builders<PdfHashSignatureRecord>.IndexKeys.Ascending(r => r.RequestId),
                new CreateIndexOptions { Name = "request_id" }));
        }
    }
}
