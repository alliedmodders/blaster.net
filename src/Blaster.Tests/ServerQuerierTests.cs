// SPDX-License-Identifier: GPL-3.0-or-later
// Blaster (C) Copyright 2014 AlliedModders LLC

using System.IO.Hashing;
using System.Net;
using System.Net.Sockets;
using Blaster.Valve;
using SharpCompress.Compressors;
using SharpCompress.Compressors.BZip2;

namespace Blaster.Tests;

/// <summary>
/// Drives <see cref="ServerQuerier"/> against a scripted server on the loopback interface.
/// </summary>
public class ServerQuerierTests
{
    private static readonly byte[] Challenge = [0x11, 0x22, 0x33, 0x44];
    private static readonly byte[] PlayerReply = [0xff, 0xff, 0xff, 0xff, ValveConstants.S2A_PLAYER, 0];

    private static readonly Dictionary<string, string> Rules =
        Enumerable.Range(0, 60).ToDictionary(i => $"sv_test_rule_{i}", i => $"value {i}");

    public enum SplitLayout { GoldSrc, OldSource, Source }

    [Theory]
    [InlineData(SplitLayout.Source, 17, AppId.CSS)]
    [InlineData(SplitLayout.Source, 7, AppId.CSS)]
    [InlineData(SplitLayout.Source, 7, AppId.L4D1)]
    [InlineData(SplitLayout.OldSource, 17, AppId.SDK2006)]
    [InlineData(SplitLayout.OldSource, 7, AppId.SDK2006)]
    [InlineData(SplitLayout.GoldSrc, 48, AppId.CS)]
    [InlineData(SplitLayout.GoldSrc, 48, AppId.CS_CZ)]
    public void QueryRules_SplitReply_DoesNotDependOnReportedProtocol(SplitLayout layout, byte protocol, AppId appId)
    {
        using var server = new FakeServer(request => request[4] == ValveConstants.A2S_INFO
            ? [InfoReply(protocol, appId)]
            : Split(RulesReply(Rules), layout));
        using var querier = server.CreateQuerier();

        querier.QueryInfo();

        Assert.Equal(Rules, querier.QueryRules());
    }

    [Theory]
    [InlineData(SplitLayout.Source)]
    [InlineData(SplitLayout.OldSource)]
    [InlineData(SplitLayout.GoldSrc)]
    public void QueryRules_SplitReply_WorksWithoutInfo(SplitLayout layout)
    {
        using var server = new FakeServer(_ => Split(RulesReply(Rules), layout));
        using var querier = server.CreateQuerier();

        Assert.Equal(Rules, querier.QueryRules());
    }

    [Fact]
    public void QueryRules_CompressedSplitReply_IsDecompressed()
    {
        byte[] reply = RulesReply(Rules);
        using var server = new FakeServer(_ => Split(Compress(reply), SplitLayout.OldSource, 0x80000001, size: 100));
        using var querier = server.CreateQuerier();

        Assert.Equal(Rules, querier.QueryRules());
    }

    [Theory]
    [InlineData(SplitLayout.Source)]
    [InlineData(SplitLayout.OldSource)]
    public void QueryRules_FragmentsOutOfOrder_AreReassembled(SplitLayout layout)
    {
        using var server = new FakeServer(_ => Split(RulesReply(Rules), layout).Reverse());
        using var querier = server.CreateQuerier();

        Assert.Equal(Rules, querier.QueryRules());
    }

    [Fact]
    public void QueryRules_DuplicateAndUnrelatedDatagrams_AreIgnored()
    {
        using var server = new FakeServer(_ =>
        {
            var fragments = Split(RulesReply(Rules), SplitLayout.Source);
            var unrelated = Split(RulesReply(new() { ["other"] = new string('x', 2000) }), SplitLayout.Source, sequenceId: 99);
            return [fragments[0], fragments[0], unrelated[1], PlayerReply, .. fragments[1..]];
        });
        using var querier = server.CreateQuerier();

        Assert.Equal(Rules, querier.QueryRules());
    }

    [Fact]
    public void QueryRules_LateRepliesToEarlierQuery_AreIgnored()
    {
        using var server = new FakeServer(_ => [InfoReply(17, AppId.CSS), PlayerReply, RulesReply(Rules)]);
        using var querier = server.CreateQuerier();

        Assert.Equal(Rules, querier.QueryRules());
    }

    [Fact]
    public void QueryRules_UnsplitReplyLargerThanMtu_IsNotTruncated()
    {
        var rules = Enumerable.Range(0, 400).ToDictionary(i => $"sv_test_rule_{i}", i => $"value {i}");
        using var server = new FakeServer(_ => [RulesReply(rules)]);
        using var querier = server.CreateQuerier();

        Assert.Equal(rules, querier.QueryRules());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(ValveConstants.MaxChallengeReplies)]
    public void Queries_RepeatedChallenges_AreAllAnswered(int count)
    {
        int seen = 0;
        using var server = new FakeServer(request =>
        {
            // Each challenge differs; only the one just issued is accepted.
            bool answered = seen > 0 && request[^4..].SequenceEqual(ChallengeReply((byte)seen)[5..]);
            Assert.True(seen == 0 || answered);
            if (seen < count)
            {
                return [ChallengeReply((byte)++seen)];
            }

            seen = 0;
            return [request[4] == ValveConstants.A2S_INFO ? InfoReply(17, AppId.CSS) : RulesReply(Rules)];
        });
        using var querier = server.CreateQuerier();

        Assert.Equal("Test Server", querier.QueryInfo().Name);
        Assert.Equal(Rules, querier.QueryRules());
    }

    [Fact]
    public void Queries_EndlessChallenges_GiveUp()
    {
        using var server = new FakeServer(_ => [ChallengeReply(1)]);
        using var querier = server.CreateQuerier();

        Assert.Throws<ServerQueryException>(() => querier.QueryInfo());
        Assert.Throws<ServerQueryException>(() => querier.QueryRules());
    }

    [Fact]
    public void QueryInfo_PlayerReplyBeforeInfo_IsIgnored()
    {
        using var server = new FakeServer(_ => [PlayerReply, InfoReply(48, AppId.CS)]);
        using var querier = server.CreateQuerier();

        Assert.Equal("Test Server", querier.QueryInfo().Name);
    }

    [Fact]
    public void QueryInfo_RefusalMessage_IsReported()
    {
        byte[] ban = [0xff, 0xff, 0xff, 0xff, ValveConstants.A2A_PRINT, .. "You have been banned from this server.\n\0"u8];
        using var server = new FakeServer(_ => [ban]);
        using var querier = server.CreateQuerier();

        var ex = Assert.Throws<ServerQueryException>(() => querier.QueryInfo());
        Assert.EndsWith("You have been banned from this server.", ex.Message);
    }

    [Fact]
    public void QueryInfo_IgnoredDatagrams_DoNotExtendTimeout()
    {
        using var server = new FakeServer(_ => Enumerable.Range(0, 20).Select(_ =>
        {
            Thread.Sleep(100);
            return PlayerReply;
        }));
        using var querier = server.CreateQuerier(TimeSpan.FromMilliseconds(300));

        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        Assert.Throws<TimeoutException>(() => querier.QueryInfo());
        Assert.True(elapsed.ElapsedMilliseconds < 1500, $"took {elapsed.ElapsedMilliseconds}ms");
    }

    [Theory]
    [InlineData(new byte[] { 0xfe, 0xff, 0xff, 0xff })]
    [InlineData(new byte[] { 0xfe, 0xff, 0xff, 0xff, 1, 0, 0, 0, 0, 0, 0, 0 })] // No fragments
    [InlineData(new byte[] { 0xfe, 0xff, 0xff, 0xff, 1, 0, 0, 0, 1, 1, 0, 0 })] // Fragment 2 of 1
    [InlineData(new byte[] { 0xfe, 0xff, 0xff, 0xff, 1, 0, 0, 0, 1, 0, 0, 0 })] // No reply inside
    public void QueryRules_MalformedSplitPacket_Throws(byte[] datagram)
    {
        using var server = new FakeServer(_ => [datagram]);
        using var querier = server.CreateQuerier();

        Assert.Throws<ServerQueryException>(() => querier.QueryRules());
    }

    private static byte[] ChallengeReply(byte seed) =>
        [0xff, 0xff, 0xff, 0xff, ValveConstants.S2C_CHALLENGE, .. Challenge.Select(b => (byte)(b + seed))];

    internal static byte[] InfoReply(byte protocol, AppId appId)
    {
        var packet = new PacketBuilder();
        packet.WriteInt32(-1);
        packet.WriteUInt8(ValveConstants.S2A_INFO_SOURCE);
        packet.WriteUInt8(protocol);
        packet.WriteCString("Test Server");
        packet.WriteCString("de_dust2");
        packet.WriteCString("cstrike");
        packet.WriteCString("Test Game");
        packet.WriteUInt16((ushort)appId);
        packet.WriteBytes([0, 32, 0, (byte)'d', (byte)'l', 0, 1]);
        packet.WriteCString("1.0.0.0");
        return packet.GetBytes();
    }

    internal static byte[] RulesReply(Dictionary<string, string> rules)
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

    private static byte[] Compress(byte[] data)
    {
        using var compressed = new MemoryStream();
        using (var bzip = BZip2Stream.Create(compressed, CompressionMode.Compress, false))
        {
            bzip.Write(data);
        }

        var packet = new PacketBuilder();
        packet.WriteUInt32((uint)data.Length);
        packet.WriteUInt32(Crc32.HashToUInt32(data));
        packet.WriteBytes(compressed.ToArray());
        return packet.GetBytes();
    }

    private static byte[][] Split(byte[] reply, SplitLayout layout, uint sequenceId = 1, int size = 500)
    {
        var chunks = reply.Chunk(size).ToArray();
        Assert.True(chunks.Length > 1);

        return chunks.Select((chunk, i) =>
        {
            var packet = new PacketBuilder();
            packet.WriteInt32(-2);
            packet.WriteUInt32(sequenceId);
            if (layout == SplitLayout.GoldSrc)
            {
                packet.WriteUInt8((byte)(i << 4 | chunks.Length));
            }
            else
            {
                packet.WriteUInt8((byte)chunks.Length);
                packet.WriteUInt8((byte)i);
                if (layout == SplitLayout.Source)
                {
                    packet.WriteUInt16((ushort)size);
                }
            }
            packet.WriteBytes(chunk);
            return packet.GetBytes();
        }).ToArray();
    }

    /// <summary>
    /// Answers each request with whatever datagrams the script returns, in order.
    /// </summary>
    internal sealed class FakeServer : IDisposable
    {
        private readonly UdpClient _socket = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly Func<byte[], IEnumerable<byte[]>> _respond;

        public FakeServer(Func<byte[], IEnumerable<byte[]>> respond)
        {
            _respond = respond;
            new Thread(Run) { IsBackground = true }.Start();
        }

        public IPEndPoint EndPoint => (IPEndPoint)_socket.Client.LocalEndPoint!;

        public ServerQuerier CreateQuerier(TimeSpan? timeout = null) =>
            new(EndPoint.ToString(), timeout ?? TimeSpan.FromSeconds(3));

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
