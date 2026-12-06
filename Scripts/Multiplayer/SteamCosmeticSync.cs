using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using BetterSovereignBlade.Scripts.Patch;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using StsENetClient = MegaCrit.Sts2.Core.Multiplayer.Transport.ENet.ENetClient;
using StsENetHost = MegaCrit.Sts2.Core.Multiplayer.Transport.ENet.ENetHost;
using StsSteamClient = MegaCrit.Sts2.Core.Multiplayer.Transport.Steam.SteamClient;
using StsSteamHost = MegaCrit.Sts2.Core.Multiplayer.Transport.Steam.SteamHost;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;
using Steamworks;

namespace BetterSovereignBlade.Scripts.Multiplayer;

[Flags]
internal enum BladePoseFlags : byte
{
    None = 0,
    Active = 1 << 0,
    Dragging = 1 << 1,
    Coasting = 1 << 2,
    AoeArmed = 1 << 3,
    HoldingCard = 1 << 4,
    SingleLocked = 1 << 5
}

internal struct RemoteBladePose
{
    public ulong OwnerNetId;
    public int BladeIndex;
    public BladePoseFlags Flags;
    public Vector2 NetPosition;     // NetCursorHelper center-origin space ([-3, 3])
    public float RotationRadians;
    public Vector2 NetVelocity;     // NetCursorHelper units / sec
    public float ChargeLevel;
    public double ReceivedAtSeconds;
}

/// <summary>
/// Dual-transport optional-install (affects_gameplay: false) multiplayer cosmetic sync:
/// 1. Direct Transport Side-Channel (ENet local/LAN + Steam): uses vanilla PeerVersionInfo.otherMods handshake
///    to verify which peers have BetterSovereignBlade installed, then sends magic-prefixed (0xFE 'B' 'S' 'B')
///    packets over NetHost/NetClient intercepted before NetMessageBus. Zero bytes ever reach unmodded peers.
/// 2. Steam Lobby + SteamNetworkingMessages Fallback: activates automatically when Steam Host is unmodded so
///    modded clients can still discover and sync colors + live blade trajectories directly P2P.
/// </summary>
internal static class SteamCosmeticSync
{
    private const string ModIdToken = "BetterSovereignBlade";
    private const string LobbyMemberDataKey = "bsb_v2";
    private const int SteamPoseChannel = 19735;

    private const byte Magic0 = 0xFE;
    private const byte Magic1 = (byte)'B';
    private const byte Magic2 = (byte)'S';
    private const byte Magic3 = (byte)'B';
    private const byte ProtocolVersionV3 = 3;
    private const byte ProtocolVersion = 4;
    private const int HeaderSizeV3 = 14;
    private const int HeaderSize = 16; // 4 magic + 1 ver + 1 kind + 8 originNetId + 2 payloadLen
    private const int PosePayloadSize = 13;
    private const int TotalPosePacketSize = HeaderSize + PosePayloadSize; // 29 bytes
    private const int MaxPalettePayloadBytes = 512;

    private const byte KindPaletteConfig = 1;
    private const byte KindBladePose = 2;
    private const byte KindRequestPalettes = 3;

    // 20 Hz active (matching vanilla PeerInputSynchronizer 50ms), 5 Hz stationary keepalive, 0 Hz idle
    private const double ActivePoseIntervalSeconds = 0.05;
    private const double SteadyPoseIntervalSeconds = 0.20;
    private const double RemotePoseStaleSeconds = 0.60;
    private const double MetadataPublishMinIntervalSeconds = 0.25;
    private const double MissingPaletteRetryIntervalSeconds = 2.5;

    private struct SentPoseSnapshot
    {
        public BladePoseFlags Flags;
        public Vector2 NetPosition;
        public float RotationRadians;
        public double SentAtSeconds;
    }

    // Verified peers & synced state
    private static readonly ConcurrentDictionary<ulong, bool> DirectModdedPeers = new();
    private static readonly ConcurrentDictionary<ulong, bool> SteamModdedPeers = new();
    private static readonly ConcurrentDictionary<ulong, BladePaletteSettings> RemotePeerSettings = new();
    private static readonly ConcurrentDictionary<(ulong OwnerNetId, int BladeIndex), RemoteBladePose> RemotePoses = new();
    private static readonly ConcurrentDictionary<int, SentPoseSnapshot> LastSentByBlade = new();
    private static readonly ConcurrentDictionary<int, bool> ActiveSentByBlade = new();
    private static readonly ConcurrentDictionary<ulong, bool> LoggedPalettePeers = new();
    private static readonly ConcurrentDictionary<ulong, bool> LoggedPosePeers = new();

    private static readonly IntPtr[] ReceiveMsgPtrs = new IntPtr[16];
    private static readonly byte[] ReceiveBuffer = new byte[HeaderSize + MaxPalettePayloadBytes];
    private static readonly byte[] PoseSendBuffer = new byte[TotalPosePacketSize];

    private static Callback<LobbyDataUpdate_t>? _lobbyDataCallback;
    private static Callback<LobbyChatUpdate_t>? _lobbyChatCallback;
    private static Callback<SteamNetworkingMessagesSessionRequest_t>? _sessionRequestCallback;

    private static bool _callbacksRegistered;
    private static bool _hostHasDirectMod;
    private static INetGameService? _activeService;
    private static ulong _currentLobbyId;
    private static string _lastPublishedLobbyPayload = string.Empty;
    private static bool _hasPendingSettingsBroadcast;
    private static double _nextAllowedSettingsBroadcastSeconds;
    private static double _nextDiscoveryScanSeconds;
    private static double _nextMissingPaletteRetrySeconds;
    private static ulong _lastPolledFrame;
    private static int _remoteSettingsEpoch;

    public static int RemoteSettingsEpoch => System.Threading.Volatile.Read(ref _remoteSettingsEpoch);

    private static void BumpRemoteSettingsEpoch() => System.Threading.Interlocked.Increment(ref _remoteSettingsEpoch);

    public static bool HasRemoteSettings(ulong playerNetId) =>
        PaletteSettingsMod.IsMultiplayerSyncEnabled() && RemotePeerSettings.ContainsKey(playerNetId);

    public static void RequestMissingRemotePalette(ulong peerNetId)
    {
        if (!PaletteSettingsMod.IsMultiplayerSyncEnabled() || RemotePeerSettings.ContainsKey(peerNetId))
        {
            return;
        }

        double now = NowSeconds;
        if (now < _nextMissingPaletteRetrySeconds)
        {
            return;
        }

        _nextMissingPaletteRetrySeconds = now + MissingPaletteRetryIntervalSeconds;
        INetGameService? svc = GetActiveNetService();
        if (svc is NetClientGameService clientSvc && _hostHasDirectMod)
        {
            SendRequestPalettesToHost(clientSvc);
            BroadcastPaletteConfigOverDirect(clearToVanilla: false, explicitService: clientSvc);
        }
        else if (svc is NetHostGameService hostSvc && DirectModdedPeers.ContainsKey(peerNetId))
        {
            SendPalettePacketToClient(hostSvc, peerNetId, hostSvc.NetId, PaletteSettingsMod.LocalSettings.EncodeCompact());
            SendRequestPalettesToClient(hostSvc, peerNetId);
        }
    }

    private static double NowSeconds => Time.GetTicksMsec() / 1000.0;

    public static void Initialize()
    {
        TryRegisterSteamCallbacks();
    }

    public static bool TryGetRemoteSettings(ulong playerNetId, out BladePaletteSettings settings)
    {
        if (!PaletteSettingsMod.IsMultiplayerSyncEnabled())
        {
            settings = BladePaletteSettings.CreateDefaults();
            return false;
        }

        if (RemotePeerSettings.TryGetValue(playerNetId, out BladePaletteSettings? found))
        {
            settings = found;
            return true;
        }

        settings = BladePaletteSettings.CreateDefaults();
        return false;
    }

    public static bool TryGetActiveRemotePose(ulong playerNetId, int bladeIndex, out RemoteBladePose pose)
    {
        pose = default;
        if (!PaletteSettingsMod.IsMultiplayerSyncEnabled())
        {
            return false;
        }

        if (!RemotePoses.TryGetValue((playerNetId, bladeIndex), out RemoteBladePose stored))
        {
            return false;
        }

        if (NowSeconds - stored.ReceivedAtSeconds > RemotePoseStaleSeconds ||
            (stored.Flags & BladePoseFlags.Active) == 0)
        {
            return false;
        }

        pose = stored;
        return true;
    }

    public static void NotifyLocalSettingsChanged()
    {
        if (!PaletteSettingsMod.IsMultiplayerSyncEnabled())
        {
            ClearPublishedLobbyData();
            BroadcastPaletteConfigOverDirect(clearToVanilla: true);
            RemotePeerSettings.Clear();
            RemotePoses.Clear();
            BumpRemoteSettingsEpoch();
            PaletteSettingsMod.ApplyPaletteToExistingVfx();
            return;
        }

        _hasPendingSettingsBroadcast = true;
        TryBroadcastAllSettings(forceRefreshPeers: false);
    }

    public static void SyncLobbyState(bool forceRefreshPeers = true)
    {
        TryRegisterSteamCallbacks();
        if (!PaletteSettingsMod.IsMultiplayerSyncEnabled())
        {
            return;
        }

        ScanDirectPeersIfHost();
        TryBroadcastAllSettings(forceRefreshPeers);
    }

    public static void ResetSession()
    {
        _hostHasDirectMod = false;
        _activeService = null;
        _currentLobbyId = 0;
        _lastPublishedLobbyPayload = string.Empty;
        _hasPendingSettingsBroadcast = false;
        _nextMissingPaletteRetrySeconds = 0.0;
        DirectModdedPeers.Clear();
        SteamModdedPeers.Clear();
        ActiveSentByBlade.Clear();
        LastSentByBlade.Clear();
        LoggedPalettePeers.Clear();
        LoggedPosePeers.Clear();
        RemotePeerSettings.Clear();
        RemotePoses.Clear();
        BumpRemoteSettingsEpoch();
    }

    private static INetGameService? GetActiveNetService()
    {
        INetGameService? runSvc = RunManager.Instance?.NetService;
        if (runSvc != null && runSvc.IsConnected && runSvc.Type != NetGameType.Singleplayer)
        {
            _activeService = runSvc;
            return runSvc;
        }

        if (_activeService != null && _activeService.IsConnected && _activeService.Type != NetGameType.Singleplayer)
        {
            return _activeService;
        }

        return null;
    }

    public static void PollFrame()
    {
        ulong frame = Engine.GetProcessFrames();
        if (frame == _lastPolledFrame)
        {
            return;
        }

        _lastPolledFrame = frame;

        if (!PaletteSettingsMod.IsMultiplayerSyncEnabled())
        {
            return;
        }

        double now = NowSeconds;
        if (now >= _nextDiscoveryScanSeconds)
        {
            _nextDiscoveryScanSeconds = now + 1.0;
            ScanDirectPeersIfHost();
            TrySelfHealMissingPalettes(now);
            if (_currentLobbyId == 0)
            {
                TryRefreshAndPublishSteamLobby(forceRefreshPeers: true);
            }
        }

        if (_hasPendingSettingsBroadcast && now >= _nextAllowedSettingsBroadcastSeconds)
        {
            TryBroadcastAllSettings(forceRefreshPeers: false);
        }

        // Poll Steam P2P fallback channel ONLY when Steam modded peers exist and Direct Host isn't handling relay
        if (!SteamModdedPeers.IsEmpty && !IsDirectTransportActive())
        {
            ReceiveSteamPosePackets();
        }
    }

    public static void PublishLocalBladePose(
        int bladeIndex,
        BladePoseFlags flags,
        Vector2 netPos,
        float rotationRadians,
        Vector2 netVel,
        float chargeLevel)
    {
        if (!PaletteSettingsMod.IsMultiplayerSyncEnabled())
        {
            return;
        }

        bool useDirect = IsDirectTransportActive();
        bool useSteamFallback = !useDirect && !SteamModdedPeers.IsEmpty;
        if (!useDirect && !useSteamFallback)
        {
            return;
        }

        bool isActive = (flags & BladePoseFlags.Active) != 0;
        double now = NowSeconds;

        if (!isActive)
        {
            if (!ActiveSentByBlade.TryGetValue(bladeIndex, out bool wasActive) || !wasActive)
            {
                return;
            }

            ActiveSentByBlade[bladeIndex] = false;
            SendQuantizedPose(bladeIndex, BladePoseFlags.None, netPos, rotationRadians, Vector2.Zero, 0f, useDirect);
            LastSentByBlade[bladeIndex] = new SentPoseSnapshot
            {
                Flags = BladePoseFlags.None,
                NetPosition = netPos,
                RotationRadians = rotationRadians,
                SentAtSeconds = now
            };
            return;
        }

        ActiveSentByBlade[bladeIndex] = true;

        if (LastSentByBlade.TryGetValue(bladeIndex, out SentPoseSnapshot prev))
        {
            bool flagsChanged = prev.Flags != flags;
            bool movedEnough = prev.NetPosition.DistanceSquaredTo(netPos) > 0.000008f
                || MathF.Abs(Mathf.Wrap(rotationRadians - prev.RotationRadians, -Mathf.Pi, Mathf.Pi)) > 0.022f;
            double requiredInterval = (flagsChanged || movedEnough)
                ? ActivePoseIntervalSeconds
                : SteadyPoseIntervalSeconds;

            if (now - prev.SentAtSeconds < requiredInterval)
            {
                return;
            }
        }

        LastSentByBlade[bladeIndex] = new SentPoseSnapshot
        {
            Flags = flags,
            NetPosition = netPos,
            RotationRadians = rotationRadians,
            SentAtSeconds = now
        };
        SendQuantizedPose(bladeIndex, flags, netPos, rotationRadians, netVel, chargeLevel, useDirect);
    }

    private static bool IsDirectTransportActive()
    {
        INetGameService? svc = GetActiveNetService();
        if (svc == null || !svc.IsConnected)
        {
            return false;
        }

        if (svc is NetHostGameService)
        {
            return !DirectModdedPeers.IsEmpty;
        }

        if (svc is NetClientGameService)
        {
            return _hostHasDirectMod;
        }

        return false;
    }

    private static void TryBroadcastAllSettings(bool forceRefreshPeers)
    {
        _hasPendingSettingsBroadcast = false;
        _nextAllowedSettingsBroadcastSeconds = NowSeconds + MetadataPublishMinIntervalSeconds;

        BroadcastPaletteConfigOverDirect(clearToVanilla: false);
        TryRefreshAndPublishSteamLobby(forceRefreshPeers);
    }

    private static void ScanDirectPeersIfHost()
    {
        if (GetActiveNetService() is not NetHostGameService hostSvc || !hostSvc.IsConnected)
        {
            return;
        }

        IEnumerable<ulong>? peerIds = hostSvc.NetHost?.ConnectedPeerIds;
        if (peerIds == null)
        {
            return;
        }

        foreach (ulong peerId in peerIds)
        {
            if (DirectModdedPeers.ContainsKey(peerId))
            {
                continue;
            }

            PeerVersionInfo? info = hostSvc.GetVersionInfoForPeer(peerId);
            if (HasBetterSovereignBlade(info))
            {
                RegisterDirectModdedPeerOnHost(hostSvc, peerId);
            }
        }
    }

    private static bool HasBetterSovereignBlade(PeerVersionInfo? info)
    {
        if (!info.HasValue)
        {
            return false;
        }

        PeerVersionInfo val = info.Value;
        return ContainsModId(val.otherMods) || ContainsModId(val.gameplayAffectingMods);
    }

    private static bool ContainsModId(List<string>? modList)
    {
        if (modList == null)
        {
            return false;
        }

        for (int i = 0; i < modList.Count; i++)
        {
            string entry = modList[i];
            if (!string.IsNullOrEmpty(entry) &&
                entry.Contains(ModIdToken, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void RegisterDirectModdedPeerOnHost(NetHostGameService hostSvc, ulong peerId)
    {
        if (DirectModdedPeers.TryAdd(peerId, true))
        {
            Log.Info($"[BetterSovereignBlade] Verified modded peer {peerId} via handshake (ENet/Steam Direct sync active).");
        }

        if (!PaletteSettingsMod.IsMultiplayerSyncEnabled())
        {
            return;
        }

        // Push Host's own palette + all known remote palettes to the newly verified peer, and ask for its palette
        SendPalettePacketToClient(hostSvc, peerId, hostSvc.NetId, PaletteSettingsMod.LocalSettings.EncodeCompact());
        foreach ((ulong knownPeerId, BladePaletteSettings knownSettings) in RemotePeerSettings)
        {
            if (knownPeerId != peerId)
            {
                SendPalettePacketToClient(hostSvc, peerId, knownPeerId, knownSettings.EncodeCompact());
            }
        }
        SendRequestPalettesToClient(hostSvc, peerId);
    }

    private static void BroadcastPaletteConfigOverDirect(bool clearToVanilla, INetGameService? explicitService = null)
    {
        INetGameService? svc = explicitService ?? GetActiveNetService();
        if (svc == null || !svc.IsConnected)
        {
            return;
        }

        string payload = clearToVanilla ? string.Empty : PaletteSettingsMod.LocalSettings.EncodeCompact();

        if (svc is NetHostGameService hostSvc)
        {
            ScanDirectPeersIfHost();
            foreach (ulong peerId in DirectModdedPeers.Keys)
            {
                SendPalettePacketToClient(hostSvc, peerId, hostSvc.NetId, payload);
            }
        }
        else if (svc is NetClientGameService clientSvc && _hostHasDirectMod)
        {
            byte[] packet = BuildPalettePacket(clientSvc.NetId, payload);
            SafeSendToHost(clientSvc, packet, packet.Length, NetTransferMode.Reliable);
        }
    }

    private static void TrySelfHealMissingPalettes(double now)
    {
        if (now < _nextMissingPaletteRetrySeconds)
        {
            return;
        }

        INetGameService? svc = GetActiveNetService();
        if (svc is NetHostGameService hostSvc)
        {
            foreach (ulong peerId in DirectModdedPeers.Keys)
            {
                if (!RemotePeerSettings.ContainsKey(peerId) && IsPeerConnectedOnHost(hostSvc, peerId))
                {
                    _nextMissingPaletteRetrySeconds = now + MissingPaletteRetryIntervalSeconds;
                    SendPalettePacketToClient(hostSvc, peerId, hostSvc.NetId, PaletteSettingsMod.LocalSettings.EncodeCompact());
                    SendRequestPalettesToClient(hostSvc, peerId);
                    return;
                }
            }
        }
        else if (svc is NetClientGameService clientSvc && _hostHasDirectMod && RemotePeerSettings.IsEmpty)
        {
            _nextMissingPaletteRetrySeconds = now + MissingPaletteRetryIntervalSeconds;
            SendRequestPalettesToHost(clientSvc);
            BroadcastPaletteConfigOverDirect(clearToVanilla: false, explicitService: clientSvc);
        }
    }

    private static bool IsPeerConnectedOnHost(NetHostGameService hostSvc, ulong peerId)
    {
        IEnumerable<ulong>? connected = hostSvc.NetHost?.ConnectedPeerIds;
        if (connected == null) return false;
        foreach (ulong id in connected)
        {
            if (id == peerId) return true;
        }
        return false;
    }

    private static void SafeSendToClient(NetHostGameService hostSvc, ulong targetPeerId, byte[] packet, int length, NetTransferMode mode)
    {
        if (hostSvc.NetHost == null || !hostSvc.IsConnected || !IsPeerConnectedOnHost(hostSvc, targetPeerId))
        {
            return;
        }

        try
        {
            hostSvc.NetHost.SendMessageToClient(targetPeerId, packet, length, mode, 0);
        }
        catch { }
    }

    private static void SafeSendToHost(NetClientGameService clientSvc, byte[] packet, int length, NetTransferMode mode)
    {
        if (clientSvc.NetClient == null || !clientSvc.IsConnected)
        {
            return;
        }

        try
        {
            clientSvc.NetClient.SendMessageToHost(packet, length, mode, 0);
        }
        catch { }
    }

    private static void SendPalettePacketToClient(NetHostGameService hostSvc, ulong targetPeerId, ulong originNetId, string payload)
    {
        byte[] packet = BuildPalettePacket(originNetId, payload);
        SafeSendToClient(hostSvc, targetPeerId, packet, packet.Length, NetTransferMode.Reliable);
    }

    private static void SendRequestPalettesToClient(NetHostGameService hostSvc, ulong targetPeerId)
    {
        byte[] packet = new byte[HeaderSize];
        WriteHeader(packet, KindRequestPalettes, hostSvc.NetId, 0);
        SafeSendToClient(hostSvc, targetPeerId, packet, packet.Length, NetTransferMode.Reliable);
    }

    private static void SendRequestPalettesToHost(NetClientGameService clientSvc)
    {
        if (!_hostHasDirectMod)
        {
            return;
        }

        byte[] packet = new byte[HeaderSize];
        WriteHeader(packet, KindRequestPalettes, clientSvc.NetId, 0);
        SafeSendToHost(clientSvc, packet, packet.Length, NetTransferMode.Reliable);
    }

    private static byte[] BuildPalettePacket(ulong originNetId, string payload)
    {
        int payloadLen = string.IsNullOrEmpty(payload) ? 0 : Encoding.UTF8.GetByteCount(payload);
        if (payloadLen > MaxPalettePayloadBytes)
        {
            payloadLen = 0;
        }

        byte[] packet = new byte[HeaderSize + payloadLen];
        WriteHeader(packet, KindPaletteConfig, originNetId, payloadLen);
        if (payloadLen > 0)
        {
            Encoding.UTF8.GetBytes(payload, 0, payload.Length, packet, HeaderSize);
        }
        return packet;
    }

    private static void WriteHeader(Span<byte> buf, byte kind, ulong originNetId, int payloadLength)
    {
        buf[0] = Magic0;
        buf[1] = Magic1;
        buf[2] = Magic2;
        buf[3] = Magic3;
        buf[4] = ProtocolVersion;
        buf[5] = kind;
        BinaryPrimitives.WriteUInt64LittleEndian(buf[6..14], originNetId);
        BinaryPrimitives.WriteUInt16LittleEndian(buf[14..16], (ushort)Mathf.Clamp(payloadLength, 0, ushort.MaxValue));
    }

    private static void SendQuantizedPose(
        int bladeIndex,
        BladePoseFlags flags,
        Vector2 netPos,
        float rotationRadians,
        Vector2 netVel,
        float chargeLevel,
        bool useDirect)
    {
        INetGameService? activeSvc = GetActiveNetService();
        ulong localNetId = activeSvc?.NetId ?? 0;
        WriteHeader(PoseSendBuffer, KindBladePose, localNetId, PosePayloadSize);

        Span<byte> payload = PoseSendBuffer.AsSpan(HeaderSize, PosePayloadSize);
        payload[0] = (byte)Mathf.Clamp(bladeIndex, 0, 255);
        payload[1] = (byte)flags;
        BinaryPrimitives.WriteInt16LittleEndian(payload[2..4], QuantizeFloat(netPos.X, 3f, 30000));
        BinaryPrimitives.WriteInt16LittleEndian(payload[4..6], QuantizeFloat(netPos.Y, 3f, 30000));
        BinaryPrimitives.WriteInt16LittleEndian(payload[6..8], QuantizeFloat(Mathf.Wrap(rotationRadians, -Mathf.Pi, Mathf.Pi), Mathf.Pi, 32000));
        BinaryPrimitives.WriteInt16LittleEndian(payload[8..10], QuantizeFloat(netVel.X, 12f, 30000));
        BinaryPrimitives.WriteInt16LittleEndian(payload[10..12], QuantizeFloat(netVel.Y, 12f, 30000));
        payload[12] = (byte)Mathf.Clamp(Mathf.RoundToInt(chargeLevel * 255f), 0, 255);

        if (useDirect)
        {
            if (activeSvc is NetHostGameService hostSvc)
            {
                foreach (ulong peerId in DirectModdedPeers.Keys)
                {
                    SafeSendToClient(hostSvc, peerId, PoseSendBuffer, TotalPosePacketSize, NetTransferMode.Unreliable);
                }
            }
            else if (activeSvc is NetClientGameService clientSvc && _hostHasDirectMod)
            {
                SafeSendToHost(clientSvc, PoseSendBuffer, TotalPosePacketSize, NetTransferMode.Unreliable);
            }
        }
        else
        {
            SendPoseBufferOverSteamP2P();
        }
    }

    private static short QuantizeFloat(float value, float maxAbs, int scale)
    {
        if (!float.IsFinite(value)) return 0;
        float norm = Mathf.Clamp(value / maxAbs, -1f, 1f);
        return (short)Mathf.Clamp(Mathf.RoundToInt(norm * scale), -scale, scale);
    }

    private static float DequantizeFloat(short q, float maxAbs, int scale) => (q / (float)scale) * maxAbs;

    /// <summary>
    /// Parses a BSB side-channel packet while cleanly ignoring any trailing bytes appended by
    /// third-party transport hooks (such as RitsuLib's native sidecar trailer marker).
    /// </summary>
    private static bool TryParsePacket(
        ReadOnlySpan<byte> data,
        out byte kind,
        out ulong originNetId,
        out ReadOnlySpan<byte> payload)
    {
        kind = 0;
        originNetId = 0;
        payload = default;

        if (data.Length < HeaderSizeV3 ||
            data[0] != Magic0 ||
            data[1] != Magic1 ||
            data[2] != Magic2 ||
            data[3] != Magic3)
        {
            return false;
        }

        byte ver = data[4];
        kind = data[5];
        originNetId = BinaryPrimitives.ReadUInt64LittleEndian(data[6..14]);

        if (ver == ProtocolVersion)
        {
            if (data.Length < HeaderSize)
            {
                return false;
            }

            int payloadLen = BinaryPrimitives.ReadUInt16LittleEndian(data[14..16]);
            if (data.Length < HeaderSize + payloadLen || payloadLen > MaxPalettePayloadBytes)
            {
                return false;
            }

            payload = data.Slice(HeaderSize, payloadLen);
            return true;
        }

        if (ver == ProtocolVersionV3)
        {
            ReadOnlySpan<byte> raw = data[HeaderSizeV3..];
            if (kind == KindBladePose)
            {
                if (raw.Length < PosePayloadSize) return false;
                payload = raw[..PosePayloadSize];
                return true;
            }

            if (kind == KindRequestPalettes)
            {
                payload = ReadOnlySpan<byte>.Empty;
                return true;
            }

            if (kind == KindPaletteConfig)
            {
                // Compact palette format uses only [0-9A-Za-z|,#]; trim any trailing binary trailer bytes
                int validLen = 0;
                while (validLen < raw.Length && validLen < MaxPalettePayloadBytes && IsCompactAsciiByte(raw[validLen]))
                {
                    validLen++;
                }
                payload = raw[..validLen];
                return true;
            }
        }

        return false;
    }

    private static bool IsCompactAsciiByte(byte b) =>
        (b >= (byte)'0' && b <= (byte)'9') ||
        (b >= (byte)'A' && b <= (byte)'Z') ||
        (b >= (byte)'a' && b <= (byte)'z') ||
        b == (byte)'|' || b == (byte)',' || b == (byte)'#' || b == (byte)'-';

    private static bool HandleHostPacketIntercept(NetHostGameService hostSvc, ulong senderId, byte[]? packetBytes, NetTransferMode mode)
    {
        if (packetBytes == null || !TryParsePacket(packetBytes, out byte kind, out _, out ReadOnlySpan<byte> payload))
        {
            return true; // Normal vanilla STS2 packet
        }

        if (DirectModdedPeers.TryAdd(senderId, true))
        {
            Log.Info($"[BetterSovereignBlade] Verified modded peer {senderId} via side-channel packet.");
        }

        if (kind == KindRequestPalettes)
        {
            if (PaletteSettingsMod.IsMultiplayerSyncEnabled())
            {
                SendPalettePacketToClient(hostSvc, senderId, hostSvc.NetId, PaletteSettingsMod.LocalSettings.EncodeCompact());
                foreach ((ulong knownId, BladePaletteSettings knownSettings) in RemotePeerSettings)
                {
                    if (knownId != senderId)
                    {
                        SendPalettePacketToClient(hostSvc, senderId, knownId, knownSettings.EncodeCompact());
                    }
                }
            }
            return false;
        }

        ApplyIncomingPacketPayload(senderId, kind, payload);

        // Relay a clean exact-length v4 packet strictly to other verified modded clients (never forwarding trailers!)
        if (hostSvc.NetHost != null && DirectModdedPeers.Count > 1)
        {
            byte[] relayPacket = new byte[HeaderSize + payload.Length];
            WriteHeader(relayPacket, kind, senderId, payload.Length);
            payload.CopyTo(relayPacket.AsSpan(HeaderSize));
            NetTransferMode relayMode = kind == KindBladePose ? NetTransferMode.Unreliable : NetTransferMode.Reliable;
            foreach (ulong peerId in DirectModdedPeers.Keys)
            {
                if (peerId != senderId)
                {
                    SafeSendToClient(hostSvc, peerId, relayPacket, relayPacket.Length, relayMode);
                }
            }
        }

        return false; // Swallowed cleanly before NetMessageBus
    }

    private static bool HandleClientPacketIntercept(NetClientGameService clientSvc, byte[]? packetBytes)
    {
        if (packetBytes == null || !TryParsePacket(packetBytes, out byte kind, out ulong originNetId, out ReadOnlySpan<byte> payload))
        {
            return true; // Normal vanilla STS2 packet
        }

        if (!_hostHasDirectMod)
        {
            _hostHasDirectMod = true;
            Log.Info("[BetterSovereignBlade] Verified modded host via side-channel packet (ENet/Steam Direct sync active).");
            if (PaletteSettingsMod.IsMultiplayerSyncEnabled())
            {
                BroadcastPaletteConfigOverDirect(clearToVanilla: false, explicitService: clientSvc);
            }
        }

        if (kind == KindRequestPalettes)
        {
            if (PaletteSettingsMod.IsMultiplayerSyncEnabled())
            {
                BroadcastPaletteConfigOverDirect(clearToVanilla: false, explicitService: clientSvc);
            }
            return false;
        }

        if (originNetId == 0 || originNetId == clientSvc.NetId)
        {
            return false;
        }

        ApplyIncomingPacketPayload(originNetId, kind, payload);
        return false; // Swallowed cleanly before NetMessageBus
    }

    private static void ApplyIncomingPacketPayload(ulong originNetId, byte kind, ReadOnlySpan<byte> payload)
    {
        if (!PaletteSettingsMod.IsMultiplayerSyncEnabled())
        {
            return;
        }

        if (kind == KindPaletteConfig)
        {
            if (payload.Length == 0)
            {
                if (RemotePeerSettings.TryRemove(originNetId, out _))
                {
                    RemovePosesForPeer(originNetId);
                    BumpRemoteSettingsEpoch();
                    PaletteSettingsMod.ApplyPaletteToExistingVfx();
                }
                return;
            }

            string text = Encoding.UTF8.GetString(payload);
            if (BladePaletteSettings.TryDecodeCompact(text, out BladePaletteSettings decoded))
            {
                RemotePeerSettings[originNetId] = decoded;
                BumpRemoteSettingsEpoch();
                if (LoggedPalettePeers.TryAdd(originNetId, true))
                {
                    Log.Info($"[BetterSovereignBlade] Synced palette from peer {originNetId} (preset={decoded.PresetId}, style={decoded.VfxStyle}, rgb={decoded.DynamicRgbEnabled}).");
                }
                PaletteSettingsMod.ApplyPaletteToExistingVfx();
            }
            else
            {
                Log.Warn($"[BetterSovereignBlade] Failed to decode palette packet from peer {originNetId} (len={payload.Length}).");
            }
        }
        else if (kind == KindBladePose && payload.Length >= PosePayloadSize)
        {
            int bladeIndex = payload[0];
            BladePoseFlags flags = (BladePoseFlags)payload[1];
            float netX = DequantizeFloat(BinaryPrimitives.ReadInt16LittleEndian(payload[2..4]), 3f, 30000);
            float netY = DequantizeFloat(BinaryPrimitives.ReadInt16LittleEndian(payload[4..6]), 3f, 30000);
            float rot = DequantizeFloat(BinaryPrimitives.ReadInt16LittleEndian(payload[6..8]), Mathf.Pi, 32000);
            float velX = DequantizeFloat(BinaryPrimitives.ReadInt16LittleEndian(payload[8..10]), 12f, 30000);
            float velY = DequantizeFloat(BinaryPrimitives.ReadInt16LittleEndian(payload[10..12]), 12f, 30000);
            float charge = payload[12] / 255f;

            RemotePoses[(originNetId, bladeIndex)] = new RemoteBladePose
            {
                OwnerNetId = originNetId,
                BladeIndex = bladeIndex,
                Flags = flags,
                NetPosition = new Vector2(netX, netY),
                RotationRadians = rot,
                NetVelocity = new Vector2(velX, velY),
                ChargeLevel = charge,
                ReceivedAtSeconds = NowSeconds
            };

            if ((flags & BladePoseFlags.Active) != 0 && LoggedPosePeers.TryAdd(originNetId, true))
            {
                Log.Info($"[BetterSovereignBlade] Receiving live blade pose stream from peer {originNetId}.");
            }
        }
    }

    // ================= Steam Lobby + P2P Fallback (when Steam Host is unmodded) =================

    private static void TryRegisterSteamCallbacks()
    {
        if (_callbacksRegistered) return;
        try
        {
            if (!IsSteamAvailable()) return;
            _lobbyDataCallback = Callback<LobbyDataUpdate_t>.Create(OnLobbyDataUpdate);
            _lobbyChatCallback = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
            _sessionRequestCallback = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(OnSessionRequest);
            _callbacksRegistered = true;
        }
        catch { }
    }

    private static bool IsSteamAvailable()
    {
        try { return SteamAPI.IsSteamRunning() && SteamAPI.GetHSteamPipe().m_HSteamPipe != 0; }
        catch { return false; }
    }

    private static bool TryGetActiveSteamLobby(out CSteamID lobbyId, out ulong localSteamId)
    {
        lobbyId = CSteamID.Nil;
        localSteamId = 0;
        try
        {
            INetGameService? svc = RunManager.Instance?.NetService;
            if (svc == null || !svc.IsConnected || svc.Platform != PlatformType.Steam) return false;
            string? raw = svc.GetRawLobbyIdentifier();
            if (string.IsNullOrWhiteSpace(raw) || !ulong.TryParse(raw, out ulong parsed)) return false;
            CSteamID candidate = new(parsed);
            if (!candidate.IsValid() || !candidate.IsLobby() || !IsSteamAvailable()) return false;
            lobbyId = candidate;
            localSteamId = SteamUser.GetSteamID().m_SteamID;
            return localSteamId != 0;
        }
        catch { return false; }
    }

    private static void TryRefreshAndPublishSteamLobby(bool forceRefreshPeers)
    {
        if (!TryGetActiveSteamLobby(out CSteamID lobbyId, out ulong localSteamId))
        {
            _currentLobbyId = 0;
            _lastPublishedLobbyPayload = string.Empty;
            SteamModdedPeers.Clear();
            return;
        }

        bool lobbyChanged = _currentLobbyId != lobbyId.m_SteamID;
        if (lobbyChanged)
        {
            _currentLobbyId = lobbyId.m_SteamID;
            _lastPublishedLobbyPayload = string.Empty;
            SteamModdedPeers.Clear();
            forceRefreshPeers = true;
        }

        string payload = PaletteSettingsMod.LocalSettings.EncodeCompact();
        if (lobbyChanged || !string.Equals(payload, _lastPublishedLobbyPayload, StringComparison.Ordinal))
        {
            try
            {
                SteamMatchmaking.SetLobbyMemberData(lobbyId, LobbyMemberDataKey, payload);
                _lastPublishedLobbyPayload = payload;
            }
            catch { }
        }

        if (forceRefreshPeers)
        {
            RefreshAllSteamLobbyMembers(lobbyId, localSteamId);
        }
    }

    private static void ClearPublishedLobbyData()
    {
        if (!TryGetActiveSteamLobby(out CSteamID lobbyId, out _)) return;
        try
        {
            SteamMatchmaking.SetLobbyMemberData(lobbyId, LobbyMemberDataKey, string.Empty);
            _lastPublishedLobbyPayload = string.Empty;
        }
        catch { }
    }

    private static void RefreshAllSteamLobbyMembers(CSteamID lobbyId, ulong localSteamId)
    {
        try
        {
            int count = SteamMatchmaking.GetNumLobbyMembers(lobbyId);
            bool anyChanged = false;
            for (int i = 0; i < count; i++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, i);
                if (!member.IsValid() || member.m_SteamID == localSteamId) continue;
                if (UpdateSteamLobbyMember(lobbyId, member)) anyChanged = true;
            }
            if (anyChanged) PaletteSettingsMod.ApplyPaletteToExistingVfx();
        }
        catch { }
    }

    private static bool UpdateSteamLobbyMember(CSteamID lobbyId, CSteamID memberId)
    {
        string raw = SteamMatchmaking.GetLobbyMemberData(lobbyId, memberId, LobbyMemberDataKey);
        if (BladePaletteSettings.TryDecodeCompact(raw, out BladePaletteSettings decoded))
        {
            SteamModdedPeers[memberId.m_SteamID] = true;
            RemotePeerSettings[memberId.m_SteamID] = decoded;
            BumpRemoteSettingsEpoch();
            return true;
        }

        SteamModdedPeers.TryRemove(memberId.m_SteamID, out _);
        if (!DirectModdedPeers.ContainsKey(memberId.m_SteamID))
        {
            bool removed = RemotePeerSettings.TryRemove(memberId.m_SteamID, out _);
            RemovePosesForPeer(memberId.m_SteamID);
            if (removed) BumpRemoteSettingsEpoch();
            return removed;
        }
        return false;
    }

    private static void OnLobbyDataUpdate(LobbyDataUpdate_t data)
    {
        if (data.m_bSuccess == 0 || !PaletteSettingsMod.IsMultiplayerSyncEnabled()) return;
        if (!TryGetActiveSteamLobby(out CSteamID lobbyId, out ulong localSteamId) || data.m_ulSteamIDLobby != lobbyId.m_SteamID) return;

        if (data.m_ulSteamIDMember == lobbyId.m_SteamID)
        {
            RefreshAllSteamLobbyMembers(lobbyId, localSteamId);
            return;
        }
        if (data.m_ulSteamIDMember == localSteamId) return;

        if (UpdateSteamLobbyMember(lobbyId, new CSteamID(data.m_ulSteamIDMember)))
        {
            PaletteSettingsMod.ApplyPaletteToExistingVfx();
        }
    }

    private static void OnLobbyChatUpdate(LobbyChatUpdate_t data)
    {
        if (!TryGetActiveSteamLobby(out CSteamID lobbyId, out ulong localSteamId) || data.m_ulSteamIDLobby != lobbyId.m_SteamID) return;
        ulong changed = data.m_ulSteamIDUserChanged;
        if (changed == localSteamId) return;

        const uint LeaveMask = 0x02 | 0x04 | 0x08 | 0x10;
        if ((data.m_rgfChatMemberStateChange & LeaveMask) != 0)
        {
            SteamModdedPeers.TryRemove(changed, out _);
            if (!DirectModdedPeers.ContainsKey(changed))
            {
                RemotePeerSettings.TryRemove(changed, out _);
                RemovePosesForPeer(changed);
            }
        }
        else
        {
            TryRefreshAndPublishSteamLobby(forceRefreshPeers: true);
        }
    }

    private static void OnSessionRequest(SteamNetworkingMessagesSessionRequest_t req)
    {
        if (!PaletteSettingsMod.IsMultiplayerSyncEnabled()) return;
        try
        {
            ulong senderId = req.m_identityRemote.GetSteamID64();
            if (senderId != 0 && SteamModdedPeers.ContainsKey(senderId))
            {
                SteamNetworkingIdentity id = req.m_identityRemote;
                SteamNetworkingMessages.AcceptSessionWithUser(ref id);
            }
        }
        catch { }
    }

    private static unsafe void SendPoseBufferOverSteamP2P()
    {
        if (!IsSteamAvailable() || SteamModdedPeers.IsEmpty) return;

        int sendFlags = Constants.k_nSteamNetworkingSend_UnreliableNoNagle
            | Constants.k_nSteamNetworkingSend_AutoRestartBrokenSession;

        fixed (byte* ptr = PoseSendBuffer)
        {
            foreach (ulong peerSteamId in SteamModdedPeers.Keys)
            {
                try
                {
                    SteamNetworkingIdentity id = default;
                    id.SetSteamID64(peerSteamId);
                    SteamNetworkingMessages.SendMessageToUser(
                        ref id,
                        (IntPtr)ptr,
                        TotalPosePacketSize,
                        sendFlags,
                        SteamPoseChannel);
                }
                catch { }
            }
        }
    }

    private static void ReceiveSteamPosePackets()
    {
        if (!IsSteamAvailable()) return;

        int count;
        try
        {
            count = SteamNetworkingMessages.ReceiveMessagesOnChannel(SteamPoseChannel, ReceiveMsgPtrs, ReceiveMsgPtrs.Length);
        }
        catch { return; }

        if (count <= 0) return;

        for (int i = 0; i < count; i++)
        {
            IntPtr msgPtr = ReceiveMsgPtrs[i];
            ReceiveMsgPtrs[i] = IntPtr.Zero;
            if (msgPtr == IntPtr.Zero) continue;

            try
            {
                SteamNetworkingMessage_t msg = SteamNetworkingMessage_t.FromIntPtr(msgPtr);
                ulong senderId = msg.m_identityPeer.GetSteamID64();
                int copyLen = msg.m_cbSize;
                if (copyLen < HeaderSizeV3 + PosePayloadSize || copyLen > ReceiveBuffer.Length || senderId == 0 || !SteamModdedPeers.ContainsKey(senderId))
                {
                    continue;
                }

                Marshal.Copy(msg.m_pData, ReceiveBuffer, 0, copyLen);
                if (!TryParsePacket(ReceiveBuffer.AsSpan(0, copyLen), out byte kind, out _, out ReadOnlySpan<byte> payload))
                {
                    continue;
                }
                ApplyIncomingPacketPayload(senderId, kind, payload);
            }
            catch { }
            finally
            {
                SteamNetworkingMessage_t.Release(msgPtr);
            }
        }
    }

    private static void RemovePosesForPeer(ulong peerId)
    {
        foreach (var key in RemotePoses.Keys)
        {
            if (key.OwnerNetId == peerId)
            {
                RemotePoses.TryRemove(key, out _);
            }
        }
    }

    // ================= Harmony Hooks (Direct Transport + Lifecycle) =================

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.HandshakeSucceeded))]
    private static class NetHostHandshakeSucceededPatch
    {
        private static void Postfix(NetHostGameService __instance, ulong senderId, PeerVersionInfo versionInfo)
        {
            _activeService = __instance;
            if (HasBetterSovereignBlade(versionInfo))
            {
                RegisterDirectModdedPeerOnHost(__instance, senderId);
            }
        }
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.OnPacketReceived))]
    private static class NetHostPacketReceivedPatch
    {
        private static bool Prefix(NetHostGameService __instance, ulong senderId, byte[] packetBytes, NetTransferMode mode)
        {
            _activeService = __instance;
            return HandleHostPacketIntercept(__instance, senderId, packetBytes, mode);
        }
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.OnPeerDisconnected))]
    private static class NetHostPeerDisconnectedPatch
    {
        private static void Postfix(ulong peerId)
        {
            DirectModdedPeers.TryRemove(peerId, out _);
            LoggedPalettePeers.TryRemove(peerId, out _);
            LoggedPosePeers.TryRemove(peerId, out _);
            if (!SteamModdedPeers.ContainsKey(peerId))
            {
                if (RemotePeerSettings.TryRemove(peerId, out _))
                {
                    BumpRemoteSettingsEpoch();
                }
                RemovePosesForPeer(peerId);
            }
        }
    }

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.HandshakeSucceeded))]
    private static class NetClientHandshakeSucceededPatch
    {
        private static void Postfix(NetClientGameService __instance, ulong peerId, PeerVersionInfo versionInfo)
        {
            _activeService = __instance;
            _hostHasDirectMod = HasBetterSovereignBlade(versionInfo);
            if (_hostHasDirectMod)
            {
                Log.Info($"[BetterSovereignBlade] Verified modded host {peerId} via handshake (ENet/Steam Direct sync active).");
                if (PaletteSettingsMod.IsMultiplayerSyncEnabled())
                {
                    BroadcastPaletteConfigOverDirect(clearToVanilla: false, explicitService: __instance);
                    SendRequestPalettesToHost(__instance);
                }
            }
        }
    }

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.OnPacketReceived))]
    private static class NetClientPacketReceivedPatch
    {
        private static bool Prefix(NetClientGameService __instance, byte[] packetBytes)
        {
            _activeService = __instance;
            return HandleClientPacketIntercept(__instance, packetBytes);
        }
    }

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.OnDisconnectedFromHost))]
    private static class NetClientDisconnectedPatch
    {
        private static void Postfix() => ResetSession();
    }

    [HarmonyPatch(typeof(NCombatRoom), nameof(NCombatRoom._Ready))]
    private static class CombatRoomReadySyncPatch
    {
        private static void Postfix()
        {
            SyncLobbyState(forceRefreshPeers: true);
            if (GetActiveNetService() is NetClientGameService clientSvc && _hostHasDirectMod && PaletteSettingsMod.IsMultiplayerSyncEnabled())
            {
                BroadcastPaletteConfigOverDirect(clearToVanilla: false, explicitService: clientSvc);
                SendRequestPalettesToHost(clientSvc);
            }
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.CleanUp))]
    private static class RunCleanUpSyncPatch
    {
        private static void Postfix()
        {
            // Only clear sync session when network is actually disconnected (do not wipe lobby handshake before run launch)
            if (GetActiveNetService() == null)
            {
                ResetSession();
            }
        }
    }

    [HarmonyPatch(typeof(StsSteamHost), nameof(StsSteamHost.StopHost))]
    private static class SteamHostStopSyncPatch
    {
        private static void Postfix() => ResetSession();
    }

    [HarmonyPatch(typeof(StsSteamClient), "DisconnectFromHostInternal")]
    private static class SteamClientDisconnectSyncPatch
    {
        private static void Postfix() => ResetSession();
    }

    [HarmonyPatch(typeof(StsENetHost), nameof(StsENetHost.StopHost))]
    private static class ENetHostStopSyncPatch
    {
        private static void Postfix() => ResetSession();
    }

    [HarmonyPatch(typeof(StsENetClient), nameof(StsENetClient.DisconnectFromHost))]
    private static class ENetClientDisconnectSyncPatch
    {
        private static void Postfix() => ResetSession();
    }
}
