// SPDX-License-Identifier: GPL-3.0-or-later
// Blaster (C) Copyright 2014 AlliedModders LLC

using System.IO.Hashing;
using SharpCompress.Compressors;
using SharpCompress.Compressors.BZip2;

namespace Blaster.Valve;

/// <summary>
/// Queries individual game servers for info, rules, and player data.
/// </summary>
public class ServerQuerier(string hostAndPort, TimeSpan timeout) : IDisposable
{
    private readonly UdpSocket _socket = new(hostAndPort, timeout);
    private ServerInfo? _cachedInfo;

    private const int SinglePacketHeader = -1;
    private const int SplitPacketHeader = -2;

    /// <summary>
    /// Queries the server for info using A2S_INFO.
    /// </summary>
    public ServerInfo QueryInfo()
    {
        var info = new ServerInfo
        {
            Address = _socket.RemoteAddr
        };

        ParseA2SInfoReply(info, QueryInfoInternal());

        _cachedInfo = info;
        return info;
    }

    private byte[] QueryInfoInternal()
    {
        var packet = new PacketBuilder();
        packet.WriteBytes([0xff, 0xff, 0xff, 0xff, ValveConstants.A2S_INFO]);
        packet.WriteCString("Source Engine Query");
        byte[] request = packet.GetBytes();

        // Unlike A2S_RULES, the first request carries no challenge field at all.
        return Exchange(request, request, IsInfoReply);

        static bool IsInfoReply(byte[] data) =>
            GetReplyType(data) is ValveConstants.S2A_INFO_SOURCE or ValveConstants.S2A_INFO_GOLDSRC;
    }

    /// <summary>
    /// Sends a request and returns the first datagram accepted by <paramref name="isReply"/>.
    /// </summary>
    /// <remarks>
    /// Every challenge is answered by resending the request with that challenge appended. Anything else is
    /// ignored: it may be a late reply to an earlier query on this socket, and some Half-Life 1 servers
    /// volunteer a player list ahead of their info reply.
    /// </remarks>
    private byte[] Exchange(byte[] firstRequest, byte[] requestPrefix, Func<byte[], bool> isReply)
    {
        _socket.Send(firstRequest);
        long deadline = _socket.StartDeadline();
        int challenges = 0;

        while (true)
        {
            byte[] data = _socket.Recv(deadline);
            if (isReply(data))
            {
                return data;
            }

            switch (GetReplyType(data))
            {
                case ValveConstants.S2C_CHALLENGE when data.Length >= 9:
                    if (++challenges > ValveConstants.MaxChallengeReplies)
                    {
                        throw new ServerQueryException("Server kept reissuing challenges");
                    }

                    _socket.Send([.. requestPrefix, .. data.AsSpan(5, 4)]);
                    deadline = _socket.StartDeadline();
                    break;

                case ValveConstants.A2A_PRINT:
                    string message = System.Text.Encoding.UTF8.GetString(data, 5, data.Length - 5).Trim('\0', '\r', '\n', ' ');
                    throw new ServerQueryException($"Server refused query: {message}");
            }
        }
    }

    /// <summary>
    /// Gets the type byte of an unsplit reply, or null if the datagram isn't one.
    /// </summary>
    private static byte? GetReplyType(byte[] data) =>
        data.Length >= 5 && BitConverter.ToInt32(data, 0) == SinglePacketHeader ? data[4] : null;

    private static void ParseA2SInfoReply(ServerInfo info, byte[] data)
    {
        var reader = new PacketReader(data);

        if (reader.ReadInt32() != -1)
        {
            throw new ServerQueryException("Bad packet header");
        }

        info.InfoVersion = reader.ReadUInt8();

        switch (info.InfoVersion)
        {
            case ValveConstants.S2A_INFO_SOURCE:
                ParseNewInfo(reader, info);
                break;
            case ValveConstants.S2A_INFO_GOLDSRC:
                ParseOldInfo(reader, info);
                break;
            default:
                throw new ServerQueryException($"Unknown A2S_INFO version: {info.InfoVersion}");
        }
    }

    private static void ParseNewInfo(PacketReader reader, ServerInfo info)
    {
        info.Protocol = reader.ReadUInt8();
        info.Name = reader.ReadString();
        info.MapName = reader.ReadString();
        info.Folder = reader.ReadString();
        info.Game = reader.ReadString();

        var appId = (AppId)reader.ReadUInt16();

        info.Players = reader.ReadUInt8();
        info.MaxPlayers = reader.ReadUInt8();
        info.Bots = reader.ReadUInt8();

        byte serverType = reader.ReadUInt8();
        info.Type = serverType switch
        {
            (byte)'l' => ServerType.Listen,
            (byte)'d' => ServerType.Dedicated,
            _ => ServerType.Unknown
        };

        byte serverOS = reader.ReadUInt8();
        info.OS = serverOS switch
        {
            (byte)'l' => ServerOS.Linux,
            (byte)'w' => ServerOS.Windows,
            (byte)'m' => ServerOS.Mac,
            _ => ServerOS.Unknown
        };

        info.Visibility = reader.ReadUInt8();
        info.Vac = reader.ReadUInt8();

        // Read The Ship information if applicable
        if (appId == AppId.TheShip)
        {
            info.TheShip = new TheShipInfo
            {
                Mode = reader.ReadUInt8(),
                Witnesses = reader.ReadUInt8(),
                Duration = reader.ReadUInt8()
            };
        }

        info.Ext = new()
        {
            AppId = appId,         // Read extended information
            GameVersion = reader.ReadString()
        };

        if (!reader.HasMore)
        {
            return;
        }

        byte edf = reader.ReadUInt8();

        if ((edf & 0x80) != 0)
        {
            info.Ext.Port = reader.ReadUInt16();
        }

        if ((edf & 0x10) != 0)
        {
            info.Ext.SteamId = reader.ReadUInt64();
        }

        if ((edf & 0x40) != 0)
        {
            info.SpecTv = new SpecTvInfo
            {
                Port = reader.ReadUInt16(),
                Name = reader.ReadString()
            };
        }

        if ((edf & 0x20) != 0)
        {
            info.Ext.GameModeDescription = reader.ReadString();
        }

        if ((edf & 0x01) != 0)
        {
            ulong gameId = reader.ReadUInt64();
            // bits 0-31: true app id (original could be truncated)
            // bits 32-63: mod id
            info.Ext.AppId = (AppId)(gameId & 0xffffffff);
            info.Ext.GameId = gameId;
        }
    }

    private static void ParseOldInfo(PacketReader reader, ServerInfo info)
    {
        info.Address = reader.ReadString();
        info.Name = reader.ReadString();
        info.MapName = reader.ReadString();
        info.Folder = reader.ReadString();
        info.Game = reader.ReadString();
        info.Players = reader.ReadUInt8();
        info.MaxPlayers = reader.ReadUInt8();
        info.Protocol = reader.ReadUInt8();

        byte serverType = reader.ReadUInt8();
        info.Type = serverType switch
        {
            (byte)'l' => ServerType.Listen,
            (byte)'d' => ServerType.Dedicated,
            _ => ServerType.Unknown
        };

        byte serverOS = reader.ReadUInt8();
        info.OS = serverOS switch
        {
            (byte)'l' => ServerOS.Linux,
            (byte)'w' => ServerOS.Windows,
            _ => ServerOS.Unknown
        };

        info.Visibility = reader.ReadUInt8();

        byte isMod = reader.ReadUInt8();
        if (isMod == 1)
        {
            info.Mod = new ModInfo
            {
                Url = reader.ReadString(),
                DwlUrl = reader.ReadString()
            };
            reader.ReadUInt8(); // Ignore null byte
            info.Mod.Version = reader.ReadUInt32();
            info.Mod.Size = reader.ReadUInt32();
            info.Mod.Type = reader.ReadUInt8();
            info.Mod.Dll = reader.ReadUInt8();
        }

        info.Vac = reader.ReadUInt8();
        info.Bots = reader.ReadUInt8();
    }

    /// <summary>
    /// Queries the server for rules using A2S_RULES.
    /// </summary>
    public Dictionary<string, string> QueryRules()
    {
        byte[] prefix = [0xff, 0xff, 0xff, 0xff, ValveConstants.A2S_RULES];
        byte[] data = Exchange([.. prefix, 0xff, 0xff, 0xff, 0xff], prefix, IsRulesReply);

        if (!IsSplitPacket(data))
        {
            return ProcessRules(data, compressed: false);
        }

        var (payload, compressed) = ReceiveSplitReply(data);
        return ProcessRules(payload, compressed);

        static bool IsRulesReply(byte[] data) =>
            IsSplitPacket(data) || GetReplyType(data) == ValveConstants.S2A_RULES;
    }

    private static bool IsSplitPacket(byte[] data) =>
        data.Length >= 4 && BitConverter.ToInt32(data, 0) == SplitPacketHeader;

    /// <summary>
    /// Collects the remaining fragments of a split reply and joins their payloads.
    /// </summary>
    private (byte[] Payload, bool Compressed) ReceiveSplitReply(byte[] first)
    {
        bool goldSrc = IsGoldSrcSplit(first);
        if (!TryReadFragment(first, goldSrc, out var fragment))
        {
            throw new ServerQueryException("Bad split packet header");
        }

        uint sequenceId = fragment.SequenceId;
        var fragments = new byte[]?[fragment.Total];
        int received = 0;
        long deadline = _socket.StartDeadline();

        while (true)
        {
            // Fragments can arrive duplicated, or be left over from another reply.
            if (fragment.SequenceId == sequenceId && fragment.Total == fragments.Length && fragments[fragment.Number] == null)
            {
                fragments[fragment.Number] = fragment.Datagram;
                if (++received == fragments.Length)
                {
                    break;
                }
            }

            byte[] data;
            do
            {
                data = _socket.Recv(deadline);
            }
            while (!TryReadFragment(data, goldSrc, out fragment));
        }

        var (headerSize, compressed) = goldSrc
            ? (GoldSrcSplitHeaderSize, false)
            : DetectSourceSplitLayout(fragments[0]!, sequenceId);

        using var payload = new MemoryStream();
        foreach (var datagram in fragments)
        {
            if (datagram!.Length < headerSize)
            {
                throw new ServerQueryException("Split packet too short");
            }
            payload.Write(datagram.AsSpan(headerSize));
        }

        return (payload.ToArray(), compressed);
    }

    // Split headers begin with int32 -2 and a uint32 sequence id, then:
    //   GoldSrc:           one byte, fragment number in the high nibble and total in the low
    //   Source:            uint8 total, uint8 number
    //   Source (OrangeBox+): uint8 total, uint8 number, uint16 split size
    private const int GoldSrcSplitHeaderSize = 9;
    private const int OldSourceSplitHeaderSize = 10;
    private const int SourceSplitHeaderSize = 12;

    private bool IsGoldSrcSplit(byte[] data) => _cachedInfo != null
        ? _cachedInfo.DetermineGameEngine() == GameEngine.Goldsrc
        : HasReplyAt(data, GoldSrcSplitHeaderSize);

    private static bool TryReadFragment(byte[] data, bool goldSrc, out SplitFragment fragment)
    {
        fragment = default;
        if (!IsSplitPacket(data) || data.Length < (goldSrc ? GoldSrcSplitHeaderSize : OldSourceSplitHeaderSize))
        {
            return false;
        }

        uint sequenceId = BitConverter.ToUInt32(data, 4);
        fragment = goldSrc
            ? new SplitFragment(sequenceId, Number: data[8] >> 4, Total: data[8] & 0xf, data)
            : new SplitFragment(sequenceId, Number: data[9], Total: data[8], data);
        return fragment.Number < fragment.Total;
    }

    /// <summary>
    /// Works out which of the two Source split headers a server uses from the first fragment.
    /// </summary>
    /// <remarks>
    /// Nothing in A2S_INFO identifies this. The split header is written by the game engine, whereas the
    /// info reply normally comes from the Steam library, which reports the same protocol version for every
    /// Source game; and servers that do report an old version commonly use the newer header.
    /// </remarks>
    private static (int HeaderSize, bool Compressed) DetectSourceSplitLayout(byte[] first, uint sequenceId)
    {
        if (HasReplyAt(first, OldSourceSplitHeaderSize))
        {
            return (OldSourceSplitHeaderSize, false);
        }

        if (HasReplyAt(first, SourceSplitHeaderSize))
        {
            return (SourceSplitHeaderSize, false);
        }

        // Only engines with the older header compress split replies, flagged by the top bit of the id.
        if ((sequenceId & 0x80000000) != 0)
        {
            return (OldSourceSplitHeaderSize, true);
        }

        throw new ServerQueryException("Unrecognized split packet header");
    }

    private static bool HasReplyAt(byte[] data, int offset) =>
        data.Length >= offset + 4 && BitConverter.ToInt32(data, offset) == SinglePacketHeader;

    private static Dictionary<string, string> ProcessRules(byte[] data, bool compressed)
    {
        if (compressed)
        {
            var reader = new PacketReader(data);
            uint decompressedSize = reader.ReadUInt32();
            uint expectedChecksum = reader.ReadUInt32();

            // Sanity check to prevent massive allocations
            if (decompressedSize > 1024 * 1024)
            {
                throw new ServerQueryException("Decompressed size too large");
            }

            using var compressedStream = new MemoryStream(reader.RemainingBytes.ToArray());
            using var bzipStream = BZip2Stream.Create(compressedStream, CompressionMode.Decompress, false);
            using var decompressedStream = new MemoryStream((int)decompressedSize);
            bzipStream.CopyTo(decompressedStream);
            data = decompressedStream.ToArray();

            if ((uint)data.Length != decompressedSize)
            {
                throw new ServerQueryException("Decompressed rules size mismatch");
            }

            uint actualChecksum = Crc32.HashToUInt32(data);
            if (actualChecksum != expectedChecksum)
            {
                throw new ServerQueryException("Decompressed rules checksum mismatch");
            }
        }

        var rulesReader = new PacketReader(data);

        if (rulesReader.ReadInt32() != -1)
        {
            throw new ServerQueryException("Bad packet header in rules");
        }

        if (rulesReader.ReadUInt8() != ValveConstants.S2A_RULES)
        {
            throw new ServerQueryException("Bad rules reply");
        }

        int count = rulesReader.ReadUInt16();
        var rules = new Dictionary<string, string>();

        for (int i = 0; i < count; i++)
        {
            if (!rulesReader.TryReadString(out var key))
            {
                break;
            }

            if (!rulesReader.TryReadString(out var value))
            {
                break;
            }

            rules[key] = value;
        }

        return rules;
    }

    private readonly record struct SplitFragment(uint SequenceId, int Number, int Total, byte[] Datagram);

    public void Close()
    {
        _socket?.Close();
    }

    public void Dispose()
    {
        _socket?.Dispose();
        GC.SuppressFinalize(this);
    }
}
