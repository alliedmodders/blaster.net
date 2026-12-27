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
    private readonly TimeSpan _timeout = timeout;
    private ServerInfo? _cachedInfo;

    /// <summary>
    /// Queries the server for info using A2S_INFO.
    /// </summary>
    public ServerInfo QueryInfo()
    {
        var info = new ServerInfo
        {
            Address = _socket.RemoteAddr
        };

        try
        {
            QueryInfoInternal(info);
        }
        catch (ServerQueryException ex) when (ex.Message == "mistaken reply")
        {
            // Half-Life 1 servers often reply with A2S_PLAYERS then newer A2S_INFO
            // Check for better responses with a short timeout
            try
            {
                CheckBadA2SInfo(info);
            }
            catch
            {
                // If that fails too, re-throw original error
                throw;
            }
        }

        _cachedInfo = info;
        return info;
    }

    private void QueryInfoInternal(ServerInfo info)
    {
        var packet = new PacketBuilder();
        packet.WriteBytes([0xff, 0xff, 0xff, 0xff, ValveConstants.A2S_INFO]);
        packet.WriteCString("Source Engine Query");
        _socket.Send(packet.GetBytes());

        byte[] response = _socket.Recv();

        // Allow up to 3 challenge handshakes (handles rotating challenges / DDoS proxies)
        for (int attempt = 0;
             attempt < 3 &&
             response.Length >= 9 &&
             BitConverter.ToInt32(response, 0) == -1 &&
             response[4] == ValveConstants.S2C_CHALLENGE;
             attempt++)
        {
            var challengePacket = new PacketBuilder();
            challengePacket.WriteBytes([0xff, 0xff, 0xff, 0xff, ValveConstants.A2S_INFO]);
            challengePacket.WriteCString("Source Engine Query");
            challengePacket.WriteBytes([response[5], response[6], response[7], response[8]]);
            _socket.Send(challengePacket.GetBytes());

            response = _socket.Recv();
        }

        ParseA2SInfoReply(info, response);
    }

    private void CheckBadA2SInfo(ServerInfo info)
    {
        var oldTimeout = _timeout;
        _socket.SetTimeout(TimeSpan.FromMilliseconds(250));
        try
        {
            byte[] data1 = _socket.Recv();
            byte[] data2 = _socket.Recv();

            // Try to parse either as A2S_INFO
            try
            {
                ParseA2SInfoReply(info, data1);
                return;
            }
            catch { }

            ParseA2SInfoReply(info, data2);
        }
        finally
        {
            _socket.SetTimeout(oldTimeout);
        }
    }

    private static void ParseA2SInfoReply(ServerInfo info, byte[] data)
    {
        if (data.Length < 5)
        {
            throw new ServerQueryException("Info response too short");
        }

        var reader = new PacketReader(data);

        if (reader.ReadInt32() != -1)
        {
            throw new ServerQueryException("Bad packet header");
        }

        info.InfoVersion = reader.ReadUInt8();

        switch (info.InfoVersion)
        {
            case ValveConstants.S2A_PLAYER:
                throw new ServerQueryException("mistaken reply");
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
        byte[] data = QueryRulesInternal();

        if (data.Length < 4)
        {
            throw new ServerQueryException("Rules response too short");
        }

        int header = BitConverter.ToInt32(data, 0);

        return header switch
        {
            -1 => ProcessRules(data, compressed: false),
            -2 => ProcessMultiPacketRules(data),
            _ => throw new ServerQueryException("Bad packet header in rules response")
        };
    }

    private byte[] QueryRulesInternal()
    {
        ServerQueryException? lastError = null;

        // Try to get a successful challenge/reply, with up to 3 attempts
        for (int i = 0; i < 3; i++)
        {
            try
            {
                return QueryRulesWithChallenge();
            }
            catch (ServerQueryException ex) when (ex.Message == "confused challenge")
            {
                lastError = ex;
            }
        }

        throw lastError ?? new ServerQueryException("confused challenge");
    }

    private byte[] QueryRulesWithChallenge()
    {
        byte[] query =
        [
            0xff, 0xff, 0xff, 0xff,
            ValveConstants.A2S_RULES,
            0xff, 0xff, 0xff, 0xff
        ];

        _socket.Send(query);
        byte[] data = RecvNonStaleRulesPacket();

        // Allow up to 3 challenge rotations (e.g. expiring token or DDoS mitigation proxy)
        for (int challengeAttempt = 0; challengeAttempt < 3; challengeAttempt++)
        {
            int header = BitConverter.ToInt32(data, 0);
            if (header == -2)
            {
                return data; // Multi-packet rules reply
            }

            if (header != -1)
            {
                throw new ServerQueryException($"Bad packet header: {header}");
            }

            if (data.Length < 5)
            {
                throw new ServerQueryException("Rules response too short");
            }

            switch (data[4])
            {
                case ValveConstants.S2A_RULES:
                    return data; // Immediate single-packet rules response

                case ValveConstants.S2C_CHALLENGE:
                    if (data.Length < 9)
                    {
                        throw new ServerQueryException("Challenge response too short");
                    }

                    byte[] challengeReply =
                    [
                        0xff, 0xff, 0xff, 0xff,
                        ValveConstants.A2S_RULES,
                        data[5], data[6], data[7], data[8]
                    ];

                    _socket.Send(challengeReply);
                    data = RecvNonStaleRulesPacket();
                    break;

                default:
                    throw new ServerQueryException(
                        challengeAttempt == 0
                            ? $"Bad challenge response: {data[4]}"
                            : "Bad rules reply");
            }
        }

        int finalHeader = BitConverter.ToInt32(data, 0);
        if (finalHeader == -2 ||
            (finalHeader == -1 && data.Length >= 5 && data[4] == ValveConstants.S2A_RULES))
        {
            return data;
        }

        throw new ServerQueryException("confused challenge");
    }

    /// <summary>
    /// Reads the next datagram for A2S_RULES while discarding up to 3 stale A2S_INFO / A2S_PLAYER
    /// replies that may still sit in the UDP receive buffer from an earlier query.
    /// </summary>
    private byte[] RecvNonStaleRulesPacket()
    {
        for (int skipped = 0; skipped < 3; skipped++)
        {
            byte[] data = _socket.Recv();

            if (data.Length < 4)
            {
                throw new ServerQueryException("Rules response too short");
            }

            int header = BitConverter.ToInt32(data, 0);
            if (header == -1 && data.Length >= 5 &&
                (data[4] == ValveConstants.S2A_INFO_SOURCE ||
                 data[4] == ValveConstants.S2A_INFO_GOLDSRC ||
                 data[4] == ValveConstants.S2A_PLAYER))
            {
                continue;
            }

            return data;
        }

        throw new ServerQueryException("confused challenge");
    }

    private Dictionary<string, string> ProcessMultiPacketRules(byte[] data)
    {
        var (fullData, compressed) = WaitForMultiPacketReply(data);
        return ProcessRules(fullData, compressed);
    }

    private (byte[], bool) WaitForMultiPacketReply(byte[] firstData)
    {
        bool isGoldSrc = IsGoldSrcMultiPacket(firstData);

        var firstFrag = DecodeRawFragment(firstData, isGoldSrc);
        if (firstFrag.TotalPackets == 0)
        {
            throw new ServerQueryException("Invalid total packet count in multi-packet reply");
        }

        uint expectedSequenceId = firstFrag.SequenceId & 0x7fffffffu;
        bool compressed = firstFrag.Compressed;
        var rawFragments = new byte[]?[firstFrag.TotalPackets];

        if (firstFrag.PacketNumber >= rawFragments.Length)
        {
            throw new ServerQueryException("Packet number out of sequence");
        }

        rawFragments[firstFrag.PacketNumber] = firstFrag.RawAfterBaseHeader;
        int received = 1;

        // Once the first fragment has arrived, remaining fragments are already in flight.
        // Lower the socket timeout for follow-up fragments so dropped packets fail faster.
        var fragmentTimeout = _timeout > TimeSpan.FromMilliseconds(1500)
            ? TimeSpan.FromMilliseconds(1500)
            : _timeout;

        int maxExtraDatagrams = firstFrag.TotalPackets * 2 + 4;
        int extraDatagrams = 0;

        if (received < rawFragments.Length && fragmentTimeout != _timeout)
        {
            _socket.SetTimeout(fragmentTimeout);
        }

        try
        {
            while (received < rawFragments.Length)
            {
                byte[] nextData = _socket.Recv();

                if (nextData.Length < (isGoldSrc ? 9 : 10) || BitConverter.ToInt32(nextData, 0) != -2)
                {
                    if (++extraDatagrams > maxExtraDatagrams)
                    {
                        throw new ServerQueryException("Too many unexpected packets during multi-packet reply");
                    }
                    continue;
                }

                var frag = DecodeRawFragment(nextData, isGoldSrc);

                if ((frag.SequenceId & 0x7fffffffu) != expectedSequenceId ||
                    frag.TotalPackets != rawFragments.Length)
                {
                    if (++extraDatagrams > maxExtraDatagrams)
                    {
                        throw new ServerQueryException("Multi-packet sequence mismatch");
                    }
                    continue;
                }

                if (frag.PacketNumber >= rawFragments.Length)
                {
                    throw new ServerQueryException("Packet number out of sequence");
                }

                // Ignore duplicate UDP datagrams instead of aborting the whole query
                if (rawFragments[frag.PacketNumber] != null)
                {
                    if (++extraDatagrams > maxExtraDatagrams)
                    {
                        throw new ServerQueryException("Too many duplicate packets");
                    }
                    continue;
                }

                rawFragments[frag.PacketNumber] = frag.RawAfterBaseHeader;
                received++;
                compressed |= frag.Compressed;
            }
        }
        finally
        {
            if (fragmentTimeout != _timeout)
            {
                _socket.SetTimeout(_timeout);
            }
        }

        byte[] frag0 = rawFragments[0]
            ?? throw new ServerQueryException("Missing fragment 0 in multi-packet reply");

        int extraHeaderBytes = isGoldSrc ? 0 : DetectSourceExtraHeaderBytes(frag0, compressed);

        int fullSize = 0;
        for (int i = 0; i < rawFragments.Length; i++)
        {
            byte[] part = rawFragments[i]
                ?? throw new ServerQueryException($"Missing fragment {i} in multi-packet reply");

            if (part.Length < extraHeaderBytes)
            {
                throw new ServerQueryException("Multi-packet fragment too short");
            }

            fullSize += part.Length - extraHeaderBytes;
        }

        byte[] payload = new byte[fullSize];
        int cursor = 0;
        for (int i = 0; i < rawFragments.Length; i++)
        {
            byte[] part = rawFragments[i]!;
            int copyLen = part.Length - extraHeaderBytes;
            Array.Copy(part, extraHeaderBytes, payload, cursor, copyLen);
            cursor += copyLen;
        }

        return (payload, !isGoldSrc && compressed);
    }

    private bool IsGoldSrcMultiPacket(byte[] firstData)
    {
        if (_cachedInfo != null)
        {
            return _cachedInfo.DetermineGameEngine() == GameEngine.Goldsrc;
        }

        // Fallback if A2S_INFO was not cached: GoldSrc fragment 0 has a 9-byte header
        // followed directly by FF-FF-FF-FF at offset 9 (in Source, byte 9 is PacketNumber == 0x00).
        return firstData.Length >= 14 &&
               (firstData[8] & 0xf0) == 0 &&
               (firstData[8] & 0x0f) >= 2 &&
               firstData[9] == 0xff &&
               firstData[10] == 0xff &&
               firstData[11] == 0xff &&
               firstData[12] == 0xff;
    }

    private static RawMultiPacketFragment DecodeRawFragment(byte[] data, bool isGoldSrc)
    {
        if (data.Length < (isGoldSrc ? 9 : 10))
        {
            throw new ServerQueryException("Multi-packet header too short");
        }

        var reader = new PacketReader(data);
        if (reader.ReadInt32() != -2)
        {
            throw new ServerQueryException("Bad packet header");
        }

        uint sequenceId = reader.ReadUInt32();

        if (isGoldSrc)
        {
            byte pkt = reader.ReadUInt8();
            return new RawMultiPacketFragment
            {
                SequenceId = sequenceId,
                PacketNumber = (byte)((pkt >> 4) & 0x0f),
                TotalPackets = (byte)(pkt & 0x0f),
                Compressed = false,
                RawAfterBaseHeader = reader.RemainingBytes.ToArray()
            };
        }

        byte totalPackets = reader.ReadUInt8();
        byte packetNumber = reader.ReadUInt8();

        return new RawMultiPacketFragment
        {
            SequenceId = sequenceId,
            TotalPackets = totalPackets,
            PacketNumber = packetNumber,
            Compressed = (sequenceId & 0x80000000u) != 0,
            RawAfterBaseHeader = reader.RemainingBytes.ToArray()
        };
    }

    /// <summary>
    /// Auto-detects whether a Source multi-packet response uses the 10-byte Pre-OrangeBox header (returns 0)
    /// or the 12-byte OrangeBox+ header containing uint16 PacketSize (returns 2) by inspecting Fragment 0.
    /// </summary>
    private int DetectSourceExtraHeaderBytes(byte[] frag0, bool compressed)
    {
        if (!compressed)
        {
            // 10-byte header: inner FF-FF-FF-FF + S2A_RULES starts immediately at byte 10 (frag0[0..4])
            if (frag0.Length >= 5 &&
                frag0[0] == 0xff && frag0[1] == 0xff && frag0[2] == 0xff && frag0[3] == 0xff &&
                frag0[4] == ValveConstants.S2A_RULES)
            {
                return 0;
            }

            // 12-byte header: 2-byte PacketSize at frag0[0..1], inner FF-FF-FF-FF + S2A_RULES at frag0[2..6]
            if (frag0.Length >= 7 &&
                frag0[2] == 0xff && frag0[3] == 0xff && frag0[4] == 0xff && frag0[5] == 0xff &&
                frag0[6] == ValveConstants.S2A_RULES)
            {
                return 2;
            }

            bool hasMinusOneAt0 = frag0.Length >= 4 && BitConverter.ToInt32(frag0, 0) == -1;
            bool hasMinusOneAt2 = frag0.Length >= 6 && BitConverter.ToInt32(frag0, 2) == -1;
            if (hasMinusOneAt2 && !hasMinusOneAt0)
            {
                return 2;
            }
            if (hasMinusOneAt0 && !hasMinusOneAt2)
            {
                return 0;
            }
        }
        else
        {
            // Compressed payload starts with DecompressedSize (4B) + CRC32 (4B) + "BZh" (3B).
            // 12-byte split header => 2B PacketSize + 8B compression header => "BZh" at frag0[10..12]
            if (frag0.Length >= 13 &&
                frag0[10] == (byte)'B' && frag0[11] == (byte)'Z' && frag0[12] == (byte)'h')
            {
                return 2;
            }

            // 10-byte split header => 8B compression header => "BZh" at frag0[8..10]
            if (frag0.Length >= 11 &&
                frag0[8] == (byte)'B' && frag0[9] == (byte)'Z' && frag0[10] == (byte)'h')
            {
                return 0;
            }
        }

        // Fallback: L4D1 (500) and L4D2 (550) both use the 12-byte OrangeBox+ split header
        if (_cachedInfo?.Ext != null &&
            ((ushort)_cachedInfo.Ext.AppId == 500 || (ushort)_cachedInfo.Ext.AppId == 550))
        {
            return 2;
        }

        return _cachedInfo != null && _cachedInfo.IsPreOrangeBox() ? 0 : 2;
    }

    private static Dictionary<string, string> ProcessRules(byte[] data, bool compressed)
    {
        if (compressed)
        {
            if (data.Length < 12)
            {
                throw new ServerQueryException("Compressed rules response too short");
            }

            var reader = new PacketReader(data);
            uint decompressedSize = reader.ReadUInt32();
            uint expectedChecksum = reader.ReadUInt32();

            // Sanity check to prevent massive allocations
            if (decompressedSize > 1024 * 1024)
            {
                throw new ServerQueryException("Decompressed size too large");
            }

            try
            {
                using var compressedStream = new MemoryStream(reader.RemainingBytes.ToArray());
                using var bzipStream = new BZip2Stream(compressedStream, CompressionMode.Decompress, false);
                using var decompressedStream = new MemoryStream((int)decompressedSize);
                bzipStream.CopyTo(decompressedStream);
                data = decompressedStream.ToArray();
            }
            catch (Exception ex) when (ex is not ServerQueryException)
            {
                throw new ServerQueryException($"Failed to decompress rules: {ex.Message}");
            }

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

        if (data.Length < 7)
        {
            throw new ServerQueryException("Rules response too short");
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

    private struct RawMultiPacketFragment
    {
        public uint SequenceId { get; set; }
        public byte PacketNumber { get; set; }
        public byte TotalPackets { get; set; }
        public bool Compressed { get; set; }
        public byte[] RawAfterBaseHeader { get; set; }
    }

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
