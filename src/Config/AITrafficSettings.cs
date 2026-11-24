using System;
using UnityEngine;
using UnityModManagerNet;
using AITraffic.Compat;

namespace AITraffic.Config
{
    public enum TrafficMode
    {
        Ambient
    }

    public enum TrafficDensity
    {
        Off,
        Light,
        Medium,
        Dense
    }

    public enum StationWakeUpMode
    {
        Disabled,
        WorkerTrainsOnly,
        AllAITrains
    }

    public class AITrafficSettings : UnityModManager.ModSettings
    {
        public TrafficMode Mode = TrafficMode.Ambient;
        public TrafficDensity Density = TrafficDensity.Medium;
        public bool PlayerPriority = true;
        public float MaxActiveTrains = 4f;
        public float SpawnIntervalMinutes = 3.0f;
        public float SpawnDistanceMin = 800f;
        public float SpawnDistanceMax = 2500f;
        public float DespawnDistance = 3000f;
        public bool DebugVisuals = false;
#if DEBUG
        public bool VerboseLogging = true;
#else
        public bool VerboseLogging = false;
#endif
        public bool ShowRouteVisualizer = false;
        public bool ShowSignalTags = false;
        public bool ShowLocoTags = false;
        public bool HornAtCrossings = true;
        public bool AIDamageImmunity = true;
        public bool RideAlongMode = false;
        public StationWakeUpMode StationWakeUp = StationWakeUpMode.WorkerTrainsOnly;
        public bool ReserveArrivalTrackFirst = true;
        public bool MoreTrainEncounters = true;
        public bool EmergencyDespawnStuckTrains = true;
        public float EmergencyDespawnMinutes = 5.0f;

        // Custom styling cache
        [NonSerialized]
        private GUIStyle headerStyle;
        [NonSerialized]
        private GUIStyle subHeaderStyle;
        [NonSerialized]
        private GUIStyle boxStyle;
        [NonSerialized]
        private GUIStyle descStyle;
        [NonSerialized]
        private GUIStyle statusGoodStyle;
        [NonSerialized]
        private GUIStyle statusNeutralStyle;
        [NonSerialized]
        private bool stylesInitialized = false;

        private void InitStyles()
        {
            if (stylesInitialized && headerStyle != null) return;

            headerStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.9f, 0.75f, 0.2f) },
                margin = new RectOffset(0, 0, 8, 4)
            };

            subHeaderStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.85f, 0.85f, 0.85f) },
                margin = new RectOffset(0, 0, 4, 2)
            };

            boxStyle = new GUIStyle(GUI.skin.box)
            {
                padding = new RectOffset(10, 10, 8, 8),
                margin = new RectOffset(0, 0, 4, 8)
            };

            descStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                fontStyle = FontStyle.Italic,
                normal = { textColor = new Color(0.7f, 0.7f, 0.7f) },
                wordWrap = true
            };

            statusGoodStyle = new GUIStyle(GUI.skin.label)
            {
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.3f, 0.9f, 0.3f) }
            };

            statusNeutralStyle = new GUIStyle(GUI.skin.label)
            {
                normal = { textColor = new Color(0.6f, 0.6f, 0.6f) }
            };

            stylesInitialized = true;
        }

        public override void Save(UnityModManager.ModEntry modEntry)
        {
            Save(this, modEntry);
        }

        public void Draw(UnityModManager.ModEntry modEntry)
        {
            InitStyles();

            try
            {
                GUILayout.BeginVertical(boxStyle);
                GUILayout.Label("AI Traffic Settings", headerStyle);
                GUILayout.Space(4);

                // --- TRAFFIC MODE ---
                GUILayout.Label("Traffic Operating Mode: <b>Ambient Immersion</b>", subHeaderStyle);
                GUILayout.Label("Ambient Trains run on background schedules for valley immersion. Worker Trains can be dispatched diegetically in-game using the Comms Radio (switch mode to 'AI WORKER').", descStyle);
                GUILayout.Space(8);

                // --- TRAFFIC DENSITY ---
                GUILayout.Label("Traffic Density", subHeaderStyle);
                var prevDensity = Density;
                string[] densityNames = { "Off", "Light", "Medium", "Dense" };
                Density = (TrafficDensity)GUILayout.Toolbar((int)Density, densityNames);
                if (Density != prevDensity)
                {
                    switch (Density)
                    {
                        case TrafficDensity.Off:
                            MaxActiveTrains = 0f;
                            break;
                        case TrafficDensity.Light:
                            MaxActiveTrains = 2f;
                            break;
                        case TrafficDensity.Medium:
                            MaxActiveTrains = 4f;
                            break;
                        case TrafficDensity.Dense:
                            MaxActiveTrains = 7f;
                            break;
                    }
                }

                GUILayout.Space(8);

                // --- ACTIVE TRAINS SLIDER ---
                GUILayout.BeginHorizontal();
                GUILayout.Label(string.Format("Max Active Trains: <b>{0}</b>", (int)MaxActiveTrains), GUILayout.Width(200));
                float prevMaxActiveTrains = MaxActiveTrains;
                MaxActiveTrains = Mathf.Round(GUILayout.HorizontalSlider(MaxActiveTrains, 0f, 10f));
                if (MaxActiveTrains != prevMaxActiveTrains)
                {
                    // Bi-directionally synchronize density toolbar and MaxActiveTrains slider
                    if (MaxActiveTrains == 0f)
                    {
                        Density = TrafficDensity.Off;
                    }
                    else if (Density == TrafficDensity.Off)
                    {
                        // If user moves the MaxActiveTrains slider to > 0 while Density == TrafficDensity.Off,
                        // automatically promote Density = TrafficDensity.Light so TrafficManager.Update() does not early-return and kill scheduler
                        Density = TrafficDensity.Light;
                    }
                    else if (MaxActiveTrains <= 2f)
                    {
                        Density = TrafficDensity.Light;
                    }
                    else if (MaxActiveTrains <= 5f)
                    {
                        Density = TrafficDensity.Medium;
                    }
                    else
                    {
                        Density = TrafficDensity.Dense;
                    }
                }
                else if (MaxActiveTrains > 0f && Density == TrafficDensity.Off)
                {
                    Density = TrafficDensity.Light;
                }
                GUILayout.EndHorizontal();
                GUILayout.Space(8);

                GUILayout.BeginHorizontal();
                GUILayout.Label(string.Format("Spawn Interval: <b>{0:F1} min</b>", SpawnIntervalMinutes), GUILayout.Width(200));
                SpawnIntervalMinutes = Mathf.Round(GUILayout.HorizontalSlider(SpawnIntervalMinutes, 1.0f, 10.0f) * 2f) / 2f;
                GUILayout.EndHorizontal();
                GUILayout.Space(8);

                // --- SPAWN & DESPAWN DISTANCES ---
                GUILayout.Label("Spawning & Despawning Distances", subHeaderStyle);

                // Min Spawn Distance
                GUILayout.BeginHorizontal();
                GUILayout.Label(string.Format("Min Spawn Distance: <b>{0} m</b>", (int)SpawnDistanceMin), GUILayout.Width(220));
                SpawnDistanceMin = Mathf.Round(GUILayout.HorizontalSlider(SpawnDistanceMin, 400f, 2000f) / 50f) * 50f;
                GUILayout.EndHorizontal();

                // Max Spawn Distance
                GUILayout.BeginHorizontal();
                GUILayout.Label(string.Format("Max Spawn Distance: <b>{0} m</b>", (int)SpawnDistanceMax), GUILayout.Width(220));
                SpawnDistanceMax = Mathf.Round(GUILayout.HorizontalSlider(SpawnDistanceMax, 1500f, 5000f) / 50f) * 50f;
                if (SpawnDistanceMax < SpawnDistanceMin + 200f)
                {
                    SpawnDistanceMax = SpawnDistanceMin + 200f;
                }
                GUILayout.EndHorizontal();

                // Despawn Distance
                GUILayout.BeginHorizontal();
                GUILayout.Label(string.Format("Despawn Distance: <b>{0} m</b>", (int)DespawnDistance), GUILayout.Width(220));
                DespawnDistance = Mathf.Round(GUILayout.HorizontalSlider(DespawnDistance, 2000f, 6000f) / 50f) * 50f;
                if (DespawnDistance < SpawnDistanceMax + 300f)
                {
                    DespawnDistance = SpawnDistanceMax + 300f;
                }
                GUILayout.EndHorizontal();

                // Deadlock Despawn (Ambient Trains)
                GUILayout.Space(4);
                EmergencyDespawnStuckTrains = GUILayout.Toggle(EmergencyDespawnStuckTrains, " Deadlock Despawn (Deletes stalled Ambient Trains stopped > timeout)");
                if (EmergencyDespawnStuckTrains)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(string.Format("Deadlock Despawn Timeout: <b>{0:F1} min</b>", EmergencyDespawnMinutes), GUILayout.Width(220));
                    EmergencyDespawnMinutes = Mathf.Round(GUILayout.HorizontalSlider(EmergencyDespawnMinutes, 1.0f, 10.0f) * 2f) / 2f;
                    GUILayout.EndHorizontal();
                }

                GUILayout.Space(8);

                // --- BEHAVIOR TOGGLES ---
                GUILayout.Label("AI Train Behaviors & Signaling", subHeaderStyle);

                PlayerPriority = GUILayout.Toggle(PlayerPriority, " Player Priority (Signal dispatching prioritizes player train over AI)");
                HornAtCrossings = GUILayout.Toggle(HornAtCrossings, " Horn at Level Crossings (AI locomotives sound horn approaching crossings)");
                AIDamageImmunity = GUILayout.Toggle(AIDamageImmunity, " AI Damage Immunity (Disables engine, body, powertrain & wheel damage for AI locos only)");
                RideAlongMode = GUILayout.Toggle(RideAlongMode, " Ride Along Mode (AI driver ignores player presence so you can ride cab/cars freely)");
                ShowLocoTags = GUILayout.Toggle(ShowLocoTags, " Show 3D Locomotive Tags (Renders in-world floating nametags above AI locomotives)");
                ShowRouteVisualizer = GUILayout.Toggle(ShowRouteVisualizer, " Show 3D Route Visualization (Draws luminous 3D path line along tracks in world)");
                ShowSignalTags = GUILayout.Toggle(ShowSignalTags, " Show 3D Signal Tags (Renders in-world floating status tags over upcoming signals)");
                DebugVisuals = GUILayout.Toggle(DebugVisuals, " Debug Visuals (Render AI monitor, sensors and route gizmos) [Ctrl+Shift+D]");
                VerboseLogging = GUILayout.Toggle(VerboseLogging, " Verbose Diagnostic Logging (Write detailed AI state transitions, routing & spawner events to log)");
                MoreTrainEncounters = GUILayout.Toggle(MoreTrainEncounters, " More Train Encounters (Spawns Passing Encounters routed via player position)");

                GUILayout.Space(12);

                // --- MOD COMPATIBILITY STATUS ---
                GUILayout.Label("Mod Compatibility Status", subHeaderStyle);
                DrawCompatItem("DVSignals (Signaling & Interlocking)", ModCompatManager.IsDVSignalsLoaded, true);
                DrawCompatItem("CommsRadioAPI (In-Game AI Worker Mode)", ModCompatManager.IsCommsRadioAPILoaded, true);
                DrawCompatItem("ZCouplers (Knuckle coupler stress exemption)", ModCompatManager.IsZCouplersLoaded, false);
                DrawCompatItem("DoubleTrack (Multi-track mainline routing)", ModCompatManager.IsDoubleTrackLoaded, false);
                DrawCompatItem("PersistentJobs (Job-car isolation)", ModCompatManager.IsPersistentJobsLoaded, false);
                DrawCompatItem("SelfShunt / YardMaster (Yard shunting exclusion)", ModCompatManager.IsYardMasterLoaded, false);
                DrawCompatItem("PassengerJobs (Station platform routing)", ModCompatManager.IsPassengerJobsLoaded, false);

                // --- AI STATION LOADING & PERSISTENCE ---
                GUILayout.Space(12);
                GUILayout.Label("AI Station Loading & Persistence", subHeaderStyle);
                GUILayout.Label("Controls dynamic station yard loading and car persistence when AI trains arrive.", descStyle);

                GUILayout.BeginHorizontal();
                GUILayout.Label("Station Wake-Up Mode:", GUILayout.Width(240));
                string modeDisplay = StationWakeUp == StationWakeUpMode.WorkerTrainsOnly ? "Worker Trains Only (Recommended)" :
                                     StationWakeUp == StationWakeUpMode.AllAITrains ? "All AI Trains (Experimental)" : "Disabled";
                if (GUILayout.Button(modeDisplay, GUILayout.Width(250)))
                {
                    if (StationWakeUp == StationWakeUpMode.WorkerTrainsOnly) StationWakeUp = StationWakeUpMode.AllAITrains;
                    else if (StationWakeUp == StationWakeUpMode.AllAITrains) StationWakeUp = StationWakeUpMode.Disabled;
                    else StationWakeUp = StationWakeUpMode.WorkerTrainsOnly;
                }
                GUILayout.EndHorizontal();

                string modeDesc = StationWakeUp == StationWakeUpMode.WorkerTrainsOnly
                    ? "Populates station yards dynamically only when Worker Train Haul Tasks approach."
                    : StationWakeUp == StationWakeUpMode.AllAITrains
                    ? "Populates station yards whenever any AI train approaches (higher car count and physics load)."
                    : "Vanilla behavior: stations only generate jobs and cars when the player camera is physically near.";
                GUILayout.Label(modeDesc, descStyle);

                GUILayout.BeginHorizontal();
                GUILayout.Label("Reserve Arrival Track First:", GUILayout.Width(240));
                ReserveArrivalTrackFirst = GUILayout.Toggle(ReserveArrivalTrackFirst, ReserveArrivalTrackFirst ? "Enabled (Recommended)" : "Disabled (Pure Persistence)");
                GUILayout.EndHorizontal();

                // --- AI LIGHTING & EOT TELEMETRY ---
                GUILayout.Space(12);
                GUILayout.Label("AI Locomotive Lighting & Consist Telemetry", subHeaderStyle);
                GUILayout.Label("Controls locomotive headlights and rear-of-train markers for AI traffic.", descStyle);

                GUILayout.BeginHorizontal();
                GUILayout.Label("Headlights Mode:", GUILayout.Width(200));
                if (IniConfigManager.Instance != null && IniConfigManager.Instance.Lighting != null)
                {
                    var currentMode = IniConfigManager.Instance.Lighting.Mode;
                    string[] lightModes = { "Automatic", "Always High", "Always Low", "Off" };
                    int modeIdx = (int)currentMode;
                    int newModeIdx = GUILayout.Toolbar(modeIdx, lightModes);
                    if (newModeIdx != modeIdx)
                    {
                        IniConfigManager.Instance.Lighting.Mode = (AILightingMode)newModeIdx;
                        IniConfigManager.Instance.Save();
                    }
                }
                GUILayout.EndHorizontal();

                if (IniConfigManager.Instance != null && IniConfigManager.Instance.Lighting != null)
                {
                    bool prevEot = IniConfigManager.Instance.Lighting.EOTMarker;
                    bool newEot = GUILayout.Toggle(prevEot, " EOT Marker Lantern (Mounts red EOT Marker lantern on rear uncoupled coupler of freight Consists)");
                    if (newEot != prevEot)
                    {
                        IniConfigManager.Instance.Lighting.EOTMarker = newEot;
                        IniConfigManager.Instance.Save();
                    }
                }

                // --- ADVANCED CONFIGURATION (SETTINGS.INI) ---
                GUILayout.Space(12);
                GUILayout.Label("Advanced Configuration (settings.ini)", subHeaderStyle);
                GUILayout.Label("Physics gains, dispatch margins, Dispatch Fees, and consist weights are configurable via Mods/AITraffic/settings.ini.", descStyle);

                GUILayout.BeginHorizontal();
                if (GUILayout.Button("📄 Reload settings.ini", GUILayout.Width(220)))
                {
                    if (IniConfigManager.Instance != null)
                    {
                        IniConfigManager.Instance.Reload();
                        if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                            Main.ModEntry.Logger.Log("Reloaded configuration from settings.ini.");
                    }
                }
                GUILayout.Label(string.Format("Path: {0}", IniConfigManager.GetIniFilePath()), descStyle);
                GUILayout.EndHorizontal();

                // --- CAREER FEE MAINTENANCE ---
                GUILayout.Space(12);
                GUILayout.Label("Career Fee Maintenance", subHeaderStyle);
                GUILayout.Label("Removes staged 'destroyed locomotive' debt created by AI trains in older mod versions before v0.2.1.", descStyle);

                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Purge Staged AI Destroyed Loco Debts", GUILayout.Width(300)))
                {
                    int purged = AITraffic.Compat.AIDebtPatches.PurgeHistoricalStagedDebts();
                    if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                        Main.ModEntry.Logger.Log(string.Format("Purged {0} staged loco debts from career ledger.", purged));
                }
                GUILayout.EndHorizontal();

                // --- WORLD AI CAR CLEANUP ---
                GUILayout.Space(12);
                GUILayout.Label("World AI Train Cleanup", subHeaderStyle);
                GUILayout.Label("Removes all Ambient Trains and orphaned derailed/separated AI cars from the world. Useful before saving or loading a game.", descStyle);

                GUILayout.BeginHorizontal();
                if (GUILayout.Button("🧹 Purge All AI Cars in World", GUILayout.Width(260)))
                {
                    if (AITraffic.Core.TrafficManager.Instance != null)
                    {
                        int purged = AITraffic.Core.TrafficManager.Instance.PurgeAllWorldAICars();
                        if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                            Main.ModEntry.Logger.Log(string.Format("Purged {0} AI cars from the world.", purged));
                    }
                }
                GUILayout.Space(8);
                if (GUILayout.Button("💥 Purge Derailed AI Cars", GUILayout.Width(220)))
                {
                    if (AITraffic.Core.TrafficManager.Instance != null)
                    {
                        int purged = AITraffic.Core.TrafficManager.Instance.PurgeDerailedGhostCars();
                        if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                            Main.ModEntry.Logger.Log(string.Format("Purged {0} derailed AI cars from the world.", purged));
                    }
                }
                GUILayout.EndHorizontal();

                GUILayout.EndVertical();
            }
            catch (Exception ex)
            {
                modEntry.Logger.Error(string.Format("Error rendering AITrafficSettings GUI: {0}", ex));
            }
        }

        private void DrawCompatItem(string name, bool isLoaded, bool isRequired)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(string.Format("• {0}:", name), GUILayout.Width(340));
            if (isLoaded)
            {
                GUILayout.Label("Active", statusGoodStyle);
            }
            else
            {
                GUILayout.Label(isRequired ? "Missing (Required)" : "Not installed", statusNeutralStyle);
            }
            GUILayout.EndHorizontal();
        }
    }
}
