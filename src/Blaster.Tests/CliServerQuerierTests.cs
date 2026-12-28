// SPDX-License-Identifier: GPL-3.0-or-later
// Blaster (C) Copyright 2014 AlliedModders LLC

using Blaster.CLI;
using Blaster.Valve;
using Microsoft.Extensions.Logging.Abstractions;

namespace Blaster.Tests;

public class CliServerQuerierTests
{
    [Fact]
    public async Task QueryServers_MultipleAppIds_ReportsEachServerOnceUnderItsOwnApp()
    {
        var master = new SimulatedMasterServer(
        [
            SimServer.Empty((uint)AppId.CSS, "192.0.2.1", 27015, "css", "de_dust2"),
            SimServer.Empty((uint)AppId.TF2, "192.0.2.2", 27015, "tf2", "cp_dustbowl"),
        ]);
        var querier = new CliServerQuerier(
            maxConcurrency: 2, MasterServerTransport.Steam, steamUsername: null, steamPassword: null,
            webApiKey: null, includeFakeIp: false, NullLoggerFactory.Instance)
        {
            MasterQuerierFactory = () => new MasterServerQuerier(master)
        };

        var results = await querier.QueryServersAsync(
            [(int)AppId.CSS, (int)AppId.TF2], skipInfo: true, skipRules: true);

        Assert.Equal(
            [("192.0.2.1:27015", (int)AppId.CSS), ("192.0.2.2:27015", (int)AppId.TF2)],
            results.Select(r => (r.Server!, r.AppId)).Order());
    }
}
