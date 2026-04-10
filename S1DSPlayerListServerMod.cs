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
    /// All commands are namespaced with <c>playerlist_</c> to avoid collisions with core.
    /// </summary>
    internal static class Cmds
    {
        /// <summary>Client -> Server: client's measured RTT in milliseconds (plain int string).</summary>
        public const string PingReport = "playerlist_ping";

        /// <summary>Client -> Server: request the latest authoritative metadata snapshot.</summary>
        public const string Request = "playerlist_request";

        /// <summary>Server -> Client: JSON-serialized <see cref="PlayerListPayload"/>.</summary>
        public const string Data = "playerlist_data";
    }

    [Serializable]
    internal sealed class PlayerEntry
    {
        [JsonProperty("steamId")] public string SteamId { get; set; } = string.Empty;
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
    /// Tracks each client's reported ping and responds to on-demand metadata requests.
    /// The client owns roster construction and avatar lookup; the server only provides
    /// authoritative role and ping values keyed by Steam ID.
    /// </summary>
    public sealed class S1DSPlayerListServerMod : ServerMelonModBase
    {
        private PlayerManager _playerManager;
        private readonly Dictionary<int, int> _pingByClientId = new Dictionary<int, int>();

        public override void OnServerInitialize()
        {
            _playerManager = S1DS.Server.Players;
            CustomMessaging.ServerMessageReceived += OnServerMessage;
            LoggerInstance.Msg("S1DS-PlayerList server mod initialized.");
        }

        public override void OnServerShutdown()
        {
            CustomMessaging.ServerMessageReceived -= OnServerMessage;
            _pingByClientId.Clear();
        }

        private void OnServerMessage(NetworkConnection conn, string cmd, string data)
        {
            switch (cmd)
            {
                case Cmds.PingReport:
                    if (int.TryParse(data, out int ms))
                    {
                        _pingByClientId[conn.ClientId] = Math.Max(-1, Math.Min(ms, 9999));
                    }
                    break;

                case Cmds.Request:
                    SendListToClient(conn);
                    break;
            }
        }

        private void SendListToClient(NetworkConnection conn)
        {
            try
            {
                string json = JsonConvert.SerializeObject(BuildPayload());
                CustomMessaging.SendToClient(conn, Cmds.Data, json);
            }
            catch (Exception ex)
            {
                LoggerInstance.Warning($"S1DS-PlayerList: failed to send metadata to client {conn?.ClientId}: {ex.Message}");
            }
        }

        private PlayerListPayload BuildPayload()
        {
            var payload = new PlayerListPayload();
            if (_playerManager == null)
            {
                return payload;
            }

            foreach (ConnectedPlayerInfo info in _playerManager.GetConnectedPlayers())
            {
                if (info == null || info.IsLoopbackConnection || !info.IsConnected)
                {
                    continue;
                }

                string metadataSteamId = GetMetadataSteamId(info);
                if (string.IsNullOrEmpty(metadataSteamId))
                {
                    continue;
                }

                payload.Players.Add(new PlayerEntry
                {
                    SteamId = metadataSteamId,
                    Role = GetRoleLabel(metadataSteamId),
                    PingMs = _pingByClientId.TryGetValue(info.ClientId, out int pingMs) ? pingMs : -1
                });
            }

            return payload;
        }

        private static string GetRoleLabel(string steamId)
        {
            IReadOnlyList<string> effectiveGroups = S1DS.Server.Permissions?.GetEffectiveGroups(steamId);
            if (HasGroup(effectiveGroups, "operator"))
            {
                return "Operator";
            }

            if (HasGroup(effectiveGroups, "administrator"))
            {
                return "Admin";
            }

            return "Player";
        }

        private static string GetMetadataSteamId(ConnectedPlayerInfo info)
        {
            if (info == null)
            {
                return string.Empty;
            }

            string steamId = !string.IsNullOrWhiteSpace(info.AuthenticatedSteamId)
                ? info.AuthenticatedSteamId
                : info.SteamId;

            return steamId.Length == 17 && ulong.TryParse(steamId, out ulong parsedSteamId) && parsedSteamId > 0
                ? steamId
                : string.Empty;
        }

        private static bool HasGroup(IReadOnlyList<string> groups, string expectedGroup)
        {
            if (groups == null || string.IsNullOrEmpty(expectedGroup))
            {
                return false;
            }

            for (int i = 0; i < groups.Count; i++)
            {
                if (string.Equals(groups[i], expectedGroup, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
