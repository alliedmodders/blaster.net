// SPDX-License-Identifier: GPL-3.0-or-later
// Blaster (C) Copyright 2014 AlliedModders LLC

using Blaster.AmStats;
using Blaster.Valve;
using static Blaster.Tests.ServerQuerierTests;

namespace Blaster.Tests;

public class StatsCollectorTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(300);

    [Fact]
    public void QueryServer_WithRules_ReturnsInfoAndRules()
    {
        var rules = new Dictionary<string, string> { ["sourcemod_version"] = "1.12" };
        using var fake = new FakeServer(request =>
            [request[4] == ValveConstants.A2S_INFO ? InfoReply(17, AppId.CSS) : RulesReply(rules)]);

        var server = StatsCollector.QueryServer(new MasterServerEntry(fake.EndPoint, 5, 1, 24), Timeout);

        Assert.Equal("Test Server", server.Info!.Name);
        Assert.Equal(24, server.Info.MaxPlayers);
        Assert.Equal(rules, server.Rules);
    }

    [Fact]
    public void QueryServer_RulesUnanswered_StillReturnsServer()
    {
        using var fake = new FakeServer(request =>
            request[4] == ValveConstants.A2S_INFO ? [InfoReply(17, AppId.CSS)] : []);

        var server = StatsCollector.QueryServer(new MasterServerEntry(fake.EndPoint, 5, 1, 24), Timeout);

        Assert.Equal("Test Server", server.Info!.Name);
        Assert.Empty(server.Rules);
    }

    [Fact]
    public void QueryServer_InfoUnanswered_Throws()
    {
        using var fake = new FakeServer(_ => []);

        Assert.Throws<TimeoutException>(
            () => StatsCollector.QueryServer(new MasterServerEntry(fake.EndPoint, 0, 0, 24), Timeout));
    }
}
