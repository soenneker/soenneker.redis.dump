using Soenneker.Utils.File.Abstract;
using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Soenneker.Enums.JsonOptions;
using Soenneker.Redis.Client.Abstract;
using Soenneker.Redis.Dump.Abstract;
using Soenneker.Tests.HostedUnit;
using Soenneker.Utils.Json;
using StackExchange.Redis;

namespace Soenneker.Redis.Dump.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public sealed class RedisDumpUtilTests : HostedUnitTest
{
    private readonly IFileUtil _fileUtil;

    private readonly IRedisDumpUtil _util;
    private readonly IRedisClient _redisClient;
    private readonly string _connectionString;

    public RedisDumpUtilTests(Host host) : base(host)
    {
        _fileUtil = Resolve<IFileUtil>(true);
        _util = Resolve<IRedisDumpUtil>(true);
        _redisClient = Resolve<IRedisClient>(true);

        IConfiguration config = Resolve<IConfiguration>(true);
        _connectionString = config.GetValue<string>("Azure:Redis:ConnectionString")!;
    }

    [Test]
    public async ValueTask CloneToDisk_should_write_redis_keys_to_file(CancellationToken cancellationToken)
    {
        string redisKey = $"test:{Faker.Random.AlphaNumeric(20)}";
        string value = Faker.Random.AlphaNumeric(20);
        string filePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json");
        IDatabase db = await GetDb(cancellationToken);

        try
        {
            await db.StringSetAsync(redisKey, value);

            int count = await _util.CloneToDisk(filePath, _connectionString, cancellationToken);

            count.Should().BeGreaterThan(0);
            (await _fileUtil.Exists(filePath, cancellationToken: cancellationToken)).Should().BeTrue();

            string json = await _fileUtil.Read(filePath, cancellationToken: cancellationToken);
            json.Should().Contain(redisKey);
            byte[]? dump = await db.KeyDumpAsync(redisKey);
            string encoded = JsonNode.Parse(json)!["KeyValues"]![redisKey]!["Value"]!.GetValue<string>();
            encoded.Should().Be(Convert.ToBase64String(dump!));
        }
        finally
        {
            await db.KeyDeleteAsync(redisKey);

            if ((await _fileUtil.Exists(filePath)))
                await _fileUtil.Delete(filePath);
        }
    }

    [Test]
    public async ValueTask ImportFromDisk_should_restore_cloned_keys(CancellationToken cancellationToken)
    {
        string redisKey = $"test:{Faker.Random.AlphaNumeric(20)}";
        string value = Faker.Random.AlphaNumeric(20);
        string filePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json");
        IDatabase db = await GetDb(cancellationToken);

        try
        {
            await db.StringSetAsync(redisKey, value);
            await _util.CloneToDisk(filePath, _connectionString, cancellationToken);
            await KeepOnlyRedisKey(filePath, redisKey, cancellationToken);

            await db.StringSetAsync(redisKey, "destination-value");

            int count = await _util.ImportFromDisk(filePath, _connectionString, cancellationToken);

            count.Should().Be(1);

            RedisValue result = await db.StringGetAsync(redisKey);
            result.ToString().Should().Be(value);
        }
        finally
        {
            await db.KeyDeleteAsync(redisKey);

            if ((await _fileUtil.Exists(filePath)))
                await _fileUtil.Delete(filePath);
        }
    }

    private async ValueTask<IDatabase> GetDb(CancellationToken cancellationToken)
    {
        ConnectionMultiplexer connection = await _redisClient.Get(_connectionString, cancellationToken);
        return connection.GetDatabase();
    }

    private async Task KeepOnlyRedisKey(string filePath, string redisKey, CancellationToken cancellationToken)
    {
        string json = await _fileUtil.Read(filePath, cancellationToken: cancellationToken);
        JsonObject? node = JsonNode.Parse(json) as JsonObject;

        JsonObject? keyValues = node?["KeyValues"] as JsonObject ?? node?["keyValues"] as JsonObject;

        if (keyValues is null)
            throw new InvalidOperationException("Redis clone file did not contain keyValues.");

        foreach (string key in keyValues.Select(item => item.Key).Where(item => item != redisKey).ToArray())
            keyValues.Remove(key);

        string filteredJson = JsonUtil.Serialize(node, JsonOptionType.Pretty)!;
        await _fileUtil.Write(filePath, filteredJson, cancellationToken: cancellationToken);
    }
}
