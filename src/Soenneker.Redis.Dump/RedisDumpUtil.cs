using Microsoft.Extensions.Logging;
using Soenneker.Enums.JsonOptions;
using Soenneker.Extensions.String;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Redis.Client.Abstract;
using Soenneker.Redis.Dump.Abstract;
using Soenneker.Redis.Dump.Models;
using Soenneker.Utils.Json;
using Soenneker.Utils.File.Abstract;
using StackExchange.Redis;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Redis.Dump;

/// <inheritdoc cref="IRedisDumpUtil" />
public sealed class RedisDumpUtil : IRedisDumpUtil
{
    private const int _diskCloneVersion = 1;
    private const int _keyScanPageSize = 1000;
    private const int _diskImportBatchSize = 1000;

    private readonly ILogger<RedisDumpUtil> _logger;
    private readonly IRedisClient _redisClient;
    private readonly IFileUtil _fileUtil;

    public RedisDumpUtil(ILogger<RedisDumpUtil> logger, IRedisClient redisClient, IFileUtil fileUtil)
    {
        _logger = logger;
        _redisClient = redisClient;
        _fileUtil = fileUtil;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask<ConnectionMultiplexer> GetConnection(string connectionString, CancellationToken ct) =>
        _redisClient.Get(connectionString, ct);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask<IDatabase> GetDb(string connectionString, CancellationToken ct)
    {
        ValueTask<ConnectionMultiplexer> vt = GetConnection(connectionString, ct);

        if (vt.IsCompletedSuccessfully)
            return new ValueTask<IDatabase>(vt.Result.GetDatabase());

        return AwaitSlow(vt);

        static async ValueTask<IDatabase> AwaitSlow(ValueTask<ConnectionMultiplexer> vt) =>
            (await vt.NoSync()).GetDatabase();
    }

    public async ValueTask<int> CloneToDisk(string filePath, string connectionString, CancellationToken cancellationToken = default)
    {
        if (connectionString.IsNullOrEmpty())
        {
            _logger.LogError(">> REDIS: Skipping CloneToDisk because the connection string is null or empty");
            return 0;
        }

        if (filePath.IsNullOrEmpty())
        {
            _logger.LogError(">> REDIS: Skipping CloneToDisk because the file path is null or empty");
            return 0;
        }

        try
        {
            _logger.LogInformation(">> REDIS: Starting disk clone to {filePath}", filePath);

            ConnectionMultiplexer connection = await GetConnection(connectionString, cancellationToken).NoSync();
            IDatabase db = connection.GetDatabase();
            List<IServer> servers = GetWritableServers(connection);

            _logger.LogInformation(">> REDIS: Scanning Redis database {database} across {serverCount} endpoint(s) for disk clone", db.Database,
                servers.Count);

            var keyValues = new Dictionary<string, RedisDiskCloneEntry<byte[]>>(StringComparer.Ordinal);
            // Reserve each key in the output dictionary on first sight, including keys
            // that expire during the scan. Remove those reservations before writing.
            var skippedKeys = new List<string>();
            var pageKeys = new List<RedisKey>(_keyScanPageSize);
            var pendingEntries = new List<RedisDiskClonePendingEntry>();

            foreach (IServer server in servers)
            {
                IAsyncEnumerable<RedisKey> keys = server.KeysAsync(database: db.Database, pageSize: _keyScanPageSize);
                pageKeys.Clear();
                var pageNumber = 0;
                var scannedKeys = 0;
                long? currentCursor = null;
                IScanningCursor? scanningCursor = keys as IScanningCursor;

                await foreach (RedisKey redisKey in keys.ConfigureAwait(false)
                                                        .WithCancellation(cancellationToken))
                {
                    try
                    {
                        if (scanningCursor is not null && currentCursor != scanningCursor.Cursor)
                        {
                            await CloneKeyPage(db, pageKeys, keyValues, skippedKeys, pendingEntries, server.EndPoint, pageNumber, cancellationToken).NoSync();
                            pageKeys.Clear();

                            currentCursor = scanningCursor.Cursor;
                            pageNumber++;

                            _logger.LogInformation(
                                ">> REDIS: Reading disk clone key page {pageNumber} from endpoint {endpoint}. Cursor: {cursor}. Page size: {pageSize}. Keys scanned so far on endpoint: {scannedKeys}",
                                pageNumber, server.EndPoint, scanningCursor.Cursor, scanningCursor.PageSize, scannedKeys);
                        }
                        else if (scanningCursor is null && scannedKeys % _keyScanPageSize == 0)
                        {
                            await CloneKeyPage(db, pageKeys, keyValues, skippedKeys, pendingEntries, server.EndPoint, pageNumber, cancellationToken).NoSync();
                            pageKeys.Clear();

                            pageNumber++;

                            _logger.LogInformation(
                                ">> REDIS: Reading disk clone key page {pageNumber} from endpoint {endpoint}. Page size: {pageSize}. Keys scanned so far on endpoint: {scannedKeys}",
                                pageNumber, server.EndPoint, _keyScanPageSize, scannedKeys);
                        }

                        scannedKeys++;
                        pageKeys.Add(redisKey);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        _logger.LogError(e, ">> REDIS: Error cloning key to disk: {key}", redisKey.ToString());
                        throw;
                    }
                }

                await CloneKeyPage(db, pageKeys, keyValues, skippedKeys, pendingEntries, server.EndPoint, pageNumber, cancellationToken).NoSync();
            }

            foreach (string skippedKey in skippedKeys)
                keyValues.Remove(skippedKey);

            if (keyValues.Count == 0)
                _logger.LogWarning(">> REDIS: Disk clone found no keys to write to {filePath}", filePath);

            var clone = new RedisDiskClone<byte[]>
            {
                Version = _diskCloneVersion,
                KeyValues = keyValues
            };

            string? directory = Path.GetDirectoryName(filePath);

            if (!directory.IsNullOrEmpty())
                await _fileUtil.CreateDirectory(directory, cancellationToken).NoSync();

            await WriteClone(clone, filePath, cancellationToken).NoSync();

            _logger.LogInformation(">> REDIS: Completed disk clone to {filePath}. Keys cloned: {count}", filePath, keyValues.Count);

            return keyValues.Count;
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error cloning keys to disk: {filePath}", filePath);
            throw;
        }
    }

    private async ValueTask<int> CloneKeyPage(IDatabase db, List<RedisKey> redisKeys, Dictionary<string, RedisDiskCloneEntry<byte[]>> keyValues,
        List<string> skippedKeys, List<RedisDiskClonePendingEntry> pendingEntries, EndPoint endpoint, int pageNumber, CancellationToken cancellationToken)
    {
        if (redisKeys.Count == 0)
            return 0;

        pendingEntries.Clear();
        pendingEntries.EnsureCapacity(redisKeys.Count);
        if (keyValues.Count == 0)
            keyValues.EnsureCapacity(redisKeys.Count);

        foreach (RedisKey redisKey in redisKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string redisKeyStr = redisKey.ToString();

            if (!keyValues.TryAdd(redisKeyStr, null!))
                continue;

            pendingEntries.Add(new RedisDiskClonePendingEntry(redisKeyStr, db.KeyTimeToLiveAsync(redisKey), db.KeyDumpAsync(redisKey)));
        }

        if (pendingEntries.Count == 0)
            return 0;

        var clonedCount = 0;

        foreach (RedisDiskClonePendingEntry pendingEntry in pendingEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (!pendingEntry.TimeToLiveTask.IsCompletedSuccessfully || !pendingEntry.ValueTask.IsCompletedSuccessfully)
                    await Task.WhenAll(pendingEntry.TimeToLiveTask, pendingEntry.ValueTask).WaitAsync(cancellationToken).NoSync();

                TimeSpan? ttl = pendingEntry.TimeToLiveTask.Result;
                long? ttlMilliseconds = null;

                if (ttl is { } timeToLive)
                {
                    if (timeToLive <= TimeSpan.Zero)
                    {
                        skippedKeys.Add(pendingEntry.RedisKey);
                        continue;
                    }

                    ttlMilliseconds = (long)Math.Ceiling(timeToLive.TotalMilliseconds);
                }

                byte[]? value = pendingEntry.ValueTask.Result;

                if (value is null || value.Length == 0)
                {
                    skippedKeys.Add(pendingEntry.RedisKey);
                    continue;
                }

                keyValues[pendingEntry.RedisKey] = new RedisDiskCloneEntry<byte[]>
                {
                    Value = value,
                    TimeToLiveMilliseconds = ttlMilliseconds
                };

                clonedCount++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                _logger.LogError(e, ">> REDIS: Error cloning key to disk: {key}", pendingEntry.RedisKey);
                throw;
            }
        }

        _logger.LogInformation(
            ">> REDIS: Completed disk clone key page {pageNumber} from endpoint {endpoint}. Keys queued: {queuedCount}. Keys cloned: {clonedCount}. Total cloned: {totalCloned}",
            pageNumber, endpoint, pendingEntries.Count, clonedCount, keyValues.Count - skippedKeys.Count);

        return clonedCount;
    }

    public async ValueTask<int> ImportFromDisk(string filePath, string connectionString, CancellationToken cancellationToken = default)
    {
        if (connectionString.IsNullOrEmpty())
        {
            _logger.LogError(">> REDIS: Skipping ImportFromDisk because the connection string is null or empty");
            return 0;
        }

        if (filePath.IsNullOrEmpty())
        {
            _logger.LogError(">> REDIS: Skipping ImportFromDisk because the file path is null or empty");
            return 0;
        }

        if (!await _fileUtil.Exists(filePath, cancellationToken).NoSync())
        {
            _logger.LogError(">> REDIS: Skipping ImportFromDisk because the file does not exist: {filePath}", filePath);
            return 0;
        }

        try
        {
            var fileInfo = new FileInfo(filePath);
            _logger.LogInformation(">> REDIS: Starting disk import from {filePath}. File size: {bytes} bytes", filePath, fileInfo.Length);

            await using var cloneStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, useAsync: true);
            RedisDiskClone<string>? clone = await JsonUtil.Deserialize(cloneStream, LibraryJsonContext.Get<RedisDiskClone<string>>(), _logger, cancellationToken).NoSync();

            if (clone is null)
            {
                _logger.LogWarning(">> REDIS: Disk import file could not be deserialized: {filePath}", filePath);
                return 0;
            }

            if (clone.KeyValues is null || clone.KeyValues.Count == 0)
            {
                _logger.LogWarning(">> REDIS: Disk import file contains no keys: {filePath}", filePath);
                return 0;
            }

            if (clone.Version != _diskCloneVersion)
                throw new InvalidDataException($"Redis disk clone version {clone.Version} is not supported; expected version {_diskCloneVersion}.");

            _logger.LogInformation(">> REDIS: Restoring {count} keys from disk clone version {version}", clone.KeyValues.Count, clone.Version);

            IDatabase db = await GetDb(connectionString, cancellationToken).NoSync();
            var count = 0;
            var failureCount = 0;
            var batchNumber = 0;
            int totalBatches = (clone.KeyValues.Count + _diskImportBatchSize - 1) / _diskImportBatchSize;
            var batch = new List<KeyValuePair<string, RedisDiskCloneEntry<string>>>(Math.Min(_diskImportBatchSize, clone.KeyValues.Count));
            var pendingEntries = new List<RedisDiskImportPendingEntry>(batch.Capacity);

            foreach (KeyValuePair<string, RedisDiskCloneEntry<string>> keyValue in clone.KeyValues)
            {
                cancellationToken.ThrowIfCancellationRequested();

                batch.Add(keyValue);

                if (batch.Count < _diskImportBatchSize)
                    continue;

                batchNumber++;
                (int imported, int failed) = await ImportKeyBatch(db, batch, pendingEntries, batchNumber, totalBatches, cancellationToken).NoSync();
                count += imported;
                failureCount += failed;
                batch.Clear();
            }

            if (batch.Count > 0)
            {
                batchNumber++;
                (int imported, int failed) = await ImportKeyBatch(db, batch, pendingEntries, batchNumber, totalBatches, cancellationToken).NoSync();
                count += imported;
                failureCount += failed;
            }

            if (failureCount > 0)
                _logger.LogWarning(">> REDIS: Completed disk import from {filePath}. Keys imported: {count}. Failures: {failureCount}", filePath,
                    count, failureCount);
            else
                _logger.LogInformation(">> REDIS: Completed disk import from {filePath}. Keys imported: {count}", filePath, count);

            return count;
        }
        catch (Exception e)
        {
            _logger.LogError(e, ">> REDIS: Error importing keys from disk: {filePath}", filePath);
            throw;
        }
    }

    private async ValueTask<(int importedCount, int failureCount)> ImportKeyBatch(IDatabase db,
        List<KeyValuePair<string, RedisDiskCloneEntry<string>>> keyValues, List<RedisDiskImportPendingEntry> pendingEntries,
        int batchNumber, int totalBatches, CancellationToken cancellationToken)
    {
        if (keyValues.Count == 0)
            return (0, 0);

        pendingEntries.Clear();
        var failureCount = 0;

        foreach (KeyValuePair<string, RedisDiskCloneEntry<string>> keyValue in keyValues)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (keyValue.Key.IsNullOrEmpty())
                    continue;

                string value = keyValue.Value.Value;

                if (value.IsNullOrEmpty())
                    continue;

                byte[] dumpedValue = value.ToBytesFromBase64();
                TimeSpan? ttl = null;

                if (keyValue.Value.TimeToLiveMilliseconds is > 0)
                    ttl = TimeSpan.FromMilliseconds(keyValue.Value.TimeToLiveMilliseconds.Value);

                pendingEntries.Add(new RedisDiskImportPendingEntry(keyValue.Key, dumpedValue, ttl));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                failureCount++;
                _logger.LogError(e, ">> REDIS: Error preparing key for disk import: {key}", keyValue.Key);
            }
        }

        if (pendingEntries.Count == 0)
            return (0, failureCount);

        _logger.LogInformation(">> REDIS: Starting disk import batch {batchNumber}/{totalBatches}. Keys queued: {queuedCount}", batchNumber,
            totalBatches, pendingEntries.Count);

        for (int i = 0; i < pendingEntries.Count; i++)
        {
            RedisDiskImportPendingEntry entry = pendingEntries[i];
            entry.RestoreTask = RestoreReplacing(db, entry);
            pendingEntries[i] = entry;
        }

        var importedCount = 0;
        var restoreFailureCount = 0;

        foreach (RedisDiskImportPendingEntry pendingEntry in pendingEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await pendingEntry.RestoreTask!.WaitAsync(cancellationToken).NoSync();
                importedCount++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                restoreFailureCount++;
                _logger.LogError(e, ">> REDIS: Error restoring key from disk import: {key}", pendingEntry.RedisKey);
            }
        }

        failureCount += restoreFailureCount;

        if (failureCount > 0)
        {
            _logger.LogWarning(
                ">> REDIS: Completed disk import batch {batchNumber}/{totalBatches}. Keys queued: {queuedCount}. Keys imported: {importedCount}. Failures: {failureCount}",
                batchNumber, totalBatches, pendingEntries.Count, importedCount, failureCount);
        }
        else
        {
            _logger.LogInformation(
                ">> REDIS: Completed disk import batch {batchNumber}/{totalBatches}. Keys queued: {queuedCount}. Keys imported: {importedCount}",
                batchNumber, totalBatches, pendingEntries.Count, importedCount);
        }

        return (importedCount, failureCount);
    }

    private static Task RestoreReplacing(IDatabase db, RedisDiskImportPendingEntry entry)
    {
        long ttlMilliseconds = entry.TimeToLive is { } ttl ? Math.Max(1, (long)Math.Ceiling(ttl.TotalMilliseconds)) : 0;
        try
        {
            return db.ExecuteAsync("RESTORE", entry.RedisKey, ttlMilliseconds, entry.Value, "REPLACE");
        }
        catch (Exception ex)
        {
            // Report synchronous failures alongside asynchronous failures for the same batch.
            return Task.FromException(ex);
        }
    }

    private List<IServer> GetWritableServers(ConnectionMultiplexer connection)
    {
        EndPoint[] endpoints = connection.GetEndPoints();

        if (endpoints.Length == 0)
            throw new InvalidOperationException("Redis ConnectionMultiplexer returned no endpoints.");

        var servers = new List<IServer>(endpoints.Length);

        foreach (EndPoint endpoint in endpoints)
        {
            try
            {
                IServer server = connection.GetServer(endpoint);

                if (!server.IsConnected || server.IsReplica)
                    continue;

                servers.Add(server);
            }
            catch (Exception e)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug(e, ">> REDIS: Unable to inspect Redis endpoint: {endpoint}", endpoint);
            }
        }

        if (servers.Count > 0)
            return servers;

        _logger.LogWarning(">> REDIS: No writable Redis endpoints were identified; falling back to the first connected endpoint for disk clone");

        foreach (EndPoint endpoint in endpoints)
        {
            IServer server = connection.GetServer(endpoint);

            if (server.IsConnected)
            {
                servers.Add(server);
                break;
            }
        }

        if (servers.Count == 0)
            throw new InvalidOperationException("Redis ConnectionMultiplexer returned no connected endpoints.");

        return servers;
    }

    private static async ValueTask WriteClone(RedisDiskClone<byte[]> clone, string path, CancellationToken cancellationToken)
    {
        string fullPath = Path.GetFullPath(path);
        string temporaryPath = Path.Combine(Path.GetDirectoryName(fullPath)!, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, useAsync: true))
            {
                await JsonUtil.SerializeToStream(stream, clone, LibraryJsonContext.Get<RedisDiskClone<byte[]>>(), cancellationToken).NoSync();
                await stream.FlushAsync(cancellationToken).NoSync();
            }
            System.IO.File.Move(temporaryPath, fullPath, overwrite: true);
        }
        finally
        {
            System.IO.File.Delete(temporaryPath);
        }
    }
}
