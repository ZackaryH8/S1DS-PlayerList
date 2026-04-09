using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DedicatedServerMod.API;
using DedicatedServerMod.Shared.Networking;
using DedicatedServerMod.Shared.Permissions;
using DedicatedServerMod.Utils;
using FishNet;
using FishNet.Object;
using MelonLoader;
using MelonLoader.Utils;
using Newtonsoft.Json;
using ScheduleOne.PlayerScripts;
using UnityEngine;
using UnityEngine.UI;

[assembly: MelonInfo(typeof(S1DSMod.PlayerList.S1DSPlayerListClientMod), "S1DS-PlayerList", "1.0.0", "ZackaryH8")]
[assembly: MelonGame("TVGS", "Schedule I")]

namespace S1DSMod.PlayerList
{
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

    [Serializable]
    internal sealed class PlayerListSettings
    {
        [JsonProperty("toggleKey")]
        public string ToggleKey { get; set; } = "F8";
    }

    internal static class Cmds
    {
        public const string PingReport = "playerlist_ping";
        public const string Request = "playerlist_request";
        public const string Data = "playerlist_data";
    }

    internal sealed class LocalPlayerEntry
    {
        public string SteamId { get; set; } = string.Empty;
        public string Name { get; set; } = "Unknown";
        public string Role { get; set; } = "Player";
        public int PingMs { get; set; } = -1;
    }

    /// <summary>
    /// Client-side player list mod.
    /// Hold <b>F8</b> to show the player list overlay while connected to a dedicated server.
    /// The roster is built locally from visible player objects, while the server supplies
    /// authoritative role and ping metadata keyed by Steam ID.
    /// </summary>
    public sealed class S1DSPlayerListClientMod : ClientMelonModBase
    {
        private const float PING_REPORT_INTERVAL = 3f;
        private const float LIST_REFRESH_INTERVAL = 2f;
        private const float METADATA_REQUEST_MIN_INTERVAL = 5f;

        private const float COL_AVATAR = 22f;
        private const float COL_NAME = 185f;
        private const float COL_ROLE = 80f;
        private const float COL_PING = 56f;
        private const float ROW_H = 20f;
        private const float COLUMN_SPACING = 6f;

        private static readonly Color C_PANEL = new Color(0.07f, 0.08f, 0.11f, 0.93f);
        private static readonly Color C_HEADER = new Color(0.10f, 0.65f, 1.00f, 1.00f);
        private static readonly Color C_COL_HDR = new Color(0.70f, 0.76f, 0.86f, 0.90f);
        private static readonly Color C_SEP = new Color(0.28f, 0.28f, 0.32f, 1.00f);
        private static readonly Color C_ROW_EVEN = new Color(0.10f, 0.11f, 0.14f, 0.82f);
        private static readonly Color C_ROW_ODD = new Color(0.13f, 0.14f, 0.18f, 0.82f);
        private static readonly Color C_AVATAR_BG = new Color(0.18f, 0.20f, 0.25f, 1.00f);

        private static readonly Color C_OP = new Color(0.30f, 0.85f, 1.00f, 1.00f);
        private static readonly Color C_ADMIN = new Color(0.98f, 0.70f, 0.18f, 1.00f);
        private static readonly Color C_PLAYER = new Color(0.80f, 0.82f, 0.88f, 1.00f);

        private static readonly Color C_PING_GOOD = new Color(0.20f, 0.90f, 0.30f, 1.00f);
        private static readonly Color C_PING_OK = new Color(1.00f, 0.85f, 0.10f, 1.00f);
        private static readonly Color C_PING_BAD = new Color(1.00f, 0.30f, 0.20f, 1.00f);
        private static readonly Color C_PING_UNK = new Color(0.55f, 0.55f, 0.55f, 1.00f);

        private PlayerListSettings _settings = new PlayerListSettings();
        private readonly Dictionary<string, PlayerEntry> _metadataBySteamId = new Dictionary<string, PlayerEntry>(StringComparer.Ordinal);
        private readonly HashSet<string> _pendingAvatarRequests = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<RowData> _rows = new List<RowData>();

        private KeyCode _toggleKey = KeyCode.F8;
        private bool _ready;
        private bool _visible;
        private float _pingTimer;
        private float _refreshTimer;
        private float _nextMetadataRequestTime;

        private GameObject _canvas;
        private GameObject _panel;
        private Text _headerText;
        private Transform _rowContainer;
        private Font _font;

        private struct RowData
        {
            public GameObject Root;
            public RawImage AvatarImage;
            public Text NameText;
            public Text RoleText;
            public Text PingText;
        }

        public override void OnInitializeMelon()
        {
            LoadSettings();
        }

        public override void OnClientShutdown()
        {
            _pendingAvatarRequests.Clear();
            _metadataBySteamId.Clear();
        }

        public override void OnClientPlayerReady()
        {
            _ready = true;
            _pingTimer = 0f;
            _refreshTimer = 0f;
            _nextMetadataRequestTime = 0f;
        }

        public override void OnDisconnectedFromServer()
        {
            _ready = false;
            _metadataBySteamId.Clear();
            _pendingAvatarRequests.Clear();
            _nextMetadataRequestTime = 0f;
            ShowPanel(false);
        }

        public override void OnUpdate()
        {
            if (!_ready)
            {
                return;
            }

            if (Input.GetKeyDown(_toggleKey))
            {
                ShowPanel(true);
                RequestFreshData();
                return;
            }

            if (Input.GetKeyUp(_toggleKey))
            {
                ShowPanel(false);
                return;
            }

            if (!_visible)
            {
                return;
            }

            _pingTimer -= Time.unscaledDeltaTime;
            if (_pingTimer <= 0f)
            {
                ReportPing();
                _pingTimer = PING_REPORT_INTERVAL;
            }

            _refreshTimer -= Time.unscaledDeltaTime;
            if (_refreshTimer <= 0f)
            {
                RequestMetadata();
                RefreshRows();
                _refreshTimer = LIST_REFRESH_INTERVAL;
            }
        }

        public override bool OnCustomMessage(string messageType, byte[] data)
        {
            if (messageType != Cmds.Data)
            {
                return false;
            }

            try
            {
                string json = Encoding.UTF8.GetString(data ?? Array.Empty<byte>());
                var payload = JsonConvert.DeserializeObject<PlayerListPayload>(json);
                ApplyMetadata(payload);

                if (_visible)
                {
                    RefreshRows();
                }
            }
            catch (Exception ex)
            {
                LoggerInstance.Warning($"S1DS-PlayerList: failed to parse player metadata: {ex.Message}");
            }

            return true;
        }

        private void ApplyMetadata(PlayerListPayload payload)
        {
            _metadataBySteamId.Clear();
            if (payload?.Players == null)
            {
                return;
            }

            foreach (PlayerEntry entry in payload.Players)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.SteamId))
                {
                    continue;
                }

                _metadataBySteamId[entry.SteamId] = entry;
            }
        }

        private void RequestFreshData()
        {
            ReportPing();
            RequestMetadata();
            RefreshRows();
            _pingTimer = PING_REPORT_INTERVAL;
            _refreshTimer = LIST_REFRESH_INTERVAL;
        }

        private void RequestMetadata()
        {
            float now = Time.unscaledTime;
            if (now < _nextMetadataRequestTime)
            {
                return;
            }

            CustomMessaging.SendToServer(Cmds.Request);
            _nextMetadataRequestTime = now + METADATA_REQUEST_MIN_INTERVAL;
        }

        private void ReportPing()
        {
            try
            {
                int rtt = -1;
                var timeManager = InstanceFinder.TimeManager;
                if (timeManager != null)
                {
                    rtt = (int)Math.Min(timeManager.RoundTripTime, 9999L);
                }

                CustomMessaging.SendToServer(Cmds.PingReport, rtt.ToString());
            }
            catch
            {
            }
        }

        private void ShowPanel(bool show)
        {
            if (_visible == show)
            {
                return;
            }

            _visible = show;
            if (show)
            {
                EnsureUIBuilt();
                RefreshRows();
            }

            _panel?.SetActive(show);
        }

        private void EnsureUIBuilt()
        {
            if (_canvas != null && _panel != null)
            {
                return;
            }

            try
            {
                BuildUI();
            }
            catch (Exception ex)
            {
                LoggerInstance.Warning($"S1DS-PlayerList: UI build failed: {ex.Message}");
            }
        }

        private void BuildUI()
        {
            _font = AcquireFont();

            float panelWidth = COL_AVATAR + COL_NAME + COL_ROLE + COL_PING + (COLUMN_SPACING * 3f) + 26f;

            _canvas = new GameObject("PLMod_Canvas");
            UnityEngine.Object.DontDestroyOnLoad(_canvas);
            var canvas = _canvas.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 60;

            var scaler = _canvas.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 1f;

            _canvas.AddComponent<GraphicRaycaster>();

            _panel = MakeGO("PLMod_Panel", _canvas.transform);
            var panelRt = _panel.GetComponent<RectTransform>();
            panelRt.anchorMin = panelRt.anchorMax = panelRt.pivot = new Vector2(1f, 1f);
            panelRt.sizeDelta = new Vector2(panelWidth, 0f);
            panelRt.anchoredPosition = new Vector2(-10f, -10f);
            _panel.AddComponent<Image>().color = C_PANEL;

            var fitter = _panel.AddComponent<ContentSizeFitter>();
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            var vlg = _panel.AddComponent<VerticalLayoutGroup>();
            vlg.padding = new RectOffset(8, 8, 8, 8);
            vlg.spacing = 2f;
            vlg.childControlHeight = false;
            vlg.childControlWidth = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;

            var titleGo = MakeGO("PLMod_Title", _panel.transform);
            titleGo.GetComponent<RectTransform>().sizeDelta = new Vector2(0f, 26f);
            _headerText = titleGo.AddComponent<Text>();
            _headerText.text = "Players";
            _headerText.color = C_HEADER;
            _headerText.fontSize = 15;
            _headerText.fontStyle = FontStyle.Bold;
            _headerText.alignment = TextAnchor.MiddleCenter;
            _headerText.font = _font;

            AddColumnHeaderRow(_panel.transform);

            var sep = MakeGO("PLMod_Sep", _panel.transform);
            sep.GetComponent<RectTransform>().sizeDelta = new Vector2(0f, 1f);
            sep.AddComponent<Image>().color = C_SEP;

            var rowsGo = MakeGO("PLMod_Rows", _panel.transform);
            _rowContainer = rowsGo.transform;

            var rowFitter = rowsGo.AddComponent<ContentSizeFitter>();
            rowFitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            var rowVlg = rowsGo.AddComponent<VerticalLayoutGroup>();
            rowVlg.spacing = 1f;
            rowVlg.childControlHeight = false;
            rowVlg.childControlWidth = true;
            rowVlg.childForceExpandWidth = true;
            rowVlg.childForceExpandHeight = false;

            _panel.SetActive(false);
        }

        private void AddColumnHeaderRow(Transform parent)
        {
            var go = MakeGO("PLMod_ColHdr", parent);
            go.GetComponent<RectTransform>().sizeDelta = new Vector2(0f, 16f);

            var hlg = go.AddComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(4, 4, 0, 0);
            hlg.spacing = COLUMN_SPACING;
            hlg.childControlHeight = true;
            hlg.childControlWidth = false;
            hlg.childForceExpandHeight = true;
            hlg.childForceExpandWidth = false;

            AddHeaderCell(go.transform, string.Empty, COL_AVATAR, TextAnchor.MiddleCenter);
            AddHeaderCell(go.transform, "NAME", COL_NAME, TextAnchor.MiddleLeft);
            AddHeaderCell(go.transform, "ROLE", COL_ROLE, TextAnchor.MiddleCenter);
            AddHeaderCell(go.transform, "PING", COL_PING, TextAnchor.MiddleRight);
        }

        private void AddHeaderCell(Transform parent, string label, float width, TextAnchor anchor)
        {
            var go = MakeGO($"CH_{label}", parent);
            go.GetComponent<RectTransform>().sizeDelta = new Vector2(width, 0f);
            var text = go.AddComponent<Text>();
            text.text = label;
            text.color = C_COL_HDR;
            text.fontSize = 9;
            text.fontStyle = FontStyle.Bold;
            text.alignment = anchor;
            text.font = _font;
        }

        private RowData CreateRow(int index)
        {
            var rowGo = MakeGO($"PLMod_Row{index}", _rowContainer);
            rowGo.GetComponent<RectTransform>().sizeDelta = new Vector2(0f, ROW_H);
            rowGo.AddComponent<Image>().color = index % 2 == 0 ? C_ROW_EVEN : C_ROW_ODD;

            var hlg = rowGo.AddComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(4, 4, 1, 1);
            hlg.spacing = COLUMN_SPACING;
            hlg.childControlHeight = true;
            hlg.childControlWidth = false;
            hlg.childForceExpandHeight = true;
            hlg.childForceExpandWidth = false;

            RawImage avatarImage = AddAvatarCell(rowGo.transform);
            Text nameText = AddCell(rowGo.transform, "Name", COL_NAME, 11, TextAnchor.MiddleLeft);
            Text roleText = AddCell(rowGo.transform, "Role", COL_ROLE, 10, TextAnchor.MiddleCenter, FontStyle.Bold);
            Text pingText = AddCell(rowGo.transform, "Ping", COL_PING, 11, TextAnchor.MiddleRight);

            return new RowData
            {
                Root = rowGo,
                AvatarImage = avatarImage,
                NameText = nameText,
                RoleText = roleText,
                PingText = pingText
            };
        }

        private RawImage AddAvatarCell(Transform parent)
        {
            var holder = MakeGO("Avatar", parent);
            holder.GetComponent<RectTransform>().sizeDelta = new Vector2(COL_AVATAR, 0f);
            holder.AddComponent<Image>().color = C_AVATAR_BG;

            var imageGo = MakeGO("AvatarImage", holder.transform);
            var imageRt = imageGo.GetComponent<RectTransform>();
            imageRt.anchorMin = new Vector2(0.5f, 0.5f);
            imageRt.anchorMax = new Vector2(0.5f, 0.5f);
            imageRt.pivot = new Vector2(0.5f, 0.5f);
            imageRt.sizeDelta = new Vector2(16f, 16f);
            imageRt.anchoredPosition = Vector2.zero;

            var avatarImage = imageGo.AddComponent<RawImage>();
            avatarImage.color = Color.white;
            avatarImage.texture = Texture2D.grayTexture;
            return avatarImage;
        }

        private Text AddCell(Transform parent, string name, float width, int fontSize, TextAnchor anchor, FontStyle style = FontStyle.Normal)
        {
            var go = MakeGO(name, parent);
            go.GetComponent<RectTransform>().sizeDelta = new Vector2(width, 0f);
            var text = go.AddComponent<Text>();
            text.fontSize = fontSize;
            text.fontStyle = style;
            text.alignment = anchor;
            text.font = _font;
            return text;
        }

        private void RefreshRows()
        {
            if (_panel == null)
            {
                return;
            }

            List<LocalPlayerEntry> sortedPlayers = BuildVisiblePlayers()
                .OrderBy(player => RolePriority(player.Role))
                .ThenBy(player => player.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            _headerText.text = $"Players - {sortedPlayers.Count}";

            while (_rows.Count < sortedPlayers.Count)
            {
                _rows.Add(CreateRow(_rows.Count));
            }

            for (int i = 0; i < _rows.Count; i++)
            {
                bool active = i < sortedPlayers.Count;
                _rows[i].Root.SetActive(active);
                if (!active)
                {
                    continue;
                }

                LocalPlayerEntry entry = sortedPlayers[i];
                Color roleColor = RoleColor(entry.Role);

                BindAvatar(_rows[i], entry.SteamId);
                _rows[i].NameText.text = entry.Name;
                _rows[i].NameText.color = roleColor;
                _rows[i].RoleText.text = entry.Role;
                _rows[i].RoleText.color = roleColor;

                if (entry.PingMs < 0)
                {
                    _rows[i].PingText.text = "---";
                    _rows[i].PingText.color = C_PING_UNK;
                }
                else
                {
                    _rows[i].PingText.text = $"{entry.PingMs}ms";
                    _rows[i].PingText.color = entry.PingMs < 70 ? C_PING_GOOD
                        : entry.PingMs < 150 ? C_PING_OK
                        : C_PING_BAD;
                }
            }
        }

        private IEnumerable<LocalPlayerEntry> BuildVisiblePlayers()
        {
            foreach (Player player in Player.PlayerList)
            {
                if (!ShouldRenderPlayer(player))
                {
                    continue;
                }

                string steamId = GetRenderableSteamId(player);
                PlayerEntry metadata = null;
                if (!string.IsNullOrWhiteSpace(steamId))
                {
                    _metadataBySteamId.TryGetValue(steamId, out metadata);
                }

                yield return new LocalPlayerEntry
                {
                    SteamId = steamId,
                    Name = string.IsNullOrWhiteSpace(player.PlayerName) ? "Unknown" : player.PlayerName,
                    Role = metadata?.Role ?? "Player",
                    PingMs = metadata?.PingMs ?? -1
                };
            }
        }

        private static bool ShouldRenderPlayer(Player player)
        {
            if (player == null)
            {
                return false;
            }

            try
            {
                if (player.gameObject != null && player.gameObject.name == Constants.GhostHostObjectName)
                {
                    return false;
                }

                var networkObject = player.GetComponent<NetworkObject>();
                if (networkObject?.Owner != null && networkObject.Owner.ClientId == 0 && !networkObject.IsOwner)
                {
                    return false;
                }
            }
            catch
            {
            }

            return true;
        }

        private static string GetRenderableSteamId(Player player)
        {
            string steamId = PlayerResolver.GetSteamId(player);
            return PlayerResolver.IsValidSteamId(steamId) ? steamId : string.Empty;
        }

        private void BindAvatar(RowData row, string steamId)
        {
            if (row.AvatarImage == null)
            {
                return;
            }

            row.AvatarImage.texture = Texture2D.grayTexture;
            if (string.IsNullOrWhiteSpace(steamId))
            {
                return;
            }

            try
            {
                Texture2D avatarTexture = S1DS.Client.Avatars.GetSteamAvatar(steamId);
                if (avatarTexture != null)
                {
                    row.AvatarImage.texture = avatarTexture;
                    return;
                }

                if (!_pendingAvatarRequests.Add(steamId))
                {
                    return;
                }

                string requestedSteamId = steamId;
                S1DS.Client.Avatars.RequestSteamAvatar(requestedSteamId, texture =>
                {
                    _pendingAvatarRequests.Remove(requestedSteamId);

                    if (texture == null || !_visible)
                    {
                        return;
                    }

                    RefreshRows();
                });
            }
            catch (Exception ex)
            {
                _pendingAvatarRequests.Remove(steamId);
                LoggerInstance.Warning($"S1DS-PlayerList: avatar lookup failed for {steamId}: {ex.Message}");
            }
        }

        private void LoadSettings()
        {
            string path = Path.Combine(MelonEnvironment.UserDataDirectory, "S1DS-PlayerList.json");
            try
            {
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path);
                    _settings = JsonConvert.DeserializeObject<PlayerListSettings>(json) ?? new PlayerListSettings();
                }
                else
                {
                    _settings = new PlayerListSettings();
                    File.WriteAllText(path, JsonConvert.SerializeObject(_settings, Formatting.Indented));
                    LoggerInstance.Msg($"S1DS-PlayerList: created default settings at {path}");
                }
            }
            catch (Exception ex)
            {
                LoggerInstance.Warning($"S1DS-PlayerList: failed to load settings, using defaults: {ex.Message}");
                _settings = new PlayerListSettings();
            }

            _toggleKey = ParseKeyCode(_settings.ToggleKey, KeyCode.F8);
            LoggerInstance.Msg($"S1DS-PlayerList: toggle key -> {_toggleKey}");
        }

        private KeyCode ParseKeyCode(string value, KeyCode fallback)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return fallback;
            }

            if (Enum.TryParse(value, true, out KeyCode result))
            {
                return result;
            }

            LoggerInstance.Warning($"S1DS-PlayerList: unknown key name '{value}', defaulting to {fallback}");
            return fallback;
        }

        private static int RolePriority(string role)
        {
            if (role == "Operator")
            {
                return 0;
            }

            if (role == "Admin")
            {
                return 1;
            }

            return 2;
        }

        private static Color RoleColor(string role)
        {
            if (role == "Operator")
            {
                return C_OP;
            }

            if (role == "Admin")
            {
                return C_ADMIN;
            }

            return C_PLAYER;
        }

        private static Font AcquireFont()
        {
            Font[] fonts = Resources.FindObjectsOfTypeAll<Font>();
            if (fonts != null && fonts.Length > 0)
            {
                return fonts[0];
            }

            Font builtin = Resources.GetBuiltinResource<Font>("Arial.ttf");
            if (builtin != null)
            {
                return builtin;
            }

            return Font.CreateDynamicFontFromOSFont("Arial", 12);
        }

        private static GameObject MakeGO(string name, Transform parent)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.AddComponent<RectTransform>();
            return go;
        }
    }
}
