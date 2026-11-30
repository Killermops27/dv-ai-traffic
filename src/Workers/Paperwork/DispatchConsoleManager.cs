using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using HarmonyLib;
using DV.CabControls;
using DV.CabControls.Spec;
using DV.InventorySystem;
using DV.ThingTypes;
using AITraffic.Compat;
using AITraffic.Core;
using AITraffic.Driver;
using AITraffic.Fleet;
using AITraffic.Navigation;

namespace AITraffic.Workers.Paperwork
{
    /// <summary>
    /// Manages desk-flush 3D Dispatch Consoles and tabletop Output Trays on every station office desk,
    /// handling 1-click Auto-Fill from Coupled Jobs, non-blocking async route/turnaround/fee preview,
    /// and physical itinerary sheet printing without modal windows or input locks.
    /// </summary>
    // CRITICAL INVARIANT [WRK-15]: Station 3D dispatch consoles never alter vanilla JobValidator behavior, reserve only a clean
    // left-side desk strip on jobBookletSpawnSurface (restoring original PointOnPlane bounds on unload), never run synchronous
    // A* inside OnGUI, and never lock CursorManager, CustomMouseLook, or InputManager.
    public class DispatchConsoleManager
    {
        private static DispatchConsoleManager s_instance;
        public static DispatchConsoleManager Instance
        {
            get
            {
                if (s_instance == null)
                {
                    s_instance = new DispatchConsoleManager();
                }
                return s_instance;
            }
        }

        private static readonly FieldInfo s_jobBookletSpawnSurfaceField = AccessTools.Field(typeof(StationController), "jobBookletSpawnSurface");
        private static readonly FieldInfo s_jobValidatorPrinterField = AccessTools.Field(typeof(JobValidator), "bookletPrinter");
        private static readonly FieldInfo s_printerSoundField = AccessTools.Field(typeof(DV.Printers.PrinterController), "printingSound");

        // Compiled zero-GC field getters for hot StationController.Update Harmony prefix/postfix ([WRK-GATE-1] / D4 idiom).
        private static readonly Func<StationController, bool> s_attemptJobOverviewGenGetter =
            CreateStationFieldGetter<bool>("attemptJobOverviewGeneration");
        private static readonly Func<StationController, StationJobGenerationRange> s_stationRangeGetter =
            CreateStationFieldGetter<StationJobGenerationRange>("stationRange");
        private static readonly Func<StationController, List<JobOverview>> s_spawnedJobOverviewsGetter =
            CreateStationFieldGetter<List<JobOverview>>("spawnedJobOverviews");

        private static Func<StationController, T> CreateStationFieldGetter<T>(string fieldName)
        {
            FieldInfo field = AccessTools.Field(typeof(StationController), fieldName);
            if (field == null)
            {
                return delegate(StationController sc) { return default(T); };
            }
            var param = System.Linq.Expressions.Expression.Parameter(typeof(StationController), "sc");
            return System.Linq.Expressions.Expression.Lambda<Func<StationController, T>>(
                System.Linq.Expressions.Expression.Field(param, field), param).Compile();
        }

        private const float ConsoleWidthMeters = 0.42f;
        private const float ConsoleFaceDepthMeters = 0.34f;
        private const float ConsoleTiltDegrees = 22f;
        private const float OutputTrayWidthMeters = 0.24f;
        private const float OutputTrayDepthMeters = 0.31f;
        private const float ConsoleToTrayGapMeters = 0.02f;
        private const float CombinedUnitWidthMeters = ConsoleWidthMeters + ConsoleToTrayGapMeters + OutputTrayWidthMeters; // 0.68m
        private const float BookletClearanceMarginMeters = 0.16f;

        private struct SavedSurfaceBounds
        {
            public Vector3 OriginalLocalPosition;
            public float OriginalXSize;
            public float OriginalZSize;
        }

        private static readonly float[] DwellPresets = { 5f, 30f, 60f, 120f, -1f };

        private enum ConsoleButtonAction
        {
            LocoPrev,
            LocoNext,
            ToggleAllValley,
            Refresh,
            AutoFill,
            StopPrev,
            StopNext,
            AddStop,
            RemoveStop,
            StationPrev,
            StationNext,
            TrackPrev,
            TrackNext,
            CycleDwell,
            SetOutDec,
            SetOutInc,
            PrintSheet
        }

        private sealed class StationConsoleInstance
        {
            public StationController Station;
            public PointOnPlane Surface;
            public GameObject RootGo;
            public Transform ConsoleTransform;
            public Transform OutputTrayAnchor;
            public MeshRenderer ScreenRenderer;
            public Material ScreenMaterial;
            public Texture2D ScreenTexture;
            public Material AllValleyButtonMat;
            public Material PrintButtonMat;
            public bool HasVerifiedDeskSurface;
            public float VerifiedTableTopY;
            public float UnitLeftZ;
            public float ReservedBoundaryZ;
            public float UsableRightEdgeZ;
            public float ReservedSurfaceZSize;
            public float LastReseatAttemptTime;
            public readonly List<DispatchConsoleButtonTrigger> Triggers = new List<DispatchConsoleButtonTrigger>();
        }

        // CRITICAL INVARIANT [WRK-15]: Run before BookletOrganizer.UpdatePatch.Prefix and vanilla StationController.Update()
        // so jobBookletSpawnSurface is reserved and console desk pose is verified before any JobOverview spawns.
        [HarmonyPatch(typeof(StationController), "Update")]
        public static class StationController_Update_BookletSurfacePatch
        {
            [HarmonyPriority(Priority.First)]
            public static void Prefix(StationController __instance, out int __state)
            {
                __state = -1;
                if (__instance == null || __instance.logicStation == null || !Main.Enabled) return;
                if (WorldStreamingInit.Instance == null || !AStartGameData.carsAndJobsLoadingFinished) return;
                if (!s_attemptJobOverviewGenGetter(__instance)) return;

                StationJobGenerationRange range = s_stationRangeGetter(__instance);
                if (range == null || !range.IsPlayerInRangeForBookletGeneration(range.PlayerSqrDistanceFromStationOffice))
                {
                    return;
                }

                Instance.EnsureStationSurfaceReadyForBooklets(__instance);
                List<JobOverview> overviews = s_spawnedJobOverviewsGetter(__instance);
                __state = overviews != null ? overviews.Count : 0;
            }

            public static void Postfix(StationController __instance, int __state)
            {
                if (__state < 0 || __instance == null || !Main.Enabled) return;
                if (WorldStreamingInit.Instance == null || !AStartGameData.carsAndJobsLoadingFinished) return;

                List<JobOverview> overviews = s_spawnedJobOverviewsGetter(__instance);
                if (overviews != null && overviews.Count > __state)
                {
                    Instance.EnforceBookletClearanceAfterSpawn(__instance);
                }
            }
        }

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

        private readonly Dictionary<StationController, StationConsoleInstance> _spawnedConsoles = new Dictionary<StationController, StationConsoleInstance>();
        private readonly Dictionary<string, Texture2D> _sharedButtonTextures = new Dictionary<string, Texture2D>();
        private readonly Dictionary<StationController, int> _printStackCounters = new Dictionary<StationController, int>();
        private readonly Dictionary<PointOnPlane, SavedSurfaceBounds> _originalSurfaceBounds = new Dictionary<PointOnPlane, SavedSurfaceBounds>();
        private readonly List<Material> _deskMaterials = new List<Material>();
        private readonly List<Texture2D> _deskTextures = new List<Texture2D>();
        private float _deskScanTimer;

        // Active 3D console state
        private StationConsoleInstance _activeConsole;
        private StationController _openedFromStation;
        private int _activeStopIndex;
        private bool _activeConsoleScreenDirty;
        private float _proximityScanTimer;
        private float _liveRedrawTimer;
        private int _pendingAnimTick;
        private AudioClip _cachedButtonClickClip;

        // Selection state
        private readonly List<TrainCar> _eligibleLocos = new List<TrainCar>();
        private int _selectedLocoIndex;
        private bool _showAllValleyLocos;
        private readonly List<StationController> _validStations = new List<StationController>();
        private readonly List<PlannerLegEntry> _legs = new List<PlannerLegEntry>();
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
        private System.Threading.Tasks.Task<DestinationReverseShovePlan> _previewNextLegDestShoveTask;
        private RailPath _previewNextLegFallbackPath;
        private bool _previewPathTriedReverse;
        private RailTrack _previewTargetTrack;
        private bool _previewLegIsAuto;

        private GUIStyle _windowStyle;
        private GUIStyle _labelStyle;
        private bool _stylesReady;

        private DispatchConsoleManager() { }

        public bool IsPlannerOpen { get { return false; } }

        public static void InitializeForWorld()
        {
            if (s_instance == null)
            {
                s_instance = new DispatchConsoleManager();
            }
            s_instance._deskScanTimer = 0f;
            s_instance._proximityScanTimer = 0f;
            s_instance.EnsureConsolesSpawned();
        }

        public static void ResetForWorldUnload()
        {
            if (s_instance == null) return;
            s_instance.DestroyAllConsoles();
            s_instance.ClearAsyncPreview();
            s_instance._activeConsole = null;
            s_instance._openedFromStation = null;
            s_instance._cachedButtonClickClip = null;
        }

        public void Update(float deltaTime)
        {
            if (!Main.IsWorldFullyLoaded) return;

            _deskScanTimer -= deltaTime;
            if (_deskScanTimer <= 0f)
            {
                EnsureConsolesSpawned();
                _deskScanTimer = HasNearbyUnverifiedConsole() ? 1.0f : 5.0f;
            }

            _proximityScanTimer -= deltaTime;
            if (_proximityScanTimer <= 0f && PlayerManager.PlayerTransform != null)
            {
                _proximityScanTimer = 0.5f;
                Vector3 playerPos = PlayerManager.PlayerTransform.position;
                StationConsoleInstance nearest = null;
                float bestSqr = 12f * 12f;
                foreach (var kvp in _spawnedConsoles)
                {
                    StationConsoleInstance inst = kvp.Value;
                    if (inst == null || inst.RootGo == null || inst.ConsoleTransform == null) continue;
                    float sqr = (inst.ConsoleTransform.position - playerPos).sqrMagnitude;
                    if (sqr < bestSqr)
                    {
                        bestSqr = sqr;
                        nearest = inst;
                    }
                }

                if (nearest != null && nearest != _activeConsole)
                {
                    bool switchNow = (_activeConsole == null || _activeConsole.ConsoleTransform == null)
                        || bestSqr < (_activeConsole.ConsoleTransform.position - playerPos).sqrMagnitude;
                    if (switchNow)
                    {
                        ActivateConsole(nearest);
                    }
                }
            }

            if (_activeConsole == null || _activeConsole.RootGo == null) return;

            UpdateAsyncPreview();

            if (_activeConsoleScreenDirty)
            {
                _activeConsoleScreenDirty = false;
                RefreshConsoleDisplay(_activeConsole);
            }

            if (PlayerManager.PlayerTransform != null && _activeConsole.ConsoleTransform != null)
            {
                float distSqr = (PlayerManager.PlayerTransform.position - _activeConsole.ConsoleTransform.position).sqrMagnitude;
                if (distSqr <= 8f * 8f)
                {
                    _liveRedrawTimer -= deltaTime;
                    if (_liveRedrawTimer <= 0f)
                    {
                        _liveRedrawTimer = _previewPending ? 0.6f : 2.0f;
                        if (_previewPending)
                        {
                            _pendingAnimTick = (_pendingAnimTick + 1) % 3;
                        }
                        RefreshConsoleDisplay(_activeConsole);
                    }
                }
            }
        }

        public void DrawGUI()
        {
            if (!Main.IsWorldFullyLoaded) return;

            DrawCabHoldingPrompt();
        }

        private void DrawCabHoldingPrompt()
        {
            if (PlayerManager.Car == null) return;
            ItinerarySheet held = ItinerarySheet.FindHeldOrPocketDraftSheet(PlayerManager.Car);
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

        public void OpenPlannerRemote(TrainCar preferredLoco = null)
        {
            EnsureConsolesSpawned();

            Vector3 refPos = PlayerManager.PlayerTransform != null
                ? PlayerManager.PlayerTransform.position
                : (preferredLoco != null ? preferredLoco.transform.position : Vector3.zero);

            StationConsoleInstance nearest = null;
            float bestSqr = float.MaxValue;
            foreach (var kvp in _spawnedConsoles)
            {
                StationConsoleInstance inst = kvp.Value;
                if (inst == null || inst.RootGo == null || inst.ConsoleTransform == null) continue;
                float sqr = (inst.ConsoleTransform.position - refPos).sqrMagnitude;
                if (sqr < bestSqr)
                {
                    bestSqr = sqr;
                    nearest = inst;
                }
            }

            if (nearest == null)
            {
                if (WorkerManager.Instance != null)
                {
                    WorkerManager.Instance.ShowToast(
                        "No station office 3D Dispatch Console is active yet — walk into any station office.",
                        "[AI Worker Dispatch]", 6f, playWarningSound: true);
                }
                return;
            }

            if (preferredLoco != null && nearest.Station != null
                && (preferredLoco.transform.position - nearest.Station.transform.position).sqrMagnitude > 600f * 600f)
            {
                _showAllValleyLocos = true;
            }

            ActivateConsole(nearest, preferredLoco);

            if (WorkerManager.Instance != null)
            {
                string locoId = preferredLoco != null ? ModCompatManager.GetCarId(preferredLoco) : "locomotive";
                string yardId = (nearest.Station != null && nearest.Station.stationInfo != null) ? nearest.Station.stationInfo.YardID : "Station";
                WorkerManager.Instance.ShowToast(
                    string.Format("Selected {0} on {1} Office 3D Dispatch Console — use the console buttons to plan & print.", locoId, yardId),
                    "[AI Worker Dispatch]", 7f);
            }
        }

        private void ActivateConsole(StationConsoleInstance console, TrainCar preferredLoco = null)
        {
            if (console == null) return;
            if (!console.HasVerifiedDeskSurface)
            {
                TryReseatConsoleOnDesk(console);
            }
            StationConsoleInstance prev = _activeConsole;
            _activeConsole = console;
            _openedFromStation = console.Station;

            if (prev != null && prev != console && prev.RootGo != null)
            {
                RefreshConsoleDisplay(prev);
            }

            RefreshValidStations();
            RefreshEligibleLocos(preferredLoco ?? _cachedConsistLoco ?? PlayerManager.Car ?? PlayerManager.LastLoco);

            if (_legs.Count == 0)
            {
                AddDefaultLeg();
            }
            _activeStopIndex = Mathf.Clamp(_activeStopIndex, 0, Mathf.Max(0, _legs.Count - 1));
            _plannerNote = string.Empty;
            _liveRedrawTimer = 0.6f;

            MarkPreviewDirty();
            _activeConsoleScreenDirty = false;
            RefreshConsoleDisplay(console);
        }

        private void HandleConsoleButton(StationConsoleInstance console, ConsoleButtonAction action)
        {
            if (console == null) return;
            if (_activeConsole != console)
            {
                ActivateConsole(console);
                return;
            }

            _plannerNote = string.Empty;
            if (_legs.Count == 0) AddDefaultLeg();
            _activeStopIndex = Mathf.Clamp(_activeStopIndex, 0, Mathf.Max(0, _legs.Count - 1));

            switch (action)
            {
                case ConsoleButtonAction.LocoPrev:
                    if (_eligibleLocos.Count > 0)
                    {
                        _selectedLocoIndex = (_selectedLocoIndex - 1 + _eligibleLocos.Count) % _eligibleLocos.Count;
                        OnSelectedLocoChanged();
                    }
                    else
                    {
                        _plannerNote = "NO ELIGIBLE LOCOS FOUND - TRY [ALL VALLEY]";
                    }
                    break;

                case ConsoleButtonAction.LocoNext:
                    if (_eligibleLocos.Count > 0)
                    {
                        _selectedLocoIndex = (_selectedLocoIndex + 1) % _eligibleLocos.Count;
                        OnSelectedLocoChanged();
                    }
                    else
                    {
                        _plannerNote = "NO ELIGIBLE LOCOS FOUND - TRY [ALL VALLEY]";
                    }
                    break;

                case ConsoleButtonAction.ToggleAllValley:
                    _showAllValleyLocos = !_showAllValleyLocos;
                    RefreshEligibleLocos(_cachedConsistLoco);
                    _plannerNote = _showAllValleyLocos ? "SHOWING ALL VALLEY LOCOMOTIVES" : "FILTERING LOCOMOTIVES WITHIN 600M";
                    break;

                case ConsoleButtonAction.Refresh:
                    RefreshValidStations();
                    RefreshEligibleLocos(_cachedConsistLoco);
                    _plannerNote = "REFRESHED YARD LOCOS & ROUTES";
                    break;

                case ConsoleButtonAction.AutoFill:
                    AutoFillFromCoupledJobs();
                    _activeStopIndex = 0;
                    break;

                case ConsoleButtonAction.StopPrev:
                    if (_legs.Count > 0)
                    {
                        _activeStopIndex = (_activeStopIndex - 1 + _legs.Count) % _legs.Count;
                    }
                    break;

                case ConsoleButtonAction.StopNext:
                    if (_legs.Count > 0)
                    {
                        _activeStopIndex = (_activeStopIndex + 1) % _legs.Count;
                    }
                    break;

                case ConsoleButtonAction.AddStop:
                    if (_legs.Count < 6 && _validStations.Count > 0)
                    {
                        AddDefaultLeg();
                        _activeStopIndex = _legs.Count - 1;
                    }
                    else
                    {
                        _plannerNote = "MAX 6 STOPS PER ITINERARY";
                    }
                    break;

                case ConsoleButtonAction.RemoveStop:
                    if (_legs.Count > 1)
                    {
                        _legs.RemoveAt(_activeStopIndex);
                        _activeStopIndex = Mathf.Clamp(_activeStopIndex, 0, _legs.Count - 1);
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
                    else
                    {
                        _plannerNote = "MINIMUM 1 STOP REQUIRED";
                    }
                    break;

                case ConsoleButtonAction.StationPrev:
                    if (_legs.Count > 0 && _validStations.Count > 0)
                    {
                        PlannerLegEntry leg = _legs[_activeStopIndex];
                        leg.StationIndex = (leg.StationIndex - 1 + _validStations.Count) % _validStations.Count;
                        leg.TrackIndex = -1;
                        MarkPreviewDirty();
                    }
                    break;

                case ConsoleButtonAction.StationNext:
                    if (_legs.Count > 0 && _validStations.Count > 0)
                    {
                        PlannerLegEntry leg = _legs[_activeStopIndex];
                        leg.StationIndex = (leg.StationIndex + 1) % _validStations.Count;
                        leg.TrackIndex = -1;
                        MarkPreviewDirty();
                    }
                    break;

                case ConsoleButtonAction.TrackPrev:
                    if (_legs.Count > 0 && _validStations.Count > 0)
                    {
                        PlannerLegEntry leg = _legs[_activeStopIndex];
                        StationController st = (leg.StationIndex >= 0 && leg.StationIndex < _validStations.Count) ? _validStations[leg.StationIndex] : null;
                        List<RailTrack> tracks = (st != null && st.AllStationTracks != null) ? st.AllStationTracks : null;
                        int trkCount = tracks != null ? tracks.Count : 0;
                        leg.TrackIndex--;
                        if (leg.TrackIndex < -1) leg.TrackIndex = trkCount - 1;
                        MarkPreviewDirty();
                    }
                    break;

                case ConsoleButtonAction.TrackNext:
                    if (_legs.Count > 0 && _validStations.Count > 0)
                    {
                        PlannerLegEntry leg = _legs[_activeStopIndex];
                        StationController st = (leg.StationIndex >= 0 && leg.StationIndex < _validStations.Count) ? _validStations[leg.StationIndex] : null;
                        List<RailTrack> tracks = (st != null && st.AllStationTracks != null) ? st.AllStationTracks : null;
                        int trkCount = tracks != null ? tracks.Count : 0;
                        leg.TrackIndex++;
                        if (leg.TrackIndex >= trkCount) leg.TrackIndex = -1;
                        MarkPreviewDirty();
                    }
                    break;

                case ConsoleButtonAction.CycleDwell:
                    if (_activeStopIndex < _legs.Count - 1)
                    {
                        _legs[_activeStopIndex].DwellSeconds = NextDwellPreset(_legs[_activeStopIndex].DwellSeconds);
                    }
                    else
                    {
                        _plannerNote = "FINAL STOP IS TERMINUS";
                    }
                    break;

                case ConsoleButtonAction.SetOutDec:
                    if (_activeStopIndex < _legs.Count - 1)
                    {
                        PlannerLegEntry leg = _legs[_activeStopIndex];
                        if (leg.SetOutCutCount > 0)
                        {
                            leg.SetOutCutCount--;
                            MarkPreviewDirty();
                        }
                    }
                    else
                    {
                        _plannerNote = "FINAL STOP CANNOT SET-OUT";
                    }
                    break;

                case ConsoleButtonAction.SetOutInc:
                    if (_activeStopIndex < _legs.Count - 1)
                    {
                        int usedSetOuts = 0;
                        for (int i = 0; i < _legs.Count - 1; i++)
                        {
                            usedSetOuts += _legs[i].SetOutCutCount;
                        }
                        int availMore = Mathf.Max(0, _cachedTrailingWagonCount - usedSetOuts);
                        if (availMore > 0)
                        {
                            _legs[_activeStopIndex].SetOutCutCount++;
                            MarkPreviewDirty();
                        }
                        else
                        {
                            _plannerNote = "NO REMAINING TRAILING WAGONS TO SET-OUT";
                        }
                    }
                    else
                    {
                        _plannerNote = "FINAL STOP CANNOT SET-OUT";
                    }
                    break;

                case ConsoleButtonAction.PrintSheet:
                    if (_previewReady && !_previewPending && _cachedConsistLoco != null && _legs.Count > 0)
                    {
                        PrintCurrentItinerarySheet();
                    }
                    else
                    {
                        _plannerNote = _previewPending
                            ? "WAIT: CALCULATING ROUTE..."
                            : (!string.IsNullOrEmpty(_previewError) ? _previewError : "NO VALID ROUTE READY");
                    }
                    break;
            }

            _activeConsoleScreenDirty = false;
            RefreshConsoleDisplay(console);
        }

        private void RefreshConsoleDisplay(StationConsoleInstance console)
        {
            if (console == null || console.ScreenTexture == null) return;

            string yardId = (console.Station != null && console.Station.stationInfo != null) ? console.Station.stationInfo.YardID : "YARD";
            string stName = (console.Station != null && console.Station.stationInfo != null) ? console.Station.stationInfo.Name : "Station";
            bool isStandby = (console != _activeConsole);

            var snap = new ConsoleScreenSnapshot
            {
                StationYardId = yardId,
                StationName = stName,
                IsStandby = isStandby,
                ShowAllValley = _showAllValleyLocos,
                PendingDotFrame = _pendingAnimTick
            };

            if (!isStandby)
            {
                if (_eligibleLocos.Count == 0 || _cachedConsistLoco == null)
                {
                    snap.LocoHeader = _showAllValleyLocos
                        ? "NONE AVAILABLE IN VALLEY"
                        : "NONE IN 600M - PRESS [ALL VALLEY]";
                    snap.ConsistSummary = "COUPLE OR APPROACH A SUPPORTED LOCOMOTIVE, THEN PRESS [REFRESH]";
                }
                else
                {
                    int displayIdx = Mathf.Clamp(_selectedLocoIndex, 0, _eligibleLocos.Count - 1) + 1;
                    snap.LocoHeader = string.Format("{0} ({1}) [{2}/{3}]",
                        ModCompatManager.GetCarId(_cachedConsistLoco), _cachedConsistLoco.carType, displayIdx, _eligibleLocos.Count);
                    string origYard = (_cachedOriginStation != null && _cachedOriginStation.stationInfo != null) ? _cachedOriginStation.stationInfo.YardID : "OPEN";
                    string origTrk = _cachedOriginTrack != null ? _cachedOriginTrack.name : "OFF-TRACK";
                    snap.ConsistSummary = string.Format("ORIGIN: {0} [{1}] | {2}C ({3}W) | {4:F0}M | {5:F0}T",
                        origYard, origTrk, _cachedCarCount, _cachedTrailingWagonCount, _cachedConsistLen, _cachedConsistMass);
                }

                int stopCount = Mathf.Min(_legs.Count, 6);
                var rows = new ConsoleStopRow[stopCount];
                int selStop = Mathf.Clamp(_activeStopIndex, 0, Mathf.Max(0, stopCount - 1));
                for (int i = 0; i < stopCount; i++)
                {
                    PlannerLegEntry leg = _legs[i];
                    StationController st = (leg.StationIndex >= 0 && leg.StationIndex < _validStations.Count) ? _validStations[leg.StationIndex] : null;
                    bool isFinal = (i == _legs.Count - 1);
                    string stYard = (st != null && st.stationInfo != null) ? st.stationInfo.YardID : "---";
                    string trkLabel = "AUTO";
                    if (leg.TrackIndex >= 0 && st != null && st.AllStationTracks != null && leg.TrackIndex < st.AllStationTracks.Count && st.AllStationTracks[leg.TrackIndex] != null)
                    {
                        trkLabel = st.AllStationTracks[leg.TrackIndex].name;
                    }
                    else if (_previewReady && leg.PreviewResolvedTrack != null)
                    {
                        trkLabel = "A:" + leg.PreviewResolvedTrack.name;
                    }

                    rows[i] = new ConsoleStopRow
                    {
                        Index = i + 1,
                        IsSelected = (i == selStop),
                        IsFinal = isFinal,
                        YardId = stYard,
                        TrackLabel = trkLabel,
                        DwellLabel = leg.DwellSeconds < 0f ? "HOLD" : string.Format("{0:F0}S", leg.DwellSeconds),
                        SetOutCutCount = isFinal ? 0 : leg.SetOutCutCount,
                        HasPreview = _previewReady && leg.PreviewResolvedTrack != null,
                        PreviewDistanceKm = leg.PreviewDistance / 1000f,
                        PreviewFee = leg.PreviewFee
                    };
                }
                snap.Stops = rows;

                if (stopCount > 0)
                {
                    PlannerLegEntry curLeg = _legs[selStop];
                    StationController curSt = (curLeg.StationIndex >= 0 && curLeg.StationIndex < _validStations.Count) ? _validStations[curLeg.StationIndex] : null;
                    string curStName = (curSt != null && curSt.stationInfo != null) ? curSt.stationInfo.Name : "Station";
                    string curYard = (curSt != null && curSt.stationInfo != null) ? curSt.stationInfo.YardID : "---";
                    string curTrk = "AUTO CLEAR SIDING";
                    if (curLeg.TrackIndex >= 0 && curSt != null && curSt.AllStationTracks != null && curLeg.TrackIndex < curSt.AllStationTracks.Count && curSt.AllStationTracks[curLeg.TrackIndex] != null)
                    {
                        RailTrack trk = curSt.AllStationTracks[curLeg.TrackIndex];
                        float len = trk.curve != null ? trk.curve.length : 0f;
                        string stub = WorkerManager.IsDoubleEndedTrack(trk) ? string.Empty : " [STUB]";
                        curTrk = string.Format("{0} ({1:F0}M){2}", trk.name, len, stub);
                    }
                    bool curFinal = (selStop == _legs.Count - 1);
                    string curDwell = curFinal ? "END" : (curLeg.DwellSeconds < 0f ? "HOLD" : string.Format("{0:F0}S", curLeg.DwellSeconds));
                    string curCut = curFinal ? "0C" : string.Format("{0}C", curLeg.SetOutCutCount);
                    snap.ActiveStopDetail = string.Format("EDIT STOP {0}/{1}: {2} [{3}] | TRK: {4} | DWL:{5} | CUT:{6}",
                        selStop + 1, stopCount, curStName, curYard, curTrk, curDwell, curCut);
                }

                snap.PlannerNote = _plannerNote;
                snap.PreviewPending = _previewPending;
                snap.PreviewReady = _previewReady;
                snap.PreviewError = _previewError;
                snap.TurnaroundBadge = WorkerManager.GetTurnaroundPreviewLabel(_previewLeg0Plan);
                snap.TotalDistanceKm = _previewTotalDistance / 1000f;
                snap.TotalFee = _previewTotalFee;
                snap.WalletMoney = Inventory.Instance != null ? Inventory.Instance.PlayerMoney : 0.0;
            }

            ItinerarySheetRenderer.RenderConsoleScreen(console.ScreenTexture, snap);

            if (console.AllValleyButtonMat != null)
            {
                console.AllValleyButtonMat.color = (!isStandby && _showAllValleyLocos)
                    ? new Color(0.20f, 0.72f, 0.82f)
                    : new Color(0.45f, 0.50f, 0.56f);
            }

            if (console.PrintButtonMat != null)
            {
                bool canPrint = !isStandby && _previewReady && !_previewPending && _cachedConsistLoco != null && _legs.Count > 0;
                console.PrintButtonMat.color = canPrint
                    ? new Color(0.22f, 0.85f, 0.42f)
                    : new Color(0.32f, 0.35f, 0.40f);
                if (console.PrintButtonMat.HasProperty("_EmissionColor"))
                {
                    if (canPrint)
                    {
                        console.PrintButtonMat.EnableKeyword("_EMISSION");
                        console.PrintButtonMat.SetColor("_EmissionColor", new Color(0.08f, 0.34f, 0.16f));
                    }
                    else
                    {
                        console.PrintButtonMat.SetColor("_EmissionColor", Color.black);
                    }
                }
            }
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
                    if (ModCompatManager.IsAmbientTrain(car)) continue;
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
                if (AIEngineer.TryExtractHeadEndTractionSet(loco, locoSet, wagons, out unusedA, out unusedB, out unusedTail, out unusedC))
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
            if (!AIEngineer.TryExtractHeadEndTractionSet(_cachedConsistLoco, locoSet, orderedWagons, out unusedA, out unusedB, out unusedTail, out unusedC)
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
            _activeConsoleScreenDirty = true;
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
            _previewNextLegDestShoveTask = null;
            _previewNextLegFallbackPath = null;
            _previewPathTriedReverse = false;
            _previewTargetTrack = null;
            _previewLegIsAuto = false;
            _activeConsoleScreenDirty = true;
        }

        private void UpdateAsyncPreview()
        {
            if (_previewDirty)
            {
                _previewDirty = false;
                StartAsyncPreview();
                _activeConsoleScreenDirty = true;
                return;
            }

            if (!_previewPending) return;

            if (_previewLeg0ForwardTask != null)
            {
                if (!_previewLeg0ForwardTask.IsCompleted) return;
                HandleLeg0ForwardPreviewCompleted();
                _activeConsoleScreenDirty = true;
                return;
            }

            if (_previewLeg0SpurTask != null)
            {
                if (!_previewLeg0SpurTask.IsCompleted) return;
                HandleLeg0SpurPreviewCompleted();
                _activeConsoleScreenDirty = true;
                return;
            }

            if (_previewTurnaroundTask != null)
            {
                if (!_previewTurnaroundTask.IsCompleted) return;
                HandleLeg0TurnaroundPreviewCompleted();
                _activeConsoleScreenDirty = true;
                return;
            }

            if (_previewPathTask != null)
            {
                if (!_previewPathTask.IsCompleted) return;
                HandleNextLegPathPreviewCompleted();
                _activeConsoleScreenDirty = true;
                return;
            }

            if (_previewNextLegDestShoveTask != null)
            {
                if (!_previewNextLegDestShoveTask.IsCompleted) return;
                HandleNextLegDestShovePreviewCompleted();
                _activeConsoleScreenDirty = true;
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
                        _previewError = string.Format("Stop {0}: set-out requires a double-ended track ('{1}' is dead-end).", i + 1, explicitTrk.name);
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

                bool allowLeg0DestShove = !(_legs.Count > 1 && _legs[0].SetOutCutCount > 0);
                if (WorkerManager.Instance.CanAttemptShorterTurnaround(_cachedConsistLoco, _cachedOriginTrack, directPath, allowLeg0DestShove))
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
                if (WorkerManager.Instance.TryResolveWorkerSpurEscape(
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
                if (SignalRegistry.TryGetSwitchBetweenTracks(_previewLeg0SpurStem, spurPath.Tracks[1], out vJunc, out mainBr))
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
            bool allowLeg0DestShove = !(_legs.Count > 1 && _legs[0].SetOutCutCount > 0);
            _previewTurnaroundTask = WorkerManager.Instance.BeginAsyncWorkerTurnaroundSearch(
                _cachedConsistLoco, _cachedOriginTrack, _previewTargetTrack, BuildLeg0PathfinderOptions(), allowOriginRunAround, existingForwardPath, allowLeg0DestShove);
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
            bool destShoveOk = (plan == null || plan.DestinationReverseShove == null || Pathfinder.IsPathContiguous(plan.DestinationReverseShove.ShovePath));
            if (plan == null || !destShoveOk || eff == null || !eff.IsValid || eff.Tracks == null || eff.Tracks.Count < 2)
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
            leg0.PreviewFee = WorkerManager.Instance.CalculateDispatchFee(eff.TotalDistance, _previewProjMass);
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

            // Subtract Stop 1 set-out (if any) matching DispatchWorkerForItinerary cumulative pricing ([WRK-14])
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
            if (!AIEngineer.TryExtractHeadEndTractionSet(_cachedConsistLoco, locoSet, wagons, out unusedA, out unusedB, out unusedTail, out unusedC))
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

            PlannerLegEntry curLeg = _legs[_previewLegCursor];
            bool isSetOut = (_previewLegCursor < _legs.Count - 1 && curLeg.SetOutCutCount > 0);
            bool pathValid = (path != null && path.IsValid && path.Tracks != null && path.Tracks.Count >= 2);

            if (!pathValid && !_previewPathTriedReverse)
            {
                _previewPathTriedReverse = true;
                LaunchLegPathAsync(_previewPrevTrack, _previewTargetTrack, false);
                return;
            }

            if (!isSetOut && (!pathValid || path.TotalDistance > Pathfinder.MinReverseShoveSavingsMeters))
            {
                _previewNextLegFallbackPath = pathValid ? path : null;
                var opts = new PathfinderOptions
                {
                    Requester = _cachedConsistLoco,
                    RequesterTrainset = _cachedConsistLoco != null ? _cachedConsistLoco.trainset : null,
                    ConsistLength = Mathf.Max(12f, _previewProjLen),
                    PreferSpeedOverDistance = true,
                    AvoidOccupiedTracks = true,
                    StrictlyAvoidOccupied = true,
                    PreventPlayerOvertake = false,
                    MaxSearchDistance = 5000000f
                };
                _previewNextLegDestShoveTask = Pathfinder.FindDestinationReverseShoveAsync(
                    _previewPrevTrack, true, _previewProjLen, _previewTargetTrack, opts, _previewNextLegFallbackPath, true);
                return;
            }

            if (!pathValid)
            {
                _previewPending = false;
                _previewError = string.Format("Stop {0}: no clear route to '{1}'.", _previewLegCursor + 1, _previewTargetTrack != null ? _previewTargetTrack.name : "destination");
                return;
            }

            CommitNextLegPreviewPath(path);
        }

        private void HandleNextLegDestShovePreviewCompleted()
        {
            DestinationReverseShovePlan dsPlan = (_previewNextLegDestShoveTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                ? _previewNextLegDestShoveTask.Result
                : null;
            _previewNextLegDestShoveTask = null;
            RailPath fallback = _previewNextLegFallbackPath;
            _previewNextLegFallbackPath = null;

            RailPath chosenPath = (dsPlan != null && Pathfinder.ShouldPreferDestinationReverseShoveOverForward(fallback, dsPlan))
                ? dsPlan.ApproachPath
                : fallback;

            if (chosenPath == null || !chosenPath.IsValid || chosenPath.Tracks == null || chosenPath.Tracks.Count < 2)
            {
                _previewPending = false;
                _previewError = string.Format("Stop {0}: no clear route to '{1}'.", _previewLegCursor + 1, _previewTargetTrack != null ? _previewTargetTrack.name : "destination");
                return;
            }

            CommitNextLegPreviewPath(chosenPath);
        }

        private void CommitNextLegPreviewPath(RailPath path)
        {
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
            if (!_previewReady || _previewPending || _cachedConsistLoco == null || _legs.Count == 0) return;

            var data = new ItinerarySheetData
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
            ResolveSheetSpawnPose(_activeConsole, out spawnPos, out spawnRot);

            ItinerarySheet spawned = ItinerarySheet.Spawn(data, spawnPos, spawnRot, false);
            if (spawned != null)
            {
                PlayOfficePrinterSound(spawnPos);
                _plannerNote = string.Format("PRINTED SHEET #{0} TO OUTPUT TRAY!", data.SheetId);
                _activeConsoleScreenDirty = true;
                if (WorkerManager.Instance != null)
                {
                    WorkerManager.Instance.ShowToast(
                        string.Format("Printed Sheet #{0} for {1} onto Output Tray ({2} stop(s), est. ${3:N0} paid on activation).",
                            data.SheetId, data.LocoId, data.Legs.Count, data.EstimatedTotalFee),
                        "[AI Worker Paperwork]", 7f);
                }
            }
        }

        private void ResolveSheetSpawnPose(StationConsoleInstance console, out Vector3 spawnPos, out Quaternion spawnRot)
        {
            int stackIdx = 0;
            StationController station = console != null ? console.Station : _openedFromStation;
            if (station != null)
            {
                int cur;
                _printStackCounters.TryGetValue(station, out cur);
                stackIdx = cur % 5;
                _printStackCounters[station] = cur + 1;
            }

            if (console != null && console.OutputTrayAnchor != null)
            {
                Transform tray = console.OutputTrayAnchor;
                spawnPos = tray.position + tray.up * (0.006f + 0.007f * stackIdx);
                spawnRot = tray.rotation * Quaternion.Euler(0f, -2.5f + 1.25f * stackIdx, 0f);
                return;
            }

            Transform playerT = PlayerManager.PlayerTransform;
            if (playerT != null)
            {
                spawnPos = playerT.position + playerT.forward * 0.75f + Vector3.up * 1.15f;
                Vector3 flatFwd = Vector3.ProjectOnPlane(playerT.forward, Vector3.up);
                spawnRot = flatFwd.sqrMagnitude > 0.001f
                    ? Quaternion.LookRotation(flatFwd.normalized, Vector3.up)
                    : Quaternion.identity;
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

        private bool HasNearbyUnverifiedConsole()
        {
            if (PlayerManager.PlayerTransform == null) return false;
            Vector3 playerPos = PlayerManager.PlayerTransform.position;
            foreach (var kvp in _spawnedConsoles)
            {
                StationConsoleInstance inst = kvp.Value;
                if (inst == null || inst.RootGo == null || inst.ConsoleTransform == null || inst.HasVerifiedDeskSurface) continue;
                if ((inst.ConsoleTransform.position - playerPos).sqrMagnitude <= 250f * 250f)
                {
                    return true;
                }
            }
            return false;
        }

        private void EnsureConsolesSpawned()
        {
            if (StationController.allStations == null || s_jobBookletSpawnSurfaceField == null) return;

            bool hasPlayer = PlayerManager.PlayerTransform != null;
            Vector3 playerPos = hasPlayer ? PlayerManager.PlayerTransform.position : Vector3.zero;

            for (int i = 0; i < StationController.allStations.Count; i++)
            {
                StationController station = StationController.allStations[i];
                if (station == null || station.stationInfo == null) continue;

                StationConsoleInstance existing;
                if (_spawnedConsoles.TryGetValue(station, out existing))
                {
                    if (existing != null && existing.RootGo != null)
                    {
                        if (!existing.HasVerifiedDeskSurface
                            && (!hasPlayer || existing.ConsoleTransform == null || (existing.ConsoleTransform.position - playerPos).sqrMagnitude <= 250f * 250f))
                        {
                            TryReseatConsoleOnDesk(existing);
                        }
                        continue;
                    }
                    if (existing != null)
                    {
                        if (existing.ScreenTexture != null) UnityEngine.Object.Destroy(existing.ScreenTexture);
                        if (existing.ScreenMaterial != null) UnityEngine.Object.Destroy(existing.ScreenMaterial);
                    }
                    _spawnedConsoles.Remove(station);
                }

                PointOnPlane surface = s_jobBookletSpawnSurfaceField.GetValue(station) as PointOnPlane;
                if (surface == null || !surface.gameObject.activeInHierarchy) continue;

                StationConsoleInstance console = CreateConsoleForStation(station, surface);
                if (console != null)
                {
                    _spawnedConsoles[station] = console;
                }
            }
        }

        private void EnsureStationSurfaceReadyForBooklets(StationController station)
        {
            if (station == null) return;

            StationConsoleInstance existing;
            if (_spawnedConsoles.TryGetValue(station, out existing) && existing != null && existing.RootGo != null)
            {
                if (!existing.HasVerifiedDeskSurface)
                {
                    if (existing.LastReseatAttemptTime <= 0f || Time.time - existing.LastReseatAttemptTime >= 0.25f)
                    {
                        TryReseatConsoleOnDesk(existing);
                    }
                }
                else if (existing.Surface != null && Mathf.Abs(existing.Surface.zSize - existing.ReservedSurfaceZSize) > 0.005f)
                {
                    SavedSurfaceBounds origBounds;
                    if (_originalSurfaceBounds.TryGetValue(existing.Surface, out origBounds))
                    {
                        float effectiveRightEdgeZ;
                        existing.ReservedBoundaryZ = ReserveBookletSurfaceStrip(existing.Surface, origBounds, existing.UnitLeftZ, existing.UsableRightEdgeZ, out effectiveRightEdgeZ);
                        existing.UsableRightEdgeZ = effectiveRightEdgeZ;
                        existing.ReservedSurfaceZSize = existing.Surface.zSize;
                    }
                }
                return;
            }

            if (s_jobBookletSpawnSurfaceField == null) return;
            PointOnPlane surface = s_jobBookletSpawnSurfaceField.GetValue(station) as PointOnPlane;
            if (surface == null || !surface.gameObject.activeInHierarchy) return;

            StationConsoleInstance created = CreateConsoleForStation(station, surface);
            if (created != null)
            {
                _spawnedConsoles[station] = created;
            }
        }

        private void EnforceBookletClearanceAfterSpawn(StationController station)
        {
            if (station == null) return;
            StationConsoleInstance console;
            if (!_spawnedConsoles.TryGetValue(station, out console) || console == null || console.Surface == null) return;

            if (!console.HasVerifiedDeskSurface)
            {
                TryReseatConsoleOnDesk(console);
                return;
            }

            SavedSurfaceBounds origBounds;
            if (_originalSurfaceBounds.TryGetValue(console.Surface, out origBounds))
            {
                RelocateOverlappingBooklets(console, origBounds);
            }
        }

        private void TryReseatConsoleOnDesk(StationConsoleInstance console)
        {
            if (console == null || console.RootGo == null || console.Station == null) return;
            PointOnPlane surface = console.Surface ?? (s_jobBookletSpawnSurfaceField != null ? s_jobBookletSpawnSurfaceField.GetValue(console.Station) as PointOnPlane : null);
            if (surface == null || !surface.gameObject.activeInHierarchy) return;
            console.Surface = surface;
            console.LastReseatAttemptTime = Time.time;

            SavedSurfaceBounds origBounds;
            if (!_originalSurfaceBounds.TryGetValue(surface, out origBounds))
            {
                origBounds = new SavedSurfaceBounds
                {
                    OriginalLocalPosition = surface.transform.localPosition,
                    OriginalXSize = surface.xSize,
                    OriginalZSize = surface.zSize
                };
                _originalSurfaceBounds[surface] = origBounds;
            }
            else
            {
                surface.transform.localPosition = origBounds.OriginalLocalPosition;
                surface.xSize = origBounds.OriginalXSize;
                surface.zSize = origBounds.OriginalZSize;
            }

            float unitLeftZ;
            float usableRightEdgeZ;
            float verifiedTableTopY;
            bool verifiedDeskSurface;
            Vector3 worldPos = FindConsoleDeskPose(surface, origBounds, out unitLeftZ, out usableRightEdgeZ, out verifiedTableTopY, out verifiedDeskSurface);
            if (verifiedDeskSurface)
            {
                console.RootGo.transform.position = worldPos;
                console.RootGo.transform.rotation = ResolveDeskConsoleRotation(surface);
                console.HasVerifiedDeskSurface = true;
                console.VerifiedTableTopY = verifiedTableTopY;
            }

            float effectiveRightEdgeZ;
            float reservedBoundaryZ = ReserveBookletSurfaceStrip(surface, origBounds, unitLeftZ, usableRightEdgeZ, out effectiveRightEdgeZ);
            console.UnitLeftZ = unitLeftZ;
            console.ReservedBoundaryZ = reservedBoundaryZ;
            console.UsableRightEdgeZ = effectiveRightEdgeZ;
            console.ReservedSurfaceZSize = surface.zSize;
            RelocateOverlappingBooklets(console, origBounds);
        }

        private static Quaternion ResolveDeskConsoleRotation(PointOnPlane surface)
        {
            Vector3 deskBack = Vector3.ProjectOnPlane(surface.transform.right, Vector3.up);
            if (deskBack.sqrMagnitude > 0.0001f)
            {
                return Quaternion.LookRotation(deskBack.normalized, Vector3.up);
            }
            return surface.transform.rotation * Quaternion.Euler(0f, 90f, 0f);
        }

        private static bool IsIgnoredDeskProbeCollider(Collider col)
        {
            if (col == null) return true;
            if (col is CharacterController) return true;
            if (PlayerManager.PlayerTransform != null && col.transform.IsChildOf(PlayerManager.PlayerTransform)) return true;
            if (col.GetComponentInParent<TrainCar>() != null
                || col.GetComponentInParent<ItemBase>() != null
                || col.GetComponentInParent<JobOverview>() != null
                || col.GetComponentInParent<ItinerarySheet>() != null)
            {
                return true;
            }

            Transform t = col.transform;
            while (t != null)
            {
                if (t.name.StartsWith("AITraffic_DispatchConsole_", StringComparison.Ordinal))
                {
                    return true;
                }
                t = t.parent;
            }
            return false;
        }

        private static bool TryRaycastDeskSurface(Vector3 worldPoint, float surfaceY, out Vector3 hitPoint)
        {
            hitPoint = worldPoint;
            RaycastHit[] hits = Physics.RaycastAll(worldPoint + Vector3.up * 0.35f, Vector3.down, 0.90f, ~0, QueryTriggerInteraction.Ignore);
            if (hits == null || hits.Length == 0) return false;

            Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
            for (int h = 0; h < hits.Length; h++)
            {
                Collider col = hits[h].collider;
                if (IsIgnoredDeskProbeCollider(col)) continue;
                if (hits[h].normal.y < 0.90f) continue;

                float hitY = hits[h].point.y;
                if (hitY <= surfaceY + 0.12f && hitY >= surfaceY - 0.50f)
                {
                    hitPoint = hits[h].point;
                    return true;
                }
            }
            return false;
        }

        private static bool TryRaycastDeskAtTableHeight(Vector3 worldPoint, float tableTopY, out Vector3 hitPoint)
        {
            hitPoint = worldPoint;
            RaycastHit[] hits = Physics.RaycastAll(new Vector3(worldPoint.x, tableTopY + 0.20f, worldPoint.z), Vector3.down, 0.35f, ~0, QueryTriggerInteraction.Ignore);
            if (hits == null || hits.Length == 0) return false;

            Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
            for (int h = 0; h < hits.Length; h++)
            {
                Collider col = hits[h].collider;
                if (IsIgnoredDeskProbeCollider(col)) continue;
                if (hits[h].normal.y < 0.90f) continue;

                if (Mathf.Abs(hits[h].point.y - tableTopY) <= 0.03f)
                {
                    hitPoint = hits[h].point;
                    return true;
                }
            }
            return false;
        }

        private static bool IsWallClearAlongBox(Vector3 center, Vector3 halfExtents, Vector3 deskBack, Quaternion orientation, float castDist)
        {
            RaycastHit[] hits = Physics.BoxCastAll(center, halfExtents, deskBack, orientation, castDist, ~0, QueryTriggerInteraction.Ignore);
            if (hits == null || hits.Length == 0) return true;

            for (int i = 0; i < hits.Length; i++)
            {
                if (IsIgnoredDeskProbeCollider(hits[i].collider))
                {
                    continue;
                }
                return false;
            }
            return true;
        }

        private static bool HasBackWallClearance(Vector3 deskPoint, Vector3 deskBack, Vector3 deskRight, float requiredBackDist)
        {
            Quaternion orientation = Quaternion.LookRotation(deskBack, Vector3.up);
            float pullback = 0.04f;
            float castDist = pullback + requiredBackDist;

            // 1. Low-profile desk-flush console volume (x: [-0.21, +0.21], y: [0.02, 0.155])
            Vector3 consoleCenter = deskPoint + Vector3.up * 0.088f - deskBack * pullback;
            Vector3 consoleHalfExtents = new Vector3(ConsoleWidthMeters * 0.5f, 0.068f, 0.01f);
            if (!IsWallClearAlongBox(consoleCenter, consoleHalfExtents, deskBack, orientation, castDist))
            {
                return false;
            }

            // 2. Flush tabletop Output Tray volume (x: [+0.23, +0.47], y: [0.02, 0.045])
            Vector3 trayCenter = deskPoint + deskRight * 0.35f + Vector3.up * 0.032f - deskBack * pullback;
            Vector3 trayHalfExtents = new Vector3(OutputTrayWidthMeters * 0.5f, 0.012f, 0.01f);
            return IsWallClearAlongBox(trayCenter, trayHalfExtents, deskBack, orientation, castDist);
        }

        private static bool HasConsoleVolumeClearance(Vector3 deskPoint, Vector3 deskBack, Vector3 deskRight)
        {
            Quaternion orientation = Quaternion.LookRotation(deskBack, Vector3.up);
            Vector3 consoleCenter = deskPoint + Vector3.up * 0.085f;
            Vector3 consoleHalf = new Vector3(ConsoleWidthMeters * 0.5f - 0.01f, 0.065f, 0.14f);
            Collider[] hits = Physics.OverlapBox(consoleCenter, consoleHalf, orientation, ~0, QueryTriggerInteraction.Ignore);
            if (hits != null)
            {
                for (int i = 0; i < hits.Length; i++)
                {
                    if (!IsIgnoredDeskProbeCollider(hits[i])) return false;
                }
            }

            Vector3 trayCenter = deskPoint + deskRight * 0.35f + Vector3.up * 0.030f;
            Vector3 trayHalf = new Vector3(OutputTrayWidthMeters * 0.5f - 0.01f, 0.010f, OutputTrayDepthMeters * 0.5f - 0.01f);
            hits = Physics.OverlapBox(trayCenter, trayHalf, orientation, ~0, QueryTriggerInteraction.Ignore);
            if (hits != null)
            {
                for (int i = 0; i < hits.Length; i++)
                {
                    if (!IsIgnoredDeskProbeCollider(hits[i])) return false;
                }
            }
            return true;
        }

        private static bool HasRightDeskBookletClearance(Vector3 deskPoint, float tableTopY, Vector3 deskBack, float surfaceXSize)
        {
            Quaternion orientation = Quaternion.LookRotation(deskBack, Vector3.up);
            float halfDepth = Mathf.Clamp(surfaceXSize * 0.35f, 0.12f, 0.22f);
            Vector3 center = new Vector3(deskPoint.x, tableTopY + 0.12f, deskPoint.z);
            Vector3 halfExtents = new Vector3(0.06f, 0.095f, halfDepth);
            Collider[] hits = Physics.OverlapBox(center, halfExtents, orientation, ~0, QueryTriggerInteraction.Ignore);
            if (hits != null)
            {
                for (int i = 0; i < hits.Length; i++)
                {
                    if (!IsIgnoredDeskProbeCollider(hits[i])) return false;
                }
            }
            return true;
        }

        private static Vector3 FindConsoleDeskPose(
            PointOnPlane surface,
            SavedSurfaceBounds origBounds,
            out float unitLeftZ,
            out float usableRightEdgeZ,
            out float verifiedTableTopY,
            out bool verifiedDeskSurface)
        {
            // In Derail Valley's station office desk prefab, PointOnPlane (jobBookletSpawnSurface) has:
            //   +X (surface.transform.right)   = desk back / top (toward wall map)
            //   +Z (surface.transform.forward) = desk left (player's left when facing table)
            // Probe past jobBookletSpawnSurface's inset left edge onto the physical desk collider so the
            // desk-flush console sits at tableTopY on the far left-hand side of the table.
            float halfX = origBounds.OriginalXSize * 0.5f;
            float halfZ = origBounds.OriginalZSize * 0.5f;
            float scaleZ = Mathf.Abs(surface.transform.lossyScale.z);
            float invScaleZ = scaleZ > 0.01f ? (1.0f / scaleZ) : 1.0f;
            float halfZWorld = halfZ * scaleZ;
            unitLeftZ = halfZ - (ConsoleWidthMeters * 0.5f) * invScaleZ;
            usableRightEdgeZ = -halfZ;

            Vector3 surfaceOrigin = surface.transform.position;
            float surfaceY = surfaceOrigin.y;
            verifiedTableTopY = surfaceY;
            Vector3 deskLeft = Vector3.ProjectOnPlane(surface.transform.forward, Vector3.up);
            if (deskLeft.sqrMagnitude < 0.0001f) deskLeft = surface.transform.forward;
            deskLeft.Normalize();

            Vector3 deskBack = Vector3.ProjectOnPlane(surface.transform.right, Vector3.up);
            if (deskBack.sqrMagnitude < 0.0001f) deskBack = surface.transform.right;
            deskBack.Normalize();

            Vector3 deskRight = -deskLeft;

            // Step 1: Locate physical tabletop Y under jobBookletSpawnSurface (handles floating PointOnPlane > 0.15m)
            bool hasTableTop = false;
            float tableTopY = surfaceY;
            Vector3[] tableSeedOffsets = new Vector3[]
            {
                Vector3.zero,
                -deskBack * Mathf.Min(0.15f, halfX * 0.35f),
                deskLeft * Mathf.Min(0.20f, halfZWorld * 0.40f),
                deskRight * Mathf.Min(0.20f, halfZWorld * 0.40f),
                deskBack * Mathf.Min(0.15f, halfX * 0.35f)
            };
            for (int i = 0; i < tableSeedOffsets.Length; i++)
            {
                Vector3 seedHit;
                if (TryRaycastDeskSurface(surfaceOrigin + tableSeedOffsets[i], surfaceY, out seedHit))
                {
                    tableTopY = seedHit.y;
                    hasTableTop = true;
                    break;
                }
            }

            if (!hasTableTop)
            {
                verifiedDeskSurface = false;
                return surface.transform.TransformPoint(new Vector3(Mathf.Max(-halfX + 0.16f, halfX - 0.18f), 0.001f, unitLeftZ));
            }

            verifiedDeskSurface = true;
            verifiedTableTopY = tableTopY;
            Vector3 unusedHit;

            // Step 2: Walk outward along deskLeft (+Z) to locate the true physical left edge of the table
            float maxTableLeftOffset = halfZWorld;
            float maxLeftScan = halfZWorld + 1.20f;
            float lastHitLeft = 0.0f;
            bool foundLeftWalk = false;
            for (float zProbe = 0.0f; zProbe <= maxLeftScan; zProbe += 0.025f)
            {
                if (TryRaycastDeskAtTableHeight(surfaceOrigin + deskLeft * zProbe, tableTopY, out unusedHit))
                {
                    lastHitLeft = zProbe;
                    foundLeftWalk = true;
                }
                else if (foundLeftWalk)
                {
                    break;
                }
            }
            if (foundLeftWalk)
            {
                maxTableLeftOffset = lastHitLeft;
            }

            // Step 2b: Probe outward along deskRight (-Z) for unobstructed tabletop space past origRightEdge
            float scaleX = Mathf.Abs(surface.transform.lossyScale.x);
            float surfaceWorldXSize = origBounds.OriginalXSize * (scaleX > 0.01f ? scaleX : 1.0f);
            float lastClearRight = halfZWorld;
            float maxRightScan = halfZWorld + 0.60f;
            for (float rProbe = halfZWorld; rProbe <= maxRightScan; rProbe += 0.025f)
            {
                Vector3 rPoint = surfaceOrigin + deskRight * rProbe;
                if (TryRaycastDeskAtTableHeight(rPoint, tableTopY, out unusedHit)
                    && TryRaycastDeskAtTableHeight(rPoint + deskBack * 0.14f, tableTopY, out unusedHit)
                    && TryRaycastDeskAtTableHeight(rPoint - deskBack * 0.14f, tableTopY, out unusedHit)
                    && HasRightDeskBookletClearance(rPoint, tableTopY, deskBack, surfaceWorldXSize))
                {
                    lastClearRight = rProbe;
                }
                else
                {
                    break;
                }
            }
            if (lastClearRight > halfZWorld + 0.16f)
            {
                usableRightEdgeZ = Mathf.Min(-halfZ, -(lastClearRight - 0.14f) * invScaleZ);
            }

            float idealLeftCenterZ = maxTableLeftOffset - (ConsoleWidthMeters * 0.5f + 0.02f);

            // Step 3: Walk backward along deskBack (+X) near idealLeftCenterZ to find the physical back edge
            float maxTableBackOffset = halfX;
            float maxBackScan = halfX + 0.60f;
            float lastHitBack = 0.0f;
            bool foundBackWalk = false;
            Vector3 backProbeLineBase = surfaceOrigin + deskLeft * idealLeftCenterZ;
            for (float xProbe = 0.0f; xProbe <= maxBackScan; xProbe += 0.025f)
            {
                if (TryRaycastDeskAtTableHeight(backProbeLineBase + deskBack * xProbe, tableTopY, out unusedHit))
                {
                    lastHitBack = xProbe;
                    foundBackWalk = true;
                }
                else if (foundBackWalk)
                {
                    break;
                }
            }
            if (foundBackWalk)
            {
                maxTableBackOffset = lastHitBack;
            }

            float[] zCandidates = new float[]
            {
                idealLeftCenterZ,
                idealLeftCenterZ - 0.03f,
                idealLeftCenterZ - 0.06f,
                idealLeftCenterZ - 0.09f,
                idealLeftCenterZ - 0.12f,
                idealLeftCenterZ - 0.16f,
                idealLeftCenterZ - 0.22f,
                halfZWorld - ConsoleWidthMeters * 0.5f
            };
            float[] xCandidates = new float[]
            {
                maxTableBackOffset - 0.17f,
                maxTableBackOffset - 0.21f,
                maxTableBackOffset - 0.25f,
                maxTableBackOffset - 0.30f,
                halfX - 0.18f,
                0.0f,
                -0.10f
            };

            const float requiredBackClearance = 0.19f;
            Vector3 tableAnchor = new Vector3(surfaceOrigin.x, tableTopY, surfaceOrigin.z);

            // Pass 1: Full console + tray tabletop footprint, back-wall clearance, and volume clearance
            for (int zi = 0; zi < zCandidates.Length; zi++)
            {
                for (int xi = 0; xi < xCandidates.Length; xi++)
                {
                    Vector3 worldCand = tableAnchor + deskBack * xCandidates[xi] + deskLeft * zCandidates[zi];
                    Vector3 centerHit;
                    if (TryRaycastDeskAtTableHeight(worldCand, tableTopY, out centerHit)
                        && TryRaycastDeskAtTableHeight(worldCand + deskLeft * 0.19f, tableTopY, out unusedHit)
                        && TryRaycastDeskAtTableHeight(worldCand + deskRight * 0.45f, tableTopY, out unusedHit)
                        && TryRaycastDeskAtTableHeight(worldCand + deskBack * 0.13f, tableTopY, out unusedHit)
                        && TryRaycastDeskAtTableHeight(worldCand - deskBack * 0.13f, tableTopY, out unusedHit)
                        && TryRaycastDeskAtTableHeight(worldCand + deskRight * 0.35f + deskBack * 0.13f, tableTopY, out unusedHit)
                        && TryRaycastDeskAtTableHeight(worldCand + deskRight * 0.35f - deskBack * 0.13f, tableTopY, out unusedHit)
                        && HasBackWallClearance(centerHit, deskBack, deskRight, requiredBackClearance)
                        && HasConsoleVolumeClearance(centerHit, deskBack, deskRight))
                    {
                        unitLeftZ = zCandidates[zi] * invScaleZ;
                        return centerHit + Vector3.up * 0.001f;
                    }
                }
            }

            // Pass 2: Full tabletop footprint + volume clearance (no extra back-wall buffer)
            for (int zi = 0; zi < zCandidates.Length; zi++)
            {
                for (int xi = 0; xi < xCandidates.Length; xi++)
                {
                    Vector3 worldCand = tableAnchor + deskBack * xCandidates[xi] + deskLeft * zCandidates[zi];
                    Vector3 centerHit;
                    if (TryRaycastDeskAtTableHeight(worldCand, tableTopY, out centerHit)
                        && TryRaycastDeskAtTableHeight(worldCand + deskLeft * 0.19f, tableTopY, out unusedHit)
                        && TryRaycastDeskAtTableHeight(worldCand + deskRight * 0.45f, tableTopY, out unusedHit)
                        && TryRaycastDeskAtTableHeight(worldCand + deskBack * 0.13f, tableTopY, out unusedHit)
                        && TryRaycastDeskAtTableHeight(worldCand - deskBack * 0.13f, tableTopY, out unusedHit)
                        && HasConsoleVolumeClearance(centerHit, deskBack, deskRight))
                    {
                        unitLeftZ = zCandidates[zi] * invScaleZ;
                        return centerHit + Vector3.up * 0.001f;
                    }
                }
            }

            // Pass 3: Core console + tray horizontal span support at tableTopY
            for (int zi = 0; zi < zCandidates.Length; zi++)
            {
                for (int xi = 0; xi < xCandidates.Length; xi++)
                {
                    Vector3 worldCand = tableAnchor + deskBack * xCandidates[xi] + deskLeft * zCandidates[zi];
                    Vector3 centerHit;
                    if (TryRaycastDeskAtTableHeight(worldCand, tableTopY, out centerHit)
                        && TryRaycastDeskAtTableHeight(worldCand + deskLeft * 0.19f, tableTopY, out unusedHit)
                        && TryRaycastDeskAtTableHeight(worldCand + deskRight * 0.45f, tableTopY, out unusedHit))
                    {
                        unitLeftZ = zCandidates[zi] * invScaleZ;
                        return centerHit + Vector3.up * 0.001f;
                    }
                }
            }

            // Pass 4: Single-point flush tabletop seating at tableTopY (never float when tabletop exists)
            for (int zi = 0; zi < zCandidates.Length; zi++)
            {
                for (int xi = 0; xi < xCandidates.Length; xi++)
                {
                    Vector3 worldCand = tableAnchor + deskBack * xCandidates[xi] + deskLeft * zCandidates[zi];
                    Vector3 centerHit;
                    if (TryRaycastDeskAtTableHeight(worldCand, tableTopY, out centerHit))
                    {
                        unitLeftZ = zCandidates[zi] * invScaleZ;
                        return centerHit + Vector3.up * 0.001f;
                    }
                }
            }

            unitLeftZ = idealLeftCenterZ * invScaleZ;
            return tableAnchor + deskLeft * idealLeftCenterZ + Vector3.up * 0.001f;
        }

        private float ReserveBookletSurfaceStrip(PointOnPlane surface, SavedSurfaceBounds origBounds, float unitLeftZ, float usableRightEdgeZ, out float effectiveRightEdgeZ)
        {
            if (surface == null)
            {
                effectiveRightEdgeZ = -origBounds.OriginalZSize * 0.5f;
                return origBounds.OriginalZSize * 0.5f;
            }

            float scaleZ = Mathf.Abs(surface.transform.lossyScale.z);
            float invScaleZ = scaleZ > 0.01f ? (1.0f / scaleZ) : 1.0f;

            // Unit occupies console [-0.21m, +0.21m] and flush tray [+0.23m, +0.47m] along deskRight (-Z in surface space).
            float unitRightZ = unitLeftZ - (ConsoleWidthMeters * 0.5f + ConsoleToTrayGapMeters + OutputTrayWidthMeters) * invScaleZ;
            float reservedBoundaryZ = unitRightZ - BookletClearanceMarginMeters * invScaleZ;
            float origLeftEdge = origBounds.OriginalZSize * 0.5f;
            float origRightEdge = -origLeftEdge;
            float rightEdgeZ = Mathf.Min(origRightEdge, usableRightEdgeZ);

            // Never clamp the left booklet boundary upward back underneath the 3D Dispatch Console or Output Tray.
            float clampedBoundaryZ = Mathf.Min(reservedBoundaryZ, origLeftEdge);
            if (clampedBoundaryZ < rightEdgeZ + 0.04f)
            {
                clampedBoundaryZ = Mathf.Max(reservedBoundaryZ, rightEdgeZ);
                rightEdgeZ = Mathf.Min(rightEdgeZ, clampedBoundaryZ);
            }

            float newZSize = Mathf.Max(0.04f, clampedBoundaryZ - rightEdgeZ);
            float newCenterLocalZ = 0.5f * (clampedBoundaryZ + rightEdgeZ);

            surface.xSize = origBounds.OriginalXSize;
            surface.zSize = newZSize;
            surface.transform.localPosition = origBounds.OriginalLocalPosition;
            surface.transform.position = surface.transform.TransformPoint(new Vector3(0f, 0f, newCenterLocalZ));

            effectiveRightEdgeZ = rightEdgeZ;
            return clampedBoundaryZ;
        }

        private void RestoreAllBookletSurfaces()
        {
            foreach (var kvp in _originalSurfaceBounds)
            {
                PointOnPlane surface = kvp.Key;
                if (surface == null) continue;
                SavedSurfaceBounds orig = kvp.Value;
                surface.xSize = orig.OriginalXSize;
                surface.zSize = orig.OriginalZSize;
                if (surface.transform != null)
                {
                    surface.transform.localPosition = orig.OriginalLocalPosition;
                }
            }
            _originalSurfaceBounds.Clear();
        }

        private struct DeskBookletCandidate
        {
            public JobOverview Overview;
            public Vector3 LocalInOrig;
            public float WorldY;
            public bool OverlapsConsole;
        }

        private static void RelocateOverlappingBooklets(StationConsoleInstance console, SavedSurfaceBounds origBounds)
        {
            if (console == null || console.Station == null || console.Surface == null) return;
            try
            {
                var overviews = s_spawnedJobOverviewsGetter(console.Station);
                if (overviews == null || overviews.Count == 0) return;

                PointOnPlane surface = console.Surface;
                Transform consoleTransform = console.ConsoleTransform;
                float scaleX = Mathf.Abs(surface.transform.lossyScale.x);
                float invScaleX = scaleX > 0.01f ? (1.0f / scaleX) : 1.0f;
                float scaleZ = Mathf.Abs(surface.transform.lossyScale.z);
                float invScaleZ = scaleZ > 0.01f ? (1.0f / scaleZ) : 1.0f;
                if (scaleX <= 0.01f) scaleX = 1.0f;
                if (scaleZ <= 0.01f) scaleZ = 1.0f;
                float origLeftEdge = origBounds.OriginalZSize * 0.5f;
                float origRightEdge = -origLeftEdge;
                float rightEdgeZ = Mathf.Min(origRightEdge, console.UsableRightEdgeZ);
                float reservedBoundaryZ = console.ReservedBoundaryZ;
                if (reservedBoundaryZ >= origLeftEdge - 0.01f && consoleTransform == null) return;

                Vector3 origCenterWorld = surface.transform.parent != null
                    ? surface.transform.parent.TransformPoint(origBounds.OriginalLocalPosition)
                    : surface.transform.position;
                float surfaceY = origCenterWorld.y;
                float minDeskY = (console.HasVerifiedDeskSurface ? Mathf.Min(surfaceY, console.VerifiedTableTopY) : surfaceY - 0.50f) - 0.12f;
                float maxDeskY = (console.HasVerifiedDeskSurface ? Mathf.Max(surfaceY, console.VerifiedTableTopY) : surfaceY) + 0.35f;

                Transform originShiftParent = WorldMover.OriginShiftParent;
                var candidates = new List<DeskBookletCandidate>(overviews.Count);
                bool anyOverlap = false;
                float minObservedZ = float.MaxValue;
                float maxObservedZ = float.MinValue;

                for (int i = 0; i < overviews.Count; i++)
                {
                    JobOverview overview = overviews[i];
                    if (overview == null || overview.gameObject == null) continue;
                    Transform t = overview.transform;

                    InventoryItemSpec spec = overview.GetComponent<InventoryItemSpec>();
                    if (spec != null && spec.BelongsToPlayer) continue;
                    ItemBase itemBase = overview.GetComponent<ItemBase>();
                    if (itemBase != null && itemBase.IsGrabbed()) continue;
                    if (t.parent != null && t.parent != originShiftParent && t.parent != surface.transform.parent && t.parent != surface.transform && t.parent != console.Station.transform) continue;

                    Vector3 worldPos = t.position;
                    if (worldPos.y < minDeskY || worldPos.y > maxDeskY) continue;

                    Vector3 delta = worldPos - origCenterWorld;
                    Vector3 localInOrig = new Vector3(
                        Vector3.Dot(delta, surface.transform.right) * invScaleX,
                        worldPos.y - surfaceY,
                        Vector3.Dot(delta, surface.transform.forward) * invScaleZ);

                    if (Mathf.Abs(localInOrig.x) > origBounds.OriginalXSize * 0.85f) continue;
                    if (localInOrig.z < rightEdgeZ - 0.25f || localInOrig.z > origLeftEdge + 0.35f) continue;

                    bool overlaps = localInOrig.z > reservedBoundaryZ + 0.01f;
                    if (!overlaps && consoleTransform != null)
                    {
                        Vector3 inConsole = consoleTransform.InverseTransformPoint(worldPos);
                        if (inConsole.x >= -0.34f && inConsole.x <= 0.59f
                            && inConsole.z >= -0.30f && inConsole.z <= 0.30f
                            && inConsole.y >= -0.05f && inConsole.y <= 0.28f)
                        {
                            overlaps = true;
                        }
                    }

                    if (overlaps) anyOverlap = true;
                    if (localInOrig.z < minObservedZ) minObservedZ = localInOrig.z;
                    if (localInOrig.z > maxObservedZ) maxObservedZ = localInOrig.z;

                    candidates.Add(new DeskBookletCandidate
                    {
                        Overview = overview,
                        LocalInOrig = localInOrig,
                        WorldY = worldPos.y,
                        OverlapsConsole = overlaps
                    });
                }

                if (!anyOverlap || candidates.Count == 0) return;

                float targetMaxZ = Mathf.Max(rightEdgeZ + 0.02f, reservedBoundaryZ - 0.02f);
                float targetMinZ = Mathf.Min(targetMaxZ, rightEdgeZ + 0.06f);
                if (targetMaxZ <= targetMinZ + 0.02f)
                {
                    targetMinZ = rightEdgeZ;
                }

                bool compressFullGrid = ModCompatManager.IsBookletOrganizerLoaded && candidates.Count > 1 && maxObservedZ > minObservedZ + 0.02f;
                int moveIdx = 0;

                for (int i = 0; i < candidates.Count; i++)
                {
                    DeskBookletCandidate c = candidates[i];
                    if (!compressFullGrid && !c.OverlapsConsole) continue;

                    float targetOrigZ;
                    if (compressFullGrid)
                    {
                        float norm = Mathf.InverseLerp(minObservedZ, maxObservedZ, c.LocalInOrig.z);
                        targetOrigZ = Mathf.Lerp(targetMinZ, targetMaxZ, norm);
                    }
                    else
                    {
                        float spanStart = Mathf.Min(reservedBoundaryZ, maxObservedZ - 0.01f);
                        float norm = Mathf.InverseLerp(spanStart, Mathf.Max(spanStart + 0.01f, maxObservedZ), c.LocalInOrig.z);
                        targetOrigZ = Mathf.Lerp(targetMinZ, targetMaxZ, norm);
                    }

                    float targetWorldY = c.WorldY;
                    if (console.HasVerifiedDeskSurface)
                    {
                        float minY = console.VerifiedTableTopY + 0.002f;
                        if (targetWorldY < minY || targetWorldY > console.VerifiedTableTopY + 0.06f)
                        {
                            targetWorldY = console.VerifiedTableTopY + 0.004f + 0.003f * (moveIdx % 6);
                        }
                    }

                    Vector3 newWorldPos = origCenterWorld
                        + surface.transform.right * (c.LocalInOrig.x * scaleX)
                        + surface.transform.forward * (targetOrigZ * scaleZ);
                    newWorldPos.y = targetWorldY;

                    Transform t = c.Overview.transform;
                    t.position = newWorldPos;

                    Rigidbody rb = c.Overview.GetComponent<Rigidbody>();
                    if (rb != null)
                    {
                        rb.position = newWorldPos;
                        rb.velocity = Vector3.zero;
                        rb.angularVelocity = Vector3.zero;
                    }
                    moveIdx++;
                }
            }
            catch { }
        }

        private AudioClip TryFindVanillaButtonClickClip(Vector3 worldPos)
        {
            if (_cachedButtonClickClip != null) return _cachedButtonClickClip;
            try
            {
                DV.CabControls.Spec.Button[] buttons = UnityEngine.Object.FindObjectsOfType<DV.CabControls.Spec.Button>();
                for (int i = 0; i < buttons.Length; i++)
                {
                    DV.CabControls.Spec.Button b = buttons[i];
                    if (b == null || b.press == null) continue;
                    if ((b.transform.position - worldPos).sqrMagnitude <= 25f * 25f)
                    {
                        _cachedButtonClickClip = b.press;
                        return _cachedButtonClickClip;
                    }
                }
            }
            catch { }
            return null;
        }

        // CRITICAL INVARIANT [WRK-15]: Place desk-flush 3D Dispatch Console & tabletop Output Tray on the left side of the desk,
        // reserving a left strip on jobBookletSpawnSurface (without parenting to surface.transform), using native
        // DV.CabControls.Spec.Button keys on Interactable layer (zero IMGUI modal/input locks).
        private StationConsoleInstance CreateConsoleForStation(StationController station, PointOnPlane surface)
        {
            SavedSurfaceBounds origBounds;
            if (!_originalSurfaceBounds.TryGetValue(surface, out origBounds))
            {
                origBounds = new SavedSurfaceBounds
                {
                    OriginalLocalPosition = surface.transform.localPosition,
                    OriginalXSize = surface.xSize,
                    OriginalZSize = surface.zSize
                };
                _originalSurfaceBounds[surface] = origBounds;
            }
            else
            {
                surface.transform.localPosition = origBounds.OriginalLocalPosition;
                surface.xSize = origBounds.OriginalXSize;
                surface.zSize = origBounds.OriginalZSize;
            }

            float unitLeftZ;
            float usableRightEdgeZ;
            float verifiedTableTopY;
            bool verifiedDeskSurface;
            Vector3 worldPos = FindConsoleDeskPose(surface, origBounds, out unitLeftZ, out usableRightEdgeZ, out verifiedTableTopY, out verifiedDeskSurface);
            Quaternion deskConsoleRot = ResolveDeskConsoleRotation(surface);
            float effectiveRightEdgeZ;
            float reservedBoundaryZ = ReserveBookletSurfaceStrip(surface, origBounds, unitLeftZ, usableRightEdgeZ, out effectiveRightEdgeZ);

            string yardId = station.stationInfo != null ? station.stationInfo.YardID : "YARD";

            GameObject consoleRoot = new GameObject("AITraffic_DispatchConsole_" + yardId);
            consoleRoot.SetActive(false);
            consoleRoot.transform.SetParent(surface.transform.parent != null ? surface.transform.parent : station.transform, false);
            consoleRoot.transform.position = worldPos;
            consoleRoot.transform.rotation = deskConsoleRot;

            int interactableLayer = LayerMask.NameToLayer("Interactable");
            if (interactableLayer < 0) interactableLayer = 13;

            Shader stdShader = Shader.Find("Standard") ?? Shader.Find("Legacy Shaders/Diffuse");

            Material darkSteelMat = new Material(stdShader) { color = new Color(0.16f, 0.19f, 0.23f) };
            if (darkSteelMat.HasProperty("_Glossiness")) darkSteelMat.SetFloat("_Glossiness", 0.35f);
            if (darkSteelMat.HasProperty("_Metallic")) darkSteelMat.SetFloat("_Metallic", 0.65f);
            _deskMaterials.Add(darkSteelMat);

            Material housingMat = new Material(stdShader) { color = new Color(0.11f, 0.13f, 0.17f) };
            if (housingMat.HasProperty("_Glossiness")) housingMat.SetFloat("_Glossiness", 0.28f);
            if (housingMat.HasProperty("_Metallic")) housingMat.SetFloat("_Metallic", 0.55f);
            _deskMaterials.Add(housingMat);

            Material brassMat = new Material(stdShader) { color = new Color(0.76f, 0.60f, 0.24f) };
            if (brassMat.HasProperty("_Glossiness")) brassMat.SetFloat("_Glossiness", 0.65f);
            if (brassMat.HasProperty("_Metallic")) brassMat.SetFloat("_Metallic", 0.80f);
            _deskMaterials.Add(brassMat);

            // 1. Desk-flush base plate seated directly on the tabletop (Default layer 0, keep collider)
            GameObject basePlate = GameObject.CreatePrimitive(PrimitiveType.Cube);
            basePlate.name = "DeskBasePlate";
            basePlate.layer = 0;
            basePlate.transform.SetParent(consoleRoot.transform, false);
            basePlate.transform.localPosition = new Vector3(0f, 0.008f, 0.01f);
            basePlate.transform.localScale = new Vector3(ConsoleWidthMeters, 0.016f, 0.28f);
            basePlate.GetComponent<MeshRenderer>().material = darkSteelMat;

            // 2. Low-profile wedge chassis under the 22-degree tilted face (no colliders)
            CreateCosmeticBox(consoleRoot.transform, "ConsoleMidChassis", new Vector3(0f, 0.028f, 0.055f), new Vector3(ConsoleWidthMeters - 0.01f, 0.032f, 0.19f), darkSteelMat);
            CreateCosmeticBox(consoleRoot.transform, "ConsoleRearChassis", new Vector3(0f, 0.046f, 0.10f), new Vector3(ConsoleWidthMeters - 0.01f, 0.068f, 0.10f), darkSteelMat);

            // 3. Low-profile 22-degree Console Face Panel (max top edge ~0.148m above desk)
            GameObject facePanel = new GameObject("ConsoleFacePanel");
            facePanel.layer = 0;
            facePanel.transform.SetParent(consoleRoot.transform, false);
            facePanel.transform.localPosition = new Vector3(0f, 0.084f, 0.0f);
            facePanel.transform.localRotation = Quaternion.Euler(-ConsoleTiltDegrees, 0f, 0f);

            // Console housing (destroy collider so button raycasts remain unobstructed)
            GameObject housing = GameObject.CreatePrimitive(PrimitiveType.Cube);
            housing.name = "ConsoleHousing";
            housing.layer = 0;
            housing.transform.SetParent(facePanel.transform, false);
            housing.transform.localPosition = new Vector3(0f, -0.010f, 0f);
            housing.transform.localScale = new Vector3(ConsoleWidthMeters, 0.020f, ConsoleFaceDepthMeters);
            Collider housingCol = housing.GetComponent<Collider>();
            if (housingCol != null) UnityEngine.Object.Destroy(housingCol);
            housing.GetComponent<MeshRenderer>().material = housingMat;

            // Brass trim bars (cosmetic, no colliders)
            GameObject topTrim = GameObject.CreatePrimitive(PrimitiveType.Cube);
            topTrim.name = "TopBrassTrim";
            topTrim.layer = 0;
            topTrim.transform.SetParent(facePanel.transform, false);
            topTrim.transform.localPosition = new Vector3(0f, 0.001f, 0.166f);
            topTrim.transform.localScale = new Vector3(ConsoleWidthMeters, 0.005f, 0.007f);
            Collider topTrimCol = topTrim.GetComponent<Collider>();
            if (topTrimCol != null) UnityEngine.Object.Destroy(topTrimCol);
            topTrim.GetComponent<MeshRenderer>().material = brassMat;

            GameObject botTrim = GameObject.CreatePrimitive(PrimitiveType.Cube);
            botTrim.name = "BottomBrassTrim";
            botTrim.layer = 0;
            botTrim.transform.SetParent(facePanel.transform, false);
            botTrim.transform.localPosition = new Vector3(0f, 0.001f, -0.166f);
            botTrim.transform.localScale = new Vector3(ConsoleWidthMeters, 0.005f, 0.007f);
            Collider botTrimCol = botTrim.GetComponent<Collider>();
            if (botTrimCol != null) UnityEngine.Object.Destroy(botTrimCol);
            botTrim.GetComponent<MeshRenderer>().material = brassMat;

            // Live 1024x512 Display Screen (scaled cleanly to compact 0.39m x 0.19m panel area, no collider)
            Texture2D screenTex = new Texture2D(1024, 512, TextureFormat.RGBA32, false);
            screenTex.wrapMode = TextureWrapMode.Clamp;
            screenTex.filterMode = FilterMode.Bilinear;

            Material screenMat = new Material(stdShader)
            {
                color = Color.white,
                mainTexture = screenTex
            };
            if (screenMat.HasProperty("_Glossiness")) screenMat.SetFloat("_Glossiness", 0.15f);
            if (screenMat.HasProperty("_Metallic")) screenMat.SetFloat("_Metallic", 0f);
            if (screenMat.HasProperty("_EmissionMap") && screenMat.HasProperty("_EmissionColor"))
            {
                screenMat.EnableKeyword("_EMISSION");
                screenMat.SetTexture("_EmissionMap", screenTex);
                screenMat.SetColor("_EmissionColor", new Color(0.50f, 0.50f, 0.50f));
            }

            GameObject screenGo = new GameObject("ConsoleDisplayScreen");
            screenGo.layer = 0;
            screenGo.transform.SetParent(facePanel.transform, false);
            screenGo.transform.localPosition = new Vector3(0f, 0.002f, 0.068f);
            screenGo.transform.localRotation = Quaternion.identity;
            screenGo.transform.localScale = new Vector3(0.39f / 0.46f, 1f, 0.19f / 0.22f);
            MeshFilter screenMf = screenGo.AddComponent<MeshFilter>();
            screenMf.sharedMesh = ItinerarySheetRenderer.GetOrCreateConsoleScreenMesh();
            MeshRenderer screenMr = screenGo.AddComponent<MeshRenderer>();
            screenMr.material = screenMat;

            StationConsoleInstance console = new StationConsoleInstance
            {
                Station = station,
                Surface = surface,
                RootGo = consoleRoot,
                ConsoleTransform = consoleRoot.transform,
                ScreenRenderer = screenMr,
                ScreenMaterial = screenMat,
                ScreenTexture = screenTex,
                HasVerifiedDeskSurface = verifiedDeskSurface
            };

            // 4. Physical 3D DV.CabControls.Spec.Button keys (3 compact rows fitting 0.42m x 0.34m housing)
            AudioClip clickClip = TryFindVanillaButtonClickClip(worldPos);
            Color32 stdBg = new Color32(34, 48, 66, 255);
            Color32 stdBorder = new Color32(92, 130, 170, 255);
            Color32 stdText = new Color32(244, 248, 252, 255);

            Color32 amberBg = new Color32(118, 76, 18, 255);
            Color32 amberBorder = new Color32(236, 180, 56, 255);

            Color32 tealBg = new Color32(20, 88, 72, 255);
            Color32 tealBorder = new Color32(58, 198, 152, 255);

            Color32 crimsonBg = new Color32(106, 30, 34, 255);
            Color32 crimsonBorder = new Color32(214, 86, 90, 255);

            Color32 cyanBg = new Color32(26, 78, 96, 255);
            Color32 cyanBorder = new Color32(72, 206, 224, 255);

            Color32 printBg = new Color32(28, 112, 58, 255);
            Color32 printBorder = new Color32(78, 224, 128, 255);

            Material unusedMat;
            // Row 1 (z = -0.052f, depth = 0.028f)
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.LocoPrev, "LOCO <", null, -0.164f, -0.052f, 0.058f, 0.028f, stdBg, stdBorder, stdText, stdShader, interactableLayer, clickClip, out unusedMat);
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.LocoNext, "LOCO >", null, -0.100f, -0.052f, 0.058f, 0.028f, stdBg, stdBorder, stdText, stdShader, interactableLayer, clickClip, out unusedMat);
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.ToggleAllValley, "ALL", "VALLEY", -0.021f, -0.052f, 0.078f, 0.028f, cyanBg, cyanBorder, stdText, stdShader, interactableLayer, clickClip, out console.AllValleyButtonMat);
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.Refresh, "REFRESH", null, 0.064f, -0.052f, 0.074f, 0.028f, stdBg, stdBorder, stdText, stdShader, interactableLayer, clickClip, out unusedMat);
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.AutoFill, "AUTO-", "FILL", 0.153f, -0.052f, 0.086f, 0.028f, amberBg, amberBorder, stdText, stdShader, interactableLayer, clickClip, out unusedMat);

            // Row 2 (z = -0.092f, depth = 0.028f)
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.StopPrev, "STOP <", null, -0.160f, -0.092f, 0.056f, 0.028f, stdBg, stdBorder, stdText, stdShader, interactableLayer, clickClip, out unusedMat);
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.StopNext, "STOP >", null, -0.096f, -0.092f, 0.056f, 0.028f, stdBg, stdBorder, stdText, stdShader, interactableLayer, clickClip, out unusedMat);
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.AddStop, "+ STOP", null, -0.032f, -0.092f, 0.056f, 0.028f, tealBg, tealBorder, stdText, stdShader, interactableLayer, clickClip, out unusedMat);
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.RemoveStop, "- STOP", null, 0.032f, -0.092f, 0.056f, 0.028f, crimsonBg, crimsonBorder, stdText, stdShader, interactableLayer, clickClip, out unusedMat);
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.StationPrev, "STN <", null, 0.096f, -0.092f, 0.056f, 0.028f, stdBg, stdBorder, stdText, stdShader, interactableLayer, clickClip, out unusedMat);
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.StationNext, "STN >", null, 0.160f, -0.092f, 0.056f, 0.028f, stdBg, stdBorder, stdText, stdShader, interactableLayer, clickClip, out unusedMat);

            // Row 3 (z = -0.132f, depth = 0.028f)
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.TrackPrev, "TRK <", null, -0.166f, -0.132f, 0.048f, 0.028f, stdBg, stdBorder, stdText, stdShader, interactableLayer, clickClip, out unusedMat);
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.TrackNext, "TRK >", null, -0.112f, -0.132f, 0.048f, 0.028f, stdBg, stdBorder, stdText, stdShader, interactableLayer, clickClip, out unusedMat);
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.CycleDwell, "DWELL", null, -0.051f, -0.132f, 0.062f, 0.028f, stdBg, stdBorder, stdText, stdShader, interactableLayer, clickClip, out unusedMat);
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.SetOutDec, "CUT -", null, 0.010f, -0.132f, 0.046f, 0.028f, stdBg, stdBorder, stdText, stdShader, interactableLayer, clickClip, out unusedMat);
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.SetOutInc, "CUT +", null, 0.062f, -0.132f, 0.046f, 0.028f, stdBg, stdBorder, stdText, stdShader, interactableLayer, clickClip, out unusedMat);
            CreateConsoleButton(console, facePanel.transform, ConsoleButtonAction.PrintSheet, "PRINT", "SHEET", 0.143f, -0.132f, 0.100f, 0.028f, printBg, printBorder, stdText, stdShader, interactableLayer, clickClip, out console.PrintButtonMat);

            // 5. Flush Tabletop Physical Output Tray immediately beside the console (+X = +0.35m, y = +0.006m)
            GameObject trayRoot = new GameObject("OutputTrayRoot");
            trayRoot.layer = 0;
            trayRoot.transform.SetParent(consoleRoot.transform, false);
            trayRoot.transform.localPosition = new Vector3(0.35f, 0.006f, 0f);
            trayRoot.transform.localRotation = Quaternion.identity;
            trayRoot.transform.localScale = Vector3.one;

            // Tray base deck (Default layer 0, KEEP BoxCollider so World_Item sheets rest solidly on it)
            GameObject trayDeck = GameObject.CreatePrimitive(PrimitiveType.Cube);
            trayDeck.name = "OutputTrayDeck";
            trayDeck.layer = 0;
            trayDeck.transform.SetParent(trayRoot.transform, false);
            trayDeck.transform.localPosition = Vector3.zero;
            trayDeck.transform.localScale = new Vector3(OutputTrayWidthMeters, 0.012f, OutputTrayDepthMeters);
            trayDeck.GetComponent<MeshRenderer>().material = housingMat;

            // Cosmetic rim rails (back, left, right — NO colliders, front -Z open)
            CreateCosmeticBox(trayRoot.transform, "TrayRimBack", new Vector3(0f, 0.010f, OutputTrayDepthMeters * 0.5f - 0.004f), new Vector3(OutputTrayWidthMeters, 0.014f, 0.008f), darkSteelMat);
            CreateCosmeticBox(trayRoot.transform, "TrayRimLeft", new Vector3(-OutputTrayWidthMeters * 0.5f + 0.004f, 0.010f, 0f), new Vector3(0.008f, 0.014f, OutputTrayDepthMeters), darkSteelMat);
            CreateCosmeticBox(trayRoot.transform, "TrayRimRight", new Vector3(OutputTrayWidthMeters * 0.5f - 0.004f, 0.010f, 0f), new Vector3(0.008f, 0.014f, OutputTrayDepthMeters), darkSteelMat);

            // Front OUTPUT TRAY nameplate strip (no collider)
            Texture2D trayLabelTex;
            if (!_sharedButtonTextures.TryGetValue("__TRAY_LABEL__", out trayLabelTex) || trayLabelTex == null)
            {
                trayLabelTex = ItinerarySheetRenderer.RenderTrayLabelTexture("OUTPUT TRAY");
                _sharedButtonTextures["__TRAY_LABEL__"] = trayLabelTex;
            }
            Material trayLabelMat = new Material(stdShader)
            {
                color = Color.white,
                mainTexture = trayLabelTex
            };
            if (trayLabelMat.HasProperty("_Glossiness")) trayLabelMat.SetFloat("_Glossiness", 0.20f);
            if (trayLabelMat.HasProperty("_Metallic")) trayLabelMat.SetFloat("_Metallic", 0f);
            _deskMaterials.Add(trayLabelMat);

            GameObject trayPlate = new GameObject("OutputTrayNameplate");
            trayPlate.layer = 0;
            trayPlate.transform.SetParent(trayRoot.transform, false);
            trayPlate.transform.localPosition = new Vector3(0f, 0.009f, -OutputTrayDepthMeters * 0.5f - 0.003f);
            trayPlate.transform.localRotation = Quaternion.Euler(-70f, 0f, 0f);
            trayPlate.transform.localScale = new Vector3(0.17f, 0.003f, 0.030f);
            MeshFilter trayPlateMf = trayPlate.AddComponent<MeshFilter>();
            trayPlateMf.sharedMesh = ItinerarySheetRenderer.GetOrCreateUnitCardMesh();
            MeshRenderer trayPlateMr = trayPlate.AddComponent<MeshRenderer>();
            trayPlateMr.material = trayLabelMat;

            // Exact sheet spawn anchor on flush tabletop tray
            GameObject trayAnchor = new GameObject("OutputTrayAnchor");
            trayAnchor.layer = 0;
            trayAnchor.transform.SetParent(trayRoot.transform, false);
            trayAnchor.transform.localPosition = new Vector3(0f, 0.010f, 0f);
            trayAnchor.transform.localRotation = Quaternion.identity;
            console.OutputTrayAnchor = trayAnchor.transform;
            console.VerifiedTableTopY = verifiedTableTopY;
            console.UnitLeftZ = unitLeftZ;
            console.ReservedBoundaryZ = reservedBoundaryZ;
            console.UsableRightEdgeZ = effectiveRightEdgeZ;
            console.ReservedSurfaceZSize = surface.zSize;
            console.LastReseatAttemptTime = Time.time;

            RelocateOverlappingBooklets(console, origBounds);

            consoleRoot.SetActive(true);
            for (int i = 0; i < console.Triggers.Count; i++)
            {
                if (console.Triggers[i] != null) console.Triggers[i].TryBind();
            }

            RefreshConsoleDisplay(console);
            return console;
        }

        private static void CreateCosmeticBox(Transform parent, string name, Vector3 localPos, Vector3 localScale, Material mat)
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.layer = 0;
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = localScale;
            Collider col = go.GetComponent<Collider>();
            if (col != null) UnityEngine.Object.Destroy(col);
            go.GetComponent<MeshRenderer>().material = mat;
        }

        private void CreateConsoleButton(
            StationConsoleInstance console,
            Transform panelParent,
            ConsoleButtonAction action,
            string line1,
            string line2,
            float localX,
            float localZ,
            float width,
            float depth,
            Color32 bgCol,
            Color32 borderCol,
            Color32 textCol,
            Shader stdShader,
            int interactableLayer,
            AudioClip clickClip,
            out Material dynamicMat)
        {
            GameObject btnGo = new GameObject("Btn_" + action);
            btnGo.layer = interactableLayer;
            btnGo.transform.SetParent(panelParent, false);
            btnGo.transform.localPosition = new Vector3(localX, 0.006f, localZ);
            btnGo.transform.localRotation = Quaternion.identity;
            btnGo.transform.localScale = Vector3.one;

            string texKey = string.Format("{0}|{1}|{2:X2}{3:X2}{4:X2}", line1 ?? "", line2 ?? "", bgCol.r, bgCol.g, bgCol.b);
            Texture2D capTex;
            if (!_sharedButtonTextures.TryGetValue(texKey, out capTex) || capTex == null)
            {
                capTex = ItinerarySheetRenderer.RenderButtonCapTexture(line1, line2, bgCol, borderCol, textCol);
                _sharedButtonTextures[texKey] = capTex;
            }

            Material capMat = new Material(stdShader)
            {
                color = Color.white,
                mainTexture = capTex
            };
            if (capMat.HasProperty("_Glossiness")) capMat.SetFloat("_Glossiness", 0.25f);
            if (capMat.HasProperty("_Metallic")) capMat.SetFloat("_Metallic", 0.10f);
            _deskMaterials.Add(capMat);
            dynamicMat = capMat;

            GameObject capVisual = new GameObject("CapVisual");
            capVisual.layer = interactableLayer;
            capVisual.transform.SetParent(btnGo.transform, false);
            capVisual.transform.localPosition = Vector3.zero;
            capVisual.transform.localRotation = Quaternion.identity;
            capVisual.transform.localScale = new Vector3(width, 0.012f, depth);
            MeshFilter mf = capVisual.AddComponent<MeshFilter>();
            mf.sharedMesh = ItinerarySheetRenderer.GetOrCreateUnitCardMesh();
            MeshRenderer mr = capVisual.AddComponent<MeshRenderer>();
            mr.material = capMat;

            BoxCollider col = btnGo.AddComponent<BoxCollider>();
            col.center = Vector3.zero;
            col.size = new Vector3(width, 0.016f, depth);
            col.isTrigger = false;

            DV.CabControls.Spec.Button btnSpec = btnGo.AddComponent<DV.CabControls.Spec.Button>();
            btnSpec.colliderGameObjects = new GameObject[] { btnGo };
            btnSpec.createRigidbody = false;
            btnSpec.useJoints = false;
            btnSpec.isToggle = false;
            btnSpec.pushLocalOffset = new Vector3(0f, -0.004f, 0f);
            if (clickClip != null) btnSpec.press = clickClip;

            DispatchConsoleButtonTrigger trigger = btnGo.AddComponent<DispatchConsoleButtonTrigger>();
            trigger.Initialize(this, console, action);
            console.Triggers.Add(trigger);
        }

        private sealed class DispatchConsoleButtonTrigger : MonoBehaviour
        {
            private DispatchConsoleManager _owner;
            private StationConsoleInstance _console;
            private ConsoleButtonAction _action;
            private ButtonBase _btnBase;
            private Action _usedHandler;
            private bool _hooked;

            public void Initialize(DispatchConsoleManager owner, StationConsoleInstance console, ConsoleButtonAction action)
            {
                _owner = owner;
                _console = console;
                _action = action;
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
                    _usedHandler = () => _owner.HandleConsoleButton(_console, _action);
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

        private void DestroyAllConsoles()
        {
            foreach (var kvp in _spawnedConsoles)
            {
                StationConsoleInstance inst = kvp.Value;
                if (inst == null) continue;
                if (inst.RootGo != null)
                {
                    UnityEngine.Object.Destroy(inst.RootGo);
                }
                if (inst.ScreenTexture != null)
                {
                    UnityEngine.Object.Destroy(inst.ScreenTexture);
                }
                if (inst.ScreenMaterial != null)
                {
                    UnityEngine.Object.Destroy(inst.ScreenMaterial);
                }
            }
            _spawnedConsoles.Clear();
            _printStackCounters.Clear();
            RestoreAllBookletSurfaces();

            foreach (var kvp in _sharedButtonTextures)
            {
                if (kvp.Value != null) UnityEngine.Object.Destroy(kvp.Value);
            }
            _sharedButtonTextures.Clear();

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
            _labelStyle = new GUIStyle(GUI.skin.label) { richText = true, wordWrap = true, normal = { textColor = Color.white } };
            _stylesReady = true;
        }
    }
}
