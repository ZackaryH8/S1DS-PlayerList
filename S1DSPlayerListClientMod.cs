using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DedicatedServerMod.API;
using DedicatedServerMod.Client.Managers;
using DedicatedServerMod.Shared.Networking;
using FishNet;
using MelonLoader;
using MelonLoader.Utils;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.UI;

[assembly: MelonInfo(typeof(S1DSMod.PlayerList.S1DSPlayerListClientMod), "S1DS-PlayerList", "1.0.0", "ZackaryH8")]
[assembly: MelonGame("TVGS", "Schedule I")]

namespace S1DSMod.PlayerList
{
    // ── Shared payload types (mirror of server-side definitions) ─────────────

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

    // ── Settings (UserData/S1DS-PlayerList.json) ──────────────────────────────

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

    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Client-side player list mod.
    ///
    /// Hold <b>F8</b> to show the player list overlay while connected to a
    /// dedicated server; the panel closes when the key is released.
    /// Players are ordered Operator → Admin → Player; each
    /// player's name and role badge are tinted by their permission rank.
    ///
    /// Pings are measured client-to-server: FishNet's <c>TimeManager.RoundTripTime</c>
    /// is reported to the server every few seconds so the server can include the
    /// values in its broadcasts.
    /// </summary>
    public sealed class S1DSPlayerListClientMod : ClientMelonModBase
    {
        // ── Config ───────────────────────────────────────────────────────────

        private const float PING_REPORT_INTERVAL = 3f;   // seconds between RTT reports
        private const float LIST_REFRESH_INTERVAL = 2f;  // seconds between on-demand refreshes while panel is open

        // Column widths (pixels at reference 1920×1080)
        private const float COL_AVATAR = 22f;
        private const float COL_NAME = 185f;
        private const float COL_ROLE = 80f;
        private const float COL_PING = 56f;
        private const float ROW_H = 20f;

        // ── Colours ──────────────────────────────────────────────────────────

        private static readonly Color C_PANEL = new Color(0.07f, 0.08f, 0.11f, 0.93f);
        private static readonly Color C_HEADER = new Color(0.10f, 0.65f, 1.00f, 1.00f);
        private static readonly Color C_COL_HDR = new Color(0.70f, 0.76f, 0.86f, 0.90f);
        private static readonly Color C_SEP = new Color(0.28f, 0.28f, 0.32f, 1.00f);
        private static readonly Color C_ROW_EVEN = new Color(0.10f, 0.11f, 0.14f, 0.82f);
        private static readonly Color C_ROW_ODD = new Color(0.13f, 0.14f, 0.18f, 0.82f);
        private static readonly Color C_AVATAR_BG = new Color(0.18f, 0.20f, 0.25f, 1.00f);

        // Role tints — applied to both the player name and the role badge
        private static readonly Color C_OP = new Color(0.30f, 0.85f, 1.00f, 1.00f);  // cyan
        private static readonly Color C_ADMIN = new Color(0.98f, 0.70f, 0.18f, 1.00f);  // gold
        private static readonly Color C_PLAYER = new Color(0.80f, 0.82f, 0.88f, 1.00f);  // light grey

        // Ping colour thresholds
        private static readonly Color C_PING_GOOD = new Color(0.20f, 0.90f, 0.30f, 1.00f);  // <70 ms
        private static readonly Color C_PING_OK = new Color(1.00f, 0.85f, 0.10f, 1.00f);  // 70–150 ms
        private static readonly Color C_PING_BAD = new Color(1.00f, 0.30f, 0.20f, 1.00f);  // >150 ms
        private static readonly Color C_PING_UNK = new Color(0.55f, 0.55f, 0.55f, 1.00f);  // unknown

        // ── Runtime settings ──────────────────────────────────────────────────

        private PlayerListSettings _settings = new PlayerListSettings();
        private KeyCode _toggleKey = KeyCode.F8;

        // ── State ────────────────────────────────────────────────────────────

        private bool _ready;
        private bool _visible;
        private float _pingTimer;
        private float _refreshTimer;
        private List<PlayerEntry> _players = new List<PlayerEntry>();
        private readonly HashSet<string> _pendingAvatarRequests = new HashSet<string>(StringComparer.Ordinal);

        // ── UI objects ───────────────────────────────────────────────────────

        private GameObject _canvas;
        private GameObject _panel;
        private Text _headerText;
        private Transform _rowContainer;
        private Font _font;

        private readonly List<RowData> _rows = new List<RowData>();

        private struct RowData
        {
            public GameObject Root;
            public RawImage AvatarImage;
            public Text NameText;
            public Text RoleText;
            public Text PingText;
        }

        // ── IClientMod / MelonMod callbacks ──────────────────────────────────

        public override void OnInitializeMelon()
        {
            LoadSettings();
        }

        public override void OnClientInitialize()
        {
            CustomMessaging.ClientMessageReceived += OnClientMessage;
        }

        public override void OnClientShutdown()
        {
            CustomMessaging.ClientMessageReceived -= OnClientMessage;
            _pendingAvatarRequests.Clear();
        }

        public override void OnClientPlayerReady()
        {
            _ready = true;
            _pingTimer = 0f;
            _refreshTimer = 0f;
        }

        public override void OnDisconnectedFromServer()
        {
            _ready = false;
            _players.Clear();
            _pendingAvatarRequests.Clear();
            ShowPanel(false);
        }

        /// <summary>
        /// Called every frame.  Handles toggle input, ping reporting, and periodic
        /// list refresh while the panel is open.
        /// </summary>
        public override void OnUpdate()
        {
            if (!_ready) return;

            // Show the overlay while the configured key is held; hide on release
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

            if (!_visible) return;

            // Periodic ping report
            _pingTimer -= Time.unscaledDeltaTime;
            if (_pingTimer <= 0f)
            {
                ReportPing();
                _pingTimer = PING_REPORT_INTERVAL;
            }

            // Periodic list refresh
            _refreshTimer -= Time.unscaledDeltaTime;
            if (_refreshTimer <= 0f)
            {
                CustomMessaging.SendToServer(Cmds.Request);
                _refreshTimer = LIST_REFRESH_INTERVAL;
            }
        }

        // ── Messaging ────────────────────────────────────────────────────────

        private void OnClientMessage(string cmd, string data)
        {
            if (cmd != Cmds.Data) return;

            try
            {
                var payload = JsonConvert.DeserializeObject<PlayerListPayload>(data);
                if (payload?.Players == null) return;

                _players = payload.Players;
                if (_visible) RefreshRows();
            }
            catch (Exception ex)
            {
                LoggerInstance.Warning($"S1DS-PlayerList: failed to parse player data: {ex.Message}");
            }
        }

        private void RequestFreshData()
        {
            ReportPing();
            CustomMessaging.SendToServer(Cmds.Request);
            _pingTimer = PING_REPORT_INTERVAL;
            _refreshTimer = LIST_REFRESH_INTERVAL;
        }

        private void ReportPing()
        {
            try
            {
                int rtt = -1;
                var tm = InstanceFinder.TimeManager;
                if (tm != null)
                    rtt = (int)Math.Min(tm.RoundTripTime, 9999L);

                CustomMessaging.SendToServer(Cmds.PingReport, rtt.ToString());
            }
            catch { /* non-critical — silently skip */ }
        }

        // ── Panel visibility ─────────────────────────────────────────────────

        private void ShowPanel(bool show)
        {
            if (_visible == show) return;
            _visible = show;

            if (show)
            {
                EnsureUIBuilt();
                RefreshRows();
            }

            _panel?.SetActive(show);
        }

        // ── UI construction ───────────────────────────────────────────────────

        private void EnsureUIBuilt()
        {
            if (_canvas != null && _panel != null) return;
            try { BuildUI(); }
            catch (Exception ex)
            {
                LoggerInstance.Warning($"S1DS-PlayerList: UI build failed: {ex.Message}");
            }
        }

        #region BuildUI
        private void BuildUI()
        {
            _font = AcquireFont();

            float panelWidth = COL_AVATAR + COL_NAME + COL_ROLE + COL_PING + 26f;

            // ── Canvas ───────────────────────────────────────────────────────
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

            // ── Outer panel — top-right corner ────────────────────────────────
            _panel = MakeGO("PLMod_Panel", _canvas.transform);
            var rt = _panel.GetComponent<RectTransform>();
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(1f, 1f);
            rt.sizeDelta = new Vector2(panelWidth, 0f);  // height driven by ContentSizeFitter
            rt.anchoredPosition = new Vector2(-10f, -10f);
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

            // ── Title row ─────────────────────────────────────────────────────
            var titleGo = MakeGO("PLMod_Title", _panel.transform);
            titleGo.GetComponent<RectTransform>().sizeDelta = new Vector2(0f, 26f);
            _headerText = titleGo.AddComponent<Text>();
            _headerText.text = "Players";
            _headerText.color = C_HEADER;
            _headerText.fontSize = 15;
            _headerText.fontStyle = FontStyle.Bold;
            _headerText.alignment = TextAnchor.MiddleCenter;
            _headerText.font = _font;

            // ── Column header row ─────────────────────────────────────────────
            AddColumnHeaderRow(_panel.transform);

            // ── Separator line ─────────────────────────────────────────────────
            var sep = MakeGO("PLMod_Sep", _panel.transform);
            sep.GetComponent<RectTransform>().sizeDelta = new Vector2(0f, 1f);
            sep.AddComponent<Image>().color = C_SEP;

            // ── Row container ──────────────────────────────────────────────────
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
        #endregion

        private void AddColumnHeaderRow(Transform parent)
        {
            var go = MakeGO("PLMod_ColHdr", parent);
            go.GetComponent<RectTransform>().sizeDelta = new Vector2(0f, 16f);

            var hlg = go.AddComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(4, 4, 0, 0);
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
            var t = go.AddComponent<Text>();
            t.text = label;
            t.color = C_COL_HDR;
            t.fontSize = 9;
            t.fontStyle = FontStyle.Bold;
            t.alignment = anchor;
            t.font = _font;
        }

        private RowData CreateRow(int index)
        {
            var rowGo = MakeGO($"PLMod_Row{index}", _rowContainer);
            rowGo.GetComponent<RectTransform>().sizeDelta = new Vector2(0f, ROW_H);
            rowGo.AddComponent<Image>().color = (index % 2 == 0) ? C_ROW_EVEN : C_ROW_ODD;

            var hlg = rowGo.AddComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(4, 4, 1, 1);
            hlg.childControlHeight = true;
            hlg.childControlWidth = false;
            hlg.childForceExpandHeight = true;
            hlg.childForceExpandWidth = false;

            RawImage avatarImage = AddAvatarCell(rowGo.transform);
            Text nameT = AddCell(rowGo.transform, "Name", COL_NAME, 11, TextAnchor.MiddleLeft);
            Text roleT = AddCell(rowGo.transform, "Role", COL_ROLE, 10, TextAnchor.MiddleCenter, FontStyle.Bold);
            Text pingT = AddCell(rowGo.transform, "Ping", COL_PING, 11, TextAnchor.MiddleRight);

            return new RowData { Root = rowGo, AvatarImage = avatarImage, NameText = nameT, RoleText = roleT, PingText = pingT };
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

        private Text AddCell(Transform parent, string name, float width, int fontSize,
                             TextAnchor anchor, FontStyle style = FontStyle.Normal)
        {
            var go = MakeGO(name, parent);
            go.GetComponent<RectTransform>().sizeDelta = new Vector2(width, 0f);
            var t = go.AddComponent<Text>();
            t.fontSize = fontSize;
            t.fontStyle = style;
            t.alignment = anchor;
            t.font = _font;
            return t;
        }

        // ── Row population ────────────────────────────────────────────────────

        private void RefreshRows()
        {
            if (_panel == null) return;

            // Sort: Operator first, then Admin, then Player; alphabetical within each group
            var sorted = _players
                .OrderBy(p => RolePriority(p.Role))
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            _headerText.text = $"Players — {sorted.Count}";

            // Grow row pool on demand
            while (_rows.Count < sorted.Count)
                _rows.Add(CreateRow(_rows.Count));

            for (int i = 0; i < _rows.Count; i++)
            {
                bool active = i < sorted.Count;
                _rows[i].Root.SetActive(active);
                if (!active) continue;

                var e = sorted[i];
                Color roleColor = RoleColor(e.Role);

                BindAvatar(_rows[i], e);
                _rows[i].NameText.text = e.Name;
                _rows[i].NameText.color = roleColor;   // name colour reflects rank
                _rows[i].RoleText.text = e.Role;
                _rows[i].RoleText.color = roleColor;   // badge colour reflects rank

                if (e.PingMs < 0)
                {
                    _rows[i].PingText.text = "---";
                    _rows[i].PingText.color = C_PING_UNK;
                }
                else
                {
                    _rows[i].PingText.text = $"{e.PingMs}ms";
                    _rows[i].PingText.color = e.PingMs < 70 ? C_PING_GOOD
                                            : e.PingMs < 150 ? C_PING_OK
                                            : C_PING_BAD;
                }
            }
        }

        private void BindAvatar(RowData row, PlayerEntry entry)
        {
            if (row.AvatarImage == null)
                return;

            row.AvatarImage.texture = Texture2D.grayTexture;

            if (entry == null || string.IsNullOrWhiteSpace(entry.SteamId))
                return;

            try
            {
                Texture2D avatarTexture = S1DS.Client.Avatars.GetSteamAvatar(entry.SteamId);
                if (avatarTexture != null)
                {
                    row.AvatarImage.texture = avatarTexture;
                    return;
                }

                if (!_pendingAvatarRequests.Add(entry.SteamId))
                    return;

                string requestedSteamId = entry.SteamId;
                S1DS.Client.Avatars.RequestSteamAvatar(requestedSteamId, texture =>
                {
                    _pendingAvatarRequests.Remove(requestedSteamId);

                    if (texture == null || !_visible)
                        return;

                    RefreshRows();
                });
            }
            catch (Exception ex)
            {
                _pendingAvatarRequests.Remove(entry.SteamId);
                LoggerInstance.Warning($"S1DS-PlayerList: avatar lookup failed for {entry.SteamId}: {ex.Message}");
            }
        }

        // ── Settings loading ──────────────────────────────────────────────────

        private void LoadSettings()
        {
            string path = Path.Combine(MelonEnvironment.UserDataDirectory, "S1DS-PlayerList.json");
            try
            {
                if (File.Exists(path))
                {
                    var json = File.ReadAllText(path);
                    _settings = JsonConvert.DeserializeObject<PlayerListSettings>(json) ?? new PlayerListSettings();
                }
                else
                {
                    _settings = new PlayerListSettings();
                    File.WriteAllText(path, JsonConvert.SerializeObject(_settings, Newtonsoft.Json.Formatting.Indented));
                    LoggerInstance.Msg($"S1DS-PlayerList: created default settings at {path}");
                }
            }
            catch (Exception ex)
            {
                LoggerInstance.Warning($"S1DS-PlayerList: failed to load settings, using defaults: {ex.Message}");
                _settings = new PlayerListSettings();
            }

            _toggleKey = ParseKeyCode(_settings.ToggleKey, KeyCode.F8);
            LoggerInstance.Msg($"S1DS-PlayerList: toggle key → {_toggleKey}");
        }

        private KeyCode ParseKeyCode(string value, KeyCode fallback)
        {
            if (string.IsNullOrWhiteSpace(value)) return fallback;
            if (Enum.TryParse<KeyCode>(value, ignoreCase: true, out var result)) return result;
            LoggerInstance.Warning($"S1DS-PlayerList: unknown key name '{value}', defaulting to {fallback}");
            return fallback;
        }

        // ── Static helpers ────────────────────────────────────────────────────

        private static int RolePriority(string role)
        {
            if (role == "Operator") return 0;
            if (role == "Admin") return 1;
            return 2;
        }

        private static Color RoleColor(string role)
        {
            if (role == "Operator") return C_OP;
            if (role == "Admin") return C_ADMIN;
            return C_PLAYER;
        }

        /// <summary>
        /// Finds a usable font: first scans loaded scene objects, then falls back to
        /// Unity's built-in Arial, then asks the OS.
        /// </summary>
        private static Font AcquireFont()
        {
            var fonts = Resources.FindObjectsOfTypeAll<Font>();
            if (fonts != null && fonts.Length > 0) return fonts[0];

            var builtin = Resources.GetBuiltinResource<Font>("Arial.ttf");
            if (builtin != null) return builtin;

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
