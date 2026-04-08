using System;
using System.Collections.Generic;
using DedicatedServerMod.API;
using DedicatedServerMod.Server.Player;
using DedicatedServerMod.Shared.Networking;
using FishNet.Connection;
using MelonLoader;
using Newtonsoft.Json;

[assembly: MelonInfo(typeof(S1DSMod.PlayerList.S1DSPlayerListServerMod), "S1DS-PlayerList", "1.0.0", "ZackaryH8")]
[assembly: MelonGame("TVGS", "Schedule I")]

namespace S1DSMod.PlayerList
{
    /// <summary>
    /// Message command strings shared between server and client builds.
    /// All commands are namespaced with "playerlist_" to avoid collisions with core.
    /// </summary>
    internal static class Cmds
    {
        /// <summary>Client → Server: client's measured RTT in milliseconds (plain int string).</summary>
        public const string PingReport = "playerlist_ping";

        /// <summary>Client → Server: request an immediate player list snapshot.</summary>
        public const string Request = "playerlist_request";

        /// <summary>Server → Client: JSON-serialised <see cref="PlayerListPayload"/>.</summary>
        public const string Data = "playerlist_data";
    }

    [Serializable]
    internal sealed class PlayerEntry
    {
        [JsonProperty("steamId")] public string SteamId { get; set; } = string.Empty;
        [JsonProperty("name")] public string Name { get; set; } = string.Empty;
        [JsonProperty("role")] public string Role { get; set; } = "Player";
        [JsonProperty("ping")] public int PingMs { get; set; } = -1;
    }

    [Serializable]
    internal sealed class PlayerListPayload
    {
        [JsonProperty("players")]
        public List<PlayerEntry> Players { get; set; } = new List<PlayerEntry>();
    }

    /// <summary>
    /// Server-side player list mod.
    /// Tracks each client's reported ping, responds to on-demand list requests, and
    /// periodically broadcasts the full player list (name, role, ping) to all clients.
    /// Roles are evaluated from the server's permission manager.
    /// </summary>
    public sealed class S1DSPlayerListServerMod : ServerMelonModBase
    {
        private const double BROADCAST_INTERVAL_SECONDS = 2.0;

        private PlayerManager _playerManager;
        private readonly Dictionary<int, int> _pingByClientId = new Dictionary<int, int>();
        private bool _broadcastRunning;
        private DateTime _nextBroadcast;

        // ── IServerMod callbacks ─────────────────────────────────────────────

        public override void OnServerInitialize()
        {
            _playerManager = S1DS.Server.Players;
            CustomMessaging.ServerMessageReceived += OnServerMessage;
            _broadcastRunning = true;
            _nextBroadcast = DateTime.UtcNow.AddSeconds(BROADCAST_INTERVAL_SECONDS);
            LoggerInstance.Msg("S1DS-PlayerList server mod initialized.");
        }

        public override void OnServerShutdown()
        {
            _broadcastRunning = false;
            CustomMessaging.ServerMessageReceived -= OnServerMessage;
            _pingByClientId.Clear();
        }

        // ── Message handling ─────────────────────────────────────────────────

        private void OnServerMessage(NetworkConnection conn, string cmd, string data)
        {
            switch (cmd)
            {
                case Cmds.PingReport:
                    // Store the client's self-reported RTT so it appears in the next broadcast.
                    if (int.TryParse(data, out int ms))
                        _pingByClientId[conn.ClientId] = Math.Max(-1, Math.Min(ms, 9999));
                    break;

                case Cmds.Request:
                    // Client opened their player list menu — send an immediate snapshot.
                    SendListToClient(conn);
                    break;
            }
        }

        // ── Broadcast tick ───────────────────────────────────────────────────

        public override void OnUpdate()
        {
            if (!_broadcastRunning || DateTime.UtcNow < _nextBroadcast) return;
            _nextBroadcast = DateTime.UtcNow.AddSeconds(BROADCAST_INTERVAL_SECONDS);
            try
            {
                string json = JsonConvert.SerializeObject(BuildPayload());
                CustomMessaging.BroadcastToClients(Cmds.Data, json);
            }
            catch (Exception ex)
            {
                LoggerInstance.Warning($"S1DS-PlayerList: broadcast error: {ex.Message}");
            }
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        private void SendListToClient(NetworkConnection conn)
        {
            string json = JsonConvert.SerializeObject(BuildPayload());
            CustomMessaging.SendToClient(conn, Cmds.Data, json);
        }

        private PlayerListPayload BuildPayload()
        {
            var payload = new PlayerListPayload();
            if (_playerManager == null) return payload;

            foreach (ConnectedPlayerInfo info in _playerManager.GetConnectedPlayers())
            {
                if (info == null || info.IsLoopbackConnection || !info.IsConnected)
                    continue;

                payload.Players.Add(new PlayerEntry
                {
                    SteamId = GetAvatarSteamId(info),
                    Name = info.DisplayName ?? "Unknown",
                    Role = GetRoleLabel(info),
                    PingMs = _pingByClientId.TryGetValue(info.ClientId, out int p) ? p : -1
                });
            }

            return payload;
        }

        private string GetRoleLabel(ConnectedPlayerInfo info)
        {
            if (_playerManager.Permissions.IsOperator(info.SteamId)) return "Operator";
            if (_playerManager.Permissions.IsAdministrator(info.SteamId)) return "Admin";
            return "Player";
        }

        private static string GetAvatarSteamId(ConnectedPlayerInfo info)
        {
            if (info == null)
                return string.Empty;

            string steamId = !string.IsNullOrWhiteSpace(info.AuthenticatedSteamId)
                ? info.AuthenticatedSteamId
                : info.SteamId;

            return ulong.TryParse(steamId, out ulong parsedSteamId) && parsedSteamId > 0 && steamId.Length >= 8
                ? steamId
                : string.Empty;
        }
    }
}
