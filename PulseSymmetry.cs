using System;
using System.Collections.Generic;
using System.Globalization;
using Facepunch;
using Newtonsoft.Json;
using Oxide.Core;
using Oxide.Core.Plugins;
using Rust;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Pulse Symmetry", "PulseRust", "1.0.0")]
    [Description("Copies building blocks and deployables around a centre point in a 2, 3, 4 or 6 sided symmetry pattern.")]
    public class PulseSymmetry : RustPlugin
    {
        #region Fields

        [PluginReference]
        private Plugin CustomVitalsLib, NoEscape;

        public static class LangKeys
        {
            public static readonly string BlockedCombat = "BlockedCombat";
            public static readonly string BlockedRaid = "BlockedRaid";
            public static readonly string CentreMoved = "CentreMoved";
            public static readonly string CopiesSkipped = "CopiesSkipped";
            public static readonly string Disabled = "Disabled";
            public static readonly string Enabled = "Enabled";
            public static readonly string EntKillMirrored = "EntKillMirrored";
            public static readonly string EntKillOff = "EntKillOff";
            public static readonly string EntKillOn = "EntKillOn";
            public static readonly string InvalidSides = "InvalidSides";
            public static readonly string NoCentre = "NoCentre";
            public static readonly string NoPermission = "NoPermission";
            public static readonly string NotActive = "NotActive";
            public static readonly string NotEnoughResources = "NotEnoughResources";
            public static readonly string ReasonFailed = "ReasonFailed";
            public static readonly string ReasonOccupied = "ReasonOccupied";
            public static readonly string ReasonPlugin = "ReasonPlugin";
            public static readonly string ReasonPrivilege = "ReasonPrivilege";
            public static readonly string ReasonSupport = "ReasonSupport";
            public static readonly string SidesChanged = "SidesChanged";
            public static readonly string StoppedCombatBlock = "StoppedCombatBlock";
            public static readonly string StoppedRaidBlock = "StoppedRaidBlock";
            public static readonly string TooFar = "TooFar";
            public static readonly string Usage = "Usage";
            public static readonly string UsageEntKillOff = "UsageEntKillOff";
            public static readonly string UsageEntKillOn = "UsageEntKillOn";
            public static readonly string UsageShortcut = "UsageShortcut";
            public static readonly string VitalSides = "VitalSides";
            public static readonly string VitalTitle = "VitalTitle";
        }

        public static class Permissions
        {
            public static readonly string Use = "pulsesymmetry.use";
        }

        private const string DefaultCommand = "buildset";
        private const string DefaultPlaceEffect = "assets/bundled/prefabs/fx/build/frame_place.prefab";

        // Layers hit when setting the centre, when looking for what a deployable stands on, and when checking a spot is free.
        private static readonly int CentreMask = Layers.Mask.Construction | Layers.Mask.Deployed | Layers.Mask.Terrain | Layers.Mask.World;
        private static readonly int SupportMask = Layers.Mask.Construction | Layers.Mask.Deployed | Layers.Mask.Terrain | Layers.Mask.World;
        private static readonly int OccupiedMask = Layers.Mask.Construction | Layers.Mask.Deployed;

        private const float SupportProbe = 6f;          // how far below a deployable we look for what it stands on
        private const float SupportTolerance = 0.5f;    // a deployable copy may stand this much higher above its support than the original
        private const float FoundationTolerance = 0.5f; // a foundation copy may sit this much higher above the terrain than the original
        private const float BlockOverlap = 0.6f;        // a building block of the same kind whose middle is closer than this is in the way
        private const float DeployableOverlap = 0.5f;   // a deployable whose middle is closer than this is in the way
        private const float MarkerDuration = 10f;
        private const float EntKillReach = 100f;        // how far the look check for ent kill reaches
        private const float EntKillMatch = 0.5f;        // a piece this close to a turned position counts as the matching copy
        private static readonly int EntKillMask = Layers.Mask.Construction | Layers.Mask.Deployed | Layers.Mask.Terrain | Layers.Mask.World;

        // Typed as "ent kill" in the F1 console; the server runs it as "entity.svent kill" (older builds: "ent").
        private static readonly HashSet<string> EntCommandNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ent", "svent" };

        private readonly Dictionary<ulong, Session> _sessions = new Dictionary<ulong, Session>();

        // Deployable prefab ID -> the item that places it (what a copy costs).
        private readonly Dictionary<uint, ItemDefinition> _deployItems = new Dictionary<uint, ItemDefinition>();

        private HashSet<string> _excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Pattern shortcut command (lower case) -> the number of sides it switches to.
        private readonly Dictionary<string, int> _sideCommands = new Dictionary<string, int>();

        // Players who turned ent kill mirroring off with /buildentoff (kept until the plugin reloads).
        private readonly HashSet<ulong> _entKillOff = new HashSet<ulong>();

        // The ent kill being run right now: who ran it, what they are looking at, and where that was when it died.
        private BasePlayer _entKiller;
        private BaseEntity _entTarget;
        private bool _entTargetKilled;
        private uint _entTargetPrefab;
        private Vector3 _entTargetPosition;
        private string _mainCommand = DefaultCommand;
        private bool _placingCopies;
        private bool _serverReady;
        private bool _vitalsReady;

        /// <summary>
        /// A player's active symmetry: where the centre is and how many sides the pattern has.
        /// </summary>
        private class Session
        {
            public Vector3 Centre;
            public int Sides;
            public string VitalId;
        }

        #endregion

        #region Configuration

        private Configuration _config;

        private class Configuration
        {
            // The first entry is the main command and any others are aliases. Blanks and duplicates are ignored.
            [JsonProperty("Commands", ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<string> Commands = new List<string> { DefaultCommand };

            // Shortcuts that switch straight to a pattern, e.g. /build4. When symmetry is off they also set the centre.
            [JsonProperty("Pattern Commands (command: sides)", ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public Dictionary<string, int> SideCommands = new Dictionary<string, int> { ["build4"] = 4, ["build6"] = 6 };

            [JsonProperty("Allowed Sides", ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<int> AllowedSides = new List<int> { 2, 3, 4, 6 };

            [JsonProperty("Default Sides")]
            public int DefaultSides = 6;

            [JsonProperty("Max Distance To Set The Centre (metres)")]
            public float MaxSetDistance = 30f;

            [JsonProperty("Max Distance From The Centre (metres, 0 = no limit)")]
            public float MaxDistance = 80f;

            [JsonProperty("Copy Building Blocks")]
            public bool CopyBlocks = true;

            [JsonProperty("Copy Deployables")]
            public bool CopyDeployables = true;

            [JsonProperty("Charge For Copies")]
            public bool ChargeForCopies = true;

            // An admin's ent kill also removes the matching pieces on the other sides, unless they use the off command.
            [JsonProperty("Mirror Ent Kill")]
            public bool MirrorEntKill = true;

            [JsonProperty("Ent Kill Off Command")]
            public string EntKillOffCommand = "buildentoff";

            [JsonProperty("Ent Kill On Command")]
            public string EntKillOnCommand = "buildenton";

            [JsonProperty("Debug Ent Kill (logs each step to the server console)")]
            public bool DebugEntKill = false;

            [JsonProperty("Run OnEntityBuilt For Copies (lets limit plugins count them)")]
            public bool RunBuiltHook = true;

            // Tool cupboards, sleeping bags and anything attached to another entity are never copied, whatever this says.
            [JsonProperty("Never Copy (short prefab names)", ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<string> ExcludedPrefabs = new List<string>
            {
                "autoturret_deployed",
                "flameturret.deployed",
                "guntrap.deployed",
                "sam_site_turret_deployed"
            };

            [JsonProperty("Stop On Raid Block")]
            public bool StopOnRaidBlock = true;

            [JsonProperty("Stop On Combat Block")]
            public bool StopOnCombatBlock = true;

            [JsonProperty("Show Centre Marker To Admins")]
            public bool ShowMarker = true;

            [JsonProperty("Vital")]
            public VitalSettings Vital = new VitalSettings();
        }

        private class VitalSettings
        {
            [JsonProperty("Icon URL (empty = no vital)")]
            public string IconUrl = string.Empty;

            [JsonProperty("Background Color")]
            public string Background = "#2F4A12E6";

            [JsonProperty("Icon Color")]
            public string Icon = "#91F527FF";

            [JsonProperty("Text Color")]
            public string Text = "#91F527FF";
        }

        protected override void LoadDefaultConfig() => _config = new Configuration();

        protected override void LoadConfig()
        {
            base.LoadConfig();

            try
            {
                _config = Config.ReadObject<Configuration>();

                if (_config == null)
                {
                    throw new JsonException();
                }
            }
            catch
            {
                // The broken file is left alone, so nothing the admin wrote is lost.
                PrintError($"Configuration file {Name}.json is invalid; using the default settings until it is fixed");
                _config = new Configuration();
                ValidateConfig();
                return;
            }

            ValidateConfig();
            SaveConfig();
        }

        protected override void SaveConfig() => Config.WriteObject(_config, true);

        private void ValidateConfig()
        {
            if (_config.Commands == null || _config.Commands.Count == 0)
            {
                _config.Commands = new List<string> { DefaultCommand };
            }

            List<int> sides = new List<int>();

            if (_config.AllowedSides != null)
            {
                foreach (int value in _config.AllowedSides)
                {
                    if (value >= 2 && value <= 12 && !sides.Contains(value))
                    {
                        sides.Add(value);
                    }
                }
            }

            if (sides.Count == 0)
            {
                sides.AddRange(new[] { 2, 3, 4, 6 });
            }

            sides.Sort();
            _config.AllowedSides = sides;

            if (!sides.Contains(_config.DefaultSides))
            {
                _config.DefaultSides = sides.Contains(6) ? 6 : sides[sides.Count - 1];
            }

            if (string.IsNullOrWhiteSpace(_config.EntKillOffCommand))
            {
                _config.EntKillOffCommand = "buildentoff";
            }

            if (string.IsNullOrWhiteSpace(_config.EntKillOnCommand))
            {
                _config.EntKillOnCommand = "buildenton";
            }

            if (_config.SideCommands == null)
            {
                _config.SideCommands = new Dictionary<string, int> { ["build4"] = 4, ["build6"] = 6 };
            }

            if (_config.ExcludedPrefabs == null)
            {
                _config.ExcludedPrefabs = new List<string>();
            }

            if (_config.Vital == null)
            {
                _config.Vital = new VitalSettings();
            }

            _excluded = new HashSet<string>(_config.ExcludedPrefabs, StringComparer.OrdinalIgnoreCase);
        }

        #endregion

        #region Lang

        protected override void LoadDefaultMessages()
        {
            lang.RegisterMessages(new Dictionary<string, string>
            {
                { LangKeys.BlockedCombat, "<color=#E3E3E3>Cannot use Symmetry (</color><color=#FFFF4F>Combat Blocked</color><color=#E3E3E3>)</color>" },
                { LangKeys.BlockedRaid, "<color=#E3E3E3>Cannot use Symmetry (</color><color=#F44350>Raid Blocked</color><color=#E3E3E3>)</color>" },
                { LangKeys.CentreMoved, "<color=#E3E3E3>Symmetry centre moved (</color><color=#91F527>{0}</color> <color=#E3E3E3>Sided)</color>" },
                { LangKeys.CopiesSkipped, "<color=#91F527>{0}</color> <color=#E3E3E3>symmetry copies skipped ({1})</color>" },
                { LangKeys.Disabled, "<color=#E3E3E3>You have</color> <color=#F44350>Disabled</color> <color=#E3E3E3>Symmetry</color>" },
                { LangKeys.Enabled, "<color=#E3E3E3>You have</color> <color=#91F527>Enabled</color> <color=#E3E3E3>Symmetry (</color><color=#91F527>{0}</color> <color=#E3E3E3>Sided)</color>" },
                { LangKeys.EntKillMirrored, "<color=#91F527>{0}</color> <color=#E3E3E3>symmetry copies removed</color>" },
                { LangKeys.EntKillOff, "<color=#E3E3E3>You have</color> <color=#F44350>Disabled</color> <color=#E3E3E3>symmetry ent kill</color>" },
                { LangKeys.EntKillOn, "<color=#E3E3E3>You have</color> <color=#91F527>Enabled</color> <color=#E3E3E3>symmetry ent kill</color>" },
                { LangKeys.InvalidSides, "<color=#E3E3E3>Invalid sides (Use</color> <color=#91F527>{0}</color><color=#E3E3E3>)</color>" },
                { LangKeys.NoCentre, "<color=#E3E3E3>Cannot set centre (Nothing In Reach Where You Are Looking)</color>" },
                { LangKeys.NoPermission, "<color=#E3E3E3>Cannot use Symmetry (No Permission)</color>" },
                { LangKeys.NotActive, "<color=#E3E3E3>Symmetry is not on</color>" },
                { LangKeys.NotEnoughResources, "<color=#E3E3E3>Symmetry copies stopped (Not Enough Resources)</color>" },
                { LangKeys.ReasonFailed, "Removed While Placing" },
                { LangKeys.ReasonOccupied, "Spot Already Taken" },
                { LangKeys.ReasonPlugin, "Blocked By Another Plugin" },
                { LangKeys.ReasonPrivilege, "No Building Privilege" },
                { LangKeys.ReasonSupport, "Nothing Underneath" },
                { LangKeys.SidesChanged, "<color=#E3E3E3>Symmetry changed to</color> <color=#91F527>{0}</color> <color=#E3E3E3>Sided</color>" },
                { LangKeys.StoppedCombatBlock, "<color=#E3E3E3>You have</color> <color=#F44350>Disabled</color> <color=#E3E3E3>Symmetry (</color><color=#FFFF4F>Combat Blocked</color><color=#E3E3E3>)</color>" },
                { LangKeys.StoppedRaidBlock, "<color=#E3E3E3>You have</color> <color=#F44350>Disabled</color> <color=#E3E3E3>Symmetry (</color><color=#F44350>Raid Blocked</color><color=#E3E3E3>)</color>" },
                { LangKeys.TooFar, "<color=#E3E3E3>No symmetry copies (Over</color> <color=#91F527>{0}</color><color=#E3E3E3>m From The Centre)</color>" },
                { LangKeys.Usage, "<color=#91F527><size=16>SYMMETRY</size></color>\n\n<color=#91F527>/{0} -</color> <color=#E3E3E3>Set the centre on what you are looking at</color>\n<color=#91F527>/{0} <sides> -</color> <color=#E3E3E3>Change the sides (</color><color=#91F527>{1}</color><color=#E3E3E3>)</color>\n<color=#91F527>/{0} off -</color> <color=#E3E3E3>Turn symmetry off</color>" },
                { LangKeys.UsageEntKillOff, "<color=#91F527>/{0} -</color> <color=#E3E3E3>Stop ent kill removing the copies</color>" },
                { LangKeys.UsageEntKillOn, "<color=#91F527>/{0} -</color> <color=#E3E3E3>Make ent kill remove the copies again</color>" },
                { LangKeys.UsageShortcut, "<color=#91F527>/{0} -</color> <color=#E3E3E3>Switch to</color> <color=#91F527>{1}</color> <color=#E3E3E3>sided</color>" },
                { LangKeys.VitalSides, "{0} SIDED" },
                { LangKeys.VitalTitle, "SYMMETRY" },
            }, this);
        }

        private string GetMsg(string key, string userId = null, params object[] args)
        {
            string message = lang.GetMessage(key, this, userId);

            if (args != null && args.Length > 0)
            {
                return string.Format(CultureInfo.InvariantCulture, message, args);
            }

            return message;
        }

        private void SendMsg(BasePlayer player, string key, params object[] args)
        {
            if (player != null && player.IsConnected)
            {
                player.ChatMessage(GetMsg(key, player.UserIDString, args));
            }
        }

        #endregion

        #region Initialisation

        private void Init()
        {
            permission.RegisterPermission(Permissions.Use, this);

            // Only listened to while somebody has symmetry on (ent kill: only while one is being run).
            Unsubscribe(nameof(OnEntityBuilt));
            Unsubscribe(nameof(OnServerCommand));
            Unsubscribe(nameof(OnEntityKill));
        }

        private void OnServerInitialized()
        {
            RegisterCommands();
            CacheDeployables();

            if (!_config.StopOnRaidBlock)
            {
                Unsubscribe(nameof(OnRaidBlock));
            }

            if (!_config.StopOnCombatBlock)
            {
                Unsubscribe(nameof(OnCombatBlock));
            }

            _serverReady = true;
            ImportVitalIcon();
        }

        // AddChatCommand lower-cases the name and the last registration wins, so blanks and duplicates are skipped here.
        private void RegisterCommands()
        {
            HashSet<string> registered = Pool.Get<HashSet<string>>();

            try
            {
                foreach (string entry in _config.Commands)
                {
                    if (string.IsNullOrWhiteSpace(entry))
                    {
                        continue;
                    }

                    string command = entry.Trim().TrimStart('/');

                    if (command.Length == 0 || !registered.Add(command.ToLowerInvariant()))
                    {
                        continue;
                    }

                    if (registered.Count == 1)
                    {
                        _mainCommand = command;
                    }

                    cmd.AddChatCommand(command, this, nameof(CommandBuildSet));
                }

                // Every entry was blank: keep the plugin usable.
                if (registered.Count == 0)
                {
                    _mainCommand = DefaultCommand;
                    registered.Add(DefaultCommand);
                    cmd.AddChatCommand(DefaultCommand, this, nameof(CommandBuildSet));
                }

                if (_config.MirrorEntKill)
                {
                    RegisterCommand(registered, _config.EntKillOffCommand, nameof(CommandEntKillOff));
                    RegisterCommand(registered, _config.EntKillOnCommand, nameof(CommandEntKillOn));
                }

                _sideCommands.Clear();

                foreach (KeyValuePair<string, int> pair in _config.SideCommands)
                {
                    if (string.IsNullOrWhiteSpace(pair.Key))
                    {
                        continue;
                    }

                    string command = pair.Key.Trim().TrimStart('/');

                    if (!_config.AllowedSides.Contains(pair.Value))
                    {
                        PrintWarning($"Skipping the pattern command '{command}': {pair.Value} is not one of the Allowed Sides");
                        continue;
                    }

                    if (command.Length == 0 || !registered.Add(command.ToLowerInvariant()))
                    {
                        continue;
                    }

                    _sideCommands[command.ToLowerInvariant()] = pair.Value;
                    cmd.AddChatCommand(command, this, nameof(CommandSides));
                }
            }
            finally
            {
                Pool.FreeUnmanaged(ref registered);
            }
        }

        private void RegisterCommand(HashSet<string> registered, string entry, string callback)
        {
            string command = entry.Trim().TrimStart('/');

            if (command.Length > 0 && registered.Add(command.ToLowerInvariant()))
            {
                cmd.AddChatCommand(command, this, callback);
            }
        }

        // Maps each deployable prefab to the item that places it, which is what a copy of it costs.
        private void CacheDeployables()
        {
            _deployItems.Clear();

            foreach (ItemDefinition definition in ItemManager.itemList)
            {
                ItemModDeployable deployable = definition.GetComponent<ItemModDeployable>();

                if (deployable == null || deployable.entityPrefab == null || !deployable.entityPrefab.isValid)
                {
                    continue;
                }

                _deployItems.TryAdd(deployable.entityPrefab.resourceID, definition);
            }
        }

        private void Unload()
        {
            foreach (KeyValuePair<ulong, Session> pair in _sessions)
            {
                BasePlayer player = BasePlayer.FindByID(pair.Key);

                if (player != null)
                {
                    HideVital(player, pair.Value);
                }
            }

            _sessions.Clear();
        }

        #endregion

        #region Commands

        private void CommandBuildSet(BasePlayer player, string command, string[] args)
        {
            HandleBuildSet(player, args != null && args.Length > 0 ? args[0].Trim().ToLowerInvariant() : string.Empty);
        }

        // /build4, /build6 and any other pattern shortcuts: the same as /buildset 4, /buildset 6.
        private void CommandSides(BasePlayer player, string command, string[] args)
        {
            if (command != null && _sideCommands.TryGetValue(command.Trim().TrimStart('/').ToLowerInvariant(), out int sides))
            {
                HandleBuildSet(player, sides.ToString(CultureInfo.InvariantCulture));
            }
        }

        private void CommandEntKillOff(BasePlayer player, string command, string[] args) => SetEntKill(player, false);

        private void CommandEntKillOn(BasePlayer player, string command, string[] args) => SetEntKill(player, true);

        private void SetEntKill(BasePlayer player, bool on)
        {
            if (player == null)
            {
                return;
            }

            if (!permission.UserHasPermission(player.UserIDString, Permissions.Use))
            {
                SendMsg(player, LangKeys.NoPermission);
                return;
            }

            if (on)
            {
                _entKillOff.Remove(player.userID.Get());
            }
            else
            {
                _entKillOff.Add(player.userID.Get());
            }

            SendMsg(player, on ? LangKeys.EntKillOn : LangKeys.EntKillOff);
        }

        private void HandleBuildSet(BasePlayer player, string option)
        {
            if (player == null)
            {
                return;
            }

            if (!permission.UserHasPermission(player.UserIDString, Permissions.Use))
            {
                SendMsg(player, LangKeys.NoPermission);
                return;
            }

            ulong userId = player.userID.Get();
            _sessions.TryGetValue(userId, out Session session);

            switch (option)
            {
                case "off":
                case "stop":
                    if (session == null)
                    {
                        SendMsg(player, LangKeys.NotActive);
                        return;
                    }

                    StopSession(player);
                    SendMsg(player, LangKeys.Disabled);
                    return;

                case "help":
                case "?":
                    SendUsage(player);
                    return;
            }

            int sides = session?.Sides ?? _config.DefaultSides;

            if (option.Length > 0)
            {
                if (!int.TryParse(option, NumberStyles.Integer, CultureInfo.InvariantCulture, out sides) || !_config.AllowedSides.Contains(sides))
                {
                    SendMsg(player, LangKeys.InvalidSides, string.Join(", ", _config.AllowedSides));
                    return;
                }

                // Already on: only the number of sides changes, the centre stays where it is.
                if (session != null)
                {
                    session.Sides = sides;
                    UpdateVital(player, session);
                    ShowMarker(player, session);
                    SendMsg(player, LangKeys.SidesChanged, sides);
                    return;
                }
            }

            string blockedKey = GetBlockedLangKey(player);

            if (blockedKey != null)
            {
                SendMsg(player, blockedKey);
                return;
            }

            if (!TryGetCentre(player, out Vector3 centre))
            {
                SendMsg(player, LangKeys.NoCentre);
                return;
            }

            bool moved = session != null;

            if (session == null)
            {
                session = new Session();
                _sessions[userId] = session;

                if (_sessions.Count == 1)
                {
                    UpdateSubscriptions();
                }
            }

            session.Centre = centre;
            session.Sides = sides;

            UpdateVital(player, session);
            ShowMarker(player, session);
            SendMsg(player, moved ? LangKeys.CentreMoved : LangKeys.Enabled, sides);
        }

        private void SendUsage(BasePlayer player)
        {
            string message = GetMsg(LangKeys.Usage, player.UserIDString, _mainCommand, string.Join(", ", _config.AllowedSides));

            foreach (KeyValuePair<string, int> pair in _sideCommands)
            {
                message += "\n" + GetMsg(LangKeys.UsageShortcut, player.UserIDString, pair.Key, pair.Value);
            }

            if (_config.MirrorEntKill)
            {
                message += "\n" + GetMsg(LangKeys.UsageEntKillOff, player.UserIDString, _config.EntKillOffCommand.Trim().TrimStart('/'));
                message += "\n" + GetMsg(LangKeys.UsageEntKillOn, player.UserIDString, _config.EntKillOnCommand.Trim().TrimStart('/'));
            }

            player.ChatMessage(message);
        }

        /// <summary>
        /// The centre is whatever the player is looking at. A building block snaps to its centre or the nearest of its sockets
        /// (corners and edge centres), so the copies line up with the building grid exactly. Any other entity (a rug or a sign
        /// put down to mark the middle, for example) gives its own middle, and the ground or the map gives the exact spot.
        /// </summary>
        private bool TryGetCentre(BasePlayer player, out Vector3 centre)
        {
            centre = Vector3.zero;

            if (!Physics.Raycast(player.eyes.HeadRay(), out RaycastHit hit, _config.MaxSetDistance, CentreMask, QueryTriggerInteraction.Ignore))
            {
                return false;
            }

            centre = hit.point;

            BaseEntity entity = hit.GetEntity();
            BuildingBlock block = entity as BuildingBlock;

            if (block == null)
            {
                if (entity != null)
                {
                    centre = entity.transform.position + entity.transform.rotation * entity.bounds.center;
                }

                return true;
            }

            Construction construction = block.blockDefinition ?? PrefabAttribute.server.Find<Construction>(block.prefabID);

            Vector3 best = block.transform.position;
            float bestDistance = DistanceXZ(best, hit.point);

            if (construction != null && construction.allSockets != null)
            {
                foreach (Socket_Base socket in construction.allSockets)
                {
                    if (socket == null)
                    {
                        continue;
                    }

                    Vector3 point = block.transform.TransformPoint(socket.position);
                    float distance = DistanceXZ(point, hit.point);

                    if (distance < bestDistance)
                    {
                        best = point;
                        bestDistance = distance;
                    }
                }
            }

            centre = best;
            return true;
        }

        // Admins can see debug drawings, so they get a marker on the centre.
        private void ShowMarker(BasePlayer player, Session session)
        {
            if (!_config.ShowMarker || !player.IsAdmin)
            {
                return;
            }

            player.SendConsoleCommand("ddraw.sphere", MarkerDuration, Color.green, session.Centre, 0.25f);
            player.SendConsoleCommand("ddraw.line", MarkerDuration, Color.green, session.Centre, session.Centre + Vector3.up * 4f);
        }

        #endregion

        #region Hooks

        private void OnEntityBuilt(Planner planner, GameObject go)
        {
            // A copy being announced to other plugins.
            if (_placingCopies)
            {
                return;
            }

            BasePlayer player = planner?.GetOwnerPlayer();

            if (player == null || !_sessions.TryGetValue(player.userID.Get(), out Session session))
            {
                return;
            }

            BaseEntity source = go == null ? null : go.ToBaseEntity();

            if (source == null || !CanCopy(source))
            {
                return;
            }

            // By the next frame the placement is finished, and a block with no support has already been removed.
            NextTick(() =>
            {
                if (player == null || !player.IsConnected || source == null || source.IsDestroyed)
                {
                    return;
                }

                if (!_sessions.TryGetValue(player.userID.Get(), out Session current) || current != session)
                {
                    return;
                }

                CopyAround(player, planner, session, source);
            });
        }

        // "ent kill" from the F1 console. The game kills what the admin is looking at; this notes what that is,
        // and if exactly that entity dies, the matching pieces on the other sides are removed the next frame.
        private object OnServerCommand(ConsoleSystem.Arg arg)
        {
            if (arg?.cmd == null)
            {
                return null;
            }

            if (_config.DebugEntKill && arg.cmd.Name.IndexOf("ent", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                DebugLog($"command '{arg.cmd.FullName}' args '{arg.FullString}' from {arg.Player()?.displayName ?? "server"}");
            }

            if (!EntCommandNames.Contains(arg.cmd.Name) || !string.Equals(arg.GetString(0), "kill", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            BasePlayer player = arg.Player();

            if (player == null)
            {
                return null;
            }

            if (_entKillOff.Contains(player.userID.Get()) || !_sessions.ContainsKey(player.userID.Get()))
            {
                DebugLog($"{player.displayName}: not mirrored (symmetry is off, or /{_config.EntKillOffCommand} is on)");
                return null;
            }

            if (!Physics.Raycast(player.eyes.HeadRay(), out RaycastHit hit, EntKillReach, EntKillMask, QueryTriggerInteraction.Ignore))
            {
                DebugLog($"{player.displayName}: not mirrored (not looking at anything within {EntKillReach}m)");
                return null;
            }

            BaseEntity target = hit.GetEntity();

            // Only what symmetry builds: building blocks and deployables.
            if (target == null || !(target is BuildingBlock || _deployItems.ContainsKey(target.prefabID)))
            {
                DebugLog($"{player.displayName}: not mirrored (looking at {(target == null ? "no entity" : target.ShortPrefabName)}, not a building block or deployable)");
                return null;
            }

            DebugLog($"{player.displayName}: watching {target.ShortPrefabName} at {target.transform.position}");

            _entKiller = player;
            _entTarget = target;
            _entTargetKilled = false;

            Subscribe(nameof(OnEntityKill));
            NextTick(FinishEntKill);
            return null;
        }

        private void OnEntityKill(BaseNetworkable networkable)
        {
            // Anything else dying in the meantime is ignored.
            if (_entTarget == null || _entTargetKilled || !ReferenceEquals(networkable, _entTarget))
            {
                return;
            }

            _entTargetKilled = true;
            _entTargetPrefab = _entTarget.prefabID;
            _entTargetPosition = _entTarget.transform.position;
            DebugLog($"{_entTarget.ShortPrefabName} was killed");
        }

        private void FinishEntKill()
        {
            Unsubscribe(nameof(OnEntityKill));

            BasePlayer player = _entKiller;
            bool killed = _entTargetKilled;

            _entKiller = null;
            _entTarget = null;
            _entTargetKilled = false;

            if (!killed)
            {
                DebugLog("the watched entity was not killed by the command, so nothing was mirrored");
                return;
            }

            if (player == null || !_sessions.TryGetValue(player.userID.Get(), out Session session))
            {
                return;
            }

            int removed = KillAround(session, _entTargetPrefab, _entTargetPosition);
            DebugLog($"removed {removed} matching copies around {session.Centre} ({session.Sides} sided)");

            if (removed > 0)
            {
                SendMsg(player, LangKeys.EntKillMirrored, removed);
            }
        }

        private void DebugLog(string message)
        {
            if (_config.DebugEntKill)
            {
                Puts($"[ent kill] {message}");
            }
        }

        private void OnPlayerDisconnected(BasePlayer player) => StopSession(player);

        private void OnRaidBlock(BasePlayer player) => StopForBlock(player, LangKeys.StoppedRaidBlock);

        private void OnCombatBlock(BasePlayer player) => StopForBlock(player, LangKeys.StoppedCombatBlock);

        private void OnPluginLoaded(Plugin plugin)
        {
            // Before OnServerInitialized there is nothing to do: it imports the icon itself.
            if (!_serverReady || plugin == null || plugin.Name != nameof(CustomVitalsLib))
            {
                return;
            }

            ForgetVitals();
            ImportVitalIcon();
        }

        private void OnPluginUnloaded(Plugin plugin)
        {
            if (plugin != null && plugin.Name == nameof(CustomVitalsLib))
            {
                ForgetVitals();
            }
        }

        #endregion

        #region Symmetry

        private bool CanCopy(BaseEntity entity)
        {
            if (_excluded.Contains(entity.ShortPrefabName))
            {
                return false;
            }

            if (entity is BuildingBlock)
            {
                return _config.CopyBlocks;
            }

            // Tool cupboards and sleeping bags have placement limits of their own, and entities attached to
            // another one (locks, anything fixed to a parent) cannot be rebuilt somewhere else.
            return _config.CopyDeployables
                && !(entity is BuildingPrivlidge)
                && !(entity is SleepingBag)
                && !entity.HasParent()
                && _deployItems.ContainsKey(entity.prefabID);
        }

        /// <summary>
        /// Places a copy of the entity at every other side of the pattern: the entity turned around the centre
        /// by 360 / sides degrees each time, at the same height.
        /// </summary>
        private void CopyAround(BasePlayer player, Planner planner, Session session, BaseEntity source)
        {
            Vector3 centre = session.Centre;
            Vector3 position = source.transform.position;
            Quaternion rotation = source.transform.rotation;

            if (_config.MaxDistance > 0f && DistanceXZ(position, centre) > _config.MaxDistance)
            {
                SendMsg(player, LangKeys.TooFar, _config.MaxDistance);
                return;
            }

            // A block that started without the NoEscape hook reaching this plugin (an older NoEscape, for example).
            string blockedKey = GetBlockedLangKey(player);

            if (blockedKey != null)
            {
                StopSession(player);
                SendMsg(player, blockedKey == LangKeys.BlockedRaid ? LangKeys.StoppedRaidBlock : LangKeys.StoppedCombatBlock);
                return;
            }

            BuildingBlock sourceBlock = source as BuildingBlock;
            ItemDefinition deployItem = null;

            if (sourceBlock == null && !_deployItems.TryGetValue(source.prefabID, out deployItem))
            {
                return;
            }

            Dictionary<int, int> cost = Pool.Get<Dictionary<int, int>>();
            List<string> reasons = Pool.Get<List<string>>();
            string reasonText = null;
            int skipped = 0;
            bool outOfResources = false;

            try
            {
                if (ShouldCharge(player))
                {
                    AddCost(cost, sourceBlock, deployItem);
                }

                float sourceSupport = sourceBlock == null ? SupportDistance(position, source) : 0f;
                float sourceTerrainGap = IsFoundation(sourceBlock) ? TerrainGap(position) : 0f;

                for (int i = 1; i < session.Sides; i++)
                {
                    Quaternion turn = Quaternion.Euler(0f, 360f / session.Sides * i, 0f);
                    Vector3 copyPosition = centre + turn * (position - centre);
                    Quaternion copyRotation = turn * rotation;

                    string problem = GetCopyProblem(player, source, sourceBlock, copyPosition, copyRotation, sourceSupport, sourceTerrainGap);

                    if (problem != null)
                    {
                        skipped++;
                        AddReason(reasons, problem);
                        continue;
                    }

                    if (cost.Count > 0 && !CanAfford(player, cost))
                    {
                        outOfResources = true;
                        break;
                    }

                    // Spawned first and paid for afterwards, so a copy that fails or is removed straight away costs nothing.
                    if (!PlaceCopy(player, planner, source, sourceBlock, deployItem, copyPosition, copyRotation))
                    {
                        skipped++;
                        AddReason(reasons, LangKeys.ReasonFailed);
                        continue;
                    }

                    if (cost.Count > 0)
                    {
                        Pay(player, cost);
                    }
                }

                reasonText = DescribeReasons(player, reasons);
            }
            finally
            {
                Pool.FreeUnmanaged(ref cost);
                Pool.FreeUnmanaged(ref reasons);
            }

            if (outOfResources)
            {
                SendMsg(player, LangKeys.NotEnoughResources);
            }
            else if (skipped > 0)
            {
                SendMsg(player, LangKeys.CopiesSkipped, skipped, reasonText);
            }
        }

        private static void AddReason(List<string> reasons, string key)
        {
            if (!reasons.Contains(key))
            {
                reasons.Add(key);
            }
        }

        private string DescribeReasons(BasePlayer player, List<string> reasons)
        {
            List<string> text = new List<string>(reasons.Count);

            foreach (string key in reasons)
            {
                text.Add(GetMsg(key, player.UserIDString));
            }

            return string.Join(", ", text);
        }

        /// <summary>
        /// Why a copy cannot go at this spot (a lang key for the reason), or null when it can.
        /// </summary>
        private string GetCopyProblem(BasePlayer player, BaseEntity source, BuildingBlock sourceBlock, Vector3 position, Quaternion rotation, float sourceSupport, float sourceTerrainGap)
        {
            // Building privilege where the copy will stand: the same rule as placing it by hand.
            if (player.IsBuildingBlocked(position, rotation, source.bounds))
            {
                return LangKeys.ReasonPrivilege;
            }

            if (IsOccupied(source, sourceBlock != null, position, rotation))
            {
                return LangKeys.ReasonOccupied;
            }

            if (sourceBlock != null)
            {
                // Foundations never lose stability, so a copy must not end up floating higher than the original.
                if (IsFoundation(sourceBlock) && TerrainGap(position) > sourceTerrainGap + FoundationTolerance)
                {
                    return LangKeys.ReasonSupport;
                }
            }
            else if (sourceSupport < SupportProbe && SupportDistance(position, null) > sourceSupport + SupportTolerance)
            {
                // A deployable needs something under it, no further down than under the original.
                return LangKeys.ReasonSupport;
            }

            // Other plugins can refuse a copy: return any non-null value.
            return Interface.CallHook("CanSymmetryPlace", player, source, position, rotation) == null ? null : LangKeys.ReasonPlugin;
        }

        private bool PlaceCopy(BasePlayer player, Planner planner, BaseEntity source, BuildingBlock sourceBlock, ItemDefinition deployItem, Vector3 position, Quaternion rotation)
        {
            BaseEntity copy = GameManager.server.CreateEntity(source.PrefabName, position, rotation);

            if (copy == null)
            {
                return false;
            }

            BuildingBlock block = copy as BuildingBlock;

            if (block != null)
            {
                block.blockDefinition = PrefabAttribute.server.Find<Construction>(block.prefabID);

                if (block.blockDefinition == null)
                {
                    UnityEngine.Object.Destroy(copy.gameObject);
                    return false;
                }

                block.SetGrade(sourceBlock.grade);
            }
            else
            {
                copy.skinID = source.skinID;
            }

            BaseCombatEntity combat = copy as BaseCombatEntity;

            if (combat != null)
            {
                combat.ResetLifeStateOnSpawn = false;
                combat.InitializeHealth(block != null ? block.currentGrade.maxHealth : combat.startHealth, combat.StartMaxHealth());
            }

            DecayEntity decay = copy as DecayEntity;

            if (decay != null)
            {
                uint buildingId = FindBuildingId(position, block != null);

                if (buildingId != 0)
                {
                    decay.AttachToBuilding(buildingId);
                }
            }

            copy.OnPlaced(player);
            copy.OwnerID = player.userID.Get();
            copy.Spawn();

            // Another plugin may remove an entity as it spawns.
            if (copy == null || copy.IsDestroyed)
            {
                return false;
            }

            if (block != null)
            {
                Effect.server.Run(block.blockDefinition.placeEffect.isValid ? block.blockDefinition.placeEffect.resourcePath : DefaultPlaceEffect, copy, posLocal: Vector3.zero, normLocal: Vector3.zero);

                // Grade skins (placed already upgraded with BGrade, for example).
                if (sourceBlock.skinID != 0 && block.skinID != sourceBlock.skinID)
                {
                    block.playerCustomColourToApply = BuildingBlock.GetShippingContainerBlockColourForPlayer(player);
                    block.skinID = sourceBlock.skinID;
                    block.UpdateSkin(true);
                    block.SendNetworkUpdate();
                }
            }
            else
            {
                // Some deployables finish setting themselves up here (an auto turret authorises whoever placed it, for example).
                Item item = ItemManager.Create(deployItem, 1, source.skinID);

                if (item != null)
                {
                    try
                    {
                        copy.OnDeployed(copy.GetParentEntity(), player, item);
                    }
                    finally
                    {
                        item.Remove();
                    }
                }
            }

            StabilityEntity stability = copy as StabilityEntity;

            if (stability != null)
            {
                stability.UpdateSurroundingEntities();
            }

            // Lets limit plugins count (or remove) the copy like any other placement.
            if (_config.RunBuiltHook && planner != null && !planner.IsDestroyed)
            {
                _placingCopies = true;

                try
                {
                    Interface.CallHook("OnEntityBuilt", planner, copy.gameObject);
                }
                finally
                {
                    _placingCopies = false;
                }

                if (copy == null || copy.IsDestroyed)
                {
                    return false;
                }
            }

            Interface.CallHook("OnSymmetryPlaced", player, source, copy);
            return true;
        }

        /// <summary>
        /// Removes the piece matching the killed one on every other side of the pattern: the same prefab, standing where the
        /// killed piece turned around the centre would be. Returns how many were removed.
        /// </summary>
        private static int KillAround(Session session, uint prefabId, Vector3 position)
        {
            int removed = 0;
            List<BaseEntity> nearby = Pool.Get<List<BaseEntity>>();

            try
            {
                for (int i = 1; i < session.Sides; i++)
                {
                    Quaternion turn = Quaternion.Euler(0f, 360f / session.Sides * i, 0f);
                    Vector3 target = session.Centre + turn * (position - session.Centre);

                    nearby.Clear();
                    Vis.Entities(target, EntKillMatch + 0.5f, nearby, OccupiedMask);

                    BaseEntity best = null;
                    float bestDistance = EntKillMatch;

                    foreach (BaseEntity entity in nearby)
                    {
                        if (entity == null || entity.IsDestroyed || entity.prefabID != prefabId)
                        {
                            continue;
                        }

                        float distance = (entity.transform.position - target).magnitude;

                        if (distance <= bestDistance)
                        {
                            best = entity;
                            bestDistance = distance;
                        }
                    }

                    if (best != null)
                    {
                        best.AdminKill();
                        removed++;
                    }
                }
            }
            finally
            {
                Pool.FreeUnmanaged(ref nearby);
            }

            return removed;
        }

        /// <summary>
        /// True if the spot is already taken: a building block of the same kind in the same place (a wall and a doorway are
        /// both walls, for example), or any deployable standing there. Middles are compared rather than pivots, so two
        /// triangles that share an edge are not mistaken for each other.
        /// </summary>
        private static bool IsOccupied(BaseEntity source, bool isBlock, Vector3 position, Quaternion rotation)
        {
            List<BaseEntity> nearby = Pool.Get<List<BaseEntity>>();

            try
            {
                Vector3 middle = position + rotation * source.bounds.center;
                float limit = isBlock ? BlockOverlap : DeployableOverlap;
                string kind = isBlock ? BlockKind(source.ShortPrefabName) : null;

                Vis.Entities(middle, limit + 0.5f, nearby, OccupiedMask);

                foreach (BaseEntity entity in nearby)
                {
                    if (entity == null || entity.IsDestroyed)
                    {
                        continue;
                    }

                    Vector3 otherMiddle = entity.transform.position + entity.transform.rotation * entity.bounds.center;

                    if ((otherMiddle - middle).magnitude >= limit)
                    {
                        continue;
                    }

                    BuildingBlock other = entity as BuildingBlock;

                    if (isBlock ? other != null && BlockKind(other.ShortPrefabName) == kind : other == null)
                    {
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                Pool.FreeUnmanaged(ref nearby);
            }
        }

        // "wall", "wall.doorway" and "wall.window.bars" are all walls; "floor.triangle" is a floor, and so on.
        private static string BlockKind(string shortPrefabName)
        {
            int dot = shortPrefabName.IndexOf('.');
            return dot < 0 ? shortPrefabName : shortPrefabName.Substring(0, dot);
        }

        private static bool IsFoundation(BuildingBlock block) => block != null && block.ShortPrefabName.StartsWith("foundation", StringComparison.OrdinalIgnoreCase);

        // How far the point is above the terrain (negative when below it).
        private static float TerrainGap(Vector3 position) => position.y - TerrainMeta.HeightMap.GetHeight(position);

        /// <summary>
        /// How far below the point the first surface is, or <see cref="SupportProbe"/> when there is nothing within reach.
        /// Hits on <paramref name="ignore"/> (the original entity itself) do not count.
        /// </summary>
        private static float SupportDistance(Vector3 position, BaseEntity ignore)
        {
            const float lift = 0.1f;
            float best = SupportProbe;

            foreach (RaycastHit hit in Physics.RaycastAll(position + Vector3.up * lift, Vector3.down, SupportProbe + lift, SupportMask, QueryTriggerInteraction.Ignore))
            {
                if (ignore != null && hit.GetEntity() == ignore)
                {
                    continue;
                }

                best = Mathf.Min(best, Mathf.Max(0f, hit.distance - lift));
            }

            return best;
        }

        // The building a copy joins: the one already there, or a new one for a building block standing on its own.
        private static uint FindBuildingId(Vector3 position, bool isBlock)
        {
            List<DecayEntity> nearby = Pool.Get<List<DecayEntity>>();

            try
            {
                Vis.Entities(position, 2f, nearby, Layers.Mask.Construction);

                foreach (DecayEntity entity in nearby)
                {
                    if (entity != null && !entity.IsDestroyed && entity.buildingID != 0)
                    {
                        return entity.buildingID;
                    }
                }
            }
            finally
            {
                Pool.FreeUnmanaged(ref nearby);
            }

            return isBlock ? BuildingManager.server.NewBuildingID() : 0u;
        }

        private static float DistanceXZ(Vector3 a, Vector3 b) => new Vector2(a.x - b.x, a.z - b.z).magnitude;

        #endregion

        #region Cost

        private bool ShouldCharge(BasePlayer player) => _config.ChargeForCopies && !(player.IsInCreativeMode && ConVar.Creative.freeBuild);

        /// <summary>
        /// What one copy costs: the item for a deployable, or for a building block what placing it costs plus, when it was
        /// placed already upgraded (with BGrade, for example), the upgrade, as it was for the original.
        /// </summary>
        private static void AddCost(Dictionary<int, int> cost, BuildingBlock block, ItemDefinition deployItem)
        {
            if (block == null)
            {
                if (deployItem != null)
                {
                    AddAmount(cost, deployItem.itemid, 1);
                }

                return;
            }

            Construction construction = block.blockDefinition;

            if (construction == null)
            {
                return;
            }

            AddAmounts(cost, construction.defaultGrade.CostToBuild());

            if (block.grade != construction.defaultGrade.gradeBase.type)
            {
                ConstructionGrade grade = construction.GetGrade(block.grade, block.skinID);

                if (grade != null && grade.gradeBase.type == block.grade)
                {
                    AddAmounts(cost, grade.CostToBuild());
                }
            }
        }

        private static void AddAmounts(Dictionary<int, int> cost, IEnumerable<ItemAmount> amounts)
        {
            if (amounts == null)
            {
                return;
            }

            foreach (ItemAmount amount in amounts)
            {
                AddAmount(cost, amount.itemid, Mathf.CeilToInt(amount.amount));
            }
        }

        private static void AddAmount(Dictionary<int, int> cost, int itemId, int amount)
        {
            if (amount <= 0)
            {
                return;
            }

            cost.TryGetValue(itemId, out int current);
            cost[itemId] = current + amount;
        }

        private static bool CanAfford(BasePlayer player, Dictionary<int, int> cost)
        {
            foreach (KeyValuePair<int, int> pair in cost)
            {
                if (player.inventory.GetAmount(pair.Key) < pair.Value)
                {
                    return false;
                }
            }

            return true;
        }

        private static void Pay(BasePlayer player, Dictionary<int, int> cost)
        {
            List<Item> collect = Pool.Get<List<Item>>();

            try
            {
                foreach (KeyValuePair<int, int> pair in cost)
                {
                    player.inventory.Take(collect, pair.Key, pair.Value);
                    player.Command($"note.inv {pair.Key} {-pair.Value}");
                }

                foreach (Item item in collect)
                {
                    item.Remove();
                }
            }
            finally
            {
                Pool.FreeUnmanaged(ref collect);
            }
        }

        #endregion

        #region Sessions

        private void StopSession(BasePlayer player)
        {
            if (player == null)
            {
                return;
            }

            ulong userId = player.userID.Get();

            if (!_sessions.TryGetValue(userId, out Session session))
            {
                return;
            }

            _sessions.Remove(userId);
            HideVital(player, session);

            if (_sessions.Count == 0)
            {
                UpdateSubscriptions();
            }
        }

        private void UpdateSubscriptions()
        {
            if (_sessions.Count > 0)
            {
                Subscribe(nameof(OnEntityBuilt));

                if (_config.MirrorEntKill)
                {
                    Subscribe(nameof(OnServerCommand));
                }
            }
            else
            {
                Unsubscribe(nameof(OnEntityBuilt));
                Unsubscribe(nameof(OnServerCommand));
            }
        }

        private void StopForBlock(BasePlayer player, string key)
        {
            if (player == null || !_sessions.ContainsKey(player.userID.Get()))
            {
                return;
            }

            StopSession(player);
            SendMsg(player, key);
        }

        /// <summary>
        /// The lang key that refuses symmetry while NoEscape blocks the player, gated by the stop settings.
        /// </summary>
        private string GetBlockedLangKey(BasePlayer player)
        {
            if (NoEscape == null)
            {
                return null;
            }

            // NoEscape has BasePlayer and string overloads; Call returns null when no overload matches, so match on the result.
            if (_config.StopOnRaidBlock && NoEscape.Call("IsRaidBlocked", player) is bool raidBlocked && raidBlocked)
            {
                return LangKeys.BlockedRaid;
            }

            if (_config.StopOnCombatBlock && NoEscape.Call("IsCombatBlocked", player) is bool combatBlocked && combatBlocked)
            {
                return LangKeys.BlockedCombat;
            }

            return null;
        }

        #endregion

        #region Vitals

        private void ImportVitalIcon()
        {
            _vitalsReady = false;

            if (CustomVitalsLib == null || string.IsNullOrWhiteSpace(_config.Vital.IconUrl))
            {
                return;
            }

            CustomVitalsLib.Call("ImportVitalIcons", new List<string> { _config.Vital.IconUrl }, new Action(VitalIconImported));
        }

        private void VitalIconImported()
        {
            // The import can finish after this plugin or the library has unloaded.
            if (!IsLoaded || CustomVitalsLib == null)
            {
                return;
            }

            _vitalsReady = true;

            foreach (KeyValuePair<ulong, Session> pair in _sessions)
            {
                BasePlayer player = BasePlayer.FindByID(pair.Key);

                if (player != null)
                {
                    UpdateVital(player, pair.Value);
                }
            }
        }

        private void UpdateVital(BasePlayer player, Session session)
        {
            if (!_vitalsReady || CustomVitalsLib == null || player == null)
            {
                return;
            }

            VitalSettings vital = _config.Vital;
            Color background = ParseColor(vital.Background);
            Color icon = ParseColor(vital.Icon);
            Color text = ParseColor(vital.Text);
            string left = GetMsg(LangKeys.VitalTitle, player.UserIDString);
            string right = GetMsg(LangKeys.VitalSides, player.UserIDString, session.Sides);

            if (!string.IsNullOrEmpty(session.VitalId)
                && CustomVitalsLib.Call("UpdateVital", player, session.VitalId, background, vital.IconUrl, icon, left, text, right, text, int.MaxValue) is bool updated
                && updated)
            {
                return;
            }

            session.VitalId = CustomVitalsLib.Call("AddVital", player, background, vital.IconUrl, icon, left, text, right, text, int.MaxValue) as string;
        }

        private void HideVital(BasePlayer player, Session session)
        {
            // The library looks the id up in a dictionary, so a null id would throw there.
            if (!string.IsNullOrEmpty(session.VitalId))
            {
                CustomVitalsLib?.Call("RemoveVital", player, session.VitalId);
            }

            session.VitalId = null;
        }

        private void ForgetVitals()
        {
            _vitalsReady = false;

            foreach (Session session in _sessions.Values)
            {
                session.VitalId = null;
            }
        }

        private static Color ParseColor(string hex) => ColorUtility.TryParseHtmlString(hex, out Color color) ? color : Color.white;

        #endregion
    }
}
