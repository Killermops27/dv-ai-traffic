using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using HarmonyLib;
using DV.CabControls;
using DV.CabControls.Spec;
using DV.InventorySystem;
using DV.ThingTypes;
using DV.UI;
using AITraffic.Compat;
using AITraffic.Core;
using AITraffic.Driver;
using AITraffic.Fleet;
using AITraffic.Navigation;

namespace AITraffic.Workers.Paperwork
{
    /// <summary>
    /// Manages clickable AI Dispatch Clipboard Pads on every station office desk,
    /// the Multi-Stop Itinerary Planner GUI, 1-click Auto-Fill from Coupled Jobs,
    /// non-blocking async route/turnaround/fee preview, and physical sheet printing.
    /// </summary>
    // CRITICAL INVARIANT [WRK-15]: Station dispatch desk pads never alter vanilla JobValidator or jobBookletSpawnSurface
    // behavior, never run synchronous A* inside OnGUI, and always release cursor/mouse/input locks on close or unload.
    public class StationDispatchDeskManager
    {
        private static StationDispatchDeskManager s_instance;
        public static StationDispatchDeskManager Instance
        {
            get
            {
                if (s_instance == null)
                {
                    s_instance = new StationDispatchDeskManager();
                }
                return s_instance;
            }
        }

        private static readonly FieldInfo s_jobBookletSpawnSurfaceField = AccessTools.Field(typeof(StationController), "jobBookletSpawnSurface");
        private static readonly FieldInfo s_jobValidatorPrinterField = AccessTools.Field(typeof(JobValidator), "bookletPrinter");
        private static readonly FieldInfo s_printerSoundField = AccessTools.Field(typeof(DV.Printers.PrinterController), "printingSound");

        private static readonly float[] DwellPresets = { 5f, 30f, 60f, 120f, -1f };

        private sealed class PlannerLegEntry
        {
            public int StationIndex;
            public int TrackIndex; // -1 = Auto Clear Siding
            public float DwellSeconds = 5f;
            public int SetOutCutCount = 0;
            public float PreviewDistance;
            public double PreviewFee;
            public RailTrack PreviewResolvedTrack;
        }

        private readonly Dictionary<StationController, GameObject> _spawnedDeskPads = new Dictionary<StationController, GameObject>();
        private readonly Dictionary<StationController, int> _printStackCounters = new Dictionary<StationController, int>();
        private readonly List<Material> _deskMaterials = new List<Material>();
        private readonly List<Texture2D> _deskTextures = new List<Texture2D>();
        private float _deskScanTimer;

        // Planner modal state
        private bool _isPlannerOpen;
        private StationController _openedFromStation;
        private Transform _openedFromDeskTransform;
        private bool _isInputLocked;
        private CustomMouseLook _lockedMouseLook;

        // Selection state
        private readonly List<TrainCar> _eligibleLocos = new List<TrainCar>();
        private int _selectedLocoIndex;
        private bool _showAllValleyLocos;
        private bool _printToPocket;
        private readonly List<StationController> _validStations = new List<StationController>();
        private readonly List<PlannerLegEntry> _legs = new List<PlannerLegEntry>();
        private Vector2 _legsScrollPos = Vector2.zero;
        private string _plannerNote = string.Empty;

        // Cached selected consist metrics
        private TrainCar _cachedConsistLoco;
        private int _cachedCarCount;
        private int _cachedTrailingWagonCount;
        private float _cachedConsistLen;
        private float _cachedConsistMass;
        private RailTrack _cachedOriginTrack;
        private StationController _cachedOriginStation;

        // Non-blocking async preview state ([RGR-03], [AIE-16])
        private bool _previewDirty;
        private bool _previewPending;
        private bool _previewReady;
        private string _previewError = string.Empty;
        private TurnaroundPlan _previewLeg0Plan;
        private RailTrack _previewLeg0AutoTrack;
        private double _previewTotalFee;
        private float _previewTotalDistance;
        private int _previewLegCursor;
        private RailTrack _previewPrevTrack;
        private float _previewProjLen;
        private float _previewProjMass;
        private List<RailTrack> _previewLeg0Candidates;
        private int _previewLeg0CandidateIdx;
        private bool _previewLeg0InTurnaroundPhase;
        private int _previewLeg0TurnaroundTried;
        private System.Threading.Tasks.Task<RailPath> _previewLeg0ForwardTask;
        private System.Threading.Tasks.Task<RailPath> _previewLeg0SpurTask;
        private bool _previewLeg0ForwardOnOrigin;
        private TurnaroundPlan _previewLeg0FallbackForwardPlan;
        private Junction _previewLeg0SpurSwitch;
        private RailTrack _previewLeg0SpurStem;
        private System.Threading.Tasks.Task<TurnaroundPlan> _previewTurnaroundTask;
        private System.Threading.Tasks.Task<RailPath> _previewPathTask;
        private bool _previewPathTriedReverse;
        private RailTrack _previewTargetTrack;
        private bool _previewLegIsAuto;

        private GUIStyle _windowStyle;
        private GUIStyle _headerStyle;
        private GUIStyle _boxStyle;
        private GUIStyle _labelStyle;
        private GUIStyle _warnStyle;
        private bool _stylesReady;

        private StationDispatchDeskManager() { }

        public bool IsPlannerOpen { get { return _isPlannerOpen; } }

        public static void InitializeForWorld()
        {
            if (s_instance == null)
            {
                s_instance = new StationDispatchDeskManager();
            }
            s_instance._deskScanTimer = 0f;
            s_instance.EnsureDeskPadsSpawned();
        }

        public static void ResetForWorldUnload()
        {
            if (s_instance == null) return;
            s_instance.ClosePlanner();
            s_instance.DestroyAllDeskPads();
            s_instance.ClearAsyncPreview();
        }

        public void Update(float deltaTime)
        {
            if (!Main.IsWorldFullyLoaded) return;

            _deskScanTimer -= deltaTime;
            if (_deskScanTimer <= 0f)
            {
                _deskScanTimer = 5.0f;
                EnsureDeskPadsSpawned();
            }

            if (!_isPlannerOpen) return;

            if (Input.GetKeyDown(KeyCode.Escape))
            {
                ClosePlanner();
                return;
            }

            if (_openedFromDeskTransform != null && PlayerManager.PlayerTransform != null)
            {
                if ((PlayerManager.PlayerTransform.position - _openedFromDeskTransform.position).sqrMagnitude > 64f)
                {
                    ClosePlanner();
                    return;
                }
            }

            UpdateAsyncPreview();
        }

        public void DrawGUI()
        {
            if (!Main.IsWorldFullyLoaded) return;

            DrawCabHoldingPrompt();

            if (!_isPlannerOpen) return;

            InitStyles();

            float winW = Mathf.Min(780f, Screen.width - 40f);
            float winH = Mathf.Min(640f, Screen.height - 40f);
            Rect winRect = new Rect((Screen.width - winW) * 0.5f, (Screen.height - winH) * 0.5f, winW, winH);

            Color prev = GUI.color;
            GUI.color = new Color(0.06f, 0.08f, 0.12f, 0.97f);
            GUI.Box(winRect, GUIContent.none, _windowStyle);
            GUI.color = prev;

            GUILayout.BeginArea(new Rect(winRect.x + 14f, winRect.y + 12f, winRect.width - 28f, winRect.height - 24f));

            // Header bar
            GUILayout.BeginHorizontal();
            string officeBadge = (_openedFromStation != null && _openedFromStation.stationInfo != null)
                ? string.Format(" [{0} Office]", _openedFromStation.stationInfo.YardID)
                : " [Dispatcher]";
            GUILayout.Label("<b><size=15>AI WORKER — MULTI-STOP ITINERARY PLANNER</size></b>" + officeBadge, _headerStyle);
            if (GUILayout.Button("X Close", GUILayout.Width(76), GUILayout.Height(24)))
            {
                ClosePlanner();
                GUILayout.EndHorizontal();
                GUILayout.EndArea();
                return;
            }
            GUILayout.EndHorizontal();
            GUILayout.Space(6f);

            // Locomotive selector
            GUILayout.BeginVertical(_boxStyle);
            GUILayout.BeginHorizontal();
            GUILayout.Label("<b>Locomotive:</b>", _labelStyle, GUILayout.Width(95));
            if (_eligibleLocos.Count == 0)
            {
                GUILayout.Label("<color=#FF7777>No eligible idle locomotive found.</color>", _labelStyle);
            }
            else
            {
                if (_selectedLocoIndex >= _eligibleLocos.Count) _selectedLocoIndex = 0;
                if (_selectedLocoIndex < 0) _selectedLocoIndex = _eligibleLocos.Count - 1;

                if (GUILayout.Button("<", GUILayout.Width(28)))
                {
                    _selectedLocoIndex = (_selectedLocoIndex - 1 + _eligibleLocos.Count) % _eligibleLocos.Count;
                    OnSelectedLocoChanged();
                }

                TrainCar loco = _eligibleLocos[_selectedLocoIndex];
                string locoLabel = loco != null
                    ? string.Format("{0} ({1}) [{2}/{3}]", ModCompatManager.GetCarId(loco), loco.carType, _selectedLocoIndex + 1, _eligibleLocos.Count)
                    : "None";
                GUILayout.Label("<b>" + locoLabel + "</b>", _labelStyle, GUILayout.MinWidth(230));

                if (GUILayout.Button(">", GUILayout.Width(28)))
                {
                    _selectedLocoIndex = (_selectedLocoIndex + 1) % _eligibleLocos.Count;
                    OnSelectedLocoChanged();
                }
            }

            bool nextShowAll = GUILayout.Toggle(_showAllValleyLocos, " All Valley Locos", GUILayout.Width(135));
            if (nextShowAll != _showAllValleyLocos)
            {
                _showAllValleyLocos = nextShowAll;
                RefreshEligibleLocos(_cachedConsistLoco);
            }
            if (GUILayout.Button("Refresh", GUILayout.Width(72)))
            {
                RefreshEligibleLocos(_cachedConsistLoco);
            }
            GUILayout.EndHorizontal();

            if (_cachedConsistLoco != null)
            {
                string origSt = (_cachedOriginStation != null && _cachedOriginStation.stationInfo != null) ? _cachedOriginStation.stationInfo.Name : "Open Line";
                string origTrk = _cachedOriginTrack != null ? _cachedOriginTrack.name : "Off-Track";
                GUILayout.Label(
                    string.Format("Origin: <b>{0}</b> [{1}] | Cars: <b>{2}</b> ({3} trailing wagons) | Len: <b>{4:F0}m</b> | Mass: <b>{5:F0}t</b>",
                        origSt, origTrk, _cachedCarCount, _cachedTrailingWagonCount, _cachedConsistLen, _cachedConsistMass),
                    _labelStyle);
            }
            GUILayout.EndVertical();

            GUILayout.Space(4f);

            // Quick Actions row
            GUILayout.BeginHorizontal();
            GUI.enabled = (_cachedConsistLoco != null && _cachedTrailingWagonCount > 0);
            if (GUILayout.Button("Auto-Fill from Coupled Jobs", GUILayout.Height(25), GUILayout.Width(220)))
            {
                AutoFillFromCoupledJobs();
            }
            GUI.enabled = (_legs.Count < 6 && _validStations.Count > 0);
            if (GUILayout.Button("+ Add Stop", GUILayout.Height(25), GUILayout.Width(105)))
            {
                AddDefaultLeg();
            }
            GUI.enabled = true;
            if (GUILayout.Button("Reset Stops", GUILayout.Height(25), GUILayout.Width(100)))
            {
                _legs.Clear();
                AddDefaultLeg();
                _plannerNote = string.Empty;
                MarkPreviewDirty();
            }
            GUILayout.FlexibleSpace();
            _printToPocket = GUILayout.Toggle(_printToPocket, " Print Directly to Pocket", GUILayout.Width(175));
            GUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(_plannerNote))
            {
                GUILayout.Label(_plannerNote, _warnStyle);
            }

            GUILayout.Space(4f);

            // Scrollable leg editor
            _legsScrollPos = GUILayout.BeginScrollView(_legsScrollPos, _boxStyle, GUILayout.Height(330f));
            if (_validStations.Count == 0)
            {
                GUILayout.Label("No stations available.", _labelStyle);
            }
            else
            {
                int usedSetOuts = 0;
                for (int i = 0; i < _legs.Count; i++)
                {
                    if (i < _legs.Count - 1) usedSetOuts += _legs[i].SetOutCutCount;
                }

                for (int i = 0; i < _legs.Count; i++)
                {
                    PlannerLegEntry leg = _legs[i];
                    if (leg.StationIndex < 0 || leg.StationIndex >= _validStations.Count) leg.StationIndex = 0;
                    StationController st = _validStations[leg.StationIndex];
                    bool isFinal = (i == _legs.Count - 1);
                    if (isFinal && leg.SetOutCutCount != 0)
                    {
                        leg.SetOutCutCount = 0;
                    }

                    GUILayout.BeginVertical(GUI.skin.box);
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(string.Format("<b>Stop {0}{1}:</b>", i + 1, isFinal ? " (Final)" : ""), _labelStyle, GUILayout.Width(92));

                    if (GUILayout.Button("<", GUILayout.Width(26)))
                    {
                        leg.StationIndex = (leg.StationIndex - 1 + _validStations.Count) % _validStations.Count;
                        leg.TrackIndex = -1;
                        MarkPreviewDirty();
                    }
                    string stTitle = (st != null && st.stationInfo != null)
                        ? string.Format("{0} [{1}]", st.stationInfo.Name, st.stationInfo.YardID)
                        : "Station";
                    GUILayout.Label("<b>" + stTitle + "</b>", _labelStyle, GUILayout.Width(220));
                    if (GUILayout.Button(">", GUILayout.Width(26)))
                    {
                        leg.StationIndex = (leg.StationIndex + 1) % _validStations.Count;
                        leg.TrackIndex = -1;
                        MarkPreviewDirty();
                    }

                    GUILayout.FlexibleSpace();
                    GUI.enabled = (i > 0);
                    if (GUILayout.Button("^", GUILayout.Width(26)))
                    {
                        var tmp = _legs[i - 1];
                        _legs[i - 1] = _legs[i];
                        _legs[i] = tmp;
                        MarkPreviewDirty();
                        GUI.enabled = true;
                        GUILayout.EndHorizontal();
                        GUILayout.EndVertical();
                        break;
                    }
                    GUI.enabled = (i < _legs.Count - 1);
                    if (GUILayout.Button("v", GUILayout.Width(26)))
                    {
                        var tmp = _legs[i + 1];
                        _legs[i + 1] = _legs[i];
                        _legs[i] = tmp;
                        MarkPreviewDirty();
                        GUI.enabled = true;
                        GUILayout.EndHorizontal();
                        GUILayout.EndVertical();
                        break;
                    }
                    GUI.enabled = (_legs.Count > 1);
                    if (GUILayout.Button("X", GUILayout.Width(26)))
                    {
                        _legs.RemoveAt(i);
                        MarkPreviewDirty();
                        GUI.enabled = true;
                        GUILayout.EndHorizontal();
                        GUILayout.EndVertical();
                        break;
                    }
                    GUI.enabled = true;
                    GUILayout.EndHorizontal();

                    // Row 2: Track + Dwell + Set-Out
                    GUILayout.BeginHorizontal();
                    List<RailTrack> tracks = (st != null && st.AllStationTracks != null) ? st.AllStationTracks : new List<RailTrack>();
                    if (leg.TrackIndex >= tracks.Count) leg.TrackIndex = -1;

                    GUILayout.Label("Track:", _labelStyle, GUILayout.Width(44));
                    if (GUILayout.Button("<", GUILayout.Width(24)))
                    {
                        leg.TrackIndex--;
                        if (leg.TrackIndex < -1) leg.TrackIndex = tracks.Count - 1;
                        MarkPreviewDirty();
                    }

                    string trkName = "[Auto Clear Siding]";
                    if (leg.TrackIndex >= 0 && leg.TrackIndex < tracks.Count && tracks[leg.TrackIndex] != null)
                    {
                        RailTrack trk = tracks[leg.TrackIndex];
                        float tLen = trk.curve != null ? trk.curve.length : 0f;
                        string dblTag = WorkerManager.IsDoubleEndedTrack(trk) ? "" : " [STUB]";
                        trkName = string.Format("{0} ({1:F0}m){2}", trk.name, tLen, dblTag);
                    }
                    GUILayout.Label(trkName, _labelStyle, GUILayout.Width(190));

                    if (GUILayout.Button(">", GUILayout.Width(24)))
                    {
                        leg.TrackIndex++;
                        if (leg.TrackIndex >= tracks.Count) leg.TrackIndex = -1;
                        MarkPreviewDirty();
                    }

                    if (!isFinal)
                    {
                        string dwellLabel = leg.DwellSeconds < 0f ? "Dwell: HOLD (Off)" : string.Format("Dwell: {0:F0}s", leg.DwellSeconds);
                        if (GUILayout.Button(dwellLabel, GUILayout.Width(120)))
                        {
                            leg.DwellSeconds = NextDwellPreset(leg.DwellSeconds);
                        }

                        int availMore = Mathf.Max(0, _cachedTrailingWagonCount - usedSetOuts);
                        GUILayout.Label(string.Format("Set-Out: {0}c", leg.SetOutCutCount), _labelStyle, GUILayout.Width(80));
                        GUI.enabled = (leg.SetOutCutCount > 0);
                        if (GUILayout.Button("-", GUILayout.Width(24)))
                        {
                            leg.SetOutCutCount = Mathf.Max(0, leg.SetOutCutCount - 1);
                            MarkPreviewDirty();
                        }
                        GUI.enabled = (availMore > 0);
                        if (GUILayout.Button("+", GUILayout.Width(24)))
                        {
                            leg.SetOutCutCount++;
                            MarkPreviewDirty();
                        }
                        GUI.enabled = true;
                    }
                    else
                    {
                        GUILayout.Label("<i>Final Terminus (Handover)</i>", _labelStyle);
                    }
                    GUILayout.EndHorizontal();

                    if (_previewReady && leg.PreviewResolvedTrack != null)
                    {
                        GUILayout.Label(
                            string.Format("  -> Route: {0:F1} km | Track: {1} | Est. Leg Fee: ${2:N0}",
                                leg.PreviewDistance / 1000f, leg.PreviewResolvedTrack.name, leg.PreviewFee),
                            _labelStyle);
                    }
                    GUILayout.EndVertical();
                }
            }
            GUILayout.EndScrollView();

            GUILayout.Space(6f);

            // Preview / Fee footer
            GUILayout.BeginVertical(_boxStyle);
            double wallet = Inventory.Instance != null ? Inventory.Instance.PlayerMoney : 0.0;
            if (_previewPending)
            {
                GUILayout.Label("<color=#FFD700><b>Calculating routes & turnaround clearance...</b></color>", _labelStyle);
            }
            else if (!string.IsNullOrEmpty(_previewError))
            {
                GUILayout.Label("<color=#FF6666><b>Cannot Print:</b> " + _previewError + "</color>", _labelStyle);
            }
            else if (_previewReady)
            {
                string badge = WorkerManager.GetTurnaroundPreviewLabel(_previewLeg0Plan);
                string badgeStr = !string.IsNullOrEmpty(badge) ? string.Format(" | Leg 1: <color=#00FFFF>{0}</color>", badge) : string.Empty;
                string walletNote = (wallet < _previewTotalFee)
                    ? string.Format(" <color=#FFAA44>(Wallet ${0:N0} < Fee — earn before activating)</color>", wallet)
                    : string.Format(" (Wallet: ${0:N0})", wallet);
                GUILayout.Label(
                    string.Format("<b>Total Distance:</b> {0:F1} km{1} | <b>Activation Wage:</b> <color=#00FF88>${2:N0}</color>{3}",
                        _previewTotalDistance / 1000f, badgeStr, _previewTotalFee, walletNote),
                    _labelStyle);
            }
            else
            {
                GUILayout.Label("Select a locomotive and stops to preview route and wage.", _labelStyle);
            }

            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            GUI.enabled = (_previewReady && !_previewPending && _cachedConsistLoco != null && _legs.Count > 0);
            if (GUILayout.Button("Print Itinerary Sheet (Free)", GUILayout.Height(30), GUILayout.Width(240)))
            {
                PrintCurrentItinerarySheet();
            }
            GUI.enabled = true;
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Cancel", GUILayout.Height(30), GUILayout.Width(100)))
            {
                ClosePlanner();
            }
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();

            GUILayout.EndArea();
        }

        private void DrawCabHoldingPrompt()
        {
            if (_isPlannerOpen || PlayerManager.Car == null) return;
            WorkerItinerarySheet held = WorkerItinerarySheet.FindHeldOrPocketDraftSheet(PlayerManager.Car);
            if (held == null || !held.IsGrabbedByPlayer || held.Data == null) return;

            InitStyles();
            float w = 580f;
            float h = 44f;
            Rect r = new Rect((Screen.width - w) * 0.5f, Screen.height - 92f, w, h);
            Color prev = GUI.color;
            GUI.color = new Color(0.05f, 0.09f, 0.14f, 0.90f);
            GUI.Box(r, GUIContent.none, _windowStyle);
            GUI.color = prev;

            GUILayout.BeginArea(new Rect(r.x + 12f, r.y + 8f, r.width - 24f, r.height - 16f));
            GUILayout.Label(
                string.Format("<color=#00FFCC><b>Itinerary Sheet ({0} | {1} stop(s) | ${2:N0})</b></color> — Drop on cab dash or Left-Click (Use) to dispatch",
                    held.Data.LocoId, held.Data.Legs.Count, held.Data.EstimatedTotalFee),
                _labelStyle);
            GUILayout.EndArea();
        }

        public void OpenPlannerAtDesk(StationController station, Transform deskPadTransform)
        {
            _openedFromStation = station;
            _openedFromDeskTransform = deskPadTransform;
            OpenPlannerInternal(null);
        }

        public void OpenPlannerRemote(TrainCar preferredLoco = null)
        {
            _openedFromStation = null;
            _openedFromDeskTransform = null;
            OpenPlannerInternal(preferredLoco);
        }

        private void OpenPlannerInternal(TrainCar preferredLoco)
        {
            RefreshValidStations();
            RefreshEligibleLocos(preferredLoco ?? PlayerManager.Car ?? PlayerManager.LastLoco);

            if (_legs.Count == 0)
            {
                AddDefaultLeg();
            }
            _plannerNote = string.Empty;
            _isPlannerOpen = true;
            SetPlannerInputLock(true);
            MarkPreviewDirty();
        }

        public void ClosePlanner()
        {
            _isPlannerOpen = false;
            _openedFromStation = null;
            _openedFromDeskTransform = null;
            ClearAsyncPreview();
            SetPlannerInputLock(false);
        }

        private void SetPlannerInputLock(bool locked)
        {
            if (locked == _isInputLocked) return;
            _isInputLocked = locked;

            try
            {
                if (CursorManager.Instance != null)
                {
                    if (locked) CursorManager.Instance.RequestCursor(this, true, 100);
                    else CursorManager.Instance.RemoveRequest(this);
                }
            }
            catch { }

            try
            {
                if (locked)
                {
                    _lockedMouseLook = null;
                    if (PlayerManager.PlayerTransform != null)
                    {
                        var fpc = PlayerManager.PlayerTransform.GetComponent<CustomFirstPersonController>()
                            ?? PlayerManager.PlayerTransform.GetComponentInChildren<CustomFirstPersonController>(true);
                        if (fpc != null) _lockedMouseLook = fpc.m_MouseLook;
                    }
                    if (_lockedMouseLook != null)
                    {
                        _lockedMouseLook.RequestMouseSensitivityState(this, MouseSensitivityState.Locked, 100);
                    }
                }
                else if (_lockedMouseLook != null)
                {
                    _lockedMouseLook.RemoveRequest(this);
                    _lockedMouseLook = null;
                }
            }
            catch { }

            try
            {
                DV.Interaction.Inputs.InputManager.SetKeyboardAndMouseEnabled(this, !locked);
            }
            catch { }
        }

        private void RefreshValidStations()
        {
            _validStations.Clear();
            if (StationController.allStations == null) return;
            bool hasMilitary1 = TrafficScheduler.IsLicenseAcquired(DV.ThingTypes.JobLicenses.Military1);
            for (int i = 0; i < StationController.allStations.Count; i++)
            {
                StationController s = StationController.allStations[i];
                if (s == null || s.stationInfo == null || string.IsNullOrEmpty(s.stationInfo.Name)) continue;
                if (!hasMilitary1 && TrafficScheduler.IsMilitaryYardId(s.stationInfo.YardID)) continue;
                _validStations.Add(s);
            }
            _validStations.Sort((a, b) => string.Compare(a.stationInfo.Name, b.stationInfo.Name, StringComparison.OrdinalIgnoreCase));
        }

        private void RefreshEligibleLocos(TrainCar preferredLoco)
        {
            _eligibleLocos.Clear();
            if (CarSpawner.Instance != null && CarSpawner.Instance.AllCars != null)
            {
                Vector3 anchor = (_openedFromStation != null)
                    ? _openedFromStation.transform.position
                    : (PlayerManager.PlayerTransform != null ? PlayerManager.PlayerTransform.position : Vector3.zero);
                bool filterByRange = (!_showAllValleyLocos && anchor != Vector3.zero);

                var allCars = CarSpawner.Instance.AllCars;
                for (int i = 0; i < allCars.Count; i++)
                {
                    TrainCar car = allCars[i];
                    if (car == null || !car.IsLoco || !TrainSpawner.IsSupportedAILocomotive(car)) continue;
                    if (ModCompatManager.IsAmbientAITrain(car)) continue;
                    if (WorkerManager.Instance != null && WorkerManager.Instance.GetActiveTask(car) != null) continue;
                    if (filterByRange && (car.transform.position - anchor).sqrMagnitude > 600f * 600f && car != preferredLoco)
                    {
                        continue;
                    }
                    _eligibleLocos.Add(car);
                }
            }

            _selectedLocoIndex = 0;
            if (preferredLoco != null)
            {
                int idx = _eligibleLocos.IndexOf(preferredLoco);
                if (idx >= 0) _selectedLocoIndex = idx;
            }
            OnSelectedLocoChanged();
        }

        private void OnSelectedLocoChanged()
        {
            TrainCar loco = (_eligibleLocos.Count > 0 && _selectedLocoIndex >= 0 && _selectedLocoIndex < _eligibleLocos.Count)
                ? _eligibleLocos[_selectedLocoIndex]
                : null;
            _cachedConsistLoco = loco;
            _cachedCarCount = 0;
            _cachedTrailingWagonCount = 0;
            _cachedConsistLen = 0f;
            _cachedConsistMass = 0f;
            _cachedOriginTrack = null;
            _cachedOriginStation = null;

            if (loco != null && WorkerManager.Instance != null)
            {
                List<TrainCar> consist;
                WorkerManager.Instance.GetConsistMetrics(loco, out consist, out _cachedConsistLen, out _cachedConsistMass);
                _cachedCarCount = consist != null ? consist.Count : 1;
                _cachedOriginTrack = WorkerManager.Instance.GetCurrentTrack(loco);
                _cachedOriginStation = WorkerManager.Instance.GetNearestStation(loco.transform.position);

                var locoSet = new List<TrainCar>();
                var wagons = new List<TrainCar>();
                Coupler unusedA, unusedB, unusedC;
                TrainCar unusedTail;
                if (AIEngineer.TryExtractHeadEndLocoSet(loco, locoSet, wagons, out unusedA, out unusedB, out unusedTail, out unusedC))
                {
                    _cachedTrailingWagonCount = wagons.Count;
                }
            }

            // Clamp existing set-out counts to available wagons
            int remaining = _cachedTrailingWagonCount;
            for (int i = 0; i < _legs.Count; i++)
            {
                if (i == _legs.Count - 1)
                {
                    _legs[i].SetOutCutCount = 0;
                }
                else
                {
                    _legs[i].SetOutCutCount = Mathf.Clamp(_legs[i].SetOutCutCount, 0, remaining);
                    remaining -= _legs[i].SetOutCutCount;
                }
            }

            MarkPreviewDirty();
        }

        private void AddDefaultLeg()
        {
            int stIdx = 0;
            if (_validStations.Count > 1 && _cachedOriginStation != null && _validStations[0] == _cachedOriginStation)
            {
                stIdx = 1;
            }
            _legs.Add(new PlannerLegEntry
            {
                StationIndex = stIdx,
                TrackIndex = -1,
                DwellSeconds = 5f,
                SetOutCutCount = 0
            });
            MarkPreviewDirty();
        }

        private static float NextDwellPreset(float cur)
        {
            for (int i = 0; i < DwellPresets.Length; i++)
            {
                if (Mathf.Abs(DwellPresets[i] - cur) < 0.5f)
                {
                    return DwellPresets[(i + 1) % DwellPresets.Length];
                }
            }
            return DwellPresets[0];
        }

        private void AutoFillFromCoupledJobs()
        {
            _plannerNote = string.Empty;
            if (_cachedConsistLoco == null || DV.Logic.Job.JobsManager.Instance == null)
            {
                _plannerNote = "No locomotive selected or JobsManager unavailable.";
                return;
            }

            var locoSet = new List<TrainCar>();
            var orderedWagons = new List<TrainCar>();
            Coupler unusedA, unusedB, unusedC;
            TrainCar unusedTail;
            if (!AIEngineer.TryExtractHeadEndLocoSet(_cachedConsistLoco, locoSet, orderedWagons, out unusedA, out unusedB, out unusedTail, out unusedC)
                || orderedWagons.Count == 0)
            {
                _plannerNote = "Auto-Fill requires trailing wagons coupled behind a head-end locomotive.";
                return;
            }

            bool hasMilitary1 = TrafficScheduler.IsLicenseAcquired(DV.ThingTypes.JobLicenses.Military1);
            var wagonTargets = new List<KeyValuePair<StationController, RailTrack>>(orderedWagons.Count);
            bool skippedMilitary = false;

            for (int i = 0; i < orderedWagons.Count; i++)
            {
                TrainCar car = orderedWagons[i];
                StationController destStation = null;
                RailTrack destTrack = null;

                if (car != null && car.logicCar != null)
                {
                    DV.Logic.Job.Job job = DV.Logic.Job.JobsManager.Instance.GetJobOfCar(car.logicCar, true);
                    if (job != null && job.chainData != null)
                    {
                        string destYardId = job.chainData.chainDestinationYardId;
                        if (!string.IsNullOrEmpty(destYardId))
                        {
                            if (!hasMilitary1 && TrafficScheduler.IsMilitaryYardId(destYardId))
                            {
                                skippedMilitary = true;
                            }
                            else
                            {
                                destStation = StationController.GetStationByYardID(destYardId);
                                destTrack = FindActiveJobDestinationTrack(job);
                            }
                        }
                    }
                }
                wagonTargets.Add(new KeyValuePair<StationController, RailTrack>(destStation, destTrack));
            }

            // Build contiguous groups from rear tail forward toward the locomotive
            var stopGroups = new List<PlannerLegEntry>();
            var seenStations = new HashSet<StationController>();
            bool nonContiguousWarning = false;
            bool stubFallbackNote = false;
            bool occupiedFallbackNote = false;
            bool sawUnassignedTail = false;

            int idx = wagonTargets.Count - 1;
            while (idx >= 0)
            {
                StationController st = wagonTargets[idx].Key;
                RailTrack trk = wagonTargets[idx].Value;
                if (st == null)
                {
                    sawUnassignedTail = true;
                    idx--;
                    continue;
                }

                int count = 0;
                while (idx >= 0 && wagonTargets[idx].Key == st && wagonTargets[idx].Value == trk)
                {
                    count++;
                    idx--;
                }

                int stIndex = _validStations.IndexOf(st);
                if (stIndex < 0) continue;

                if (sawUnassignedTail)
                {
                    nonContiguousWarning = true;
                }
                if (!seenStations.Add(st))
                {
                    nonContiguousWarning = true;
                }

                int trkIndex = -1;
                if (trk != null && st.AllStationTracks != null)
                {
                    trkIndex = st.AllStationTracks.IndexOf(trk);
                }

                stopGroups.Add(new PlannerLegEntry
                {
                    StationIndex = stIndex,
                    TrackIndex = trkIndex,
                    DwellSeconds = 5f,
                    SetOutCutCount = count
                });
            }

            if (stopGroups.Count == 0)
            {
                _plannerNote = skippedMilitary
                    ? "Coupled job destinations require the Military 1 license."
                    : "No active Derail Valley jobs found on coupled wagons.";
                return;
            }

            // Cap to 6 stops max (keep rear-most 5 set-out stops + final stop)
            if (stopGroups.Count > 6)
            {
                stopGroups.RemoveRange(6, stopGroups.Count - 6);
                nonContiguousWarning = true;
            }

            // Final stop drops 0 cars (delivers remaining consist); intermediate stops must use double-ended tracks
            for (int i = 0; i < stopGroups.Count; i++)
            {
                bool isFinal = (i == stopGroups.Count - 1);
                if (isFinal)
                {
                    stopGroups[i].SetOutCutCount = 0;
                    if (i == 0 && stopGroups[i].TrackIndex >= 0)
                    {
                        StationController st = _validStations[stopGroups[i].StationIndex];
                        RailTrack trk = (st != null && st.AllStationTracks != null && stopGroups[i].TrackIndex < st.AllStationTracks.Count)
                            ? st.AllStationTracks[stopGroups[i].TrackIndex]
                            : null;
                        if (trk != null && (TrafficScheduler.IsTrackOccupied(trk) || trk == _cachedOriginTrack))
                        {
                            stopGroups[i].TrackIndex = -1;
                            occupiedFallbackNote = true;
                        }
                    }
                }
                else if (stopGroups[i].TrackIndex >= 0)
                {
                    StationController st = _validStations[stopGroups[i].StationIndex];
                    RailTrack trk = (st != null && st.AllStationTracks != null && stopGroups[i].TrackIndex < st.AllStationTracks.Count)
                        ? st.AllStationTracks[stopGroups[i].TrackIndex]
                        : null;
                    if (trk != null && !WorkerManager.IsDoubleEndedTrack(trk))
                    {
                        stopGroups[i].TrackIndex = -1;
                        stubFallbackNote = true;
                    }
                }
            }

            _legs.Clear();
            _legs.AddRange(stopGroups);

            if (nonContiguousWarning || stubFallbackNote || occupiedFallbackNote)
            {
                _plannerNote = string.Format("Auto-Filled {0} stop(s).{1}{2}{3}",
                    _legs.Count,
                    nonContiguousWarning ? " Note: non-contiguous wagon order split/trimmed." : "",
                    stubFallbackNote ? " Stub job track switched to [Auto] for set-out." : "",
                    occupiedFallbackNote ? " Occupied job track switched to [Auto]." : "");
            }
            else
            {
                _plannerNote = string.Format("Auto-Filled {0} stop(s) from active coupled jobs.", _legs.Count);
            }
            MarkPreviewDirty();
        }

        private static RailTrack FindActiveJobDestinationTrack(DV.Logic.Job.Job job)
        {
            if (job == null || job.tasks == null) return null;
            for (int i = 0; i < job.tasks.Count; i++)
            {
                RailTrack found = FindTaskDestinationTrackRecursive(job.tasks[i]);
                if (found != null) return found;
            }
            return null;
        }

        private static RailTrack FindTaskDestinationTrackRecursive(DV.Logic.Job.Task task)
        {
            if (task == null) return null;
            DV.Logic.Job.TaskData data = task.GetTaskData();
            if (data == null) return null;

            if (data.nestedTasks != null && data.nestedTasks.Count > 0)
            {
                for (int i = 0; i < data.nestedTasks.Count; i++)
                {
                    RailTrack nested = FindTaskDestinationTrackRecursive(data.nestedTasks[i]);
                    if (nested != null) return nested;
                }
            }

            if (data.state != DV.Logic.Job.TaskState.Done && data.destinationTrack != null)
            {
                return ModCompatManager.GetRailTrack(data.destinationTrack);
            }
            return null;
        }

        private void MarkPreviewDirty()
        {
            ClearAsyncPreview();
            _previewDirty = true;
        }

        private void ClearAsyncPreview()
        {
            _previewDirty = false;
            _previewPending = false;
            _previewReady = false;
            _previewError = string.Empty;
            _previewLeg0Plan = null;
            _previewLeg0AutoTrack = null;
            _previewTotalFee = 0.0;
            _previewTotalDistance = 0f;
            _previewLegCursor = 0;
            _previewPrevTrack = null;
            _previewLeg0Candidates = null;
            _previewLeg0CandidateIdx = 0;
            _previewLeg0InTurnaroundPhase = false;
            _previewLeg0TurnaroundTried = 0;
            _previewLeg0ForwardTask = null;
            _previewLeg0SpurTask = null;
            _previewLeg0ForwardOnOrigin = true;
            _previewLeg0FallbackForwardPlan = null;
            _previewLeg0SpurSwitch = null;
            _previewLeg0SpurStem = null;
            _previewTurnaroundTask = null;
            _previewPathTask = null;
            _previewPathTriedReverse = false;
            _previewTargetTrack = null;
            _previewLegIsAuto = false;
        }

        private void UpdateAsyncPreview()
        {
            if (_previewDirty)
            {
                _previewDirty = false;
                StartAsyncPreview();
                return;
            }

            if (!_previewPending) return;

            if (_previewLeg0ForwardTask != null)
            {
                if (!_previewLeg0ForwardTask.IsCompleted) return;
                HandleLeg0ForwardPreviewCompleted();
                return;
            }

            if (_previewLeg0SpurTask != null)
            {
                if (!_previewLeg0SpurTask.IsCompleted) return;
                HandleLeg0SpurPreviewCompleted();
                return;
            }

            if (_previewTurnaroundTask != null)
            {
                if (!_previewTurnaroundTask.IsCompleted) return;
                HandleLeg0TurnaroundPreviewCompleted();
                return;
            }

            if (_previewPathTask != null)
            {
                if (!_previewPathTask.IsCompleted) return;
                HandleNextLegPathPreviewCompleted();
            }
        }

        private void StartAsyncPreview()
        {
            ClearAsyncPreview();

            if (_cachedConsistLoco == null || _cachedOriginTrack == null)
            {
                _previewError = "Selected locomotive is missing or off-track.";
                return;
            }
            if (_legs.Count == 0 || _validStations.Count == 0)
            {
                _previewError = "Add at least one destination stop.";
                return;
            }

            // Static structural checks
            int totalSetOuts = 0;
            for (int i = 0; i < _legs.Count; i++)
            {
                PlannerLegEntry leg = _legs[i];
                StationController st = (leg.StationIndex >= 0 && leg.StationIndex < _validStations.Count) ? _validStations[leg.StationIndex] : null;
                if (st == null)
                {
                    _previewError = string.Format("Stop {0} has no valid station.", i + 1);
                    return;
                }
                bool isIntermediateSetOut = (i < _legs.Count - 1 && leg.SetOutCutCount > 0);
                totalSetOuts += isIntermediateSetOut ? leg.SetOutCutCount : 0;

                if (leg.TrackIndex >= 0 && st.AllStationTracks != null && leg.TrackIndex < st.AllStationTracks.Count)
                {
                    RailTrack explicitTrk = st.AllStationTracks[leg.TrackIndex];
                    if (isIntermediateSetOut && explicitTrk != null && !WorkerManager.IsDoubleEndedTrack(explicitTrk))
                    {
                        _previewError = string.Format("Stop {0}: set-out requires a double-ended siding ('{1}' is dead-end).", i + 1, explicitTrk.name);
                        return;
                    }
                    if (i == 0 && explicitTrk != null && TrafficScheduler.IsTrackOccupied(explicitTrk))
                    {
                        _previewError = string.Format("Stop 1 track '{0}' is currently occupied.", explicitTrk.name);
                        return;
                    }
                }
            }

            if (totalSetOuts > _cachedTrailingWagonCount)
            {
                _previewError = string.Format("Set-out total ({0}c) exceeds trailing wagons ({1}c).", totalSetOuts, _cachedTrailingWagonCount);
                return;
            }

            // Prepare Leg 0 candidate tracks
            PlannerLegEntry leg0 = _legs[0];
            StationController st0 = _validStations[leg0.StationIndex];
            bool leg0SetOut = (_legs.Count > 1 && leg0.SetOutCutCount > 0);
            _previewProjLen = _cachedConsistLen;
            _previewProjMass = _cachedConsistMass;

            _previewLeg0Candidates = new List<RailTrack>(6);
            if (leg0.TrackIndex >= 0 && st0.AllStationTracks != null && leg0.TrackIndex < st0.AllStationTracks.Count)
            {
                _previewLegIsAuto = false;
                RailTrack chosen = st0.AllStationTracks[leg0.TrackIndex];
                if (chosen == _cachedOriginTrack)
                {
                    _previewError = "Stop 1 track is the locomotive's current track.";
                    return;
                }
                _previewLeg0Candidates.Add(chosen);
            }
            else
            {
                _previewLegIsAuto = true;
                var pass1 = new List<RailTrack>();
                WorkerManager.CollectWorkerArrivalCandidates(st0, _previewProjLen, _cachedOriginTrack, pass1, leg0SetOut);
                for (int i = 0; i < pass1.Count && _previewLeg0Candidates.Count < 6; i++)
                {
                    if (pass1[i] != null && pass1[i] != _cachedOriginTrack && !_previewLeg0Candidates.Contains(pass1[i]))
                        _previewLeg0Candidates.Add(pass1[i]);
                }
                if (_previewLeg0Candidates.Count < 6)
                {
                    var pass2 = new List<RailTrack>();
                    WorkerManager.CollectWorkerArrivalCandidates(st0, -1f, _cachedOriginTrack, pass2, leg0SetOut);
                    for (int i = 0; i < pass2.Count && _previewLeg0Candidates.Count < 6; i++)
                    {
                        if (pass2[i] != null && pass2[i] != _cachedOriginTrack && !_previewLeg0Candidates.Contains(pass2[i]))
                            _previewLeg0Candidates.Add(pass2[i]);
                    }
                }
            }

            if (_previewLeg0Candidates.Count == 0)
            {
                _previewError = string.Format("No clear{0} arrival track available at {1}.",
                    leg0SetOut ? " double-ended" : "", st0.stationInfo.Name);
                return;
            }

            _previewPending = true;
            _previewLegCursor = 0;
            _previewLeg0CandidateIdx = 0;
            _previewLeg0InTurnaroundPhase = false;
            _previewLeg0TurnaroundTried = 0;
            LaunchLeg0ForwardPreviewSearch();
        }

        private PathfinderOptions BuildLeg0PathfinderOptions()
        {
            return new PathfinderOptions
            {
                Requester = _cachedConsistLoco,
                RequesterTrainset = _cachedConsistLoco != null ? _cachedConsistLoco.trainset : null,
                ConsistLength = Mathf.Max(12f, _previewProjLen),
                PreferSpeedOverDistance = true,
                AvoidOccupiedTracks = true,
                StrictlyAvoidOccupied = true, // [RGR-06]
                PreventPlayerOvertake = false,
                MaxSearchDistance = 5000000f
            };
        }

        private void LaunchLeg0ForwardPreviewSearch()
        {
            if (_cachedConsistLoco == null || _cachedOriginTrack == null || WorkerManager.Instance == null)
            {
                _previewPending = false;
                _previewError = "Locomotive became unavailable.";
                return;
            }

            RailTrack target = _previewLeg0Candidates[_previewLeg0CandidateIdx];
            _previewTargetTrack = target;
            _previewLeg0FallbackForwardPlan = null;
            _previewLeg0SpurSwitch = null;
            _previewLeg0SpurStem = null;
            _previewLeg0ForwardOnOrigin = WorkerManager.Instance.GetPullingForwardOnTrack(_cachedConsistLoco, _cachedOriginTrack);

            _previewLeg0ForwardTask = Pathfinder.FindPathAsync(_cachedOriginTrack, target, _previewLeg0ForwardOnOrigin, BuildLeg0PathfinderOptions());
        }

        private void HandleLeg0ForwardPreviewCompleted()
        {
            RailPath directPath = (_previewLeg0ForwardTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                ? _previewLeg0ForwardTask.Result
                : null;
            _previewLeg0ForwardTask = null;

            if (_cachedConsistLoco == null || _cachedOriginTrack == null || WorkerManager.Instance == null)
            {
                _previewPending = false;
                _previewError = "Locomotive became unavailable.";
                return;
            }

            if (directPath != null && directPath.IsValid && directPath.Tracks != null && directPath.Tracks.Count >= 2)
            {
                var forwardPlan = new TurnaroundPlan
                {
                    Kind = TurnaroundKind.None,
                    OriginTrack = _cachedOriginTrack,
                    PullingForwardOnOrigin = _previewLeg0ForwardOnOrigin,
                    DirectPath = directPath
                };
                _previewLeg0FallbackForwardPlan = forwardPlan;

                if (WorkerManager.Instance.CanAttemptShorterTurnaround(_cachedConsistLoco, _cachedOriginTrack, directPath))
                {
                    LaunchLeg0TurnaroundPreviewSearch(allowOriginRunAround: true, existingForwardPath: directPath);
                    return;
                }

                AcceptLeg0PreviewPlan(forwardPlan);
                return;
            }

            if (HasAnyNonTractionWagon(_cachedConsistLoco))
            {
                Junction spurSwitch;
                RailTrack spurStem;
                bool spurStemForward;
                if (WorkerManager.Instance.TryResolveWorkerSpurSwitchback(
                        _cachedOriginTrack, _previewLeg0ForwardOnOrigin, _cachedConsistLoco,
                        out spurSwitch, out spurStem, out spurStemForward)
                    && spurStem != null && spurStem.curve != null && spurStem.curve.length >= _previewProjLen + 22f)
                {
                    _previewLeg0SpurSwitch = spurSwitch;
                    _previewLeg0SpurStem = spurStem;
                    var sbOpts = BuildLeg0PathfinderOptions();
                    sbOpts.ExcludedTracks = new HashSet<RailTrack> { _cachedOriginTrack };
                    _previewLeg0SpurTask = Pathfinder.FindPathAsync(spurStem, _previewTargetTrack, spurStemForward, sbOpts);
                    return;
                }
            }

            AdvanceLeg0DirectOrBeginTurnaroundPhase();
        }

        private static bool HasAnyNonTractionWagon(TrainCar leadLoco)
        {
            if (leadLoco == null || leadLoco.trainset == null || leadLoco.trainset.cars == null) return false;
            var cars = leadLoco.trainset.cars;
            for (int i = 0; i < cars.Count; i++)
            {
                var c = cars[i];
                if (c != null && !AIEngineer.IsHeadEndTractionUnit(c, leadLoco)) return true;
            }
            return false;
        }

        private void AdvanceLeg0DirectOrBeginTurnaroundPhase()
        {
            // Phase 0: Check all remaining candidates for a fast direct forward / spur route first (parity with WorkerRadioConfirmState)
            _previewLeg0CandidateIdx++;
            if (_previewLeg0Candidates != null && _previewLeg0CandidateIdx < _previewLeg0Candidates.Count)
            {
                LaunchLeg0ForwardPreviewSearch();
                return;
            }

            // Phase 1: No direct/spur route across any candidate -> run async Turnaround across up to 3 top candidates
            if (_previewLeg0Candidates == null || _previewLeg0Candidates.Count == 0)
            {
                _previewPending = false;
                _previewError = "No valid route or turnaround found for Stop 1.";
                return;
            }

            _previewLeg0InTurnaroundPhase = true;
            _previewLeg0CandidateIdx = 0;
            _previewLeg0TurnaroundTried = 1;
            _previewTargetTrack = _previewLeg0Candidates[0];
            _previewLeg0FallbackForwardPlan = null;
            LaunchLeg0TurnaroundPreviewSearch(allowOriginRunAround: true, existingForwardPath: null);
        }

        private void HandleLeg0SpurPreviewCompleted()
        {
            RailPath spurPath = (_previewLeg0SpurTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                ? _previewLeg0SpurTask.Result
                : null;
            _previewLeg0SpurTask = null;

            if (_cachedConsistLoco == null || _cachedOriginTrack == null || WorkerManager.Instance == null)
            {
                _previewPending = false;
                _previewError = "Locomotive became unavailable.";
                return;
            }

            if (spurPath != null && spurPath.IsValid && spurPath.Tracks != null && spurPath.Tracks.Count >= 2)
            {
                Junction vJunc;
                byte mainBr;
                if (SignalRegistry.TryGetJunctionBetweenTracks(_previewLeg0SpurStem, spurPath.Tracks[1], out vJunc, out mainBr))
                {
                    var spurPlan = new TurnaroundPlan
                    {
                        Kind = TurnaroundKind.SpurEscape,
                        OriginTrack = _cachedOriginTrack,
                        PullingForwardOnOrigin = _previewLeg0ForwardOnOrigin,
                        DirectPath = spurPath,
                        SpurSwitch = _previewLeg0SpurSwitch,
                        SpurStemTrack = _previewLeg0SpurStem,
                        SpurMainlineBranch = mainBr
                    };
                    AcceptLeg0PreviewPlan(spurPlan);
                    return;
                }
            }

            AdvanceLeg0DirectOrBeginTurnaroundPhase();
        }

        private void LaunchLeg0TurnaroundPreviewSearch(bool allowOriginRunAround, RailPath existingForwardPath)
        {
            _previewTurnaroundTask = WorkerManager.Instance.BeginAsyncWorkerTurnaroundSearch(
                _cachedConsistLoco, _cachedOriginTrack, _previewTargetTrack, BuildLeg0PathfinderOptions(), allowOriginRunAround, existingForwardPath);
        }

        private void HandleLeg0TurnaroundPreviewCompleted()
        {
            TurnaroundPlan plan = (_previewTurnaroundTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                ? _previewTurnaroundTask.Result
                : null;
            _previewTurnaroundTask = null;

            if (_cachedConsistLoco == null || WorkerManager.Instance == null)
            {
                _previewPending = false;
                _previewError = "Locomotive became unavailable.";
                return;
            }

            if (plan != null && plan.Kind == TurnaroundKind.RunAround && plan.RunAround != null)
            {
                List<TrainCar> liveConsist;
                float liveLen, liveMass;
                WorkerManager.Instance.GetConsistMetrics(_cachedConsistLoco, out liveConsist, out liveLen, out liveMass);
                if (!AIEngineer.AreConsistBogiesClearOfRunAroundSwitches(liveConsist, plan.RunAround))
                {
                    RailPath fwdFallback = (_previewLeg0FallbackForwardPlan != null) ? _previewLeg0FallbackForwardPlan.DirectPath : null;
                    LaunchLeg0TurnaroundPreviewSearch(allowOriginRunAround: false, existingForwardPath: fwdFallback);
                    return;
                }
            }

            RailPath eff = (plan != null) ? plan.EffectiveDeparturePath : null;
            if (plan == null || eff == null || !eff.IsValid || eff.Tracks == null || eff.Tracks.Count < 2)
            {
                plan = _previewLeg0FallbackForwardPlan;
                eff = (plan != null) ? plan.EffectiveDeparturePath : null;
            }

            if (plan != null && eff != null && eff.IsValid && eff.Tracks != null && eff.Tracks.Count >= 2)
            {
                AcceptLeg0PreviewPlan(plan);
                return;
            }

            if (_previewLeg0InTurnaroundPhase)
            {
                _previewLeg0CandidateIdx++;
                if (_previewLeg0Candidates != null && _previewLeg0CandidateIdx < _previewLeg0Candidates.Count && _previewLeg0TurnaroundTried < 3)
                {
                    _previewLeg0TurnaroundTried++;
                    _previewTargetTrack = _previewLeg0Candidates[_previewLeg0CandidateIdx];
                    _previewLeg0FallbackForwardPlan = null;
                    LaunchLeg0TurnaroundPreviewSearch(allowOriginRunAround: true, existingForwardPath: null);
                    return;
                }
            }
            else
            {
                AdvanceLeg0DirectOrBeginTurnaroundPhase();
                return;
            }

            _previewPending = false;
            _previewError = "No valid route or turnaround found for Stop 1.";
        }

        private void AcceptLeg0PreviewPlan(TurnaroundPlan plan)
        {
            RailPath eff = (plan != null) ? plan.EffectiveDeparturePath : null;
            if (plan == null || eff == null || !eff.IsValid || eff.Tracks == null || eff.Tracks.Count < 2)
            {
                _previewPending = false;
                _previewError = "No valid route or turnaround found for Stop 1.";
                return;
            }

            _previewLeg0Plan = plan;
            _previewLeg0AutoTrack = _previewLegIsAuto ? _previewTargetTrack : null;

            PlannerLegEntry leg0 = _legs[0];
            leg0.PreviewDistance = eff.TotalDistance;
            leg0.PreviewFee = WorkerManager.Instance.CalculateHiringFee(eff.TotalDistance, _previewProjMass);
            leg0.PreviewResolvedTrack = _previewTargetTrack;

            _previewTotalDistance = eff.TotalDistance;
            _previewTotalFee = leg0.PreviewFee;
            _previewPrevTrack = _previewTargetTrack;

            if (_legs.Count == 1)
            {
                _previewPending = false;
                _previewReady = true;
                return;
            }

            // Subtract Stop 1 set-out (if any) matching HireDriverForItinerary cumulative pricing ([WRK-14])
            ApplyProjectedSetOut(0, leg0.SetOutCutCount);
            _previewLegCursor = 1;
            LaunchNextLegPreviewSearch();
        }

        private void ApplyProjectedSetOut(int legIndex, int cutCount)
        {
            if (cutCount <= 0 || _cachedConsistLoco == null) return;
            var locoSet = new List<TrainCar>();
            var wagons = new List<TrainCar>();
            Coupler unusedA, unusedB, unusedC;
            TrainCar unusedTail;
            if (!AIEngineer.TryExtractHeadEndLocoSet(_cachedConsistLoco, locoSet, wagons, out unusedA, out unusedB, out unusedTail, out unusedC))
            {
                return;
            }

            if (wagons.Count > 1 && _previewLeg0Plan != null
                && (_previewLeg0Plan.Kind == TurnaroundKind.RunAround || _previewLeg0Plan.Kind == TurnaroundKind.ReverseShoveToLoop))
            {
                wagons.Reverse();
            }

            int priorDropped = 0;
            for (int i = 0; i < legIndex; i++) priorDropped += _legs[i].SetOutCutCount;

            int endIdx = wagons.Count - 1 - priorDropped;
            for (int k = 0; k < cutCount && (endIdx - k) >= 0; k++)
            {
                TrainCar dropCar = wagons[endIdx - k];
                if (dropCar == null) continue;
                float carLen = dropCar.InterCouplerDistance > 0f ? dropCar.InterCouplerDistance : 15f;
                float carMassTons = ((dropCar.massController != null && dropCar.massController.TotalMass > 0f) ? dropCar.massController.TotalMass : 40000f) / 1000f;
                _previewProjLen = Mathf.Max(12f, _previewProjLen - carLen);
                _previewProjMass = Mathf.Max(10f, _previewProjMass - carMassTons);
            }
        }

        private void LaunchNextLegPreviewSearch()
        {
            PlannerLegEntry leg = _legs[_previewLegCursor];
            StationController st = _validStations[leg.StationIndex];
            bool isSetOut = (_previewLegCursor < _legs.Count - 1 && leg.SetOutCutCount > 0);

            RailTrack destTrack = null;
            if (leg.TrackIndex >= 0 && st.AllStationTracks != null && leg.TrackIndex < st.AllStationTracks.Count)
            {
                destTrack = st.AllStationTracks[leg.TrackIndex];
            }
            else
            {
                var cands = new List<RailTrack>();
                WorkerManager.CollectWorkerArrivalCandidates(st, _previewProjLen, _previewPrevTrack, cands, isSetOut);
                if (cands.Count == 0)
                {
                    WorkerManager.CollectWorkerArrivalCandidates(st, -1f, _previewPrevTrack, cands, isSetOut);
                }
                if (cands.Count > 0) destTrack = cands[0];
            }

            if (destTrack == null || destTrack == _previewPrevTrack)
            {
                _previewPending = false;
                _previewError = string.Format("Stop {0}: no suitable{1} arrival track at {2}.",
                    _previewLegCursor + 1, isSetOut ? " double-ended" : "", st.stationInfo.Name);
                return;
            }

            _previewTargetTrack = destTrack;
            _previewPathTriedReverse = false;
            LaunchLegPathAsync(_previewPrevTrack, destTrack, true);
        }

        private void LaunchLegPathAsync(RailTrack fromTrack, RailTrack toTrack, bool forward)
        {
            var opts = new PathfinderOptions
            {
                Requester = _cachedConsistLoco,
                RequesterTrainset = _cachedConsistLoco != null ? _cachedConsistLoco.trainset : null,
                ConsistLength = Mathf.Max(12f, _previewProjLen),
                PreferSpeedOverDistance = true,
                AvoidOccupiedTracks = true,
                StrictlyAvoidOccupied = true, // [RGR-06]
                PreventPlayerOvertake = false,
                MaxSearchDistance = 5000000f
            };
            _previewPathTask = Pathfinder.FindPathAsync(fromTrack, toTrack, forward, opts);
        }

        private void HandleNextLegPathPreviewCompleted()
        {
            RailPath path = (_previewPathTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                ? _previewPathTask.Result
                : null;
            _previewPathTask = null;

            if (path == null || !path.IsValid || path.Tracks == null || path.Tracks.Count < 2)
            {
                if (!_previewPathTriedReverse)
                {
                    _previewPathTriedReverse = true;
                    LaunchLegPathAsync(_previewPrevTrack, _previewTargetTrack, false);
                    return;
                }
                _previewPending = false;
                _previewError = string.Format("Stop {0}: no clear route to '{1}'.", _previewLegCursor + 1, _previewTargetTrack != null ? _previewTargetTrack.name : "destination");
                return;
            }

            PlannerLegEntry leg = _legs[_previewLegCursor];
            leg.PreviewDistance = path.TotalDistance;
            leg.PreviewFee = WorkerManager.Instance.CalculateLegVariableFee(path.TotalDistance, _previewProjMass);
            leg.PreviewResolvedTrack = _previewTargetTrack;

            _previewTotalDistance += path.TotalDistance;
            _previewTotalFee += leg.PreviewFee;
            _previewPrevTrack = _previewTargetTrack;

            ApplyProjectedSetOut(_previewLegCursor, leg.SetOutCutCount);
            _previewLegCursor++;

            if (_previewLegCursor >= _legs.Count)
            {
                _previewPending = false;
                _previewReady = true;
                return;
            }

            LaunchNextLegPreviewSearch();
        }

        private void PrintCurrentItinerarySheet()
        {
            if (!_previewReady || _cachedConsistLoco == null || _legs.Count == 0) return;

            var data = new WorkerItinerarySheetData
            {
                SheetId = Guid.NewGuid().ToString("N").Substring(0, 6).ToUpperInvariant(),
                LeadLocomotive = _cachedConsistLoco,
                LocoId = ModCompatManager.GetCarId(_cachedConsistLoco),
                ConsistCarCount = _cachedCarCount,
                ConsistLength = _cachedConsistLen,
                ConsistMass = _cachedConsistMass,
                OriginStationName = (_cachedOriginStation != null && _cachedOriginStation.stationInfo != null) ? _cachedOriginStation.stationInfo.Name : "Yard",
                OriginTrackName = _cachedOriginTrack != null ? _cachedOriginTrack.name : "Track",
                PrecomputedFirstLegPlan = _previewLeg0Plan,
                PrecomputedFirstLegAutoTrack = _previewLeg0AutoTrack,
                TurnaroundBadge = WorkerManager.GetTurnaroundPreviewLabel(_previewLeg0Plan),
                EstimatedTotalFee = _previewTotalFee,
                EstimatedTotalDistance = _previewTotalDistance
            };

            for (int i = 0; i < _legs.Count; i++)
            {
                PlannerLegEntry leg = _legs[i];
                StationController st = _validStations[leg.StationIndex];
                bool isAuto = (leg.TrackIndex < 0 || st.AllStationTracks == null || leg.TrackIndex >= st.AllStationTracks.Count);
                RailTrack chosen = isAuto ? leg.PreviewResolvedTrack : st.AllStationTracks[leg.TrackIndex];
                data.Legs.Add(new ItineraryLegDraft
                {
                    DestinationStation = st,
                    DestinationTrack = chosen,
                    IsAutoSelectedTrack = isAuto,
                    DwellSeconds = (i < _legs.Count - 1) ? leg.DwellSeconds : 5f,
                    SetOutCutCount = (i < _legs.Count - 1) ? leg.SetOutCutCount : 0,
                    EstimatedDistance = leg.PreviewDistance,
                    EstimatedFee = leg.PreviewFee
                });
            }

            Vector3 spawnPos;
            Quaternion spawnRot;
            ResolveSheetSpawnPose(_openedFromStation, _openedFromDeskTransform, out spawnPos, out spawnRot);

            WorkerItinerarySheet spawned = WorkerItinerarySheet.Spawn(data, spawnPos, spawnRot, _printToPocket);
            if (spawned != null)
            {
                PlayOfficePrinterSound(spawnPos);
                if (WorkerManager.Instance != null)
                {
                    WorkerManager.Instance.ShowToast(
                        string.Format("Printed Itinerary Sheet for {0} ({1} stop(s), est. ${2:N0} paid on activation). Drop in cab, Left-Click in cab, or use Comms Radio.",
                            data.LocoId, data.Legs.Count, data.EstimatedTotalFee),
                        "[AI Worker Paperwork]", 8f);
                }
            }

            ClosePlanner();
        }

        private void ResolveSheetSpawnPose(StationController station, Transform deskPad, out Vector3 spawnPos, out Quaternion spawnRot)
        {
            int stackIdx = 0;
            if (station != null)
            {
                int cur;
                _printStackCounters.TryGetValue(station, out cur);
                stackIdx = cur % 5;
                _printStackCounters[station] = cur + 1;
            }

            if (deskPad != null)
            {
                Vector3 candidate = deskPad.position + deskPad.right * (-0.30f) + deskPad.up * (0.04f + 0.015f * stackIdx);
                RaycastHit hit;
                if (Physics.Raycast(candidate + Vector3.up * 0.25f, Vector3.down, out hit, 0.6f, ~0, QueryTriggerInteraction.Ignore))
                {
                    spawnPos = hit.point + Vector3.up * (0.015f + 0.008f * stackIdx);
                }
                else
                {
                    spawnPos = candidate;
                }
                spawnRot = deskPad.rotation * Quaternion.Euler(0f, -8f + 4f * stackIdx, 0f);
                return;
            }

            Transform playerT = PlayerManager.PlayerTransform;
            if (playerT != null)
            {
                spawnPos = playerT.position + playerT.forward * 0.75f + Vector3.up * 1.15f;
                spawnRot = Quaternion.LookRotation(playerT.forward, Vector3.up);
                return;
            }

            spawnPos = Vector3.up;
            spawnRot = Quaternion.identity;
        }

        private void PlayOfficePrinterSound(Vector3 pos)
        {
            try
            {
                if (s_jobValidatorPrinterField == null || s_printerSoundField == null) return;
                JobValidator[] validators = UnityEngine.Object.FindObjectsOfType<JobValidator>();
                for (int i = 0; i < validators.Length; i++)
                {
                    if (validators[i] == null) continue;
                    if ((validators[i].transform.position - pos).sqrMagnitude > 25f * 25f) continue;
                    var printer = s_jobValidatorPrinterField.GetValue(validators[i]) as DV.Printers.PrinterController;
                    if (printer == null) continue;
                    AudioClip clip = s_printerSoundField.GetValue(printer) as AudioClip;
                    if (clip != null)
                    {
                        AudioSource.PlayClipAtPoint(clip, pos, 0.85f);
                        return;
                    }
                }
            }
            catch { }
        }

        private void EnsureDeskPadsSpawned()
        {
            if (StationController.allStations == null || s_jobBookletSpawnSurfaceField == null) return;

            for (int i = 0; i < StationController.allStations.Count; i++)
            {
                StationController station = StationController.allStations[i];
                if (station == null || station.stationInfo == null) continue;

                GameObject existing;
                if (_spawnedDeskPads.TryGetValue(station, out existing) && existing != null) continue;

                PointOnPlane surface = s_jobBookletSpawnSurfaceField.GetValue(station) as PointOnPlane;
                if (surface == null || !surface.gameObject.activeInHierarchy) continue;

                GameObject pad = CreateDeskPadForStation(station, surface);
                if (pad != null)
                {
                    _spawnedDeskPads[station] = pad;
                }
            }
        }

        // CRITICAL INVARIANT [WRK-15]: Place AI Dispatch Clipboard Pad cleanly outside vanilla jobBookletSpawnSurface
        // and use native DV.CabControls.Spec.Button so hover highlight and click work identically to vanilla controls.
        private GameObject CreateDeskPadForStation(StationController station, PointOnPlane surface)
        {
            Vector3 worldPos;
            RaycastHit hit;
            Vector3 outerCandidate = surface.transform.TransformPoint(new Vector3(surface.xSize * 0.5f + 0.16f, 0.02f, -surface.zSize * 0.25f));
            if (Physics.Raycast(outerCandidate + Vector3.up * 0.25f, Vector3.down, out hit, 0.6f, ~0, QueryTriggerInteraction.Ignore))
            {
                worldPos = hit.point + Vector3.up * 0.008f;
            }
            else
            {
                Vector3 innerCandidate = surface.transform.TransformPoint(new Vector3(surface.xSize * 0.5f + 0.04f, 0.02f, -surface.zSize * 0.25f));
                if (Physics.Raycast(innerCandidate + Vector3.up * 0.25f, Vector3.down, out hit, 0.6f, ~0, QueryTriggerInteraction.Ignore))
                {
                    worldPos = hit.point + Vector3.up * 0.008f;
                }
                else
                {
                    worldPos = outerCandidate;
                }
            }

            string yardId = station.stationInfo != null ? station.stationInfo.YardID : "YARD";
            string stName = station.stationInfo != null ? station.stationInfo.Name : "Station";

            GameObject padGo = new GameObject("AITraffic_DispatchPad_" + yardId);
            padGo.SetActive(false);
            padGo.transform.SetParent(surface.transform, false);
            padGo.transform.position = worldPos;
            padGo.transform.rotation = surface.transform.rotation;

            int interactableLayer = LayerMask.NameToLayer("Interactable");
            if (interactableLayer < 0) interactableLayer = 13;
            padGo.layer = interactableLayer;

            Shader stdShader = Shader.Find("Standard") ?? Shader.Find("Legacy Shaders/Diffuse");

            // Dark walnut clipboard base
            GameObject board = GameObject.CreatePrimitive(PrimitiveType.Cube);
            board.name = "ClipboardBase";
            board.transform.SetParent(padGo.transform, false);
            board.transform.localPosition = Vector3.zero;
            board.transform.localScale = new Vector3(0.26f, 0.010f, 0.34f);
            Collider boardCol = board.GetComponent<Collider>();
            if (boardCol != null) UnityEngine.Object.Destroy(boardCol);
            Material boardMat = new Material(stdShader) { color = new Color(0.22f, 0.14f, 0.09f) };
            board.GetComponent<MeshRenderer>().material = boardMat;
            _deskMaterials.Add(boardMat);

            // Brass top clip
            GameObject clip = GameObject.CreatePrimitive(PrimitiveType.Cube);
            clip.name = "ClipboardClip";
            clip.transform.SetParent(padGo.transform, false);
            clip.transform.localPosition = new Vector3(0f, 0.010f, 0.145f);
            clip.transform.localScale = new Vector3(0.09f, 0.014f, 0.028f);
            Collider clipCol = clip.GetComponent<Collider>();
            if (clipCol != null) UnityEngine.Object.Destroy(clipCol);
            Material clipMat = new Material(stdShader) { color = new Color(0.78f, 0.62f, 0.24f) };
            clip.GetComponent<MeshRenderer>().material = clipMat;
            _deskMaterials.Add(clipMat);

            // Paper sheet visual
            Mesh templateMesh;
            Vector3 meshLocalPos;
            Quaternion meshLocalRot;
            Vector3 meshLocalScale;
            InventoryItemSpec unusedInv;
            DV.CabControls.Spec.Item unusedItem;
            DispatchPaperRenderer.TryExtractJobOverviewTemplate(
                out templateMesh, out meshLocalPos, out meshLocalRot, out meshLocalScale, out unusedInv, out unusedItem);

            GameObject paperGo;
            if (templateMesh != null)
            {
                paperGo = new GameObject("ClipboardPaper");
                paperGo.transform.SetParent(padGo.transform, false);
                paperGo.transform.localPosition = new Vector3(0f, 0.007f, -0.008f) + meshLocalPos;
                paperGo.transform.localRotation = meshLocalRot;
                paperGo.transform.localScale = meshLocalScale * 0.94f;
                MeshFilter mf = paperGo.AddComponent<MeshFilter>();
                mf.sharedMesh = templateMesh;
                paperGo.AddComponent<MeshRenderer>();
            }
            else
            {
                paperGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
                paperGo.name = "ClipboardPaper";
                paperGo.transform.SetParent(padGo.transform, false);
                paperGo.transform.localPosition = new Vector3(0f, 0.007f, -0.008f);
                paperGo.transform.localScale = new Vector3(0.22f, 0.003f, 0.29f);
                Collider paperCol = paperGo.GetComponent<Collider>();
                if (paperCol != null) UnityEngine.Object.Destroy(paperCol);
            }

            Texture2D padTex = DispatchPaperRenderer.RenderDeskPadTexture(yardId, stName);
            Material padMat = new Material(stdShader) { color = Color.white, mainTexture = padTex };
            if (padMat.HasProperty("_Glossiness")) padMat.SetFloat("_Glossiness", 0.08f);
            if (padMat.HasProperty("_Metallic")) padMat.SetFloat("_Metallic", 0f);
            paperGo.GetComponent<MeshRenderer>().material = padMat;
            _deskTextures.Add(padTex);
            _deskMaterials.Add(padMat);

            // Root clickable collider + DV.CabControls.Spec.Button
            BoxCollider col = padGo.AddComponent<BoxCollider>();
            col.center = new Vector3(0f, 0.008f, 0f);
            col.size = new Vector3(0.27f, 0.04f, 0.35f);

            DV.CabControls.Spec.Button btnSpec = padGo.AddComponent<DV.CabControls.Spec.Button>();
            btnSpec.colliderGameObjects = new GameObject[] { padGo };
            btnSpec.createRigidbody = false;
            btnSpec.useJoints = false;
            btnSpec.isToggle = false;
            btnSpec.pushLocalOffset = new Vector3(0f, -0.003f, 0f);

            DispatchDeskPadTrigger trigger = padGo.AddComponent<DispatchDeskPadTrigger>();
            trigger.Initialize(this, station, padGo.transform);

            padGo.SetActive(true);
            trigger.TryBind();

            return padGo;
        }

        private sealed class DispatchDeskPadTrigger : MonoBehaviour
        {
            private StationDispatchDeskManager _owner;
            private StationController _station;
            private Transform _padTransform;
            private ButtonBase _btnBase;
            private Action _usedHandler;
            private bool _hooked;

            public void Initialize(StationDispatchDeskManager owner, StationController station, Transform padTransform)
            {
                _owner = owner;
                _station = station;
                _padTransform = padTransform;
                TryBind();
            }

            private void Start()
            {
                TryBind();
            }

            private void OnEnable()
            {
                TryBind();
            }

            public void TryBind()
            {
                if (_hooked || _owner == null) return;
                if (_btnBase == null)
                {
                    _btnBase = GetComponent<ButtonBase>();
                }
                if (_btnBase != null)
                {
                    _hooked = true;
                    _usedHandler = () => _owner.OpenPlannerAtDesk(_station, _padTransform);
                    _btnBase.Used += _usedHandler;
                }
            }

            private void OnDestroy()
            {
                if (_hooked && _btnBase != null && _usedHandler != null)
                {
                    _btnBase.Used -= _usedHandler;
                }
                _hooked = false;
                _usedHandler = null;
            }
        }

        private void DestroyAllDeskPads()
        {
            foreach (var kvp in _spawnedDeskPads)
            {
                if (kvp.Value != null)
                {
                    UnityEngine.Object.Destroy(kvp.Value);
                }
            }
            _spawnedDeskPads.Clear();
            _printStackCounters.Clear();

            for (int i = 0; i < _deskTextures.Count; i++)
            {
                if (_deskTextures[i] != null) UnityEngine.Object.Destroy(_deskTextures[i]);
            }
            _deskTextures.Clear();

            for (int i = 0; i < _deskMaterials.Count; i++)
            {
                if (_deskMaterials[i] != null) UnityEngine.Object.Destroy(_deskMaterials[i]);
            }
            _deskMaterials.Clear();
        }

        private void InitStyles()
        {
            if (_stylesReady && _windowStyle != null) return;
            _windowStyle = new GUIStyle(GUI.skin.box);
            _boxStyle = new GUIStyle(GUI.skin.box) { padding = new RectOffset(8, 8, 6, 6) };
            _headerStyle = new GUIStyle(GUI.skin.label) { richText = true, normal = { textColor = Color.white } };
            _labelStyle = new GUIStyle(GUI.skin.label) { richText = true, wordWrap = true, normal = { textColor = Color.white } };
            _warnStyle = new GUIStyle(GUI.skin.label) { richText = true, wordWrap = true, normal = { textColor = new Color(1f, 0.82f, 0.35f) } };
            _stylesReady = true;
        }
    }
}
