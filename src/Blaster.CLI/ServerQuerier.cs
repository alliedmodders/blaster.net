// SPDX-License-Identifier: GPL-3.0-or-later
// Blaster (C) Copyright 2014 AlliedModders LLC

using System.Net;
using System.Net.Sockets;
using Blaster.Batch;
using Blaster.Valve;
using Microsoft.Extensions.Logging;

namespace Blaster.CLI;

/// <summary>
/// Orchestrates master server queries and server info retrieval.
/// </summary>
public class CliServerQuerier
{
    private readonly int _maxConcurrency;
    private readonly MasterServerTransport _transport;
    private readonly string? _steamUsername;
    private readonly string? _steamPassword;
    private readonly string? _webApiKey;
    private readonly bool _includeFakeIp;
    private readonly int _maxServersPerHost;
    private readonly ILoggerFactory _loggerFactory;

    public CliServerQuerier(
        int maxConcurrency,
        MasterServerTransport transport,
        string? steamUsername,
        string? steamPassword,
        string? webApiKey,
        bool includeFakeIp,
        ILoggerFactory loggerFactory,
        int maxServersPerHost = ValveConstants.DefaultMaxServersPerHost)
    {
        _maxConcurrency = maxConcurrency;
        _transport = transport;
        _steamUsername = steamUsername;
        _steamPassword = steamPassword;
        _webApiKey = webApiKey;
        _includeFakeIp = includeFakeIp;
        _maxServersPerHost = maxServersPerHost;
        _loggerFactory = loggerFactory;
    }

    private MasterServerQuerier CreateMasterQuerier()
    {
        var logger = _loggerFactory.CreateLogger<MasterServerQuerier>();
        var querier = _transport == MasterServerTransport.WebApi
            ? MasterServerQuerier.CreateWebApi(_webApiKey!, logger)
            : new MasterServerQuerier(username: _steamUsername, password: _steamPassword, logger: logger);
        querier.MaxServersPerHost = _maxServersPerHost;
        return querier;
    }

    /// <summary>
    /// Queries the master server for servers and retrieves their info/rules.
    /// </summary>
    public async Task<List<QueryResult>> QueryServersAsync(int[] appIds, bool skipInfo = false, bool skipRules = false)
    {
        var results = new List<QueryResult>();
        var resultsLock = new object();

        try
        {
            // Keyed by endpoint so the GMS-reported player/bot counts and discovered AppId travel with
            // each server into the A2S pass, where they override the server's own (more easily spoofable) counts.
            var masterServers = new Dictionary<string, (MasterServerEntry Entry, int AppId)>();
            var fakeIpServers = new List<FakeIpServer>();

            // One querier kept alive for the whole run so fake-IP servers can be queried after the
            // master fan-out (and so an owned Web API source isn't disposed mid-run).
            using var querier = CreateMasterQuerier();
            querier.IncludeFakeIp = _includeFakeIp;

            foreach (var appId in appIds)
            {
                try
                {
                    querier.ClearFilters();
                    querier.FilterAppIds((AppId)appId);
                    await querier.QueryAsync(servers =>
                    {
                        foreach (var server in servers)
                        {
                            masterServers[server.EndPoint.ToString()] = (server, appId);
                        }
                        return Task.CompletedTask;
                    });

                    if (_includeFakeIp)
                    {
                        fakeIpServers.AddRange(querier.FakeIpServers);
                    }
                }
                catch (Exception ex)
                {
                    lock (resultsLock)
                    {
                        results.Add(new QueryResult { AppId = appId, Error = $"Master server query failed: {ex.Message}" });
                    }
                }
            }

            // Drop servers on spam-farm hosts the master querier flagged. Most are never emitted, but a
            // host can be flagged after some of its servers were already collected here, so prune them.
            PruneSpamHosts(masterServers, querier.SpamHosts);

            if (masterServers.Count == 0 && fakeIpServers.Count == 0)
            {
                return results;
            }

            // Directly-addressable servers go over UDP A2S; fake-IP servers over QueryByFakeIP. Run both
            // concurrently.
            var directTask = Task.Run(() =>
            {
                if (masterServers.Count == 0)
                {
                    return;
                }

                // Spread ports hosted on the same IP evenly across the batch to avoid burst rate-limiting.
                var serverList = InterleaveByHost(masterServers.Values, item => item.Entry.EndPoint.Address);
                var batch = new ServerBatch(serverList, skipInfo, skipRules);

                // Report progress so the (otherwise silent) A2S pass doesn't look hung.
                var progress = new ProgressLogger(_loggerFactory.CreateLogger<CliServerQuerier>(), batch.Count);

                var processor = new BatchProcessor(item =>
                {
                    if (item is ServerQueryItem queryItem)
                    {
                        ProcessServer(queryItem, results, resultsLock, progress);
                    }
                }, maxTasks: _maxConcurrency);

                processor.AddBatch(batch);
                processor.Finish();
            });

            var fakeProgress = new ProgressLogger(
                _loggerFactory.CreateLogger<CliServerQuerier>(), fakeIpServers.Count, "fake-IP servers");
            var fakeIpTask = ProcessFakeIpServersAsync(querier, fakeIpServers, skipInfo, skipRules, results, resultsLock, fakeProgress);

            await Task.WhenAll(directTask, fakeIpTask);
        }
        catch (Exception ex)
        {
            lock (resultsLock)
            {
                results.Add(new QueryResult
                {
                    Error = $"Unexpected error: {ex.Message}"
                });
            }
        }

        return results;
    }

    /// <summary>
    /// Spreads endpoints sharing the same physical IP address evenly across the entire query list
    /// so concurrent workers do not burst-flood multi-instance hosts.
    /// </summary>
    internal static List<T> InterleaveByHost<T>(IEnumerable<T> items, Func<T, IPAddress> addressSelector)
    {
        var groups = items
            .GroupBy(addressSelector)
            .Select(g => g.ToList())
            .OrderByDescending(g => g.Count)
            .ToList();

        if (groups.Count == 0)
        {
            return [];
        }

        int maxHostCount = groups[0].Count;
        if (maxHostCount <= 1)
        {
            return groups.SelectMany(g => g).ToList();
        }

        var buckets = new List<T>[maxHostCount];
        for (int b = 0; b < maxHostCount; b++)
        {
            buckets[b] = [];
        }

        int hostOffset = 0;
        foreach (var group in groups)
        {
            int k = group.Count;
            for (int i = 0; i < k; i++)
            {
                int bucketIndex = (int)((((long)i * maxHostCount) / k + hostOffset) % maxHostCount);
                buckets[bucketIndex].Add(group[i]);
            }
            hostOffset++;
        }

        var interleaved = new List<T>(groups.Sum(g => g.Count));
        foreach (var bucket in buckets)
        {
            interleaved.AddRange(bucket);
        }

        return interleaved;
    }

    /// <summary>
    /// Queries fake-IP (SDR) servers via QueryByFakeIP. Runs concurrently with the UDP A2S batch; the
    /// underlying transport serializes/throttles the calls itself.
    /// </summary>
    private static async Task ProcessFakeIpServersAsync(
        MasterServerQuerier querier, List<FakeIpServer> servers, bool skipInfo, bool skipRules, List<QueryResult> results, object resultsLock, ProgressLogger progress)
    {
        foreach (var fake in servers)
        {
            var result = new QueryResult { Server = fake.EndPoint.ToString(), AppId = (int)fake.AppId };
            bool fakeInfoFailed = false;

            if (!skipInfo)
            {
                try
                {
                    var info = await querier.QueryFakeServerInfoAsync(fake);
                    if (info != null)
                    {
                        // Trust the GMS player/bot counts over the relayed ping reply.
                        fake.ApplyAuthoritativeCounts(info);
                        result.Info = info;
                    }
                    else
                    {
                        result.InfoError = "QueryByFakeIP returned no data";
                        fakeInfoFailed = true;
                    }
                }
                catch (Exception ex)
                {
                    result.InfoError = $"QueryByFakeIP failed: {ex.Message}";
                    fakeInfoFailed = true;
                }
            }

            if (!skipRules)
            {
                if (fakeInfoFailed)
                {
                    result.RulesError = $"QueryByFakeIP rules skipped: {result.InfoError}";
                }
                else
                {
                    try
                    {
                        var rules = await querier.QueryFakeServerRulesAsync(fake);
                        if (rules != null)
                        {
                            result.Rules = rules;
                        }
                        else
                        {
                            result.RulesError = "QueryByFakeIP returned no rules data";
                        }
                    }
                    catch (Exception ex)
                    {
                        result.RulesError = $"QueryByFakeIP rules failed: {ex.Message}";
                    }
                }
            }

            lock (resultsLock)
            {
                results.Add(result);
            }

            progress.Increment();
        }
    }

    private void PruneSpamHosts(Dictionary<string, (MasterServerEntry Entry, int AppId)> servers, IReadOnlyCollection<IPAddress> spamHosts)
    {
        if (spamHosts.Count == 0)
        {
            return;
        }

        var spam = spamHosts as ISet<IPAddress> ?? spamHosts.ToHashSet();
        var doomed = servers.Where(kv => spam.Contains(kv.Value.Entry.EndPoint.Address)).Select(kv => kv.Key).ToList();
        foreach (var key in doomed)
        {
            servers.Remove(key);
        }

        _loggerFactory.CreateLogger<CliServerQuerier>().LogInformation(
            "Spam filter: {Hosts} farm host(s); dropped {Dropped} already-collected server(s).", spam.Count, doomed.Count);
    }

    private void ProcessServer(ServerQueryItem item, List<QueryResult> results, object resultsLock, ProgressLogger progress)
    {
        var result = new QueryResult
        {
            Server = item.Server,
            AppId = item.AppId
        };

        try
        {
            using (var querier = new ServerQuerier(item.Server, TimeSpan.FromSeconds(5)))
            {
                bool infoUnreachable = false;

                // Query server info
                if (!item.SkipInfo)
                {
                    try
                    {
                        var info = querier.QueryInfo();
                        // Trust the GMS player/bot/max-player counts over the server's own A2S_INFO reply.
                        item.Entry.ApplyAuthoritativeCounts(info);
                        result.Info = info;
                    }
                    catch (Exception ex)
                    {
                        result.InfoError = $"Info query failed: {ex.Message}";
                        if (ex is TimeoutException or SocketException)
                        {
                            infoUnreachable = true;
                        }
                    }
                }

                // Query server rules (skip if A2S_INFO already timed out or hit a socket error)
                if (!item.SkipRules)
                {
                    if (infoUnreachable)
                    {
                        result.RulesError = $"Rules query skipped: {result.InfoError}";
                    }
                    else
                    {
                        try
                        {
                            result.Rules = querier.QueryRules();
                        }
                        catch (Exception ex)
                        {
                            result.RulesError = $"Rules query failed: {ex.Message}";
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            result.Error = $"Unexpected error: {ex.Message}";
        }

        lock (resultsLock)
        {
            results.Add(result);
        }

        progress.Increment();
    }
}

/// <summary>
/// Result of querying a single server.
/// </summary>
public class QueryResult
{
    public string? Server { get; set; }
    public int AppId { get; set; }
    public ServerInfo? Info { get; set; }
    public string? InfoError { get; set; }
    public Dictionary<string, string>? Rules { get; set; }
    public string? RulesError { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// Item representing a single server to query. Carries the master-server entry so the GMS player/bot
/// counts are available when the A2S reply comes back.
/// </summary>
public class ServerQueryItem
{
    public required MasterServerEntry Entry { get; init; }
    public string Server => Entry.EndPoint.ToString();
    public int AppId { get; set; }
    public bool SkipInfo { get; set; }
    public bool SkipRules { get; set; }
}

/// <summary>
/// Batch implementation for server queries.
/// </summary>
public class ServerBatch : IBatch
{
    private readonly List<ServerQueryItem> _items;

    public ServerBatch(IEnumerable<(MasterServerEntry Entry, int AppId)> servers, bool skipInfo, bool skipRules)
    {
        _items = servers
            .Select(s => new ServerQueryItem
            {
                Entry = s.Entry,
                AppId = s.AppId,
                SkipInfo = skipInfo,
                SkipRules = skipRules
            })
            .ToList();
    }

    public ServerBatch(IEnumerable<MasterServerEntry> servers, int[] appIds, bool skipInfo, bool skipRules)
    {
        _items = new List<ServerQueryItem>();
        var interleaved = CliServerQuerier.InterleaveByHost(servers, s => s.EndPoint.Address);

        foreach (var server in interleaved)
        {
            foreach (var appId in appIds)
            {
                _items.Add(new ServerQueryItem
                {
                    Entry = server,
                    AppId = appId,
                    SkipInfo = skipInfo,
                    SkipRules = skipRules
                });
            }
        }
    }

    public object Item(int index) => _items[index];
    public int Count => _items.Count;
}
