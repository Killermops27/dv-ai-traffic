using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;

namespace DV.UserLicenses
{
    [Flags]
    public enum JobLicenses
    {
        Basic = 0,
        Hazmat1 = 1,
        Hazmat2 = 2,
        Hazmat3 = 4,
        Military1 = 8,
        Military2 = 16,
        Military3 = 32,
        FreightHaul = 512,
        Shunting = 1024,
        LogisticalHaul = 2048,
        TrainLength1 = 16384,
        TrainLength2 = 32768,
        Fragile = 262144
    }
}

namespace AITraffic.Navigation
{
    /// <summary>
    /// License manager compatibility wrapper for career progression gating.
    /// </summary>
    public static class LicenseManager
    {
        public static global::LicenseManager Instance
        {
            get { return global::LicenseManager.Instance; }
        }

        public static bool IsLicenseAcquired(DV.UserLicenses.JobLicenses license)
        {
            return IsLicenseAcquired((DV.ThingTypes.JobLicenses)license);
        }

        public static bool IsLicenseAcquired(DV.ThingTypes.JobLicenses license)
        {
            try
            {
                var lm = global::LicenseManager.Instance;
                if (lm == null) return false;
                var acquired = lm.GetAcquiredJobLicenses();
                if (acquired != null)
                {
                    foreach (var lic in acquired)
                    {
                        if (lic != null && (lic.v1 == license || (lic.id != null && lic.id.Equals(license.ToString(), StringComparison.OrdinalIgnoreCase))))
                        {
                            return true;
                        }
                    }
                }
            }
            catch (Exception)
            {
            }
            return false;
        }
    }

    public static class LicenseManagerExtensions
    {
        public static bool IsLicenseAcquired(this global::LicenseManager manager, DV.UserLicenses.JobLicenses license)
        {
            return LicenseManager.IsLicenseAcquired(license);
        }

        public static bool IsLicenseAcquired(this global::LicenseManager manager, DV.ThingTypes.JobLicenses license)
        {
            return LicenseManager.IsLicenseAcquired(license);
        }
    }
    /// <summary>
    /// Configuration options for A* rail pathfinding.
    /// </summary>
    public class PathfinderOptions
    {
        public static PathfinderOptions Default
        {
            get { return new PathfinderOptions(); }
        }

        /// <summary>
        /// Allow routing on double-track mainline against the preferred right-hand running direction.
        /// </summary>
        public bool AllowWrongDirection { get; set; }

        /// <summary>
        /// Flat penalty in meters added for each wrong-direction track segment on double-track corridors.
        /// </summary>
        public float WrongDirectionFlatPenalty { get; set; }

        /// <summary>
        /// Cost multiplier on segment length for wrong-direction running.
        /// </summary>
        public float WrongDirectionMultiplier { get; set; }

        /// <summary>
        /// Avoid tracks currently occupied by rolling stock or trains.
        /// </summary>
        public bool AvoidOccupiedTracks { get; set; }

        /// <summary>
        /// Cost penalty added when traversing an occupied track (if StrictlyAvoidOccupied is false).
        /// </summary>
        public float OccupiedTrackPenalty { get; set; }

        /// <summary>
        /// If true, occupied tracks cannot be traversed at all (except start and destination tracks).
        /// </summary>
        public bool StrictlyAvoidOccupied { get; set; }

        /// <summary>
        /// Avoid tracks reserved by other trains or dispatchers.
        /// </summary>
        public bool AvoidReservedTracks { get; set; }

        /// <summary>
        /// Cost penalty added when traversing a track reserved by another requester.
        /// </summary>
        public float ReservedTrackPenalty { get; set; }

        /// <summary>
        /// If true, reserved tracks cannot be traversed at all (except start and destination tracks).
        /// </summary>
        public bool StrictlyAvoidReserved { get; set; }

        /// <summary>
        /// The requester object (e.g. TrainCar or AI train controller) to distinguish own reservations from others.
        /// </summary>
        public object Requester { get; set; }

        /// <summary>
        /// Cost penalty in meters for taking a diverging branch through a Switch vs through/straight route.
        /// </summary>
        public float SwitchDivergingPenalty { get; set; }

        /// <summary>
        /// Cost penalty added for traversing crossover tracks connecting parallel Double-Track Corridors.
        /// </summary>
        public float CrossoverPenalty { get; set; }

        /// <summary>
        /// Penalty added per meter on Yard Tracks to prefer mainline routing when travelling between stations.
        /// </summary>
        public float YardTrackPenaltyPerMeter { get; set; }

        /// <summary>
        /// When true, factors estimated travel time (length / speedLimit) into edge traversal costs.
        /// </summary>
        public bool PreferSpeedOverDistance { get; set; }

        /// <summary>
        /// When true, AI trains will never route through Passing Loops to overtake the player in the same corridor.
        /// </summary>
        public bool PreventPlayerOvertake { get; set; }

        /// <summary>
        /// Maximum allowable search distance (in meters) before terminating search.
        /// </summary>
        public float MaxSearchDistance { get; set; }

        /// <summary>
        /// When true, allows heavily penalized emergency detours through empty Yard Storage/Shunting tracks
        /// when the main through-tracks are completely blocked.
        /// </summary>
        public bool AllowShuntingDetour { get; set; }

        /// <summary>
        /// Optional Trainset belonging to the requester. Cars belonging to this trainset are ignored during occupancy checks.
        /// </summary>
        public Trainset RequesterTrainset { get; set; }

        /// <summary>
        /// Specific set of tracks completely excluded from pathfinding (hard forbidden).
        /// </summary>
        public HashSet<RailTrack> ExcludedTracks { get; set; }

        /// <summary>
        /// Optional precomputed snapshot of occupied tracks for O(1) checks across multiple searches.
        /// </summary>
        public HashSet<RailTrack> OccupiedTracksSnapshot { get; set; }

        /// <summary>
        /// Optional precomputed snapshot of tracks occupied by the player for O(1) thread-safe player avoidance during A*.
        /// </summary>
        public HashSet<RailTrack> PlayerOccupiedTracksSnapshot { get; set; }

        /// <summary>
        /// Main-thread snapshot of paired right-hand double-track corridor tracks occupied exclusively by
        /// actively moving same-direction AI consists (+1/-1 spline polarity) for safe following.
        /// </summary>
        public Dictionary<RailTrack, int> SameDirectionMovingAITracksSnapshot { get; set; }

        /// <summary>
        /// Main-thread snapshot of paired right-hand double-track corridor tracks reserved exclusively by
        /// actively moving same-direction AI consists (+1/-1 spline polarity).
        /// </summary>
        public Dictionary<RailTrack, int> SameDirectionMovingReservedTracksSnapshot { get; set; }

        /// <summary>
        /// When true (default), healthy en-route AI trains on single-track corridors and station throats
        /// incur a small soft penalty rather than acting as permanent [RGR-06] hard obstacles ([RGR-13]).
        /// Disabled for local yard turnaround loops where immediate physical clearance is required.
        /// </summary>
        public bool AllowTransientAIPassThrough { get; set; }

        /// <summary>
        /// Main-thread snapshot ([RGR-03]) of tracks physically occupied exclusively by healthy en-route AI trains.
        /// </summary>
        public HashSet<RailTrack> TransientMovingAITracksSnapshot { get; set; }

        /// <summary>
        /// Main-thread snapshot ([RGR-03]) of tracks reserved in RailGraph by healthy en-route AI trains
        /// and untainted by any non-transient rolling stock.
        /// </summary>
        public HashSet<RailTrack> TransientMovingAIReservedTracksSnapshot { get; set; }

        /// <summary>
        /// Snapshot of player position in world space for proximity checks during A*.
        /// </summary>
        public Vector3 PlayerPosition { get; set; }

        /// <summary>
        /// Main-thread snapshot of whether the Military 1 career license is acquired.
        /// </summary>
        public bool? HasMilitaryLicenseSnapshot { get; set; }

        /// <summary>
        /// Main-thread snapshot of tracks occupied by RequesterTrainset for [RGR-03] background-thread safety.
        /// </summary>
        public HashSet<RailTrack> RequesterTracksSnapshot { get; set; }

        /// <summary>
        /// Total physical length of the consist in meters. Used to prune loops too short for the train to fit.
        /// </summary>
        public float ConsistLength { get; set; }

        public PathfinderOptions()
        {
            AllowWrongDirection = true;
            WrongDirectionFlatPenalty = 5000f;
            WrongDirectionMultiplier = 2.0f;
            AvoidOccupiedTracks = true;
            OccupiedTrackPenalty = 10000000f;
            StrictlyAvoidOccupied = true;
            AvoidReservedTracks = true;
            ReservedTrackPenalty = 25000f;
            StrictlyAvoidReserved = false;
            PreventPlayerOvertake = true;
            AllowShuntingDetour = false;
            ConsistLength = 0f;
            Requester = null;
            RequesterTrainset = null;
            ExcludedTracks = null;
            OccupiedTracksSnapshot = null;
            PlayerOccupiedTracksSnapshot = null;
            SameDirectionMovingAITracksSnapshot = null;
            SameDirectionMovingReservedTracksSnapshot = null;
            AllowTransientAIPassThrough = true;
            TransientMovingAITracksSnapshot = null;
            TransientMovingAIReservedTracksSnapshot = null;
            PlayerPosition = Vector3.zero;
            HasMilitaryLicenseSnapshot = null;
            RequesterTracksSnapshot = null;
            SwitchDivergingPenalty = 40f;
            CrossoverPenalty = 1500f;
            YardTrackPenaltyPerMeter = 1.5f;
            PreferSpeedOverDistance = true;
            MaxSearchDistance = 5000000f;
        }

        public PathfinderOptions Clone()
        {
            return new PathfinderOptions
            {
                AllowWrongDirection = this.AllowWrongDirection,
                WrongDirectionFlatPenalty = this.WrongDirectionFlatPenalty,
                WrongDirectionMultiplier = this.WrongDirectionMultiplier,
                AvoidOccupiedTracks = this.AvoidOccupiedTracks,
                OccupiedTrackPenalty = this.OccupiedTrackPenalty,
                StrictlyAvoidOccupied = this.StrictlyAvoidOccupied,
                AvoidReservedTracks = this.AvoidReservedTracks,
                ReservedTrackPenalty = this.ReservedTrackPenalty,
                StrictlyAvoidReserved = this.StrictlyAvoidReserved,
                PreventPlayerOvertake = this.PreventPlayerOvertake,
                AllowShuntingDetour = this.AllowShuntingDetour,
                ConsistLength = this.ConsistLength,
                Requester = this.Requester,
                RequesterTrainset = this.RequesterTrainset,
                ExcludedTracks = this.ExcludedTracks != null ? new HashSet<RailTrack>(this.ExcludedTracks) : null,
                OccupiedTracksSnapshot = this.OccupiedTracksSnapshot,
                PlayerOccupiedTracksSnapshot = this.PlayerOccupiedTracksSnapshot != null ? new HashSet<RailTrack>(this.PlayerOccupiedTracksSnapshot) : null,
                SameDirectionMovingAITracksSnapshot = this.SameDirectionMovingAITracksSnapshot,
                SameDirectionMovingReservedTracksSnapshot = this.SameDirectionMovingReservedTracksSnapshot,
                AllowTransientAIPassThrough = this.AllowTransientAIPassThrough,
                TransientMovingAITracksSnapshot = this.TransientMovingAITracksSnapshot,
                TransientMovingAIReservedTracksSnapshot = this.TransientMovingAIReservedTracksSnapshot,
                PlayerPosition = this.PlayerPosition,
                HasMilitaryLicenseSnapshot = this.HasMilitaryLicenseSnapshot,
                RequesterTracksSnapshot = this.RequesterTracksSnapshot,
                SwitchDivergingPenalty = this.SwitchDivergingPenalty,
                CrossoverPenalty = this.CrossoverPenalty,
                YardTrackPenaltyPerMeter = this.YardTrackPenaltyPerMeter,
                PreferSpeedOverDistance = this.PreferSpeedOverDistance,
                MaxSearchDistance = this.MaxSearchDistance
            };
        }
    }

    /// <summary>
    /// Represents a Switch branch setting along a computed route.
    /// </summary>
    public struct SwitchAction
    {
        public Junction Junction;
        public byte Branch;

        public SwitchAction(Junction junction, byte branch)
        {
            Junction = junction;
            Branch = branch;
        }

        public override string ToString()
        {
            return string.Format("{0} -> Branch {1}", Junction != null ? Junction.name : "null", Branch);
        }
    }

    // CRITICAL INVARIANT [WRK-13]: Package 5 Turnaround & Reverse Shove topological plans (100% RailGraph-backed, thread-safe under [RGR-03])
    public enum TurnaroundKind
    {
        None,
        LightEngineFlip,
        SpurEscape,
        RunAround,
        ReverseShoveSwitchback,
        ReverseShoveToLoop
    }

    public enum RunAroundFailureReason
    {
        None = 0,
        InvalidTopology,
        NoDepartureRoute,
        FrontExitDeadEnd,
        RearExitDeadEnd,
        FrontSwitchFouled,
        RearSwitchFouled,
        FrontPocketOccupied,
        RearPocketOccupied,
        FrontPocketTooShort,
        RearPocketTooShort,
        NoClearParallelLoop
    }

    public struct RunAroundDiagnostics
    {
        public RunAroundFailureReason Reason;
        public string TrackName;
        public float AvailableLengthMeters;
        public float RequiredLengthMeters;
        public bool IsDeadEndPocket;
    }

    public sealed class StandaloneRunAroundSearchResult
    {
        public RunAroundPlan Plan;
        public RunAroundDiagnostics Diagnostics;
    }

    public class RunAroundPlan
    {
        public RailTrack ConsistFrontTrack;
        public RailTrack ConsistRearTrack;
        public HashSet<RailTrack> ConsistOccupiedTracks;
        public Junction FrontSwitch;
        public RailPath AdvancePath;
        public RailTrack FrontPocketTrack;
        public byte FrontLoopBranch;
        public RailPath LoopPath;
        public Junction RearSwitch;
        public RailTrack RearPocketTrack;
        public byte RearConsistBranch;
        public RailPath SwitchBackPath;
        public RailPath DeparturePath;
        public float TotalManeuverDistance;
    }

    public class DestinationReverseShovePlan
    {
        public RailTrack DestTrack;
        public Junction PullPastSwitch;
        public RailTrack PullPastStemTrack;
        public Junction DestEntrySwitch;
        public RailPath ApproachPath;
        public RailPath ShovePath;
        public float PullPastClearanceMeters;
        public float ShoveDistance;
        public float EffectiveTotalDistance;
    }

    public class ReverseShovePlan
    {
        public bool EndsInRunAround;
        public RailPath ShovePath;
        public Junction TurnaroundSwitch;
        public RailTrack TurnaroundStemTrack;
        public byte ForwardBranch;
        public RunAroundPlan PostShoveRunAround;
        public RailPath ForwardDeparturePath;
        public float ShoveDistance;
        public DestinationReverseShovePlan DepartureDestinationShove;
    }

    public class TurnaroundPlan
    {
        public TurnaroundKind Kind;
        public RailTrack OriginTrack;
        public bool PullingForwardOnOrigin;
        public RailPath DirectPath;
        public Junction SpurSwitch;
        public RailTrack SpurStemTrack;
        public byte SpurMainlineBranch;
        public RunAroundPlan RunAround;
        public ReverseShovePlan ReverseShove;
        public DestinationReverseShovePlan DestinationReverseShove;

        public RailPath EffectiveDeparturePath
        {
            get
            {
                if (Kind == TurnaroundKind.RunAround && RunAround != null) return RunAround.DeparturePath;
                if ((Kind == TurnaroundKind.ReverseShoveSwitchback || Kind == TurnaroundKind.ReverseShoveToLoop) && ReverseShove != null)
                    return ReverseShove.ForwardDeparturePath;
                return DirectPath;
            }
        }
    }

    /// <summary>
    /// Represents a computed route through the Derail Valley rail network.
    /// </summary>
    public class RailPath
    {
        public List<RailTrack> Tracks { get; private set; }
        public List<RailEdge> Edges { get; private set; }
        public List<RailNode> Nodes { get; private set; }
        public Dictionary<Junction, byte> SwitchBranches { get; private set; }
        public List<SwitchAction> OrderedSwitches { get; private set; }
        public List<float> SpeedLimits { get; private set; }

        public float TotalDistance { get; private set; }
        public float MinSpeedLimit { get; private set; }
        public float MaxSpeedLimit { get; private set; }
        public float AverageSpeedLimit { get; private set; }
        public float EstimatedTravelTime { get; private set; } // in seconds

        public bool IsValid
        {
            get { return Tracks != null && Tracks.Count > 0; }
        }

        public RailPath(
            List<RailTrack> tracks,
            List<RailEdge> edges,
            List<RailNode> nodes,
            Dictionary<Junction, byte> switchBranches,
            List<SwitchAction> orderedSwitches,
            List<float> speedLimits,
            float totalDistance)
        {
            Tracks = tracks ?? new List<RailTrack>();
            Edges = edges ?? new List<RailEdge>();
            Nodes = nodes ?? new List<RailNode>();
            SwitchBranches = switchBranches ?? new Dictionary<Junction, byte>();
            OrderedSwitches = orderedSwitches ?? new List<SwitchAction>();
            SpeedLimits = speedLimits ?? new List<float>();
            TotalDistance = totalDistance;

            if (SpeedLimits.Count > 0)
            {
                MinSpeedLimit = SpeedLimits.Min();
                MaxSpeedLimit = SpeedLimits.Max();

                float totalTime = 0f;
                float weightedSpeedSum = 0f;

                for (int i = 0; i < Edges.Count && i < SpeedLimits.Count; i++)
                {
                    float len = Edges[i].Length;
                    float speedKmh = Mathf.Max(10f, SpeedLimits[i]);
                    float speedMs = speedKmh / 3.6f;

                    totalTime += len / speedMs;
                    weightedSpeedSum += speedKmh * len;
                }

                EstimatedTravelTime = totalTime;
                AverageSpeedLimit = TotalDistance > 0.01f ? weightedSpeedSum / TotalDistance : SpeedLimits[0];
            }
            else
            {
                MinSpeedLimit = 120f;
                MaxSpeedLimit = 120f;
                AverageSpeedLimit = 120f;
                EstimatedTravelTime = TotalDistance / (120f / 3.6f);
            }
        }

        public bool ContainsTrack(RailTrack track)
        {
            if (track == null || Tracks == null) return false;
            return Tracks.Contains(track);
        }

        public bool TryGetBranch(Junction junction, out byte branch)
        {
            branch = 0;
            if (junction == null || SwitchBranches == null) return false;
            return SwitchBranches.TryGetValue(junction, out branch);
        }

        public float GetDistanceToTrack(RailTrack track)
        {
            if (track == null || Tracks == null) return -1f;

            float dist = 0f;
            for (int i = 0; i < Tracks.Count; i++)
            {
                if (Tracks[i] == track) return dist;
                if (i < Edges.Count) dist += Edges[i].Length;
            }

            return -1f;
        }

        public float GetDistanceToSwitch(Junction junction)
        {
            if (junction == null || Nodes == null) return -1f;

            float dist = 0f;
            for (int i = 0; i < Nodes.Count; i++)
            {
                if (Nodes[i] != null && Nodes[i].Junction == junction) return dist;
                if (i < Edges.Count) dist += Edges[i].Length;
            }

            return -1f;
        }

        public RailTrack GetNextTrack(RailTrack currentTrack)
        {
            if (currentTrack == null || Tracks == null) return null;
            int idx = Tracks.IndexOf(currentTrack);
            if (idx >= 0 && idx + 1 < Tracks.Count)
            {
                return Tracks[idx + 1];
            }
            return null;
        }

        public Junction GetNextSwitch(RailTrack currentTrack)
        {
            if (currentTrack == null || Tracks == null) return null;
            int idx = Tracks.IndexOf(currentTrack);
            if (idx >= 0 && idx + 1 < Nodes.Count)
            {
                for (int i = idx + 1; i < Nodes.Count; i++)
                {
                    if (Nodes[i] != null && Nodes[i].Junction != null)
                        return Nodes[i].Junction;
                }
            }
            return null;
        }

        public override string ToString()
        {
            return string.Format("RailPath[Tracks={0}, Switches={1}, Dist={2:F1}m, Time={3:F1}s, AvgSpeed={4:F1}km/h]",
                Tracks.Count, OrderedSwitches.Count, TotalDistance, EstimatedTravelTime, AverageSpeedLimit);
        }
    }

    /// <summary>
    /// A* shortest-path algorithm for rail network pathfinding.
    /// Supports Switches, Double-Track Corridor mainline preferences, occupancy/reservation avoidance, and speed limits.
    /// </summary>
    public class Pathfinder
    {
        private readonly RailGraph _graph;
        private readonly MinHeap<SearchNode> _openSet = new MinHeap<SearchNode>();
        private readonly Dictionary<long, float> _nodeBestCost = new Dictionary<long, float>();
        private readonly HashSet<RailTrack> _requesterTracks = new HashSet<RailTrack>();
        private readonly HashSet<RailNode> _targetNodes = new HashSet<RailNode>();

        public Pathfinder(RailGraph graph = null)
        {
            _graph = graph ?? RailGraph.Instance ?? new RailGraph();
        }

        private static void LogWarning(string msg)
        {
            Main.LogWarning("[AITraffic] " + msg);
        }

        private static readonly object s_logLock = new object();

        // CRITICAL INVARIANT [RGR-03] & [LOG-01]: Thread-safe debug logging gated by Main.IsDebugLoggingEnabled.
        private static void SafeLog(string msg)
        {
            if (!Main.IsDebugLoggingEnabled) return;
            Main.LogDebug(msg);
        }

        // CRITICAL INVARIANT [RGR-03]: All live Unity state must be snapshotted on the Main Thread before dispatching background pathfinding tasks (See GRAVEYARD.md)
        private static void EnsureOptionsSnapshots(PathfinderOptions options, RailGraph graph)
        {
            if (options == null) return;
            InitializeStationYardCache();
            if (options.OccupiedTracksSnapshot == null && graph != null)
            {
                options.OccupiedTracksSnapshot = RailGraph.BuildOccupiedTracksSnapshot(options.RequesterTrainset);
            }
            if (options.AvoidOccupiedTracks &&
                (options.SameDirectionMovingAITracksSnapshot == null || options.SameDirectionMovingReservedTracksSnapshot == null))
            {
                Dictionary<RailTrack, int> occDirs;
                Dictionary<RailTrack, int> resDirs;
                RailGraph.BuildSameDirectionMovingAISnapshots(options.RequesterTrainset, options.Requester, out occDirs, out resDirs);
                if (options.SameDirectionMovingAITracksSnapshot == null)
                    options.SameDirectionMovingAITracksSnapshot = occDirs;
                if (options.SameDirectionMovingReservedTracksSnapshot == null)
                    options.SameDirectionMovingReservedTracksSnapshot = resDirs;
            }
            // CRITICAL INVARIANT [RGR-13] & [RGR-03]: Snapshot transient healthy en-route AI occupancy & reservations on Main Thread.
            if (options.AllowTransientAIPassThrough &&
                (options.AvoidOccupiedTracks || options.AvoidReservedTracks) &&
                (options.TransientMovingAITracksSnapshot == null || options.TransientMovingAIReservedTracksSnapshot == null))
            {
                HashSet<RailTrack> transientOcc;
                HashSet<RailTrack> transientRes;
                RailGraph.BuildTransientMovingAISnapshots(options.RequesterTrainset, options.Requester, options.ExcludedTracks, out transientOcc, out transientRes);
                if (options.TransientMovingAITracksSnapshot == null)
                    options.TransientMovingAITracksSnapshot = transientOcc;
                if (options.TransientMovingAIReservedTracksSnapshot == null)
                    options.TransientMovingAIReservedTracksSnapshot = transientRes;
            }
            if (options.PlayerOccupiedTracksSnapshot == null)
            {
                options.PlayerOccupiedTracksSnapshot = SignalRegistry.GetPlayerOccupiedTracks(options.RequesterTrainset);
            }
            if (options.PlayerPosition == Vector3.zero)
            {
                options.PlayerPosition = SignalRegistry.GetPlayerPosition();
            }
            if (!options.HasMilitaryLicenseSnapshot.HasValue)
            {
                options.HasMilitaryLicenseSnapshot = LicenseManager.IsLicenseAcquired(DV.UserLicenses.JobLicenses.Military1);
            }
            // CRITICAL INVARIANT [RGR-03]: Snapshot RequesterTrainset tracks and consist length on the Main Thread
            // so background A* searches never read live Trainset.cars or Transform-backed InterCouplerDistance.
            if (options.RequesterTrainset != null && options.RequesterTrainset.cars != null)
            {
                if (options.RequesterTracksSnapshot == null)
                {
                    var reqSet = new HashSet<RailTrack>();
                    var cars = options.RequesterTrainset.cars;
                    for (int c = 0; c < cars.Count; c++)
                    {
                        var car = cars[c];
                        if (car == null) continue;
                        if (car.FrontBogie != null && car.FrontBogie.track != null) reqSet.Add(car.FrontBogie.track);
                        if (car.RearBogie != null && car.RearBogie.track != null) reqSet.Add(car.RearBogie.track);
                    }
                    options.RequesterTracksSnapshot = reqSet;
                }
                if (options.ConsistLength <= 0f)
                {
                    var aiEng = options.Requester as AITraffic.Driver.AIEngineer;
                    if (aiEng != null && aiEng.ConsistLengthMeters > 0f)
                    {
                        options.ConsistLength = aiEng.ConsistLengthMeters;
                    }
                    else
                    {
                        float totalLen = 0f;
                        var cars = options.RequesterTrainset.cars;
                        for (int c = 0; c < cars.Count; c++)
                        {
                            var car = cars[c];
                            if (car == null) continue;
                            totalLen += (car.InterCouplerDistance > 0f) ? car.InterCouplerDistance : 15.0f;
                        }
                        if (totalLen > 0f) options.ConsistLength = totalLen;
                    }
                }
            }
        }

        // CRITICAL INVARIANT [RGR-09]: Scheduler-scoped negative-result cache. A start/destination pair whose async search returned
        // no valid path is skipped for UnreachablePairCacheTtlMs. Keys are computed on the Main Thread only; expiry uses
        // Environment.TickCount (thread-safe, no Unity API on background threads per [RGR-03]). Never apply to synchronous FindPath.
        private const int UnreachablePairCacheTtlMs = 30000;
        private const int UnreachablePairCacheMaxEntries = 512;
        private static readonly Dictionary<long, int> s_unreachablePairExpiry = new Dictionary<long, int>();
        private static readonly object s_unreachablePairLock = new object();

        // Main Thread only (GetInstanceID).
        private static long GetUnreachablePairKey(RailTrack startTrack, RailTrack destinationTrack)
        {
            return ((long)startTrack.GetInstanceID() << 32) | (uint)destinationTrack.GetInstanceID();
        }

        private static bool IsUnreachablePairCached(long pairKey)
        {
            lock (s_unreachablePairLock)
            {
                int expiry;
                if (s_unreachablePairExpiry.TryGetValue(pairKey, out expiry))
                {
                    if (unchecked(expiry - Environment.TickCount) > 0) return true;
                    s_unreachablePairExpiry.Remove(pairKey);
                }
                return false;
            }
        }

        private static void CacheUnreachablePair(long pairKey)
        {
            lock (s_unreachablePairLock)
            {
                if (s_unreachablePairExpiry.Count >= UnreachablePairCacheMaxEntries)
                {
                    int now = Environment.TickCount;
                    var expired = new List<long>();
                    foreach (var kvp in s_unreachablePairExpiry)
                    {
                        if (unchecked(kvp.Value - now) <= 0) expired.Add(kvp.Key);
                    }
                    for (int i = 0; i < expired.Count; i++)
                    {
                        s_unreachablePairExpiry.Remove(expired[i]);
                    }
                    if (s_unreachablePairExpiry.Count >= UnreachablePairCacheMaxEntries)
                    {
                        s_unreachablePairExpiry.Clear();
                    }
                }
                s_unreachablePairExpiry[pairKey] = unchecked(Environment.TickCount + UnreachablePairCacheTtlMs);
            }
        }

        /// <summary>
        /// Flushes the scheduler negative-result cache. Must be called on scene unload (VISION §5.2 static collection hygiene).
        /// </summary>
        public static void ClearUnreachablePairCache()
        {
            lock (s_unreachablePairLock)
            {
                s_unreachablePairExpiry.Clear();
            }
        }

        /// <summary>
        /// Finds the shortest route from start track to destination track asynchronously on a background worker thread.
        /// Captures all necessary main-thread snapshots before dispatching so Unity frame generation runs at 100% FPS.
        /// </summary>
        public static Task<RailPath> FindPathAsync(
            RailTrack startTrack,
            RailTrack destinationTrack,
            PathfinderOptions options = null,
            System.Threading.CancellationToken cancellationToken = default(System.Threading.CancellationToken))
        {
            if (startTrack == null || destinationTrack == null)
            {
                return Task.FromResult<RailPath>(null);
            }

            var opts = options != null ? options.Clone() : PathfinderOptions.Default;
            var graph = RailGraph.Instance ?? new RailGraph();
            if (!graph.IsInitialized)
            {
                graph.Initialize();
            }
            // [RGR-09]: Skip pairs proven unreachable within the last 30 s (key computed on Main Thread)
            long pairKey = GetUnreachablePairKey(startTrack, destinationTrack);
            if (IsUnreachablePairCached(pairKey))
            {
                return Task.FromResult<RailPath>(null);
            }

            EnsureOptionsSnapshots(opts, graph);

            return Task.Run(() =>
            {
                if (cancellationToken.IsCancellationRequested) return null;
                var pf = new Pathfinder(graph);
                var result = pf.FindPath(startTrack, destinationTrack, opts);
                if (result == null || !result.IsValid)
                {
                    CacheUnreachablePair(pairKey);
                }
                return result;
            }, cancellationToken);
        }

        /// <summary>
        /// Finds the shortest route from start track to destination track with specified heading asynchronously.
        /// </summary>
        public static Task<RailPath> FindPathAsync(
            RailTrack startTrack,
            RailTrack destinationTrack,
            bool startForward,
            PathfinderOptions options = null,
            System.Threading.CancellationToken cancellationToken = default(System.Threading.CancellationToken))
        {
            if (startTrack == null || destinationTrack == null)
            {
                return Task.FromResult<RailPath>(null);
            }

            var opts = options != null ? options.Clone() : PathfinderOptions.Default;
            var graph = RailGraph.Instance ?? new RailGraph();
            if (!graph.IsInitialized)
            {
                graph.Initialize();
            }
            EnsureOptionsSnapshots(opts, graph);

            return Task.Run(() =>
            {
                if (cancellationToken.IsCancellationRequested) return null;
                var pf = new Pathfinder(graph);
                return pf.FindPath(startTrack, destinationTrack, startForward, opts);
            }, cancellationToken);
        }

        /// <summary>
        /// Coroutine wrapper around FindPathAsync that yields frames until the background path search completes.
        /// </summary>
        public static System.Collections.IEnumerator FindPathCoroutine(
            RailTrack startTrack,
            RailTrack destinationTrack,
            PathfinderOptions options,
            Action<RailPath> onComplete)
        {
            var task = FindPathAsync(startTrack, destinationTrack, options);
            while (!task.IsCompleted)
            {
                yield return null;
            }
            if (onComplete != null)
            {
                onComplete(task.Result);
            }
        }

        /// <summary>
        /// Finds the shortest route from start track to destination track.
        /// </summary>
        public RailPath FindPath(RailTrack startTrack, RailTrack destinationTrack, bool startForward = true, PathfinderOptions options = null)
        {
            return FindPathDirectedToEndNode(startTrack, destinationTrack, startForward, options, null);
        }

        private RailPath FindPathDirectedToEndNode(RailTrack startTrack, RailTrack destinationTrack, bool startForward, PathfinderOptions options, RailNode requiredDestEndNode)
        {
            if (startTrack == null || destinationTrack == null)
            {
                LogWarning("[Pathfinder] FindPath called with null startTrack or destinationTrack.");
                return null;
            }

            if (!_graph.IsInitialized)
            {
                _graph.Initialize();
            }

            var startEdge = _graph.GetEdge(startTrack);
            var destEdge = _graph.GetEdge(destinationTrack);

            if (startEdge == null || destEdge == null)
            {
                if (!Main.IsBackgroundThread)
                {
                    LogWarning(string.Format("[Pathfinder] Could not resolve edges for tracks '{0}' -> '{1}'.", startTrack.name, destinationTrack.name));
                }
                return null;
            }

            if (startTrack == destinationTrack)
            {
                if (requiredDestEndNode != null)
                    return null;
                return CreateSingleTrackPath(startEdge);
            }

            options = options ?? PathfinderOptions.Default;
            if (!Main.IsBackgroundThread)
            {
                EnsureOptionsSnapshots(options, _graph);
            }

            RailNode startNode = startForward ? startEdge.ToNode : startEdge.FromNode;
            return RunAStar(startEdge, startNode, destEdge, options, requiredDestEndNode);
        }

        /// <summary>
        /// Finds the shortest route from start track to destination track searching both forward and reverse headings.
        /// Optimizes search by inspecting dead ends, preferring the direction pointing towards destination,
        /// skipping opposing search if a direct route is found, and bounding reverse distance to the primary route length.
        /// </summary>
        public RailPath FindPath(RailTrack startTrack, RailTrack destinationTrack, PathfinderOptions options)
        {
            if (startTrack == null || destinationTrack == null) return null;

            if (!_graph.IsInitialized)
            {
                _graph.Initialize();
            }

            var startEdge = _graph.GetEdge(startTrack);
            var destEdge = _graph.GetEdge(destinationTrack);

            if (startEdge == null || destEdge == null)
            {
                return null;
            }

            if (startTrack == destinationTrack)
            {
                return CreateSingleTrackPath(startEdge);
            }

            options = options ?? PathfinderOptions.Default;
            if (!Main.IsBackgroundThread)
            {
                EnsureOptionsSnapshots(options, _graph);
            }

            // 1. Dead-end check: Buffer stops / dead ends cannot be exited
            bool toNodeDeadEnd = startEdge.ToNode != null && startEdge.ToNode.IsDeadEnd;
            bool fromNodeDeadEnd = startEdge.FromNode != null && startEdge.FromNode.IsDeadEnd;

            if (toNodeDeadEnd && fromNodeDeadEnd)
            {
                // Isolated track with dead ends on both sides
                return null;
            }
            if (toNodeDeadEnd)
            {
                // Forward departure reaches buffer stop, search reverse only
                return FindPath(startTrack, destinationTrack, false, options);
            }
            if (fromNodeDeadEnd)
            {
                // Reverse departure reaches buffer stop, search forward only
                return FindPath(startTrack, destinationTrack, true, options);
            }

            // 2. Directional heuristic: Determine which direction faces towards destination
            Vector3 startPos = startEdge.GetMidPoint();
            Vector3 destPos = destEdge.GetMidPoint();
            Vector3 trackDir = (startEdge.ToNode != null && startEdge.FromNode != null)
                ? (startEdge.ToNode.Position - startEdge.FromNode.Position).normalized
                : Vector3.forward;
            Vector3 toDest = (destPos - startPos).normalized;
            bool searchForwardFirst = Vector3.Dot(trackDir, toDest) >= 0f;

            // Execute primary search in preferred direction
            var primaryPath = FindPath(startTrack, destinationTrack, searchForwardFirst, options);

            // 3. Early skip: If primary path is reasonably direct, opposing departure is guaranteed to be a huge detour
            float straightDist = Vector3.Distance(startPos, destPos);
            if (primaryPath != null && primaryPath.IsValid)
            {
                if (primaryPath.TotalDistance <= Math.Max(1000f, straightDist * 1.5f))
                {
                    return primaryPath;
                }
            }

            // 4. Bounded secondary search: Bound MaxSearchDistance by primary route distance so it aborts early if worse
            PathfinderOptions secondaryOptions = options;
            if (primaryPath != null && primaryPath.IsValid && primaryPath.TotalDistance < options.MaxSearchDistance)
            {
                secondaryOptions = options.Clone();
                secondaryOptions.MaxSearchDistance = primaryPath.TotalDistance;
            }

            var secondaryPath = FindPath(startTrack, destinationTrack, !searchForwardFirst, secondaryOptions);

            if (primaryPath == null) return secondaryPath;
            if (secondaryPath == null) return primaryPath;

            return primaryPath.TotalDistance <= secondaryPath.TotalDistance ? primaryPath : secondaryPath;
        }

        /// <summary>
        /// Finds the shortest route between two rail nodes.
        /// </summary>
        public RailPath FindPath(RailNode startNode, RailNode destinationNode, PathfinderOptions options = null)
        {
            if (startNode == null || destinationNode == null) return null;

            if (!_graph.IsInitialized)
            {
                _graph.Initialize();
            }

            if (startNode == destinationNode)
            {
                return new RailPath(new List<RailTrack>(), new List<RailEdge>(), new List<RailNode> { startNode }, new Dictionary<Junction, byte>(), new List<SwitchAction>(), new List<float>(), 0f);
            }

            options = options ?? PathfinderOptions.Default;
            if (!Main.IsBackgroundThread)
            {
                EnsureOptionsSnapshots(options, _graph);
            }
            return RunAStar(null, startNode, destinationNode, options);
        }

        /// <summary>
        /// Builds a RailPath directly from an ordered contiguous list of RailTracks.
        /// </summary>
        public RailPath BuildPathFromTracks(List<RailTrack> tracks)
        {
            if (tracks == null || tracks.Count == 0) return null;

            if (!_graph.IsInitialized)
            {
                _graph.Initialize();
            }

            var pathTracks = new List<RailTrack>();
            var pathEdges = new List<RailEdge>();
            var pathNodes = new List<RailNode>();
            var switchBranches = new Dictionary<Junction, byte>();
            var orderedSwitches = new List<SwitchAction>();
            var speedLimits = new List<float>();
            float totalDist = 0f;

            for (int i = 0; i < tracks.Count; i++)
            {
                var trk = tracks[i];
                if (trk == null) continue;

                var edge = _graph.GetEdge(trk);
                if (edge == null) continue;

                pathTracks.Add(trk);
                pathEdges.Add(edge);
                speedLimits.Add(edge.SpeedLimit);
                totalDist += edge.Length;

                if (i == 0)
                {
                    if (tracks.Count > 1)
                    {
                        var nextEdge = _graph.GetEdge(tracks[1]);
                        var sharedNode = _graph.GetConnectingNode(edge, nextEdge);
                        var startNode = (sharedNode == edge.ToNode) ? edge.FromNode : edge.ToNode;
                        if (startNode != null) pathNodes.Add(startNode);
                        if (sharedNode != null) pathNodes.Add(sharedNode);
                    }
                    else
                    {
                        if (edge.FromNode != null) pathNodes.Add(edge.FromNode);
                        if (edge.ToNode != null) pathNodes.Add(edge.ToNode);
                    }
                }
                else
                {
                    var prevEdge = pathEdges[pathEdges.Count - 2];
                    var sharedNode = _graph.GetConnectingNode(prevEdge, edge);
                    var otherNode = (sharedNode == edge.FromNode) ? edge.ToNode : edge.FromNode;
                    if (otherNode != null) pathNodes.Add(otherNode);

                    if (sharedNode != null && sharedNode.Junction != null)
                    {
                        byte requiredBranch = _graph.GetRequiredBranch(sharedNode, prevEdge, edge);
                        switchBranches[sharedNode.Junction] = requiredBranch;
                        orderedSwitches.Add(new SwitchAction(sharedNode.Junction, requiredBranch));
                    }
                }
            }

            if (pathTracks.Count == 0) return null;
            return new RailPath(pathTracks, pathEdges, pathNodes, switchBranches, orderedSwitches, speedLimits, totalDist);
        }

        /// <summary>
        /// Finds the shortest route between two world positions by snapping to the closest tracks.
        /// </summary>
        public RailPath FindPath(Vector3 startPosition, Vector3 destinationPosition, PathfinderOptions options = null)
        {
            if (!_graph.IsInitialized)
            {
                _graph.Initialize();
            }

            float d1, d2;
            var startEdge = _graph.GetClosestEdge(startPosition, out d1);
            var destEdge = _graph.GetClosestEdge(destinationPosition, out d2);

            if (startEdge == null || destEdge == null)
            {
                LogWarning("[Pathfinder] Could not snap start/destination position to rail graph.");
                return null;
            }

            return FindPath(startEdge.Track, destEdge.Track, options ?? PathfinderOptions.Default);
        }

        /// <summary>
        /// Finds the shortest route for a train car taking its current orientation into account.
        /// </summary>
        public RailPath FindPath(TrainCar trainCar, RailTrack destinationTrack, PathfinderOptions options = null)
        {
            if (trainCar == null || destinationTrack == null) return null;

            RailTrack currentTrack = null;
            if (trainCar.RearBogie != null) currentTrack = trainCar.RearBogie.track;
            if (currentTrack == null && trainCar.FrontBogie != null) currentTrack = trainCar.FrontBogie.track;

            if (currentTrack == null) return null;

            options = options ?? new PathfinderOptions { Requester = trainCar };

            bool forward = true;
            if (trainCar.FrontBogie != null && trainCar.RearBogie != null && currentTrack.curve != null)
            {
                Vector3 carForward = trainCar.transform.forward;
                Vector3 trackTangent = currentTrack.curve.GetTangentAt(0.5f).normalized;
                forward = Vector3.Dot(carForward, trackTangent) >= 0f;
            }

            return FindPath(currentTrack, destinationTrack, forward, options);
        }

        // CRITICAL INVARIANT [WRK-13]: Package 5 Bounded Reverse Shove limits & topological run-around discovery
        public const float MaxReverseShoveMeters = 1200f;
        public const int MaxReverseShoveTracks = 8;
        public const float MinRunAroundSavingsMeters = 500f;
        public const float MinReverseShoveSavingsMeters = 500f;
        public const float MinLightFlipSavingsMeters = 1.0f;
        public const float MinDestShoveTrackClearanceMarginMeters = 20f;
        private const float DestShoveFinalEntryMarginMeters = 12f;
        private const int MaxPocketHops = 8;
        private const float MaxPocketSearchMeters = 350f;
        private const float MaxRunAroundLoopMeters = 2500f;
        private const float RunAroundPocketSafetyMarginMeters = 24f;
        private const float RunAroundDeadEndPocketSafetyMarginMeters = 8.5f;
        private const int MaxPocketsPerSide = 8;
        private const int MaxRunAroundLoopPairs = 12;

        /// <summary>
        /// Returns true when a Run-Around replaces a valid forward route (saves &gt;= 500m and departure + loop &lt; forward),
        /// or unconditionally when no valid forward route exists.
        /// </summary>
        public static bool ShouldPreferRunAroundOverForward(RailPath forwardPath, RunAroundPlan raPlan)
        {
            if (raPlan == null || !IsPathContiguous(raPlan.DeparturePath) || raPlan.LoopPath == null)
                return false;
            if (!IsPathContiguous(forwardPath))
                return true;
            float fwdDist = forwardPath.TotalDistance;
            float revDist = raPlan.DeparturePath.TotalDistance;
            float loopDist = raPlan.LoopPath.TotalDistance;
            return (fwdDist - revDist >= MinRunAroundSavingsMeters) && (revDist + loopDist < fwdDist);
        }

        /// <summary>
        /// Returns true when a Reverse Shove (Switchback or Shove-to-Loop) saves at least MinReverseShoveSavingsMeters
        /// net after accounting for shove distance (and loop distance for ReverseShoveToLoop),
        /// or unconditionally when no valid forward route exists.
        /// </summary>
        public static bool ShouldPreferReverseShoveOverForward(RailPath forwardPath, ReverseShovePlan rsPlan)
        {
            if (rsPlan == null || !IsPathContiguous(rsPlan.ForwardDeparturePath))
                return false;
            if (!IsPathContiguous(forwardPath))
                return true;
            float baseHaulDist = (rsPlan.DepartureDestinationShove != null && rsPlan.DepartureDestinationShove.EffectiveTotalDistance > 0f)
                ? rsPlan.DepartureDestinationShove.EffectiveTotalDistance
                : rsPlan.ForwardDeparturePath.TotalDistance;
            float maneuverOverhead = Mathf.Max(0f, rsPlan.ShoveDistance);
            if (rsPlan.EndsInRunAround)
            {
                if (rsPlan.PostShoveRunAround == null || rsPlan.PostShoveRunAround.LoopPath == null)
                    return false;
                maneuverOverhead += Mathf.Max(0f, rsPlan.PostShoveRunAround.LoopPath.TotalDistance);
            }
            return (forwardPath.TotalDistance - (baseHaulDist + maneuverOverhead)) >= MinReverseShoveSavingsMeters;
        }

        /// <summary>
        /// Returns true when a Destination Reverse Shove reaches an otherwise unreachable Spur/Yard Track,
        /// or beats an existing forward route by at least MinReverseShoveSavingsMeters after pull-past and shove overhead.
        /// </summary>
        public static bool ShouldPreferDestinationReverseShoveOverForward(RailPath forwardPath, DestinationReverseShovePlan dsPlan)
        {
            if (dsPlan == null || !IsPathContiguous(dsPlan.ApproachPath) || !IsPathContiguous(dsPlan.ShovePath))
                return false;
            if (!IsPathContiguous(forwardPath))
                return true;
            return (forwardPath.TotalDistance - dsPlan.EffectiveTotalDistance) >= MinReverseShoveSavingsMeters;
        }

        /// <summary>
        /// Returns true when a Light-Engine direction flip is shorter than a valid forward route,
        /// or unconditionally when no valid forward route exists.
        /// </summary>
        public static bool ShouldPreferLightFlipOverForward(RailPath forwardPath, RailPath flipPath)
        {
            if (!IsPathContiguous(flipPath))
                return false;
            if (!IsPathContiguous(forwardPath))
                return true;
            return flipPath.TotalDistance + MinLightFlipSavingsMeters < forwardPath.TotalDistance;
        }

        private struct PocketCandidate
        {
            public List<RailTrack> Tracks;
            public RailEdge PocketEdge;
            public RailNode ReversalNode;
            public bool CrossedClearSwitch;
            public float CumulativeBeyondEarliestSwitch;
            public float TotalDistanceFromStart;
            public bool ReverseForwardTowardSwitch;
        }

        private static bool DoesSwitchConnectTracks(Junction j, RailTrack tA, RailTrack tB)
        {
            if (j == null || tA == null || tB == null) return false;
            bool aIn = (j.inBranch != null && j.inBranch.track == tA);
            bool bIn = (j.inBranch != null && j.inBranch.track == tB);
            bool aOut = false;
            bool bOut = false;
            if (j.outBranches != null)
            {
                for (int i = 0; i < j.outBranches.Count; i++)
                {
                    var br = j.outBranches[i];
                    if (br == null) continue;
                    if (br.track == tA) aOut = true;
                    if (br.track == tB) bOut = true;
                }
            }
            return (aIn && bOut) || (bIn && aOut);
        }

        private static Junction FindConnectingSwitch(RailNode sharedNode, RailEdge edgeA, RailEdge edgeB)
        {
            if (edgeA == null || edgeB == null || edgeA.Track == null || edgeB.Track == null) return null;
            if (sharedNode != null && sharedNode.Junction != null && DoesSwitchConnectTracks(sharedNode.Junction, edgeA.Track, edgeB.Track))
                return sharedNode.Junction;
            if (edgeA.Track.inJunction != null && DoesSwitchConnectTracks(edgeA.Track.inJunction, edgeA.Track, edgeB.Track))
                return edgeA.Track.inJunction;
            if (edgeA.Track.outJunction != null && DoesSwitchConnectTracks(edgeA.Track.outJunction, edgeA.Track, edgeB.Track))
                return edgeA.Track.outJunction;
            if (edgeB.Track.inJunction != null && DoesSwitchConnectTracks(edgeB.Track.inJunction, edgeA.Track, edgeB.Track))
                return edgeB.Track.inJunction;
            if (edgeB.Track.outJunction != null && DoesSwitchConnectTracks(edgeB.Track.outJunction, edgeA.Track, edgeB.Track))
                return edgeB.Track.outJunction;
            return null;
        }

        private static bool TryGetRequiredBranchForSwitch(Junction j, RailTrack trackA, RailTrack trackB, out byte branch)
        {
            branch = 0;
            if (j == null || trackA == null || trackB == null || j.inBranch == null || j.outBranches == null) return false;
            if (j.inBranch.track == trackA)
            {
                for (int i = 0; i < j.outBranches.Count; i++)
                {
                    if (j.outBranches[i] != null && j.outBranches[i].track == trackB)
                    {
                        branch = (byte)i;
                        return true;
                    }
                }
            }
            else if (j.inBranch.track == trackB)
            {
                for (int i = 0; i < j.outBranches.Count; i++)
                {
                    if (j.outBranches[i] != null && j.outBranches[i].track == trackA)
                    {
                        branch = (byte)i;
                        return true;
                    }
                }
            }
            return false;
        }

        public static bool IsPathContiguous(RailPath path)
        {
            return path != null && path.IsValid && path.Tracks != null && path.Edges != null && path.Nodes != null
                && path.Tracks.Count >= 2 && path.Edges.Count == path.Tracks.Count && path.Nodes.Count == path.Edges.Count + 1;
        }

        private bool IsTrackBlockedForTurnaround(RailEdge edge, PathfinderOptions opts, HashSet<RailTrack> extraExcluded)
        {
            if (edge == null || edge.Track == null) return true;
            // CRITICAL INVARIANT [RGR-06]: Fail closed if occupancy snapshot is absent.
            if (opts == null || opts.OccupiedTracksSnapshot == null) return true;
            if (extraExcluded != null && extraExcluded.Contains(edge.Track)) return true;
            if (opts.ExcludedTracks != null && opts.ExcludedTracks.Contains(edge.Track)) return true;
            if (opts.OccupiedTracksSnapshot.Contains(edge.Track)) return true;
            if (opts.PlayerOccupiedTracksSnapshot != null && opts.PlayerOccupiedTracksSnapshot.Contains(edge.Track)) return true;
            bool hasMil = opts.HasMilitaryLicenseSnapshot.HasValue ? opts.HasMilitaryLicenseSnapshot.Value : false;
            if (!hasMil && edge.IsGatedMilitaryTrack) return true;
            if (_graph != null && _graph.IsTrackReservedByOther(edge.Track, opts.Requester))
            {
                // [RGR-13]: Do not let a distant healthy moving AI train's route reservation permanently block a physically empty yard throat/pocket.
                bool isTransientReservedOnly = opts.AllowTransientAIPassThrough
                    && opts.TransientMovingAIReservedTracksSnapshot != null
                    && opts.TransientMovingAIReservedTracksSnapshot.Contains(edge.Track);
                if (!isTransientReservedOnly)
                    return true;
            }
            return false;
        }

        private struct PocketCollectionStats
        {
            public bool AnySwitchFouled;
            public bool AnyTrackBlocked;
            public bool AnyDeadEndTooShort;
            public bool AnyOpenTooShort;
            public float BestDeadEndLen;
            public float BestDeadEndReq;
            public string BestDeadEndTrackName;
            public float BestOpenLen;
            public float BestOpenReq;
            public string BestOpenTrackName;
            public string BlockedTrackName;
        }

        private List<PocketCandidate> CollectClearReversalPockets(
            RailEdge startEdge,
            RailNode exitNode,
            float requiredClearLength,
            float deadEndRequiredClearLength,
            HashSet<RailTrack> consistOccupiedTracks,
            HashSet<Junction> fouledSwitches,
            PathfinderOptions opts,
            out PocketCollectionStats stats)
        {
            stats = new PocketCollectionStats();
            var results = new List<PocketCandidate>();
            if (startEdge == null || exitNode == null || exitNode.IsDeadEnd) return results;

            var queue = new Queue<PocketCandidate>();
            var visited = new HashSet<int>();
            visited.Add(startEdge.Id);

            var firstOutgoing = _graph.GetTraversableEdges(exitNode, startEdge);
            if (firstOutgoing == null || firstOutgoing.Length == 0) return results;

            for (int i = 0; i < firstOutgoing.Length; i++)
            {
                var nextEdge = firstOutgoing[i];
                if (nextEdge == null) continue;
                if (IsTrackBlockedForTurnaround(nextEdge, opts, consistOccupiedTracks))
                {
                    if (consistOccupiedTracks == null || !consistOccupiedTracks.Contains(nextEdge.Track))
                    {
                        stats.AnyTrackBlocked = true;
                        if (string.IsNullOrEmpty(stats.BlockedTrackName)) stats.BlockedTrackName = nextEdge.TrackName;
                    }
                    continue;
                }
                var farNode = nextEdge.GetOtherNode(exitNode);
                if (farNode == null) continue;

                Junction throatSwitch = FindConnectingSwitch(exitNode, startEdge, nextEdge);
                bool throatFouled = (throatSwitch != null && fouledSwitches != null && fouledSwitches.Contains(throatSwitch));
                if (throatFouled)
                {
                    stats.AnySwitchFouled = true;
                    continue;
                }

                bool crossedClear = (throatSwitch != null);
                var cand = new PocketCandidate
                {
                    Tracks = new List<RailTrack> { startEdge.Track, nextEdge.Track },
                    PocketEdge = nextEdge,
                    ReversalNode = farNode,
                    CrossedClearSwitch = crossedClear,
                    CumulativeBeyondEarliestSwitch = crossedClear ? nextEdge.Length : 0f,
                    TotalDistanceFromStart = nextEdge.Length,
                    ReverseForwardTowardSwitch = (exitNode == nextEdge.ToNode)
                };
                float minLen = farNode.IsDeadEnd ? deadEndRequiredClearLength : requiredClearLength;
                if (cand.CrossedClearSwitch && cand.CumulativeBeyondEarliestSwitch >= minLen)
                {
                    results.Add(cand);
                }
                else if (cand.CrossedClearSwitch)
                {
                    if (farNode.IsDeadEnd)
                    {
                        stats.AnyDeadEndTooShort = true;
                        if (cand.CumulativeBeyondEarliestSwitch > stats.BestDeadEndLen)
                        {
                            stats.BestDeadEndLen = cand.CumulativeBeyondEarliestSwitch;
                            stats.BestDeadEndReq = minLen;
                            stats.BestDeadEndTrackName = nextEdge.TrackName;
                        }
                    }
                    else
                    {
                        stats.AnyOpenTooShort = true;
                        if (cand.CumulativeBeyondEarliestSwitch > stats.BestOpenLen)
                        {
                            stats.BestOpenLen = cand.CumulativeBeyondEarliestSwitch;
                            stats.BestOpenReq = minLen;
                            stats.BestOpenTrackName = nextEdge.TrackName;
                        }
                    }
                }
                if (cand.Tracks.Count - 1 < MaxPocketHops && cand.TotalDistanceFromStart < MaxPocketSearchMeters && visited.Add(nextEdge.Id))
                {
                    queue.Enqueue(cand);
                }
            }

            while (queue.Count > 0 && results.Count < 24)
            {
                var cur = queue.Dequeue();
                if (cur.ReversalNode == null || cur.ReversalNode.IsDeadEnd) continue;
                if (cur.Tracks.Count - 1 >= MaxPocketHops || cur.TotalDistanceFromStart >= MaxPocketSearchMeters) continue;

                var outgoing = _graph.GetTraversableEdges(cur.ReversalNode, cur.PocketEdge);
                if (outgoing == null) continue;

                for (int i = 0; i < outgoing.Length; i++)
                {
                    var nextEdge = outgoing[i];
                    if (nextEdge == null) continue;
                    if (IsTrackBlockedForTurnaround(nextEdge, opts, consistOccupiedTracks))
                    {
                        if (consistOccupiedTracks == null || !consistOccupiedTracks.Contains(nextEdge.Track))
                        {
                            stats.AnyTrackBlocked = true;
                            if (string.IsNullOrEmpty(stats.BlockedTrackName)) stats.BlockedTrackName = nextEdge.TrackName;
                        }
                        continue;
                    }
                    if (cur.Tracks.Contains(nextEdge.Track)) continue;
                    var farNode = nextEdge.GetOtherNode(cur.ReversalNode);
                    if (farNode == null) continue;

                    Junction stepSwitch = FindConnectingSwitch(cur.ReversalNode, cur.PocketEdge, nextEdge);
                    bool stepFouled = (stepSwitch != null && fouledSwitches != null && fouledSwitches.Contains(stepSwitch));
                    if (stepFouled)
                    {
                        stats.AnySwitchFouled = true;
                        continue;
                    }

                    var nextTracks = new List<RailTrack>(cur.Tracks.Count + 1);
                    nextTracks.AddRange(cur.Tracks);
                    nextTracks.Add(nextEdge.Track);

                    bool revFwd = (cur.ReversalNode == nextEdge.ToNode);
                    bool crossedClear = cur.CrossedClearSwitch || (stepSwitch != null);
                    float beyondDist = cur.CrossedClearSwitch
                        ? (cur.CumulativeBeyondEarliestSwitch + nextEdge.Length)
                        : ((stepSwitch != null) ? nextEdge.Length : 0f);
                    float totalDist = cur.TotalDistanceFromStart + nextEdge.Length;

                    var nextCand = new PocketCandidate
                    {
                        Tracks = nextTracks,
                        PocketEdge = nextEdge,
                        ReversalNode = farNode,
                        CrossedClearSwitch = crossedClear,
                        CumulativeBeyondEarliestSwitch = beyondDist,
                        TotalDistanceFromStart = totalDist,
                        ReverseForwardTowardSwitch = revFwd
                    };

                    float minLen = farNode.IsDeadEnd ? deadEndRequiredClearLength : requiredClearLength;
                    if (nextCand.CrossedClearSwitch && nextCand.CumulativeBeyondEarliestSwitch >= minLen)
                    {
                        results.Add(nextCand);
                    }
                    else if (nextCand.CrossedClearSwitch)
                    {
                        if (farNode.IsDeadEnd)
                        {
                            stats.AnyDeadEndTooShort = true;
                            if (nextCand.CumulativeBeyondEarliestSwitch > stats.BestDeadEndLen)
                            {
                                stats.BestDeadEndLen = nextCand.CumulativeBeyondEarliestSwitch;
                                stats.BestDeadEndReq = minLen;
                                stats.BestDeadEndTrackName = nextEdge.TrackName;
                            }
                        }
                        else
                        {
                            stats.AnyOpenTooShort = true;
                            if (nextCand.CumulativeBeyondEarliestSwitch > stats.BestOpenLen)
                            {
                                stats.BestOpenLen = nextCand.CumulativeBeyondEarliestSwitch;
                                stats.BestOpenReq = minLen;
                                stats.BestOpenTrackName = nextEdge.TrackName;
                            }
                        }
                    }
                    if (visited.Add(nextEdge.Id))
                    {
                        queue.Enqueue(nextCand);
                    }
                }
            }

            // Always sort shortest-first so the tightest pocket is evaluated before deeper ladder pockets
            results.Sort((a, b) => a.TotalDistanceFromStart.CompareTo(b.TotalDistanceFromStart));
            if (results.Count > MaxPocketsPerSide)
            {
                results.RemoveRange(MaxPocketsPerSide, results.Count - MaxPocketsPerSide);
            }
            return results;
        }

        /// <summary>
        /// Package 5 Primary Turnaround: Topologically discovers a 100% unoccupied run-around loop
        /// around the parked Consist (never relying on RailEdge.ParallelEdge, which is null on Yard Tracks).
        /// Derives exact FrontSwitch / RearSwitch directly from the divergence/merge between AdvancePath,
        /// LoopPath, and SwitchBackPath (supporting multi-switch yard ladders and 24m switch splines).
        /// Preserves [RGR-09] (never clamps MaxSearchDistance) and [RGR-06] (StrictlyAvoidOccupied = true).
        /// Thread-safe under [RGR-03] when options snapshots and fouledJunctions are pre-populated on the Main Thread.
        /// </summary>
        private static void PopulatePocketFailureDiagnostics(
            bool isFront,
            PocketCollectionStats stats,
            string fallbackTrackName,
            out RunAroundDiagnostics diagnostics)
        {
            diagnostics = new RunAroundDiagnostics { TrackName = fallbackTrackName };
            if (stats.AnyDeadEndTooShort)
            {
                diagnostics.Reason = isFront ? RunAroundFailureReason.FrontPocketTooShort : RunAroundFailureReason.RearPocketTooShort;
                diagnostics.AvailableLengthMeters = stats.BestDeadEndLen;
                diagnostics.RequiredLengthMeters = stats.BestDeadEndReq;
                diagnostics.IsDeadEndPocket = true;
                if (!string.IsNullOrEmpty(stats.BestDeadEndTrackName)) diagnostics.TrackName = stats.BestDeadEndTrackName;
                return;
            }
            if (stats.AnySwitchFouled)
            {
                diagnostics.Reason = isFront ? RunAroundFailureReason.FrontSwitchFouled : RunAroundFailureReason.RearSwitchFouled;
                return;
            }
            if (stats.AnyTrackBlocked)
            {
                diagnostics.Reason = isFront ? RunAroundFailureReason.FrontPocketOccupied : RunAroundFailureReason.RearPocketOccupied;
                if (!string.IsNullOrEmpty(stats.BlockedTrackName)) diagnostics.TrackName = stats.BlockedTrackName;
                return;
            }
            if (stats.AnyOpenTooShort)
            {
                diagnostics.Reason = isFront ? RunAroundFailureReason.FrontPocketTooShort : RunAroundFailureReason.RearPocketTooShort;
                diagnostics.AvailableLengthMeters = stats.BestOpenLen;
                diagnostics.RequiredLengthMeters = stats.BestOpenReq;
                diagnostics.IsDeadEndPocket = false;
                if (!string.IsNullOrEmpty(stats.BestOpenTrackName)) diagnostics.TrackName = stats.BestOpenTrackName;
                return;
            }
            diagnostics.Reason = RunAroundFailureReason.NoClearParallelLoop;
        }

        public bool TryFindRunAroundPlan(
            RailTrack consistFrontTrack,
            RailTrack consistRearTrack,
            bool pullingForwardOnFrontTrack,
            HashSet<RailTrack> consistOccupiedTracks,
            float locoSetLength,
            RailTrack destTrack,
            PathfinderOptions baseOptions,
            out RunAroundPlan plan,
            HashSet<Junction> fouledJunctions = null,
            int maxLoopPairs = MaxRunAroundLoopPairs,
            RailPath existingForwardPath = null,
            float extraManeuverOverheadMeters = 0f,
            bool allowStandaloneDeparture = false)
        {
            RunAroundDiagnostics ignoredDiagnostics;
            DestinationReverseShovePlan ignoredDestShove;
            return TryFindRunAroundPlanWithDiagnostics(
                consistFrontTrack,
                consistRearTrack,
                pullingForwardOnFrontTrack,
                consistOccupiedTracks,
                locoSetLength,
                destTrack,
                baseOptions,
                out plan,
                out ignoredDiagnostics,
                fouledJunctions,
                maxLoopPairs,
                existingForwardPath,
                extraManeuverOverheadMeters,
                allowStandaloneDeparture,
                false,
                0f,
                out ignoredDestShove);
        }

        public bool TryFindRunAroundPlanWithDestinationShove(
            RailTrack consistFrontTrack,
            RailTrack consistRearTrack,
            bool pullingForwardOnFrontTrack,
            HashSet<RailTrack> consistOccupiedTracks,
            float locoSetLength,
            float consistLength,
            RailTrack destTrack,
            PathfinderOptions baseOptions,
            out RunAroundPlan plan,
            out RunAroundDiagnostics diagnostics,
            out DestinationReverseShovePlan destShovePlan,
            HashSet<Junction> fouledJunctions = null,
            int maxLoopPairs = MaxRunAroundLoopPairs,
            RailPath existingForwardPath = null,
            float extraManeuverOverheadMeters = 0f,
            bool allowDestinationShove = true)
        {
            return TryFindRunAroundPlanWithDiagnostics(
                consistFrontTrack,
                consistRearTrack,
                pullingForwardOnFrontTrack,
                consistOccupiedTracks,
                locoSetLength,
                destTrack,
                baseOptions,
                out plan,
                out diagnostics,
                fouledJunctions,
                maxLoopPairs,
                existingForwardPath,
                extraManeuverOverheadMeters,
                false,
                allowDestinationShove,
                consistLength,
                out destShovePlan);
        }

        public bool TryFindRunAroundPlanWithDiagnostics(
            RailTrack consistFrontTrack,
            RailTrack consistRearTrack,
            bool pullingForwardOnFrontTrack,
            HashSet<RailTrack> consistOccupiedTracks,
            float locoSetLength,
            RailTrack destTrack,
            PathfinderOptions baseOptions,
            out RunAroundPlan plan,
            out RunAroundDiagnostics diagnostics,
            HashSet<Junction> fouledJunctions = null,
            int maxLoopPairs = MaxRunAroundLoopPairs,
            RailPath existingForwardPath = null,
            float extraManeuverOverheadMeters = 0f,
            bool allowStandaloneDeparture = false)
        {
            DestinationReverseShovePlan ignoredDestShove;
            return TryFindRunAroundPlanWithDiagnostics(
                consistFrontTrack,
                consistRearTrack,
                pullingForwardOnFrontTrack,
                consistOccupiedTracks,
                locoSetLength,
                destTrack,
                baseOptions,
                out plan,
                out diagnostics,
                fouledJunctions,
                maxLoopPairs,
                existingForwardPath,
                extraManeuverOverheadMeters,
                allowStandaloneDeparture,
                false,
                0f,
                out ignoredDestShove);
        }

        private bool TryFindRunAroundPlanWithDiagnostics(
            RailTrack consistFrontTrack,
            RailTrack consistRearTrack,
            bool pullingForwardOnFrontTrack,
            HashSet<RailTrack> consistOccupiedTracks,
            float locoSetLength,
            RailTrack destTrack,
            PathfinderOptions baseOptions,
            out RunAroundPlan plan,
            out RunAroundDiagnostics diagnostics,
            HashSet<Junction> fouledJunctions,
            int maxLoopPairs,
            RailPath existingForwardPath,
            float extraManeuverOverheadMeters,
            bool allowStandaloneDeparture,
            bool allowDestinationShove,
            float consistLengthForDestShove,
            out DestinationReverseShovePlan destShovePlan)
        {
            plan = null;
            destShovePlan = null;
            diagnostics = new RunAroundDiagnostics { Reason = RunAroundFailureReason.InvalidTopology };
            // CRITICAL INVARIANT [WRK-16]: a Standalone Run-Around Order has no destination track, so destTrack may only be
            // null when allowStandaloneDeparture is true (DeparturePath then stays null and the maneuver parks on completion).
            if (_graph == null || !_graph.IsInitialized || consistFrontTrack == null || (destTrack == null && !allowStandaloneDeparture))
                return false;

            if (consistRearTrack == null) consistRearTrack = consistFrontTrack;

            var frontEdge = _graph.GetEdge(consistFrontTrack);
            var rearEdge = _graph.GetEdge(consistRearTrack);
            var destEdge = allowStandaloneDeparture ? null : _graph.GetEdge(destTrack);
            if (frontEdge == null || rearEdge == null || (!allowStandaloneDeparture && destEdge == null)) return false;

            diagnostics.TrackName = frontEdge.TrackName;

            RailNode frontExitNode = pullingForwardOnFrontTrack ? frontEdge.ToNode : frontEdge.FromNode;
            if (frontExitNode == null || frontExitNode.IsDeadEnd)
            {
                diagnostics.Reason = RunAroundFailureReason.FrontExitDeadEnd;
                return false;
            }

            // Determine rear exit node topologically by tracing consist-occupied chain away from frontExitNode
            RailNode rearExitNode;
            if (consistFrontTrack == consistRearTrack)
            {
                rearExitNode = pullingForwardOnFrontTrack ? frontEdge.FromNode : frontEdge.ToNode;
            }
            else
            {
                RailEdge tracedRearEdge;
                RailNode tracedRearExit;
                BuildInitialConsistShovePrefix(consistFrontTrack, pullingForwardOnFrontTrack, consistOccupiedTracks, out tracedRearEdge, out tracedRearExit);
                if (tracedRearEdge == rearEdge && tracedRearExit != null)
                {
                    rearExitNode = tracedRearExit;
                }
                else
                {
                    bool fromTouchesConsist = false;
                    bool toTouchesConsist = false;
                    if (consistOccupiedTracks != null)
                    {
                        if (rearEdge.FromNode != null && rearEdge.FromNode.IncidentEdges != null)
                        {
                            for (int i = 0; i < rearEdge.FromNode.IncidentEdges.Count; i++)
                            {
                                var ie = rearEdge.FromNode.IncidentEdges[i];
                                if (ie != null && ie != rearEdge && consistOccupiedTracks.Contains(ie.Track))
                                {
                                    fromTouchesConsist = true;
                                    break;
                                }
                            }
                        }
                        if (rearEdge.ToNode != null && rearEdge.ToNode.IncidentEdges != null)
                        {
                            for (int i = 0; i < rearEdge.ToNode.IncidentEdges.Count; i++)
                            {
                                var ie = rearEdge.ToNode.IncidentEdges[i];
                                if (ie != null && ie != rearEdge && consistOccupiedTracks.Contains(ie.Track))
                                {
                                    toTouchesConsist = true;
                                    break;
                                }
                            }
                        }
                    }
                    if (fromTouchesConsist && !toTouchesConsist) rearExitNode = rearEdge.ToNode;
                    else if (toTouchesConsist && !fromTouchesConsist) rearExitNode = rearEdge.FromNode;
                    else return false; // Ambiguous non-contiguous rear track topology
                }
            }

            if (rearExitNode == null || rearExitNode.IsDeadEnd)
            {
                diagnostics.Reason = RunAroundFailureReason.RearExitDeadEnd;
                diagnostics.TrackName = rearEdge.TrackName;
                return false;
            }

            var opts = (baseOptions != null) ? baseOptions.Clone() : new PathfinderOptions();
            opts.StrictlyAvoidOccupied = true; // [RGR-06]
            opts.AvoidOccupiedTracks = true;
            if (!Main.IsBackgroundThread)
            {
                EnsureOptionsSnapshots(opts, _graph);
            }

            // 1. Verify that after coupling to the rear end of the consist, pulling forward out of rearExitNode reaches destTrack
            // CRITICAL INVARIANT [WRK-16]: a Standalone Run-Around Order issues no departure route at all — there is no
            // destination to pull to, so no DeparturePath is verified and it stays null (never a single-track self path).
            RailPath departurePath = null;
            float departureEvalDist = 0f;
            if (!allowStandaloneDeparture)
            {
                bool departForwardFromRear = (rearExitNode == rearEdge.ToNode);
                var departOpts = opts.Clone();
                departOpts.StrictlyAvoidOccupied = true;
                departurePath = FindPath(consistRearTrack, destTrack, departForwardFromRear, departOpts);
                bool hasForwardDep = IsPathContiguous(departurePath);

                if (allowDestinationShove)
                {
                    DestinationReverseShovePlan dsDep;
                    float effConsistLen = Mathf.Max(12f, consistLengthForDestShove > 0f ? consistLengthForDestShove : opts.ConsistLength);
                    if (TryFindDestinationReverseShovePlan(consistRearTrack, departForwardFromRear, consistOccupiedTracks, effConsistLen, destTrack, departOpts, out dsDep, maxCandidateEvaluations: 6, existingForwardPath: hasForwardDep ? departurePath : null)
                        && ShouldPreferDestinationReverseShoveOverForward(hasForwardDep ? departurePath : null, dsDep))
                    {
                        destShovePlan = dsDep;
                        departurePath = dsDep.ApproachPath;
                        departureEvalDist = dsDep.EffectiveTotalDistance;
                    }
                }

                if (!IsPathContiguous(departurePath))
                {
                    diagnostics.Reason = RunAroundFailureReason.NoDepartureRoute;
                    return false;
                }
                if (destShovePlan == null)
                {
                    departureEvalDist = departurePath.TotalDistance;
                }
            }
            bool hasForwardFallback = IsPathContiguous(existingForwardPath);
            float safeOverhead = Mathf.Max(0f, extraManeuverOverheadMeters);
            float minSavings = (safeOverhead > 0f) ? MinReverseShoveSavingsMeters : MinRunAroundSavingsMeters;
            if (hasForwardFallback && departurePath != null
                && existingForwardPath.TotalDistance - (departureEvalDist + safeOverhead) < minSavings)
            {
                destShovePlan = null;
                diagnostics.Reason = RunAroundFailureReason.NoDepartureRoute;
                return false;
            }

            var occupiedSet = consistOccupiedTracks != null
                ? new HashSet<RailTrack>(consistOccupiedTracks)
                : new HashSet<RailTrack> { consistFrontTrack, consistRearTrack };

            float requiredPocketLen = Mathf.Max(16f, locoSetLength) + RunAroundPocketSafetyMarginMeters;
            float deadEndRequiredPocketLen = Mathf.Max(8f, locoSetLength) + RunAroundDeadEndPocketSafetyMarginMeters;

            // 2. Collect clear forward headshunt pockets and rear tailshunt pockets (deduplicated by PocketEdge, sorted shortest-first)
            PocketCollectionStats frontStats;
            var frontPockets = CollectClearReversalPockets(frontEdge, frontExitNode, requiredPocketLen, deadEndRequiredPocketLen, occupiedSet, fouledJunctions, opts, out frontStats);
            if (frontPockets.Count == 0)
            {
                PopulatePocketFailureDiagnostics(true, frontStats, frontEdge.TrackName, out diagnostics);
                return false;
            }

            PocketCollectionStats rearStats;
            var rearPockets = CollectClearReversalPockets(rearEdge, rearExitNode, requiredPocketLen, deadEndRequiredPocketLen, occupiedSet, fouledJunctions, opts, out rearStats);
            if (rearPockets.Count == 0)
            {
                PopulatePocketFailureDiagnostics(false, rearStats, rearEdge.TrackName, out diagnostics);
                return false;
            }

            // 3. Search for a 100% unoccupied local run-around loop connecting a front pocket to a rear pocket
            // CRITICAL INVARIANT [RGR-09]: NEVER clamp MaxSearchDistance (it compares against penalty-inflated A* cost);
            // bound local loops strictly by physical distance (MaxRunAroundLoopMeters).
            bool sawFrontTooShort = false;
            float bestLoopFrontAvail = 0f;
            float bestLoopFrontReq = 0f;
            bool bestLoopFrontDeadEnd = false;
            string bestLoopFrontTrack = null;

            bool sawRearTooShort = false;
            float bestLoopRearAvail = 0f;
            float bestLoopRearReq = 0f;
            bool bestLoopRearDeadEnd = false;
            string bestLoopRearTrack = null;

            bool sawFrontFouled = false;
            bool sawRearFouled = false;

            int pairsTested = 0;
            for (int f = 0; f < frontPockets.Count && pairsTested < maxLoopPairs; f++)
            {
                var fp = frontPockets[f];
                for (int r = 0; r < rearPockets.Count && pairsTested < maxLoopPairs; r++)
                {
                    var rp = rearPockets[r];
                    if (fp.PocketEdge == null || rp.PocketEdge == null || fp.PocketEdge.Track == rp.PocketEdge.Track)
                        continue;

                    pairsTested++;
                    var loopOpts = opts.Clone();
                    loopOpts.StrictlyAvoidOccupied = true; // [RGR-06]
                    loopOpts.AllowTransientAIPassThrough = false; // [RGR-13]: Local uncoupled run-around loop must be 100% physically clear
                    loopOpts.AllowShuntingDetour = true;
                    loopOpts.AllowWrongDirection = true;
                    loopOpts.PreferSpeedOverDistance = false;
                    loopOpts.PreventPlayerOvertake = false;
                    loopOpts.ConsistLength = Mathf.Max(12f, locoSetLength);
                    // Preserve full opts.MaxSearchDistance per [RGR-09]
                    if (loopOpts.ExcludedTracks == null) loopOpts.ExcludedTracks = new HashSet<RailTrack>();
                    foreach (var ct in occupiedSet)
                    {
                        if (ct != null) loopOpts.ExcludedTracks.Add(ct);
                    }

                    var loopPath = FindPath(fp.PocketEdge.Track, rp.PocketEdge.Track, fp.ReverseForwardTowardSwitch, loopOpts);
                    if (!IsPathContiguous(loopPath) || loopPath.Tracks.Count < 3)
                        continue;
                    if (loopPath.TotalDistance > MaxRunAroundLoopMeters)
                        continue;
                    if (hasForwardFallback)
                    {
                        if (safeOverhead > 0f)
                        {
                            if (existingForwardPath.TotalDistance - (departurePath.TotalDistance + safeOverhead + loopPath.TotalDistance) < MinReverseShoveSavingsMeters)
                                continue;
                        }
                        else if (departurePath.TotalDistance + loopPath.TotalDistance >= existingForwardPath.TotalDistance)
                        {
                            continue;
                        }
                    }

                    // Verify loop enters rp.PocketEdge heading AWAY from consistRearTrack (into the rear pocket)
                    if (loopPath.Nodes[loopPath.Nodes.Count - 1] != rp.ReversalNode)
                        continue;

                    var advancePath = BuildPathFromTracks(fp.Tracks);
                    var switchBackTracks = new List<RailTrack>(rp.Tracks.Count);
                    for (int k = rp.Tracks.Count - 1; k >= 0; k--)
                    {
                        switchBackTracks.Add(rp.Tracks[k]);
                    }
                    var switchBackPath = BuildPathFromTracks(switchBackTracks);
                    if (!IsPathContiguous(advancePath) || !IsPathContiguous(switchBackPath))
                        continue;

                    // CRITICAL INVARIANT [WRK-13]: Derive the exact front divergence Switch and rear merge Switch
                    // from the actual overlap of AdvancePath / LoopPath / SwitchBackPath so multi-switch yard ladders
                    // and 24m switch splines never misalign FrontSwitch/RearSwitch or fall back to branch 0.
                    int fShared = 0;
                    int maxFShared = Mathf.Min(fp.Tracks.Count - 1, loopPath.Tracks.Count - 1);
                    while (fShared + 1 < maxFShared && fp.Tracks[fp.Tracks.Count - 1 - (fShared + 1)] == loopPath.Tracks[fShared + 1])
                    {
                        fShared++;
                    }
                    int fpDivIdx = fp.Tracks.Count - 1 - fShared;
                    if (fpDivIdx <= 0 || fShared + 1 >= loopPath.Tracks.Count)
                        continue;

                    Junction frontSwitch = FindConnectingSwitch(loopPath.Nodes[fShared + 1], loopPath.Edges[fShared], loopPath.Edges[fShared + 1]);
                    if (frontSwitch == null)
                        continue;
                    if (fouledJunctions != null && fouledJunctions.Contains(frontSwitch))
                    {
                        sawFrontFouled = true;
                        continue;
                    }
                    if (!DoesSwitchConnectTracks(frontSwitch, fp.Tracks[fpDivIdx - 1], fp.Tracks[fpDivIdx]))
                        continue;

                    float frontPocketBeyondLen = 0f;
                    for (int p = fpDivIdx; p < advancePath.Edges.Count; p++)
                    {
                        if (advancePath.Edges[p] != null) frontPocketBeyondLen += advancePath.Edges[p].Length;
                    }
                    bool frontDeadEnd = (fp.ReversalNode != null && fp.ReversalNode.IsDeadEnd);
                    float minFrontPocketLen = frontDeadEnd ? deadEndRequiredPocketLen : requiredPocketLen;
                    if (frontPocketBeyondLen < minFrontPocketLen)
                    {
                        sawFrontTooShort = true;
                        if (frontPocketBeyondLen > bestLoopFrontAvail)
                        {
                            bestLoopFrontAvail = frontPocketBeyondLen;
                            bestLoopFrontReq = minFrontPocketLen;
                            bestLoopFrontDeadEnd = frontDeadEnd;
                            bestLoopFrontTrack = fp.PocketEdge.TrackName;
                        }
                        continue;
                    }

                    byte frontLoopBr;
                    if (!TryGetRequiredBranchForSwitch(frontSwitch, loopPath.Tracks[fShared], loopPath.Tracks[fShared + 1], out frontLoopBr))
                        continue;

                    int rShared = 0;
                    int maxRShared = Mathf.Min(switchBackPath.Tracks.Count - 1, loopPath.Tracks.Count - 1);
                    while (rShared + 1 < maxRShared && switchBackPath.Tracks[rShared + 1] == loopPath.Tracks[loopPath.Tracks.Count - 1 - (rShared + 1)])
                    {
                        rShared++;
                    }
                    int loopMergeIdx = loopPath.Tracks.Count - 1 - rShared;
                    if (loopMergeIdx <= 0 || rShared + 1 >= switchBackPath.Tracks.Count)
                        continue;

                    Junction rearSwitch = FindConnectingSwitch(switchBackPath.Nodes[rShared + 1], switchBackPath.Edges[rShared], switchBackPath.Edges[rShared + 1]);
                    if (rearSwitch == null)
                        continue;
                    if (fouledJunctions != null && fouledJunctions.Contains(rearSwitch))
                    {
                        sawRearFouled = true;
                        continue;
                    }
                    if (!DoesSwitchConnectTracks(rearSwitch, loopPath.Tracks[loopMergeIdx - 1], loopPath.Tracks[loopMergeIdx]))
                        continue;

                    float rearPocketBeyondLen = 0f;
                    for (int p = 0; p <= rShared; p++)
                    {
                        if (switchBackPath.Edges[p] != null) rearPocketBeyondLen += switchBackPath.Edges[p].Length;
                    }
                    bool rearDeadEnd = (rp.ReversalNode != null && rp.ReversalNode.IsDeadEnd);
                    float minRearPocketLen = rearDeadEnd ? deadEndRequiredPocketLen : requiredPocketLen;
                    if (rearPocketBeyondLen < minRearPocketLen)
                    {
                        sawRearTooShort = true;
                        if (rearPocketBeyondLen > bestLoopRearAvail)
                        {
                            bestLoopRearAvail = rearPocketBeyondLen;
                            bestLoopRearReq = minRearPocketLen;
                            bestLoopRearDeadEnd = rearDeadEnd;
                            bestLoopRearTrack = rp.PocketEdge.TrackName;
                        }
                        continue;
                    }

                    byte rearConsistBr;
                    if (!TryGetRequiredBranchForSwitch(rearSwitch, switchBackPath.Tracks[rShared], switchBackPath.Tracks[rShared + 1], out rearConsistBr))
                        continue;

                    plan = new RunAroundPlan
                    {
                        ConsistFrontTrack = consistFrontTrack,
                        ConsistRearTrack = consistRearTrack,
                        ConsistOccupiedTracks = new HashSet<RailTrack>(occupiedSet),
                        FrontSwitch = frontSwitch,
                        AdvancePath = advancePath,
                        FrontPocketTrack = fp.PocketEdge.Track,
                        FrontLoopBranch = frontLoopBr,
                        LoopPath = loopPath,
                        RearSwitch = rearSwitch,
                        RearPocketTrack = rp.PocketEdge.Track,
                        RearConsistBranch = rearConsistBr,
                        SwitchBackPath = switchBackPath,
                        DeparturePath = departurePath,
                        TotalManeuverDistance = advancePath.TotalDistance + loopPath.TotalDistance + switchBackPath.TotalDistance
                    };
                    diagnostics.Reason = RunAroundFailureReason.None;
                    return true;
                }
            }

            if (sawFrontTooShort)
            {
                diagnostics.Reason = RunAroundFailureReason.FrontPocketTooShort;
                diagnostics.AvailableLengthMeters = bestLoopFrontAvail;
                diagnostics.RequiredLengthMeters = bestLoopFrontReq;
                diagnostics.IsDeadEndPocket = bestLoopFrontDeadEnd;
                diagnostics.TrackName = bestLoopFrontTrack ?? frontEdge.TrackName;
            }
            else if (sawRearTooShort)
            {
                diagnostics.Reason = RunAroundFailureReason.RearPocketTooShort;
                diagnostics.AvailableLengthMeters = bestLoopRearAvail;
                diagnostics.RequiredLengthMeters = bestLoopRearReq;
                diagnostics.IsDeadEndPocket = bestLoopRearDeadEnd;
                diagnostics.TrackName = bestLoopRearTrack ?? rearEdge.TrackName;
            }
            else if (sawFrontFouled)
            {
                diagnostics.Reason = RunAroundFailureReason.FrontSwitchFouled;
            }
            else if (sawRearFouled)
            {
                diagnostics.Reason = RunAroundFailureReason.RearSwitchFouled;
            }
            else
            {
                diagnostics.Reason = RunAroundFailureReason.NoClearParallelLoop;
            }
            return false;
        }

        private struct ShoveSearchNode
        {
            public List<RailTrack> Tracks;
            public RailEdge CurrentEdge;
            public RailNode LeadingNode;
            public RailNode EntryNode;
            public float PriorDistance;
        }

        /// <summary>
        /// Traces the ordered consist-occupied track chain from originTrack toward the rear-most occupied track
        /// so reverse-shove BFS starts behind any switches already straddled by the consist's own wagons.
        /// </summary>
        private List<RailTrack> BuildInitialConsistShovePrefix(RailTrack originTrack, bool pullingForward, HashSet<RailTrack> consistOccupiedTracks, out RailEdge rearMostEdge, out RailNode rearExitNode)
        {
            var prefix = new List<RailTrack> { originTrack };
            rearMostEdge = _graph.GetEdge(originTrack);
            rearExitNode = (rearMostEdge != null) ? (pullingForward ? rearMostEdge.FromNode : rearMostEdge.ToNode) : null;
            if (rearMostEdge == null || rearExitNode == null || consistOccupiedTracks == null || consistOccupiedTracks.Count <= 1)
                return prefix;

            int maxSteps = Mathf.Clamp(consistOccupiedTracks.Count + 2, 6, 20);
            for (int step = 0; step < maxSteps && rearExitNode != null && !rearExitNode.IsDeadEnd; step++)
            {
                var nextEdges = _graph.GetTraversableEdges(rearExitNode, rearMostEdge);
                RailEdge occupiedContinuation = null;
                if (nextEdges != null)
                {
                    for (int i = 0; i < nextEdges.Length; i++)
                    {
                        var ne = nextEdges[i];
                        if (ne != null && ne.Track != null && consistOccupiedTracks.Contains(ne.Track) && !prefix.Contains(ne.Track))
                        {
                            occupiedContinuation = ne;
                            break;
                        }
                    }
                }
                if (occupiedContinuation == null) break;
                prefix.Add(occupiedContinuation.Track);
                rearExitNode = occupiedContinuation.GetOtherNode(rearExitNode);
                rearMostEdge = occupiedContinuation;
            }
            return prefix;
        }

        /// <summary>
        /// Package 5 Fallback Turnaround: Bounded On-Sight Shunting Reverse Shove (&lt;= 1,200m / &lt;= 8 tracks)
        /// along 100% unoccupied tracks until either (a) a switchback Switch opens a forward pulling route to destTrack,
        /// or (b) a clear Double-Ended Track is reached where a Locomotive Run-Around loop is available.
        /// Thread-safe under [RGR-03] when options snapshots are pre-populated on the Main Thread.
        /// </summary>
        public bool TryFindReverseShovePlan(
            RailTrack originTrack,
            bool pullingForwardOnOrigin,
            HashSet<RailTrack> consistOccupiedTracks,
            float consistLength,
            float locoSetLength,
            bool canRunAround,
            RailTrack destTrack,
            PathfinderOptions baseOptions,
            out ReverseShovePlan plan,
            int maxCandidateEvaluations = 6,
            int maxShoveToLoopEvaluations = 3,
            int maxLoopPairsForOptionB = 2,
            RailPath existingForwardPath = null,
            bool allowDestinationShove = false)
        {
            plan = null;
            if (_graph == null || !_graph.IsInitialized || originTrack == null || destTrack == null)
                return false;

            if (_graph.GetEdge(destTrack) == null) return false;

            bool hasForwardFallback = IsPathContiguous(existingForwardPath);
            if (hasForwardFallback && existingForwardPath.TotalDistance <= MinReverseShoveSavingsMeters)
                return false;

            RailEdge startRearEdge;
            RailNode rearExitNode;
            var initialPrefix = BuildInitialConsistShovePrefix(originTrack, pullingForwardOnOrigin, consistOccupiedTracks, out startRearEdge, out rearExitNode);
            if (startRearEdge == null || rearExitNode == null || rearExitNode.IsDeadEnd)
                return false;

            var opts = (baseOptions != null) ? baseOptions.Clone() : new PathfinderOptions();
            opts.StrictlyAvoidOccupied = true; // [RGR-06]
            opts.AvoidOccupiedTracks = true;
            opts.ConsistLength = Mathf.Max(12f, consistLength);
            if (!Main.IsBackgroundThread)
            {
                EnsureOptionsSnapshots(opts, _graph);
            }

            var consistSelfSet = (consistOccupiedTracks != null)
                ? new HashSet<RailTrack>(consistOccupiedTracks)
                : new HashSet<RailTrack>(initialPrefix);

            var queue = new Queue<ShoveSearchNode>();
            var visitedEdges = new HashSet<int>();
            for (int p = 0; p < initialPrefix.Count; p++)
            {
                var pe = _graph.GetEdge(initialPrefix[p]);
                if (pe != null) visitedEdges.Add(pe.Id);
            }

            float requiredTailClearance = Mathf.Max(26f, consistLength + 24f);
            float requiredOptionBTrackLen = Mathf.Max(55f, consistLength + 50f);
            float minPossibleShoveDist = Mathf.Min(requiredTailClearance, consistLength + 25f);

            var firstOut = _graph.GetTraversableEdges(rearExitNode, startRearEdge);
            if (firstOut == null || firstOut.Length == 0) return false;

            for (int i = 0; i < firstOut.Length; i++)
            {
                var nextEdge = firstOut[i];
                if (nextEdge == null || IsTrackBlockedForTurnaround(nextEdge, opts, consistSelfSet)) continue;
                if (minPossibleShoveDist > MaxReverseShoveMeters) continue;
                if (hasForwardFallback && existingForwardPath.TotalDistance - minPossibleShoveDist < MinReverseShoveSavingsMeters) continue;
                var farNode = nextEdge.GetOtherNode(rearExitNode);
                if (farNode == null) continue;

                var trks = new List<RailTrack>(initialPrefix.Count + 1);
                trks.AddRange(initialPrefix);
                trks.Add(nextEdge.Track);

                if (visitedEdges.Add(nextEdge.Id))
                {
                    queue.Enqueue(new ShoveSearchNode
                    {
                        Tracks = trks,
                        CurrentEdge = nextEdge,
                        EntryNode = rearExitNode,
                        LeadingNode = farNode,
                        PriorDistance = 0f
                    });
                }
            }

            // CRITICAL INVARIANT [WRK-13]: Keep Option A (switchback) and Option B (shove-to-loop) evaluation budgets
            // separate so yard-throat Option A rejections never starve Option B loop discovery.
            int switchbackEvaluations = 0;
            int shoveToLoopEvaluations = 0;
            int prefixLen = initialPrefix.Count;

            while (queue.Count > 0 && (switchbackEvaluations < maxCandidateEvaluations || (canRunAround && shoveToLoopEvaluations < maxShoveToLoopEvaluations)))
            {
                var cur = queue.Dequeue();
                int shoveHops = cur.Tracks.Count - prefixLen;
                if (shoveHops > MaxReverseShoveTracks) continue;

                RailTrack prevTrack = cur.Tracks[cur.Tracks.Count - 2];
                RailEdge prevEdge = _graph.GetEdge(prevTrack);

                // Option A: Check if pulling forward back across cur.EntryNode opens a valid (and shorter if forward open) pulling route to destTrack
                float optionAShoveDist = cur.PriorDistance + requiredTailClearance;
                if (switchbackEvaluations < maxCandidateEvaluations
                    && cur.EntryNode != null
                    && optionAShoveDist <= MaxReverseShoveMeters
                    && (!hasForwardFallback || existingForwardPath.TotalDistance - optionAShoveDist >= MinReverseShoveSavingsMeters))
                {
                    Junction turnSwitch = FindConnectingSwitch(cur.EntryNode, prevEdge, cur.CurrentEdge);
                    if (turnSwitch != null)
                    {
                        // Pre-check that pulling forward from cur.CurrentEdge across cur.EntryNode has at least one clear branch != prevTrack
                        bool hasAlternateForwardBranch = false;
                        var fwdCandidates = _graph.GetTraversableEdges(cur.EntryNode, cur.CurrentEdge);
                        if (fwdCandidates != null)
                        {
                            for (int fc = 0; fc < fwdCandidates.Length; fc++)
                            {
                                var fce = fwdCandidates[fc];
                                if (fce != null && fce.Track != prevTrack && !IsTrackBlockedForTurnaround(fce, opts, null))
                                {
                                    hasAlternateForwardBranch = true;
                                    break;
                                }
                            }
                        }

                        if (hasAlternateForwardBranch)
                        {
                            float availRoom = cur.CurrentEdge.Length;
                            List<RailTrack> tailExtTracks = null;
                            if (availRoom < requiredTailClearance && cur.LeadingNode != null && !cur.LeadingNode.IsDeadEnd)
                            {
                                RailNode extNode = cur.LeadingNode;
                                RailEdge extEdge = cur.CurrentEdge;
                                for (int extStep = 0; extStep < 4 && availRoom < requiredTailClearance && extNode != null && !extNode.IsDeadEnd; extStep++)
                                {
                                    var tailCont = _graph.GetTraversableEdges(extNode, extEdge);
                                    RailEdge bestNext = null;
                                    if (tailCont != null)
                                    {
                                        for (int t = 0; t < tailCont.Length; t++)
                                        {
                                            var candExt = tailCont[t];
                                            if (candExt == null || IsTrackBlockedForTurnaround(candExt, opts, consistSelfSet)) continue;
                                            if (cur.Tracks.Contains(candExt.Track)) continue;
                                            if (tailExtTracks != null && tailExtTracks.Contains(candExt.Track)) continue;
                                            if (bestNext == null || candExt.Length > bestNext.Length)
                                                bestNext = candExt;
                                        }
                                    }
                                    if (bestNext == null) break;
                                    var nextExtNode = bestNext.GetOtherNode(extNode);
                                    if (nextExtNode == null) break;
                                    if (tailExtTracks == null) tailExtTracks = new List<RailTrack>(4);
                                    tailExtTracks.Add(bestNext.Track);
                                    availRoom += bestNext.Length;
                                    extEdge = bestNext;
                                    extNode = nextExtNode;
                                }
                            }

                            if (availRoom >= requiredTailClearance)
                            {
                                switchbackEvaluations++;
                                bool forwardTowardEntry = (cur.EntryNode == cur.CurrentEdge.ToNode);
                                var sbOpts = opts.Clone();
                                sbOpts.StrictlyAvoidOccupied = true; // [RGR-06]
                                sbOpts.ConsistLength = Mathf.Max(12f, consistLength);
                                if (sbOpts.ExcludedTracks == null) sbOpts.ExcludedTracks = new HashSet<RailTrack>();
                                sbOpts.ExcludedTracks.Add(prevTrack);

                                var fwdPath = FindPath(cur.CurrentEdge.Track, destTrack, forwardTowardEntry, sbOpts);
                                bool hasFwdDep = IsPathContiguous(fwdPath);
                                DestinationReverseShovePlan depDestShove = null;
                                if (allowDestinationShove)
                                {
                                    DestinationReverseShovePlan candidateDs;
                                    if (TryFindDestinationReverseShovePlan(cur.CurrentEdge.Track, forwardTowardEntry, consistOccupiedTracks, consistLength, destTrack, sbOpts, out candidateDs, maxCandidateEvaluations: 4, existingForwardPath: hasFwdDep ? fwdPath : null)
                                        && ShouldPreferDestinationReverseShoveOverForward(hasFwdDep ? fwdPath : null, candidateDs))
                                    {
                                        depDestShove = candidateDs;
                                        fwdPath = candidateDs.ApproachPath;
                                    }
                                }
                                float depEvalDist = (depDestShove != null) ? depDestShove.EffectiveTotalDistance : (IsPathContiguous(fwdPath) ? fwdPath.TotalDistance : 0f);
                                if (IsPathContiguous(fwdPath)
                                    && (!hasForwardFallback || existingForwardPath.TotalDistance - (depEvalDist + optionAShoveDist) >= MinReverseShoveSavingsMeters))
                                {
                                    byte fwdBr;
                                    if (TryGetRequiredBranchForSwitch(turnSwitch, cur.CurrentEdge.Track, fwdPath.Tracks[1], out fwdBr))
                                    {
                                        var shoveTracks = new List<RailTrack>(cur.Tracks);
                                        if (tailExtTracks != null)
                                        {
                                            for (int te = 0; te < tailExtTracks.Count; te++)
                                            {
                                                if (!shoveTracks.Contains(tailExtTracks[te]))
                                                    shoveTracks.Add(tailExtTracks[te]);
                                            }
                                        }
                                        var shovePath = BuildPathFromTracks(shoveTracks);
                                        if (IsPathContiguous(shovePath))
                                        {
                                            var candidatePlan = new ReverseShovePlan
                                            {
                                                EndsInRunAround = false,
                                                ShovePath = shovePath,
                                                TurnaroundSwitch = turnSwitch,
                                                TurnaroundStemTrack = cur.CurrentEdge.Track,
                                                ForwardBranch = fwdBr,
                                                PostShoveRunAround = null,
                                                ForwardDeparturePath = fwdPath,
                                                ShoveDistance = optionAShoveDist,
                                                DepartureDestinationShove = depDestShove
                                            };
                                            if (ShouldPreferReverseShoveOverForward(existingForwardPath, candidatePlan))
                                            {
                                                plan = candidatePlan;
                                                return true;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                // Option B: Check if cur.CurrentEdge is a clear Double-Ended Track long enough to hold the Consist with braking margin
                // and perform a Locomotive Run-Around loop (both when forward is blocked and when net savings >= MinReverseShoveSavingsMeters)
                float optionBShoveDist = cur.PriorDistance + consistLength + 25f;
                if (canRunAround
                    && shoveToLoopEvaluations < maxShoveToLoopEvaluations
                    && optionBShoveDist <= MaxReverseShoveMeters
                    && (!hasForwardFallback || existingForwardPath.TotalDistance - optionBShoveDist >= MinReverseShoveSavingsMeters)
                    && cur.CurrentEdge.Length >= requiredOptionBTrackLen
                    && cur.EntryNode != null && !cur.EntryNode.IsDeadEnd
                    && cur.LeadingNode != null && !cur.LeadingNode.IsDeadEnd)
                {
                    shoveToLoopEvaluations++;
                    bool pullingFwdAfterShove = (cur.EntryNode == cur.CurrentEdge.ToNode);
                    var postConsistSet = new HashSet<RailTrack> { cur.CurrentEdge.Track };
                    RunAroundPlan postRunAround;
                    RunAroundDiagnostics ignoredPostDiag;
                    DestinationReverseShovePlan postDestShove;
                    if (TryFindRunAroundPlanWithDestinationShove(
                        cur.CurrentEdge.Track,
                        cur.CurrentEdge.Track,
                        pullingFwdAfterShove,
                        postConsistSet,
                        locoSetLength,
                        consistLength,
                        destTrack,
                        opts,
                        out postRunAround,
                        out ignoredPostDiag,
                        out postDestShove,
                        null,
                        maxLoopPairsForOptionB,
                        existingForwardPath,
                        optionBShoveDist,
                        allowDestinationShove)
                        && postRunAround != null && postRunAround.FrontSwitch != null && postRunAround.RearSwitch != null)
                    {
                        var shovePath = BuildPathFromTracks(cur.Tracks);
                        Junction entrySwitch = FindConnectingSwitch(cur.EntryNode, prevEdge, cur.CurrentEdge) ?? postRunAround.FrontSwitch;
                        if (IsPathContiguous(shovePath) && entrySwitch != null)
                        {
                            var candidatePlan = new ReverseShovePlan
                            {
                                EndsInRunAround = true,
                                ShovePath = shovePath,
                                TurnaroundSwitch = entrySwitch,
                                TurnaroundStemTrack = cur.CurrentEdge.Track,
                                ForwardBranch = 0,
                                PostShoveRunAround = postRunAround,
                                ForwardDeparturePath = postRunAround.DeparturePath,
                                ShoveDistance = optionBShoveDist,
                                DepartureDestinationShove = postDestShove
                            };
                            if (ShouldPreferReverseShoveOverForward(existingForwardPath, candidatePlan))
                            {
                                plan = candidatePlan;
                                return true;
                            }
                        }
                    }
                }

                // Expand BFS further along unoccupied tracks (strictly bounded by MaxReverseShoveTracks & MaxReverseShoveMeters)
                float nextPriorDist = cur.PriorDistance + cur.CurrentEdge.Length;
                if (shoveHops >= MaxReverseShoveTracks || nextPriorDist >= MaxReverseShoveMeters || cur.LeadingNode == null || cur.LeadingNode.IsDeadEnd)
                    continue;

                var outgoing = _graph.GetTraversableEdges(cur.LeadingNode, cur.CurrentEdge);
                if (outgoing == null) continue;

                for (int i = 0; i < outgoing.Length; i++)
                {
                    var nextEdge = outgoing[i];
                    if (nextEdge == null || IsTrackBlockedForTurnaround(nextEdge, opts, consistSelfSet)) continue;
                    if (cur.Tracks.Contains(nextEdge.Track)) continue;
                    if (nextPriorDist + minPossibleShoveDist > MaxReverseShoveMeters) continue;
                    if (hasForwardFallback && existingForwardPath.TotalDistance - (nextPriorDist + minPossibleShoveDist) < MinReverseShoveSavingsMeters) continue;

                    var farNode = nextEdge.GetOtherNode(cur.LeadingNode);
                    if (farNode == null) continue;

                    if (visitedEdges.Add(nextEdge.Id))
                    {
                        var nextTracks = new List<RailTrack>(cur.Tracks.Count + 1);
                        nextTracks.AddRange(cur.Tracks);
                        nextTracks.Add(nextEdge.Track);
                        queue.Enqueue(new ShoveSearchNode
                        {
                            Tracks = nextTracks,
                            CurrentEdge = nextEdge,
                            EntryNode = cur.LeadingNode,
                            LeadingNode = farNode,
                            PriorDistance = nextPriorDist
                        });
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Background-thread-safe async planner for worker turnarounds (Run-Around primary, Bounded Reverse Shove fallback).
        /// Snapshots all Unity/RailGraph state on the Main Thread before dispatching Task.Run per [RGR-03].
        /// </summary>
        /// <summary>
        /// CRITICAL INVARIANT [WRK-18]: Bounded Destination Reverse Shove discovery (pure graph/edge math; [RGR-03] safe).
        /// Finds an unoccupied pull-past stem past a trailing switch within MaxReverseShoveTracks/MaxReverseShoveMeters of destTrack,
        /// routes forward onto that stem across the trailing switch (directed goal node), and builds a contiguous ShovePath back into destTrack.
        /// Requires destEdge.Length >= Mathf.Max(26f, consistLength + 20f) and pull-past room >= Mathf.Max(26f, consistLength + 24f).
        /// </summary>
        public bool TryFindDestinationReverseShovePlan(
            RailTrack startTrack,
            bool startForward,
            HashSet<RailTrack> consistOccupiedTracks,
            float consistLength,
            RailTrack destTrack,
            PathfinderOptions baseOptions,
            out DestinationReverseShovePlan plan,
            int maxCandidateEvaluations = 10,
            RailPath existingForwardPath = null)
        {
            plan = null;
            if (_graph == null || !_graph.IsInitialized || startTrack == null || destTrack == null || startTrack == destTrack)
                return false;

            var destEdge = _graph.GetEdge(destTrack);
            if (destEdge == null) return false;

            float requiredDestLen = Mathf.Max(26f, consistLength + MinDestShoveTrackClearanceMarginMeters);
            if (destEdge.Length < requiredDestLen)
                return false;

            var opts = (baseOptions != null) ? baseOptions.Clone() : new PathfinderOptions();
            opts.StrictlyAvoidOccupied = true; // [RGR-06]
            opts.AvoidOccupiedTracks = true;
            opts.ConsistLength = Mathf.Max(12f, consistLength);
            if (!Main.IsBackgroundThread)
            {
                EnsureOptionsSnapshots(opts, _graph);
            }

            var consistSelfSet = (consistOccupiedTracks != null)
                ? new HashSet<RailTrack>(consistOccupiedTracks)
                : new HashSet<RailTrack> { startTrack };

            if (IsTrackBlockedForTurnaround(destEdge, opts, null))
                return false;

            bool hasForwardFallback = IsPathContiguous(existingForwardPath);
            float requiredPullPastClearance = Mathf.Max(26f, consistLength + RunAroundPocketSafetyMarginMeters);

            var queue = new Queue<ShoveSearchNode>();
            var visitedStates = new HashSet<long>();

            for (int endIdx = 0; endIdx < 2; endIdx++)
            {
                RailNode seedNode = (endIdx == 0) ? destEdge.FromNode : destEdge.ToNode;
                if (seedNode == null || seedNode.IsDeadEnd) continue;

                var firstOut = _graph.GetTraversableEdges(seedNode, destEdge);
                if (firstOut == null || firstOut.Length == 0) continue;

                for (int i = 0; i < firstOut.Length; i++)
                {
                    var nextEdge = firstOut[i];
                    if (nextEdge == null || nextEdge == destEdge || IsTrackBlockedForTurnaround(nextEdge, opts, consistSelfSet))
                        continue;

                    var farNode = nextEdge.GetOtherNode(seedNode);
                    if (farNode == null) continue;

                    long stateKey = ((long)nextEdge.Id << 32) | (uint)farNode.Id;
                    if (visitedStates.Add(stateKey))
                    {
                        queue.Enqueue(new ShoveSearchNode
                        {
                            Tracks = new List<RailTrack> { destTrack, nextEdge.Track },
                            CurrentEdge = nextEdge,
                            EntryNode = seedNode,
                            LeadingNode = farNode,
                            PriorDistance = 0f
                        });
                    }
                }
            }

            int evaluations = 0;
            DestinationReverseShovePlan bestPlan = null;

            while (queue.Count > 0 && evaluations < maxCandidateEvaluations)
            {
                var cur = queue.Dequeue();
                int hops = cur.Tracks.Count - 1;
                if (hops > MaxReverseShoveTracks) continue;

                RailTrack prevTrack = cur.Tracks[cur.Tracks.Count - 2];
                RailEdge prevEdge = _graph.GetEdge(prevTrack);

                float estimatedShoveDist = cur.PriorDistance + requiredPullPastClearance + DestShoveFinalEntryMarginMeters;
                if (cur.EntryNode != null
                    && prevEdge != null
                    && cur.CurrentEdge.Track != startTrack
                    && estimatedShoveDist <= MaxReverseShoveMeters)
                {
                    Junction pullPastSwitch = FindConnectingSwitch(cur.EntryNode, prevEdge, cur.CurrentEdge);
                    if (pullPastSwitch != null)
                    {
                        // Pre-check that pulling onto cur.CurrentEdge across cur.EntryNode has a clear entry branch != prevTrack
                        bool hasAlternateEntryBranch = false;
                        var entryCandidates = _graph.GetTraversableEdges(cur.EntryNode, cur.CurrentEdge);
                        if (entryCandidates != null)
                        {
                            for (int ec = 0; ec < entryCandidates.Length; ec++)
                            {
                                var ece = entryCandidates[ec];
                                if (ece != null && ece.Track != prevTrack && !IsTrackBlockedForTurnaround(ece, opts, consistSelfSet))
                                {
                                    hasAlternateEntryBranch = true;
                                    break;
                                }
                            }
                        }

                        if (hasAlternateEntryBranch)
                        {
                            float availRoom = cur.CurrentEdge.Length;
                            List<RailTrack> tailExtTracks = null;
                            RailNode extNode = cur.LeadingNode;
                            RailEdge extEdge = cur.CurrentEdge;

                            if (availRoom < requiredPullPastClearance && extNode != null && !extNode.IsDeadEnd)
                            {
                                for (int extStep = 0; extStep < 4 && availRoom < requiredPullPastClearance && extNode != null && !extNode.IsDeadEnd; extStep++)
                                {
                                    var tailCont = _graph.GetTraversableEdges(extNode, extEdge);
                                    RailEdge bestNext = null;
                                    if (tailCont != null)
                                    {
                                        for (int t = 0; t < tailCont.Length; t++)
                                        {
                                            var candExt = tailCont[t];
                                            if (candExt == null || IsTrackBlockedForTurnaround(candExt, opts, consistSelfSet)) continue;
                                            if (cur.Tracks.Contains(candExt.Track)) continue;
                                            if (tailExtTracks != null && tailExtTracks.Contains(candExt.Track)) continue;
                                            if (bestNext == null || candExt.Length > bestNext.Length)
                                                bestNext = candExt;
                                        }
                                    }
                                    if (bestNext == null) break;
                                    var nextExtNode = bestNext.GetOtherNode(extNode);
                                    if (nextExtNode == null) break;
                                    if (tailExtTracks == null) tailExtTracks = new List<RailTrack>(4);
                                    tailExtTracks.Add(bestNext.Track);
                                    availRoom += bestNext.Length;
                                    extEdge = bestNext;
                                    extNode = nextExtNode;
                                }
                            }

                            bool endsInDeadEnd = (extNode != null && extNode.IsDeadEnd);
                            float minRoomNeeded = endsInDeadEnd ? (requiredPullPastClearance + 10f) : requiredPullPastClearance;
                            if (availRoom >= minRoomNeeded && extNode != null)
                            {
                                evaluations++;
                                var sbOpts = opts.Clone();
                                sbOpts.StrictlyAvoidOccupied = true; // [RGR-06]
                                sbOpts.ConsistLength = Mathf.Max(12f, consistLength);
                                if (sbOpts.ExcludedTracks == null) sbOpts.ExcludedTracks = new HashSet<RailTrack>();
                                sbOpts.ExcludedTracks.Add(destTrack);
                                if (prevTrack != startTrack)
                                {
                                    sbOpts.ExcludedTracks.Add(prevTrack);
                                }

                                // CRITICAL INVARIANT [WRK-18]: Require approach A* to enter PullPastStemTrack across PullPastSwitch heading toward cur.LeadingNode.
                                var approachRaw = FindPathDirectedToEndNode(startTrack, cur.CurrentEdge.Track, startForward, sbOpts, cur.LeadingNode);
                                if (IsPathContiguous(approachRaw)
                                    && approachRaw.Tracks.Count >= 2
                                    && approachRaw.Nodes != null
                                    && approachRaw.Nodes.Count >= 2
                                    && approachRaw.Nodes[approachRaw.Nodes.Count - 2] == cur.EntryNode)
                                {
                                    bool tailOverlap = false;
                                    RailPath fullApproachPath = approachRaw;
                                    if (tailExtTracks != null && tailExtTracks.Count > 0)
                                    {
                                        for (int te = 0; te < tailExtTracks.Count; te++)
                                        {
                                            if (approachRaw.Tracks.Contains(tailExtTracks[te]))
                                            {
                                                tailOverlap = true;
                                                break;
                                            }
                                        }
                                        if (!tailOverlap)
                                        {
                                            var appTracks = new List<RailTrack>(approachRaw.Tracks.Count + tailExtTracks.Count);
                                            appTracks.AddRange(approachRaw.Tracks);
                                            appTracks.AddRange(tailExtTracks);
                                            fullApproachPath = BuildPathFromTracks(appTracks);
                                        }
                                    }

                                    if (!tailOverlap && IsPathContiguous(fullApproachPath))
                                    {
                                        var shoveTracks = new List<RailTrack>(cur.Tracks.Count + (tailExtTracks != null ? tailExtTracks.Count : 0));
                                        if (tailExtTracks != null)
                                        {
                                            for (int te = tailExtTracks.Count - 1; te >= 0; te--)
                                            {
                                                shoveTracks.Add(tailExtTracks[te]);
                                            }
                                        }
                                        for (int ct = cur.Tracks.Count - 1; ct >= 0; ct--)
                                        {
                                            shoveTracks.Add(cur.Tracks[ct]);
                                        }

                                        var shovePath = BuildPathFromTracks(shoveTracks);
                                        if (IsPathContiguous(shovePath) && shovePath.Tracks.Count >= 2)
                                        {
                                            float approachBeforeStem = Mathf.Max(0f, approachRaw.TotalDistance - cur.CurrentEdge.Length);
                                            float effTotalDist = approachBeforeStem + requiredPullPastClearance + estimatedShoveDist;

                                            if (!hasForwardFallback || existingForwardPath.TotalDistance - effTotalDist >= MinReverseShoveSavingsMeters)
                                            {
                                                int m = shovePath.Tracks.Count;
                                                Junction destEntrySwitch = (shovePath.Nodes != null && shovePath.Nodes.Count > m - 1 && shovePath.Edges != null && shovePath.Edges.Count >= m)
                                                    ? FindConnectingSwitch(shovePath.Nodes[m - 1], shovePath.Edges[m - 2], shovePath.Edges[m - 1])
                                                    : pullPastSwitch;

                                                var candPlan = new DestinationReverseShovePlan
                                                {
                                                    DestTrack = destTrack,
                                                    PullPastSwitch = pullPastSwitch,
                                                    PullPastStemTrack = cur.CurrentEdge.Track,
                                                    DestEntrySwitch = destEntrySwitch ?? pullPastSwitch,
                                                    ApproachPath = fullApproachPath,
                                                    ShovePath = shovePath,
                                                    PullPastClearanceMeters = requiredPullPastClearance,
                                                    ShoveDistance = estimatedShoveDist,
                                                    EffectiveTotalDistance = effTotalDist
                                                };

                                                if (bestPlan == null || candPlan.EffectiveTotalDistance < bestPlan.EffectiveTotalDistance)
                                                {
                                                    bestPlan = candPlan;
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                // Expand BFS further back from destTrack across unoccupied tracks (bounded by MaxReverseShoveTracks & MaxReverseShoveMeters)
                float nextPriorDist = cur.PriorDistance + cur.CurrentEdge.Length;
                if (hops >= MaxReverseShoveTracks || cur.LeadingNode == null || cur.LeadingNode.IsDeadEnd)
                    continue;
                if (nextPriorDist + requiredPullPastClearance + DestShoveFinalEntryMarginMeters > MaxReverseShoveMeters)
                    continue;

                var outgoing = _graph.GetTraversableEdges(cur.LeadingNode, cur.CurrentEdge);
                if (outgoing == null) continue;

                for (int i = 0; i < outgoing.Length; i++)
                {
                    var nextEdge = outgoing[i];
                    if (nextEdge == null || nextEdge == destEdge || IsTrackBlockedForTurnaround(nextEdge, opts, consistSelfSet))
                        continue;
                    if (cur.Tracks.Contains(nextEdge.Track))
                        continue;

                    var farNode = nextEdge.GetOtherNode(cur.LeadingNode);
                    if (farNode == null) continue;

                    long stateKey = ((long)nextEdge.Id << 32) | (uint)farNode.Id;
                    if (visitedStates.Add(stateKey))
                    {
                        var nextTracks = new List<RailTrack>(cur.Tracks.Count + 1);
                        nextTracks.AddRange(cur.Tracks);
                        nextTracks.Add(nextEdge.Track);
                        queue.Enqueue(new ShoveSearchNode
                        {
                            Tracks = nextTracks,
                            CurrentEdge = nextEdge,
                            EntryNode = cur.LeadingNode,
                            LeadingNode = farNode,
                            PriorDistance = nextPriorDist
                        });
                    }
                }
            }

            if (bestPlan != null)
            {
                plan = bestPlan;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Non-blocking async Destination Reverse Shove search for single-leg previews (e.g. Dispatch Console Leg 1+).
        /// Captures all snapshots on the Main Thread per [RGR-03].
        /// </summary>
        public static Task<DestinationReverseShovePlan> FindDestinationReverseShoveAsync(
            RailTrack startTrack,
            bool startForward,
            float consistLength,
            RailTrack destTrack,
            PathfinderOptions baseOptions,
            RailPath existingForwardPath = null,
            bool tryBothStartDirections = false)
        {
            var graph = RailGraph.Instance;
            if (graph == null || startTrack == null || destTrack == null)
                return Task.FromResult<DestinationReverseShovePlan>(null);
            if (!graph.IsInitialized) graph.Initialize();

            if (graph.GetEdge(startTrack) == null || graph.GetEdge(destTrack) == null)
                return Task.FromResult<DestinationReverseShovePlan>(null);

            var opts = (baseOptions != null) ? baseOptions.Clone() : new PathfinderOptions();
            opts.StrictlyAvoidOccupied = true; // [RGR-06]
            opts.AvoidOccupiedTracks = true;
            opts.ConsistLength = Mathf.Max(12f, consistLength);
            EnsureOptionsSnapshots(opts, graph);

            return Task.Run(() =>
            {
                try
                {
                    var pf = new Pathfinder(graph);
                    DestinationReverseShovePlan bestDs = null;
                    DestinationReverseShovePlan dsFwd;
                    if (pf.TryFindDestinationReverseShovePlan(startTrack, startForward, null, consistLength, destTrack, opts, out dsFwd, 8, existingForwardPath)
                        && ShouldPreferDestinationReverseShoveOverForward(existingForwardPath, dsFwd))
                    {
                        bestDs = dsFwd;
                    }
                    if (tryBothStartDirections)
                    {
                        DestinationReverseShovePlan dsRev;
                        if (pf.TryFindDestinationReverseShovePlan(startTrack, !startForward, null, consistLength, destTrack, opts, out dsRev, 8, existingForwardPath)
                            && ShouldPreferDestinationReverseShoveOverForward(existingForwardPath, dsRev))
                        {
                            if (bestDs == null || dsRev.EffectiveTotalDistance < bestDs.EffectiveTotalDistance)
                                bestDs = dsRev;
                        }
                    }
                    return bestDs;
                }
                catch
                {
                    return null;
                }
            });
        }

        public static Task<TurnaroundPlan> FindWorkerTurnaroundAsync(
            RailTrack consistFrontTrack,
            RailTrack consistRearTrack,
            bool pullingForwardOnFrontTrack,
            HashSet<RailTrack> consistOccupiedTracks,
            float consistLength,
            float locoSetLength,
            bool hasAnyWagon,
            bool canRunAround,
            RailTrack destTrack,
            PathfinderOptions baseOptions,
            HashSet<Junction> fouledJunctions = null,
            bool allowOriginRunAround = true,
            RailPath existingForwardPath = null,
            RailTrack originTrackForForward = null,
            bool pullingForwardOnOriginTrack = true,
            bool allowDestinationShove = true)
        {
            var graph = RailGraph.Instance;
            if (graph == null || consistFrontTrack == null || destTrack == null)
                return Task.FromResult<TurnaroundPlan>(null);
            if (!graph.IsInitialized) graph.Initialize();

            // [RGR-03]: Validate edges on Main Thread so background FindPath never accesses UnityEngine.Object.name
            if (graph.GetEdge(consistFrontTrack) == null || graph.GetEdge(destTrack) == null)
                return Task.FromResult<TurnaroundPlan>(null);

            var opts = (baseOptions != null) ? baseOptions.Clone() : new PathfinderOptions();
            opts.StrictlyAvoidOccupied = true; // [RGR-06]
            opts.AvoidOccupiedTracks = true;   // [RGR-03]: populate same-direction snapshots on Main Thread
            opts.ConsistLength = Mathf.Max(12f, consistLength);
            EnsureOptionsSnapshots(opts, graph);

            var consistTracksCopy = (consistOccupiedTracks != null)
                ? new HashSet<RailTrack>(consistOccupiedTracks)
                : new HashSet<RailTrack> { consistFrontTrack };
            var fouledCopy = (fouledJunctions != null && fouledJunctions.Count > 0)
                ? new HashSet<Junction>(fouledJunctions)
                : null;
            RailTrack fwdOrigin = originTrackForForward ?? consistFrontTrack;

            return Task.Run(() =>
            {
                try
                {
                    var pf = new Pathfinder(graph);
                    bool hasForwardFallback = IsPathContiguous(existingForwardPath);

                    // 1. Light-engine / MU-only consist: flip direction or Destination Reverse Shove without uncoupling
                    if (!hasAnyWagon)
                    {
                        DestinationReverseShovePlan directLightDestShove = null;
                        if (allowDestinationShove)
                        {
                            pf.TryFindDestinationReverseShovePlan(fwdOrigin, pullingForwardOnOriginTrack, consistTracksCopy, consistLength, destTrack, opts, out directLightDestShove, 8, existingForwardPath);
                        }

                        var flipPath = pf.FindPath(consistFrontTrack, destTrack, !pullingForwardOnFrontTrack, opts);
                        bool hasFlipFwd = IsPathContiguous(flipPath);
                        DestinationReverseShovePlan flipDestShove = null;
                        if (allowDestinationShove)
                        {
                            DestinationReverseShovePlan candFlipDs;
                            if (pf.TryFindDestinationReverseShovePlan(consistFrontTrack, !pullingForwardOnFrontTrack, consistTracksCopy, consistLength, destTrack, opts, out candFlipDs, 6, hasFlipFwd ? flipPath : null)
                                && ShouldPreferDestinationReverseShoveOverForward(hasFlipFwd ? flipPath : null, candFlipDs))
                            {
                                flipDestShove = candFlipDs;
                                flipPath = candFlipDs.ApproachPath;
                            }
                        }

                        float bestDirectDist = (directLightDestShove != null && ShouldPreferDestinationReverseShoveOverForward(existingForwardPath, directLightDestShove))
                            ? directLightDestShove.EffectiveTotalDistance
                            : (hasForwardFallback ? existingForwardPath.TotalDistance : float.PositiveInfinity);
                        float flipEvalDist = (flipDestShove != null)
                            ? flipDestShove.EffectiveTotalDistance
                            : (IsPathContiguous(flipPath) ? flipPath.TotalDistance : float.PositiveInfinity);

                        if (IsPathContiguous(flipPath)
                            && (float.IsInfinity(bestDirectDist) || bestDirectDist - flipEvalDist >= MinLightFlipSavingsMeters))
                        {
                            return new TurnaroundPlan
                            {
                                Kind = TurnaroundKind.LightEngineFlip,
                                OriginTrack = consistFrontTrack,
                                PullingForwardOnOrigin = pullingForwardOnFrontTrack,
                                DirectPath = flipPath,
                                DestinationReverseShove = flipDestShove
                            };
                        }
                        if (directLightDestShove != null && ShouldPreferDestinationReverseShoveOverForward(existingForwardPath, directLightDestShove))
                        {
                            return new TurnaroundPlan
                            {
                                Kind = TurnaroundKind.None,
                                OriginTrack = fwdOrigin,
                                PullingForwardOnOrigin = pullingForwardOnOriginTrack,
                                DirectPath = directLightDestShove.ApproachPath,
                                DestinationReverseShove = directLightDestShove
                            };
                        }
                        if (hasForwardFallback)
                        {
                            return new TurnaroundPlan
                            {
                                Kind = TurnaroundKind.None,
                                OriginTrack = fwdOrigin,
                                PullingForwardOnOrigin = pullingForwardOnOriginTrack,
                                DirectPath = existingForwardPath
                            };
                        }
                        return null;
                    }

                    // 1b. Direct Forward + Destination Reverse Shove (no origin turnaround required)
                    DestinationReverseShovePlan directDestShove = null;
                    if (allowDestinationShove)
                    {
                        DestinationReverseShovePlan candDirectDs;
                        if (pf.TryFindDestinationReverseShovePlan(fwdOrigin, pullingForwardOnOriginTrack, consistTracksCopy, consistLength, destTrack, opts, out candDirectDs, 8, existingForwardPath)
                            && ShouldPreferDestinationReverseShoveOverForward(existingForwardPath, candDirectDs))
                        {
                            directDestShove = candDirectDs;
                        }
                    }

                    RailPath baselinePath = (directDestShove != null) ? null : existingForwardPath;
                    float bestBaselineDist = (directDestShove != null)
                        ? directDestShove.EffectiveTotalDistance
                        : (hasForwardFallback ? existingForwardPath.TotalDistance : float.PositiveInfinity);

                    // 2. Primary Choice: Locomotive Run-Around via Clear Parallel Loop (with optional Destination Reverse Shove)
                    if (canRunAround && allowOriginRunAround)
                    {
                        RunAroundPlan raPlan;
                        RunAroundDiagnostics raDiag;
                        DestinationReverseShovePlan raDestShove;
                        if (pf.TryFindRunAroundPlanWithDestinationShove(consistFrontTrack, consistRearTrack, pullingForwardOnFrontTrack, consistTracksCopy, locoSetLength, consistLength, destTrack, opts, out raPlan, out raDiag, out raDestShove, fouledCopy, MaxRunAroundLoopPairs, baselinePath, 0f, allowDestinationShove))
                        {
                            float raDepDist = (raDestShove != null) ? raDestShove.EffectiveTotalDistance : raPlan.DeparturePath.TotalDistance;
                            float raLoopDist = (raPlan.LoopPath != null) ? raPlan.LoopPath.TotalDistance : 0f;
                            bool beatsBaseline = float.IsInfinity(bestBaselineDist)
                                || ((bestBaselineDist - raDepDist >= MinRunAroundSavingsMeters) && (raDepDist + raLoopDist < bestBaselineDist));
                            if (beatsBaseline)
                            {
                                return new TurnaroundPlan
                                {
                                    Kind = TurnaroundKind.RunAround,
                                    OriginTrack = consistFrontTrack,
                                    PullingForwardOnOrigin = pullingForwardOnFrontTrack,
                                    RunAround = raPlan,
                                    DestinationReverseShove = raDestShove
                                };
                            }
                        }
                        if (raPlan == null && Main.IsDebugLoggingEnabled)
                        {
                            SafeLog(string.Format("[Pathfinder] Run-Around unavailable ({0}, track='{1}', avail={2:F1}m, req={3:F1}m, deadEnd={4}).",
                                raDiag.Reason, raDiag.TrackName ?? "null", raDiag.AvailableLengthMeters, raDiag.RequiredLengthMeters, raDiag.IsDeadEndPocket));
                        }
                    }

                    // 3. Secondary Choice (including HB -> SM style Origin Reverse Shove + Destination Reverse Shove):
                    // Bounded On-Sight Shunting Reverse Shove (Option A Switchback or Option B Shove-to-Loop)
                    ReverseShovePlan rsPlan;
                    if (pf.TryFindReverseShovePlan(
                        consistFrontTrack, pullingForwardOnFrontTrack, consistTracksCopy, consistLength, locoSetLength, canRunAround, destTrack, opts, out rsPlan,
                        maxCandidateEvaluations: 10, maxShoveToLoopEvaluations: 4, maxLoopPairsForOptionB: 4, existingForwardPath: baselinePath, allowDestinationShove: allowDestinationShove))
                    {
                        float rsBaseDist = (rsPlan.DepartureDestinationShove != null)
                            ? rsPlan.DepartureDestinationShove.EffectiveTotalDistance
                            : rsPlan.ForwardDeparturePath.TotalDistance;
                        float rsOverhead = Mathf.Max(0f, rsPlan.ShoveDistance);
                        if (rsPlan.EndsInRunAround && rsPlan.PostShoveRunAround != null && rsPlan.PostShoveRunAround.LoopPath != null)
                        {
                            rsOverhead += Mathf.Max(0f, rsPlan.PostShoveRunAround.LoopPath.TotalDistance);
                        }
                        bool beatsBaseline = float.IsInfinity(bestBaselineDist)
                            || (bestBaselineDist - (rsBaseDist + rsOverhead) >= MinReverseShoveSavingsMeters);
                        if (beatsBaseline)
                        {
                            return new TurnaroundPlan
                            {
                                Kind = rsPlan.EndsInRunAround ? TurnaroundKind.ReverseShoveToLoop : TurnaroundKind.ReverseShoveSwitchback,
                                OriginTrack = consistFrontTrack,
                                PullingForwardOnOrigin = pullingForwardOnFrontTrack,
                                ReverseShove = rsPlan,
                                DestinationReverseShove = rsPlan.DepartureDestinationShove
                            };
                        }
                    }

                    // 4. Retain Direct + Destination Reverse Shove when no Origin Turnaround beat it
                    if (directDestShove != null)
                    {
                        return new TurnaroundPlan
                        {
                            Kind = TurnaroundKind.None,
                            OriginTrack = fwdOrigin,
                            PullingForwardOnOrigin = pullingForwardOnOriginTrack,
                            DirectPath = directDestShove.ApproachPath,
                            DestinationReverseShove = directDestShove
                        };
                    }

                    // When pulling forward is open and no turnaround beats the savings threshold, retain the forward route.
                    if (hasForwardFallback)
                    {
                        return new TurnaroundPlan
                        {
                            Kind = TurnaroundKind.None,
                            OriginTrack = fwdOrigin,
                            PullingForwardOnOrigin = pullingForwardOnOriginTrack,
                            DirectPath = existingForwardPath
                        };
                    }

                    return null;
                }
                catch
                {
                    return null;
                }
            });
        }

        /// <summary>
        /// Background-thread-safe async planner for a STANDALONE Locomotive Run-Around Order (no Haul Task, no destination track).
        /// Snapshots all Unity/RailGraph state on the Main Thread before dispatching Task.Run per [RGR-03].
        /// </summary>
        // CRITICAL INVARIANT [WRK-16]: a Standalone Run-Around Order plans with destTrack == null and never adopts a departure route.
        public static Task<RunAroundPlan> FindStandaloneRunAroundAsync(
            RailTrack consistFrontTrack,
            RailTrack consistRearTrack,
            bool pullingForwardOnFrontTrack,
            HashSet<RailTrack> consistOccupiedTracks,
            float consistLength,
            float locoSetLength,
            PathfinderOptions baseOptions,
            HashSet<Junction> fouledJunctions = null)
        {
            return FindStandaloneRunAroundWithDiagnosticsAsync(
                consistFrontTrack,
                consistRearTrack,
                pullingForwardOnFrontTrack,
                consistOccupiedTracks,
                consistLength,
                locoSetLength,
                baseOptions,
                fouledJunctions).ContinueWith(t => t.Status == TaskStatus.RanToCompletion && t.Result != null ? t.Result.Plan : null);
        }

        // CRITICAL INVARIANT [WRK-16, RGR-03]: Main-Thread snapshots + background diagnostic Standalone Run-Around planner.
        public static Task<StandaloneRunAroundSearchResult> FindStandaloneRunAroundWithDiagnosticsAsync(
            RailTrack consistFrontTrack,
            RailTrack consistRearTrack,
            bool pullingForwardOnFrontTrack,
            HashSet<RailTrack> consistOccupiedTracks,
            float consistLength,
            float locoSetLength,
            PathfinderOptions baseOptions,
            HashSet<Junction> fouledJunctions = null)
        {
            var graph = RailGraph.Instance;
            if (graph == null || consistFrontTrack == null)
            {
                return Task.FromResult(new StandaloneRunAroundSearchResult
                {
                    Diagnostics = new RunAroundDiagnostics { Reason = RunAroundFailureReason.InvalidTopology }
                });
            }
            if (!graph.IsInitialized) graph.Initialize();

            // [RGR-03]: validate edges on the Main Thread so the background search never touches UnityEngine.Object.name
            if (graph.GetEdge(consistFrontTrack) == null)
            {
                return Task.FromResult(new StandaloneRunAroundSearchResult
                {
                    Diagnostics = new RunAroundDiagnostics { Reason = RunAroundFailureReason.InvalidTopology }
                });
            }

            var opts = (baseOptions != null) ? baseOptions.Clone() : new PathfinderOptions();
            opts.StrictlyAvoidOccupied = true; // [RGR-06]
            opts.AvoidOccupiedTracks = true;   // [RGR-03]: populate same-direction snapshots on Main Thread
            opts.ConsistLength = Mathf.Max(12f, consistLength);
            EnsureOptionsSnapshots(opts, graph);

            var consistTracksCopy = (consistOccupiedTracks != null)
                ? new HashSet<RailTrack>(consistOccupiedTracks)
                : new HashSet<RailTrack> { consistFrontTrack };
            var fouledCopy = (fouledJunctions != null && fouledJunctions.Count > 0)
                ? new HashSet<Junction>(fouledJunctions)
                : null;

            return Task.Run(() =>
            {
                try
                {
                    var pf = new Pathfinder(graph);
                    RunAroundPlan plan;
                    RunAroundDiagnostics diagnostics;
                    bool found = pf.TryFindRunAroundPlanWithDiagnostics(
                        consistFrontTrack,
                        consistRearTrack,
                        pullingForwardOnFrontTrack,
                        consistTracksCopy,
                        locoSetLength,
                        null,
                        opts,
                        out plan,
                        out diagnostics,
                        fouledCopy,
                        MaxRunAroundLoopPairs,
                        null,
                        0f,
                        true);
                    return new StandaloneRunAroundSearchResult
                    {
                        Plan = found ? plan : null,
                        Diagnostics = diagnostics
                    };
                }
                catch
                {
                    return new StandaloneRunAroundSearchResult
                    {
                        Diagnostics = new RunAroundDiagnostics { Reason = RunAroundFailureReason.InvalidTopology }
                    };
                }
            });
        }

        private RailPath CreateSingleTrackPath(RailEdge edge)
        {
            var tracks = new List<RailTrack> { edge.Track };
            var edges = new List<RailEdge> { edge };
            var nodes = new List<RailNode> { edge.FromNode, edge.ToNode };
            var speedLimits = new List<float> { edge.SpeedLimit };

            return new RailPath(
                tracks,
                edges,
                nodes,
                new Dictionary<Junction, byte>(),
                new List<SwitchAction>(),
                speedLimits,
                edge.Length
            );
        }

        private RailPath RunAStar(RailEdge initialEdge, RailNode startNode, RailEdge destEdge, PathfinderOptions options, RailNode requiredDestEndNode = null)
        {
            _targetNodes.Clear();
            if (requiredDestEndNode != null)
            {
                _targetNodes.Add(requiredDestEndNode);
            }
            else
            {
                if (destEdge.FromNode != null) _targetNodes.Add(destEdge.FromNode);
                if (destEdge.ToNode != null) _targetNodes.Add(destEdge.ToNode);
            }

            Vector3 targetPosition = (requiredDestEndNode != null) ? requiredDestEndNode.Position : destEdge.GetMidPoint();
            return ExecuteAStarCore(initialEdge, startNode, targetPosition, destEdge, _targetNodes, options, requiredDestEndNode);
        }

        private RailPath RunAStar(RailEdge initialEdge, RailNode startNode, RailNode destNode, PathfinderOptions options)
        {
            _targetNodes.Clear();
            _targetNodes.Add(destNode);
            Vector3 targetPosition = destNode.Position;
            return ExecuteAStarCore(initialEdge, startNode, targetPosition, null, _targetNodes, options);
        }

        private static long GetStateKey(int nodeId, int incomingEdgeId)
        {
            return ((long)nodeId << 32) | (uint)incomingEdgeId;
        }

        private RailPath ExecuteAStarCore(
            RailEdge initialEdge,
            RailNode startNode,
            Vector3 targetPosition,
            RailEdge destEdge,
            HashSet<RailNode> targetNodes,
            PathfinderOptions options,
            RailNode requiredDestEndNode = null)
        {
            _openSet.Clear();
            var openSet = _openSet;
            _nodeBestCost.Clear();
            var nodeBestCost = _nodeBestCost;

#if DEBUG
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
#endif

            // Pre-index requester's own cars into a HashSet<RailTrack> for O(1) checks during A*
            // CRITICAL INVARIANT [RGR-03]: Prefer Main-Thread RequesterTracksSnapshot on background threads.
            HashSet<RailTrack> requesterTracks = options.RequesterTracksSnapshot;
            if (requesterTracks == null && !Main.IsBackgroundThread && options.RequesterTrainset != null && options.RequesterTrainset.cars != null)
            {
                _requesterTracks.Clear();
                requesterTracks = _requesterTracks;
                for (int c = 0; c < options.RequesterTrainset.cars.Count; c++)
                {
                    var car = options.RequesterTrainset.cars[c];
                    if (car == null) continue;
                    if (car.FrontBogie != null && car.FrontBogie.track != null) requesterTracks.Add(car.FrontBogie.track);
                    if (car.RearBogie != null && car.RearBogie.track != null) requesterTracks.Add(car.RearBogie.track);
                }
            }

            // Auto-detect consist length if not explicitly specified (Main Thread only for Transform-backed InterCouplerDistance per [RGR-03])
            float effectiveConsistLength = options.ConsistLength;
            if (effectiveConsistLength <= 0f)
            {
                var aiEng = options.Requester as AITraffic.Driver.AIEngineer;
                if (aiEng != null)
                {
                    effectiveConsistLength = aiEng.ConsistLengthMeters;
                }
                else if (!Main.IsBackgroundThread && options.RequesterTrainset != null && options.RequesterTrainset.cars != null)
                {
                    float totalLen = 0f;
                    for (int c = 0; c < options.RequesterTrainset.cars.Count; c++)
                    {
                        var car = options.RequesterTrainset.cars[c];
                        if (car == null) continue;
                        totalLen += (car.InterCouplerDistance > 0f) ? car.InterCouplerDistance : 15.0f;
                    }
                    effectiveConsistLength = totalLen;
                }
            }

            // Ensure occupied tracks snapshot is available for O(1) checks during A*
            HashSet<RailTrack> occupiedSnapshot = options.OccupiedTracksSnapshot
                ?? (!Main.IsBackgroundThread ? RailGraph.BuildOccupiedTracksSnapshot(options.RequesterTrainset) : null);

            float startG = initialEdge != null ? initialEdge.Length : 0f;
            float startH = Vector3.Distance(startNode.Position, targetPosition) * 0.85f;
            var startSearchNode = new SearchNode
            {
                Node = startNode,
                IncomingEdge = initialEdge,
                GScore = startG,
                HScore = startH,
                FScore = startG + startH,
                Parent = null,
                EdgeFromParent = initialEdge,
                SwitchBranch = 0
            };

            openSet.Push(startSearchNode);
            nodeBestCost[GetStateKey(startNode.Id, initialEdge != null ? initialEdge.Id : 0)] = startSearchNode.GScore;

            SearchNode goalNode = null;

            int exploredNodes = 0;
            int prunedByDist = 0;
            int prunedByBestG = 0;
            float maxGScoreReached = 0f;

            while (openSet.Count > 0)
            {
                var current = openSet.Pop();
                exploredNodes++;

                if (current.GScore > maxGScoreReached)
                    maxGScoreReached = current.GScore;

                // Check destination reached
                if (destEdge != null && current.IncomingEdge == destEdge && (requiredDestEndNode == null || current.Node == requiredDestEndNode))
                {
                    goalNode = current;
                    break;
                }

                if (destEdge == null && targetNodes.Contains(current.Node))
                {
                    goalNode = current;
                    break;
                }

                if (current.GScore > options.MaxSearchDistance)
                {
                    prunedByDist++;
                    continue;
                }

                long currentKey = GetStateKey(current.Node.Id, current.IncomingEdge != null ? current.IncomingEdge.Id : 0);
                float bestG;
                if (nodeBestCost.TryGetValue(currentKey, out bestG) && current.GScore > bestG + 0.01f)
                {
                    prunedByBestG++;
                    continue;
                }

                var traversableEdges = _graph.GetTraversableEdges(current.Node, current.IncomingEdge);

                for (int i = 0; i < traversableEdges.Length; i++)
                {
                    var edge = traversableEdges[i];
                    if (edge == null || edge == current.IncomingEdge) continue;

                    var nextNode = edge.GetOtherNode(current.Node);
                    if (nextNode == null) continue;

                    float traversalCost;
                    byte requiredBranch;
                    if (!EvaluateEdgeCost(edge, current.Node, nextNode, current.IncomingEdge, initialEdge, destEdge, options, occupiedSnapshot, requesterTracks, out traversalCost, out requiredBranch) ||
                        float.IsPositiveInfinity(traversalCost))
                    {
                        continue;
                    }

                    // Turning Loop / Cycle Detection:
                    // Check if nextNode or edge is already present in the ancestor search path of 'current'.
                    SearchNode ancestor = current;
                    float loopCircumference = edge.Length;
                    bool isLoop = false;
                    while (ancestor != null)
                    {
                        if (ancestor.Node == nextNode || (ancestor.IncomingEdge != null && ancestor.IncomingEdge == edge))
                        {
                            isLoop = true;
                            break;
                        }
                        if (ancestor.IncomingEdge != null)
                        {
                            loopCircumference += ancestor.IncomingEdge.Length;
                        }
                        ancestor = ancestor.Parent;
                    }

                    if (isLoop)
                    {
                        // 1. Loop Clearance Deficit: If loop circumference is too short for the consist to fit cleanly without self-fouling, prune it!
                        if (effectiveConsistLength > 0f && loopCircumference < effectiveConsistLength + 100.0f)
                        {
                            continue;
                        }

                        // 2. Turning Loop Penalty: Strongly discourage balloon loops over direct through-routes
                        traversalCost += 10000.0f;
                    }

                    float tentativeGScore = current.GScore + traversalCost;
                    long nextKey = GetStateKey(nextNode.Id, edge.Id);

                    float existingG;
                    if (nodeBestCost.TryGetValue(nextKey, out existingG) && tentativeGScore >= existingG)
                    {
                        continue;
                    }

                    nodeBestCost[nextKey] = tentativeGScore;

                    float hScore = Vector3.Distance(nextNode.Position, targetPosition) * 0.85f;
                    var nextSearchNode = new SearchNode
                    {
                        Node = nextNode,
                        IncomingEdge = edge,
                        GScore = tentativeGScore,
                        HScore = hScore,
                        FScore = tentativeGScore + hScore,
                        Parent = current,
                        EdgeFromParent = edge,
                        SwitchBranch = requiredBranch
                    };

                    openSet.Push(nextSearchNode);
                }
            }

#if DEBUG
            stopwatch.Stop();
            long searchDurationMs = stopwatch.ElapsedMilliseconds;
            string startTrackName = initialEdge != null ? initialEdge.TrackName : "null";
            string destTrackName = destEdge != null ? destEdge.TrackName : "null";
            AITraffic.Diagnostics.PerformanceProfiler.RecordPathSearch(searchDurationMs, exploredNodes, startTrackName, destTrackName, goalNode != null);

            if (searchDurationMs > 15)
            {
                SafeLog(string.Format("[AITraffic-Perf] SLOW PathSearch: {0}ms ({1} nodes explored) '{2}' -> '{3}' (Found: {4})",
                    searchDurationMs, exploredNodes, startTrackName, destTrackName, goalNode != null));
            }
#endif

            if (goalNode == null)
            {
                string startTrk = initialEdge != null ? initialEdge.TrackName : "null";
                string destTrk = destEdge != null ? destEdge.TrackName : "null";
                SafeLog(string.Format("[Pathfinder] Route search failed: '{0}' -> '{1}'. Explored: {2}, OpenRemaining: {3}, MaxG: {4:F0}, PrunedDist: {5}, PrunedBestG: {6}.",
                    startTrk, destTrk, exploredNodes, openSet.Count, maxGScoreReached, prunedByDist, prunedByBestG));
                return null;
            }

            var resultPath = ReconstructPath(goalNode, initialEdge);

            if (resultPath != null && Main.IsDebugLoggingEnabled)
            {
                string startTrk = initialEdge != null ? initialEdge.TrackName : "null";
                string destTrk = destEdge != null ? destEdge.TrackName : "null";
                SafeLog(string.Format("[Pathfinder] Route search succeeded: '{0}' -> '{1}'. Explored: {2}, Dist: {3:F0}m, Tracks: {4}.",
                    startTrk, destTrk, exploredNodes, resultPath.TotalDistance, resultPath.Tracks != null ? resultPath.Tracks.Count : 0));
            }
            return resultPath;
        }

        internal bool EvaluateEdgeCost(
            RailEdge edge,
            RailNode fromNode,
            RailNode toNode,
            RailEdge incomingEdge,
            RailEdge initialEdge,
            RailEdge destEdge,
            PathfinderOptions options,
            HashSet<RailTrack> occupiedSnapshot,
            HashSet<RailTrack> requesterTracks,
            out float cost,
            out byte requiredBranch)
        {
            cost = 0f;
            requiredBranch = 0;

            if (edge.Track == null) return false;

            // 0. Hard-excluded tracks
            if (options.ExcludedTracks != null && options.ExcludedTracks.Contains(edge.Track))
            {
                return false;
            }

            // Career License Gating for all 3 military bases:
            // Check LicenseManager.IsLicenseAcquired(DV.UserLicenses.JobLicenses.Military1).
            // If military license is NOT acquired:
            // In EvaluateEdgeCost, assign float.PositiveInfinity edge cost to all gated military track segments in:
            // - Military Base ("MB")
            // - Harbor Town ("HB") military spur tracks
            // - Machine Factory ("MF") northeast military section tracks
            // This guarantees no AI train ever routes through closed military gates.
            // CRITICAL INVARIANT [RGR-03]: Use main-thread license snapshot and precomputed edge flag on worker threads (See GRAVEYARD.md)
            // CRITICAL INVARIANT [FLT-11]: Gate all three military bases (MB, HMB, MFMB) behind Military1 license (See GRAVEYARD.md)
            bool hasMilitaryLicense = options.HasMilitaryLicenseSnapshot.HasValue
                ? options.HasMilitaryLicenseSnapshot.Value
                : LicenseManager.IsLicenseAcquired(DV.UserLicenses.JobLicenses.Military1);
            if (!hasMilitaryLicense)
            {
                if (edge.IsGatedMilitaryTrack ||
                    (initialEdge != null && initialEdge.IsGatedMilitaryTrack) ||
                    (destEdge != null && destEdge.IsGatedMilitaryTrack))
                {
                    cost = float.PositiveInfinity;
                    return false;
                }
            }

            // Switch branch alignment
            if (fromNode.Junction != null)
            {
                requiredBranch = _graph.GetRequiredBranch(fromNode, incomingEdge, edge);
            }

            bool isInitial = (initialEdge != null && edge == initialEdge);
            bool isStartOrDest = (destEdge != null && edge == destEdge) || isInitial;

            // Check if track is occupied by requester's own train cars (O(1))
            bool isOccupiedByRequester = (requesterTracks != null && requesterTracks.Contains(edge.Track));

            // CRITICAL INVARIANT [RGR-12]: On verified paired right-hand double-track corridors, allow following
            // same-direction healthy AI traffic and red-signal-waiting/moving player traffic (+150f bias) instead of crossing
            // onto wrong-way left track, while preserving [RGR-06] hard avoidance for stalled AI, parked cars, and stopped non-signal player trains.
            // CRITICAL INVARIANT [RGR-13]: On single-track corridors, crossovers, Switches, and Station Throats,
            // moving/oncoming healthy en-route AI trains incur a small soft penalty (+250f occupied / +50f reserved-only)
            // instead of permanent hard blocks or +25,000f reservation walls; runtime corridor tokens, Passing Loops, and signals handle meets safely.
            bool edgeForwardDir = (edge != null && edge.IsForward(fromNode, toNode));
            bool isRightHandCorridorFollow = (edge != null &&
                                              edge.IsDoubleTrackMainline &&
                                              edge.ParallelEdge != null &&
                                              !edge.IsIndustrialYardOrStorageTrack &&
                                              edge.IsRightHandInDirection(edgeForwardDir));
            int traversalDirSign = edgeForwardDir ? 1 : -1;
            bool followedSameDirectionAI = false;
            bool allowTransientAIZone = options.AllowTransientAIPassThrough && IsTransientAIPassThroughZone(edge, initialEdge, destEdge);
            bool passedTransientAI = false;

            // Occupancy checks:
            // Intermediate tracks that are physically occupied MUST NEVER be chosen (except verified [RGR-12] right-hand following or [RGR-13] transient AI on single track / throats).
            if (options.AvoidOccupiedTracks && !isStartOrDest && !isOccupiedByRequester)
            {
                bool isOccupied = (occupiedSnapshot != null)
                    ? occupiedSnapshot.Contains(edge.Track)
                    : _graph.IsTrackOccupied(edge.Track, null, options.RequesterTrainset);

                if (isOccupied)
                {
                    int occDir;
                    bool allowFollowing = isRightHandCorridorFollow &&
                                          options.SameDirectionMovingAITracksSnapshot != null &&
                                          options.SameDirectionMovingAITracksSnapshot.TryGetValue(edge.Track, out occDir) &&
                                          occDir == traversalDirSign;
                    bool allowTransientOccupied = !allowFollowing &&
                                                  allowTransientAIZone &&
                                                  options.TransientMovingAITracksSnapshot != null &&
                                                  options.TransientMovingAITracksSnapshot.Contains(edge.Track);
                    if (allowFollowing)
                    {
                        followedSameDirectionAI = true;
                        cost += 150f;
                    }
                    else if (allowTransientOccupied)
                    {
                        passedTransientAI = true;
                        cost += 250f;
                    }
                    else
                    {
                        if (options.StrictlyAvoidOccupied)
                            return false;

                        // Insurmountable penalty (+10,000,000m) to guarantee an occupied track is NEVER chosen
                        // over an empty Passing Loop or bypass track
                        cost += options.OccupiedTrackPenalty;
                    }
                }
            }

            // Reservation checks
            if (options.AvoidReservedTracks && !isInitial)
            {
                bool isReservedByOther = _graph.IsTrackReservedByOther(edge.Track, options.Requester);
                if (isReservedByOther)
                {
                    int resDir;
                    bool allowReservedFollowing = isRightHandCorridorFollow &&
                                                  options.SameDirectionMovingReservedTracksSnapshot != null &&
                                                  options.SameDirectionMovingReservedTracksSnapshot.TryGetValue(edge.Track, out resDir) &&
                                                  resDir == traversalDirSign;
                    bool allowTransientReserved = !allowReservedFollowing &&
                                                  allowTransientAIZone &&
                                                  options.TransientMovingAIReservedTracksSnapshot != null &&
                                                  options.TransientMovingAIReservedTracksSnapshot.Contains(edge.Track);
                    if (allowReservedFollowing)
                    {
                        if (!followedSameDirectionAI)
                            cost += 150f;
                    }
                    else if (allowTransientReserved)
                    {
                        if (!passedTransientAI)
                            cost += 50f;
                    }
                    else
                    {
                        if (options.StrictlyAvoidReserved)
                            return false;

                        cost += options.ReservedTrackPenalty;
                    }
                }
            }

            // Direct Player Track Occupancy Avoidance (never applies to start/dest, requester's own train, AI workers,
            // or verified right-hand corridor queueing behind a moving/red-signal-waiting player train).
            var eng = options.Requester as AITraffic.Driver.AIEngineer;
            bool isWorkerOrPlayerLoco = options.RequesterTrainset != null ||
                                        options.Requester is TrainCar ||
                                        (eng != null && eng.IsWorkerDriven);

            if (options.PreventPlayerOvertake && !followedSameDirectionAI && !isWorkerOrPlayerLoco && !isStartOrDest && !isOccupiedByRequester)
            {
                bool isPlayerTrack = false;
                if (options.PlayerOccupiedTracksSnapshot != null)
                {
                    isPlayerTrack = options.PlayerOccupiedTracksSnapshot.Contains(edge.Track);
                }
                else
                {
                    isPlayerTrack = SignalRegistry.IsTrackOccupiedByPlayer(edge.Track, options.RequesterTrainset);
                }

                if (isPlayerTrack)
                {
                    cost += 2000000f;
                }
            }

            // Base length
            float baseDistance = edge.Length;
            cost += baseDistance;

            // Speed preference
            if (options.PreferSpeedOverDistance)
            {
                float speedKmh = Mathf.Max(15f, edge.SpeedLimit);
                float speedFactor = 120f / speedKmh; // 1.0 at 120km/h, 4.0 at 30km/h
                cost += baseDistance * (speedFactor - 1f) * 0.5f;
            }

            // CRITICAL INVARIANT [RGR-03]: Read pre-cached TrackName instead of Unity native Object.name getter on worker threads (See GRAVEYARD.md)
            string trackName = edge.TrackName ?? string.Empty;

            // CRITICAL INVARIANT [RGR-07]: Universal Right-Hand Running (Rechtsfahrgebot) corridor state.
            bool hasParallelCorridor = (edge != null && edge.IsDoubleTrackMainline && edge.ParallelEdge != null && !edge.IsIndustrialYardOrStorageTrack);
            bool isRightHandCorridorTrack = hasParallelCorridor && edge.IsRightHandInDirection(edgeForwardDir);
            bool isLeftHandCorridorTrack = hasParallelCorridor && !isRightHandCorridorTrack;
            bool isCenterMultiTrackLane = isLeftHandCorridorTrack && (edge.GetParallelTracksOnLeft(edgeForwardDir) > 0);

            // Diverging Split & Lateral Track Geometry Analysis:
            // CRITICAL INVARIANT [RGR-07]: Evaluate precomputed 18m lookahead directions (GetLookaheadDirection)
            // instead of t=0 tangential blade vectors so right-hand vs left-hand Switch branches are deterministically resolved on background threads [RGR-03].
            bool isDivergingSplit = (incomingEdge != null && fromNode.IncidentEdges != null && fromNode.IncidentEdges.Count > 2);
            bool isRightHandDivergingBranch = false;
            bool isLeftHandDivergingBranch = false;

            if (isDivergingSplit)
            {
                Vector3 inDir = -incomingEdge.GetDirection(fromNode);
                inDir.y = 0f;
                if (inDir.sqrMagnitude > 0.0001f) inDir.Normalize();
                Vector3 rightNormal = Vector3.Cross(Vector3.up, inDir).normalized;

                Vector3 candidateDir = edge.GetLookaheadDirection(fromNode);
                candidateDir.y = 0f;
                if (candidateDir.sqrMagnitude > 0.0001f) candidateDir.Normalize();
                float candidateLateral = Vector3.Dot(candidateDir, rightNormal);

                float maxLateral = float.MinValue;
                float minLateral = float.MaxValue;
                int validForwardBranchCount = 0;
                bool hasRightHandCorridorAlternative = false;

                for (int b = 0; b < fromNode.IncidentEdges.Count; b++)
                {
                    var altEdge = fromNode.IncidentEdges[b];
                    if (altEdge == null || altEdge == incomingEdge) continue;

                    // Forward continuity: skip acute hairpin turnbacks (> 90 degrees)
                    Vector3 altOriginDir = altEdge.GetDirection(fromNode);
                    altOriginDir.y = 0f;
                    if (altOriginDir.sqrMagnitude > 0.0001f) altOriginDir.Normalize();
                    if (Vector3.Dot(inDir, altOriginDir) <= 0.0f) continue;

                    Vector3 altDir = altEdge.GetLookaheadDirection(fromNode);
                    altDir.y = 0f;
                    if (altDir.sqrMagnitude > 0.0001f) altDir.Normalize();

                    // Exclude station Yard Tracks and strictly avoided tracks from acting as preferred through-tracks,
                    // but NEVER exclude Passing Loops outside stations!
                    if (altEdge.IsYardTrack || altEdge.IsStrictlyAvoidedThroughTrack || altEdge.IsIndustrialYardOrStorageTrack)
                    {
                        if (!altEdge.IsPassingLoop && !altEdge.IsDoubleTrackMainline)
                            continue;
                    }

                    if (altEdge != edge && (DoesEdgeEnterCorridorWithHandedness(altEdge, fromNode, true) || altEdge.IsPassingLoop))
                    {
                        hasRightHandCorridorAlternative = true;
                    }

                    validForwardBranchCount++;
                    float altLat = Vector3.Dot(altDir, rightNormal);
                    if (altLat > maxLateral) maxLateral = altLat;
                    if (altLat < minLateral) minLateral = altLat;
                }

                if (validForwardBranchCount >= 2 && (maxLateral - minLateral > 0.01f))
                {
                    bool candidateEntersRightCorridor = isRightHandCorridorTrack || DoesEdgeEnterCorridorWithHandedness(edge, fromNode, true);
                    bool candidateEntersLeftCorridor = isLeftHandCorridorTrack || DoesEdgeEnterCorridorWithHandedness(edge, fromNode, false);

                    if (Mathf.Abs(candidateLateral - maxLateral) <= 0.005f)
                    {
                        isRightHandDivergingBranch = true;
                    }
                    else if (candidateLateral < maxLateral - 0.005f &&
                             !candidateEntersRightCorridor &&
                             hasRightHandCorridorAlternative &&
                             (candidateEntersLeftCorridor || edge.IsPassingLoop))
                    {
                        isLeftHandDivergingBranch = true;
                    }
                }
            }

            // Station Ladders, Passing Loops & Industrial Yard Handling:
            Vector3 edgeMid = edge.GetMidPoint();
            string edgeYardId = GetEdgeYardId(edge);
            string destYardId = GetEdgeYardId(destEdge);
            string initYardId = GetEdgeYardId(initialEdge);
            bool sameDestYard = (!string.IsNullOrEmpty(edgeYardId) && !string.IsNullOrEmpty(destYardId) &&
                                 string.Equals(edgeYardId, destYardId, StringComparison.OrdinalIgnoreCase));
            bool sameInitYard = (!string.IsNullOrEmpty(edgeYardId) && !string.IsNullOrEmpty(initYardId) &&
                                 string.Equals(edgeYardId, initYardId, StringComparison.OrdinalIgnoreCase));
            bool isApproachingDest = (destEdge != null && (sameDestYard || Vector3.Distance(edgeMid, destEdge.GetMidPoint()) < 900f));
            bool isLeavingOrigin = (initialEdge != null && (sameInitYard || Vector3.Distance(edgeMid, initialEdge.GetMidPoint()) < 900f));
            bool isImmediateLadder = isApproachingDest || isLeavingOrigin;

            // City West (CW / CSW) Station Avoidance:
            // City West contains dead-end passenger terminals and tight yard ladders.
            // Trains traveling across the valley MUST use the mainline bypass (DT-CWNAA, DT-CWSAA, or mainline bypass)
            // and must NEVER cut into the City West terminal station tracks unless City West is the start or final destination!
            bool isCWTrack = trackName.StartsWith("[CW", StringComparison.OrdinalIgnoreCase) ||
                             trackName.StartsWith("[CSW", StringComparison.OrdinalIgnoreCase) ||
                             trackName.IndexOf("CityWest", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             trackName.IndexOf("CitySouthWest", StringComparison.OrdinalIgnoreCase) >= 0;

            if (isCWTrack && !isStartOrDest && !isImmediateLadder)
            {
                bool isBypass = trackName.IndexOf("DT-CWNAA", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                trackName.IndexOf("DT-CWSAA", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                trackName.IndexOf("[#]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                trackName.IndexOf("Main", StringComparison.OrdinalIgnoreCase) >= 0;

                if (!isBypass)
                {
                    // Severely penalize entering City West terminal station tracks for through-trains
                    cost += 500000f;
                }
            }

            // Passing Loops [S]: valid secondary through-tracks.
            // When traversing the preferred right-hand track outside stations, zero out both the Passing Loop penalty and low-speed loop penalty.
            bool isPassingLoop = edge != null && edge.IsPassingLoop;
            if (isPassingLoop && !isStartOrDest && !isImmediateLadder)
            {
                bool isContinuingOnRightPassingLoop = (incomingEdge != null && incomingEdge.IsPassingLoop && !isLeftHandCorridorTrack && !isLeftHandDivergingBranch);
                bool isPreferredRightHandCorridorTrack = (isRightHandDivergingBranch && !edge.IsIndustrialYardOrStorageTrack && !isLeftHandCorridorTrack) ||
                    isRightHandCorridorTrack ||
                    isContinuingOnRightPassingLoop;

                if (isPreferredRightHandCorridorTrack)
                {
                    if (cost > baseDistance)
                    {
                        cost = baseDistance;
                    }
                }
                else
                {
                    cost += 350f;
                }
            }

            // Intermediate Loading, Inbound/Outbound, Turntable, and Yard Storage/Shunting Track Avoidance:
            // Through-trains must NEVER cut through intermediate Loading [L], Inbound/Outbound [I]/[O],
            // Turntable [T], Service [C], or Yard Storage/Shunting [Y] tracks by default.
            bool isStrictlyAvoided = edge != null && edge.IsStrictlyAvoidedThroughTrack;
            if (isStrictlyAvoided && !isStartOrDest)
            {
                if (isImmediateLadder || (options.AllowShuntingDetour && edge.IsStorageOrShuntingTrack))
                {
                    // Allow station approach/departure ladder or emergency shunting detour with a moderate preference penalty
                    // so dedicated through-leads are favored when available, without exceeding MaxSearchDistance (5,000,000f).
                    cost += 5000f + (baseDistance * 2f);
                }
                else
                {
                    // Massive through-transit penalty to strictly force through-trains onto mainline bypasses
                    cost += 10000000f + (baseDistance * 20f);
                }
            }
            else
            {
                // Industrial Yard & Storage Track Avoidance for Through-Trains:
                // General yard Storage Tracks [Y] are heavily penalized for valley through-transit,
                // but permitted with a modest per-meter penalty when actively entering or leaving a station ladder.
                bool isIndustrialYard = edge != null && (edge.IsYardTrack || edge.IsIndustrialYardOrStorageTrack);
                if (isIndustrialYard && !isStartOrDest)
                {
                    if (!isImmediateLadder)
                    {
                        // Massive through-transit penalty to strictly force through-trains onto mainline bypasses
                        cost += 500000f + (baseDistance * 20f);
                    }
                    else
                    {
                        // Preference penalty to decisively favor dedicated Through Tracks over Yard Tracks,
                        // while keeping Inbound/Yard Tracks available as secondary routes when mainline is blocked.
                        cost += 2500f + (baseDistance * options.YardTrackPenaltyPerMeter);
                    }
                }
            }

            // CRITICAL INVARIANT [RGR-07]: Never grant a 0.85f cost discount based on "DT-" or "[#]" track naming.
            // Vanilla mainline tracks ("Road 8A", "Road 82BB") lack "DT-" prefixes; discounting "DT-" tracks creates
            // an artificial cost incentive to cross over onto left-hand DoubleTrack splines. Grant the 0.85f discount
            // strictly and exclusively to verified right-hand corridor tracks (isRightHandCorridorTrack).
            if (isRightHandCorridorTrack && !isLeftHandDivergingBranch && !isLeftHandCorridorTrack && !edge.IsIndustrialYardOrStorageTrack)
            {
                cost *= 0.85f;
            }

            // Prevent AI trains from taking Passing Loops to overtake the player in the same corridor
            if (options.PreventPlayerOvertake && options.Requester is AITraffic.Driver.AIEngineer && !isStartOrDest && !isApproachingDest && !isRightHandCorridorTrack && !isRightHandDivergingBranch)
            {
                if (isPassingLoop)
                {
                    // CRITICAL INVARIANT [RGR-03]: Rely strictly on main-thread PlayerPosition snapshot; never query live Unity Transforms on worker threads (See GRAVEYARD.md)
                    Vector3 pPos = options.PlayerPosition;
                    if (pPos != Vector3.zero)
                    {
                        if (Vector3.Distance(edge.GetMidPoint(), pPos) < 1500f)
                        {
                            cost += 500000f;
                        }
                    }
                }
            }

            // Forward Angular Continuity Check
            // A train arriving at fromNode cannot make an acute-angle hairpin U-turn (> 90 degrees) onto outgoing edge
            if (incomingEdge != null)
            {
                Vector3 inDir = -incomingEdge.GetDirection(fromNode); // Arriving direction of travel
                Vector3 candidateDir = edge.GetDirection(fromNode);   // Departing direction of travel
                inDir.y = 0f;
                inDir.Normalize();
                candidateDir.y = 0f;
                candidateDir.Normalize();
                float alignment = Vector3.Dot(inDir, candidateDir);

                if (alignment <= 0.0f)
                {
                    // Acute angle turnback / hairpin U-turn (> 90 degrees): physically impossible for railway equipment!
                    return false;
                }
            }

            bool alignsToRightHandTrack = (isRightHandDivergingBranch && !edge.IsIndustrialYardOrStorageTrack && !isLeftHandCorridorTrack) ||
                isRightHandCorridorTrack;

            var state = new { Forward = incomingEdge != null && incomingEdge.ToNode == fromNode };
            bool incomingHasParallel = (incomingEdge != null &&
                                        incomingEdge.IsDoubleTrackMainline &&
                                        incomingEdge.ParallelEdge != null &&
                                        !incomingEdge.IsIndustrialYardOrStorageTrack);
            bool wasOnRightHandCorridor = incomingHasParallel && incomingEdge.IsRightHandInDirection(state.Forward);
            bool wasOnLeftHandCorridor = incomingHasParallel && !incomingEdge.IsRightHandInDirection(state.Forward);

            bool isCrossover = IsCrossoverName(trackName);

            if (!isCrossover && incomingEdge != null && incomingEdge.IsDoubleTrackMainline && edge.IsDoubleTrackMainline)
            {
                if (edge != incomingEdge && (edge.ParallelEdge == incomingEdge || incomingEdge.ParallelEdge == edge))
                {
                    isCrossover = true;
                }
            }

            float effectiveCrossoverPenalty = Mathf.Max(options.CrossoverPenalty, 1500f);
            float effectiveWrongDirFlatPenalty = Mathf.Max(options.WrongDirectionFlatPenalty, 5000f);
            float effectiveWrongDirMultiplier = Mathf.Max(options.WrongDirectionMultiplier, 2.0f);

            // Crossing Left -> Right (or entering a right-returning crossover from non-right) onto a verified right-hand corridor pays 0 crossover penalty
            // so left-running trains take the first clear crossover back to the right-hand track; Right -> Left and non-recovery crossovers pay full penalty.
            bool isRecoveryLeftToRightCrossover = isCrossover &&
                                                  !wasOnRightHandCorridor &&
                                                  (wasOnLeftHandCorridor || isRightHandDivergingBranch || (incomingEdge != null && IsCrossoverName(incomingEdge.TrackName)) || !incomingHasParallel) &&
                                                  DoesCrossoverExitToRightHandCorridor(edge, fromNode);

            if (isCrossover && !isRecoveryLeftToRightCrossover)
            {
                cost += effectiveCrossoverPenalty;
            }

            // CRITICAL INVARIANT [RGR-07]: Penalize abandoning an active right-hand corridor track onto a crossover, left-hand corridor track, or left-hand diverging Switch branch.
            if (wasOnRightHandCorridor && !isRightHandCorridorTrack && (isCrossover || isLeftHandCorridorTrack || isLeftHandDivergingBranch))
            {
                cost += effectiveCrossoverPenalty + effectiveWrongDirFlatPenalty;
            }

            // Diverging Switch penalty
            if (fromNode.Junction != null && requiredBranch > 0)
            {
                // Zero out Switch diverging penalty when aligning onto the preferred right-hand track outside stations
                if (!alignsToRightHandTrack && !isRecoveryLeftToRightCrossover)
                {
                    cost += options.SwitchDivergingPenalty;
                }
            }

            // Right-Hand Running Preference at Diverging Switches outside stations
            // CRITICAL INVARIANT [RGR-07]: Left-hand Switch divergence must incur at least effectiveCrossoverPenalty + effectiveWrongDirFlatPenalty (6500m)
            // so an outer left-hand loop is never cheaper than a single-edge wrong-direction penalty (5000m + 2.0 * L) on a straight continuation track.
            if (!wasOnRightHandCorridor && isLeftHandDivergingBranch && !isRightHandCorridorTrack && !edge.IsIndustrialYardOrStorageTrack)
            {
                // Disfavor left-hand track when a right-hand option is available outside stations.
                // Apply a decisive penalty (effectiveCrossoverPenalty + effectiveWrongDirFlatPenalty) so the right-hand track is overwhelmingly preferred,
                // while still allowing blocked/occupied right-hand tracks (StrictlyAvoidOccupied = true) to be bypassed via the clear left track.
                float leftPenalty = effectiveCrossoverPenalty + effectiveWrongDirFlatPenalty;
                cost += leftPenalty;
            }

            // Double track & parallel passing loop wrong-way / center-lane running penalty (non-negative) [RGR-07]
            if (hasParallelCorridor && !isRightHandCorridorTrack)
            {
                if (!options.AllowWrongDirection && !isCenterMultiTrackLane)
                    return false;

                // CRITICAL INVARIANT [RGR-07]: Do not re-charge a duplicate flat WrongDirectionFlatPenalty when continuing straight
                // along the exact same ParallelEdge corridor from incomingEdge or initialEdge within the origin departure throat,
                // preventing A* from fleeing a straight departure track onto an unpaired outer loop.
                bool isContinuingSameParallelCorridor = !isLeftHandDivergingBranch && !isCrossover &&
                    ((incomingEdge != null && incomingEdge.ParallelEdge == edge.ParallelEdge) ||
                     (isLeavingOrigin && initialEdge != null && initialEdge.ParallelEdge == edge.ParallelEdge));

                float flatPen = isCenterMultiTrackLane ? (effectiveWrongDirFlatPenalty * 0.5f) : effectiveWrongDirFlatPenalty;
                float multPen = isCenterMultiTrackLane ? (effectiveWrongDirMultiplier * 0.5f) : effectiveWrongDirMultiplier;

                if (isContinuingSameParallelCorridor)
                {
                    cost += (baseDistance * multPen);
                }
                else
                {
                    cost += flatPen + (baseDistance * multPen);
                }
            }

            return true;
        }

        // CRITICAL INVARIANT [RGR-13] & [RGR-03]: Single-source-of-truth thread-safe predicate identifying single-track
        // corridors, crossovers, Switches, and Station Throats where healthy en-route AI trains are treated as
        // transient traffic instead of permanent [RGR-06] obstacles. Open-country paired double-track mainlines retain
        // strict [RGR-12] same-direction-only queueing, and industrial yard/storage/loading tracks remain hard-blocked.
        internal static bool IsTransientAIPassThroughZone(RailEdge edge, RailEdge initialEdge, RailEdge destEdge)
        {
            if (edge == null || edge.IsIndustrialYardOrStorageTrack || edge.IsStrictlyAvoidedThroughTrack)
                return false;

            bool isPairedDoubleTrack = edge.IsDoubleTrackMainline && edge.ParallelEdge != null;
            if (!isPairedDoubleTrack)
                return true;

            if (IsShortSwitchEdge(edge) || IsCrossoverName(edge.TrackName))
                return true;

            if (edge.FromNode != null && edge.FromNode.IsSwitch &&
                edge.ToNode != null && edge.ToNode.IsSwitch &&
                edge.Length <= 200f)
                return true;

            Vector3 edgeMid = edge.GetMidPoint();
            if (destEdge != null && Vector3.Distance(edgeMid, destEdge.GetMidPoint()) < 600f)
                return true;
            if (initialEdge != null && Vector3.Distance(edgeMid, initialEdge.GetMidPoint()) < 600f)
                return true;

            return false;
        }

        private static bool IsShortSwitchEdge(RailEdge edge)
        {
            if (edge == null) return false;
            if (edge.IsSwitchTrack) return true;
            string tName = edge.TrackName;
            return !string.IsNullOrEmpty(tName) && tName.StartsWith("[track ", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsCrossoverName(string tName)
        {
            if (string.IsNullOrEmpty(tName)) return false;
            return tName.IndexOf("CX", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   tName.IndexOf("SX", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   (tName.IndexOf("DTC-", StringComparison.OrdinalIgnoreCase) >= 0 && tName.IndexOf("[track through]", StringComparison.OrdinalIgnoreCase) < 0) ||
                   tName.IndexOf("Cross", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   tName.IndexOf("Xing", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool DoesEdgeEnterCorridorWithHandedness(RailEdge branchEdge, RailNode fromNode, bool wantRightHand)
        {
            if (branchEdge == null || fromNode == null) return false;

            RailEdge currEdge = branchEdge;
            RailNode currFrom = fromNode;

            for (int hop = 0; hop <= 3; hop++)
            {
                RailNode currTo = currEdge.GetOtherNode(currFrom);
                if (currTo == null) return false;

                if (currEdge.IsDoubleTrackMainline && currEdge.ParallelEdge != null && !currEdge.IsIndustrialYardOrStorageTrack)
                {
                    bool forward = (currEdge.ToNode == currTo);
                    bool isRight = currEdge.IsRightHandInDirection(forward);
                    return wantRightHand ? isRight : !isRight;
                }

                if ((!IsShortSwitchEdge(currEdge) && currEdge.Length > 80f) || hop == 3 || currTo.IncidentEdges == null)
                    return false;

                Vector3 inDir = -currEdge.GetDirection(currTo);
                inDir.y = 0f;
                if (inDir.sqrMagnitude > 0.0001f) inDir.Normalize();

                RailEdge bestCont = null;
                float bestDot = 0.85f;

                for (int i = 0; i < currTo.IncidentEdges.Count; i++)
                {
                    RailEdge cand = currTo.IncidentEdges[i];
                    if (cand == null || cand == currEdge || cand.IsIndustrialYardOrStorageTrack) continue;
                    if (IsCrossoverName(cand.TrackName)) continue;

                    Vector3 outDir = cand.GetDirection(currTo);
                    outDir.y = 0f;
                    if (outDir.sqrMagnitude > 0.0001f) outDir.Normalize();

                    float dot = Vector3.Dot(inDir, outDir);
                    if (dot >= bestDot)
                    {
                        bestDot = dot;
                        bestCont = cand;
                    }
                }

                if (bestCont == null) return false;
                currFrom = currTo;
                currEdge = bestCont;
            }

            return false;
        }

        // Thread-safe [RGR-03] pure graph check: determines whether traversing crossoverEdge from fromNode
        // exits forward into a verified right-hand parallel corridor edge within 4 crossover/switch hops.
        private bool DoesCrossoverExitToRightHandCorridor(RailEdge crossoverEdge, RailNode fromNode)
        {
            if (_graph == null || crossoverEdge == null || fromNode == null)
                return false;

            RailEdge currEdge = crossoverEdge;
            RailNode currFrom = fromNode;

            for (int hop = 0; hop < 4; hop++)
            {
                RailNode currTo = currEdge.GetOtherNode(currFrom);
                if (currTo == null) return false;

                var cands = _graph.GetTraversableEdges(currTo, currEdge);
                if (cands == null || cands.Length == 0) return false;

                Vector3 inDir = -currEdge.GetDirection(currTo);
                inDir.y = 0f;
                if (inDir.sqrMagnitude > 0.0001f) inDir.Normalize();

                RailEdge nextCrossover = null;
                float bestCrossoverDot = 0.65f;

                for (int i = 0; i < cands.Length; i++)
                {
                    RailEdge cand = cands[i];
                    if (cand == null || cand == currEdge || cand.IsIndustrialYardOrStorageTrack) continue;

                    Vector3 outDir = cand.GetDirection(currTo);
                    outDir.y = 0f;
                    if (outDir.sqrMagnitude > 0.0001f) outDir.Normalize();
                    float dot = Vector3.Dot(inDir, outDir);
                    if (dot < 0.65f) continue;

                    bool candIsCrossover = IsCrossoverName(cand.TrackName) || IsShortSwitchEdge(cand);
                    if (cand.IsDoubleTrackMainline && cand.ParallelEdge != null && !IsCrossoverName(cand.TrackName))
                    {
                        bool candFwd = (cand.FromNode == currTo);
                        return cand.IsRightHandInDirection(candFwd);
                    }

                    if (candIsCrossover && dot > bestCrossoverDot)
                    {
                        bestCrossoverDot = dot;
                        nextCrossover = cand;
                    }
                }

                if (nextCrossover == null) return false;
                currFrom = currTo;
                currEdge = nextCrossover;
            }

            return false;
        }

        private static string GetEdgeYardId(RailEdge edge)
        {
            if (edge == null) return null;
            if (!string.IsNullOrEmpty(edge.StationYardId))
            {
                return edge.StationYardId;
            }
            if (edge.LogicTrack != null && edge.LogicTrack.ID != null && !string.IsNullOrEmpty(edge.LogicTrack.ID.yardId))
            {
                return edge.LogicTrack.ID.yardId;
            }
            string tName = edge.TrackName;
            if (!string.IsNullOrEmpty(tName) && tName.StartsWith("[Y]_[", StringComparison.OrdinalIgnoreCase))
            {
                int endBracket = tName.IndexOf(']', 5);
                if (endBracket > 5)
                {
                    return tName.Substring(5, endBracket - 5);
                }
            }
            return null;
        }

        private RailPath ReconstructPath(SearchNode goalNode, RailEdge initialEdge)
        {
            var tracks = new List<RailTrack>();
            var edges = new List<RailEdge>();
            var nodes = new List<RailNode>();
            var speedLimits = new List<float>();
            var switchBranches = new Dictionary<Junction, byte>();
            var orderedSwitches = new List<SwitchAction>();

            var current = goalNode;
            float totalDist = 0f;

            var pathNodes = new List<SearchNode>();
            while (current != null)
            {
                pathNodes.Add(current);
                current = current.Parent;
            }
            pathNodes.Reverse();

            for (int i = 0; i < pathNodes.Count; i++)
            {
                var step = pathNodes[i];
                if (i == 0 && step.EdgeFromParent == null)
                {
                    nodes.Add(step.Node);
                    continue;
                }

                var edge = step.EdgeFromParent;
                if (edge != null)
                {
                    tracks.Add(edge.Track);
                    edges.Add(edge);
                    speedLimits.Add(edge.SpeedLimit);
                    totalDist += edge.Length;

                    if (nodes.Count == 0)
                    {
                        var originNode = edge.GetOtherNode(step.Node);
                        nodes.Add(originNode ?? edge.FromNode);
                    }
                    nodes.Add(step.Node);

                    var prevNode = (i > 0) ? pathNodes[i - 1].Node : null;
                    if (prevNode != null && prevNode.Junction != null)
                    {
                        var junction = prevNode.Junction;
                        byte branch = step.SwitchBranch;
                        switchBranches[junction] = branch;
                        orderedSwitches.Add(new SwitchAction(junction, branch));
                    }
                }
            }

            return new RailPath(tracks, edges, nodes, switchBranches, orderedSwitches, speedLimits, totalDist);
        }

        private static HashSet<string> s_cachedStationYardGONames = null;
        private static readonly object s_yardGONamesLock = new object();

        // CRITICAL INVARIANT [RGR-03]: Eagerly populate station yard cache on the Unity Main Thread (See GRAVEYARD.md)
        public static void InitializeStationYardCache()
        {
            GetStationYardGONames();
        }

        private static HashSet<string> GetStationYardGONames()
        {
            if (s_cachedStationYardGONames != null) return s_cachedStationYardGONames;
            lock (s_yardGONamesLock)
            {
                if (s_cachedStationYardGONames != null) return s_cachedStationYardGONames;
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (StationController.allStations != null)
                {
                    for (int s = 0; s < StationController.allStations.Count; s++)
                    {
                        var station = StationController.allStations[s];
                        if (station == null) continue;
                        if (station.storageRailtracksGONames != null)
                        {
                            for (int i = 0; i < station.storageRailtracksGONames.Count; i++)
                                set.Add(station.storageRailtracksGONames[i]);
                        }
                        if (station.transferInRailtracksGONames != null)
                        {
                            for (int i = 0; i < station.transferInRailtracksGONames.Count; i++)
                                set.Add(station.transferInRailtracksGONames[i]);
                        }
                        if (station.transferOutRailtracksGONames != null)
                        {
                            for (int i = 0; i < station.transferOutRailtracksGONames.Count; i++)
                                set.Add(station.transferOutRailtracksGONames[i]);
                        }
                    }
                }
                s_cachedStationYardGONames = set;
                return s_cachedStationYardGONames;
            }
        }

        /// <summary>
        /// Determines whether a track is a gated military track segment in Military Base ("MB"),
        /// Harbor Military Base ("HMB") / Harbor Town ("HB") military spur tracks, or
        /// Machine Factory Military Base ("MFMB") / Machine Factory ("MF") northeast military section.
        /// </summary>
        // CRITICAL INVARIANT [FLT-11]: Gate all three military bases (MB, HMB, MFMB) and topologically enclosed military
        // compound tracks behind Military1 license; never gate DoubleTrack-split "Road N MA/MB" mainline tracks by name suffix (See GRAVEYARD.md)
        public static bool IsGatedMilitaryTrack(RailTrack track)
        {
            if (track == null) return false;
            var graph = RailGraph.Instance;
            if (graph != null && graph.IsInitialized)
            {
                var edge = graph.GetEdge(track);
                if (edge != null && edge.IsGatedMilitaryTrack)
                    return true;
            }
            return IsGatedMilitaryTrackDirect(track);
        }

        internal static bool IsGatedMilitaryTrackDirect(RailTrack track)
        {
            if (track == null) return false;
            if (AITraffic.Fleet.TrainSpawner.IsMilitaryTrackDirect(track))
                return true;

            string tName = (track.name ?? string.Empty).Trim();

            // 1. Check game LogicTrack ID classification if available
            var logicTrack = AITraffic.Compat.ModCompatManager.GetLogicTrack(track);
            if (logicTrack != null && logicTrack.ID != null)
            {
                string yard = logicTrack.ID.yardId ?? string.Empty;
                string subYard = logicTrack.ID.SignIDSubYardPart ?? string.Empty;

                // Military Base ("MB" / "MA")
                if (string.Equals(yard, "MB", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(yard, "MA", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(subYard, "MB", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(subYard, "MA", StringComparison.OrdinalIgnoreCase))
                    return true;

                // Harbor Military Base ("HMB") & Harbor Town ("HB") military spur tracks
                if (string.Equals(yard, "HMB", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(yard, "HBMB", StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(yard, "HB", StringComparison.OrdinalIgnoreCase) && string.Equals(subYard, "MB", StringComparison.OrdinalIgnoreCase)))
                    return true;

                // Machine Factory Military Base ("MFMB") & Machine Factory ("MF") northeast military section tracks
                if (string.Equals(yard, "MFMB", StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(yard, "MF", StringComparison.OrdinalIgnoreCase) && string.Equals(subYard, "MB", StringComparison.OrdinalIgnoreCase)))
                    return true;

                // Any sub-yard ending with MB
                if (yard.EndsWith("MB", StringComparison.OrdinalIgnoreCase) && !string.Equals(yard, "MB", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            // 2. Track GameObject name heuristics
            // Military Base ("MB" / "MA") station tracks only. Generic lead/connecting tracks are enclosed topologically by
            // RailGraph.PropagateGatedMilitaryEnclosures - never by name suffix (DoubleTrack "Road N MA/MB" tracks are mainline).
            if (tName.StartsWith("[MB", StringComparison.OrdinalIgnoreCase) ||
                tName.IndexOf("_[MB]_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("[MA]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("[MA-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("_[MA]_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("MilitaryBase", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Military", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("[MB-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf(" MB]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf(" MA]", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            // Harbor Military Base ("HMB") & Harbor Town ("HB") military spur tracks (civilian Harbor Yard D / HB-D is NOT military)
            if (tName.IndexOf("HMB", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("HB-MB", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("HBMB", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("HB_MB", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (tName.StartsWith("[HB", StringComparison.OrdinalIgnoreCase) && tName.IndexOf("MB", StringComparison.OrdinalIgnoreCase) >= 0) ||
                (tName.StartsWith("[HB", StringComparison.OrdinalIgnoreCase) && tName.IndexOf("Military", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return true;
            }

            // Machine Factory Military Base ("MFMB") & Machine Factory ("MF") military section tracks (civilian MF Yard C / MF-C is NOT military)
            if (tName.IndexOf("MFMB", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("MF-MB", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("MF_MB", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (tName.StartsWith("[MF", StringComparison.OrdinalIgnoreCase) && tName.IndexOf("MB", StringComparison.OrdinalIgnoreCase) >= 0) ||
                (tName.StartsWith("[MF", StringComparison.OrdinalIgnoreCase) && tName.IndexOf("Military", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return true;
            }

            return false;
        }

        public static bool IsGatedMilitaryTrack(RailEdge edge)
        {
            if (edge == null || edge.Track == null) return false;
            return edge.IsGatedMilitaryTrack || IsGatedMilitaryTrack(edge.Track);
        }

        // TrackID.trackType / TrackID.yardId are FIELDS (not properties) on DV.Logic.Job.TrackID; AccessTools.PropertyGetter returns null for both.
        private static readonly Func<DV.Logic.Job.TrackID, string> s_trackTypeGetter =
            CreateTrackIdFieldReader("trackType");

        private static readonly Func<DV.Logic.Job.TrackID, string> s_trackYardIdGetter =
            CreateTrackIdFieldReader("yardId");

        private static Func<DV.Logic.Job.TrackID, string> CreateTrackIdFieldReader(string fieldName)
        {
            System.Reflection.FieldInfo field = HarmonyLib.AccessTools.Field(typeof(DV.Logic.Job.TrackID), fieldName);
            if (field == null)
            {
                return delegate(DV.Logic.Job.TrackID id)
                {
                    return null;
                };
            }
            System.Linq.Expressions.ParameterExpression param = System.Linq.Expressions.Expression.Parameter(typeof(DV.Logic.Job.TrackID), "id");
            return System.Linq.Expressions.Expression.Lambda<Func<DV.Logic.Job.TrackID, string>>(System.Linq.Expressions.Expression.Field(param, field), param).Compile();
        }

        /// <summary>
        /// Determines whether a given track is a through-track at Farm (FM) that connects across yard boundaries.
        /// </summary>
        public static bool IsFarmThroughTrack(RailTrack track)
        {
            if (track == null) return false;
            if (track.inJunction == null || track.outJunction == null) return false;
            string tName = track.name ?? string.Empty;
            if (tName.EndsWith("-L]", StringComparison.OrdinalIgnoreCase)) return false;
            bool isFmTrack = tName.Contains("[FM]") || tName.Contains(" FM ") || tName.Contains("_FM_");
            var logicTrack = (Main.IsBackgroundThread ? null : AITraffic.Compat.ModCompatManager.GetLogicTrack(track));
            if (logicTrack?.ID != null)
            {
                if (s_trackTypeGetter(logicTrack.ID) == "L") return false;
                if (s_trackYardIdGetter(logicTrack.ID) == "FM") isFmTrack = true;
            }
            return isFmTrack;
        }

        /// <summary>
        /// Determines whether a given track is Goods Factory's (GF) double-ended through-track (`[Y]_[GF]_[C-03-LP]` / `C-03-P`)
        /// connecting `[Y]_[GF]_[--]` / `Road 72` onto `[#] Road 53` across yard boundaries.
        /// </summary>
        // CRITICAL INVARIANT [RGR-14]: Exempt GF's double-ended through-line (`[Y]_[GF]_[C-03-LP]`) both with and
        // without PassengerJobs installed (never misclassified by `EndsWith(PARKING_TYPE)` `"P"` or `GetStationYardGONames()`),
        // while keeping GF freight `-L]`/`-I]`/`-O]`/`-S]` yard tracks strictly avoided.
        public static bool IsGoodsFactoryThroughTrack(RailTrack track)
        {
            if (track == null) return false;
            if (track.inJunction == null || track.outJunction == null) return false;

            string tName = track.name ?? string.Empty;
            if (tName.EndsWith("-L]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-I]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-O]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-S]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-C]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-T]", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            bool isGfTrack = tName.Contains("[GF]") || tName.Contains(" GF ") || tName.Contains("_GF_");
            bool isThroughTrackName = tName.IndexOf("C-03-LP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      tName.IndexOf("C-03-P", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      tName.EndsWith("-LP]", StringComparison.OrdinalIgnoreCase);
            bool isThroughLogicType = false;

            var logicTrack = (Main.IsBackgroundThread ? null : AITraffic.Compat.ModCompatManager.GetLogicTrack(track));
            if (logicTrack?.ID != null)
            {
                string tType = s_trackTypeGetter(logicTrack.ID) ?? string.Empty;
                if (string.Equals(tType, DV.Logic.Job.TrackID.LOADING_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(tType, DV.Logic.Job.TrackID.REGULAR_IN_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(tType, DV.Logic.Job.TrackID.REGULAR_OUT_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(tType, DV.Logic.Job.TrackID.STORAGE_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(tType, DV.Logic.Job.TrackID.STORAGE_PASSENGER_TYPE, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (string.Equals(s_trackYardIdGetter(logicTrack.ID), "GF", StringComparison.OrdinalIgnoreCase))
                {
                    isGfTrack = true;
                }

                string part = logicTrack.ID.TrackPartOnly ?? string.Empty;
                if (string.Equals(tType, DV.Logic.Job.TrackID.LOADING_PASSENGER_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.IndexOf("C-03-LP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    part.IndexOf("C-03-P", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    isThroughLogicType = true;
                }
            }

            return isGfTrack && (isThroughTrackName || isThroughLogicType);
        }

        /// <summary>
        /// Determines whether a track is an industrial or station yard Storage/Shunting Track (e.g. [Y]_[OWN]_[A-01-S]).
        /// </summary>
        public static bool IsStorageOrShuntingTrack(RailTrack track)
        {
            if (track == null) return false;
            string tName = track.name ?? string.Empty;

            // Mainline tracks, open-country Road tracks, Double-Track Corridors/Passing Loops, and Passenger Tracks are never Storage/Shunting Tracks
            if (tName.StartsWith("Road ", StringComparison.OrdinalIgnoreCase) ||
                tName.Contains("[#]") ||
                tName.IndexOf("doubletrack", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("DT-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Main", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("ML", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.StartsWith("[P]", StringComparison.OrdinalIgnoreCase) ||
                tName.IndexOf("Platform", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Pax", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            // Station central running/bypass lines (ending in [--]) are Through Tracks, NOT Storage/Shunting Tracks
            if (tName.Contains("[--]") || tName.EndsWith("--", StringComparison.OrdinalIgnoreCase) || tName.EndsWith("--]", StringComparison.OrdinalIgnoreCase) || IsFarmThroughTrack(track) || IsGoodsFactoryThroughTrack(track))
            {
                return false;
            }

            // Check game LogicTrack ID classification
            var logicTrack = AITraffic.Compat.ModCompatManager.GetLogicTrack(track);
            if (logicTrack != null && logicTrack.ID != null)
            {
                string part = logicTrack.ID.TrackPartOnly ?? string.Empty;
                string signPart = logicTrack.ID.SignIDTrackPart ?? string.Empty;
                string display = logicTrack.ID.FullDisplayID ?? string.Empty;

                if (part == DV.Logic.Job.TrackID.MAIN_LINE_TYPE || display.Contains("[#]"))
                    return false;

                if (signPart.EndsWith(DV.Logic.Job.TrackID.STORAGE_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    signPart.EndsWith(DV.Logic.Job.TrackID.PARKING_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.STORAGE_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.PARKING_TYPE, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // CRITICAL INVARIANT [RGR-07]: Never classify tracks by leading [Y] namespace prefix; classify strictly by track type suffix and StationController registry.
            if (tName.StartsWith("[yard", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-S]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-P]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-C]", StringComparison.OrdinalIgnoreCase) ||
                tName.IndexOf("Shunt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Storage", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Stub", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Spur", StringComparison.OrdinalIgnoreCase) >= 0 ||
                GetStationYardGONames().Contains(tName))
            {
                return true;
            }

            return false;
        }

        public static bool IsStorageOrShuntingTrack(RailEdge edge)
        {
            if (edge == null || edge.Track == null) return false;
            return edge.IsStorageOrShuntingTrack || IsStorageOrShuntingTrack(edge.Track);
        }

        /// <summary>
        /// Determines whether a given track is a Passing Loop or bypass track
        /// designed for through-trains to meet or pass around traffic.
        /// </summary>
        public static bool IsPassingLoopTrack(RailTrack track)
        {
            if (track == null) return false;
            string tName = track.name ?? string.Empty;

            // DoubleTrack mod Passing Loops (e.g. "[y]_[doubletrack]_[Siding-8-T]", "[y]_[doubletrack]_[Siding-DT-Donut-Upper-D] 41")
            // Checked BEFORE rejecting generic "DT-" mainline names so "Siding-DT-..." loops keep Passing Loop classification.
            if ((tName.IndexOf("doubletrack", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 tName.IndexOf("DT-", StringComparison.OrdinalIgnoreCase) >= 0) &&
                tName.IndexOf("Siding", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            // Mainline [#], DT-, and Passenger Tracks are not Passing Loops
            if (tName.Contains("[#]") ||
                tName.IndexOf("DT-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Main", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("ML", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.StartsWith("[P]", StringComparison.OrdinalIgnoreCase) ||
                tName.IndexOf("Platform", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Pax", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            // Yard Storage, Shunting, Loading, and Inbound/Outbound Tracks are NEVER Passing Loops
            if (IsStorageOrShuntingTrack(track))
            {
                return false;
            }

            var logicTrack = AITraffic.Compat.ModCompatManager.GetLogicTrack(track);
            if (logicTrack != null && logicTrack.ID != null)
            {
                string part = logicTrack.ID.TrackPartOnly ?? string.Empty;
                string signPart = logicTrack.ID.SignIDTrackPart ?? string.Empty;

                if (signPart.EndsWith(DV.Logic.Job.TrackID.LOADING_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    signPart.EndsWith(DV.Logic.Job.TrackID.REGULAR_IN_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    signPart.EndsWith(DV.Logic.Job.TrackID.REGULAR_OUT_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    signPart.EndsWith(DV.Logic.Job.TrackID.PARKING_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    signPart.EndsWith(DV.Logic.Job.TrackID.STORAGE_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.LOADING_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.REGULAR_IN_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.REGULAR_OUT_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.PARKING_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.STORAGE_TYPE, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            // Passing Loop keywords (never blocked by leading [Y] namespace prefix, but strictly excluding storage/loading/transfer suffixes)
            if (tName.StartsWith("[S]", StringComparison.OrdinalIgnoreCase) ||
                tName.IndexOf("_[S]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("_S_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Siding", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Loop", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Bypass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Pass", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (!tName.StartsWith("[L]", StringComparison.OrdinalIgnoreCase) &&
                    !tName.StartsWith("[I]", StringComparison.OrdinalIgnoreCase) &&
                    !tName.StartsWith("[O]", StringComparison.OrdinalIgnoreCase) &&
                    !tName.EndsWith("-L]", StringComparison.OrdinalIgnoreCase) &&
                    !tName.EndsWith("-I]", StringComparison.OrdinalIgnoreCase) &&
                    !tName.EndsWith("-O]", StringComparison.OrdinalIgnoreCase) &&
                    !tName.EndsWith("-C]", StringComparison.OrdinalIgnoreCase) &&
                    !tName.EndsWith("-T]", StringComparison.OrdinalIgnoreCase) &&
                    !tName.EndsWith("-P]", StringComparison.OrdinalIgnoreCase) &&
                    !tName.EndsWith("-S]", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool IsPassingLoopTrack(RailEdge edge)
        {
            if (edge == null || edge.Track == null) return false;
            return edge.IsPassingLoop || IsPassingLoopTrack(edge.Track);
        }

        /// <summary>
        /// Determines whether a track is an intermediate loading, transfer, turntable, caboose,
        /// or service track that through-trains must strictly avoid traversing at all costs,
        /// even when departing from or arriving at a nearby yard ladder.
        /// </summary>
        public static bool IsStrictlyAvoidedThroughTrack(RailTrack track)
        {
            if (track == null) return false;
            string tName = track.name ?? string.Empty;

            // Mainline Through Tracks, open-country Road tracks, Double-Track Corridors/Passing Loops, and Passenger Tracks are never strictly avoided
            if (tName.StartsWith("Road ", StringComparison.OrdinalIgnoreCase) ||
                tName.Contains("[#]") ||
                tName.IndexOf("doubletrack", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("DT-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Main", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("ML", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.StartsWith("[P]", StringComparison.OrdinalIgnoreCase) ||
                tName.IndexOf("Platform", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Pax", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            // Station central running/bypass lines (ending in [--]) are through-tracks, NOT avoided tracks
            if (tName.Contains("[--]") || tName.EndsWith("--", StringComparison.OrdinalIgnoreCase) || tName.EndsWith("--]", StringComparison.OrdinalIgnoreCase) || IsFarmThroughTrack(track) || IsGoodsFactoryThroughTrack(track))
            {
                return false;
            }

            // Passing Loops are valid through-tracks, NOT avoided tracks
            if (IsPassingLoopTrack(track))
            {
                return false;
            }

            // 1. Check game LogicTrack ID classification (strictly Loading, Transfer, Storage, and Parking tracks)
            var logicTrack = AITraffic.Compat.ModCompatManager.GetLogicTrack(track);
            if (logicTrack != null && logicTrack.ID != null)
            {
                string part = logicTrack.ID.TrackPartOnly ?? string.Empty;
                string signPart = logicTrack.ID.SignIDTrackPart ?? string.Empty;
                string display = logicTrack.ID.FullDisplayID ?? string.Empty;

                if (part == DV.Logic.Job.TrackID.MAIN_LINE_TYPE || display.Contains("[#]"))
                    return false;

                if (signPart.EndsWith(DV.Logic.Job.TrackID.LOADING_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    signPart.EndsWith(DV.Logic.Job.TrackID.REGULAR_OUT_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    signPart.EndsWith(DV.Logic.Job.TrackID.REGULAR_IN_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    signPart.EndsWith(DV.Logic.Job.TrackID.STORAGE_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    signPart.EndsWith(DV.Logic.Job.TrackID.PARKING_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.LOADING_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.REGULAR_OUT_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.REGULAR_IN_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.STORAGE_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.PARKING_TYPE, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // 2. Track name keyword heuristics:
            // Strict avoidance applies to Loading ([L] / -L]), Turntable ([T] / -T]), Outbound ([O] / -O]), Inbound ([I] / -I]),
            // Caboose ([C] / -C]), Parking (-P]), and Yard Storage (-S]) tracks which must never be traversed by through-trains.
            if (tName.StartsWith("[L]", StringComparison.OrdinalIgnoreCase) ||
                tName.StartsWith("[T]", StringComparison.OrdinalIgnoreCase) ||
                tName.StartsWith("[O]", StringComparison.OrdinalIgnoreCase) ||
                tName.StartsWith("[I]", StringComparison.OrdinalIgnoreCase) ||
                tName.StartsWith("[C]", StringComparison.OrdinalIgnoreCase) ||
                tName.IndexOf("_[L]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("_[T]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("_[O]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("_[I]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("_[C]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.EndsWith("-L]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-T]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-O]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-I]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-S]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-C]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-P]", StringComparison.OrdinalIgnoreCase) ||
                tName.IndexOf("_L_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Turntable", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            return false;
        }

        public static bool IsStrictlyAvoidedThroughTrack(RailEdge edge)
        {
            if (edge == null || edge.Track == null) return false;
            return edge.IsStrictlyAvoidedThroughTrack || IsStrictlyAvoidedThroughTrack(edge.Track);
        }

        /// <summary>
        /// Determines whether a track is an industrial storage, loading/unloading, caboose,
        /// engine servicing, or transfer track that through-trains must strictly avoid.
        /// </summary>
        public static bool IsIndustrialYardOrStorageTrack(RailTrack track)
        {
            if (track == null) return false;
            string tName = track.name ?? string.Empty;

            // Mainline Through Tracks, open-country Road tracks, Double-Track Corridors/Passing Loops, and Passenger Tracks are exempt
            if (tName.StartsWith("Road ", StringComparison.OrdinalIgnoreCase) ||
                tName.Contains("[#]") ||
                tName.IndexOf("doubletrack", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("DT-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Main", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("ML", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.StartsWith("[P]", StringComparison.OrdinalIgnoreCase) ||
                tName.IndexOf("Platform", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Pax", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            // Station central running/bypass lines (ending in [--]) are Through Tracks, NOT industrial Yard Tracks
            if (tName.Contains("[--]") || tName.EndsWith("--", StringComparison.OrdinalIgnoreCase) || tName.EndsWith("--]", StringComparison.OrdinalIgnoreCase) || IsFarmThroughTrack(track) || IsGoodsFactoryThroughTrack(track))
            {
                return false;
            }

            // Passing Loops are valid through-tracks, NOT industrial dead-end/storage traps
            if (IsPassingLoopTrack(track))
            {
                return false;
            }

            if (IsStorageOrShuntingTrack(track))
            {
                return true;
            }

            // Check game LogicTrack ID classification
            var logicTrack = AITraffic.Compat.ModCompatManager.GetLogicTrack(track);
            if (logicTrack != null && logicTrack.ID != null)
            {
                string part = logicTrack.ID.TrackPartOnly ?? string.Empty;
                string signPart = logicTrack.ID.SignIDTrackPart ?? string.Empty;
                string display = logicTrack.ID.FullDisplayID ?? string.Empty;

                if (part == DV.Logic.Job.TrackID.MAIN_LINE_TYPE || display.Contains("[#]"))
                    return false;

                if (signPart.EndsWith(DV.Logic.Job.TrackID.STORAGE_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    signPart.EndsWith(DV.Logic.Job.TrackID.LOADING_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    signPart.EndsWith(DV.Logic.Job.TrackID.REGULAR_IN_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    signPart.EndsWith(DV.Logic.Job.TrackID.REGULAR_OUT_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    signPart.EndsWith(DV.Logic.Job.TrackID.PARKING_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.STORAGE_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.LOADING_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.REGULAR_IN_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.REGULAR_OUT_TYPE, StringComparison.OrdinalIgnoreCase) ||
                    part.EndsWith(DV.Logic.Job.TrackID.PARKING_TYPE, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // Check cached station yard GONames (O(1))
            if (GetStationYardGONames().Contains(tName))
                return true;

            // CRITICAL INVARIANT [RGR-07]: Classify strictly by track type suffix (-L], -I], -O], -S], -C], -T], -P]), never by leading [Y] namespace prefix.
            if (tName.StartsWith("[L]", StringComparison.OrdinalIgnoreCase) ||
                tName.StartsWith("[C]", StringComparison.OrdinalIgnoreCase) ||
                tName.StartsWith("[I]", StringComparison.OrdinalIgnoreCase) ||
                tName.StartsWith("[O]", StringComparison.OrdinalIgnoreCase) ||
                tName.StartsWith("[E]", StringComparison.OrdinalIgnoreCase) ||
                tName.StartsWith("[B]", StringComparison.OrdinalIgnoreCase) ||
                tName.StartsWith("[T]", StringComparison.OrdinalIgnoreCase) ||
                tName.IndexOf("_[L]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("_[I]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("_[O]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.EndsWith("-L]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-I]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-O]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-S]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-C]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-T]", StringComparison.OrdinalIgnoreCase) ||
                tName.EndsWith("-P]", StringComparison.OrdinalIgnoreCase) ||
                tName.IndexOf("Spur", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Storage", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Stub", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tName.IndexOf("Shunt", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// Determines whether a given <see cref="RailTrack"/> is a Yard Track, Passing Loop, shunting, loading,
        /// storage, or transfer track.
        /// </summary>
        public static bool IsYardOrShuntingTrack(RailTrack track)
        {
            return IsPassingLoopTrack(track) || IsIndustrialYardOrStorageTrack(track) || IsStorageOrShuntingTrack(track);
        }

        /// <summary>
        /// Determines whether an edge is a Yard Track, Passing Loop, shunting, loading, or transfer track.
        /// </summary>
        public static bool IsYardOrShuntingTrack(RailEdge edge)
        {
            if (edge == null || edge.Track == null) return false;
            if (edge.IsYardTrack) return true;
            return IsYardOrShuntingTrack(edge.Track);
        }

        private class SearchNode : IComparable<SearchNode>
        {
            public RailNode Node;
            public RailEdge IncomingEdge;
            public float GScore;
            public float HScore;
            public float FScore;
            public SearchNode Parent;
            public RailEdge EdgeFromParent;
            public byte SwitchBranch;

            public int CompareTo(SearchNode other)
            {
                if (other == null) return 1;
                return FScore.CompareTo(other.FScore);
            }
        }

        /// <summary>
        /// Lightweight binary min-heap priority queue for optimal A* search performance.
        /// </summary>
        private class MinHeap<T> where T : IComparable<T>
        {
            private readonly List<T> _elements = new List<T>();

            public int Count
            {
                get { return _elements.Count; }
            }

            public void Clear()
            {
                _elements.Clear();
            }

            public void Push(T item)
            {
                _elements.Add(item);
                int i = _elements.Count - 1;
                while (i > 0)
                {
                    int parent = (i - 1) / 2;
                    if (_elements[i].CompareTo(_elements[parent]) >= 0) break;
                    Swap(i, parent);
                    i = parent;
                }
            }

            public T Pop()
            {
                if (_elements.Count == 0) throw new InvalidOperationException("Heap is empty");
                T root = _elements[0];
                int last = _elements.Count - 1;
                _elements[0] = _elements[last];
                _elements.RemoveAt(last);

                int i = 0;
                while (true)
                {
                    int left = 2 * i + 1;
                    int right = 2 * i + 2;
                    int smallest = i;

                    if (left < _elements.Count && _elements[left].CompareTo(_elements[smallest]) < 0)
                        smallest = left;

                    if (right < _elements.Count && _elements[right].CompareTo(_elements[smallest]) < 0)
                        smallest = right;

                    if (smallest == i) break;

                    Swap(i, smallest);
                    i = smallest;
                }

                return root;
            }

            private void Swap(int a, int b)
            {
                T temp = _elements[a];
                _elements[a] = _elements[b];
                _elements[b] = temp;
            }
        }
    }
}
