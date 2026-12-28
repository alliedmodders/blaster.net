// SPDX-License-Identifier: GPL-3.0-or-later
// Blaster (C) Copyright 2014 AlliedModders LLC

using System.Net;
using System.Net.Sockets;
using Blaster.Valve;

namespace Blaster.Tests;

/// <summary>
/// Drives <see cref="ServerQuerier"/> against a scripted server on the loopback interface.
/// </summary>
public class ServerQuerierTests
{
    [Fact]
    public void QueryRules_UnsplitReplyLargerThanMtu_IsNotTruncated()
    {
        var rules = Enumerable.Range(0, 400).ToDictionary(i => $"sv_test_rule_{i}", i => $"value {i}");
        using var server = new FakeServer(_ => [RulesReply(rules)]);
        using var querier = server.CreateQuerier();

        Assert.Equal(rules, querier.QueryRules());
    }

    private static byte[] RulesReply(Dictionary<string, string> rules)
    {
        var packet = new PacketBuilder();
        packet.WriteInt32(-1);
        packet.WriteUInt8(ValveConstants.S2A_RULES);
        packet.WriteUInt16((ushort)rules.Count);
        foreach (var (key, value) in rules)
        {
            packet.WriteCString(key);
            packet.WriteCString(value);
        }
        return packet.GetBytes();
    }

    /// <summary>
    /// Answers each request with whatever datagrams the script returns, in order.
    /// </summary>
    private sealed class FakeServer : IDisposable
    {
        private readonly UdpClient _socket = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly Func<byte[], IEnumerable<byte[]>> _respond;

        public FakeServer(Func<byte[], IEnumerable<byte[]>> respond)
        {
            _respond = respond;
            new Thread(Run) { IsBackground = true }.Start();
        }

        public ServerQuerier CreateQuerier(TimeSpan? timeout = null) =>
            new(_socket.Client.LocalEndPoint!.ToString()!, timeout ?? TimeSpan.FromSeconds(3));

        private void Run()
        {
            try
            {
                while (true)
                {
                    var client = new IPEndPoint(IPAddress.Any, 0);
                    byte[] request = _socket.Receive(ref client);
                    foreach (byte[] datagram in _respond(request))
                    {
                        _socket.Send(datagram, client);
                    }
                }
            }
            catch (Exception)
            {
                // Disposed, or the script rejected a request; the querier then times out and the test fails.
            }
        }

        public void Dispose() => _socket.Dispose();
    }
}
