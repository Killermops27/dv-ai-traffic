using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AITraffic.Navigation
{
    /// <summary>
    /// Holds active lock state and clearance tracking information for a switch.
    /// </summary>
    public class SwitchLockInfo
    {
        public Junction Junction { get; private set; }
        public object Requester { get; private set; }
        public float LockedTime { get; private set; }
        public float ExpirationTime { get; set; }

        public Bogie MonitoredRearBogie { get; set; }
        public RailTrack DestinationTrack { get; set; }
        public float ClearanceDistanceMeters { get; set; }

        // CRITICAL INVARIANT [JNC-07]: Latched true only once the requester's own consist physically occupies the switch
        // or its monitored rear bogie comes within ClearanceDistanceMeters. Unentered monitors never release and never protect.
        public bool HasEnteredSwitch { get; set; }

        public bool IsExpired
        {
            get { return ExpirationTime > 0f && Time.time > ExpirationTime; }
        }

        public SwitchLockInfo(Junction junction, object requester, float durationSeconds = 30f)
        {
            Junction = junction;
            Requester = requester;
            LockedTime = Time.time;
            ExpirationTime = durationSeconds > 0f ? Time.time + durationSeconds : float.MaxValue;
            ClearanceDistanceMeters = 15f;
        }
    }

    /// <summary>
    /// Manages switch alignment, safety locking, and automatic clearance tracking for AI trains.
    /// </summary>
    public class SwitchController : MonoBehaviour
    {
        /// <summary>
        /// Physical movable switch blade / point zone in meters.
        /// Movable points in Derail Valley span 0..6.5m from junction.position.
        /// Wheels within this threshold are directly over movable switch blades.
        /// </summary>
        public static float SwitchBladeZoneMeters
        {
            get
            {
                return (AITraffic.Config.IniConfigManager.Instance != null && AITraffic.Config.IniConfigManager.Instance.Dispatcher != null)
                    ? AITraffic.Config.IniConfigManager.Instance.Dispatcher.SwitchBladeZoneMeters
                    : 7.0f;
            }
        }

        private static SwitchController _instance;
        public static SwitchController Instance
        {
            get
            {
                if (_instance == null)
                {
                    var go = new GameObject("[AITraffic_SwitchController]");
                    UnityEngine.Object.DontDestroyOnLoad(go);
                    _instance = go.AddComponent<SwitchController>();
                }
                return _instance;
            }
        }

        // CRITICAL INVARIANT [JNC-04]: Re-entrancy flag so AI-initiated switch calls are never blocked by PlayerSwitchLockPatches (See GRAVEYARD.md)
        public static bool IsInternalAISwitchCall { get; private set; }

        public static event Action<Junction, byte, object> OnSwitchAligned;
        public static event Action<Junction, object> OnSwitchLocked;
        public static event Action<Junction, object> OnSwitchReleased;

        private readonly Dictionary<Junction, SwitchLockInfo> _activeLocks = new Dictionary<Junction, SwitchLockInfo>();
        private readonly List<SwitchLockInfo> _monitoredTrainPassings = new List<SwitchLockInfo>();
        private readonly object _lock = new object();

        public const float ApproachStagingTimeoutSeconds = 30.0f;
        private readonly Dictionary<object, float> _approachStagingStartTime = new Dictionary<object, float>();

        private float _lastCleanupTime = 0f;
        private const float CleanupIntervalSeconds = 2.0f;

        // Per-frame cache of tracks occupied by active AI engineers and player consist to avoid O(J * E * C) scans in IsSwitchPhysicallyOccupied
        private static int s_cachedActiveTrackBogiesFrame = -1;
        private static readonly Dictionary<RailTrack, List<Bogie>> s_cachedActiveTrackBogies = new Dictionary<RailTrack, List<Bogie>>();
        private static readonly Stack<List<Bogie>> s_bogieListPool = new Stack<List<Bogie>>();
        private static readonly HashSet<Trainset> s_visitedTrainsetsScratch = new HashSet<Trainset>();

        private float _clearanceMonitorTimer = 0f;
        private const float ClearanceMonitorInterval = 0.10f;

        private static void Log(string msg)
        {
            if (Main.IsDebugLoggingEnabled)
            {
                Main.LogDebug("[AITraffic] " + msg);
            }
        }

        private static void LogWarning(string msg)
        {
            Main.LogWarning("[AITraffic] " + msg);
        }

        private static void LogError(string msg)
        {
            Main.LogError("[AITraffic] " + msg);
        }

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }
            _instance = this;
            DontDestroyOnLoad(gameObject);
        }

        private void Update()
        {
#if DEBUG
            long __wdStart = AITraffic.Diagnostics.HitchWatchdog.GetTimestamp();
            long __wdMem = AITraffic.Diagnostics.HitchWatchdog.GetCurrentMemory();
            try {
#endif
            if (Time.time - _lastCleanupTime >= CleanupIntervalSeconds)
            {
                _lastCleanupTime = Time.time;
                ClearExpiredLocks();
            }

            UpdateTrainClearanceMonitoring();
#if DEBUG
            } finally {
                AITraffic.Diagnostics.HitchWatchdog.RecordSwitchController(__wdStart, __wdMem);
            }
#endif
        }

        private readonly Dictionary<Junction, float> _lastOccupiedLogTime = new Dictionary<Junction, float>();

        private void OnDestroy()
        {
            lock (_lock)
            {
                UnsubscribeAllBogieListeners();
                _activeLocks.Clear();
                _monitoredTrainPassings.Clear();
                _approachStagingStartTime.Clear();
                _lastOccupiedLogTime.Clear();
                s_cachedActiveTrackBogiesFrame = -1;
                s_cachedActiveTrackBogies.Clear();
            }
        }

        /// <summary>
        /// Requests aligning a switch to a desired branch safely if not locked by another entity.
        /// </summary>
        public bool RequestSwitchAlignment(Junction junction, byte desiredBranch, object requester, bool lockAfterSwitch = true)
        {
            if (junction == null)
            {
                LogWarning("[SwitchController] RequestSwitchAlignment called with null junction.");
                return false;
            }

            lock (_lock)
            {
                // If switch is already aligned to the desired branch, no throw is needed
                if (junction.selectedBranch == desiredBranch)
                {
                    return true;
                }

                // 1. Strict Physical Occupancy Safety Interlock: NEVER throw a switch under rolling stock!
                Trainset requesterTrainset = GetTrainsetFromRequester(requester);
                var reqEngForParked = requester as AITraffic.Driver.AIEngineer;
                Trainset secondaryAllowed = (reqEngForParked != null) ? reqEngForParked.RunAroundParkedTrainset : null;
                TrainCar occupyingCar;
                if (IsSwitchPhysicallyOccupied(junction, out occupyingCar, requesterTrainset, secondaryAllowed))
                {
                    float now = Time.time;
                    float lastLog;
                    if (!_lastOccupiedLogTime.TryGetValue(junction, out lastLog) || (now - lastLog) >= 30.0f)
                    {
                        _lastOccupiedLogTime[junction] = now;
                        if (Main.IsDebugLoggingEnabled)
                        {
                            Log(string.Format("[SwitchController] Switch '{0}' is physically OCCUPIED by car '{1}'; alignment to branch {2} strictly DENIED for requester '{3}'.",
                                junction.name, occupyingCar != null ? AITraffic.Compat.ModCompatManager.GetCarId(occupyingCar) : "unknown", desiredBranch, requester));
                        }
                    }
                    return false;
                }

                // 2. Player occupancy / presence check (respects Ride-Along mode and ignores requester's train)
                if (requester != null && requester is AITraffic.Driver.AIEngineer)
                {
                    var eng = (AITraffic.Driver.AIEngineer)requester;
                    bool rideAlong = (Main.Settings != null && Main.Settings.RideAlongMode);
                    bool protectLock = eng.ShouldProtectSwitchLock(junction);
                    if (!rideAlong && !protectLock)
                    {
                        Trainset pSet;
                        Vector3 pPos;
                        float pSpeed;
                        bool isPlayerMoving = SignalRegistry.TryGetPlayerTrainInfo(out pSet, out pPos, out pSpeed) && pSpeed >= 1.0f;
                        if (isPlayerMoving && SignalRegistry.IsSwitchOccupiedByPlayer(junction, requesterTrainset))
                        {
                            Log(string.Format("[SwitchController] Switch '{0}' is occupied by moving player traffic; AI alignment denied.", junction.name));
                            return false;
                        }

                        if (SignalRegistry.IsSwitchReservedByPlayerSignal(junction))
                        {
                            Log(string.Format("[SwitchController] Switch '{0}' is reserved by player signal; AI alignment denied.", junction.name));
                            return false;
                        }
                    }
                }

                // 3. Lock check
                SwitchLockInfo existingLock;
                bool hadOtherLock = false;
                if (_activeLocks.TryGetValue(junction, out existingLock))
                {
                    hadOtherLock = (existingLock != null && existingLock.Requester != requester);
                    if (ShouldReleaseLockForApproachStaging(junction, existingLock))
                    {
                        Log(string.Format("[SwitchController] Released switch lock on '{0}' held by '{1}' after approach staging timeout outside station throat (yard track occupied) to allow alignment by '{2}'.",
                            junction.name, existingLock.Requester, requester));
                        ReleaseSwitchInternal(junction, existingLock.Requester);
                    }
                }

                if (IsSwitchLockedByOther(junction, requester))
                {
                    Log(string.Format("[SwitchController] Switch '{0}' is locked by another entity; alignment denied.", junction.name));
                    return false;
                }

                if (junction.outBranches == null || desiredBranch >= junction.outBranches.Count)
                {
                    LogWarning(string.Format("[SwitchController] Invalid branch index {0} requested for switch '{1}' with {2} branches.",
                        desiredBranch, junction.name, junction.outBranches != null ? junction.outBranches.Count : 0));
                    return false;
                }

                try
                {
                    // CRITICAL INVARIANT [JNC-04]: Forced switch mode and internal call flag bypass player switch locks (See GRAVEYARD.md)
                    IsInternalAISwitchCall = true;
                    try
                    {
                        junction.Switch(Junction.SwitchMode.FORCED, desiredBranch);
                    }
                    finally
                    {
                        IsInternalAISwitchCall = false;
                    }
                    Log(string.Format("[SwitchController] Switch '{0}' aligned to branch {1} for requester '{2}'.", junction.name, desiredBranch, requester));

                    // CRITICAL INVARIANT [JNC-09]: Atomically lock switch when preempting another requester so the preempted train cannot immediately re-throw on its next 0.4s tick
                    if (lockAfterSwitch || hadOtherLock)
                    {
                        // Immediately lock switch to protect newly aligned route
                        TryLockSwitch(junction, requester, 60f);
                    }

                    if (OnSwitchAligned != null)
                    {
                        OnSwitchAligned.Invoke(junction, desiredBranch, requester);
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    LogError(string.Format("[SwitchController] Exception switching switch '{0}': {1}", junction.name, ex));
                    return false;
                }
            }
        }

        /// <summary>
        /// Attempts to acquire an exclusive lock on a switch for a requester.
        /// </summary>
        public bool TryLockSwitch(Junction junction, object requester, float timeoutSeconds = 30f)
        {
            if (junction == null || requester == null) return false;

            lock (_lock)
            {
                Trainset requesterTrainset = GetTrainsetFromRequester(requester);
                var reqEngLock = requester as AITraffic.Driver.AIEngineer;
                Trainset secondaryAllowed = (reqEngLock != null) ? reqEngLock.RunAroundParkedTrainset : null;
                TrainCar occupyingCar;
                if (IsSwitchPhysicallyOccupied(junction, out occupyingCar, null, secondaryAllowed))
                {
                    // If the switch is physically occupied, ONLY the train that is occupying it can hold/refresh the lock!
                    if (requesterTrainset == null || occupyingCar == null || occupyingCar.trainset != requesterTrainset)
                    {
                        return false;
                    }
                }

                if (requester is AITraffic.Driver.AIEngineer)
                {
                    var eng = (AITraffic.Driver.AIEngineer)requester;
                    bool rideAlong = (Main.Settings != null && Main.Settings.RideAlongMode);
                    bool protectLock = eng.ShouldProtectSwitchLock(junction);
                    if (!rideAlong && !protectLock)
                    {
                        if (SignalRegistry.IsSwitchOccupiedByPlayer(junction, requesterTrainset))
                        {
                            return false;
                        }
                    }

                    if (!protectLock && SignalRegistry.IsSwitchReservedByPlayerSignal(junction))
                    {
                        return false;
                    }
                }

                SwitchLockInfo lockInfo;
                if (_activeLocks.TryGetValue(junction, out lockInfo))
                {
                    if (lockInfo.Requester == requester)
                    {
                        // Refresh expiration timeout
                        lockInfo.ExpirationTime = timeoutSeconds > 0f ? Time.time + timeoutSeconds : float.MaxValue;
                        return true;
                    }

                    var holderEngLock = lockInfo.Requester as AITraffic.Driver.AIEngineer;
                    if (holderEngLock != null && holderEngLock.IsTurnaroundActive && !holderEngLock.ShouldProtectSwitchLock(junction))
                    {
                        CancelTrainPassing(holderEngLock, junction);
                        if (_activeLocks.ContainsKey(junction)) ReleaseSwitchInternal(junction, lockInfo.Requester);
                    }
                    else if (lockInfo.IsExpired)
                    {
                        TrainCar expOccCar;
                        if (IsSwitchPhysicallyOccupied(junction, out expOccCar, requesterTrainset, secondaryAllowed))
                        {
                            // Previous train is still physically occupying the switch; extend protection!
                            lockInfo.ExpirationTime = Time.time + 15f;
                            return false;
                        }
                        ReleaseSwitchInternal(junction, lockInfo.Requester);
                    }
                    else
                    {
                        TrainCar preemptOccCar;
                        if (!IsSwitchPhysicallyOccupied(junction, out preemptOccCar, requesterTrainset, secondaryAllowed) && CanAIPreemptSwitchLock(junction, lockInfo.Requester as AITraffic.Driver.AIEngineer, requester as AITraffic.Driver.AIEngineer))
                        {
                            // CRITICAL INVARIANT [JNC-09]: Allow signal-reserving or higher-priority AI train to preempt stationary/unprotected AI lock holder
                            ReleaseSwitchInternal(junction, lockInfo.Requester);
                        }
                        else
                        {
                            return false;
                        }
                    }
                }

                var newLock = new SwitchLockInfo(junction, requester, timeoutSeconds);
                _activeLocks[junction] = newLock;

                if (OnSwitchLocked != null)
                {
                    OnSwitchLocked.Invoke(junction, requester);
                }
                return true;
            }
        }

        /// <summary>
        /// Checks whether a switch is currently registered and actively monitored for train clearance
        /// (e.g. rear bogie passing clearance monitoring).
        /// </summary>
        public bool IsSwitchMonitoredForClearance(Junction junction, object requester = null)
        {
            if (junction == null) return false;
            lock (_lock)
            {
                for (int i = 0; i < _monitoredTrainPassings.Count; i++)
                {
                    var info = _monitoredTrainPassings[i];
                    // CRITICAL INVARIANT [JNC-07]: Only monitors whose consist has physically entered the switch count as active clearance protection.
                    if (info != null && info.Junction == junction && info.HasEnteredSwitch)
                    {
                        if (requester == null || info.Requester == requester)
                        {
                            return true;
                        }
                    }
                }
                return false;
            }
        }

        /// <summary>
        /// Releases a switch lock held by the requester, unless the train is actively monitored traversing
        /// the switch or rolling stock is physically occupying the switch mechanism.
        /// </summary>
        // CRITICAL INVARIANT [JNC-01] [QUIRK-02]: Active Rear Bogie Clearance Monitoring
        public void ReleaseSwitch(Junction junction, object requester)
        {
            if (junction == null) return;

            lock (_lock)
            {
                SwitchLockInfo lockInfo;
                if (_activeLocks.TryGetValue(junction, out lockInfo))
                {
                    if (requester == null || lockInfo.Requester == requester)
                    {
                        // Absolute physical safety invariant 1: Never release if train is actively monitored traversing switch!
                        if (IsSwitchMonitoredForClearance(junction, lockInfo.Requester))
                        {
                            return; // Retain lock until rear bogie clears clearance margin
                        }

                        // Absolute physical safety invariant 2: Never release if rolling stock is physically occupying switch!
                        var relEng = lockInfo.Requester as AITraffic.Driver.AIEngineer;
                        Trainset relSec = (relEng != null) ? relEng.RunAroundParkedTrainset : null;
                        Trainset relReqTs = (relEng != null && relEng.TrainCar != null && relEng.IsTurnaroundActive && !relEng.ShouldProtectSwitchLock(junction)) ? relEng.TrainCar.trainset : null;
                        TrainCar occupyingCar;
                        if (IsSwitchPhysicallyOccupied(junction, out occupyingCar, relReqTs, relSec))
                        {
                            return; // Retain lock while wheels/cars are physically on the switch
                        }

                        ReleaseSwitchInternal(junction, lockInfo.Requester);
                    }
                }
            }
        }

        /// <summary>
        /// Checks whether a switch is currently locked and returns the lock holder.
        /// </summary>
        public bool IsSwitchLocked(Junction junction, out object currentLockHolder)
        {
            currentLockHolder = null;
            if (junction == null) return false;

            lock (_lock)
            {
                SwitchLockInfo lockInfo;
                if (_activeLocks.TryGetValue(junction, out lockInfo))
                {
                    if (ShouldReleaseLockForApproachStaging(junction, lockInfo))
                    {
                        ReleaseSwitchInternal(junction, lockInfo.Requester);
                        return false;
                    }

                    if (!lockInfo.IsExpired)
                    {
                        currentLockHolder = lockInfo.Requester;
                        return true;
                    }
                    else
                    {
                        ReleaseSwitchInternal(junction, lockInfo.Requester);
                    }
                }
                return false;
            }
        }

        /// <summary>
        /// Checks whether a switch is currently locked by an active AI engineer that is moving at speed
        /// or protecting its route through an entered signal block.
        /// </summary>
        public bool IsSwitchLockedByAI(Junction junction)
        {
            if (junction == null) return false;

            lock (_lock)
            {
                SwitchLockInfo lockInfo;
                if (_activeLocks.TryGetValue(junction, out lockInfo))
                {
                    if (lockInfo.IsExpired)
                    {
                        return false;
                    }

                    var eng = lockInfo.Requester as AITraffic.Driver.AIEngineer;
                    if (eng != null)
                    {
                        if (ShouldReleaseLockForApproachStaging(junction, lockInfo))
                        {
                            Log(string.Format("[SwitchController] AI switch lock on '{0}' released after approach staging timeout outside throat (yard track occupied).", junction.name));
                            ReleaseSwitchInternal(junction, lockInfo.Requester);
                            return false;
                        }

                        Trainset engReqTs = (eng.TrainCar != null) ? eng.TrainCar.trainset : null;
                        Trainset engSecTs = eng.RunAroundParkedTrainset;

                        // CRITICAL INVARIANT [WRK-13]: When a turnaround worker yields to the player (Co-Pilot Standby, blocked alert,
                        // stationary E-stop, or player signal), allow manual switching unless wheels physically foul the 7m blade zone or straddle/span.
                        if (eng.IsTurnaroundActive && !eng.ShouldProtectSwitchLock(junction))
                        {
                            TrainCar bladeOrExternalOcc;
                            if (IsSwitchPhysicallyOccupied(junction, out bladeOrExternalOcc, engReqTs, engSecTs))
                            {
                                return true;
                            }
                            CancelTrainPassing(eng, junction);
                            ReleaseSwitchInternal(junction, lockInfo.Requester);
                            return false;
                        }

                        // Absolute physical safety: While train is actively monitored traversing switch or physically occupying it,
                        // lock is 100% protected against player or opposing train intervention!
                        TrainCar occForLock;
                        if (IsSwitchMonitoredForClearance(junction, eng) || IsSwitchPhysicallyOccupied(junction, out occForLock, null, engSecTs))
                        {
                            return true;
                        }

                        // AI engineer holds lock: protected against player intervention only if engineer actively protects it
                        if (eng.ShouldProtectSwitchLock(junction))
                        {
                            return true;
                        }
                        else
                        {
                            // Lock is no longer protected (e.g. passed behind train or covered by red signal / player reserved); release it immediately
                            ReleaseSwitchInternal(junction, lockInfo.Requester);
                            return false;
                        }
                    }
                    else if (lockInfo.Requester != null)
                    {
                        // CRITICAL INVARIANT [WRK-04]: A destroyed Unity requester (e.g. AIEngineer destroyed on worker arrival/cancel)
                        // can never hold a switch lock. Purge all its locks and monitors instead of reporting a "ghost AI" lock.
                        var unityRequester = lockInfo.Requester as UnityEngine.Object;
                        if (!ReferenceEquals(unityRequester, null) && unityRequester == null)
                        {
                            ReleaseAllLocksFor(lockInfo.Requester);
                            return false;
                        }
                        return true;
                    }
                }
                return false;
            }
        }

        private bool IsRequesterAlive(object requester)
        {
            if (requester == null) return false;
            var eng = requester as AITraffic.Driver.AIEngineer;
            if (eng != null)
            {
                if (eng.TrainCar == null) return false;
            }
            var car = requester as TrainCar;
            if (car != null)
            {
                if (car == null) return false;
            }
            return true;
        }

        /// <summary>
        /// Pure read-only check whether the locking AI engineer can safely yield a switch to the player
        /// by stopping at an intervening governing main signal. Safe to call on hover (no state mutation).
        /// </summary>
        // CRITICAL INVARIANT [JNC-08]: Non-Mutating Hover Preview vs Actuation Yield Execution
        public bool CanAIYieldSwitchToPlayer(Junction junction)
        {
            if (junction == null) return false;

            AITraffic.Driver.AIEngineer eng = null;
            lock (_lock)
            {
                SwitchLockInfo lockInfo;
                if (!_activeLocks.TryGetValue(junction, out lockInfo) || lockInfo.IsExpired)
                {
                    return true;
                }

                if (IsSwitchMonitoredForClearance(junction, lockInfo.Requester) || IsSwitchPhysicallyOccupied(junction))
                {
                    return false;
                }

                eng = lockInfo.Requester as AITraffic.Driver.AIEngineer;
            }

            return eng != null && eng.CanYieldToPlayerAtSwitch(junction);
        }

        /// <summary>
        /// Attempts to have the locking AI engineer yield the specified switch (and any downstream switches
        /// beyond its governing main signal) to a player switch command.
        /// </summary>
        // CRITICAL INVARIANT [JNC-08]: Main Signal Yield Protocol for Player Switch Contention
        public bool TryYieldSwitchToPlayer(Junction junction)
        {
            if (junction == null) return false;

            AITraffic.Driver.AIEngineer eng = null;
            lock (_lock)
            {
                SwitchLockInfo lockInfo;
                if (!_activeLocks.TryGetValue(junction, out lockInfo) || lockInfo.IsExpired)
                {
                    return true;
                }

                if (IsSwitchMonitoredForClearance(junction, lockInfo.Requester) || IsSwitchPhysicallyOccupied(junction))
                {
                    return false;
                }

                eng = lockInfo.Requester as AITraffic.Driver.AIEngineer;
            }

            return eng != null && eng.TryRequestPlayerSwitchYield(junction);
        }

        /// <summary>
        /// Releases the contended switch and all downstream switch locks held by the requester that are not in the
        /// train's immediate entered block, while strictly enforcing physical occupancy and clearance invariants.
        /// </summary>
        // CRITICAL INVARIANT [JNC-01] [JNC-08]: Safe Downstream Lock Release on Main Signal Yield
        public void ReleaseDownstreamLocksForYield(object requester, Junction targetSwitch, IList<SwitchInfo> immediateBlockSwitches)
        {
            if (requester == null) return;

            lock (_lock)
            {
                var keys = _activeLocks.Where(kvp => kvp.Value.Requester == requester).Select(kvp => kvp.Key).ToList();
                for (int i = 0; i < keys.Count; i++)
                {
                    Junction junc = keys[i];
                    if (junc == null) continue;

                    if (junc != targetSwitch && immediateBlockSwitches != null)
                    {
                        bool isImmediate = false;
                        for (int k = 0; k < immediateBlockSwitches.Count; k++)
                        {
                            if (immediateBlockSwitches[k].Junction == junc)
                            {
                                isImmediate = true;
                                break;
                            }
                        }
                        if (isImmediate) continue;
                    }

                    if (IsSwitchMonitoredForClearance(junc, requester)) continue;

                    TrainCar occupyingCar;
                    if (IsSwitchPhysicallyOccupied(junc, out occupyingCar)) continue;

                    ReleaseSwitchInternal(junc, requester);
                }
            }
        }

        /// <summary>
        /// Releases all switch locks and passing monitors held by the specified requester.
        /// </summary>
        public void ReleaseAllLocksFor(object requester)
        {
            if (requester == null) return;

            lock (_lock)
            {
                var keys = _activeLocks.Where(kvp => kvp.Value.Requester == requester).Select(kvp => kvp.Key).ToList();
                for (int i = 0; i < keys.Count; i++)
                {
                    ReleaseSwitchInternal(keys[i], requester);
                }

                for (int i = _monitoredTrainPassings.Count - 1; i >= 0; i--)
                {
                    var info = _monitoredTrainPassings[i];
                    if (info.Requester == requester)
                    {
                        if (info.MonitoredRearBogie != null)
                        {
                            info.MonitoredRearBogie.TrackChanged -= OnBogieTrackChanged;
                        }
                        _monitoredTrainPassings.RemoveAt(i);
                    }
                }

                _approachStagingStartTime.Remove(requester);
            }
        }

        /// <summary>
        /// Gets all switches currently locked by the specified requester.
        /// </summary>
        public List<Junction> GetLockedSwitchesFor(object requester)
        {
            var result = new List<Junction>();
            GetLockedSwitchesFor(requester, result);
            return result;
        }

        public void GetLockedSwitchesFor(object requester, List<Junction> result)
        {
            if (result == null) return;
            result.Clear();
            if (requester == null) return;

            lock (_lock)
            {
                foreach (var kvp in _activeLocks)
                {
                    if (kvp.Value != null && kvp.Value.Requester == requester && !kvp.Value.IsExpired)
                    {
                        result.Add(kvp.Key);
                    }
                }
            }
        }

        /// <summary>
        /// Checks whether a switch is locked by an entity other than requester.
        /// </summary>
        public bool IsSwitchLockedByOther(Junction junction, object requester)
        {
            if (junction == null) return false;

            lock (_lock)
            {
                Trainset requesterTrainset = GetTrainsetFromRequester(requester);
                var reqEngOther = requester as AITraffic.Driver.AIEngineer;
                Trainset secondaryAllowed = (reqEngOther != null) ? reqEngOther.RunAroundParkedTrainset : null;

                SwitchLockInfo lockInfo;
                if (_activeLocks.TryGetValue(junction, out lockInfo))
                {
                    Trainset lockHolderTrainset = GetTrainsetFromRequester(lockInfo.Requester);

                    // If requester belongs to the same trainset as the lock holder, it's not locked by "other"
                    if (requesterTrainset != null && lockHolderTrainset != null && requesterTrainset == lockHolderTrainset)
                    {
                        return false;
                    }

                    if (lockInfo.Requester == requester)
                    {
                        return false;
                    }

                    // Player Signal Priority: If reserved by player signal, immediately purge AI lock and allow player alignment UNLESS AI is actively moving at speed in this block!
                    var holderEng = lockInfo.Requester as AITraffic.Driver.AIEngineer;
                    if (SignalRegistry.IsSwitchReservedByPlayerSignal(junction))
                    {
                        if (holderEng != null && !holderEng.ShouldProtectSwitchLock(junction))
                        {
                            ReleaseSwitchInternal(junction, lockInfo.Requester);
                            return false;
                        }
                    }

                    // CRITICAL INVARIANT [JNC-05, WRK-13]: If the lock holder is a turnaround worker that has yielded
                    // (Co-Pilot Standby, 30s blocked alert, stationary E-stop, or passed switch) and is clear of 7m blades/straddling,
                    // release the lock so opposing ambient AI trains and the player are never deadlocked, while still checking
                    // physical occupancy (incl. 7-35m active-route frog zone for unrelated requesters) before returning false.
                    if (holderEng != null && holderEng.IsTurnaroundActive && !holderEng.ShouldProtectSwitchLock(junction))
                    {
                        CancelTrainPassing(holderEng, junction);
                        if (_activeLocks.ContainsKey(junction)) ReleaseSwitchInternal(junction, lockInfo.Requester);
                        TrainCar yieldOccCar;
                        return IsSwitchPhysicallyOccupied(junction, out yieldOccCar, requesterTrainset, secondaryAllowed);
                    }

                    // If the switch is physically occupied, lock MUST be preserved and extended!
                    TrainCar activeOccCar;
                    if (IsSwitchPhysicallyOccupied(junction, out activeOccCar, requesterTrainset, secondaryAllowed))
                    {
                        lockInfo.ExpirationTime = Mathf.Max(lockInfo.ExpirationTime, Time.time + 30f);
                        return true;
                    }

                    if (lockInfo.IsExpired)
                    {
                        ReleaseSwitchInternal(junction, lockInfo.Requester);
                        return false;
                    }

                    if (!IsRequesterAlive(lockInfo.Requester))
                    {
                        ReleaseSwitchInternal(junction, lockInfo.Requester);
                        return false;
                    }

                    // Deadlock defense-in-depth: If the lock holder is an AIEngineer that is stopped and blocked by an obstacle ahead:
                    if (holderEng != null && holderEng.CurrentSpeedKmh < 1.5f && holderEng.DistanceToObstacle < 150f)
                    {
                        // The lock holder is blocked and unable to move; do not block other agents from aligning switch to clear out
                        return false;
                    }

                    // Approach Staging release: If the lock holder is an AI train halted outside station throat
                    // because the assigned destination yard track is occupied, release lock after approach staging timeout to unblock player shunting
                    if (ShouldReleaseLockForApproachStaging(junction, lockInfo))
                    {
                        Log(string.Format("[SwitchController] Switch lock on '{0}' released for halted train '{1}' after approach staging timeout (destination yard track occupied) to unblock player shunting.",
                            junction.name, lockInfo.Requester));
                        ReleaseSwitchInternal(junction, lockInfo.Requester);
                        return false;
                    }

                    // CRITICAL INVARIANT [JNC-09]: AI-vs-AI Crossover Deadlock Preemption (Signal-Reservation Authority -> Train Priority -> First-Lock-Wins)
                    var reqEng = requester as AITraffic.Driver.AIEngineer;
                    if (holderEng != null && reqEng != null && CanAIPreemptSwitchLock(junction, holderEng, reqEng))
                    {
                        if (Main.IsDebugLoggingEnabled)
                        {
                            Log(string.Format("[SwitchController] Switch '{0}' lock held by '{1}' (prio {2}, sigRes={3}) preempted by '{4}' (prio {5}, sigRes={6}).",
                                junction.name, holderEng.LocoId, AITraffic.Driver.AIEngineer.GetTrainPriority(holderEng), holderEng.HasActiveSignalReservation(),
                                reqEng.LocoId, AITraffic.Driver.AIEngineer.GetTrainPriority(reqEng), reqEng.HasActiveSignalReservation()));
                        }
                        ReleaseSwitchInternal(junction, lockInfo.Requester);
                        return false;
                    }

                    return true;
                }

                // Fallback: If not in _activeLocks, but is physically occupied by a train other than requester:
                TrainCar occupyingCar;
                if (IsSwitchPhysicallyOccupied(junction, out occupyingCar, requesterTrainset, secondaryAllowed))
                {
                    if (occupyingCar != null && occupyingCar.trainset != null)
                    {
                        if (requesterTrainset == null || occupyingCar.trainset != requesterTrainset)
                        {
                            return true; // Physically occupied by another train!
                        }
                    }
                    else
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        // CRITICAL INVARIANT [JNC-09]: Strict partial order for AI-vs-AI switch lock preemption (Signal-Reservation Authority -> Train Priority -> First-Lock-Wins)
        private bool CanAIPreemptSwitchLock(Junction junction, AITraffic.Driver.AIEngineer holderEng, AITraffic.Driver.AIEngineer reqEng)
        {
            if (junction == null || holderEng == null || reqEng == null || holderEng == reqEng)
            {
                return false;
            }

            // Never preempt an active rear-bogie clearance monitor ([JNC-01] / [JNC-07])
            if (IsSwitchMonitoredForClearance(junction, holderEng))
            {
                return false;
            }

            // Only preempt when lock holder is stationary (< 1.5 km/h) or not actively protecting the lock
            if (holderEng.CurrentSpeedKmh >= 1.5f && holderEng.ShouldProtectSwitchLock(junction))
            {
                return false;
            }

            // 1. Direct DVSignals track reservation on any branch of this switch
            var switchResEng = SignalRegistry.GetEngineerReservingSwitchSignal(junction);
            bool reqHasSwitchSig = (switchResEng == reqEng);
            bool holderHasSwitchSig = (switchResEng == holderEng);
            if (reqHasSwitchSig != holderHasSwitchSig)
            {
                return reqHasSwitchSig;
            }

            // 2. Active DVSignals reservation held by engineer for its governing block
            bool reqHasAnySig = reqEng.HasActiveSignalReservation();
            bool holderHasAnySig = holderEng.HasActiveSignalReservation();
            if (reqHasAnySig != holderHasAnySig)
            {
                return reqHasAnySig;
            }

            // 3. Train Class Priority (Worker 500 > Passenger 400 > MainlineHeavy 300 > RegionalFreight 200 > Shunter 100); First-Lock-Wins on equal priority
            return AITraffic.Driver.AIEngineer.GetTrainPriority(reqEng) > AITraffic.Driver.AIEngineer.GetTrainPriority(holderEng);
        }

        /// <summary>
        /// Determines whether a switch lock held by an AI train halted in Approach Staging outside a station throat
        /// should be released after timeout because the assigned destination yard track is occupied,
        /// unblocking player shunting operations.
        /// </summary>
        // CRITICAL INVARIANT [JNC-06]: Approach Staging Timeout Release (See GRAVEYARD.md)
        public bool ShouldReleaseLockForApproachStaging(Junction junction, SwitchLockInfo lockInfo, float stagingTimeout = ApproachStagingTimeoutSeconds)
        {
            if (junction == null || lockInfo == null) return false;
            if (lockInfo.Requester == null) return true;

            var eng = lockInfo.Requester as AITraffic.Driver.AIEngineer;
            Trainset engTrainset = (eng != null && eng.TrainCar != null)
                ? eng.TrainCar.trainset
                : GetTrainsetFromRequester(lockInfo.Requester);

            // CRITICAL INVARIANT [JNC-06]: Pass requester trainset to avoid self-blocking in frog zone during Approach Staging release (See GRAVEYARD.md)
            TrainCar occupyingCar;
            if (IsSwitchPhysicallyOccupied(junction, out occupyingCar, engTrainset))
            {
                return false;
            }

            if (eng == null) return false;

            // Train must be halted (stopped or creeping < 1.5 km/h) outside the station throat
            if (eng.CurrentSpeedKmh >= 1.5f)
            {
                _approachStagingStartTime.Remove(eng);
                return false;
            }

            // Identify assigned destination yard track / track
            RailTrack destTrack = null;
            if (eng.CurrentPath != null && eng.CurrentPath.Tracks != null && eng.CurrentPath.Tracks.Count > 0)
            {
                destTrack = eng.CurrentPath.Tracks[eng.CurrentPath.Tracks.Count - 1];
            }
            else if (lockInfo.DestinationTrack != null)
            {
                destTrack = lockInfo.DestinationTrack;
            }
            else if (!string.IsNullOrEmpty(eng.DestinationTrackName) && RailGraph.Instance != null)
            {
                destTrack = RailGraph.Instance.GetTrackByName(eng.DestinationTrackName);
            }

            // Check if the assigned destination yard track is physically occupied by other rolling stock
            bool isDestOccupied = false;
            if (destTrack != null && RailGraph.Instance != null)
            {
                isDestOccupied = RailGraph.Instance.IsTrackOccupied(destTrack, null, engTrainset) ||
                                 SignalRegistry.IsTrackOccupiedByPlayer(destTrack, engTrainset);
            }
            else
            {
                // Fallback: train is stopped behind an obstacle near station (< 300m) while targeting station/yard track
                if ((eng.IsStationDestination || eng.IsTerminusDestination) && eng.DistanceToObstacle < 300.0f)
                {
                    isDestOccupied = true;
                }
            }

            if (!isDestOccupied)
            {
                _approachStagingStartTime.Remove(eng);
                return false;
            }

            // Track Approach Staging elapsed time while halted outside throat waiting for occupied destination yard track
            float startTime;
            if (!_approachStagingStartTime.TryGetValue(eng, out startTime))
            {
                startTime = lockInfo.LockedTime > 0f ? Mathf.Min(lockInfo.LockedTime, Time.time) : Time.time;
                _approachStagingStartTime[eng] = startTime;
            }

            float elapsedStaging = Time.time - startTime;
            float effectiveTimeout = stagingTimeout > 0f ? stagingTimeout : ApproachStagingTimeoutSeconds;
            if (eng.StationDwellDuration > 0f)
            {
                effectiveTimeout = Mathf.Min(effectiveTimeout, eng.StationDwellDuration);
            }

            return elapsedStaging >= effectiveTimeout;
        }

        /// <summary>
        /// Attempts to release the switch lock on the specified junction if held by an AI train
        /// that is halted outside a station throat because its assigned destination yard track is occupied,
        /// after Approach Staging timeout has elapsed.
        /// </summary>
        public bool TryReleaseLockAfterApproachStaging(Junction junction, float stagingTimeout = ApproachStagingTimeoutSeconds)
        {
            if (junction == null) return false;
            lock (_lock)
            {
                SwitchLockInfo lockInfo;
                if (_activeLocks.TryGetValue(junction, out lockInfo))
                {
                    if (ShouldReleaseLockForApproachStaging(junction, lockInfo, stagingTimeout))
                    {
                        Log(string.Format("[SwitchController] Releasing switch lock on '{0}' held by '{1}' after approach staging timeout (destination yard track occupied) to unblock player shunting.",
                            junction.name, lockInfo.Requester));
                        ReleaseSwitchInternal(junction, lockInfo.Requester);
                        return true;
                    }
                }
                return false;
            }
        }

        /// <summary>
        /// Automatically manages the switch lock until the rear bogie of the train clears the switch.
        /// </summary>
        public void RegisterTrainPassing(object trainRequester, Junction junction, Bogie rearBogie, RailTrack destinationTrack, float timeoutSeconds = 60f, float? customClearanceMeters = null)
        {
            if (junction == null || trainRequester == null) return;

            lock (_lock)
            {
                TryLockSwitch(junction, trainRequester, timeoutSeconds);

                SwitchLockInfo lockInfo;
                // CRITICAL INVARIANT [JNC-07]: Never attach a clearance monitor to a lock held by a different requester.
                if (_activeLocks.TryGetValue(junction, out lockInfo) && lockInfo.Requester == trainRequester)
                {
                    if (lockInfo.MonitoredRearBogie != null && lockInfo.MonitoredRearBogie != rearBogie)
                    {
                        lockInfo.MonitoredRearBogie.TrackChanged -= OnBogieTrackChanged;
                    }
                    lockInfo.MonitoredRearBogie = rearBogie;
                    lockInfo.DestinationTrack = destinationTrack;
                    lockInfo.ClearanceDistanceMeters = customClearanceMeters.HasValue
                        ? Mathf.Max(SwitchBladeZoneMeters + 10f, customClearanceMeters.Value)
                        : CalculateClearanceMargin(junction);

                    if (rearBogie != null)
                    {
                        rearBogie.TrackChanged -= OnBogieTrackChanged;
                        rearBogie.TrackChanged += OnBogieTrackChanged;
                    }

                    if (!_monitoredTrainPassings.Contains(lockInfo))
                    {
                        _monitoredTrainPassings.Add(lockInfo);
                    }
                }
            }
        }

        /// <summary>
        /// Convenience overload to register train passing using a TrainCar's rear bogie.
        /// </summary>
        public void RegisterTrainPassing(TrainCar rearCar, Junction junction, RailTrack destinationTrack, float timeoutSeconds = 60f)
        {
            if (rearCar == null || junction == null) return;
            var bogie = rearCar.RearBogie != null ? rearCar.RearBogie : rearCar.FrontBogie;
            RegisterTrainPassing(rearCar, junction, bogie, destinationTrack, timeoutSeconds);
        }

        public void CancelTrainPassing(object trainRequester, Junction junction)
        {
            if (junction == null) return;

            lock (_lock)
            {
                for (int i = _monitoredTrainPassings.Count - 1; i >= 0; i--)
                {
                    var info = _monitoredTrainPassings[i];
                    if (info.Junction == junction && (trainRequester == null || info.Requester == trainRequester))
                    {
                        if (info.MonitoredRearBogie != null)
                        {
                            info.MonitoredRearBogie.TrackChanged -= OnBogieTrackChanged;
                        }
                        _monitoredTrainPassings.RemoveAt(i);
                    }
                }

                ReleaseSwitch(junction, trainRequester);
            }
        }

        private void OnBogieTrackChanged(RailTrack newTrack, Bogie bogie)
        {
            if (bogie == null) return;

            lock (_lock)
            {
                for (int i = _monitoredTrainPassings.Count - 1; i >= 0; i--)
                {
                    var info = _monitoredTrainPassings[i];
                    if (info.MonitoredRearBogie == bogie)
                    {
                        var eng = info.Requester as AITraffic.Driver.AIEngineer;
                        Trainset secTs = (eng != null) ? eng.RunAroundParkedTrainset : null;
                        TrainCar occupyingCar;
                        bool occupied = (secTs != null)
                            ? IsSwitchPhysicallyOccupied(info.Junction, out occupyingCar, null, secTs)
                            : IsSwitchPhysicallyOccupied(info.Junction, out occupyingCar);
                        if (occupied)
                        {
                            // Train is still physically occupying the switch! Keep lock active and extend expiration!
                            info.ExpirationTime = Mathf.Max(info.ExpirationTime, Time.time + 30f);
                            continue;
                        }

                        float dist = (info.Junction != null) ? Vector3.Distance(bogie.transform.position, info.Junction.position) : 0f;
                        bool pastClearanceMargin = dist >= info.ClearanceDistanceMeters;

                        // Only release if rear bogie has fully passed beyond the clearance distance!
                        // CRITICAL INVARIANT [JNC-07]: ...and only after the consist has actually entered the switch.
                        if (pastClearanceMargin && info.HasEnteredSwitch)
                        {
                            bogie.TrackChanged -= OnBogieTrackChanged;
                            _monitoredTrainPassings.RemoveAt(i);
                            ReleaseSwitchInternal(info.Junction, info.Requester);
                        }
                    }
                }
            }
        }

        private void UpdateTrainClearanceMonitoring()
        {
            if (_monitoredTrainPassings.Count == 0)
                return;

            _clearanceMonitorTimer -= Time.deltaTime;
            if (_clearanceMonitorTimer > 0f)
                return;
            _clearanceMonitorTimer = ClearanceMonitorInterval;

            lock (_lock)
            {
                for (int i = _monitoredTrainPassings.Count - 1; i >= 0; i--)
                {
                    var info = _monitoredTrainPassings[i];

                    if (info.Junction == null)
                    {
                        if (info.MonitoredRearBogie != null)
                        {
                            info.MonitoredRearBogie.TrackChanged -= OnBogieTrackChanged;
                        }
                        _monitoredTrainPassings.RemoveAt(i);
                        ReleaseSwitchInternal(info.Junction, info.Requester);
                        continue;
                    }

                    var rearBogie = info.MonitoredRearBogie;
                    if (rearBogie != null && info.Junction != null)
                    {
                        float distToSwitch = Vector3.Distance(rearBogie.transform.position, info.Junction.position);
                        if (distToSwitch < info.ClearanceDistanceMeters)
                        {
                            // [JNC-07]: Rear bogie inside clearance margin => consist has reached the switch
                            info.HasEnteredSwitch = true;
                            info.ExpirationTime = Mathf.Max(info.ExpirationTime, Time.time + 30f);
                            continue;
                        }
                    }

                    // Check if train cars are still physically on the switch (only exempting own parked run-around cut in 7..35m frog zone when secTs != null; preserves [JNC-07] entry latch)
                    var monitorEng = info.Requester as AITraffic.Driver.AIEngineer;
                    Trainset monitorSecTs = (monitorEng != null) ? monitorEng.RunAroundParkedTrainset : null;
                    TrainCar occupyingCar;
                    bool isStillOnSwitch = (monitorSecTs != null)
                        ? IsSwitchPhysicallyOccupied(info.Junction, out occupyingCar, null, monitorSecTs)
                        : IsSwitchPhysicallyOccupied(info.Junction, out occupyingCar);

                    if (isStillOnSwitch)
                    {
                        // [JNC-07]: Latch entry only when the occupant belongs to the requester's own consist
                        if (!info.HasEnteredSwitch && occupyingCar != null)
                        {
                            Trainset requesterTrainset = null;
                            var requesterEngineer = info.Requester as AITraffic.Driver.AIEngineer;
                            if (requesterEngineer != null && requesterEngineer.TrainCar != null)
                            {
                                requesterTrainset = requesterEngineer.TrainCar.trainset;
                            }
                            else
                            {
                                var requesterCar = info.Requester as TrainCar;
                                if (requesterCar != null) requesterTrainset = requesterCar.trainset;
                            }
                            if (requesterTrainset != null && occupyingCar.trainset == requesterTrainset)
                            {
                                info.HasEnteredSwitch = true;
                            }
                        }

                        // Still traversing switch: keep lock active and extend expiration!
                        info.ExpirationTime = Mathf.Max(info.ExpirationTime, Time.time + 30f);
                        continue;
                    }

                    // CRITICAL INVARIANT [JNC-07]: An armed-but-unentered monitor (train still approaching or halted before the switch)
                    // must NEVER release the lock. If the lock was dropped/replaced by another path ([QUIRK-05], [JNC-05], [JNC-06], expiry),
                    // discard this orphaned monitor WITHOUT calling ReleaseSwitchInternal.
                    if (!info.HasEnteredSwitch)
                    {
                        SwitchLockInfo currentLock;
                        if (!_activeLocks.TryGetValue(info.Junction, out currentLock) || currentLock != info)
                        {
                            if (info.MonitoredRearBogie != null)
                            {
                                info.MonitoredRearBogie.TrackChanged -= OnBogieTrackChanged;
                            }
                            _monitoredTrainPassings.RemoveAt(i);
                        }
                        continue;
                    }

                    var bogie = info.MonitoredRearBogie;
                    if (bogie == null || bogie.HasDerailed)
                    {
                        _monitoredTrainPassings.RemoveAt(i);
                        ReleaseSwitchInternal(info.Junction, info.Requester);
                        continue;
                    }

                    // CRITICAL INVARIANT [JNC-01]: Rear bogie has cleared info.ClearanceDistanceMeters (verified at line 873)
                    // and switch is physically unoccupied (verified at line 884); safe to release switch lock.
                    bogie.TrackChanged -= OnBogieTrackChanged;
                    _monitoredTrainPassings.RemoveAt(i);
                    ReleaseSwitchInternal(info.Junction, info.Requester);
                }
            }
        }

        private void ReleaseSwitchInternal(Junction junction, object requester)
        {
            if (junction == null) return;

            _activeLocks.Remove(junction);
            if (OnSwitchReleased != null)
            {
                OnSwitchReleased.Invoke(junction, requester);
            }
            if (Main.IsDebugLoggingEnabled)
            {
                Log(string.Format("[SwitchController] Switch '{0}' lock released for requester '{1}'.", junction.name, requester));
            }
        }

        private static readonly List<SwitchLockInfo> s_expiredLocksScratch = new List<SwitchLockInfo>();

        public void ClearExpiredLocks()
        {
            lock (_lock)
            {
                s_expiredLocksScratch.Clear();
                foreach (var lockItem in _activeLocks.Values)
                {
                    if (lockItem.IsExpired || ShouldReleaseLockForApproachStaging(lockItem.Junction, lockItem))
                        s_expiredLocksScratch.Add(lockItem);
                }

                for (int i = 0; i < s_expiredLocksScratch.Count; i++)
                {
                    var item = s_expiredLocksScratch[i];
                    var expEng = item.Requester as AITraffic.Driver.AIEngineer;
                    Trainset expSec = (expEng != null) ? expEng.RunAroundParkedTrainset : null;
                    TrainCar expOcc;
                    if (IsSwitchPhysicallyOccupied(item.Junction, out expOcc, null, expSec))
                    {
                        // Train is still physically traversing or sitting on the switch: extend lock!
                        item.ExpirationTime = Time.time + 30f;
                    }
                    else
                    {
                        ReleaseSwitchInternal(item.Junction, item.Requester);
                    }
                }
                s_expiredLocksScratch.Clear();
            }
        }

        private void UnsubscribeAllBogieListeners()
        {
            for (int i = 0; i < _monitoredTrainPassings.Count; i++)
            {
                var info = _monitoredTrainPassings[i];
                if (info.MonitoredRearBogie != null)
                {
                    info.MonitoredRearBogie.TrackChanged -= OnBogieTrackChanged;
                }
            }
        }

        public static float CalculateClearanceMargin(Junction junction)
        {
            if (junction == null) return 35f;

            float maxLen = 35f;
            if (junction.inBranch != null && junction.inBranch.track != null && junction.inBranch.track.curve != null)
            {
                maxLen = Mathf.Max(maxLen, Mathf.Min(junction.inBranch.track.curve.length, 50f));
            }

            if (junction.outBranches != null)
            {
                for (int i = 0; i < junction.outBranches.Count; i++)
                {
                    var branch = junction.outBranches[i];
                    if (branch != null && branch.track != null && branch.track.curve != null)
                    {
                        maxLen = Mathf.Max(maxLen, Mathf.Min(branch.track.curve.length, 50f));
                    }
                }
            }

            return maxLen + 10f; // Generous safety clearance margin (at least 45m)
        }

        public static bool IsTrackPartOfSwitch(Junction junction, RailTrack track)
        {
            if (junction == null || track == null) return false;
            if (junction.inBranch != null && junction.inBranch.track == track) return true;

            if (junction.outBranches != null)
            {
                for (int i = 0; i < junction.outBranches.Count; i++)
                {
                    if (junction.outBranches[i] != null && junction.outBranches[i].track == track) return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Returns all rail tracks directly connected to the switch (inBranch and all outBranches).
        /// </summary>
        public static List<RailTrack> GetConnectedTracks(Junction junction)
        {
            var tracks = new List<RailTrack>();
            PopulateConnectedTracks(junction, tracks);
            return tracks;
        }

        private static void PopulateConnectedTracks(Junction junction, List<RailTrack> tracks)
        {
            tracks.Clear();
            if (junction == null) return;

            if (junction.inBranch != null && junction.inBranch.track != null)
            {
                tracks.Add(junction.inBranch.track);
            }

            if (junction.outBranches != null)
            {
                for (int i = 0; i < junction.outBranches.Count; i++)
                {
                    var branch = junction.outBranches[i];
                    if (branch != null && branch.track != null && !tracks.Contains(branch.track))
                    {
                        tracks.Add(branch.track);
                    }
                }
            }
        }

        /// <summary>
        /// Retrieves the Trainset associated with a requester object (either AIEngineer or TrainCar).
        /// </summary>
        public static Trainset GetTrainsetFromRequester(object requester)
        {
            if (requester == null) return null;
            var eng = requester as AITraffic.Driver.AIEngineer;
            if (eng != null && eng.TrainCar != null)
            {
                return eng.TrainCar.trainset;
            }
            var car = requester as TrainCar;
            if (car != null)
            {
                return car.trainset;
            }
            return null;
        }

        /// <summary>
        /// Checks whether any rolling stock (train cars, bogies) is physically occupying or straddling the switch.
        /// Evaluates whole-trainset spanning across in/out branches, individual car straddling,
        /// distance to switch points / frog clearance boundaries, and live AI/player trainsets.
        /// </summary>
        private static readonly List<RailTrack> s_connectedTracksScratch = new List<RailTrack>(8);
        private static readonly Dictionary<Trainset, HashSet<RailTrack>> s_trainsetToTracksScratch = new Dictionary<Trainset, HashSet<RailTrack>>();
        private static readonly Dictionary<Trainset, List<TrainCar>> s_trainsetToCarsScratch = new Dictionary<Trainset, List<TrainCar>>();
        private static readonly Stack<HashSet<RailTrack>> s_trackSetPool = new Stack<HashSet<RailTrack>>();
        private static readonly Stack<List<TrainCar>> s_carListPool = new Stack<List<TrainCar>>();

        private static void ClearAndRecycleOccupancyScratch()
        {
            foreach (var kvp in s_trainsetToTracksScratch)
            {
                if (kvp.Value != null)
                {
                    kvp.Value.Clear();
                    s_trackSetPool.Push(kvp.Value);
                }
            }
            s_trainsetToTracksScratch.Clear();

            foreach (var kvp in s_trainsetToCarsScratch)
            {
                if (kvp.Value != null)
                {
                    kvp.Value.Clear();
                    s_carListPool.Push(kvp.Value);
                }
            }
            s_trainsetToCarsScratch.Clear();
        }

        private static void ProcessBogieOccupancy(
            Bogie bogie,
            RailTrack track,
            Junction junction,
            RailTrack inTrack,
            List<RailTrack> connectedTracks,
            Trainset requesterTrainset,
            ref TrainCar detectedCar,
            ref TrainCar externalCar,
            ref TrainCar requesterBladeCar,
            Trainset secondaryAllowedTrainset = null)
        {
            if (bogie == null || bogie.Car == null) return;
            var car = bogie.Car;

            if (car.trainset != null)
            {
                HashSet<RailTrack> tSet;
                if (!s_trainsetToTracksScratch.TryGetValue(car.trainset, out tSet))
                {
                    tSet = s_trackSetPool.Count > 0 ? s_trackSetPool.Pop() : new HashSet<RailTrack>();
                    s_trainsetToTracksScratch[car.trainset] = tSet;
                }
                if (track != null) tSet.Add(track);

                List<TrainCar> cList;
                if (!s_trainsetToCarsScratch.TryGetValue(car.trainset, out cList))
                {
                    cList = s_carListPool.Count > 0 ? s_carListPool.Pop() : new List<TrainCar>(16);
                    s_trainsetToCarsScratch[car.trainset] = cList;
                }
                if (!cList.Contains(car)) cList.Add(car);
            }

            // CRITICAL INVARIANT [WRK-13]: secondaryAllowedTrainset (the worker's own uncoupled parked run-around cut)
            // is exempted ONLY in the 7.0m..35.0m active-route frog zone — NEVER in the 7.0m movable blade zone ([JNC-02]),
            // single-car straddling, or whole-trainset spanning checks.
            bool isRequester = (requesterTrainset != null && car.trainset == requesterTrainset);
            bool isSecondaryAllowed = (secondaryAllowedTrainset != null && car.trainset == secondaryAllowedTrainset);

            // 1. Check bogie 3D distance to movable switch points / blades (7.0m physical blade zone)
            // Wheels within this distance are directly on the movable switch rails.
            // Parked yard stock further down yard tracks (> 7m) does not foul the movable blades.
            float bogieDist = Vector3.Distance(bogie.transform.position, junction.position);
            if (bogieDist <= SwitchBladeZoneMeters)
            {
                if (detectedCar == null) detectedCar = car;
                if (!isRequester)
                {
                    if (externalCar == null) externalCar = car;
                }
                else
                {
                    // Requester's wheels are directly over movable switch blades/points
                    if (requesterBladeCar == null) requesterBladeCar = car;
                }
            }

            // 2. Active Route Fouling Zone (0..35.0m frog clearance distance):
            // If the bogie is on inBranch OR on the currently selected outBranch (junction.selectedBranch),
            // wheels within 35.0m are physically on the switch frog and switch lead rails!
            // Any switch command while wheels are traversing the active route will split or derail the train.
            // Restrict to external trains (!isRequester && !isSecondaryAllowed): SwitchBladeZoneMeters (7m), single-car straddling,
            // and multi-branch spanning already protect requester and parked run-around cuts, avoiding false denial 7m-35m out.
            if (!isRequester && !isSecondaryAllowed)
            {
                bool isOnActiveRoute = false;
                if (inTrack != null && track == inTrack)
                {
                    isOnActiveRoute = true;
                }
                else if (junction.outBranches != null && junction.selectedBranch < junction.outBranches.Count)
                {
                    var selBranch = junction.outBranches[junction.selectedBranch];
                    if (selBranch != null && selBranch.track == track)
                    {
                        isOnActiveRoute = true;
                    }
                }

                if (isOnActiveRoute && bogieDist <= 35.0f)
                {
                    if (detectedCar == null) detectedCar = car;
                    if (externalCar == null) externalCar = car;
                }
            }

            // 3. Check individual car straddling across branches
            if (car.FrontBogie != null && car.RearBogie != null && car.FrontBogie.track != null && car.RearBogie.track != null)
            {
                var trackF = car.FrontBogie.track;
                var trackR = car.RearBogie.track;

                if (trackF != trackR)
                {
                    bool fOnIn = (inTrack != null && trackF == inTrack);
                    bool rOnIn = (inTrack != null && trackR == inTrack);
                    bool fOnConn = connectedTracks.Contains(trackF);
                    bool rOnConn = connectedTracks.Contains(trackR);

                    if ((fOnIn && rOnConn) || (rOnIn && fOnConn) || (fOnConn && rOnConn))
                    {
                        if (detectedCar == null) detectedCar = car;
                        if (!isRequester)
                        {
                            if (externalCar == null) externalCar = car;
                        }
                        else
                        {
                            if (requesterBladeCar == null) requesterBladeCar = car;
                        }
                    }
                }
            }
        }

        private static void EnsureActiveTrackBogiesFrameCache()
        {
            int frame = Time.frameCount;
            if (s_cachedActiveTrackBogiesFrame == frame)
                return;

            s_cachedActiveTrackBogiesFrame = frame;
            foreach (var kvp in s_cachedActiveTrackBogies)
            {
                kvp.Value.Clear();
                s_bogieListPool.Push(kvp.Value);
            }
            s_cachedActiveTrackBogies.Clear();
            s_visitedTrainsetsScratch.Clear();

            if (AITraffic.Core.TrafficManager.Instance != null && AITraffic.Core.TrafficManager.Instance.ActiveEngineers != null)
            {
                var engineers = AITraffic.Core.TrafficManager.Instance.ActiveEngineers;
                for (int i = 0; i < engineers.Count; i++)
                {
                    var eng = engineers[i];
                    if (eng == null || eng.TrainCar == null) continue;
                    var ts = eng.TrainCar.trainset;
                    if (ts != null && s_visitedTrainsetsScratch.Add(ts) && ts.cars != null)
                    {
                        IndexTrainsetBogies(ts.cars);
                    }
                    var parkedTs = eng.RunAroundParkedTrainset;
                    if (parkedTs != null && s_visitedTrainsetsScratch.Add(parkedTs) && parkedTs.cars != null)
                    {
                        IndexTrainsetBogies(parkedTs.cars);
                    }
                }
            }

            var playerCar = PlayerManager.Car;
            if (playerCar != null && playerCar.trainset != null && s_visitedTrainsetsScratch.Add(playerCar.trainset) && playerCar.trainset.cars != null)
            {
                IndexTrainsetBogies(playerCar.trainset.cars);
            }
        }

        private static void IndexTrainsetBogies(List<TrainCar> cars)
        {
            for (int c = 0; c < cars.Count; c++)
            {
                var car = cars[c];
                if (car == null) continue;
                AddBogieToFrameCache(car.FrontBogie);
                AddBogieToFrameCache(car.RearBogie);
            }
        }

        private static void AddBogieToFrameCache(Bogie b)
        {
            if (b == null || b.Car == null || b.track == null)
                return;

            List<Bogie> list;
            if (!s_cachedActiveTrackBogies.TryGetValue(b.track, out list))
            {
                list = s_bogieListPool.Count > 0 ? s_bogieListPool.Pop() : new List<Bogie>(4);
                s_cachedActiveTrackBogies[b.track] = list;
            }
            list.Add(b);
        }

        public static bool IsSwitchPhysicallyOccupied(Junction junction, out TrainCar occupyingCar, Trainset requesterTrainset = null, Trainset secondaryAllowedTrainset = null)
        {
            occupyingCar = null;
            if (junction == null) return false;

            var connectedTracks = s_connectedTracksScratch;
            PopulateConnectedTracks(junction, connectedTracks);
            if (connectedTracks.Count == 0) return false;

            var inTrack = junction.inBranch != null ? junction.inBranch.track : null;

            // Map each trainset detected on any connected track to the tracks its bogies are on
            ClearAndRecycleOccupancyScratch();
            TrainCar detectedCar = null;
            TrainCar externalCar = null;
            TrainCar requesterBladeCar = null;

            for (int t = 0; t < connectedTracks.Count; t++)
            {
                var track = connectedTracks[t];
                if (track == null) continue;

                HashSet<Bogie> bogies = null;
                try
                {
                    bogies = track.BogiesOnTrack();
                }
                catch { }

                if (bogies != null && bogies.Count > 0)
                {
                    foreach (var bogie in bogies)
                    {
                        ProcessBogieOccupancy(bogie, track, junction, inTrack, connectedTracks, requesterTrainset, ref detectedCar, ref externalCar, ref requesterBladeCar, secondaryAllowedTrainset);
                    }
                }
            }

            // Also inspect live active AI trains and player train via per-frame bogie cache to guarantee zero misses from collider trigger lag
            EnsureActiveTrackBogiesFrameCache();
            for (int t = 0; t < connectedTracks.Count; t++)
            {
                var track = connectedTracks[t];
                if (track == null) continue;

                List<Bogie> cachedBogies;
                if (s_cachedActiveTrackBogies.TryGetValue(track, out cachedBogies) && cachedBogies != null)
                {
                    for (int b = 0; b < cachedBogies.Count; b++)
                    {
                        ProcessBogieOccupancy(cachedBogies[b], track, junction, inTrack, connectedTracks, requesterTrainset, ref detectedCar, ref externalCar, ref requesterBladeCar, secondaryAllowedTrainset);
                    }
                }
            }

            if (requesterTrainset != null)
            {
                if (externalCar != null)
                {
                    occupyingCar = externalCar;
                    return true;
                }
                if (requesterBladeCar != null)
                {
                    occupyingCar = requesterBladeCar;
                    return true;
                }
            }
            else if (detectedCar != null)
            {
                occupyingCar = detectedCar;
                return true;
            }

            // 4. Whole-Trainset Multi-Car Spanning Check:
            // If any trainset has cars/bogies spanning across inBranch and ANY outBranch (or between two outBranches),
            // the consist is physically over the switch points and actively traversing!
            foreach (var kvp in s_trainsetToTracksScratch)
            {
                var tSet = kvp.Value;
                bool hasInTrack = inTrack != null && tSet.Contains(inTrack);
                bool hasOutTrack = false;

                if (junction.outBranches != null)
                {
                    for (int b = 0; b < junction.outBranches.Count; b++)
                    {
                        var outBr = junction.outBranches[b];
                        if (outBr != null && outBr.track != null && tSet.Contains(outBr.track))
                        {
                            hasOutTrack = true;
                            break;
                        }
                    }
                }

                if (hasInTrack && hasOutTrack)
                {
                    List<TrainCar> cList;
                    s_trainsetToCarsScratch.TryGetValue(kvp.Key, out cList);
                    occupyingCar = (cList != null && cList.Count > 0) ? cList[0] : null;
                    return true;
                }

                // If trainset has bogies on multiple out-branches (e.g. crossover switch spanning)
                if (junction.outBranches != null && junction.outBranches.Count > 1)
                {
                    int outBranchCount = 0;
                    for (int b = 0; b < junction.outBranches.Count; b++)
                    {
                        var outBr = junction.outBranches[b];
                        if (outBr != null && outBr.track != null && tSet.Contains(outBr.track))
                        {
                            outBranchCount++;
                        }
                    }
                    if (outBranchCount > 1)
                    {
                        List<TrainCar> cList;
                        s_trainsetToCarsScratch.TryGetValue(kvp.Key, out cList);
                        occupyingCar = (cList != null && cList.Count > 0) ? cList[0] : null;
                        return true;
                    }
                }
            }

            return false;
        }

        public static bool IsSwitchPhysicallyOccupied(Junction junction)
        {
            TrainCar dummy;
            return IsSwitchPhysicallyOccupied(junction, out dummy);
        }

        /// <summary>
        /// Checks whether a switch is physically occupied by an AI train (ambient or worker).
        /// Used by Harmony patches to protect AI traffic while preserving player agency to derail their own cars if desired.
        /// </summary>
        // CRITICAL INVARIANT [JNC-04]: Preserving Player Shunting Agency on Unlocked Switches (See GRAVEYARD.md)
        public static bool IsSwitchPhysicallyOccupiedByAI(Junction junction)
        {
            if (junction == null) return false;
            TrainCar occupyingCar;
            if (IsSwitchPhysicallyOccupied(junction, out occupyingCar))
            {
                if (occupyingCar != null)
                {
                    // CRITICAL INVARIANT [WRK-04]: Only ACTIVE worker hauls count as AI here; completed hauls are player consists ([JNC-04]).
                    if (AITraffic.Compat.ModCompatManager.IsAmbientTrain(occupyingCar) ||
                        occupyingCar.GetComponent<AITraffic.Compat.AITrafficCarMarker>() != null)
                    {
                        return true;
                    }
                    if (AITraffic.Core.TrafficManager.Instance != null && AITraffic.Core.TrafficManager.Instance.ActiveEngineers != null)
                    {
                        var active = AITraffic.Core.TrafficManager.Instance.ActiveEngineers;
                        for (int i = 0; i < active.Count; i++)
                        {
                            var eng = active[i];
                            if (eng == null || eng.TrainCar == null) continue;
                            bool matchesLocoCut = (eng.TrainCar.trainset != null && eng.TrainCar.trainset == occupyingCar.trainset);
                            bool matchesParkedCut = (eng.RunAroundParkedTrainset != null && eng.RunAroundParkedTrainset == occupyingCar.trainset);
                            if (matchesLocoCut || matchesParkedCut)
                            {
                                // CRITICAL INVARIANT [JNC-04, WRK-13]: If the player is in Co-Pilot Standby or the turnaround worker
                                // has yielded this switch, only block switching if wheels physically foul the 7m blade zone or straddle/span.
                                if (eng.IsWorkerDriven && (eng.State == AITraffic.Driver.EngineState.CoPilotStandby || (eng.IsTurnaroundActive && !eng.ShouldProtectSwitchLock(junction))))
                                {
                                    TrainCar strictOcc;
                                    return IsSwitchPhysicallyOccupied(junction, out strictOcc, eng.TrainCar.trainset ?? occupyingCar.trainset, eng.RunAroundParkedTrainset);
                                }
                                return true;
                            }
                        }
                    }
                    if (AITraffic.Workers.WorkerManager.IsTrainCarInActiveWorkerTask(occupyingCar))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }
}
