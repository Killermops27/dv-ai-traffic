using System;
using System.Collections.Generic;
using UnityEngine;
using DV.Simulation.Cars;
using DV.InventorySystem;
using AITraffic.Driver;
using AITraffic.Fleet;
using AITraffic.Navigation;
using AITraffic.Compat;
using AITraffic.Core;
using AITraffic.Workers.Paperwork;

namespace AITraffic.Workers
{
    /// <summary>
    /// Coordinates player-employed AI workers, handles dispatch fees, route assignment,
    /// delivery monitoring, and UI notifications.
    /// </summary>
    public class WorkerManager
    {
        private static WorkerManager s_instance;
        public static WorkerManager Instance
        {
            get
            {
                if (s_instance == null)
                {
                    s_instance = new WorkerManager();
                }
                return s_instance;
            }
        }

        public List<HaulTask> ActiveTasks { get; private set; }
        public List<HaulTask> CompletedTasks { get; private set; }

        // On-screen toast notification state
        private string _toastMessage = string.Empty;
        private string _toastHeaderTitle = "[AI Worker Dispatcher]";
        private string _toastActionLabel = string.Empty;
        private Action _toastAction = null;
        private float _toastExpireTime = 0f;
        private const float ToastDuration = 7.0f;
        private GUIStyle _toastBoxStyle;
        private GUIStyle _toastTextStyle;
        private GUIStyle _toastHeaderStyle;
        private bool _toastStylesInitialized = false;

        public WorkerManager()
        {
            s_instance = this;
            ActiveTasks = new List<HaulTask>();
            CompletedTasks = new List<HaulTask>();
        }

        #region Consist & Train Inspection

        /// <summary>
        /// Detects the locomotive the player is currently operating, riding on, or standing nearest to.
        /// </summary>
        public TrainCar GetPlayerSelectedLocomotive()
        {
            // 1. Current car occupied by player
            if (PlayerManager.Car != null)
            {
                if (PlayerManager.Car.IsLoco && TrainSpawner.IsSupportedAILocomotive(PlayerManager.Car))
                {
                    return PlayerManager.Car;
                }

                // If player is on a wagon in a consist, find the locomotive in that trainset
                if (PlayerManager.Car.trainset != null && PlayerManager.Car.trainset.cars != null)
                {
                    for (int i = 0; i < PlayerManager.Car.trainset.cars.Count; i++)
                    {
                        var c = PlayerManager.Car.trainset.cars[i];
                        if (c != null && c.IsLoco && TrainSpawner.IsSupportedAILocomotive(c))
                        {
                            return c;
                        }
                    }
                }
            }

            // 2. Last operated locomotive
            if (PlayerManager.LastLoco != null && TrainSpawner.IsSupportedAILocomotive(PlayerManager.LastLoco))
            {
                return PlayerManager.LastLoco;
            }

            // 3. Proximity search: find nearest locomotive within 60m of player
            Vector3 playerPos = PlayerManager.PlayerTransform != null ? PlayerManager.PlayerTransform.position : Vector3.zero;
            if (playerPos != Vector3.zero && CarSpawner.Instance != null && CarSpawner.Instance.AllCars != null)
            {
                TrainCar nearestLoco = null;
                float nearestDistSq = 60f * 60f;

                var allCars = CarSpawner.Instance.AllCars;
                for (int i = 0; i < allCars.Count; i++)
                {
                    var car = allCars[i];
                    if (car != null && car.IsLoco && TrainSpawner.IsSupportedAILocomotive(car))
                    {
                        float distSq = (car.transform.position - playerPos).sqrMagnitude;
                        if (distSq < nearestDistSq)
                        {
                            nearestDistSq = distSq;
                            nearestLoco = car;
                        }
                    }
                }

                if (nearestLoco != null)
                {
                    return nearestLoco;
                }
            }

            return null;
        }

        /// <summary>
        /// Gathers full consist details, car count, total physical length, and total weight.
        /// </summary>
        public void GetConsistMetrics(TrainCar loco, out List<TrainCar> fullConsist, out float totalLengthMeters, out float totalMassTons)
        {
            fullConsist = new List<TrainCar>();
            totalLengthMeters = 0f;
            totalMassTons = 0f;

            if (loco == null) return;

            if (loco.trainset != null && loco.trainset.cars != null)
            {
                fullConsist.AddRange(loco.trainset.cars);
            }
            else
            {
                fullConsist.Add(loco);
            }

            for (int i = 0; i < fullConsist.Count; i++)
            {
                var car = fullConsist[i];
                if (car == null) continue;

                float carLen = car.InterCouplerDistance > 0f ? car.InterCouplerDistance : 15f;
                totalLengthMeters += carLen;

                float massKg = (car.massController != null && car.massController.TotalMass > 0f) ? car.massController.TotalMass : 40000f;
                totalMassTons += massKg / 1000f;
            }
        }

        /// <summary>
        /// Finds the RailTrack currently occupied by the train's lead bogie.
        /// </summary>
        public RailTrack GetCurrentTrack(TrainCar car)
        {
            if (car == null) return null;
            if (car.FrontBogie != null && car.FrontBogie.track != null) return car.FrontBogie.track;
            if (car.RearBogie != null && car.RearBogie.track != null) return car.RearBogie.track;
            return null;
        }

        // CRITICAL INVARIANT [WRK-02, WRK-13]: "Forward" for AI Workers means pulling the consist out the uncoupled end of the lead locomotive
        // (or away from attached non-traction wagons when leadLoco sits inside a multi-loco Head-End Traction Set including DE6 Slugs).
        public bool IsPullingAlongLocoForward(TrainCar leadLoco)
        {
            if (leadLoco == null) return true;

            bool frontCoupled = leadLoco.frontCoupler != null && leadLoco.frontCoupler.IsCoupled();
            bool rearCoupled = leadLoco.rearCoupler != null && leadLoco.rearCoupler.IsCoupled();

            if (frontCoupled && !rearCoupled)
            {
                return false;
            }
            if (!frontCoupled && rearCoupled)
            {
                return true;
            }

            // Coupled on both ends (e.g. Head-End Traction Set with MU Helpers or mid-train loco): walk topologically out frontCoupler vs rearCoupler
            // to determine which end reaches non-traction wagons (100% immune to sharp curve chords on 3+ unit traction sets).
            if (frontCoupled && rearCoupled)
            {
                bool frontHitsWagon = DoesCouplerChainReachWagon(leadLoco, leadLoco.frontCoupler);
                bool rearHitsWagon = DoesCouplerChainReachWagon(leadLoco, leadLoco.rearCoupler);
                if (frontHitsWagon && !rearHitsWagon) return false;
                if (rearHitsWagon && !frontHitsWagon) return true;
            }

            if (leadLoco.trainset != null && leadLoco.trainset.cars != null && leadLoco.trainset.cars.Count > 1)
            {
                TrainCar otherCar = (leadLoco.trainset.cars[0] == leadLoco)
                    ? leadLoco.trainset.cars[leadLoco.trainset.cars.Count - 1]
                    : leadLoco.trainset.cars[0];
                if (otherCar != null && otherCar != leadLoco)
                {
                    Vector3 awayFromConsist = leadLoco.transform.position - otherCar.transform.position;
                    if (awayFromConsist.sqrMagnitude > 0.01f)
                    {
                        return Vector3.Dot(leadLoco.transform.forward, awayFromConsist) >= 0f;
                    }
                }
            }

            return true;
        }

        private static bool DoesCouplerChainReachWagon(TrainCar leadLoco, Coupler startCoupler)
        {
            if (leadLoco == null || startCoupler == null || !startCoupler.IsCoupled()) return false;
            var visited = new HashSet<TrainCar> { leadLoco };
            Coupler curOut = startCoupler;
            for (int hop = 0; hop < 32 && curOut != null && curOut.IsCoupled(); hop++)
            {
                Coupler nextIn = curOut.GetCoupled();
                if (nextIn == null || nextIn.train == null) break;
                TrainCar nextCar = nextIn.train;
                if (!visited.Add(nextCar)) break;
                if (!AIEngineer.IsHeadEndTractionUnit(nextCar, leadLoco)) return true;
                curOut = (nextIn == nextCar.frontCoupler) ? nextCar.rearCoupler : nextCar.frontCoupler;
            }
            return false;
        }

        public bool GetPullingForwardOnTrack(TrainCar leadLoco, RailTrack track)
        {
            if (leadLoco == null || track == null) return true;

            bool pullAlongLocoForward = IsPullingAlongLocoForward(leadLoco);
            bool locoForwardOnTrack = true;

            if (leadLoco.FrontBogie != null && leadLoco.RearBogie != null &&
                leadLoco.FrontBogie.traveller != null && leadLoco.RearBogie.traveller != null &&
                leadLoco.FrontBogie.track == track && leadLoco.RearBogie.track == track)
            {
                locoForwardOnTrack = (leadLoco.FrontBogie.traveller.Span >= leadLoco.RearBogie.traveller.Span);
            }
            else if (RailGraph.Instance != null)
            {
                if (!RailGraph.Instance.IsInitialized) RailGraph.Instance.Initialize();
                var edge = RailGraph.Instance.GetEdge(track);
                if (edge != null && edge.FromNode != null && edge.ToNode != null)
                {
                    Vector3 edgeDir = (edge.ToNode.Position - edge.FromNode.Position).normalized;
                    locoForwardOnTrack = Vector3.Dot(leadLoco.transform.forward, edgeDir) >= 0f;
                }
            }

            return pullAlongLocoForward ? locoForwardOnTrack : !locoForwardOnTrack;
        }

        // CRITICAL INVARIANT [WRK-02]: Worker trains must strictly search forward (pulling); reversing is only allowed to escape a dead-end spur across the first trailing switch onto a stem track with a valid forward route.
        public RailPath FindWorkerRouteWithSpurEscape(
            Pathfinder pathfinder,
            RailTrack originTrack,
            RailTrack destTrack,
            TrainCar leadLoco,
            PathfinderOptions pathOptions,
            out Junction spurSwitch,
            out RailTrack spurStemTrack,
            out byte spurMainlineBranch)
        {
            spurSwitch = null;
            spurStemTrack = null;
            spurMainlineBranch = 0;

            if (pathfinder == null || originTrack == null || destTrack == null) return null;

            bool forwardOnTrack = GetPullingForwardOnTrack(leadLoco, originTrack);

            // 1. Primary search: strictly in the forward pulling direction
            var forwardPath = pathfinder.FindPath(originTrack, destTrack, forwardOnTrack, pathOptions);
            if (forwardPath != null && forwardPath.IsValid && forwardPath.Tracks != null && forwardPath.Tracks.Count >= 2)
            {
                return forwardPath;
            }

            // 2. Dead-end spur check: only allow backing out if the forward direction from originTrack faces a dead-end buffer stop
            if (RailGraph.Instance == null) return null;
            if (!RailGraph.Instance.IsInitialized) RailGraph.Instance.Initialize();

            var originEdge = RailGraph.Instance.GetEdge(originTrack);
            if (originEdge == null) return null;

            RailNode forwardNode = forwardOnTrack ? originEdge.ToNode : originEdge.FromNode;
            RailNode rearNode = forwardOnTrack ? originEdge.FromNode : originEdge.ToNode;
            if (forwardNode == null || rearNode == null || !forwardNode.IsDeadEnd)
            {
                return null;
            }

            // 3. Locate the first trailing switch behind the dead-end spur where the train can back onto a stem track and pull forward
            // CRITICAL INVARIANT [WRK-06]: Evaluate originTrack's own end junctions first (O(1)); the full-scene
            // FindObjectsOfType<Junction>() scan is only a fallback when neither end junction qualifies.
            Junction RearSwitch = null;
            Junction[] allJunctions = new Junction[] { originTrack.inJunction, originTrack.outJunction };
            for (int pass = 0; pass < 2 && RearSwitch == null; pass++)
            {
                if (pass == 1)
                {
                    allJunctions = UnityEngine.Object.FindObjectsOfType<Junction>();
                    if (allJunctions == null) break;
                }

                for (int i = 0; i < allJunctions.Length; i++)
                {
                    var j = allJunctions[i];
                    if (j == null || j.inBranch == null || j.inBranch.track == null || j.outBranches == null || j.outBranches.Count < 2)
                        continue;

                    bool matchesOutBranch = false;
                    for (int b = 0; b < j.outBranches.Count; b++)
                    {
                        if (j.outBranches[b] != null && j.outBranches[b].track == originTrack)
                        {
                            matchesOutBranch = true;
                            break;
                        }
                    }

                    if (matchesOutBranch)
                    {
                        float distToRear = Vector3.Distance(j.transform.position, rearNode.Position);
                        float distToFwd = Vector3.Distance(j.transform.position, forwardNode.Position);
                        if (distToRear <= distToFwd)
                        {
                            RearSwitch = j;
                            break;
                        }
                    }
                }
            }

            if (RearSwitch == null) return null;

            RailTrack candidateStem = RearSwitch.inBranch.track;
            var stemEdge = RailGraph.Instance.GetEdge(candidateStem);
            if (stemEdge == null || stemEdge.FromNode == null || stemEdge.ToNode == null) return null;

            Trainset reqTs = (leadLoco != null) ? leadLoco.trainset : null;
            if (RailGraph.Instance.IsTrackOccupied(candidateStem, null, reqTs) ||
                SignalRegistry.IsTrackOccupiedByPlayer(candidateStem, reqTs))
            {
                return null;
            }

            // Pulling forward from candidateStem across RearSwitch means heading toward RearSwitch
            float dToNode = Vector3.Distance(stemEdge.ToNode.Position, RearSwitch.transform.position);
            float dFromNode = Vector3.Distance(stemEdge.FromNode.Position, RearSwitch.transform.position);
            bool stemForwardTowardSwitch = (dToNode <= dFromNode);

            PathfinderOptions switchbackOptions = (pathOptions != null) ? pathOptions.Clone() : new PathfinderOptions();
            if (switchbackOptions.ExcludedTracks == null)
            {
                switchbackOptions.ExcludedTracks = new HashSet<RailTrack>();
            }
            switchbackOptions.ExcludedTracks.Add(originTrack);

            var switchbackPath = pathfinder.FindPath(candidateStem, destTrack, stemForwardTowardSwitch, switchbackOptions);
            if (switchbackPath != null && switchbackPath.IsValid && switchbackPath.Tracks != null && switchbackPath.Tracks.Count >= 2)
            {
                Junction verifyJunc;
                byte mainBr = 0;
                if (SignalRegistry.TryGetSwitchBetweenTracks(candidateStem, switchbackPath.Tracks[1], out verifyJunc, out mainBr))
                {
                    spurMainlineBranch = mainBr;
                }
                spurSwitch = RearSwitch;
                spurStemTrack = candidateStem;
                return switchbackPath;
            }

            return null;
        }

        // CRITICAL INVARIANT [WRK-13]: Package 5 Worker Turnaround Planner & Outer-Track Resolver (Run-Around Primary, Bounded Reverse Shove Fallback)
        private bool ResolveConsistOuterTracks(
            TrainCar leadLoco,
            RailTrack fallbackOriginTrack,
            List<TrainCar> consist,
            out RailTrack consistFrontTrack,
            out RailTrack consistRearTrack,
            out bool pullingForwardOnFrontTrack,
            out HashSet<RailTrack> consistOccupiedTracks,
            out float locoSetLength,
            out bool hasAnyWagon,
            out bool canRunAround)
        {
            consistFrontTrack = fallbackOriginTrack;
            consistRearTrack = fallbackOriginTrack;
            pullingForwardOnFrontTrack = GetPullingForwardOnTrack(leadLoco, fallbackOriginTrack);
            consistOccupiedTracks = new HashSet<RailTrack>();
            locoSetLength = 16f;
            hasAnyWagon = false;
            canRunAround = false;

            if (leadLoco == null || fallbackOriginTrack == null) return false;

            if (consist != null)
            {
                for (int i = 0; i < consist.Count; i++)
                {
                    var c = consist[i];
                    if (c == null) continue;
                    if (!AIEngineer.IsHeadEndTractionUnit(c, leadLoco)) hasAnyWagon = true;
                    if (c.FrontBogie != null && c.FrontBogie.track != null) consistOccupiedTracks.Add(c.FrontBogie.track);
                    if (c.RearBogie != null && c.RearBogie.track != null) consistOccupiedTracks.Add(c.RearBogie.track);
                }
            }
            if (consistOccupiedTracks.Count == 0) consistOccupiedTracks.Add(fallbackOriginTrack);

            if (!hasAnyWagon)
            {
                return true;
            }

            var locoSet = new List<TrainCar>();
            var wagonSet = new List<TrainCar>();
            Coupler locoC, wagonC, tailFree;
            TrainCar tailWagon;
            canRunAround = AIEngineer.TryExtractHeadEndTractionSet(leadLoco, locoSet, wagonSet, out locoC, out wagonC, out tailWagon, out tailFree);

            if (canRunAround)
            {
                float lLen = 0f;
                for (int i = 0; i < locoSet.Count; i++)
                {
                    var l = locoSet[i];
                    if (l != null) lLen += (l.InterCouplerDistance > 0f) ? l.InterCouplerDistance : 16f;
                }
                locoSetLength = Mathf.Max(12f, lLen);

                // Resolve consistRearTrack from the OUTER bogie matching tailFree (handles reversed tail wagons)
                if (tailWagon != null)
                {
                    Bogie outerRearBogie = (tailFree != null && tailFree == tailWagon.frontCoupler)
                        ? (tailWagon.FrontBogie ?? tailWagon.RearBogie)
                        : (tailWagon.RearBogie ?? tailWagon.FrontBogie);
                    if (outerRearBogie != null && outerRearBogie.track != null)
                    {
                        consistRearTrack = outerRearBogie.track;
                    }
                }

                // Resolve consistFrontTrack from the OUTERMOST free coupler/bogie of the contiguous MU traction set
                // (handles multi-spline Head-End Traction Sets and single locos pulling out their rear end)
                TrainCar outerFrontUnit = leadLoco;
                Coupler outerFrontFreeCoupler = null;
                for (int i = 0; i < locoSet.Count; i++)
                {
                    var u = locoSet[i];
                    if (u == null) continue;
                    if (u.frontCoupler != null && !u.frontCoupler.IsCoupled())
                    {
                        outerFrontUnit = u;
                        outerFrontFreeCoupler = u.frontCoupler;
                        break;
                    }
                    if (u.rearCoupler != null && !u.rearCoupler.IsCoupled())
                    {
                        outerFrontUnit = u;
                        outerFrontFreeCoupler = u.rearCoupler;
                        break;
                    }
                }
                if (outerFrontUnit != null)
                {
                    Bogie outerFrontBogie = (outerFrontFreeCoupler != null && outerFrontFreeCoupler == outerFrontUnit.rearCoupler)
                        ? (outerFrontUnit.RearBogie ?? outerFrontUnit.FrontBogie)
                        : (outerFrontUnit.FrontBogie ?? outerFrontUnit.RearBogie);
                    if (outerFrontBogie != null && outerFrontBogie.track != null)
                    {
                        consistFrontTrack = outerFrontBogie.track;
                        bool pullAlongUnitForward = (outerFrontFreeCoupler != null)
                            ? (outerFrontFreeCoupler == outerFrontUnit.frontCoupler)
                            : IsPullingAlongLocoForward(leadLoco);
                        bool unitFwdOnTrack = true;
                        if (outerFrontUnit.FrontBogie != null && outerFrontUnit.RearBogie != null
                            && outerFrontUnit.FrontBogie.traveller != null && outerFrontUnit.RearBogie.traveller != null
                            && outerFrontUnit.FrontBogie.track == consistFrontTrack && outerFrontUnit.RearBogie.track == consistFrontTrack)
                        {
                            unitFwdOnTrack = (outerFrontUnit.FrontBogie.traveller.Span >= outerFrontUnit.RearBogie.traveller.Span);
                        }
                        else if (consistFrontTrack.curve != null && consistFrontTrack.curve.length > 0.1f && outerFrontBogie.traveller != null)
                        {
                            float t = Mathf.Clamp01((float)(outerFrontBogie.traveller.Span / (double)consistFrontTrack.curve.length));
                            unitFwdOnTrack = Vector3.Dot(outerFrontUnit.transform.forward, consistFrontTrack.curve.GetTangentAt(t)) >= 0f;
                        }
                        pullingForwardOnFrontTrack = pullAlongUnitForward ? unitFwdOnTrack : !unitFwdOnTrack;
                    }
                }
            }
            return true;
        }

        private static HashSet<Junction> BuildFouledSwitchesForConsist(List<TrainCar> consist, HashSet<RailTrack> consistTracks)
        {
            if (consist == null || consistTracks == null) return null;
            HashSet<Junction> fouled = null;
            var candidateJuncs = new HashSet<Junction>();
            foreach (var trk in consistTracks)
            {
                if (trk == null) continue;
                if (trk.inJunction != null) candidateJuncs.Add(trk.inJunction);
                if (trk.outJunction != null) candidateJuncs.Add(trk.outJunction);
            }
            foreach (var j in candidateJuncs)
            {
                if (AIEngineer.IsConsistFoulingSwitch(consist, j))
                {
                    if (fouled == null) fouled = new HashSet<Junction>();
                    fouled.Add(j);
                }
            }
            return fouled;
        }

        /// <summary>
        /// Fast main-thread topological pre-check for whether a valid forward route could potentially be beaten by a
        /// LightEngineFlip (zero wagons), in-place RunAround, or bounded ReverseShove (Switchback / Shove-to-Loop)
        /// when the rear exit is open and the forward route exceeds the minimum savings threshold.
        /// </summary>
        public bool CanAttemptShorterTurnaround(TrainCar leadLoco, RailTrack originTrack, RailPath forwardPath, bool allowDestinationShove = true)
        {
            if (leadLoco == null || originTrack == null || forwardPath == null || !forwardPath.IsValid || forwardPath.Tracks == null || forwardPath.Tracks.Count < 2)
                return false;

            List<TrainCar> consist;
            float totalLen, totalMass;
            GetConsistMetrics(leadLoco, out consist, out totalLen, out totalMass);

            RailTrack consistFrontTrack, consistRearTrack;
            bool pullingFwdOnFront;
            HashSet<RailTrack> consistTracks;
            float locoSetLen;
            bool hasAnyWagon;
            bool canRunAround;
            if (!ResolveConsistOuterTracks(leadLoco, originTrack, consist,
                out consistFrontTrack, out consistRearTrack, out pullingFwdOnFront,
                out consistTracks, out locoSetLen, out hasAnyWagon, out canRunAround))
            {
                return false;
            }

            if (RailGraph.Instance == null) return false;
            if (!RailGraph.Instance.IsInitialized) RailGraph.Instance.Initialize();

            if (!hasAnyWagon)
            {
                if (allowDestinationShove && forwardPath.TotalDistance > Pathfinder.MinReverseShoveSavingsMeters)
                    return true;
                if (forwardPath.TotalDistance <= Pathfinder.MinLightFlipSavingsMeters)
                    return false;
                var originEdge = RailGraph.Instance.GetEdge(originTrack);
                if (originEdge == null) return false;
                bool forwardOnOrigin = GetPullingForwardOnTrack(leadLoco, originTrack);
                RailNode rearNode = forwardOnOrigin ? originEdge.FromNode : originEdge.ToNode;
                return rearNode != null && !rearNode.IsDeadEnd;
            }

            float minThreshold = canRunAround
                ? Mathf.Min(Pathfinder.MinRunAroundSavingsMeters, Pathfinder.MinReverseShoveSavingsMeters)
                : Pathfinder.MinReverseShoveSavingsMeters;
            if (forwardPath.TotalDistance <= minThreshold)
                return false;

            if (allowDestinationShove && forwardPath.TotalDistance > Pathfinder.MinReverseShoveSavingsMeters)
                return true;

            var frontEdge = RailGraph.Instance.GetEdge(consistFrontTrack);
            var rearEdge = RailGraph.Instance.GetEdge(consistRearTrack);
            if (frontEdge == null || rearEdge == null) return false;

            // Both RunAround and ReverseShove* require a non-dead-end rear exit (frontExitNode is checked by TryFindRunAroundPlan directly).
            if (consistFrontTrack == consistRearTrack)
            {
                RailNode rearExitNode = pullingFwdOnFront ? frontEdge.FromNode : frontEdge.ToNode;
                if (rearExitNode == null || rearExitNode.IsDeadEnd) return false;
            }
            else if (rearEdge.FromNode == null || rearEdge.ToNode == null || (rearEdge.FromNode.IsDeadEnd && rearEdge.ToNode.IsDeadEnd))
            {
                return false;
            }

            return true;
        }

        private bool TryUpgradeForwardPlanWithShorterTurnaround(
            Pathfinder pathfinder,
            RailTrack originTrack,
            RailTrack destTrack,
            TrainCar leadLoco,
            PathfinderOptions opts,
            ref TurnaroundPlan plan,
            bool useSyncTightBudget = false,
            bool allowDestinationShove = true)
        {
            if (pathfinder == null || originTrack == null || destTrack == null || leadLoco == null
                || plan == null || plan.Kind != TurnaroundKind.None || plan.DirectPath == null)
                return false;

            List<TrainCar> consist;
            float totalLen, totalMass;
            GetConsistMetrics(leadLoco, out consist, out totalLen, out totalMass);

            RailTrack consistFrontTrack, consistRearTrack;
            bool pullingFwdOnFront;
            HashSet<RailTrack> consistTracks;
            float locoSetLen;
            bool hasAnyWagon;
            bool canRunAround;
            if (!ResolveConsistOuterTracks(leadLoco, originTrack, consist,
                out consistFrontTrack, out consistRearTrack, out pullingFwdOnFront,
                out consistTracks, out locoSetLen, out hasAnyWagon, out canRunAround))
            {
                return false;
            }

            var evalOpts = (opts != null) ? opts.Clone() : new PathfinderOptions();
            evalOpts.StrictlyAvoidOccupied = true; // [RGR-06]
            evalOpts.AvoidOccupiedTracks = true;
            evalOpts.ConsistLength = Mathf.Max(12f, totalLen);

            if (!hasAnyWagon)
            {
                bool forwardOnOrigin = GetPullingForwardOnTrack(leadLoco, originTrack);
                DestinationReverseShovePlan directLightDs = null;
                if (allowDestinationShove)
                {
                    pathfinder.TryFindDestinationReverseShovePlan(originTrack, forwardOnOrigin, consistTracks, totalLen, destTrack, evalOpts, out directLightDs, useSyncTightBudget ? 4 : 8, plan.DirectPath);
                }
                var flipPath = pathfinder.FindPath(originTrack, destTrack, !forwardOnOrigin, evalOpts);
                bool hasFlipFwd = Pathfinder.IsPathContiguous(flipPath);
                DestinationReverseShovePlan flipDs = null;
                if (allowDestinationShove)
                {
                    DestinationReverseShovePlan candFlipDs;
                    if (pathfinder.TryFindDestinationReverseShovePlan(originTrack, !forwardOnOrigin, consistTracks, totalLen, destTrack, evalOpts, out candFlipDs, useSyncTightBudget ? 4 : 6, hasFlipFwd ? flipPath : null)
                        && Pathfinder.ShouldPreferDestinationReverseShoveOverForward(hasFlipFwd ? flipPath : null, candFlipDs))
                    {
                        flipDs = candFlipDs;
                        flipPath = candFlipDs.ApproachPath;
                    }
                }
                float baseDist = (directLightDs != null && Pathfinder.ShouldPreferDestinationReverseShoveOverForward(plan.DirectPath, directLightDs))
                    ? directLightDs.EffectiveTotalDistance
                    : plan.DirectPath.TotalDistance;
                float flipEval = (flipDs != null) ? flipDs.EffectiveTotalDistance : (Pathfinder.IsPathContiguous(flipPath) ? flipPath.TotalDistance : float.PositiveInfinity);
                if (Pathfinder.IsPathContiguous(flipPath) && baseDist - flipEval >= Pathfinder.MinLightFlipSavingsMeters)
                {
                    plan = new TurnaroundPlan
                    {
                        Kind = TurnaroundKind.LightEngineFlip,
                        OriginTrack = originTrack,
                        PullingForwardOnOrigin = forwardOnOrigin,
                        DirectPath = flipPath,
                        DestinationReverseShove = flipDs
                    };
                    return true;
                }
                if (directLightDs != null && Pathfinder.ShouldPreferDestinationReverseShoveOverForward(plan.DirectPath, directLightDs))
                {
                    plan = new TurnaroundPlan
                    {
                        Kind = TurnaroundKind.None,
                        OriginTrack = originTrack,
                        PullingForwardOnOrigin = forwardOnOrigin,
                        DirectPath = directLightDs.ApproachPath,
                        DestinationReverseShove = directLightDs
                    };
                    return true;
                }
                return false;
            }

            float minSavings = canRunAround
                ? Mathf.Min(Pathfinder.MinRunAroundSavingsMeters, Pathfinder.MinReverseShoveSavingsMeters)
                : Pathfinder.MinReverseShoveSavingsMeters;
            if (plan.DirectPath.TotalDistance <= minSavings)
                return false;

            bool forwardOnOriginWagon = GetPullingForwardOnTrack(leadLoco, originTrack);
            DestinationReverseShovePlan directDestShove = null;
            if (allowDestinationShove)
            {
                DestinationReverseShovePlan candDirectDs;
                if (pathfinder.TryFindDestinationReverseShovePlan(
                    originTrack, forwardOnOriginWagon, consistTracks, totalLen, destTrack, evalOpts, out candDirectDs,
                    useSyncTightBudget ? 4 : 8, plan.DirectPath)
                    && Pathfinder.ShouldPreferDestinationReverseShoveOverForward(plan.DirectPath, candDirectDs))
                {
                    directDestShove = candDirectDs;
                }
            }

            RailPath baselineFwd = (directDestShove != null) ? null : plan.DirectPath;
            float baselineDist = (directDestShove != null) ? directDestShove.EffectiveTotalDistance : plan.DirectPath.TotalDistance;

            HashSet<Junction> fouledSwitches = BuildFouledSwitchesForConsist(consist, consistTracks);
            int maxLoopPairs = useSyncTightBudget ? 2 : 4;
            if (canRunAround)
            {
                RunAroundPlan raPlan;
                RunAroundDiagnostics raDiag;
                DestinationReverseShovePlan raDestShove;
                if (pathfinder.TryFindRunAroundPlanWithDestinationShove(
                    consistFrontTrack, consistRearTrack, pullingFwdOnFront, consistTracks, locoSetLen, totalLen, destTrack, evalOpts,
                    out raPlan, out raDiag, out raDestShove, fouledSwitches, maxLoopPairs, baselineFwd, 0f, allowDestinationShove)
                    && AIEngineer.AreConsistBogiesClearOfRunAroundSwitches(consist, raPlan))
                {
                    float depDist = (raDestShove != null) ? raDestShove.EffectiveTotalDistance : raPlan.DeparturePath.TotalDistance;
                    float loopDist = (raPlan.LoopPath != null) ? raPlan.LoopPath.TotalDistance : 0f;
                    if ((baselineDist - depDist >= Pathfinder.MinRunAroundSavingsMeters) && (depDist + loopDist < baselineDist))
                    {
                        plan = new TurnaroundPlan
                        {
                            Kind = TurnaroundKind.RunAround,
                            OriginTrack = consistFrontTrack,
                            PullingForwardOnOrigin = pullingFwdOnFront,
                            RunAround = raPlan,
                            DestinationReverseShove = raDestShove
                        };
                        return true;
                    }
                }
            }

            int maxShoveEvals = useSyncTightBudget ? 3 : 6;
            int maxShoveToLoop = useSyncTightBudget ? 2 : 3;
            ReverseShovePlan rsPlan;
            if (pathfinder.TryFindReverseShovePlan(
                consistFrontTrack, pullingFwdOnFront, consistTracks, totalLen, locoSetLen, canRunAround, destTrack, evalOpts, out rsPlan,
                maxShoveEvals, maxShoveToLoop, maxLoopPairs, baselineFwd, allowDestinationShove)
                && Pathfinder.ShouldPreferReverseShoveOverForward(baselineFwd, rsPlan))
            {
                float baseDist = (rsPlan.DepartureDestinationShove != null) ? rsPlan.DepartureDestinationShove.EffectiveTotalDistance : rsPlan.ForwardDeparturePath.TotalDistance;
                float overhead = Mathf.Max(0f, rsPlan.ShoveDistance);
                if (rsPlan.EndsInRunAround && rsPlan.PostShoveRunAround != null && rsPlan.PostShoveRunAround.LoopPath != null)
                {
                    overhead += Mathf.Max(0f, rsPlan.PostShoveRunAround.LoopPath.TotalDistance);
                }
                if (baselineDist - (baseDist + overhead) >= Pathfinder.MinReverseShoveSavingsMeters)
                {
                    plan = new TurnaroundPlan
                    {
                        Kind = rsPlan.EndsInRunAround ? TurnaroundKind.ReverseShoveToLoop : TurnaroundKind.ReverseShoveSwitchback,
                        OriginTrack = consistFrontTrack,
                        PullingForwardOnOrigin = pullingFwdOnFront,
                        ReverseShove = rsPlan,
                        DestinationReverseShove = rsPlan.DepartureDestinationShove
                    };
                    return true;
                }
            }

            if (directDestShove != null)
            {
                plan = new TurnaroundPlan
                {
                    Kind = TurnaroundKind.None,
                    OriginTrack = originTrack,
                    PullingForwardOnOrigin = forwardOnOriginWagon,
                    DirectPath = directDestShove.ApproachPath,
                    DestinationReverseShove = directDestShove
                };
                return true;
            }

            return false;
        }

        public bool FindWorkerRouteWithTurnaround(
            Pathfinder pathfinder,
            RailTrack originTrack,
            RailTrack destTrack,
            TrainCar leadLoco,
            PathfinderOptions pathOptions,
            out TurnaroundPlan plan,
            bool allowFullTurnaroundSearch = true,
            bool skipDirectAndSpur = false,
            bool useSyncTightBudget = false,
            bool allowDestinationShove = true)
        {
            plan = null;
            if (pathfinder == null || originTrack == null || destTrack == null || leadLoco == null)
                return false;

            List<TrainCar> consist;
            float totalLen;
            float totalMass;
            GetConsistMetrics(leadLoco, out consist, out totalLen, out totalMass);

            RailTrack consistFrontTrack, consistRearTrack;
            bool pullingFwdOnFront;
            HashSet<RailTrack> consistTracks;
            float locoSetLen;
            bool hasAnyWagon;
            bool canRunAround;
            ResolveConsistOuterTracks(leadLoco, originTrack, consist,
                out consistFrontTrack, out consistRearTrack, out pullingFwdOnFront,
                out consistTracks, out locoSetLen, out hasAnyWagon, out canRunAround);

            var opts = (pathOptions != null) ? pathOptions.Clone() : new PathfinderOptions();
            opts.StrictlyAvoidOccupied = true; // [RGR-06]
            opts.AvoidOccupiedTracks = true;
            opts.ConsistLength = Mathf.Max(12f, totalLen);

            bool forwardOnOrigin = GetPullingForwardOnTrack(leadLoco, originTrack);

            if (!skipDirectAndSpur)
            {
                // 1. Direct pulling-forward search; upgrade to RunAround / LightEngineFlip when shorter if full search allowed
                var directPath = pathfinder.FindPath(originTrack, destTrack, forwardOnOrigin, opts);
                if (directPath != null && directPath.IsValid && directPath.Tracks != null && directPath.Tracks.Count >= 2)
                {
                    plan = new TurnaroundPlan
                    {
                        Kind = TurnaroundKind.None,
                        OriginTrack = originTrack,
                        PullingForwardOnOrigin = forwardOnOrigin,
                        DirectPath = directPath
                    };
                    if (allowFullTurnaroundSearch)
                    {
                        TryUpgradeForwardPlanWithShorterTurnaround(pathfinder, originTrack, destTrack, leadLoco, opts, ref plan, useSyncTightBudget, allowDestinationShove);
                    }
                    return true;
                }

                // 2. Light-engine / MU-only consist (zero wagons): flip direction or Destination Reverse Shove
                if (!hasAnyWagon)
                {
                    DestinationReverseShovePlan directLightDs = null;
                    if (allowDestinationShove)
                    {
                        pathfinder.TryFindDestinationReverseShovePlan(originTrack, forwardOnOrigin, consistTracks, totalLen, destTrack, opts, out directLightDs, useSyncTightBudget ? 4 : 8, null);
                    }
                    var flipPath = pathfinder.FindPath(originTrack, destTrack, !forwardOnOrigin, opts);
                    bool hasFlipFwd = Pathfinder.IsPathContiguous(flipPath);
                    DestinationReverseShovePlan flipDs = null;
                    if (allowDestinationShove)
                    {
                        DestinationReverseShovePlan candFlipDs;
                        if (pathfinder.TryFindDestinationReverseShovePlan(originTrack, !forwardOnOrigin, consistTracks, totalLen, destTrack, opts, out candFlipDs, useSyncTightBudget ? 4 : 6, hasFlipFwd ? flipPath : null)
                            && Pathfinder.ShouldPreferDestinationReverseShoveOverForward(hasFlipFwd ? flipPath : null, candFlipDs))
                        {
                            flipDs = candFlipDs;
                            flipPath = candFlipDs.ApproachPath;
                        }
                    }
                    if (directLightDs != null)
                    {
                        float flipEval = (flipDs != null) ? flipDs.EffectiveTotalDistance : (Pathfinder.IsPathContiguous(flipPath) ? flipPath.TotalDistance : float.PositiveInfinity);
                        if (Pathfinder.IsPathContiguous(flipPath) && directLightDs.EffectiveTotalDistance - flipEval >= Pathfinder.MinLightFlipSavingsMeters)
                        {
                            plan = new TurnaroundPlan { Kind = TurnaroundKind.LightEngineFlip, OriginTrack = originTrack, PullingForwardOnOrigin = forwardOnOrigin, DirectPath = flipPath, DestinationReverseShove = flipDs };
                            return true;
                        }
                        plan = new TurnaroundPlan { Kind = TurnaroundKind.None, OriginTrack = originTrack, PullingForwardOnOrigin = forwardOnOrigin, DirectPath = directLightDs.ApproachPath, DestinationReverseShove = directLightDs };
                        return true;
                    }
                    if (Pathfinder.IsPathContiguous(flipPath) && flipPath.Tracks != null && flipPath.Tracks.Count >= 2)
                    {
                        plan = new TurnaroundPlan
                        {
                            Kind = TurnaroundKind.LightEngineFlip,
                            OriginTrack = originTrack,
                            PullingForwardOnOrigin = forwardOnOrigin,
                            DirectPath = flipPath,
                            DestinationReverseShove = flipDs
                        };
                        return true;
                    }
                    return false;
                }

                // 3. Fast dead-end spur 1-switch escape ([WRK-02]) when stem has full room for consist + 22m
                Junction spurSwitch;
                RailTrack spurStem;
                bool spurStemForward;
                if (TryResolveWorkerSpurEscape(originTrack, forwardOnOrigin, leadLoco, out spurSwitch, out spurStem, out spurStemForward)
                    && spurStem != null && spurStem.curve != null && spurStem.curve.length >= totalLen + 22f)
                {
                    var sbOpts = opts.Clone();
                    if (sbOpts.ExcludedTracks == null) sbOpts.ExcludedTracks = new HashSet<RailTrack>();
                    sbOpts.ExcludedTracks.Add(originTrack);
                    var spurPath = pathfinder.FindPath(spurStem, destTrack, spurStemForward, sbOpts);
                    if (spurPath != null && spurPath.IsValid && spurPath.Tracks != null && spurPath.Tracks.Count >= 2)
                    {
                        Junction vJunc;
                        byte mainBr = 0;
                        if (SignalRegistry.TryGetSwitchBetweenTracks(spurStem, spurPath.Tracks[1], out vJunc, out mainBr))
                        {
                            plan = new TurnaroundPlan
                            {
                                Kind = TurnaroundKind.SpurEscape,
                                OriginTrack = originTrack,
                                PullingForwardOnOrigin = forwardOnOrigin,
                                DirectPath = spurPath,
                                SpurSwitch = spurSwitch,
                                SpurStemTrack = spurStem,
                                SpurMainlineBranch = mainBr
                            };
                            return true;
                        }
                    }
                }
            }

            if (!allowFullTurnaroundSearch || !hasAnyWagon) return false;

            HashSet<Junction> fouledSwitches = BuildFouledSwitchesForConsist(consist, consistTracks);
            int maxLoopPairs = useSyncTightBudget ? 2 : 4;
            int maxShoveEvals = useSyncTightBudget ? 3 : 6;
            int maxShoveToLoop = useSyncTightBudget ? 2 : 3;

            DestinationReverseShovePlan directDestShoveFallback = null;
            if (allowDestinationShove)
            {
                pathfinder.TryFindDestinationReverseShovePlan(originTrack, forwardOnOrigin, consistTracks, totalLen, destTrack, opts, out directDestShoveFallback, useSyncTightBudget ? 4 : 8, null);
            }
            float syncBaselineDist = (directDestShoveFallback != null) ? directDestShoveFallback.EffectiveTotalDistance : float.PositiveInfinity;

            // 4. Primary Choice: Locomotive Run-Around via Clear Parallel Loop (with optional Destination Reverse Shove)
            if (canRunAround)
            {
                RunAroundPlan raPlan;
                RunAroundDiagnostics raDiag;
                DestinationReverseShovePlan raDestShove;
                if (pathfinder.TryFindRunAroundPlanWithDestinationShove(
                    consistFrontTrack, consistRearTrack, pullingFwdOnFront, consistTracks, locoSetLen, totalLen, destTrack, opts,
                    out raPlan, out raDiag, out raDestShove, fouledSwitches, maxLoopPairs, null, 0f, allowDestinationShove))
                {
                    float depDist = (raDestShove != null) ? raDestShove.EffectiveTotalDistance : raPlan.DeparturePath.TotalDistance;
                    float loopDist = (raPlan.LoopPath != null) ? raPlan.LoopPath.TotalDistance : 0f;
                    bool beatsFallback = float.IsInfinity(syncBaselineDist)
                        || ((syncBaselineDist - depDist >= Pathfinder.MinRunAroundSavingsMeters) && (depDist + loopDist < syncBaselineDist));
                    if (beatsFallback && AIEngineer.AreConsistBogiesClearOfRunAroundSwitches(consist, raPlan))
                    {
                        plan = new TurnaroundPlan
                        {
                            Kind = TurnaroundKind.RunAround,
                            OriginTrack = consistFrontTrack,
                            PullingForwardOnOrigin = pullingFwdOnFront,
                            RunAround = raPlan,
                            DestinationReverseShove = raDestShove
                        };
                        return true;
                    }
                }
            }

            // 5. Fallback Choice: Bounded On-Sight Shunting Reverse Shove (<= 1,200m / <= 8 tracks)
            ReverseShovePlan rsPlan;
            if (pathfinder.TryFindReverseShovePlan(
                consistFrontTrack, pullingFwdOnFront, consistTracks, totalLen, locoSetLen, canRunAround, destTrack, opts, out rsPlan,
                maxShoveEvals, maxShoveToLoop, maxLoopPairs, null, allowDestinationShove))
            {
                float baseDist = (rsPlan.DepartureDestinationShove != null) ? rsPlan.DepartureDestinationShove.EffectiveTotalDistance : rsPlan.ForwardDeparturePath.TotalDistance;
                float overhead = Mathf.Max(0f, rsPlan.ShoveDistance);
                if (rsPlan.EndsInRunAround && rsPlan.PostShoveRunAround != null && rsPlan.PostShoveRunAround.LoopPath != null)
                {
                    overhead += Mathf.Max(0f, rsPlan.PostShoveRunAround.LoopPath.TotalDistance);
                }
                if (float.IsInfinity(syncBaselineDist) || (syncBaselineDist - (baseDist + overhead) >= Pathfinder.MinReverseShoveSavingsMeters))
                {
                    plan = new TurnaroundPlan
                    {
                        Kind = rsPlan.EndsInRunAround ? TurnaroundKind.ReverseShoveToLoop : TurnaroundKind.ReverseShoveSwitchback,
                        OriginTrack = consistFrontTrack,
                        PullingForwardOnOrigin = pullingFwdOnFront,
                        ReverseShove = rsPlan,
                        DestinationReverseShove = rsPlan.DepartureDestinationShove
                    };
                    return true;
                }
            }

            if (directDestShoveFallback != null)
            {
                plan = new TurnaroundPlan
                {
                    Kind = TurnaroundKind.None,
                    OriginTrack = originTrack,
                    PullingForwardOnOrigin = forwardOnOrigin,
                    DirectPath = directDestShoveFallback.ApproachPath,
                    DestinationReverseShove = directDestShoveFallback
                };
                return true;
            }

            return false;
        }

        private static bool IsTrackOccupiedForTurnaroundValidation(RailTrack track, TrainCar leadLoco, HashSet<RailTrack> disallowSelfTracks = null, HashSet<RailTrack> allowedTransientReserved = null)
        {
            if (track == null) return true;
            if (disallowSelfTracks != null && disallowSelfTracks.Contains(track)) return true;
            Trainset reqTs = (leadLoco != null) ? leadLoco.trainset : null;
            if (RailGraph.Instance != null && RailGraph.Instance.IsInitialized)
            {
                if (RailGraph.Instance.IsTrackOccupied(track, null, reqTs)) return true;
                if (RailGraph.Instance.IsTrackReservedByOther(track, leadLoco))
                {
                    if (allowedTransientReserved == null || !allowedTransientReserved.Contains(track))
                        return true;
                }
            }
            return false;
        }

        private static bool IsTurnaroundSubPathClear(RailPath subPath, TrainCar leadLoco, HashSet<RailTrack> disallowSelfTracks = null, bool allowTransientReservedOnly = false)
        {
            if (subPath == null || !subPath.IsValid || subPath.Tracks == null || subPath.Tracks.Count < 2) return false;
            HashSet<RailTrack> transientRes = null;
            if (allowTransientReservedOnly && RailGraph.Instance != null && RailGraph.Instance.IsInitialized)
            {
                HashSet<RailTrack> transientOcc;
                Trainset reqTs = (leadLoco != null) ? leadLoco.trainset : null;
                RailGraph.BuildTransientMovingAISnapshots(reqTs, leadLoco, null, out transientOcc, out transientRes);
            }
            for (int i = 0; i < subPath.Tracks.Count; i++)
            {
                if (IsTrackOccupiedForTurnaroundValidation(subPath.Tracks[i], leadLoco, disallowSelfTracks, transientRes))
                    return false;
            }
            return true;
        }

        // CRITICAL INVARIANT [RGR-13]: Validate cached cross-valley departure paths with exact [RGR-06]/[RGR-12]/[RGR-13]
        // parity so healthy transient AI traffic on single track, station throats, or same-direction right-hand double track
        // does not falsely invalidate Comms Radio precomputed plans, while permanent/tainted obstacles still invalidate immediately.
        private static bool IsDeparturePathClearForDispatch(RailPath depPath, TrainCar leadLoco)
        {
            if (depPath == null || !depPath.IsValid || depPath.Tracks == null || depPath.Tracks.Count < 2)
                return false;
            if (RailGraph.Instance == null || !RailGraph.Instance.IsInitialized)
                return true;

            Trainset reqTs = (leadLoco != null) ? leadLoco.trainset : null;
            HashSet<RailTrack> occupiedSnapshot = RailGraph.BuildOccupiedTracksSnapshot(reqTs);
            Dictionary<RailTrack, int> sameDirOcc;
            Dictionary<RailTrack, int> sameDirRes;
            RailGraph.BuildSameDirectionMovingAISnapshots(reqTs, leadLoco, out sameDirOcc, out sameDirRes);
            HashSet<RailTrack> transientOcc;
            HashSet<RailTrack> transientRes;
            RailGraph.BuildTransientMovingAISnapshots(reqTs, leadLoco, null, out transientOcc, out transientRes);

            bool hasEdgesAndNodes = (depPath.Edges != null && depPath.Nodes != null &&
                                     depPath.Edges.Count == depPath.Tracks.Count &&
                                     depPath.Nodes.Count == depPath.Edges.Count + 1);
            RailEdge initialEdge = (hasEdgesAndNodes && depPath.Edges.Count > 0) ? depPath.Edges[0] : null;
            RailEdge destEdge = (hasEdgesAndNodes && depPath.Edges.Count > 0) ? depPath.Edges[depPath.Edges.Count - 1] : null;

            for (int i = 1; i < depPath.Tracks.Count - 1; i++)
            {
                RailTrack trk = depPath.Tracks[i];
                if (trk == null) return false;

                RailEdge edge = hasEdgesAndNodes ? depPath.Edges[i] : RailGraph.Instance.GetEdge(trk);
                bool isRightHandFollow = false;
                int traversalDirSign = 0;
                if (edge != null && hasEdgesAndNodes)
                {
                    bool fwd = edge.IsForward(depPath.Nodes[i], depPath.Nodes[i + 1]);
                    isRightHandFollow = edge.IsDoubleTrackMainline && edge.ParallelEdge != null &&
                                        !edge.IsIndustrialYardOrStorageTrack && edge.IsRightHandInDirection(fwd);
                    traversalDirSign = fwd ? 1 : -1;
                }
                bool isTransientZone = (edge != null && Pathfinder.IsTransientAIPassThroughZone(edge, initialEdge, destEdge));

                if (occupiedSnapshot.Contains(trk))
                {
                    int occDir;
                    bool allowSameDir = isRightHandFollow && sameDirOcc != null &&
                                        sameDirOcc.TryGetValue(trk, out occDir) && occDir == traversalDirSign;
                    bool allowTransient = isTransientZone && transientOcc != null && transientOcc.Contains(trk);
                    if (!allowSameDir && !allowTransient)
                        return false;
                }

                if (RailGraph.Instance.IsTrackReservedByOther(trk, leadLoco))
                {
                    int resDir;
                    bool allowSameDirRes = isRightHandFollow && sameDirRes != null &&
                                           sameDirRes.TryGetValue(trk, out resDir) && resDir == traversalDirSign;
                    bool allowTransientRes = isTransientZone && transientRes != null && transientRes.Contains(trk);
                    if (!allowSameDirRes && !allowTransientRes)
                        return false;
                }
            }

            return true;
        }

        // CRITICAL INVARIANT [WRK-02, RGR-06, WRK-13]: Validate cached Comms Radio turnaround plans against live consist,
        // heading, origin track, capability parity, 100% zero occupancy across all local maneuver tracks, and [RGR-13] departure parity.
        private bool IsPrecomputedTurnaroundPlanValid(
            TurnaroundPlan plan,
            TrainCar leadLoco,
            RailTrack originTrack,
            RailTrack destTrack,
            List<TrainCar> consist,
            float totalLength)
        {
            if (plan == null || leadLoco == null || originTrack == null || destTrack == null)
                return false;

            RailPath effPath = plan.EffectiveDeparturePath;
            if (effPath == null || !effPath.IsValid || effPath.Tracks == null || effPath.Tracks.Count < 2)
                return false;
            if (plan.DestinationReverseShove != null)
            {
                var ds = plan.DestinationReverseShove;
                if (ds.DestTrack != destTrack || ds.PullPastSwitch == null || ds.PullPastStemTrack == null || ds.DestEntrySwitch == null)
                    return false;
                if (!Pathfinder.IsPathContiguous(ds.ApproachPath) || !Pathfinder.IsPathContiguous(ds.ShovePath))
                    return false;
                if (ds.ShovePath.Tracks[ds.ShovePath.Tracks.Count - 1] != destTrack)
                    return false;
                if (destTrack.curve == null || destTrack.curve.length < Mathf.Max(26f, totalLength + Pathfinder.MinDestShoveTrackClearanceMarginMeters))
                    return false;
                RailTrack expectedApproachEnd = ds.ApproachPath.Tracks[ds.ApproachPath.Tracks.Count - 1];
                if (effPath.Tracks[effPath.Tracks.Count - 1] != expectedApproachEnd)
                    return false;
                if (IsTrackOccupiedForTurnaroundValidation(destTrack, leadLoco))
                    return false;
                if (!IsTurnaroundSubPathClear(ds.ShovePath, leadLoco, allowTransientReservedOnly: true))
                    return false;
            }
            else if (effPath.Tracks[effPath.Tracks.Count - 1] != destTrack)
            {
                return false;
            }

            RailTrack consistFrontTrack, consistRearTrack;
            bool pullingFwdOnFront;
            HashSet<RailTrack> consistTracks;
            float locoSetLen;
            bool hasAnyWagon;
            bool canRunAround;
            if (!ResolveConsistOuterTracks(leadLoco, originTrack, consist,
                out consistFrontTrack, out consistRearTrack, out pullingFwdOnFront,
                out consistTracks, out locoSetLen, out hasAnyWagon, out canRunAround))
            {
                return false;
            }

            bool forwardOnOrigin = GetPullingForwardOnTrack(leadLoco, originTrack);

            switch (plan.Kind)
            {
                case TurnaroundKind.None:
                {
                    if (effPath.Tracks[0] != originTrack) return false;
                    if (plan.OriginTrack != null && (plan.OriginTrack != originTrack || plan.PullingForwardOnOrigin != forwardOnOrigin))
                        return false;
                    return IsDeparturePathClearForDispatch(effPath, leadLoco);
                }

                case TurnaroundKind.LightEngineFlip:
                {
                    if (hasAnyWagon) return false;
                    if (effPath.Tracks[0] != originTrack) return false;
                    if (plan.OriginTrack != null && (plan.OriginTrack != originTrack || plan.PullingForwardOnOrigin != forwardOnOrigin))
                        return false;
                    return IsDeparturePathClearForDispatch(effPath, leadLoco);
                }

                case TurnaroundKind.SpurEscape:
                {
                    if (plan.SpurSwitch == null || plan.SpurStemTrack == null || plan.SpurStemTrack.curve == null) return false;
                    if (plan.SpurStemTrack.curve.length < totalLength + 22f) return false;
                    if (effPath.Tracks[0] != plan.SpurStemTrack) return false;
                    if (plan.OriginTrack != null && (plan.OriginTrack != originTrack || plan.PullingForwardOnOrigin != forwardOnOrigin))
                        return false;
                    if (IsTrackOccupiedForTurnaroundValidation(plan.SpurStemTrack, leadLoco)) return false;
                    return IsDeparturePathClearForDispatch(effPath, leadLoco);
                }

                case TurnaroundKind.RunAround:
                {
                    if (!hasAnyWagon || !canRunAround || plan.RunAround == null) return false;
                    var ra = plan.RunAround;
                    if (ra.ConsistOccupiedTracks == null || !ra.ConsistOccupiedTracks.Contains(originTrack)) return false;
                    if (ra.ConsistFrontTrack != consistFrontTrack || ra.ConsistRearTrack != consistRearTrack) return false;
                    if (plan.OriginTrack != null && (plan.OriginTrack != consistFrontTrack || plan.PullingForwardOnOrigin != pullingFwdOnFront))
                        return false;
                    if (!AIEngineer.AreConsistBogiesClearOfRunAroundSwitches(consist, ra)) return false;
                    if (!IsTurnaroundSubPathClear(ra.AdvancePath, leadLoco, allowTransientReservedOnly: true)) return false;
                    if (!IsTurnaroundSubPathClear(ra.LoopPath, leadLoco, consistTracks, allowTransientReservedOnly: false)) return false;
                    if (!IsTurnaroundSubPathClear(ra.SwitchBackPath, leadLoco, allowTransientReservedOnly: true)) return false;
                    return IsDeparturePathClearForDispatch(effPath, leadLoco);
                }

                case TurnaroundKind.ReverseShoveSwitchback:
                case TurnaroundKind.ReverseShoveToLoop:
                {
                    if (!hasAnyWagon || plan.ReverseShove == null) return false;
                    var rs = plan.ReverseShove;
                    if (rs.ShovePath == null || rs.ShovePath.Tracks == null || rs.ShovePath.Tracks.Count < 2) return false;
                    if (rs.ShovePath.Tracks[0] != consistFrontTrack || !rs.ShovePath.Tracks.Contains(originTrack)) return false;
                    if (plan.OriginTrack != null && (plan.OriginTrack != consistFrontTrack || plan.PullingForwardOnOrigin != pullingFwdOnFront))
                        return false;
                    if (!IsTurnaroundSubPathClear(rs.ShovePath, leadLoco, allowTransientReservedOnly: true)) return false;
                    if (plan.Kind == TurnaroundKind.ReverseShoveToLoop)
                    {
                        if (!canRunAround || rs.PostShoveRunAround == null || rs.TurnaroundStemTrack == null || rs.TurnaroundStemTrack.curve == null)
                            return false;
                        if (rs.TurnaroundStemTrack.curve.length < Mathf.Max(55f, totalLength + 50f))
                            return false;
                        if (!IsTurnaroundSubPathClear(rs.PostShoveRunAround.AdvancePath, leadLoco, allowTransientReservedOnly: true)) return false;
                        if (!IsTurnaroundSubPathClear(rs.PostShoveRunAround.LoopPath, leadLoco, allowTransientReservedOnly: false)) return false;
                        if (!IsTurnaroundSubPathClear(rs.PostShoveRunAround.SwitchBackPath, leadLoco, allowTransientReservedOnly: true)) return false;
                    }
                    else
                    {
                        int stemIdx = (rs.TurnaroundStemTrack != null) ? rs.ShovePath.Tracks.IndexOf(rs.TurnaroundStemTrack) : -1;
                        if (stemIdx < 0 || rs.ShovePath.Edges == null) return false;
                        float tailRoom = 0f;
                        for (int e = stemIdx; e < rs.ShovePath.Edges.Count; e++)
                        {
                            if (rs.ShovePath.Edges[e] != null) tailRoom += rs.ShovePath.Edges[e].Length;
                        }
                        if (tailRoom < Mathf.Max(26f, totalLength + 24f)) return false;
                    }
                    return IsDeparturePathClearForDispatch(effPath, leadLoco);
                }
            }
            return false;
        }

        public System.Threading.Tasks.Task<TurnaroundPlan> BeginAsyncWorkerTurnaroundSearch(
            TrainCar leadLoco,
            RailTrack originTrack,
            RailTrack destTrack,
            PathfinderOptions baseOptions,
            bool allowOriginRunAround = true,
            RailPath existingForwardPath = null,
            bool allowDestinationShove = true)
        {
            if (leadLoco == null || originTrack == null || destTrack == null)
                return System.Threading.Tasks.Task.FromResult<TurnaroundPlan>(null);

            List<TrainCar> consist;
            float totalLen;
            float totalMass;
            GetConsistMetrics(leadLoco, out consist, out totalLen, out totalMass);

            RailTrack consistFrontTrack, consistRearTrack;
            bool pullingFwdOnFront;
            HashSet<RailTrack> consistTracks;
            float locoSetLen;
            bool hasAnyWagon;
            bool canRunAround;
            ResolveConsistOuterTracks(leadLoco, originTrack, consist,
                out consistFrontTrack, out consistRearTrack, out pullingFwdOnFront,
                out consistTracks, out locoSetLen, out hasAnyWagon, out canRunAround);

            HashSet<Junction> fouledSwitches = BuildFouledSwitchesForConsist(consist, consistTracks);
            bool forwardOnOrigin = GetPullingForwardOnTrack(leadLoco, originTrack);
            return Pathfinder.FindWorkerTurnaroundAsync(
                consistFrontTrack,
                consistRearTrack,
                pullingFwdOnFront,
                consistTracks,
                totalLen,
                locoSetLen,
                hasAnyWagon,
                canRunAround,
                destTrack,
                baseOptions,
                fouledSwitches,
                allowOriginRunAround,
                existingForwardPath,
                originTrack,
                forwardOnOrigin,
                allowDestinationShove);
        }

        public static string GetTurnaroundPreviewLabel(TurnaroundPlan plan)
        {
            if (plan == null) return string.Empty;
            string originLabel = string.Empty;
            switch (plan.Kind)
            {
                case TurnaroundKind.LightEngineFlip: originLabel = "LIGHT FLIP"; break;
                case TurnaroundKind.SpurEscape: originLabel = "SPUR ESCAPE"; break;
                case TurnaroundKind.RunAround: originLabel = "RUN-AROUND"; break;
                case TurnaroundKind.ReverseShoveSwitchback: originLabel = "REV SHOVE <=15"; break;
                case TurnaroundKind.ReverseShoveToLoop: originLabel = "SHOVE -> LOOP"; break;
            }
            if (plan.DestinationReverseShove != null)
            {
                return string.IsNullOrEmpty(originLabel) ? "DEST SHOVE" : (originLabel + " + D.SHOVE");
            }
            return originLabel;
        }

        private static bool ApplyTurnaroundPlanToEngineer(AIEngineer engineer, TurnaroundPlan plan, float pullingReverser)
        {
            if (engineer == null) return false;
            engineer.SetDestinationReverseShovePlan(plan != null ? plan.DestinationReverseShove : null);
            if (plan == null || plan.Kind == TurnaroundKind.None)
            {
                engineer.SetLockedPullingReverser(pullingReverser);
                return true;
            }
            switch (plan.Kind)
            {
                case TurnaroundKind.LightEngineFlip:
                    engineer.SetLockedPullingReverser(-pullingReverser);
                    return true;
                case TurnaroundKind.SpurEscape:
                    if (plan.SpurSwitch != null && plan.SpurStemTrack != null)
                    {
                        engineer.InitiateSpurEscape(plan.SpurSwitch, plan.SpurStemTrack, plan.SpurMainlineBranch, pullingReverser);
                        return true;
                    }
                    engineer.SetLockedPullingReverser(pullingReverser);
                    return true;
                case TurnaroundKind.RunAround:
                    return engineer.InitiateRunAround(plan.RunAround, pullingReverser);
                case TurnaroundKind.ReverseShoveSwitchback:
                case TurnaroundKind.ReverseShoveToLoop:
                    engineer.InitiateReverseShove(plan.ReverseShove, pullingReverser);
                    return true;
                default:
                    engineer.SetLockedPullingReverser(pullingReverser);
                    return true;
            }
        }

        public void SyncConsistAfterRunAround(AIEngineer engineer, List<TrainCar> updatedConsist)
        {
            if (engineer == null) return;
            if (ActiveTasks != null)
            {
                for (int i = 0; i < ActiveTasks.Count; i++)
                {
                    var task = ActiveTasks[i];
                    if (task != null && (task.Engineer == engineer || task.LeadLocomotive == engineer.TrainCar))
                    {
                        task.UpdateConsistList(updatedConsist);
                        if (Main.Settings != null && Main.Settings.AIDamageImmunity && updatedConsist != null)
                        {
                            for (int c = 0; c < updatedConsist.Count; c++)
                            {
                                if (updatedConsist[c] != null) TrainSpawner.ApplyAIDamageImmunity(updatedConsist[c], true);
                            }
                        }
                        return;
                    }
                }
            }

            // CRITICAL INVARIANT [WRK-16]: keep StandaloneRunAroundSession.Consist synchronized after recoupling so teardown releases every car.
            for (int i = 0; i < _standaloneRunAroundSessions.Count; i++)
            {
                var session = _standaloneRunAroundSessions[i];
                if (session != null && (session.Engineer == engineer || session.LeadLocomotive == engineer.TrainCar))
                {
                    if (updatedConsist != null)
                    {
                        session.Consist = new List<TrainCar>(updatedConsist);
                        if (Main.Settings != null && Main.Settings.AIDamageImmunity)
                        {
                            for (int c = 0; c < updatedConsist.Count; c++)
                            {
                                if (updatedConsist[c] != null) TrainSpawner.ApplyAIDamageImmunity(updatedConsist[c], true);
                            }
                        }
                    }
                    return;
                }
            }
        }

        /// <summary>
        /// Identifies the closest StationController to the given position.
        /// </summary>
        public StationController GetNearestStation(Vector3 position)
        {
            if (StationController.allStations == null || StationController.allStations.Count == 0)
                return null;

            StationController nearest = null;
            float bestDistSq = float.MaxValue;

            for (int i = 0; i < StationController.allStations.Count; i++)
            {
                var station = StationController.allStations[i];
                if (station == null || station.stationInfo == null) continue;

                float distSq = (station.transform.position - position).sqrMagnitude;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    nearest = station;
                }
            }

            return nearest;
        }

        #endregion

        #region Route & Destination Evaluation

        /// <summary>
        /// Automatically selects the best available arrival track at the destination station
        /// that has sufficient physical length to clear the entire consist and is currently unoccupied.
        /// </summary>
        // CRITICAL INVARIANT [WRK-14]: Intermediate set-out stops require double-ended tracks
        // so the lead locomotive + retained cut can depart forward without being trapped behind the dropped cars.
        public static bool IsDoubleEndedTrack(RailTrack track)
        {
            if (track == null) return false;
            if (RailGraph.Instance != null && RailGraph.Instance.IsInitialized)
            {
                RailEdge edge = RailGraph.Instance.GetEdge(track);
                if (edge != null && edge.FromNode != null && edge.ToNode != null)
                {
                    return !edge.FromNode.IsDeadEnd && !edge.ToNode.IsDeadEnd;
                }
            }
            return track.inJunction != null && track.outJunction != null;
        }

        public RailTrack SelectBestArrivalTrack(StationController station, float requiredLength, RailTrack originTrack, TrainCar leadLoco = null, bool requireDoubleEnded = false)
        {
            TurnaroundPlan unusedPlan;
            return SelectBestArrivalTrack(station, requiredLength, originTrack, leadLoco, out unusedPlan, true, requireDoubleEnded);
        }

        public RailTrack SelectBestArrivalTrack(StationController station, float requiredLength, RailTrack originTrack, TrainCar leadLoco, out TurnaroundPlan resolvedPlan, bool allowSyncTurnaroundFallback = true, bool requireDoubleEnded = false)
        {
            resolvedPlan = null;
            if (station == null || station.AllStationTracks == null || station.AllStationTracks.Count == 0)
                return null;

            List<RailTrack> candidates = new List<RailTrack>();

            // CRITICAL INVARIANT [WRK-05]: Arrival candidates are tiered strictly by station track designation
            // (Tier 1 transferIn, Tier 2 storage, Tier 3 any station track only if 1+2 are empty), and each tier is
            // sorted by proximity to the station office (station.transform.position). Never pick in scene-hierarchy order.
            List<RailTrack> tierTransferIn = new List<RailTrack>();
            List<RailTrack> tierStorage = new List<RailTrack>();
            List<RailTrack> tierOther = new List<RailTrack>();
            bool hasMilitary1 = TrafficScheduler.IsLicenseAcquired(DV.ThingTypes.JobLicenses.Military1);
            for (int i = 0; i < station.AllStationTracks.Count; i++)
            {
                var track = station.AllStationTracks[i];
                if (track == null || track.curve == null) continue;
                if (!hasMilitary1 && Pathfinder.IsGatedMilitaryTrack(track)) continue;

                if (station.transferInRailtracksGONames != null && station.transferInRailtracksGONames.Contains(track.name))
                {
                    tierTransferIn.Add(track);
                }
                else if (station.storageRailtracksGONames != null && station.storageRailtracksGONames.Contains(track.name))
                {
                    tierStorage.Add(track);
                }
                else
                {
                    string tName = track.name ?? string.Empty;
                    if (tName.IndexOf("Turntable", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        tName.EndsWith("-T]", StringComparison.OrdinalIgnoreCase))
                        continue;
                    tierOther.Add(track);
                }
            }

            Vector3 stationOfficePos = station.transform.position;
            System.Comparison<RailTrack> byStationProximity = (a, b) =>
                (a.curve.GetPointAt(0.5f) - stationOfficePos).sqrMagnitude.CompareTo((b.curve.GetPointAt(0.5f) - stationOfficePos).sqrMagnitude);
            tierTransferIn.Sort(byStationProximity);
            tierStorage.Sort(byStationProximity);
            tierOther.Sort(byStationProximity);

            // 1. Designated transferIn (inbound receiving) tracks, nearest first
            candidates.AddRange(tierTransferIn);
            // 2. Storage tracks, nearest first (always evaluated after transferIn)
            candidates.AddRange(tierStorage);
            // 3. Remaining clear station tracks (e.g. City South when transferIn/storage are occupied or short), evaluated strictly after Tiers 1 & 2
            candidates.AddRange(tierOther);

            // Filter candidates: track length must accommodate consist + 25m buffer, and must not be occupied
            RailTrack bestCandidate = null;
            var turnaroundCandidates = new List<RailTrack>(2);
            float bufferLength = requiredLength + 25f;
            var pathfinder = new Pathfinder(RailGraph.Instance);

            var pathOptions = new PathfinderOptions
            {
                Requester = leadLoco,
                RequesterTrainset = leadLoco != null ? leadLoco.trainset : null,
                ConsistLength = Mathf.Max(12f, requiredLength),
                PreferSpeedOverDistance = true,
                AvoidOccupiedTracks = true,
                StrictlyAvoidOccupied = true,
                PreventPlayerOvertake = false,
                MaxSearchDistance = 5000000f
            };

            // CRITICAL INVARIANT [WRK-06]: Shared budget of synchronous route checks across Pass 1 and Pass 2 (nearest-first per [WRK-05]);
            // a track route-checked in Pass 1 is never re-checked in Pass 2 (same origin/options => same result).
            const int MaxArrivalRouteChecks = 6;
            int arrivalRouteChecks = 0;
            var routeTestedTracks = new HashSet<RailTrack>();

            // Pass 1: Length >= bufferLength and strictly unoccupied (fast direct/light-flip/spur checks first)
            for (int i = 0; i < candidates.Count; i++)
            {
                var track = candidates[i];
                if (track == null || track.curve == null) continue;
                if (requireDoubleEnded && !IsDoubleEndedTrack(track)) continue;

                if (track.curve.length >= bufferLength && !TrafficScheduler.IsTrackOccupied(track))
                {
                    if (turnaroundCandidates.Count < 2 && track != originTrack && !turnaroundCandidates.Contains(track))
                        turnaroundCandidates.Add(track);
                    if (originTrack != null)
                    {
                        // [WRK-06]: bounded synchronous route checks
                        if (arrivalRouteChecks >= MaxArrivalRouteChecks) break;
                        arrivalRouteChecks++;
                        routeTestedTracks.Add(track);

                        TurnaroundPlan candPlan;
                        if (leadLoco != null)
                        {
                            if (FindWorkerRouteWithTurnaround(pathfinder, originTrack, track, leadLoco, pathOptions, out candPlan, allowFullTurnaroundSearch: false, skipDirectAndSpur: false, useSyncTightBudget: false, allowDestinationShove: !requireDoubleEnded)
                                && candPlan != null && candPlan.EffectiveDeparturePath != null && candPlan.EffectiveDeparturePath.IsValid)
                            {
                                if (allowSyncTurnaroundFallback && candPlan.Kind == TurnaroundKind.None)
                                {
                                    TryUpgradeForwardPlanWithShorterTurnaround(pathfinder, originTrack, track, leadLoco, pathOptions, ref candPlan, useSyncTightBudget: true, allowDestinationShove: !requireDoubleEnded);
                                }
                                bestCandidate = track;
                                resolvedPlan = candPlan;
                                break;
                            }
                        }
                        else
                        {
                            var testPath = pathfinder.FindPath(originTrack, track, true, pathOptions)
                                ?? pathfinder.FindPath(originTrack, track, false, pathOptions);
                            if (testPath != null && testPath.IsValid)
                            {
                                bestCandidate = track;
                                break;
                            }
                        }
                    }
                    else
                    {
                        bestCandidate = track;
                        break;
                    }
                }
            }

            // Pass 2: If no track met strict buffer length, pick any unoccupied track that has a fast path
            if (bestCandidate == null)
            {
                for (int i = 0; i < candidates.Count; i++)
                {
                    var track = candidates[i];
                    if (track == null || track.curve == null) continue;
                    if (requireDoubleEnded && !IsDoubleEndedTrack(track)) continue;

                    if (!TrafficScheduler.IsTrackOccupied(track))
                    {
                        if (turnaroundCandidates.Count < 2 && track != originTrack && !turnaroundCandidates.Contains(track))
                            turnaroundCandidates.Add(track);
                        if (originTrack != null)
                        {
                            // [WRK-06]: never re-test a Pass-1 track; respect the shared check budget
                            if (routeTestedTracks.Contains(track)) continue;
                            if (arrivalRouteChecks >= MaxArrivalRouteChecks) break;
                            arrivalRouteChecks++;
                            routeTestedTracks.Add(track);

                            TurnaroundPlan candPlan;
                            if (leadLoco != null)
                            {
                                if (FindWorkerRouteWithTurnaround(pathfinder, originTrack, track, leadLoco, pathOptions, out candPlan, allowFullTurnaroundSearch: false, skipDirectAndSpur: false, useSyncTightBudget: false, allowDestinationShove: !requireDoubleEnded)
                                    && candPlan != null && candPlan.EffectiveDeparturePath != null && candPlan.EffectiveDeparturePath.IsValid)
                                {
                                    if (allowSyncTurnaroundFallback && candPlan.Kind == TurnaroundKind.None)
                                    {
                                        TryUpgradeForwardPlanWithShorterTurnaround(pathfinder, originTrack, track, leadLoco, pathOptions, ref candPlan, useSyncTightBudget: true, allowDestinationShove: !requireDoubleEnded);
                                    }
                                    bestCandidate = track;
                                    resolvedPlan = candPlan;
                                    break;
                                }
                            }
                            else
                            {
                                var testPath = pathfinder.FindPath(originTrack, track, true, pathOptions)
                                    ?? pathfinder.FindPath(originTrack, track, false, pathOptions);
                                if (testPath != null && testPath.IsValid)
                                {
                                    bestCandidate = track;
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            // Pass 2b [WRK-13]: If direct/spur failed and caller allows sync fallback, test up to 2 tight-budget turnaround
            // candidates (Pass-1 first then Pass-2, skipping redundant Steps 1-3) and return resolvedPlan directly.
            if (bestCandidate == null && allowSyncTurnaroundFallback && originTrack != null && leadLoco != null && turnaroundCandidates.Count > 0)
            {
                for (int tc = 0; tc < turnaroundCandidates.Count; tc++)
                {
                    RailTrack candTrack = turnaroundCandidates[tc];
                    TurnaroundPlan fallbackPlan;
                    if (FindWorkerRouteWithTurnaround(pathfinder, originTrack, candTrack, leadLoco, pathOptions, out fallbackPlan,
                        allowFullTurnaroundSearch: true, skipDirectAndSpur: true, useSyncTightBudget: true, allowDestinationShove: !requireDoubleEnded)
                        && fallbackPlan != null && fallbackPlan.EffectiveDeparturePath != null && fallbackPlan.EffectiveDeparturePath.IsValid)
                    {
                        bestCandidate = candTrack;
                        resolvedPlan = fallbackPlan;
                        break;
                    }
                }
            }

            // Note: Pass 3 (fallback to occupied tracks) was removed in v0.2.1 to prevent AI trains
            // from routing into yard tracks and colliding with/pushing parked rolling stock.

            if (Main.ModEntry != null && Main.ModEntry.Logger != null)
            {
                string origName = originTrack != null ? originTrack.name : "null";
                string stName = station != null && station.stationInfo != null ? station.stationInfo.Name : "null";
                Main.ModEntry.Logger.Log(string.Format("[WorkerManager] SelectBestArrivalTrack for {0} (ConsistLen: {1:F0}m, Orig: {2}, Candidates: {3}) -> Result: {4}.",
                    stName, requiredLength, origName, candidates.Count, bestCandidate != null ? bestCandidate.name : "NONE"));
            }

            return bestCandidate;
        }

        /// <summary>
        /// Calculates a realistic dispatch fee based on distance and consist weight.
        /// </summary>
        public double CalculateDispatchFee(float routeDistanceMeters, float consistMassTons)
        {
            var econ = (AITraffic.Config.IniConfigManager.Instance != null && AITraffic.Config.IniConfigManager.Instance.Economy != null)
                ? AITraffic.Config.IniConfigManager.Instance.Economy
                : new AITraffic.Config.EconomyConfig();

            double baseFee = econ.DispatchBaseFee;
            double distanceFee = routeDistanceMeters * econ.PerMeterRate;
            double massFee = consistMassTons * econ.PerTonRate;

            double total = baseFee + distanceFee + massFee;
            return Math.Round(total / 10.0) * 10.0; // Round to nearest $10
        }

        /// <summary>
        /// Calculates the variable leg fee (distance + tonnage) without the flat dispatch base fee.
        /// Used for Leg 1..N-1 in multi-leg itineraries where DispatchBaseFee is charged once on Leg 0.
        /// </summary>
        public double CalculateLegVariableFee(float routeDistanceMeters, float consistMassTons)
        {
            var econ = (AITraffic.Config.IniConfigManager.Instance != null && AITraffic.Config.IniConfigManager.Instance.Economy != null)
                ? AITraffic.Config.IniConfigManager.Instance.Economy
                : new AITraffic.Config.EconomyConfig();

            double distanceFee = Math.Max(0f, routeDistanceMeters) * econ.PerMeterRate;
            double massFee = Math.Max(0f, consistMassTons) * econ.PerTonRate;
            double total = distanceFee + massFee;
            return Math.Round(total / 10.0) * 10.0;
        }

        // CRITICAL INVARIANT [WRK-07]: Compute cancellation refund BEFORE destroying task.Engineer (which zeroes RemainingDistance).
        // 100% full refund if cancelled within 10s grace window AND < 25m moved on Leg 0; otherwise DispatchBaseFee and completed legs
        // are non-refundable, Pending future legs refund 100%, and the active EnRoute leg refunds its variable portion pro-rata.
        public double CalculateCancellationRefund(HaulTask task)
        {
            if (task == null || task.DispatchFee <= 0.0) return 0.0;
            if (task.Status == HaulTaskStatus.Arrived || task.Status == HaulTaskStatus.Cancelled) return 0.0;

            float elapsed = Time.time - task.StartTime;
            float movedMeters = (task.LeadLocomotive != null && task.InitialWorldPosition != Vector3.zero)
                ? Vector3.Distance(task.LeadLocomotive.transform.position, task.InitialWorldPosition)
                : 999f;

            if (task.CurrentLegIndex == 0 && elapsed <= 10.0f && movedMeters < 25.0f)
            {
                return task.DispatchFee;
            }

            if (task.Legs == null || task.Legs.Count == 0)
            {
                double varPortion = Math.Max(0.0, task.DispatchFee - task.BaseFeeCharged);
                float ratio = (task.RouteDistance > 1f) ? Mathf.Clamp01(task.RemainingDistance / task.RouteDistance) : 0f;
                double rawRefund = Math.Round((varPortion * ratio) / 10.0) * 10.0;
                return Math.Max(0.0, Math.Min(varPortion, rawRefund));
            }

            double totalRefund = 0.0;
            for (int i = 0; i < task.Legs.Count; i++)
            {
                var leg = task.Legs[i];
                if (leg == null) continue;

                if (i < task.CurrentLegIndex || leg.Status == ItineraryLegStatus.Completed)
                {
                    continue;
                }
                else if (i > task.CurrentLegIndex || leg.Status == ItineraryLegStatus.Pending)
                {
                    totalRefund += Math.Max(0.0, leg.LegFee);
                }
                else
                {
                    double refundableLegPool = (i == 0)
                        ? Math.Max(0.0, leg.LegFee - task.BaseFeeCharged)
                        : Math.Max(0.0, leg.LegFee);

                    float legDist = leg.RouteDistance;
                    float remDist = (task.Status == HaulTaskStatus.WaypointDwell) ? 0f : task.RemainingDistance;
                    float remainingRatio = (legDist > 1f) ? Mathf.Clamp01(remDist / legDist) : 0f;
                    totalRefund += refundableLegPool * remainingRatio;
                }
            }

            double rounded = Math.Round(totalRefund / 10.0) * 10.0;
            double maxRefundable = Math.Max(0.0, task.DispatchFee - task.BaseFeeCharged);
            return Math.Max(0.0, Math.Min(maxRefundable, rounded));
        }

        public static bool ShouldKeepEngineRunningOnArrival(AIEngineer engineer)
        {
            if (engineer == null || Instance == null || Instance.ActiveTasks == null) return false;
            for (int i = 0; i < Instance.ActiveTasks.Count; i++)
            {
                var t = Instance.ActiveTasks[i];
                if (t != null && (t.Engineer == engineer || t.LeadLocomotive == engineer.TrainCar))
                {
                    if (!t.HasRemainingLegs) return false;
                    // CRITICAL INVARIANT [WRK-14]: Keep prime mover running while an intermediate set-out is pending/active so compressor can recharge retained brake pipe even on DwellSeconds < 0f holds.
                    if (t.CurrentLeg != null && t.CurrentLeg.SetOutCutCount > 0 && !t.CurrentLeg.SetOutCompleted) return true;
                    // Infinite hold at intermediate waypoint (DwellSeconds < 0f) shuts down the prime mover until Radio Resume
                    if (t.CurrentLeg != null && t.CurrentLeg.DwellSeconds < 0f) return false;
                    return true;
                }
            }
            return false;
        }

        #endregion

        #region Worker Dispatch & Task Management

        /// <summary>
        /// Shared mechanical preparation for any AI-driven consist: air hoses/angle cocks, handbrake policy, damage immunity,
        /// licence-zone blockers, helper-locomotive initialisation and MU cabling. Used by Haul Tasks and Standalone Run-Around Orders.
        /// </summary>
        // CRITICAL INVARIANT [WRK-13, WRK-16]: exactly ONE preparation path — never duplicate the handbrake/MU/immunity rules.
        private static void PrepareConsistForWorkerDrive(TrainCar leadLoco, List<TrainCar> consist, bool preserveWagonHandbrakes)
        {
            if (leadLoco == null || consist == null) return;

            // Ensure couplers connected and angle cocks open across all consist cars
            TrainSpawner.ConfigureConsistCouplers(consist);

            // Release handbrakes across consist (preserve wagon handbrakes when starting a Run-Around)
            for (int i = 0; i < consist.Count; i++)
            {
                var car = consist[i];
                if (car == null) continue;

                bool keepWagonHandbrake = preserveWagonHandbrakes && !AIEngineer.IsHeadEndTractionUnit(car, leadLoco);
                if (!keepWagonHandbrake)
                {
                    if (car.brakeSystem != null)
                    {
                        car.brakeSystem.SetHandbrakePosition(0f, true);
                    }

                    BaseControlsOverrider controls = null;
                    if (car.SimController != null) controls = car.SimController.controlsOverrider;
                    if (controls == null) controls = car.GetComponent<BaseControlsOverrider>();
                    if (controls != null && controls.Handbrake != null)
                    {
                        controls.Handbrake.Set(0f);
                    }
                }

                if (Main.Settings != null && Main.Settings.AIDamageImmunity)
                {
                    TrainSpawner.ApplyAIDamageImmunity(car, true);
                }

                if (car.IsLoco)
                {
                    TrainSpawner.RemoveLocoZoneBlockers(car);
                }
            }

            // CRITICAL INVARIANT [FLT-14]: Initialize trailing helper locomotives BEFORE connecting MU cables and BEFORE initializing leadLoco
            // so trailing headlight/brake/reverser resets never back-propagate over MU cables and extinguish leadLoco headlights.
            for (int i = 0; i < consist.Count; i++)
            {
                var car = consist[i];
                if (car != null && car.IsLoco && car != leadLoco)
                {
                    TrainSpawner.InitializeLocomotive(car, false);
                    var locoControls = (car.SimController != null) ? car.SimController.controlsOverrider : car.GetComponent<BaseControlsOverrider>();
                    if (locoControls != null)
                    {
                        if (locoControls.BrakeCutout != null) locoControls.BrakeCutout.Set(0f);
                        if (locoControls.IndependentBrake != null) locoControls.IndependentBrake.Set(0f);
                        if (locoControls.Handbrake != null) locoControls.Handbrake.Set(0f);
                    }
                }
            }

            // Connect Multiple Unit (MU) cables between all adjacent MU-capable locomotives/slugs
            for (int i = 0; i < consist.Count - 1; i++)
            {
                var carA = consist[i];
                var carB = consist[i + 1];
                if (carA != null && carB != null && carA.IsMultipleUnit && carB.IsMultipleUnit)
                {
                    TrainSpawner.ConnectMUCablesBetween(carA, carB);
                }
            }

            // Initialize lead locomotive after MU cables are connected so lead settings propagate authoritatively to helpers
            TrainSpawner.InitializeLocomotive(leadLoco, true);
        }

        /// <summary>
        /// Dispatches a Worker Train for the specified consist and initiates an autonomous A-to-B haul.
        /// </summary>
        public bool DispatchWorkerForHaul(TrainCar leadLoco, StationController destStation, RailTrack specificDestTrack, out string statusMessage, TurnaroundPlan precomputedPlan = null, RailTrack precomputedAutoTrack = null)
        {
            statusMessage = string.Empty;

            if (leadLoco == null)
            {
                statusMessage = "No locomotive selected or nearby!";
                return false;
            }

            if (!leadLoco.IsLoco || !TrainSpawner.IsSupportedAILocomotive(leadLoco))
            {
                statusMessage = string.Format("Locomotive '{0}' is not supported for autonomous driving.", ModCompatManager.GetCarId(leadLoco));
                return false;
            }

            if (destStation == null)
            {
                statusMessage = "Destination station not selected!";
                return false;
            }

            // Check if train is already under worker assignment
            for (int i = 0; i < ActiveTasks.Count; i++)
            {
                if (ActiveTasks[i].LeadLocomotive == leadLoco)
                {
                    statusMessage = "This locomotive already has an active Worker Task assigned!";
                    return false;
                }
            }

            // CRITICAL INVARIANT [WRK-16]: a Standalone Run-Around Order owns the consist until it parks; no haul may hijack it.
            if (HasStandaloneRunAround(leadLoco))
            {
                statusMessage = "This locomotive is executing a Standalone Run-Around Order!";
                return false;
            }

            // 1. Determine consist metrics
            List<TrainCar> consist;
            float totalLength;
            float totalMass;
            GetConsistMetrics(leadLoco, out consist, out totalLength, out totalMass);

            // 2. Identify origin track & station
            RailTrack originTrack = GetCurrentTrack(leadLoco);
            if (originTrack == null)
            {
                statusMessage = "Locomotive is not sitting on a valid rail track!";
                return false;
            }

            StationController originStation = GetNearestStation(leadLoco.transform.position);

            // 3. Resolve destination track (preserve [WRK-10] isAutoTrack strictly from specificDestTrack == null)
            bool isAutoTrack = (specificDestTrack == null);
            RailTrack destTrack = specificDestTrack ?? precomputedAutoTrack;
            TurnaroundPlan turnaroundPlan = precomputedPlan;
            if (isAutoTrack && (destTrack == null || destTrack == originTrack || TrafficScheduler.IsTrackOccupied(destTrack)))
            {
                turnaroundPlan = null;
                TurnaroundPlan autoPlan;
                destTrack = SelectBestArrivalTrack(destStation, totalLength, originTrack, leadLoco, out autoPlan, true);
                if (autoPlan != null) turnaroundPlan = autoPlan;
            }

            if (destTrack == null)
            {
                statusMessage = string.Format("No suitable arrival track found at {0} with length >= {1:F0}m!",
                    destStation.stationInfo != null ? destStation.stationInfo.Name : "destination", totalLength + 25f);
                return false;
            }

            if (TrafficScheduler.IsTrackOccupied(destTrack))
            {
                statusMessage = string.Format("Destination track '{0}' is currently occupied by other cars!", destTrack.name);
                return false;
            }

            if (destTrack == originTrack)
            {
                statusMessage = "Train is already sitting on the destination track!";
                return false;
            }

            // 4. Validate precomputed plan (if supplied by Comms Radio) or compute route + turnaround via Pathfinder
            // CRITICAL INVARIANT [WRK-02, RGR-06, WRK-13]: Pulling-first routing with Run-Around primary and Bounded Reverse Shove fallback.
            bool precomputedValid = IsPrecomputedTurnaroundPlanValid(turnaroundPlan, leadLoco, originTrack, destTrack, consist, totalLength);
            if (!precomputedValid)
            {
                turnaroundPlan = null;
                var pathfinder = new Pathfinder(RailGraph.Instance);
                var pathOptions = new PathfinderOptions
                {
                    Requester = leadLoco,
                    RequesterTrainset = leadLoco != null ? leadLoco.trainset : null,
                    ConsistLength = Mathf.Max(12f, totalLength),
                    PreferSpeedOverDistance = true,
                    AvoidOccupiedTracks = true,
                    StrictlyAvoidOccupied = true,
                    PreventPlayerOvertake = false,
                    MaxSearchDistance = 5000000f
                };

                if (!FindWorkerRouteWithTurnaround(pathfinder, originTrack, destTrack, leadLoco, pathOptions, out turnaroundPlan, true) && isAutoTrack)
                {
                    TurnaroundPlan retryPlan;
                    RailTrack retryTrack = SelectBestArrivalTrack(destStation, totalLength, originTrack, leadLoco, out retryPlan, true);
                    if (retryTrack != null && retryPlan != null)
                    {
                        destTrack = retryTrack;
                        turnaroundPlan = retryPlan;
                    }
                }
            }

            RailPath routePath = (turnaroundPlan != null) ? turnaroundPlan.EffectiveDeparturePath : null;
            if (routePath == null || !routePath.IsValid || routePath.Tracks == null || routePath.Tracks.Count < 2)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                {
                    Main.ModEntry.Logger.Log(string.Format("[WorkerManager] DispatchWorkerForHaul route/turnaround calculation failed from '{0}' to '{1}'.",
                        originTrack != null ? originTrack.name : "null", destTrack != null ? destTrack.name : "null"));
                }
                statusMessage = string.Format("Could not calculate a route or turnaround to {0} track '{1}'. Tracks or loop may be blocked.",
                    destStation.stationInfo != null ? destStation.stationInfo.Name : "destination", destTrack.name);
                return false;
            }

            // 5. Calculate fee & check player funds
            double fee = CalculateDispatchFee(routePath.TotalDistance, totalMass);
            double playerMoney = Inventory.Instance != null ? Inventory.Instance.PlayerMoney : 0.0;

            if (playerMoney < fee)
            {
                statusMessage = string.Format("Insufficient funds! Cost: ${0:N0} (Wallet: ${1:N0})", fee, playerMoney);
                return false;
            }

            // 6. Deduct dispatch payment
            if (Inventory.Instance != null)
            {
                Inventory.Instance.RemoveMoney(fee);
            }

            // 7. Mechanical configuration
            bool isRunAroundDispatch = (turnaroundPlan != null && turnaroundPlan.Kind == TurnaroundKind.RunAround);
            PrepareConsistForWorkerDrive(leadLoco, consist, isRunAroundDispatch);

            // 8. Attach and initialize AIEngineer
            var engineer = leadLoco.gameObject.GetComponent<AIEngineer>();
            if (engineer == null)
            {
                engineer = leadLoco.gameObject.AddComponent<AIEngineer>();
            }

            engineer.IsWorkerDriven = true;
            engineer.RegisterConsistCars(consist);
            engineer.CurrentPath = routePath;
            engineer.DistanceToDestination = routePath.TotalDistance;
            engineer.OriginStationName = originStation != null && originStation.stationInfo != null ? originStation.stationInfo.Name : "Yard";
            engineer.DestinationStationName = destStation.stationInfo != null ? destStation.stationInfo.Name : "Destination";
            engineer.DestinationTrackName = destTrack.name;
            engineer.IsStationDestination = false;
            engineer.IsTerminusDestination = true;

            // CRITICAL INVARIANT [WRK-02, WRK-13]: Lock worker pulling reverser and initiate Run-Around / Reverse Shove / Spur Escape / Light Flip if required.
            float pullingReverser = IsPullingAlongLocoForward(leadLoco) ? 1.0f : -1.0f;
            if (!ApplyTurnaroundPlanToEngineer(engineer, turnaroundPlan, pullingReverser))
            {
                engineer.SetLockedPullingReverser(pullingReverser);
            }
            // CRITICAL INVARIANT [AIE-23]: arm the 3.0 s takeover grace window and the physical-lever baseline in the
            // SAME frame as the attach, i.e. before the engineer's first UpdatePlayerCoPilotHandover tick.
            engineer.BeginWorkerCoPilotSession();

            // Re-evaluate lead locomotive lighting immediately after pullingReverser is locked on the engineer
            var leadLighting = AILocomotiveLighting.GetOrCreate(leadLoco, engineer);
            if (leadLighting != null)
            {
                leadLighting.UpdateLightingInstant();
            }

            // Hook terminus arrival event
            engineer.OnTerminusArrival += HandleTaskTerminusArrival;

            // Register with TrafficManager
            TrafficManager.Instance.RegisterEngineer(engineer);

            // Note: In v0.2.1, worker-driven consists are no longer tagged as transient AI traffic,
            // allowing them to retain proper player save serialization, job car linkages, and career tracking.


            // 9. Create task record
            var econ = (AITraffic.Config.IniConfigManager.Instance != null && AITraffic.Config.IniConfigManager.Instance.Economy != null)
                ? AITraffic.Config.IniConfigManager.Instance.Economy
                : new AITraffic.Config.EconomyConfig();

            var task = new HaulTask(
                null,
                leadLoco,
                consist,
                originStation,
                originTrack,
                destStation,
                destTrack,
                isAutoTrack,
                fee,
                routePath.TotalDistance,
                engineer,
                econ.DispatchBaseFee
            );

            ActiveTasks.Add(task);

            string maneuverLabel = GetTurnaroundPreviewLabel(turnaroundPlan);
            string maneuverSuffix = !string.IsNullOrEmpty(maneuverLabel) ? string.Format(" [{0}]", maneuverLabel) : string.Empty;
            string toastMsg = string.Format("Worker Train Dispatched (${0:N0}){1}! Hauling to {2} on track '{3}'.",
                fee, maneuverSuffix, engineer.DestinationStationName, destTrack.name);
            ShowToast(toastMsg);

            if (Main.ModEntry != null && Main.ModEntry.Logger != null)
            {
                Main.ModEntry.Logger.Log(string.Format("[WorkerManager] Dispatched Worker Haul ({0} -> {1} on '{2}', Cars: {3}, Fee: ${4:N0}, Dist: {5:F0}m).",
                    engineer.OriginStationName, engineer.DestinationStationName, destTrack.name, consist.Count, fee, routePath.TotalDistance));
            }

            statusMessage = "Worker Train successfully dispatched!";
            return true;
        }

        /// <summary>
        /// Dispatches a Worker Train to execute a multi-leg station-to-station itinerary, billing all legs upfront.
        /// </summary>
        public bool DispatchWorkerForItinerary(
            TrainCar leadLoco,
            List<ItineraryLeg> requestedLegs,
            out string statusMessage,
            TurnaroundPlan precomputedFirstLegPlan = null,
            RailTrack precomputedFirstLegAutoTrack = null)
        {
            statusMessage = string.Empty;

            if (requestedLegs == null || requestedLegs.Count == 0)
            {
                statusMessage = "Itinerary contains no legs!";
                return false;
            }

            if (requestedLegs.Count == 1)
            {
                var single = requestedLegs[0];
                if (single != null && single.SetOutCutCount > 0)
                {
                    statusMessage = "Set-outs are only supported on intermediate stops in multi-leg itineraries!";
                    return false;
                }
                return DispatchWorkerForHaul(
                    leadLoco,
                    single != null ? single.DestinationStation : null,
                    single != null && !single.IsAutoSelectedTrack ? single.DestinationTrack : null,
                    out statusMessage,
                    precomputedFirstLegPlan,
                    precomputedFirstLegAutoTrack);
            }

            if (leadLoco == null || !leadLoco.IsLoco || !TrainSpawner.IsSupportedAILocomotive(leadLoco))
            {
                statusMessage = "No valid AI-supported lead locomotive selected!";
                return false;
            }

            for (int i = 0; i < ActiveTasks.Count; i++)
            {
                if (ActiveTasks[i].LeadLocomotive == leadLoco)
                {
                    statusMessage = "This locomotive already has an active Worker Task assigned!";
                    return false;
                }
            }

            // CRITICAL INVARIANT [WRK-16]: see E11 — the order must finish (or be cancelled) before any haul is dispatched.
            if (HasStandaloneRunAround(leadLoco))
            {
                statusMessage = "This locomotive is executing a Standalone Run-Around Order!";
                return false;
            }

            List<TrainCar> consist;
            float totalLength;
            float totalMass;
            GetConsistMetrics(leadLoco, out consist, out totalLength, out totalMass);

            // CRITICAL INVARIANT [WRK-14]: Validate cumulative intermediate set-out counts against physical trailing wagon count
            // via coupler-chain walk (never assuming trainset.cars index order, and rejecting final-leg or mid-train set-outs).
            int totalRequestedSetOuts = 0;
            for (int i = 0; i < requestedLegs.Count; i++)
            {
                var req = requestedLegs[i];
                if (req == null) continue;
                if (req.SetOutCutCount < 0)
                {
                    statusMessage = string.Format("Leg {0}: Invalid negative set-out car count!", i + 1);
                    return false;
                }
                if (i == requestedLegs.Count - 1 && req.SetOutCutCount > 0)
                {
                    statusMessage = "Set-outs are only supported on intermediate stops, not the final destination!";
                    return false;
                }
                totalRequestedSetOuts += req.SetOutCutCount;
            }

            var projectedRemainingWagons = new List<TrainCar>();
            if (totalRequestedSetOuts > 0)
            {
                var locoSetCheck = new List<TrainCar>();
                Coupler unusedLocoC, unusedFirstWagonC, unusedTailFreeC;
                TrainCar unusedTailCar;
                if (!AIEngineer.TryExtractHeadEndTractionSet(leadLoco, locoSetCheck, projectedRemainingWagons,
                    out unusedLocoC, out unusedFirstWagonC, out unusedTailCar, out unusedTailFreeC))
                {
                    statusMessage = "Intermediate set-outs require the lead locomotive(s) at the head end of the consist!";
                    return false;
                }
                if (totalRequestedSetOuts > projectedRemainingWagons.Count)
                {
                    statusMessage = string.Format("Cannot set out {0} cars: consist only has {1} trailing wagon(s) behind the locomotive(s)!",
                        totalRequestedSetOuts, projectedRemainingWagons.Count);
                    return false;
                }
            }

            RailTrack initialOriginTrack = GetCurrentTrack(leadLoco);
            if (initialOriginTrack == null)
            {
                statusMessage = "Locomotive is not sitting on a valid rail track!";
                return false;
            }

            StationController initialOriginStation = GetNearestStation(leadLoco.transform.position);
            var pathfinder = new Pathfinder(RailGraph.Instance);
            var pathOptions = new PathfinderOptions
            {
                Requester = leadLoco,
                RequesterTrainset = leadLoco.trainset,
                PreferSpeedOverDistance = true,
                AvoidOccupiedTracks = true,
                StrictlyAvoidOccupied = true,
                PreventPlayerOvertake = false,
                MaxSearchDistance = 5000000f
            };

            var econ = (AITraffic.Config.IniConfigManager.Instance != null && AITraffic.Config.IniConfigManager.Instance.Economy != null)
                ? AITraffic.Config.IniConfigManager.Instance.Economy
                : new AITraffic.Config.EconomyConfig();

            var validatedLegs = new List<ItineraryLeg>(requestedLegs.Count);
            RailPath firstLegPath = null;
            TurnaroundPlan firstTurnaroundPlan = null;
            double totalFee = 0.0;

            RailTrack currentLegOriginTrack = initialOriginTrack;
            StationController currentLegOriginStation = initialOriginStation;
            float projectedLength = totalLength;
            float projectedMass = totalMass;

            for (int i = 0; i < requestedLegs.Count; i++)
            {
                var req = requestedLegs[i];
                if (req == null || req.DestinationStation == null)
                {
                    statusMessage = string.Format("Leg {0} is missing a destination station!", i + 1);
                    return false;
                }

                bool isIntermediateSetOut = (i < requestedLegs.Count - 1 && req.SetOutCutCount > 0);
                RailTrack legDestTrack = req.IsAutoSelectedTrack ? null : req.DestinationTrack;
                bool isAuto = (legDestTrack == null);
                if (isAuto && i == 0 && precomputedFirstLegAutoTrack != null
                    && precomputedFirstLegAutoTrack != currentLegOriginTrack
                    && !TrafficScheduler.IsTrackOccupied(precomputedFirstLegAutoTrack)
                    && (!isIntermediateSetOut || IsDoubleEndedTrack(precomputedFirstLegAutoTrack)))
                {
                    legDestTrack = precomputedFirstLegAutoTrack;
                }
                if (legDestTrack == null && isAuto)
                {
                    legDestTrack = SelectBestArrivalTrack(req.DestinationStation, projectedLength, currentLegOriginTrack, i == 0 ? leadLoco : null, isIntermediateSetOut);
                }
                else if (!isAuto && isIntermediateSetOut && !IsDoubleEndedTrack(legDestTrack))
                {
                    statusMessage = string.Format("Leg {0}: Intermediate set-out requires a double-ended track — dead-end track '{1}' would trap the locomotive!",
                        i + 1, legDestTrack.name);
                    return false;
                }

                if (legDestTrack == null)
                {
                    statusMessage = isIntermediateSetOut
                        ? string.Format("Leg {0}: No suitable double-ended set-out yard track found at {1}!",
                            i + 1, req.DestinationStation.stationInfo != null ? req.DestinationStation.stationInfo.Name : "destination")
                        : string.Format("Leg {0}: No suitable arrival track found at {1}!",
                            i + 1, req.DestinationStation.stationInfo != null ? req.DestinationStation.stationInfo.Name : "destination");
                    return false;
                }

                pathOptions.ConsistLength = Mathf.Max(12f, projectedLength);
                RailPath legPath;
                if (i == 0)
                {
                    bool precomputedAllowed = !(isIntermediateSetOut && precomputedFirstLegPlan != null && precomputedFirstLegPlan.DestinationReverseShove != null);
                    if (precomputedAllowed && IsPrecomputedTurnaroundPlanValid(precomputedFirstLegPlan, leadLoco, currentLegOriginTrack, legDestTrack, consist, totalLength))
                    {
                        firstTurnaroundPlan = precomputedFirstLegPlan;
                    }
                    else
                    {
                        if (!FindWorkerRouteWithTurnaround(pathfinder, currentLegOriginTrack, legDestTrack, leadLoco, pathOptions, out firstTurnaroundPlan, true, false, false, !isIntermediateSetOut) && isAuto)
                        {
                            TurnaroundPlan fallbackAutoPlan;
                            RailTrack fallbackTrack = SelectBestArrivalTrack(req.DestinationStation, projectedLength, currentLegOriginTrack, leadLoco, out fallbackAutoPlan, true, isIntermediateSetOut);
                            if (fallbackTrack != null && fallbackAutoPlan != null)
                            {
                                legDestTrack = fallbackTrack;
                                firstTurnaroundPlan = fallbackAutoPlan;
                            }
                        }
                    }
                    legPath = (firstTurnaroundPlan != null) ? firstTurnaroundPlan.EffectiveDeparturePath : null;
                    firstLegPath = legPath;
                    // If Leg 0 runs around, locomotive couples to the opposite end, reversing which wagons sit at the tail on arrival
                    if (projectedRemainingWagons.Count > 1 && firstTurnaroundPlan != null
                        && (firstTurnaroundPlan.Kind == TurnaroundKind.RunAround || firstTurnaroundPlan.Kind == TurnaroundKind.ReverseShoveToLoop))
                    {
                        projectedRemainingWagons.Reverse();
                    }
                }
                else
                {
                    var legFwdPath = pathfinder.FindPath(currentLegOriginTrack, legDestTrack, true, pathOptions)
                                  ?? pathfinder.FindPath(currentLegOriginTrack, legDestTrack, false, pathOptions);
                    legPath = legFwdPath;
                    if (!isIntermediateSetOut)
                    {
                        DestinationReverseShovePlan bestDsLeg = null;
                        DestinationReverseShovePlan dsFwd;
                        if (pathfinder.TryFindDestinationReverseShovePlan(currentLegOriginTrack, true, null, projectedLength, legDestTrack, pathOptions, out dsFwd, 6, legFwdPath)
                            && Pathfinder.ShouldPreferDestinationReverseShoveOverForward(legFwdPath, dsFwd))
                        {
                            bestDsLeg = dsFwd;
                        }
                        DestinationReverseShovePlan dsRev;
                        if (pathfinder.TryFindDestinationReverseShovePlan(currentLegOriginTrack, false, null, projectedLength, legDestTrack, pathOptions, out dsRev, 6, legFwdPath)
                            && Pathfinder.ShouldPreferDestinationReverseShoveOverForward(legFwdPath, dsRev))
                        {
                            if (bestDsLeg == null || dsRev.EffectiveTotalDistance < bestDsLeg.EffectiveTotalDistance)
                                bestDsLeg = dsRev;
                        }
                        if (bestDsLeg != null)
                        {
                            legPath = bestDsLeg.ApproachPath;
                        }
                    }
                }

                if (legPath == null || !legPath.IsValid || legPath.Tracks == null || legPath.Tracks.Count < 2)
                {
                    statusMessage = string.Format("Leg {0}: Could not calculate a valid route to {1}!",
                        i + 1, req.DestinationStation.stationInfo != null ? req.DestinationStation.stationInfo.Name : "destination");
                    return false;
                }

                double legFee = (i == 0)
                    ? CalculateDispatchFee(legPath.TotalDistance, projectedMass)
                    : CalculateLegVariableFee(legPath.TotalDistance, projectedMass);

                totalFee += legFee;

                float legDwell = (req.DwellSeconds < 0f || req.DwellSeconds > 0f) ? req.DwellSeconds : 5.0f;
                validatedLegs.Add(new ItineraryLeg(
                    i,
                    currentLegOriginStation,
                    currentLegOriginTrack,
                    req.DestinationStation,
                    legDestTrack,
                    isAuto,
                    legPath.TotalDistance,
                    legFee,
                    legDwell,
                    i == 0 ? ItineraryLegStatus.EnRoute : ItineraryLegStatus.Pending,
                    req.SetOutCutCount));

                // Subtract trailing set-out cut length & mass for subsequent legs' pricing and arrival track sizing
                if (isIntermediateSetOut && projectedRemainingWagons.Count >= req.SetOutCutCount)
                {
                    for (int dropIdx = 0; dropIdx < req.SetOutCutCount; dropIdx++)
                    {
                        int tailIdx = projectedRemainingWagons.Count - 1;
                        var dropCar = projectedRemainingWagons[tailIdx];
                        projectedRemainingWagons.RemoveAt(tailIdx);
                        if (dropCar != null)
                        {
                            float carLen = dropCar.InterCouplerDistance > 0f ? dropCar.InterCouplerDistance : 15f;
                            float carMassTons = ((dropCar.massController != null && dropCar.massController.TotalMass > 0f) ? dropCar.massController.TotalMass : 40000f) / 1000f;
                            projectedLength = Mathf.Max(12f, projectedLength - carLen);
                            projectedMass = Mathf.Max(10f, projectedMass - carMassTons);
                        }
                    }
                }

                currentLegOriginStation = req.DestinationStation;
                currentLegOriginTrack = legDestTrack;
            }

            double playerMoney = Inventory.Instance != null ? Inventory.Instance.PlayerMoney : 0.0;
            if (playerMoney < totalFee)
            {
                statusMessage = string.Format("Insufficient funds for {0}-leg itinerary! Cost: ${1:N0} (Wallet: ${2:N0})",
                    validatedLegs.Count, totalFee, playerMoney);
                return false;
            }

            if (Inventory.Instance != null)
            {
                Inventory.Instance.RemoveMoney(totalFee);
            }

            TrainSpawner.ConfigureConsistCouplers(consist);
            bool isFirstLegRunAround = (firstTurnaroundPlan != null && firstTurnaroundPlan.Kind == TurnaroundKind.RunAround);

            for (int i = 0; i < consist.Count; i++)
            {
                var car = consist[i];
                if (car == null) continue;
                bool keepWagonHandbrake = isFirstLegRunAround && !AIEngineer.IsHeadEndTractionUnit(car, leadLoco);
                if (!keepWagonHandbrake)
                {
                    if (car.brakeSystem != null) car.brakeSystem.SetHandbrakePosition(0f, true);
                    BaseControlsOverrider controls = (car.SimController != null) ? car.SimController.controlsOverrider : car.GetComponent<BaseControlsOverrider>();
                    if (controls != null && controls.Handbrake != null) controls.Handbrake.Set(0f);
                }
                if (Main.Settings != null && Main.Settings.AIDamageImmunity) TrainSpawner.ApplyAIDamageImmunity(car, true);
                if (car.IsLoco) TrainSpawner.RemoveLocoZoneBlockers(car);
            }

            // CRITICAL INVARIANT [FLT-14]: Initialize trailing helper locomotives BEFORE connecting MU cables and BEFORE initializing leadLoco
            for (int i = 0; i < consist.Count; i++)
            {
                var car = consist[i];
                if (car != null && car.IsLoco && car != leadLoco)
                {
                    TrainSpawner.InitializeLocomotive(car, false);
                    var locoControls = (car.SimController != null) ? car.SimController.controlsOverrider : car.GetComponent<BaseControlsOverrider>();
                    if (locoControls != null)
                    {
                        if (locoControls.BrakeCutout != null) locoControls.BrakeCutout.Set(0f);
                        if (locoControls.IndependentBrake != null) locoControls.IndependentBrake.Set(0f);
                        if (locoControls.Handbrake != null) locoControls.Handbrake.Set(0f);
                    }
                }
            }

            for (int i = 0; i < consist.Count - 1; i++)
            {
                var carA = consist[i];
                var carB = consist[i + 1];
                if (carA != null && carB != null && carA.IsMultipleUnit && carB.IsMultipleUnit)
                {
                    TrainSpawner.ConnectMUCablesBetween(carA, carB);
                }
            }

            TrainSpawner.InitializeLocomotive(leadLoco, true);

            var firstLeg = validatedLegs[0];
            var engineer = leadLoco.gameObject.GetComponent<AIEngineer>() ?? leadLoco.gameObject.AddComponent<AIEngineer>();
            engineer.IsWorkerDriven = true;
            engineer.RegisterConsistCars(consist);
            engineer.CurrentPath = firstLegPath;
            engineer.DistanceToDestination = firstLegPath.TotalDistance;
            engineer.OriginStationName = firstLeg.OriginStation != null && firstLeg.OriginStation.stationInfo != null ? firstLeg.OriginStation.stationInfo.Name : "Yard";
            engineer.DestinationStationName = firstLeg.DestinationStation != null && firstLeg.DestinationStation.stationInfo != null ? firstLeg.DestinationStation.stationInfo.Name : "Destination";
            engineer.DestinationTrackName = firstLeg.DestinationTrack.name;
            engineer.IsStationDestination = false;
            engineer.IsTerminusDestination = true;

            float pullingReverser = IsPullingAlongLocoForward(leadLoco) ? 1.0f : -1.0f;
            if (!ApplyTurnaroundPlanToEngineer(engineer, firstTurnaroundPlan, pullingReverser))
            {
                engineer.SetLockedPullingReverser(pullingReverser);
            }
            // CRITICAL INVARIANT [AIE-23]: multi-leg re-attach must re-arm exactly like a fresh dispatch — this is the
            // path that fired the false takeover after a station dwell, because ResumeAIDriving was the only armer.
            engineer.BeginWorkerCoPilotSession();

            var leadLighting = AILocomotiveLighting.GetOrCreate(leadLoco, engineer);
            if (leadLighting != null)
            {
                leadLighting.UpdateLightingInstant();
            }

            engineer.OnTerminusArrival += HandleTaskTerminusArrival;
            TrafficManager.Instance.RegisterEngineer(engineer);

            var multiTask = new HaulTask(
                null,
                leadLoco,
                consist,
                validatedLegs,
                totalFee,
                econ.DispatchBaseFee,
                engineer);

            ActiveTasks.Add(multiTask);

            ShowToast(string.Format("Worker Train Dispatched (${0:N0}) for {1}-leg itinerary! Leg 1 -> {2}.",
                totalFee, validatedLegs.Count, engineer.DestinationStationName));

            if (Main.ModEntry != null && Main.ModEntry.Logger != null)
            {
                Main.ModEntry.Logger.Log(string.Format("[WorkerManager] Dispatched Multi-Leg Worker Itinerary ({0} legs, Cars: {1}, TotalFee: ${2:N0}, TotalDist: {3:F0}m).",
                    validatedLegs.Count, consist.Count, totalFee, multiTask.TotalRouteDistance));
            }

            statusMessage = "Worker Train successfully dispatched for multi-leg itinerary!";
            return true;
        }

        // CRITICAL INVARIANT [WRK-15]: Activate printed Draft itinerary sheets via DispatchWorkerForItinerary so upfront billing,
        // [WRK-13] turnaround planning, and [WRK-14] set-out validation match Comms Radio dispatch 1:1.
        public bool ActivateItinerarySheet(ItinerarySheet sheet, out string statusMessage)
        {
            statusMessage = string.Empty;
            if (sheet == null || sheet.Data == null)
            {
                statusMessage = "Invalid or empty itinerary sheet.";
                return false;
            }
            if (sheet.Status != ItinerarySheetStatus.Draft)
            {
                statusMessage = "This itinerary sheet has already been activated or closed.";
                return false;
            }

            var data = sheet.Data;
            if (data.LeadLocomotive == null)
            {
                statusMessage = "Assigned locomotive no longer exists.";
                return false;
            }
            if (data.Legs == null || data.Legs.Count == 0)
            {
                statusMessage = "Itinerary sheet contains no stops.";
                return false;
            }

            var legs = new List<ItineraryLeg>(data.Legs.Count);
            for (int i = 0; i < data.Legs.Count; i++)
            {
                var d = data.Legs[i];
                if (d == null || d.DestinationStation == null)
                {
                    statusMessage = string.Format("Leg {0} is missing a destination station.", i + 1);
                    return false;
                }
                legs.Add(new ItineraryLeg(
                    i,
                    null,
                    null,
                    d.DestinationStation,
                    d.IsAutoSelectedTrack ? null : d.DestinationTrack,
                    d.IsAutoSelectedTrack,
                    d.EstimatedDistance,
                    d.EstimatedFee,
                    d.DwellSeconds,
                    ItineraryLegStatus.Pending,
                    d.SetOutCutCount));
            }

            if (!DispatchWorkerForItinerary(data.LeadLocomotive, legs, out statusMessage, data.PrecomputedFirstLegPlan, data.PrecomputedFirstLegAutoTrack))
            {
                return false;
            }

            HaulTask startedTask = GetActiveTask(data.LeadLocomotive);
            sheet.MarkActivated(startedTask);
            return true;
        }

        /// <summary>
        /// Looks up an active task governing the specified locomotive or consist.
        /// </summary>
        public HaulTask GetActiveTask(TrainCar loco)
        {
            if (loco == null) return null;
            for (int i = 0; i < ActiveTasks.Count; i++)
            {
                var task = ActiveTasks[i];
                if (task != null && (task.LeadLocomotive == loco || (task.Consist != null && task.Consist.Contains(loco))))
                {
                    return task;
                }
            }
            return null;
        }

        /// <summary>
        /// Cancels an active worker haul, immediately halting the train and returning control to the player.
        /// </summary>
        // CRITICAL INVARIANT [COMPAT]: Cleanly unregister AIDamageImmunity and LocoSim components upon worker handover/cancellation (See GRAVEYARD.md)
        private static void RestorePlayerConsistDamageVulnerability(HaulTask task, IList<TrainCar> extraCars = null)
        {
            if (task == null) return;

            if (task.LeadLocomotive != null)
            {
                TrainSpawner.ApplyAIDamageImmunity(task.LeadLocomotive, false);
                AITraffic.Compat.AIDamageImmunityPatches.UnregisterAISimComponents(task.LeadLocomotive);

                if (task.LeadLocomotive.trainset != null && task.LeadLocomotive.trainset.cars != null)
                {
                    var trainsetCars = task.LeadLocomotive.trainset.cars;
                    for (int i = 0; i < trainsetCars.Count; i++)
                    {
                        var c = trainsetCars[i];
                        if (c != null)
                        {
                            TrainSpawner.ApplyAIDamageImmunity(c, false);
                            AITraffic.Compat.AIDamageImmunityPatches.UnregisterAISimComponents(c);
                        }
                    }
                }
            }

            if (task.Consist != null)
            {
                for (int i = 0; i < task.Consist.Count; i++)
                {
                    var c = task.Consist[i];
                    if (c != null)
                    {
                        TrainSpawner.ApplyAIDamageImmunity(c, false);
                        AITraffic.Compat.AIDamageImmunityPatches.UnregisterAISimComponents(c);
                    }
                }
            }

            if (extraCars != null)
            {
                for (int i = 0; i < extraCars.Count; i++)
                {
                    var c = extraCars[i];
                    if (c != null)
                    {
                        TrainSpawner.ApplyAIDamageImmunity(c, false);
                        AITraffic.Compat.AIDamageImmunityPatches.UnregisterAISimComponents(c);
                    }
                }
            }
        }

        // CRITICAL INVARIANT [WRK-03]: Completely destroy AILocomotiveLighting, remove ConsistEOTMarker, and restore trailing MU BrakeCutout upon worker cancellation or arrival handover (See GRAVEYARD.md)
        private static void CleanupWorkerConsistComponents(HaulTask task, IList<TrainCar> extraCars = null)
        {
            if (task == null) return;

            if (task.LeadLocomotive != null)
            {
                var leadLighting = task.LeadLocomotive.GetComponent<AILocomotiveLighting>();
                if (leadLighting != null)
                {
                    leadLighting.Shutdown();
                    UnityEngine.Object.Destroy(leadLighting);
                }
                ConsistEOTMarker.RemoveFromCar(task.LeadLocomotive);

                if (task.LeadLocomotive.trainset != null && task.LeadLocomotive.trainset.cars != null)
                {
                    var tsCars = task.LeadLocomotive.trainset.cars;
                    for (int i = 0; i < tsCars.Count; i++)
                    {
                        var c = tsCars[i];
                        if (c == null) continue;
                        var l = c.GetComponent<AILocomotiveLighting>();
                        if (l != null)
                        {
                            l.Shutdown();
                            UnityEngine.Object.Destroy(l);
                        }
                        ConsistEOTMarker.RemoveFromCar(c);
                    }
                }
            }

            if (task.Consist != null)
            {
                for (int i = 0; i < task.Consist.Count; i++)
                {
                    var c = task.Consist[i];
                    if (c == null) continue;
                    var l = c.GetComponent<AILocomotiveLighting>();
                    if (l != null)
                    {
                        l.Shutdown();
                        UnityEngine.Object.Destroy(l);
                    }
                    ConsistEOTMarker.RemoveFromCar(c);
                }
            }

            if (extraCars != null)
            {
                for (int i = 0; i < extraCars.Count; i++)
                {
                    var c = extraCars[i];
                    if (c == null) continue;
                    var l = c.GetComponent<AILocomotiveLighting>();
                    if (l != null)
                    {
                        l.Shutdown();
                        UnityEngine.Object.Destroy(l);
                    }
                    ConsistEOTMarker.RemoveFromCar(c);
                }
            }
        }

        // CRITICAL INVARIANT [WRK-03, WRK-04, WRK-14]: Immediate per-car teardown for cars set out at intermediate yard tracks.
        // Removes EOT/lighting, restores damage vulnerability, drops active-task membership (freeing switch interlocking),
        // and records cars in DroppedCars so IsTrainCarInAnyWorkerTask preserves despawn/yard safety.
        public void CompleteConsistSetOutTeardown(AIEngineer engineer, List<TrainCar> keptConsist, List<TrainCar> droppedCars)
        {
            if (droppedCars != null)
            {
                for (int i = 0; i < droppedCars.Count; i++)
                {
                    var c = droppedCars[i];
                    if (c == null) continue;
                    AILocomotiveLighting.CleanupDetachedCarLighting(c);
                    TrainSpawner.ApplyAIDamageImmunity(c, false);
                    AITraffic.Compat.AIDamageImmunityPatches.UnregisterAISimComponents(c);
                }
            }

            HaulTask task = FindActiveTaskForEngineer(engineer);
            if (task == null) return;

            task.UpdateConsistList(keptConsist);
            task.RecordDroppedCars(droppedCars);
            if (task.CurrentLeg != null)
            {
                task.CurrentLeg.SetOutCompleted = true;
            }
            if (Main.Settings != null && Main.Settings.AIDamageImmunity && keptConsist != null)
            {
                for (int i = 0; i < keptConsist.Count; i++)
                {
                    if (keptConsist[i] != null) TrainSpawner.ApplyAIDamageImmunity(keptConsist[i], true);
                }
            }

            int dropCount = (droppedCars != null) ? droppedCars.Count : 0;
            task.StatusMessage = string.Format("Set out {0} car(s) — verifying brake pipe...", dropCount);

            if (Main.ModEntry != null && Main.ModEntry.Logger != null)
            {
                string locoId = task.LeadLocomotive != null ? ModCompatManager.GetCarId(task.LeadLocomotive) : "Consist";
                Main.ModEntry.Logger.Log(string.Format("[WorkerManager] Set-out teardown on '{0}': dropped {1} car(s), retained {2} car(s).",
                    locoId, dropCount, keptConsist != null ? keptConsist.Count : 0));
            }
        }

        public void OnConsistSetOutFinished(AIEngineer engineer, int droppedCount, int keptCount)
        {
            HaulTask task = FindActiveTaskForEngineer(engineer);
            if (task == null) return;

            bool isInfiniteHold = task.CurrentLeg != null && task.CurrentLeg.DwellSeconds < 0f;
            float dwell = (task.CurrentLeg != null && task.CurrentLeg.DwellSeconds > 0f)
                ? task.CurrentLeg.DwellSeconds
                : 5.0f;

            task.Status = HaulTaskStatus.WaypointDwell;
            task.WaypointDwellExpireTime = isInfiniteHold ? float.PositiveInfinity : (Time.time + dwell);
            task.HasBroadcastBlockedAlert = false;

            string stopName = (task.DestinationStation != null && task.DestinationStation.stationInfo != null)
                ? task.DestinationStation.stationInfo.Name
                : "Waypoint";
            string locoName = task.LeadLocomotive != null ? ModCompatManager.GetCarId(task.LeadLocomotive) : "Consist";

            if (isInfiniteHold)
            {
                task.StatusMessage = string.Format("Set out {0}c at {1} ({2}c left) - Engine Off (Radio Resume)",
                    droppedCount, stopName, keptCount);
                ShowToast(string.Format("AI Worker ({0}) set out {1} car(s) at {2} ({3} remaining). Engine shut down; awaiting Comms Radio Resume.",
                    locoName, droppedCount, stopName, keptCount), "[AI Worker Dispatcher]", 10f);
            }
            else
            {
                task.StatusMessage = string.Format("Set out {0}c at {1} ({2}c left, departing in {3:F0}s)",
                    droppedCount, stopName, keptCount, dwell);
                ShowToast(string.Format("AI Worker ({0}) set out {1} car(s) at {2} — proceeding with {3} car(s) in {4:F0}s.",
                    locoName, droppedCount, stopName, keptCount, dwell));
            }
        }

        public void NotifyWorkerSetOutClearanceBlocked(AIEngineer engineer, string reason)
        {
            HaulTask task = FindActiveTaskForEngineer(engineer);
            if (task == null) return;

            task.HasBroadcastBlockedAlert = true;
            string stopName = (task.DestinationStation != null && task.DestinationStation.stationInfo != null)
                ? task.DestinationStation.stationInfo.Name
                : "Waypoint";
            string locoId = task.LeadLocomotive != null ? ModCompatManager.GetCarId(task.LeadLocomotive) : "Consist";
            string msgReason = !string.IsNullOrEmpty(reason) ? reason : "Set-out cut fouls yard switch";

            task.StatusMessage = "Set-out hold: " + msgReason;
            ShowToast(
                string.Format("Worker {0} at {1} cannot uncouple: {2}. Nudge forward in Co-Pilot or open Comms Radio [AI WORKER].",
                    locoId, stopName, msgReason),
                "[AI Worker Alert]",
                12f,
                playWarningSound: true);
        }

        private static void SecureLocomotiveShutdown(TrainCar loco)
        {
            if (loco == null) return;

            var controls = loco.GetComponent<BaseControlsOverrider>();
            if (controls == null && loco.SimController != null)
            {
                controls = loco.SimController.controlsOverrider;
            }
            if (controls != null)
            {
                if (controls.Throttle != null) controls.Throttle.Set(0.0f);
                if (controls.DynamicBrake != null) controls.DynamicBrake.Set(0.0f);
                if (controls.Brake != null) controls.Brake.Set(1.0f);
                if (controls.IndependentBrake != null) controls.IndependentBrake.Set(1.0f);
                if (controls.Reverser != null) controls.Reverser.Set(0.5f);
                if (controls.Starter != null) controls.Starter.Set(0.0f);
                if (controls.PowerOff != null) controls.PowerOff.Set(1.0f);
                if (controls.HeadlightsFront != null) controls.HeadlightsFront.Set(0.4f);
                if (controls.HeadlightsRear != null) controls.HeadlightsRear.Set(0.4f);
                if (controls.CabLight != null) controls.CabLight.Set(0.0f);
                if (controls.IndCabLight != null) controls.IndCabLight.Set(0.0f);
                if (controls.Wipers != null) controls.Wipers.Set(0.0f);
            }
            // CRITICAL INVARIANT [WRK-14] (D6): helpers get NO handbrake — the Lead Locomotive's single brake is the one-and-only consist brake.
        }

        public void CancelTask(HaulTask task)
        {
            if (task == null) return;

            try
            {
                // CRITICAL INVARIANT [WRK-07]: Compute pro-rated cancellation refund BEFORE destroying task.Engineer
                double refund = CalculateCancellationRefund(task);
                task.RefundedAmount = refund;
                if (refund > 0.0 && Inventory.Instance != null)
                {
                    Inventory.Instance.AddMoney(refund);
                }

                if (task.Legs != null)
                {
                    for (int i = task.CurrentLegIndex; i < task.Legs.Count; i++)
                    {
                        if (task.Legs[i] != null && task.Legs[i].Status != ItineraryLegStatus.Completed)
                        {
                            task.Legs[i].Status = ItineraryLegStatus.Cancelled;
                        }
                    }
                }

                // CRITICAL INVARIANT [WRK-12]: Drop any in-flight waypoint exit search so a late background result can never be adopted after cancellation.
                task.ClearAdvanceSearch();
                _exitRetryToastedTasks.Remove(task);

                bool leftUncoupledWagons = false;
                List<TrainCar> parkedSnapshot = null;
                if (task.Engineer != null)
                {
                    if (task.Engineer.RunAroundParkedCars != null && task.Engineer.RunAroundParkedCars.Count > 0)
                    {
                        parkedSnapshot = new List<TrainCar>(task.Engineer.RunAroundParkedCars);
                    }
                    if (task.Engineer.SetOutDroppedCars != null && task.Engineer.SetOutDroppedCars.Count > 0)
                    {
                        if (parkedSnapshot == null) parkedSnapshot = new List<TrainCar>();
                        for (int s = 0; s < task.Engineer.SetOutDroppedCars.Count; s++)
                        {
                            var sc = task.Engineer.SetOutDroppedCars[s];
                            if (sc != null && !parkedSnapshot.Contains(sc)) parkedSnapshot.Add(sc);
                        }
                    }
                    task.Engineer.OnTerminusArrival -= HandleTaskTerminusArrival;
                    leftUncoupledWagons = task.Engineer.AbortTurnaroundForCancel();
                    if (task.Engineer.AbortSetOutForCancel()) leftUncoupledWagons = true;
                    task.Engineer.EmergencyStop();
                    task.Engineer.ShutdownEngine();
                    TrafficManager.Instance.UnregisterEngineer(task.Engineer);
                    UnityEngine.Object.Destroy(task.Engineer);
                    task.Engineer = null;
                }
                else if (task.LeadLocomotive != null)
                {
                    var remEng = task.LeadLocomotive.GetComponent<AIEngineer>();
                    if (remEng != null)
                    {
                        if (remEng.RunAroundParkedCars != null && remEng.RunAroundParkedCars.Count > 0)
                        {
                            parkedSnapshot = new List<TrainCar>(remEng.RunAroundParkedCars);
                        }
                        if (remEng.SetOutDroppedCars != null && remEng.SetOutDroppedCars.Count > 0)
                        {
                            if (parkedSnapshot == null) parkedSnapshot = new List<TrainCar>();
                            for (int s = 0; s < remEng.SetOutDroppedCars.Count; s++)
                            {
                                var sc = remEng.SetOutDroppedCars[s];
                                if (sc != null && !parkedSnapshot.Contains(sc)) parkedSnapshot.Add(sc);
                            }
                        }
                        leftUncoupledWagons = remEng.AbortTurnaroundForCancel();
                        if (remEng.AbortSetOutForCancel()) leftUncoupledWagons = true;
                        remEng.EmergencyStop(false);
                        remEng.ShutdownEngine();
                        TrafficManager.Instance.UnregisterEngineer(remEng);
                        UnityEngine.Object.Destroy(remEng);
                    }
                }

                CleanupWorkerConsistComponents(task, parkedSnapshot);
                RestorePlayerConsistDamageVulnerability(task, parkedSnapshot);

                // Shut down engine/power/headlights and clamp handbrakes on lead + helper locomotives
                SecureLocomotiveShutdown(task.LeadLocomotive);
                if (task.Consist != null)
                {
                    for (int cIdx = 0; cIdx < task.Consist.Count; cIdx++)
                    {
                        var hCar = task.Consist[cIdx];
                        if (hCar != null && hCar != task.LeadLocomotive && hCar.IsLoco)
                        {
                            SecureLocomotiveShutdown(hCar);
                        }
                    }
                }

                task.Status = HaulTaskStatus.Cancelled;
                task.CompletedTime = Time.time;
                task.StatusMessage = refund > 0.0
                    ? string.Format("Cancelled by player (Refunded ${0:N0})", refund)
                    : "Cancelled by player";

                ActiveTasks.Remove(task);
                CompletedTasks.Add(task);
                ItinerarySheet.NotifyTaskFinished(task, false);

                string wagonNote = leftUncoupledWagons ? " Parked wagon remains secured with a handbrake." : string.Empty;
                if (refund > 0.0)
                {
                    ShowToast(string.Format("Worker Task cancelled. Refunded ${0:N0} to wallet. Control returned to player.{1}", refund, wagonNote));
                }
                else
                {
                    ShowToast(string.Format("Worker Task cancelled. Control returned to player.{0}", wagonNote));
                }

                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                {
                    Main.ModEntry.Logger.Log(string.Format("[WorkerManager] Cancelled worker task '{0}' (Paid: ${1:N0}, Refunded: ${2:N0}).",
                        task.Id, task.DispatchFee, refund));
                }
            }
            catch (Exception ex)
            {
                Debug.LogError(string.Format("[AITraffic] Error cancelling worker task: {0}", ex));
            }
        }

        /// <summary>
        /// Checks if a train car belongs to a currently ACTIVE AI worker haul task (completed tasks are player consists).
        /// Used by switch interlocking. Despawn/purge protection must keep using IsTrainCarInAnyWorkerTask.
        /// </summary>
        public static bool IsTrainCarInActiveWorkerTask(TrainCar car)
        {
            if (car == null || Instance == null) return false;

            if (Instance.ActiveTasks != null)
            {
                for (int i = 0; i < Instance.ActiveTasks.Count; i++)
                {
                    var task = Instance.ActiveTasks[i];
                    if (task == null) continue;
                    if (task.LeadLocomotive == car) return true;
                    if (task.Consist != null && task.Consist.Contains(car)) return true;
                    if (task.Engineer != null && task.Engineer.RunAroundParkedCars != null)
                    {
                        var parked = task.Engineer.RunAroundParkedCars;
                        for (int p = 0; p < parked.Count; p++)
                        {
                            if (parked[p] == car) return true;
                        }
                    }
                }
            }

            // CRITICAL INVARIANT [WRK-16]: a Standalone Run-Around Order consist must keep switch-interlocking and
            // ambient-classification parity with an active Worker Train for the whole maneuver.
            if (Instance.HasStandaloneRunAround(car)) return true;

            return false;
        }

        /// <summary>
        /// Checks if a train car belongs to any active or completed AI worker haul task.
        /// Used by despawn systems to strictly preserve player-owned trains and consists.
        /// </summary>
        public static bool IsTrainCarInAnyWorkerTask(TrainCar car)
        {
            if (car == null || Instance == null) return false;

            if (Instance.ActiveTasks != null)
            {
                for (int i = 0; i < Instance.ActiveTasks.Count; i++)
                {
                    var task = Instance.ActiveTasks[i];
                    if (task == null) continue;
                    if (task.LeadLocomotive == car) return true;
                    if (task.Consist != null && task.Consist.Contains(car)) return true;
                    if (task.DroppedCars != null && task.DroppedCars.Contains(car)) return true;
                    if (task.Engineer != null && task.Engineer.RunAroundParkedCars != null)
                    {
                        var parked = task.Engineer.RunAroundParkedCars;
                        for (int p = 0; p < parked.Count; p++)
                        {
                            if (parked[p] == car) return true;
                        }
                    }
                }
            }

            if (Instance.CompletedTasks != null)
            {
                for (int i = 0; i < Instance.CompletedTasks.Count; i++)
                {
                    var task = Instance.CompletedTasks[i];
                    if (task == null) continue;
                    if (task.LeadLocomotive == car) return true;
                    if (task.Consist != null && task.Consist.Contains(car)) return true;
                    if (task.DroppedCars != null && task.DroppedCars.Contains(car)) return true;
                }
            }

            // CRITICAL INVARIANT [WRK-16]: also protects the consist from despawn / orphan-purge / yard job refresh sweeps.
            if (Instance.HasStandaloneRunAround(car)) return true;

            return false;
        }

        /// <summary>
        /// Invoked when the AI engineer has brought the consist to a halt on the destination track.
        /// </summary>
        private void HandleTaskTerminusArrival(AIEngineer engineer)
        {
            HandleTaskTerminusArrival(engineer, null);
        }

        /// <summary>
        /// Shuts down the engine, secures the train with brakes, releases control to player, and shows a toast banner.
        /// </summary>
        private void HandleTaskTerminusArrival(AIEngineer engineer, HaulTask task)
        {
            HaulTask matchedTask = task;
            if (matchedTask == null)
            {
                if (engineer == null) return;
                for (int i = 0; i < ActiveTasks.Count; i++)
                {
                    if (ActiveTasks[i].Engineer == engineer || ActiveTasks[i].LeadLocomotive == engineer.TrainCar)
                    {
                        matchedTask = ActiveTasks[i];
                        break;
                    }
                }
            }

            if (matchedTask == null) return;

            try
            {
                if (matchedTask.CurrentLeg != null)
                {
                    matchedTask.CurrentLeg.Status = ItineraryLegStatus.Completed;
                }

                // CRITICAL INVARIANT [WRK-07]: Intermediate leg completion transitions to WaypointDwell without destroying AIEngineer or shutting down engine (unless DwellSeconds < 0f manual hold)
                if (matchedTask.HasRemainingLegs && matchedTask.Status != HaulTaskStatus.WaypointDwell)
                {
                    string stopName = matchedTask.DestinationStation != null && matchedTask.DestinationStation.stationInfo != null
                        ? matchedTask.DestinationStation.stationInfo.Name
                        : "Waypoint";
                    string locoName = matchedTask.LeadLocomotive != null ? ModCompatManager.GetCarId(matchedTask.LeadLocomotive) : "Consist";

                    // CRITICAL INVARIANT [WRK-14]: Execute intermediate rear-cut set-out before starting leg dwell timer
                    int setOutCount = (matchedTask.CurrentLeg != null && !matchedTask.CurrentLeg.SetOutCompleted)
                        ? matchedTask.CurrentLeg.SetOutCutCount
                        : 0;
                    if (setOutCount > 0 && engineer != null)
                    {
                        matchedTask.Status = HaulTaskStatus.WaypointDwell;
                        matchedTask.WaypointDwellExpireTime = float.PositiveInfinity;
                        if (engineer.InitiateConsistSetOut(setOutCount, matchedTask.DestinationTrack))
                        {
                            matchedTask.StatusMessage = string.Format("Setting out rear {0} car(s) at {1}...", setOutCount, stopName);
                            ShowToast(string.Format("AI Worker ({0}) arrived at {1} (Leg {2}/{3}) — setting out rear {4} car(s)...",
                                locoName, stopName, matchedTask.CurrentLegIndex + 1, matchedTask.Legs.Count, setOutCount));
                            return;
                        }
                        if (matchedTask.CurrentLeg != null)
                        {
                            matchedTask.CurrentLeg.SetOutCompleted = true;
                        }
                        ShowToast(string.Format("AI Worker ({0}) could not set out {1} car(s) at {2} (consist mismatch) — continuing dwell.",
                            locoName, setOutCount, stopName), "[AI Worker Alert]", 10f, playWarningSound: true);
                    }

                    bool isInfiniteHold = matchedTask.CurrentLeg != null && matchedTask.CurrentLeg.DwellSeconds < 0f;
                    float dwell = (matchedTask.CurrentLeg != null && matchedTask.CurrentLeg.DwellSeconds > 0f)
                        ? matchedTask.CurrentLeg.DwellSeconds
                        : 5.0f;
                    matchedTask.Status = HaulTaskStatus.WaypointDwell;
                    matchedTask.WaypointDwellExpireTime = isInfiniteHold ? float.PositiveInfinity : (Time.time + dwell);

                    if (isInfiniteHold)
                    {
                        if (engineer != null)
                        {
                            engineer.ShutdownEngine();
                        }
                        matchedTask.StatusMessage = string.Format("Holding at {0} (Leg {1}/{2}) - Engine Off (Radio Resume)",
                            stopName, matchedTask.CurrentLegIndex + 1, matchedTask.Legs.Count);
                        ShowToast(string.Format("AI Worker ({0}) reached waypoint {1} (Leg {2}/{3}). Engine shut down; awaiting Comms Radio Resume.",
                            locoName, stopName, matchedTask.CurrentLegIndex + 1, matchedTask.Legs.Count), "[AI Worker Dispatcher]", 10f);
                    }
                    else
                    {
                        matchedTask.StatusMessage = string.Format("Completed Leg {0}/{1} at {2} (dwelling {3:F0}s)",
                            matchedTask.CurrentLegIndex + 1, matchedTask.Legs.Count, stopName, dwell);

                        ShowToast(string.Format("AI Worker ({0}) reached waypoint {1} (Leg {2}/{3}). Proceeding in {4:F0}s...",
                            locoName, stopName, matchedTask.CurrentLegIndex + 1, matchedTask.Legs.Count, dwell));
                    }
                    return;
                }

                if (engineer != null)
                {
                    engineer.OnTerminusArrival -= HandleTaskTerminusArrival;
                    engineer.ShutdownEngine();
                }

                // Extra safety: make sure lead locomotive engine is shut down and brakes secured
                SecureLocomotiveShutdown(matchedTask.LeadLocomotive);

                // Also shut down helper locomotives in consist and clamp handbrakes
                if (matchedTask.Consist != null)
                {
                    foreach (var car in matchedTask.Consist)
                    {
                        if (car != null && car != matchedTask.LeadLocomotive && car.IsLoco)
                        {
                            SecureLocomotiveShutdown(car);
                        }
                    }
                }

                // Unregister and destroy AIEngineer component so control returns cleanly to player
                if (engineer != null)
                {
                    TrafficManager.Instance.UnregisterEngineer(engineer);
                    UnityEngine.Object.Destroy(engineer);
                    matchedTask.Engineer = null;
                }
                else if (matchedTask.LeadLocomotive != null)
                {
                    var remEng = matchedTask.LeadLocomotive.GetComponent<AIEngineer>();
                    if (remEng != null)
                    {
                        TrafficManager.Instance.UnregisterEngineer(remEng);
                        UnityEngine.Object.Destroy(remEng);
                    }
                }

                CleanupWorkerConsistComponents(matchedTask);
                RestorePlayerConsistDamageVulnerability(matchedTask);

                matchedTask.Status = HaulTaskStatus.Arrived;
                matchedTask.CompletedTime = Time.time;
                matchedTask.StatusMessage = "Consist delivered successfully!";

                ActiveTasks.Remove(matchedTask);
                CompletedTasks.Add(matchedTask);
                ItinerarySheet.NotifyTaskFinished(matchedTask, true);

                string destName = matchedTask.DestinationStation != null && matchedTask.DestinationStation.stationInfo != null
                    ? matchedTask.DestinationStation.stationInfo.Name
                    : "Destination";
                string trackName = matchedTask.DestinationTrack != null ? matchedTask.DestinationTrack.name : "Yard";
                string locoId = matchedTask.LeadLocomotive != null ? ModCompatManager.GetCarId(matchedTask.LeadLocomotive) : "Consist";

                string finishToast = string.Format("AI Worker completed! Train {0} delivered to {1} on track '{2}'. Engine shut down, control returned to player.",
                    locoId, destName, trackName);

                ShowToast(finishToast);

                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                {
                    Main.ModEntry.Logger.Log(string.Format("[WorkerManager] Completed haul task '{0}' ({1}) at {2} on track '{3}'.",
                        matchedTask.Id, locoId, destName, trackName));
                }
            }
            catch (Exception ex)
            {
                Debug.LogError(string.Format("[AITraffic] Error completing worker task: {0}", ex));
            }
        }

        private const int MaxAdvanceRouteSearches = 6;

        // CRITICAL INVARIANT [WRK-12]: Intermediate waypoint departure is fully non-blocking (Pathfinder.FindPathAsync only, never a synchronous FindPath on the main thread),
        // never gates on or swaps the destination track by occupancy (explicit tracks immutable [WRK-10]; destination occupancy is handled by arrival staging, the dest edge is exempt in Pathfinder),
        // preserves dead-end spur switchback ([WRK-02]) as an async second phase, and may re-latch ONLY auto-selected legs to a free [WRK-05] candidate after the stored track proved unroutable.
        // Returns true only when a departure was adopted this call. isPending == true means a background search is in flight or deliberately waiting (co-pilot standby / back-off): the caller must do nothing.
        private bool TryAdvanceToNextItineraryLeg(HaulTask task, out bool isPending)
        {
            isPending = false;
            if (task == null) return false;

            if (IsIntermediateAdvanceStructurallyImpossible(task))
            {
                task.ClearAdvanceSearch();
                return false;
            }

            int nextIdx = task.CurrentLegIndex + 1;
            var nextLeg = task.Legs[nextIdx];

            if (task.AdvanceTurnaroundTask != null)
            {
                if (task.AdvanceLegIndex != nextIdx)
                {
                    task.ClearAdvanceSearch();
                    isPending = true;
                    return false;
                }
                if (!task.AdvanceTurnaroundTask.IsCompleted)
                {
                    isPending = true;
                    return false;
                }
                return CompleteIntermediateTurnaroundSearch(task, nextIdx, nextLeg, out isPending);
            }

            if (task.AdvancePathTask != null)
            {
                if (task.AdvanceLegIndex != nextIdx)
                {
                    task.ClearAdvanceSearch();
                    isPending = true;
                    return false;
                }
                if (!task.AdvancePathTask.IsCompleted)
                {
                    isPending = true;
                    return false;
                }
                return CompleteIntermediateAdvanceSearch(task, nextIdx, nextLeg, out isPending);
            }

            return BeginIntermediateAdvanceSearch(task, nextIdx, nextLeg, out isPending);
        }

        private bool BeginIntermediateAdvanceSearch(HaulTask task, int nextIdx, ItineraryLeg nextLeg, out bool isPending)
        {
            isPending = false;

            // Co-pilot standby: wait silently for the player to re-engage (no search, no toast, no spin).
            if (task.Engineer.State == EngineState.CoPilotStandby)
            {
                isPending = true;
                return false;
            }

            RailTrack originTrack = GetCurrentTrack(task.LeadLocomotive) ?? nextLeg.OriginTrack;
            if (originTrack == null) return false;

            List<TrainCar> consist;
            float totalLen;
            float totalMass;
            GetConsistMetrics(task.LeadLocomotive, out consist, out totalLen, out totalMass);

            var candidates = new List<RailTrack>();
            RailTrack storedTrack = nextLeg.DestinationTrack;
            if (storedTrack != null)
            {
                candidates.Add(storedTrack);
            }
            if (storedTrack == null || nextLeg.IsAutoSelectedTrack)
            {
                // [WRK-05, WRK-14] tiered/proximity-sorted, zero pathfinding; require double-ended tracks when nextLeg is an intermediate set-out stop.
                bool nextRequiresDoubleEnded = (nextIdx < task.Legs.Count - 1 && nextLeg.SetOutCutCount > 0);
                var alternates = new List<RailTrack>();
                CollectWorkerArrivalCandidates(nextLeg.DestinationStation, totalLen, storedTrack, alternates, nextRequiresDoubleEnded);
                candidates.AddRange(alternates);
            }
            candidates.RemoveAll(c => c == null || c == originTrack);
            if (candidates.Count > MaxAdvanceRouteSearches)
            {
                candidates.RemoveRange(MaxAdvanceRouteSearches, candidates.Count - MaxAdvanceRouteSearches);
            }
            if (candidates.Count == 0) return false;

            task.ClearAdvanceSearch();
            task.AdvanceCandidates = candidates;
            task.AdvanceCandidateIndex = 0;
            task.AdvanceLegIndex = nextIdx;
            task.AdvanceOriginTrack = originTrack;
            task.AdvanceForward = GetPullingForwardOnTrack(task.LeadLocomotive, originTrack);
            LaunchAdvanceSearch(task, false);
            isPending = true;
            return false;
        }

        private void LaunchAdvanceSearch(HaulTask task, bool spurPhase)
        {
            RailTrack target = task.AdvanceCandidates[task.AdvanceCandidateIndex];
            task.AdvanceTargetTrack = target;
            task.AdvanceSpurPhase = spurPhase;

            var options = new PathfinderOptions
            {
                Requester = task.LeadLocomotive,
                RequesterTrainset = task.LeadLocomotive.trainset,
                PreferSpeedOverDistance = true,
                AvoidOccupiedTracks = true,
                StrictlyAvoidOccupied = true,
                PreventPlayerOvertake = false,
                MaxSearchDistance = 5000000f
            };

            RailTrack startTrack = task.AdvanceOriginTrack;
            bool startForward = task.AdvanceForward;
            if (spurPhase)
            {
                options.ExcludedTracks = new HashSet<RailTrack> { task.AdvanceOriginTrack };
                startTrack = task.AdvanceSpurStem;
                startForward = task.AdvanceSpurStemForward;
            }

            // [RGR-03]/[AIE-16]: FindPathAsync captures all main-thread snapshots (EnsureOptionsSnapshots) before Task.Run.
            task.AdvancePathTask = Pathfinder.FindPathAsync(startTrack, target, startForward, options);
        }

        private bool CompleteIntermediateAdvanceSearch(HaulTask task, int nextIdx, ItineraryLeg nextLeg, out bool isPending)
        {
            isPending = false;

            var searchTask = task.AdvancePathTask;
            RailPath path = null;
            if (searchTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
            {
                path = searchTask.Result;
            }
            else if (Main.IsDebugLoggingEnabled)
            {
                Main.LogDebug(string.Format("[WorkerManager] Async waypoint exit search ended with status {0}.", searchTask.Status));
            }
            task.AdvancePathTask = null;

            if (task.Engineer.State == EngineState.CoPilotStandby)
            {
                task.ClearAdvanceSearch();
                isPending = true;
                return false;
            }

            RailTrack target = task.AdvanceTargetTrack;
            RailTrack currentTrack = GetCurrentTrack(task.LeadLocomotive);
            bool stateValid = task.Status == HaulTaskStatus.WaypointDwell
                && task.AdvanceLegIndex == nextIdx
                && target != null
                && (currentTrack == null || currentTrack == task.AdvanceOriginTrack)
                && GetPullingForwardOnTrack(task.LeadLocomotive, task.AdvanceOriginTrack) == task.AdvanceForward;
            if (!stateValid)
            {
                task.ClearAdvanceSearch();
                task.WaypointDwellExpireTime = Time.time + 1f;
                isPending = true;
                return false;
            }

            bool pathOk = path != null && path.IsValid && path.Tracks != null && path.Tracks.Count >= 2
                && path.Tracks[path.Tracks.Count - 1] == target;
            if (pathOk)
            {
                bool allowDestShove = !(task.CurrentLegIndex + 1 < task.Legs.Count - 1 && nextLeg.SetOutCutCount > 0);
                if (!task.AdvanceSpurPhase && CanAttemptShorterTurnaround(task.LeadLocomotive, task.AdvanceOriginTrack, path, allowDestShove))
                {
                    task.AdvancePendingForwardPath = path;
                    LaunchIntermediateTurnaroundSearch(task, true, path);
                    isPending = true;
                    return false;
                }
                return AdoptIntermediateAdvancePath(task, nextIdx, nextLeg, target, path);
            }

            // Failure of forward search: if light-engine/MU-only, jump directly to async turnaround (LightEngineFlip) before SpurEscape
            List<TrainCar> liveConsistCheck;
            float liveLenCheck, liveMassCheck;
            GetConsistMetrics(task.LeadLocomotive, out liveConsistCheck, out liveLenCheck, out liveMassCheck);
            bool hasAnyWagonNow = false;
            if (liveConsistCheck != null)
            {
                for (int w = 0; w < liveConsistCheck.Count; w++)
                {
                    if (liveConsistCheck[w] != null && !AIEngineer.IsHeadEndTractionUnit(liveConsistCheck[w], task.LeadLocomotive))
                    {
                        hasAnyWagonNow = true;
                        break;
                    }
                }
            }

            // Failure of the forward (pulling) search: try the dead-end spur escape once per episode for wagon consists ([WRK-02]).
            if (hasAnyWagonNow && !task.AdvanceSpurPhase)
            {
                if (!task.AdvanceSpurResolved)
                {
                    task.AdvanceSpurResolved = true;
                    Junction rearSwitch;
                    RailTrack stemTrack;
                    bool stemForward;
                    task.AdvanceSpurAvailable = TryResolveWorkerSpurEscape(
                        task.AdvanceOriginTrack, task.AdvanceForward, task.LeadLocomotive,
                        out rearSwitch, out stemTrack, out stemForward)
                        && stemTrack != null && stemTrack.curve != null && stemTrack.curve.length >= liveLenCheck + 22f;
                    if (task.AdvanceSpurAvailable)
                    {
                        task.AdvanceSpurSwitch = rearSwitch;
                        task.AdvanceSpurStem = stemTrack;
                        task.AdvanceSpurStemForward = stemForward;
                    }
                }
                if (task.AdvanceSpurAvailable)
                {
                    LaunchAdvanceSearch(task, true);
                    isPending = true;
                    return false;
                }
            }

            // Next candidate immediately (no 15s wait between candidate attempts).
            task.AdvanceCandidateIndex++;
            if (task.AdvanceCandidates != null && task.AdvanceCandidateIndex < task.AdvanceCandidates.Count)
            {
                LaunchAdvanceSearch(task, false);
                isPending = true;
                return false;
            }

            // All forward/spur candidates exhausted: launch non-blocking async Package 5 turnaround search ([WRK-12, WRK-13])
            if (!task.AdvanceTurnaroundPhase && task.AdvanceCandidates != null && task.AdvanceCandidates.Count > 0)
            {
                task.AdvanceTurnaroundPhase = true;
                task.AdvanceCandidateIndex = 0;
                LaunchIntermediateTurnaroundSearch(task, true);
                isPending = true;
                return false;
            }

            // All candidates exhausted: transient failure; caller applies [WRK-11] 15s hold.
            task.ClearAdvanceSearch();
            return false;
        }

        private void LaunchIntermediateTurnaroundSearch(HaulTask task, bool allowOriginRunAround, RailPath existingForwardPath = null)
        {
            RailTrack target = task.AdvanceCandidates[task.AdvanceCandidateIndex];
            task.AdvanceTargetTrack = target;

            List<TrainCar> consist;
            float totalLen, totalMass;
            GetConsistMetrics(task.LeadLocomotive, out consist, out totalLen, out totalMass);
            bool hasAnyWagon = false;
            if (consist != null)
            {
                for (int i = 0; i < consist.Count; i++)
                {
                    if (consist[i] != null && !AIEngineer.IsHeadEndTractionUnit(consist[i], task.LeadLocomotive))
                    {
                        hasAnyWagon = true;
                        break;
                    }
                }
            }
            task.AdvanceConsistCount = (consist != null) ? consist.Count : 0;
            task.AdvanceConsistHadWagons = hasAnyWagon;

            var options = new PathfinderOptions
            {
                Requester = task.LeadLocomotive,
                RequesterTrainset = task.LeadLocomotive.trainset,
                ConsistLength = Mathf.Max(12f, totalLen),
                PreferSpeedOverDistance = true,
                AvoidOccupiedTracks = true,
                StrictlyAvoidOccupied = true,
                PreventPlayerOvertake = false,
                MaxSearchDistance = 5000000f
            };

            bool allowLegDestShove = true;
            if (task.Legs != null && task.AdvanceLegIndex >= 0 && task.AdvanceLegIndex < task.Legs.Count - 1)
            {
                allowLegDestShove = (task.Legs[task.AdvanceLegIndex].SetOutCutCount <= 0);
            }
            task.AdvanceTurnaroundTask = BeginAsyncWorkerTurnaroundSearch(
                task.LeadLocomotive, task.AdvanceOriginTrack, target, options, allowOriginRunAround, existingForwardPath, allowLegDestShove);
        }

        private bool CompleteIntermediateTurnaroundSearch(HaulTask task, int nextIdx, ItineraryLeg nextLeg, out bool isPending)
        {
            isPending = false;
            var searchTask = task.AdvanceTurnaroundTask;
            TurnaroundPlan plan = null;
            if (searchTask != null && searchTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
            {
                plan = searchTask.Result;
            }
            task.AdvanceTurnaroundTask = null;
            RailPath pendingFwd = task.AdvancePendingForwardPath;
            task.AdvancePendingForwardPath = null;

            if (task.Engineer.State == EngineState.CoPilotStandby)
            {
                task.ClearAdvanceSearch();
                isPending = true;
                return false;
            }

            List<TrainCar> liveConsist;
            float liveLen, liveMass;
            GetConsistMetrics(task.LeadLocomotive, out liveConsist, out liveLen, out liveMass);
            bool liveHasWagons = false;
            if (liveConsist != null)
            {
                for (int i = 0; i < liveConsist.Count; i++)
                {
                    if (liveConsist[i] != null && !AIEngineer.IsHeadEndTractionUnit(liveConsist[i], task.LeadLocomotive))
                    {
                        liveHasWagons = true;
                        break;
                    }
                }
            }

            RailTrack target = task.AdvanceTargetTrack;
            RailTrack currentTrack = GetCurrentTrack(task.LeadLocomotive);
            bool consistUnchanged = (task.AdvanceConsistCount < 0 || (liveConsist != null && liveConsist.Count == task.AdvanceConsistCount && liveHasWagons == task.AdvanceConsistHadWagons));
            bool stateValid = task.Status == HaulTaskStatus.WaypointDwell
                && task.AdvanceLegIndex == nextIdx
                && target != null
                && consistUnchanged
                && (currentTrack == null || currentTrack == task.AdvanceOriginTrack)
                && GetPullingForwardOnTrack(task.LeadLocomotive, task.AdvanceOriginTrack) == task.AdvanceForward;

            if (!stateValid)
            {
                task.ClearAdvanceSearch();
                task.WaypointDwellExpireTime = Time.time + 1f;
                isPending = true;
                return false;
            }

            RailPath effPath = (plan != null) ? plan.EffectiveDeparturePath : null;
            bool destMatchOk = (plan != null && plan.DestinationReverseShove != null)
                ? (plan.DestinationReverseShove.DestTrack == target && Pathfinder.IsPathContiguous(plan.DestinationReverseShove.ShovePath))
                : (effPath != null && effPath.Tracks != null && effPath.Tracks.Count >= 2 && effPath.Tracks[effPath.Tracks.Count - 1] == target);
            bool planOk = plan != null && effPath != null && effPath.IsValid && effPath.Tracks != null && effPath.Tracks.Count >= 2
                && destMatchOk;
            bool hasValidPendingFwd = (pendingFwd != null && pendingFwd.IsValid && pendingFwd.Tracks != null && pendingFwd.Tracks.Count >= 2
                && pendingFwd.Tracks[pendingFwd.Tracks.Count - 1] == target);

            // Main-thread bogie switch-clearance safety gate for Run-Around: re-launch with allowOriginRunAround: false
            // so ReverseShoveSwitchback / ReverseShoveToLoop can still optimize (retaining pendingFwd fallback if no shove qualifies).
            if (planOk && plan.Kind == TurnaroundKind.RunAround && plan.RunAround != null)
            {
                if (!AIEngineer.AreConsistBogiesClearOfRunAroundSwitches(liveConsist, plan.RunAround))
                {
                    if (hasValidPendingFwd)
                    {
                        task.AdvancePendingForwardPath = pendingFwd;
                        LaunchIntermediateTurnaroundSearch(task, allowOriginRunAround: false, existingForwardPath: pendingFwd);
                    }
                    else
                    {
                        LaunchIntermediateTurnaroundSearch(task, allowOriginRunAround: false);
                    }
                    isPending = true;
                    return false;
                }
            }

            if (!planOk && hasValidPendingFwd)
            {
                plan = new TurnaroundPlan
                {
                    Kind = TurnaroundKind.None,
                    OriginTrack = task.AdvanceOriginTrack,
                    PullingForwardOnOrigin = task.AdvanceForward,
                    DirectPath = pendingFwd
                };
                effPath = pendingFwd;
                planOk = true;
            }

            if (planOk)
            {
                RailTrack originTrack = task.AdvanceOriginTrack;
                task.ClearAdvanceSearch();

                // Sync live consist, damage immunity, and engineer consist list in case cars changed at waypoint
                task.UpdateConsistList(liveConsist);
                task.Engineer.RegisterConsistCars(liveConsist);
                if (Main.Settings != null && Main.Settings.AIDamageImmunity && liveConsist != null)
                {
                    for (int c = 0; c < liveConsist.Count; c++)
                    {
                        if (liveConsist[c] != null) TrainSpawner.ApplyAIDamageImmunity(liveConsist[c], true);
                    }
                }

                nextLeg.OriginTrack = originTrack;
                if (nextLeg.OriginStation == null)
                {
                    nextLeg.OriginStation = GetNearestStation(task.LeadLocomotive.transform.position);
                }
                if (nextLeg.DestinationTrack == null || (nextLeg.IsAutoSelectedTrack && nextLeg.DestinationTrack != target))
                {
                    nextLeg.DestinationTrack = target;
                }

                task.CurrentLegIndex = nextIdx;
                nextLeg.RouteDistance = effPath.TotalDistance;
                nextLeg.Status = ItineraryLegStatus.EnRoute;
                task.Status = HaulTaskStatus.EnRoute;
                task.WaypointDwellExpireTime = 0f;

                string origName = nextLeg.OriginStation != null && nextLeg.OriginStation.stationInfo != null
                    ? nextLeg.OriginStation.stationInfo.Name : "Waypoint";
                string destName = nextLeg.DestinationStation.stationInfo != null
                    ? nextLeg.DestinationStation.stationInfo.Name : "Destination";
                string label = GetTurnaroundPreviewLabel(plan);
                task.StatusMessage = string.Format("Leg {0}/{1}: {2} -> {3}",
                    nextIdx + 1, task.Legs.Count, !string.IsNullOrEmpty(label) ? label : "En route", destName);

                float pullingReverser = IsPullingAlongLocoForward(task.LeadLocomotive) ? 1.0f : -1.0f;
                // Pass plan & actualOriginTrack directly into AssignNextItineraryLeg so handbrakes, _originYardId,
                // BeginWorkerCoPilotSession, and EnsureEngineRunning execute in atomic order.
                task.Engineer.AssignNextItineraryLeg(
                    effPath, origName, destName, target.name, pullingReverser,
                    null, null, 0, plan, originTrack);

                var lighting = AILocomotiveLighting.GetOrCreate(task.LeadLocomotive, task.Engineer);
                if (lighting != null) lighting.UpdateLightingInstant();

                ShowToast(string.Format("AI Worker departing {0} -> {1} (Leg {2}/{3}) via {4}.",
                    origName, destName, nextIdx + 1, task.Legs.Count, !string.IsNullOrEmpty(label) ? label : target.name));
                return true;
            }

            // Try next candidate track with async turnaround (capped at 2 candidates to stay lean)
            task.AdvanceCandidateIndex++;
            if (task.AdvanceCandidates != null && task.AdvanceCandidateIndex < Mathf.Min(task.AdvanceCandidates.Count, 2))
            {
                LaunchIntermediateTurnaroundSearch(task, true);
                isPending = true;
                return false;
            }

            task.ClearAdvanceSearch();
            return false;
        }

        private bool AdoptIntermediateAdvancePath(HaulTask task, int nextIdx, ItineraryLeg nextLeg, RailTrack destTrack, RailPath routePath)
        {
            RailTrack originTrack = task.AdvanceOriginTrack;

            Junction spurSwitch = null;
            RailTrack spurStemTrack = null;
            byte spurMainlineBranch = 0;
            if (task.AdvanceSpurPhase)
            {
                spurSwitch = task.AdvanceSpurSwitch;
                spurStemTrack = task.AdvanceSpurStem;
                Junction verifyJunc;
                byte mainBr = 0;
                if (SignalRegistry.TryGetSwitchBetweenTracks(spurStemTrack, routePath.Tracks[1], out verifyJunc, out mainBr))
                {
                    spurMainlineBranch = mainBr;
                }
            }
            task.ClearAdvanceSearch();

            List<TrainCar> liveConsist;
            float liveLen, liveMass;
            GetConsistMetrics(task.LeadLocomotive, out liveConsist, out liveLen, out liveMass);
            task.UpdateConsistList(liveConsist);
            task.Engineer.RegisterConsistCars(liveConsist);
            if (Main.Settings != null && Main.Settings.AIDamageImmunity && liveConsist != null)
            {
                for (int c = 0; c < liveConsist.Count; c++)
                {
                    if (liveConsist[c] != null) TrainSpawner.ApplyAIDamageImmunity(liveConsist[c], true);
                }
            }

            nextLeg.OriginTrack = originTrack;
            if (nextLeg.OriginStation == null)
            {
                nextLeg.OriginStation = GetNearestStation(task.LeadLocomotive.transform.position);
            }

            // [WRK-10]: explicit tracks are never mutated; only null / auto-selected legs may latch the track that was actually routed.
            if (nextLeg.DestinationTrack == null || (nextLeg.IsAutoSelectedTrack && nextLeg.DestinationTrack != destTrack))
            {
                nextLeg.DestinationTrack = destTrack;
            }

            task.CurrentLegIndex = nextIdx;
            nextLeg.RouteDistance = routePath.TotalDistance;
            nextLeg.Status = ItineraryLegStatus.EnRoute;
            task.Status = HaulTaskStatus.EnRoute;
            task.WaypointDwellExpireTime = 0f;

            string origName = nextLeg.OriginStation != null && nextLeg.OriginStation.stationInfo != null
                ? nextLeg.OriginStation.stationInfo.Name : "Waypoint";
            string destName = nextLeg.DestinationStation.stationInfo != null
                ? nextLeg.DestinationStation.stationInfo.Name : "Destination";
            task.StatusMessage = string.Format("Leg {0}/{1}: En route to {2}",
                nextIdx + 1, task.Legs.Count, destName);

            float pullingReverser = IsPullingAlongLocoForward(task.LeadLocomotive) ? 1.0f : -1.0f;
            task.Engineer.AssignNextItineraryLeg(
                routePath, origName, destName, destTrack.name, pullingReverser,
                spurSwitch, spurStemTrack, spurMainlineBranch, null, originTrack);

            var lighting = AILocomotiveLighting.GetOrCreate(task.LeadLocomotive, task.Engineer);
            if (lighting != null) lighting.UpdateLightingInstant();

            ShowToast(string.Format("AI Worker departing {0} -> {1} (Leg {2}/{3}) on track '{4}'.",
                origName, destName, nextIdx + 1, task.Legs.Count, destTrack.name));
            return true;
        }

        // Verbatim steps 2-3 of FindWorkerRouteWithSpurEscape ([WRK-02], O(1) originTrack junction check first per [WRK-06]); pathfinding-free, so it is safe on the main thread.
        internal bool TryResolveWorkerSpurEscape(
            RailTrack originTrack, bool forwardOnTrack, TrainCar leadLoco,
            out Junction rearSwitchOut, out RailTrack stemTrackOut, out bool stemForwardTowardSwitch)
        {
            rearSwitchOut = null;
            stemTrackOut = null;
            stemForwardTowardSwitch = true;
            if (originTrack == null || RailGraph.Instance == null) return false;
            if (!RailGraph.Instance.IsInitialized) RailGraph.Instance.Initialize();

            var originEdge = RailGraph.Instance.GetEdge(originTrack);
            if (originEdge == null) return false;

            RailNode forwardNode = forwardOnTrack ? originEdge.ToNode : originEdge.FromNode;
            RailNode rearNode = forwardOnTrack ? originEdge.FromNode : originEdge.ToNode;
            if (forwardNode == null || rearNode == null || !forwardNode.IsDeadEnd) return false;

            Junction RearSwitch = null;
            Junction[] allJunctions = new Junction[] { originTrack.inJunction, originTrack.outJunction };
            for (int pass = 0; pass < 2 && RearSwitch == null; pass++)
            {
                if (pass == 1)
                {
                    allJunctions = UnityEngine.Object.FindObjectsOfType<Junction>();
                    if (allJunctions == null) break;
                }

                for (int i = 0; i < allJunctions.Length; i++)
                {
                    var j = allJunctions[i];
                    if (j == null || j.inBranch == null || j.inBranch.track == null || j.outBranches == null || j.outBranches.Count < 2)
                        continue;

                    bool matchesOutBranch = false;
                    for (int b = 0; b < j.outBranches.Count; b++)
                    {
                        if (j.outBranches[b] != null && j.outBranches[b].track == originTrack)
                        {
                            matchesOutBranch = true;
                            break;
                        }
                    }

                    if (matchesOutBranch)
                    {
                        float distToRear = Vector3.Distance(j.transform.position, rearNode.Position);
                        float distToFwd = Vector3.Distance(j.transform.position, forwardNode.Position);
                        if (distToRear <= distToFwd)
                        {
                            RearSwitch = j;
                            break;
                        }
                    }
                }
            }

            if (RearSwitch == null) return false;

            RailTrack candidateStem = RearSwitch.inBranch.track;
            var stemEdge = RailGraph.Instance.GetEdge(candidateStem);
            if (stemEdge == null || stemEdge.FromNode == null || stemEdge.ToNode == null) return false;

            Trainset reqTs = (leadLoco != null) ? leadLoco.trainset : null;
            if (RailGraph.Instance.IsTrackOccupied(candidateStem, null, reqTs) ||
                SignalRegistry.IsTrackOccupiedByPlayer(candidateStem, reqTs))
            {
                return false;
            }

            float dToNode = Vector3.Distance(stemEdge.ToNode.Position, RearSwitch.transform.position);
            float dFromNode = Vector3.Distance(stemEdge.FromNode.Position, RearSwitch.transform.position);
            stemForwardTowardSwitch = (dToNode <= dFromNode);
            rearSwitchOut = RearSwitch;
            stemTrackOut = candidateStem;
            return true;
        }

        /// <summary>
        /// Returns the first active worker task that currently has a pre-evaluated 30s blocked-track alert pending.
        /// </summary>
        public HaulTask GetFirstAlertingTask()
        {
            for (int i = 0; i < ActiveTasks.Count; i++)
            {
                var t = ActiveTasks[i];
                if (t != null && t.HasPendingBlockedAlert)
                {
                    return t;
                }
            }
            return null;
        }

        public bool ResumeWorkerTask(HaulTask task)
        {
            if (task == null || task.LeadLocomotive == null) return false;
            string locoId = ModCompatManager.GetCarId(task.LeadLocomotive);

            if (task.Status == HaulTaskStatus.WaypointDwell)
            {
                // CRITICAL INVARIANT [WRK-14]: While an intermediate set-out is active, radio Resume re-engages set-out clearance/Co-Pilot instead of skipping the drop.
                if (task.Engineer != null && task.Engineer.IsSetOutActive)
                {
                    task.HasBroadcastBlockedAlert = false;
                    if (task.Engineer.State == EngineState.CoPilotStandby)
                    {
                        task.Engineer.ResumeAIDriving(true);
                    }
                    else
                    {
                        task.Engineer.Resume();
                        ShowToast(string.Format("AI Worker ({0}) resuming intermediate set-out.", locoId));
                    }
                    return true;
                }

                // CRITICAL INVARIANT [WRK-11]: Manual resume failure keeps the task alive in a 15s exit retry hold
                if (IsIntermediateAdvanceStructurallyImpossible(task))
                {
                    _exitRetryToastedTasks.Remove(task);
                    CancelTask(task);
                    return false;
                }
                // CRITICAL INVARIANT [WRK-12]: Departure kickoff is gated while in co-pilot standby, so a radio resume must re-engage the AI driver first.
                if (task.Engineer != null && task.Engineer.State == EngineState.CoPilotStandby)
                {
                    task.Engineer.ResumeAIDriving(true);
                }
                _exitRetryToastedTasks.Remove(task); // fresh toast: explicit feedback on manual resume
                task.WaypointDwellExpireTime = 0f;
                bool resumeAdvancePending;
                if (TryAdvanceToNextItineraryLeg(task, out resumeAdvancePending))
                {
                    _exitRetryToastedTasks.Remove(task);
                    return true;
                }
                if (resumeAdvancePending)
                {
                    return true; // search in flight (non-blocking); Update() adopts or holds on completion
                }
                if (IsIntermediateAdvanceStructurallyImpossible(task))
                {
                    _exitRetryToastedTasks.Remove(task);
                    CancelTask(task);
                    return false;
                }
                HoldIntermediateForExitRetry(task);
                return false;
            }

            if (task.Engineer != null)
            {
                task.HasBroadcastBlockedAlert = false;
                if (task.Engineer.State == EngineState.CoPilotStandby)
                {
                    task.Engineer.ResumeAIDriving(true);
                }
                else
                {
                    task.Engineer.Resume();
                }
                string destName = (task.DestinationStation != null && task.DestinationStation.stationInfo != null)
                    ? task.DestinationStation.stationInfo.Name
                    : "Destination";
                task.StatusMessage = "En route to " + destName;
                if (task.Engineer.State != EngineState.CoPilotStandby)
                {
                    ShowToast(string.Format("AI Worker ({0}) resuming run to {1}.", locoId, destName));
                }
                return true;
            }
            return false;
        }

        // CRITICAL INVARIANT [WRK-11]: Non-destructive intermediate exit retry (15s), one toast per hold episode, structural failures still cancel
        private readonly HashSet<HaulTask> _exitRetryToastedTasks = new HashSet<HaulTask>();

        private static bool IsIntermediateAdvanceStructurallyImpossible(HaulTask task)
        {
            if (task == null || task.LeadLocomotive == null || task.Engineer == null || !task.HasRemainingLegs)
                return true;
            int nextIdx = task.CurrentLegIndex + 1;
            if (task.Legs == null || nextIdx < 0 || nextIdx >= task.Legs.Count)
                return true;
            var nextLeg = task.Legs[nextIdx];
            return nextLeg == null || nextLeg.DestinationStation == null;
        }

        private void HoldIntermediateForExitRetry(HaulTask task)
        {
            if (task == null) return;
            const float ExitRetrySeconds = 15f;
            task.Status = HaulTaskStatus.WaypointDwell;
            task.WaypointDwellExpireTime = Time.time + ExitRetrySeconds;
            string stopName = (task.CurrentLeg != null && task.CurrentLeg.DestinationStation != null && task.CurrentLeg.DestinationStation.stationInfo != null)
                ? task.CurrentLeg.DestinationStation.stationInfo.Name
                : "Waypoint";
            task.StatusMessage = string.Format("Holding at {0}: Exit route obstructed (retrying in {1:F0}s)", stopName, ExitRetrySeconds);
            if (_exitRetryToastedTasks.Add(task))
            {
                string locoName = task.LeadLocomotive != null ? ModCompatManager.GetCarId(task.LeadLocomotive) : "Consist";
                ShowToast(string.Format("AI Worker ({0}) holding at {1}: exit route or next arrival track blocked. Retrying every {2:F0}s.",
                    locoName, stopName, ExitRetrySeconds), "[AI Worker Dispatcher]", 10f, playWarningSound: true);
            }
        }

        // CRITICAL INVARIANT [WRK-10]: Approach staging context — explicit player track selection (IsAutoSelectedTrack == false) is never repathed
        private static HaulTask FindActiveTaskForEngineer(AIEngineer engineer)
        {
            if (engineer == null || Instance == null || Instance.ActiveTasks == null) return null;
            for (int i = 0; i < Instance.ActiveTasks.Count; i++)
            {
                var task = Instance.ActiveTasks[i];
                if (task != null && task.Engineer == engineer) return task;
            }
            return null;
        }

        public static bool TryGetWorkerApproachContext(AIEngineer engineer, out StationController station, out bool isAutoSelectedTrack)
        {
            station = null;
            isAutoSelectedTrack = false;
            var task = FindActiveTaskForEngineer(engineer);
            if (task == null || task.Status != HaulTaskStatus.EnRoute) return false;
            var leg = task.CurrentLeg;
            if (leg != null && leg.DestinationStation != null)
            {
                station = leg.DestinationStation;
                isAutoSelectedTrack = leg.IsAutoSelectedTrack;
            }
            else
            {
                station = task.DestinationStation;
                isAutoSelectedTrack = false;
            }
            return station != null;
        }

        public static bool DoesCurrentLegRequireDoubleEndedTrack(AIEngineer engineer)
        {
            var task = FindActiveTaskForEngineer(engineer);
            return task != null && task.HasRemainingLegs && task.CurrentLeg != null
                && task.CurrentLeg.SetOutCutCount > 0 && !task.CurrentLeg.SetOutCompleted;
        }

        // [WRK-05, WRK-14] tiering (transferIn -> storage -> all only if both empty), nearest-first to station office; Pass-1 filter only (length >= consist + 25m, unoccupied, double-ended if required).
        // Pure candidate listing: performs NO pathfinding (routing is async in AIEngineer, [AIE-16]).
        public static void CollectWorkerArrivalCandidates(StationController station, float requiredLength, RailTrack excludeTrack, List<RailTrack> output, bool requireDoubleEnded = false)
        {
            if (output == null) return;
            output.Clear();
            if (station == null || station.AllStationTracks == null || station.AllStationTracks.Count == 0) return;

            bool hasMilitary1 = TrafficScheduler.IsLicenseAcquired(DV.ThingTypes.JobLicenses.Military1);
            List<RailTrack> tierTransferIn = new List<RailTrack>();
            List<RailTrack> tierStorage = new List<RailTrack>();
            List<RailTrack> tierOther = new List<RailTrack>();
            for (int i = 0; i < station.AllStationTracks.Count; i++)
            {
                var track = station.AllStationTracks[i];
                if (track == null || track.curve == null) continue;
                if (!hasMilitary1 && Pathfinder.IsGatedMilitaryTrack(track)) continue;
                if (station.transferInRailtracksGONames != null && station.transferInRailtracksGONames.Contains(track.name))
                    tierTransferIn.Add(track);
                else if (station.storageRailtracksGONames != null && station.storageRailtracksGONames.Contains(track.name))
                    tierStorage.Add(track);
                else
                {
                    string tName = track.name ?? string.Empty;
                    if (tName.IndexOf("Turntable", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        tName.EndsWith("-T]", StringComparison.OrdinalIgnoreCase))
                        continue;
                    tierOther.Add(track);
                }
            }
            Vector3 stationOfficePos = station.transform.position;
            System.Comparison<RailTrack> byStationProximity = (a, b) =>
                (a.curve.GetPointAt(0.5f) - stationOfficePos).sqrMagnitude.CompareTo((b.curve.GetPointAt(0.5f) - stationOfficePos).sqrMagnitude);
            tierTransferIn.Sort(byStationProximity);
            tierStorage.Sort(byStationProximity);
            tierOther.Sort(byStationProximity);

            float bufferLength = requiredLength >= 0f ? (requiredLength + 25f) : 0f;
            output.AddRange(tierTransferIn);
            output.AddRange(tierStorage);
            for (int i = output.Count - 1; i >= 0; i--)
            {
                var t = output[i];
                if (t == null || t.curve == null || t == excludeTrack || t.curve.length < bufferLength || TrafficScheduler.IsTrackOccupied(t)
                    || (requireDoubleEnded && !IsDoubleEndedTrack(t)))
                    output.RemoveAt(i);
            }

            // Append remaining clear station tracks (Tier 3) strictly after Tiers 1 & 2 so small stations like City South never starve
            for (int i = 0; i < tierOther.Count; i++)
            {
                var t = tierOther[i];
                if (t == null || t.curve == null || t == excludeTrack || t.curve.length < bufferLength || TrafficScheduler.IsTrackOccupied(t)
                    || (requireDoubleEnded && !IsDoubleEndedTrack(t)))
                    continue;
                output.Add(t);
            }
        }

        public static void SetWorkerTaskStatusMessage(AIEngineer engineer, string message)
        {
            var task = FindActiveTaskForEngineer(engineer);
            if (task != null && !string.IsNullOrEmpty(message))
                task.StatusMessage = message;
        }

        public static void NotifyWorkerArrivalTrackAdopted(AIEngineer engineer, RailTrack newTrack)
        {
            var task = FindActiveTaskForEngineer(engineer);
            if (task == null || newTrack == null) return;
            if (task.CurrentLeg != null)
                task.CurrentLeg.DestinationTrack = newTrack;
            string stName = (task.CurrentLeg != null && task.CurrentLeg.DestinationStation != null && task.CurrentLeg.DestinationStation.stationInfo != null)
                ? task.CurrentLeg.DestinationStation.stationInfo.Name
                : "Destination";
            task.StatusMessage = string.Format("En route to {0} (auto-adopted track '{1}')", stName, newTrack.name);
            string locoName = task.LeadLocomotive != null ? ModCompatManager.GetCarId(task.LeadLocomotive) : "Consist";
            Instance.ShowToast(string.Format("AI Worker ({0}): arrival track at {1} occupied - rerouted to free track '{2}'.", locoName, stName, newTrack.name));
        }

        public bool RequestHoldAtNextLoop(HaulTask task)
        {
            if (task == null || task.Engineer == null || task.LeadLocomotive == null) return false;
            task.Engineer.RequestHoldAtNextLoop();
            string locoId = ModCompatManager.GetCarId(task.LeadLocomotive);
            task.StatusMessage = "Ordered to hold at next loop";
            ShowToast(string.Format("AI Worker ({0}) will hold inside the next passing loop on route.", locoId));
            return true;
        }

        public bool EmergencyStopWorkerTask(HaulTask task)
        {
            if (task == null || task.Engineer == null || task.LeadLocomotive == null) return false;
            task.Engineer.EmergencyStop();
            string locoId = ModCompatManager.GetCarId(task.LeadLocomotive);
            task.StatusMessage = "Emergency Stop (All Brakes Max)";
            ShowToast(string.Format("AI Worker ({0}) executing Emergency Stop! Holding max brakes until resumed.", locoId));
            return true;
        }

        public bool WaitOnBlockedTask(HaulTask task, float waitSeconds)
        {
            if (task == null || task.Engineer == null || task.LeadLocomotive == null) return false;
            task.Engineer.AcknowledgeWorkerBlockedWait(waitSeconds);
            task.HasBroadcastBlockedAlert = false;
            string locoId = ModCompatManager.GetCarId(task.LeadLocomotive);
            int mins = Mathf.Max(1, Mathf.RoundToInt(waitSeconds / 60f));
            task.StatusMessage = string.Format("Holding in place ({0} min)", mins);
            ShowToast(string.Format("AI Worker ({0}) holding position for {1} min before re-evaluating.", locoId, mins));
            return true;
        }

        public bool RerouteBlockedTask(HaulTask task)
        {
            if (task == null || task.Engineer == null || task.LeadLocomotive == null || task.Engineer.IsTurnaroundActive || task.Engineer.IsSetOutActive) return false;
            if (!task.Engineer.ExecutePrecalculatedWorkerBypass()) return false;
            task.HasBroadcastBlockedAlert = false;
            string locoId = ModCompatManager.GetCarId(task.LeadLocomotive);
            task.StatusMessage = "Rerouting via clear bypass";
            ShowToast(string.Format("AI Worker ({0}) rerouted via clear bypass track.", locoId));
            return true;
        }

        public bool YieldReverseBlockedTask(HaulTask task)
        {
            if (task == null || task.Engineer == null || task.LeadLocomotive == null || task.Engineer.IsTurnaroundActive || task.Engineer.IsSetOutActive) return false;
            if (!task.Engineer.ExecuteWorkerYieldReverse()) return false;
            task.HasBroadcastBlockedAlert = false;
            string locoId = ModCompatManager.GetCarId(task.LeadLocomotive);
            task.StatusMessage = "Yield reversing into passing loop";
            ShowToast(string.Format("AI Worker ({0}) executing Yield Reverse into passing loop to clear mainline.", locoId));
            return true;
        }

        public bool CanChangeDestinationTrack(HaulTask task, out ItineraryLeg targetLeg, out bool isNextLeg)
        {
            targetLeg = null;
            isNextLeg = false;
            if (task == null || task.LeadLocomotive == null || task.Engineer == null) return false;
            if (task.Engineer.HasArrivedAtDestination || task.Engineer.IsTurnaroundActive || task.Engineer.IsSetOutActive || task.Engineer.IsAnyReverseProtocolActive) return false;

            if (task.Status == HaulTaskStatus.WaypointDwell)
            {
                if (!task.HasRemainingLegs || task.Legs == null) return false;
                int nextIdx = task.CurrentLegIndex + 1;
                if (nextIdx < 0 || nextIdx >= task.Legs.Count) return false;
                var next = task.Legs[nextIdx];
                if (next == null || next.DestinationStation == null) return false;
                targetLeg = next;
                isNextLeg = true;
                return true;
            }

            if (task.Status == HaulTaskStatus.EnRoute)
            {
                var cur = task.CurrentLeg;
                if (cur == null || cur.DestinationStation == null) return false;
                RailTrack liveTrack = task.Engineer.CurrentTrack ?? GetCurrentTrack(task.LeadLocomotive);
                if (liveTrack == null) return false;
                if (cur.DestinationTrack != null && liveTrack == cur.DestinationTrack) return false;
                targetLeg = cur;
                isNextLeg = false;
                return true;
            }

            return false;
        }

        public bool UpdateIntermediateNextLegTrack(HaulTask task, RailTrack newTrack, bool isAutoTrack, out string message)
        {
            message = string.Empty;
            ItineraryLeg nextLeg;
            bool isNextLeg;
            if (!CanChangeDestinationTrack(task, out nextLeg, out isNextLeg) || !isNextLeg || nextLeg == null)
            {
                message = "Cannot modify upcoming leg track right now.";
                return false;
            }

            int nextIdx = task.CurrentLegIndex + 1;
            bool requiresDoubleEnded = (nextIdx < task.Legs.Count - 1 && nextLeg.SetOutCutCount > 0);
            if (!isAutoTrack)
            {
                if (newTrack == null)
                {
                    message = "Selected track is invalid.";
                    return false;
                }
                if (requiresDoubleEnded && !IsDoubleEndedTrack(newTrack))
                {
                    message = string.Format("Stop {0}: set-out requires a double-ended track!", nextIdx + 1);
                    return false;
                }
            }

            task.ClearAdvanceSearch();
            nextLeg.DestinationTrack = isAutoTrack ? null : newTrack;
            nextLeg.IsAutoSelectedTrack = isAutoTrack;

            string locoId = ModCompatManager.GetCarId(task.LeadLocomotive);
            string trackLabel = isAutoTrack ? "[Auto Clear Siding]" : newTrack.name;
            message = string.Format("Next leg track updated to {0}.", trackLabel);
            ShowToast(string.Format("AI Worker ({0}): next stop track changed to {1}.", locoId, trackLabel));
            return true;
        }

        // CRITICAL INVARIANT [WRK-15]: Non-blocking main-thread snapshotted Pathfinder.FindPathAsync entry for Goal 4 Change Dest. Track ([RGR-03], [RGR-06]).
        public System.Threading.Tasks.Task<RailPath> BeginAsyncInFlightTrackChangeSearch(HaulTask task, RailTrack targetTrack)
        {
            ItineraryLeg curLeg;
            bool isNextLeg;
            if (!CanChangeDestinationTrack(task, out curLeg, out isNextLeg) || isNextLeg || targetTrack == null)
            {
                return null;
            }

            RailTrack curTrack = task.Engineer.CurrentTrack ?? GetCurrentTrack(task.LeadLocomotive);
            if (curTrack == null || curTrack == targetTrack)
            {
                return null;
            }

            List<TrainCar> consist;
            float totalLen, totalMass;
            GetConsistMetrics(task.LeadLocomotive, out consist, out totalLen, out totalMass);

            bool forward = task.Engineer.GetCurrentTravelForwardOnTrack();
            var opts = new PathfinderOptions
            {
                Requester = task.Engineer,
                RequesterTrainset = task.LeadLocomotive.trainset,
                ConsistLength = Mathf.Max(12f, totalLen),
                PreferSpeedOverDistance = true,
                AvoidOccupiedTracks = true,
                StrictlyAvoidOccupied = true, // [RGR-06]
                AvoidReservedTracks = true,
                StrictlyAvoidReserved = false,
                PreventPlayerOvertake = false,
                MaxSearchDistance = 5000000f
            };
            return Pathfinder.FindPathAsync(curTrack, targetTrack, forward, opts);
        }

        // CRITICAL INVARIANT [WRK-15]: Re-verify [RGR-06] occupancy, [WRK-14] double-ended set-out safety, and liveIdx path adoption before mutating task provenance.
        public bool ApplyInFlightDestinationTrackChange(HaulTask task, RailTrack newDestTrack, bool isAutoSelected, RailPath newPath, out string message)
        {
            message = string.Empty;
            ItineraryLeg curLeg;
            bool isNextLeg;
            if (!CanChangeDestinationTrack(task, out curLeg, out isNextLeg) || isNextLeg || curLeg == null)
            {
                message = "Train is no longer eligible for in-flight track change.";
                return false;
            }
            if (newDestTrack == null || newPath == null || !newPath.IsValid || newPath.Tracks == null
                || newPath.Tracks.Count < 2 || newPath.Tracks[newPath.Tracks.Count - 1] != newDestTrack)
            {
                message = "Computed route is invalid or incomplete.";
                return false;
            }
            if (TrafficScheduler.IsTrackOccupied(newDestTrack))
            {
                message = string.Format("Track '{0}' became occupied!", newDestTrack.name);
                return false;
            }

            bool requiresDoubleEnded = (task.HasRemainingLegs && curLeg.SetOutCutCount > 0 && !curLeg.SetOutCompleted);
            if (requiresDoubleEnded && !IsDoubleEndedTrack(newDestTrack))
            {
                message = string.Format("Set-out stop requires a double-ended track ('{0}' is dead-end)!", newDestTrack.name);
                return false;
            }

            if (!task.Engineer.AdoptPlayerSelectedDestinationTrack(newPath, newDestTrack))
            {
                message = "Train passed route origin during calculation.";
                return false;
            }

            curLeg.DestinationTrack = newDestTrack;
            curLeg.IsAutoSelectedTrack = isAutoSelected;
            string destName = (curLeg.DestinationStation != null && curLeg.DestinationStation.stationInfo != null)
                ? curLeg.DestinationStation.stationInfo.Name
                : "Destination";
            string modeNote = isAutoSelected ? "Auto" : "Manual";
            task.StatusMessage = string.Format("En route to {0} -> '{1}'", destName, newDestTrack.name);

            string locoId = ModCompatManager.GetCarId(task.LeadLocomotive);
            message = string.Format("Destination track changed to '{0}' ({1}).", newDestTrack.name, modeNote);
            ShowToast(string.Format("AI Worker ({0}): destination track changed to '{1}' ({2}).", locoId, newDestTrack.name, modeNote));
            return true;
        }

        #endregion

        #region Standalone Run-Around Orders ([WRK-16])

        /// <summary>
        /// A player-ordered Standalone Locomotive Run-Around (no Haul Task, no destination): the AI loops the Head-End
        /// Traction Set around its Wagon Cut, recouples, parks the consist and returns manual control ([WRK-16]).
        /// </summary>
        private sealed class StandaloneRunAroundSession
        {
            public TrainCar LeadLocomotive;
            public List<TrainCar> Consist;
            public AIEngineer Engineer;
            public float StartTime;
            public double FeeCharged;
            public bool BlockedAlertBroadcast;
        }

        private readonly List<StandaloneRunAroundSession> _standaloneRunAroundSessions = new List<StandaloneRunAroundSession>();

        /// <summary>Flat Standalone Run-Around Order fee from the INI [Economy] section (default 150.00, never refunded).</summary>
        public static double GetStandaloneRunAroundFee()
        {
            var econ = (AITraffic.Config.IniConfigManager.Instance != null && AITraffic.Config.IniConfigManager.Instance.Economy != null)
                ? AITraffic.Config.IniConfigManager.Instance.Economy
                : new AITraffic.Config.EconomyConfig();
            return Math.Max(0.0, econ.RunAroundFee);
        }

        public bool HasStandaloneRunAround(TrainCar car)
        {
            return FindStandaloneRunAroundSession(car) != null;
        }

        public AIEngineer GetStandaloneRunAroundEngineer(TrainCar car)
        {
            var session = FindStandaloneRunAroundSession(car);
            return (session != null) ? session.Engineer : null;
        }

        private StandaloneRunAroundSession FindStandaloneRunAroundSession(TrainCar car)
        {
            if (car == null || _standaloneRunAroundSessions.Count == 0) return null;
            for (int i = 0; i < _standaloneRunAroundSessions.Count; i++)
            {
                var s = _standaloneRunAroundSessions[i];
                if (s == null) continue;
                if (s.LeadLocomotive == car) return s;
                if (s.Consist != null && s.Consist.Contains(car)) return s;
            }
            return null;
        }

        // CRITICAL INVARIANT [WRK-16]: the order is a worker function — never hijack Ambient AI, never touch a Haul-Task consist,
        // and never offer it without a locomotive plus at least one wagon.
        public bool CanOrderStandaloneRunAround(TrainCar leadLoco, out string reason)
        {
            reason = string.Empty;
            if (leadLoco == null)
            {
                reason = "No locomotive selected!";
                return false;
            }
            if (!leadLoco.IsLoco || !TrainSpawner.IsSupportedAILocomotive(leadLoco))
            {
                reason = string.Format("Locomotive '{0}' is not supported for autonomous driving.", ModCompatManager.GetCarId(leadLoco));
                return false;
            }
            if (HasStandaloneRunAround(leadLoco))
            {
                reason = "A Run-Around Order is already running on this consist.";
                return false;
            }

            List<TrainCar> consist;
            float totalLength;
            float totalMass;
            GetConsistMetrics(leadLoco, out consist, out totalLength, out totalMass);
            if (GetActiveTask(leadLoco) != null)
            {
                reason = "This locomotive has an active Worker Task.";
                return false;
            }
            for (int i = 0; i < consist.Count; i++)
            {
                var c = consist[i];
                if (c != null && c != leadLoco && GetActiveTask(c) != null)
                {
                    reason = "A car of this consist has an active Worker Task.";
                    return false;
                }
            }

            var existingEngineer = leadLoco.GetComponent<AIEngineer>();
            if (existingEngineer != null && !existingEngineer.IsWorkerDriven)
            {
                reason = "Locomotive is under Ambient AI control.";
                return false;
            }
            if (GetCurrentTrack(leadLoco) == null)
            {
                reason = "Locomotive is not sitting on a valid rail track.";
                return false;
            }

            var locoSet = new List<TrainCar>();
            var wagons = new List<TrainCar>();
            Coupler locoCoupler, wagonCoupler, tailFreeCoupler;
            TrainCar tailWagon;
            if (!AIEngineer.TryExtractHeadEndTractionSet(leadLoco, locoSet, wagons, out locoCoupler, out wagonCoupler, out tailWagon, out tailFreeCoupler)
                || wagons.Count == 0)
            {
                reason = "Order needs a locomotive coupled to at least one wagon.";
                return false;
            }
            return true;
        }

        /// <summary>
        /// Starts the non-blocking [RGR-03] standalone loop search (reuses Pathfinder.TryFindRunAroundPlan with destTrack == null).
        /// </summary>
        // CRITICAL INVARIANT [RGR-03, WRK-16]: all Unity/RailGraph snapshots are taken on the Main Thread inside the Pathfinder helper.
        public System.Threading.Tasks.Task<RunAroundPlan> BeginAsyncStandaloneRunAroundSearch(TrainCar leadLoco, RailTrack originTrack, PathfinderOptions baseOptions)
        {
            return BeginAsyncStandaloneRunAroundSearchWithDiagnostics(leadLoco, originTrack, baseOptions)
                .ContinueWith(t => t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion && t.Result != null ? t.Result.Plan : null);
        }

        // CRITICAL INVARIANT [RGR-03, WRK-16]: all Unity/RailGraph snapshots are taken on the Main Thread inside the Pathfinder helper.
        public System.Threading.Tasks.Task<StandaloneRunAroundSearchResult> BeginAsyncStandaloneRunAroundSearchWithDiagnostics(TrainCar leadLoco, RailTrack originTrack, PathfinderOptions baseOptions)
        {
            if (leadLoco == null || originTrack == null)
            {
                return System.Threading.Tasks.Task.FromResult(new StandaloneRunAroundSearchResult
                {
                    Diagnostics = new RunAroundDiagnostics { Reason = RunAroundFailureReason.InvalidTopology }
                });
            }

            List<TrainCar> consist;
            float totalLength;
            float totalMass;
            GetConsistMetrics(leadLoco, out consist, out totalLength, out totalMass);

            RailTrack consistFrontTrack, consistRearTrack;
            bool pullingFwdOnFront;
            HashSet<RailTrack> consistTracks;
            float locoSetLen;
            bool hasAnyWagon;
            bool canRunAround;
            ResolveConsistOuterTracks(leadLoco, originTrack, consist,
                out consistFrontTrack, out consistRearTrack, out pullingFwdOnFront,
                out consistTracks, out locoSetLen, out hasAnyWagon, out canRunAround);

            if (!hasAnyWagon || !canRunAround)
            {
                return System.Threading.Tasks.Task.FromResult(new StandaloneRunAroundSearchResult
                {
                    Diagnostics = new RunAroundDiagnostics { Reason = RunAroundFailureReason.InvalidTopology }
                });
            }

            HashSet<Junction> fouledSwitches = BuildFouledSwitchesForConsist(consist, consistTracks);
            return Pathfinder.FindStandaloneRunAroundWithDiagnosticsAsync(
                consistFrontTrack,
                consistRearTrack,
                pullingFwdOnFront,
                consistTracks,
                totalLength,
                locoSetLen,
                baseOptions,
                fouledSwitches);
        }

        // CRITICAL INVARIANT [WRK-16]: the flat fee is charged only once the maneuver has genuinely started and is NEVER refunded;
        // wagon handbrakes are preserved (PrepareConsistForWorkerDrive(..., true)) exactly like a Haul-Task run-around dispatch.
        public bool DispatchStandaloneRunAround(TrainCar leadLoco, RunAroundPlan plan, out string statusMessage)
        {
            statusMessage = string.Empty;

            string reason;
            if (!CanOrderStandaloneRunAround(leadLoco, out reason))
            {
                statusMessage = reason;
                return false;
            }

            List<TrainCar> consist;
            float totalLength;
            float totalMass;
            GetConsistMetrics(leadLoco, out consist, out totalLength, out totalMass);

            RailTrack originTrack = GetCurrentTrack(leadLoco);
            if (originTrack == null)
            {
                statusMessage = "Locomotive is not sitting on a valid rail track!";
                return false;
            }

            if (plan == null || plan.LoopPath == null || plan.FrontSwitch == null || plan.RearSwitch == null)
            {
                statusMessage = "No clear run-around loop found (an unoccupied parallel loop is required)!";
                return false;
            }

            // CRITICAL INVARIANT [WRK-13, WRK-16, WRK-17]: never start a maneuver whose switches are already fouled by the cut.
            if (!AIEngineer.AreConsistBogiesClearOfRunAroundSwitches(consist, plan))
            {
                statusMessage = "Consist fouls the run-around switches (move clear of switches first)!";
                return false;
            }

            double fee = GetStandaloneRunAroundFee();
            double playerMoney = Inventory.Instance != null ? Inventory.Instance.PlayerMoney : 0.0;
            if (playerMoney < fee)
            {
                statusMessage = string.Format("Insufficient funds! Run-Around costs ${0:N0} (Wallet: ${1:N0})", fee, playerMoney);
                return false;
            }

            PrepareConsistForWorkerDrive(leadLoco, consist, true);

            var engineer = leadLoco.GetComponent<AIEngineer>();
            bool createdEngineer = false;
            if (engineer == null)
            {
                engineer = leadLoco.gameObject.AddComponent<AIEngineer>();
                createdEngineer = true;
            }

            engineer.IsWorkerDriven = true;
            engineer.RegisterConsistCars(consist);
            engineer.IsStationDestination = false;
            engineer.IsTerminusDestination = false;

            float pullingReverser = IsPullingAlongLocoForward(leadLoco) ? 1.0f : -1.0f;
            if (!engineer.InitiateStandaloneRunAround(plan, pullingReverser))
            {
                if (createdEngineer && engineer != null)
                {
                    UnityEngine.Object.Destroy(engineer);
                }
                for (int i = 0; i < consist.Count; i++)
                {
                    var c = consist[i];
                    if (c == null) continue;
                    TrainSpawner.ApplyAIDamageImmunity(c, false);
                    AITraffic.Compat.AIDamageImmunityPatches.UnregisterAISimComponents(c);
                }
                statusMessage = "Run-Around could not start: the Head-End Traction Set could not be isolated!";
                return false;
            }

            if (Inventory.Instance != null && fee > 0.0)
            {
                Inventory.Instance.RemoveMoney(fee);
            }

            // CRITICAL INVARIANT [AIE-23]: arm the 3.0 s takeover grace window in the SAME frame as the attach.
            engineer.BeginWorkerCoPilotSession();

            var leadLighting = AILocomotiveLighting.GetOrCreate(leadLoco, engineer);
            if (leadLighting != null)
            {
                leadLighting.UpdateLightingInstant();
            }

            engineer.OnStandaloneRunAroundCompleted += HandleStandaloneRunAroundCompleted;
            if (TrafficManager.Instance != null)
            {
                TrafficManager.Instance.RegisterEngineer(engineer);
            }

            var session = new StandaloneRunAroundSession
            {
                LeadLocomotive = leadLoco,
                Consist = new List<TrainCar>(consist),
                Engineer = engineer,
                StartTime = Time.time,
                FeeCharged = fee,
                BlockedAlertBroadcast = false
            };
            _standaloneRunAroundSessions.Add(session);

            string locoId = ModCompatManager.GetCarId(leadLoco);
            ShowToast(string.Format("Run-Around ordered for {0} (${1:N0}). Traction set will loop around {2} car(s) and park.", locoId, fee, consist.Count));
            if (Main.ModEntry != null && Main.ModEntry.Logger != null)
            {
                Main.ModEntry.Logger.Log(string.Format("[WorkerManager] Standalone Run-Around ordered on '{0}' ({1} car(s), loop={2:F0}m, fee=${3:N0}).",
                    locoId, consist.Count, plan.LoopPath != null ? plan.LoopPath.TotalDistance : 0f, fee));
            }

            statusMessage = "Standalone Run-Around ordered!";
            return true;
        }

        // CRITICAL INVARIANT [WRK-03, WRK-16]: identical handover contract to a Haul Task Terminus Handover — the engineer has
        // already parked via EnterTerminusStop(false) and released [WRK-04] switch locks before this callback fires.
        private void HandleStandaloneRunAroundCompleted(AIEngineer engineer)
        {
            var session = FindStandaloneRunAroundSession(engineer != null ? engineer.TrainCar : null);
            if (session == null) return;

            _standaloneRunAroundSessions.Remove(session);

            if (engineer != null)
            {
                engineer.OnStandaloneRunAroundCompleted -= HandleStandaloneRunAroundCompleted;
            }

            SecureStandaloneRunAroundConsist(session);
            CleanupStandaloneRunAroundArtifacts(session);

            if (engineer != null)
            {
                if (TrafficManager.Instance != null)
                {
                    TrafficManager.Instance.UnregisterEngineer(engineer);
                }
                UnityEngine.Object.Destroy(engineer);
            }

            string locoId = session.LeadLocomotive != null ? ModCompatManager.GetCarId(session.LeadLocomotive) : "Consist";
            ShowToast(string.Format("Run-Around complete: {0} parked with the traction set at the far end. Control returned to player.", locoId));
            if (Main.ModEntry != null && Main.ModEntry.Logger != null)
            {
                Main.ModEntry.Logger.Log(string.Format("[WorkerManager] Standalone Run-Around on '{0}' complete after {1:F1}s (fee=${2:N0}).",
                    locoId, Time.time - session.StartTime, session.FeeCharged));
            }
        }

        // CRITICAL INVARIANT [WRK-16]: the player must always be able to recapture the consist; the flat fee is NOT refunded.
        public bool CancelStandaloneRunAround(TrainCar car, out string message)
        {
            message = string.Empty;
            var session = FindStandaloneRunAroundSession(car);
            if (session == null)
            {
                message = "No Run-Around Order is active on this consist.";
                return false;
            }

            _standaloneRunAroundSessions.Remove(session);

            var engineer = session.Engineer;
            if (engineer != null)
            {
                engineer.OnStandaloneRunAroundCompleted -= HandleStandaloneRunAroundCompleted;
                engineer.AbortTurnaroundForCancel();
                engineer.EmergencyStop();
                engineer.ShutdownEngine();
                if (TrafficManager.Instance != null)
                {
                    TrafficManager.Instance.UnregisterEngineer(engineer);
                }
                UnityEngine.Object.Destroy(engineer);
            }

            SecureStandaloneRunAroundConsist(session);
            CleanupStandaloneRunAroundArtifacts(session);

            string locoId = session.LeadLocomotive != null ? ModCompatManager.GetCarId(session.LeadLocomotive) : "Consist";
            message = string.Format("Run-Around cancelled on {0}. Control returned to player.", locoId);
            ShowToast(message, "[AI Worker Dispatcher]", 8f);
            if (Main.ModEntry != null && Main.ModEntry.Logger != null)
            {
                Main.ModEntry.Logger.Log(string.Format("[WorkerManager] Standalone Run-Around cancelled on '{0}' (fee=${1:N0}, not refunded).", locoId, session.FeeCharged));
            }
            return true;
        }

        // CRITICAL INVARIANT [WRK-16]: Standalone Run-Around supervision — surface the [WRK-13] 30 s blocked latch as an
        // audible alert, self-abort into a park when the maneuver loses its plan, and never leak a dead session.
        private void TickStandaloneRunArounds(float deltaTime)
        {
            if (_standaloneRunAroundSessions.Count == 0) return;

            for (int i = _standaloneRunAroundSessions.Count - 1; i >= 0; i--)
            {
                var session = _standaloneRunAroundSessions[i];
                if (session == null)
                {
                    _standaloneRunAroundSessions.RemoveAt(i);
                    continue;
                }

                if (session.LeadLocomotive == null || session.Engineer == null)
                {
                    CleanupStandaloneRunAroundArtifacts(session);
                    _standaloneRunAroundSessions.RemoveAt(i);
                    continue;
                }

                if (session.Engineer.HasPendingWorkerBlockedAlert)
                {
                    if (!session.BlockedAlertBroadcast)
                    {
                        session.BlockedAlertBroadcast = true;
                        string reason = !string.IsNullOrEmpty(session.Engineer.WorkerBlockedReason)
                            ? session.Engineer.WorkerBlockedReason
                            : "Run-around path obstructed";
                        ShowToast(string.Format("Run-Around {0} waiting >30s: {1}. Open Comms Radio [AI WORKER] to cancel.",
                            ModCompatManager.GetCarId(session.LeadLocomotive), reason), "[AI Worker Alert]", 12f, playWarningSound: true);
                    }
                }
                else
                {
                    session.BlockedAlertBroadcast = false;
                }

                if (!session.Engineer.IsTurnaroundActive && !session.Engineer.HasArrivedAtDestination)
                {
                    var engineer = session.Engineer;
                    engineer.OnStandaloneRunAroundCompleted -= HandleStandaloneRunAroundCompleted;
                    engineer.EmergencyStop(false);
                    engineer.ShutdownEngine();
                    if (TrafficManager.Instance != null)
                    {
                        TrafficManager.Instance.UnregisterEngineer(engineer);
                    }
                    UnityEngine.Object.Destroy(engineer);
                    SecureStandaloneRunAroundConsist(session);
                    CleanupStandaloneRunAroundArtifacts(session);
                    _standaloneRunAroundSessions.RemoveAt(i);
                    ShowToast("Run-Around aborted by the AI (loop or switch no longer clear). Control returned to player.",
                        "[AI Worker Alert]", 10f, playWarningSound: true);
                }
            }
        }

        // CRITICAL INVARIANT [WRK-14]: exactly ONE mechanical handbrake per consist — SecureLocomotiveShutdown only ever
        // touches the lead locomotive plus trailing helper locomotives (never wagons, never trainset.cars).
        private static void SecureStandaloneRunAroundConsist(StandaloneRunAroundSession session)
        {
            if (session == null) return;
            SecureLocomotiveShutdown(session.LeadLocomotive);
            if (session.Consist == null) return;
            for (int i = 0; i < session.Consist.Count; i++)
            {
                var car = session.Consist[i];
                if (car != null && car != session.LeadLocomotive && car.IsLoco)
                {
                    SecureLocomotiveShutdown(car);
                }
            }
        }

        // CRITICAL INVARIANT [WRK-03, COMPAT, WRK-16]: identical artifact teardown to a worker handover — lighting components,
        // EOT markers, AI damage immunity and registered LocoSim components are all released per car.
        private static void CleanupStandaloneRunAroundArtifacts(StandaloneRunAroundSession session)
        {
            if (session == null) return;

            var cars = new List<TrainCar>();
            if (session.LeadLocomotive != null)
            {
                cars.Add(session.LeadLocomotive);
                if (session.LeadLocomotive.trainset != null && session.LeadLocomotive.trainset.cars != null)
                {
                    var tsCars = session.LeadLocomotive.trainset.cars;
                    for (int i = 0; i < tsCars.Count; i++)
                    {
                        var c = tsCars[i];
                        if (c != null && !cars.Contains(c)) cars.Add(c);
                    }
                }
            }
            if (session.Consist != null)
            {
                for (int i = 0; i < session.Consist.Count; i++)
                {
                    var c = session.Consist[i];
                    if (c != null && !cars.Contains(c)) cars.Add(c);
                }
            }

            for (int i = 0; i < cars.Count; i++)
            {
                var c = cars[i];
                if (c == null) continue;
                var lighting = c.GetComponent<AILocomotiveLighting>();
                if (lighting != null)
                {
                    lighting.Shutdown();
                    UnityEngine.Object.Destroy(lighting);
                }
                ConsistEOTMarker.RemoveFromCar(c);
                TrainSpawner.ApplyAIDamageImmunity(c, false);
                AITraffic.Compat.AIDamageImmunityPatches.UnregisterAISimComponents(c);
            }
        }

        #endregion

        #region Update & Toast Notifications

        /// <summary>
        /// Monitored on every tick from TrafficManager.
        /// </summary>
        public void Update(float deltaTime)
        {
            // CRITICAL INVARIANT [WRK-16]: Standalone Run-Around Orders are supervised before Haul Tasks so a consist that
            // finished or self-aborted hands control back in the same frame.
            TickStandaloneRunArounds(deltaTime);

            // Verify active tasks health
            for (int i = ActiveTasks.Count - 1; i >= 0; i--)
            {
                var task = ActiveTasks[i];
                if (task == null || task.LeadLocomotive == null)
                {
                    if (task != null)
                    {
                        ItinerarySheet.NotifyTaskFinished(task, false);
                    }
                    ActiveTasks.RemoveAt(i);
                    continue;
                }

                if (task.Status == HaulTaskStatus.WaypointDwell)
                {
                    // CRITICAL INVARIANT [WRK-14]: Do not advance to the next itinerary leg while an intermediate set-out is executing.
                    if (task.Engineer != null && task.Engineer.IsSetOutActive)
                    {
                        if (!task.Engineer.HasPendingWorkerBlockedAlert)
                        {
                            task.HasBroadcastBlockedAlert = false;
                        }
                        continue;
                    }

                    // [WRK-12, WRK-13]: an in-flight background search (direct or turnaround) is polled every frame regardless of the dwell timer.
                    if (task.AdvancePathTask != null || task.AdvanceTurnaroundTask != null || Time.time >= task.WaypointDwellExpireTime)
                    {
                        // CRITICAL INVARIANT [WRK-11]: Transient leg-advance failure (blocked exit route / no free arrival track) never cancels the task
                        bool waypointAdvancePending;
                        if (TryAdvanceToNextItineraryLeg(task, out waypointAdvancePending))
                        {
                            _exitRetryToastedTasks.Remove(task);
                        }
                        else if (waypointAdvancePending)
                        {
                            // Search in flight / co-pilot standby / back-off: no hold, no toast, no cancel.
                        }
                        else if (IsIntermediateAdvanceStructurallyImpossible(task))
                        {
                            // Structural failure (no engineer / no loco / no next leg): refund remaining legs and hand back control cleanly
                            _exitRetryToastedTasks.Remove(task);
                            CancelTask(task);
                        }
                        else
                        {
                            HoldIntermediateForExitRetry(task);
                        }
                    }
                    continue;
                }

                // CRITICAL INVARIANT [WRK-08]: Only broadcast 30s blocked-track toast after AIEngineer finishes async option pre-calculation
                if (task.Engineer != null)
                {
                    if (task.Engineer.HasPendingWorkerBlockedAlert)
                    {
                        if (!task.HasBroadcastBlockedAlert)
                        {
                            task.HasBroadcastBlockedAlert = true;
                            string locoId = ModCompatManager.GetCarId(task.LeadLocomotive);
                            string destName = (task.DestinationStation != null && task.DestinationStation.stationInfo != null)
                                ? task.DestinationStation.stationInfo.Name
                                : "Destination";
                            string reason = !string.IsNullOrEmpty(task.Engineer.WorkerBlockedReason)
                                ? task.Engineer.WorkerBlockedReason
                                : "Track ahead obstructed";
                            task.StatusMessage = "Blocked >30s: " + reason;
                            ShowToast(
                                string.Format("Worker {0} (-> {1}) waiting >30s: {2}. Open Comms Radio [AI WORKER] to give orders.", locoId, destName, reason),
                                "[AI Worker Alert]",
                                12f,
                                playWarningSound: true);
                        }
                    }
                    else
                    {
                        task.HasBroadcastBlockedAlert = false;
                    }
                }

                // CRITICAL INVARIANT [NEW v0.2.8]: Strict Terminus Arrival Verification
                // Rely strictly on AIEngineer.HasArrivedAtDestination (2.0s stationary + rear bogie on destination track)
                // so worker trains never shut down prematurely while trailing cars still foul station throat switches.
                if (task.Engineer != null && task.Engineer.HasArrivedAtDestination)
                {
                    HandleTaskTerminusArrival(task.Engineer, task);
                }
            }
        }

        /// <summary>
        /// Displays an on-screen toast banner notification.
        /// </summary>
        public void ShowToast(string message, string headerTitle = "[AI Worker Dispatcher]", float duration = ToastDuration, string actionLabel = null, Action onAction = null, bool playWarningSound = false)
        {
            _toastMessage = message;
            _toastHeaderTitle = !string.IsNullOrEmpty(headerTitle) ? headerTitle : "[AI Worker Dispatcher]";
            _toastActionLabel = actionLabel ?? string.Empty;
            _toastAction = onAction;
            _toastExpireTime = Time.time + duration;
            if (playWarningSound)
            {
                WorkerAudio.PlayWarningSound();
            }
        }

        private void InitToastStyles()
        {
            if (_toastStylesInitialized && _toastBoxStyle != null) return;

            _toastBoxStyle = new GUIStyle(GUI.skin.box)
            {
                padding = new RectOffset(14, 14, 8, 8)
            };

            _toastHeaderStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.3f, 0.95f, 0.4f) }
            };

            _toastTextStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                normal = { textColor = Color.white },
                wordWrap = true
            };

            _toastStylesInitialized = true;
        }

        /// <summary>
        /// Renders the floating on-screen toast banner in IMGUI.
        /// </summary>
        public void DrawToastGUI()
        {
            if (Time.time >= _toastExpireTime || string.IsNullOrEmpty(_toastMessage))
                return;

            InitToastStyles();

            float timeLeft = _toastExpireTime - Time.time;
            float alpha = Mathf.Clamp01(timeLeft); // Smooth fade-out in last second

            bool hasAction = (_toastAction != null && !string.IsNullOrEmpty(_toastActionLabel));
            float bannerWidth = 560f;
            float bannerHeight = hasAction ? 92f : 68f;
            float screenX = (Screen.width - bannerWidth) * 0.5f;
            float screenY = 24f;

            Color prevColor = GUI.color;
            GUI.color = new Color(0.06f, 0.08f, 0.12f, 0.95f * alpha);
            GUI.Box(new Rect(screenX, screenY, bannerWidth, bannerHeight), GUIContent.none);

            GUI.color = new Color(1f, 1f, 1f, alpha);
            GUILayout.BeginArea(new Rect(screenX + 10f, screenY + 6f, bannerWidth - 20f, bannerHeight - 12f));
            GUILayout.Label(_toastHeaderTitle, _toastHeaderStyle);
            GUILayout.Label(_toastMessage, _toastTextStyle);

            if (hasAction)
            {
                GUILayout.Space(3f);
                if (GUILayout.Button(_toastActionLabel, GUILayout.Height(22)))
                {
                    var act = _toastAction;
                    _toastAction = null;
                    _toastMessage = string.Empty;
                    try
                    {
                        if (act != null) act.Invoke();
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError("[WorkerManager] Error invoking toast action: " + ex);
                    }
                }
            }
            GUILayout.EndArea();

            GUI.color = prevColor;
        }

        private int _selectedStationIndex = 0;
        private int _selectedTrackIndex = -1; // -1 = Auto
        private string _lastDispatchStatus = string.Empty;

        /// <summary>
        /// Renders the interactive AI Worker Dispatcher menu in IMGUI (used by both UMM settings and in-game overlay).
        /// </summary>
        public void DrawWorkerDispatcherGUI()
        {
            GUILayout.BeginVertical(GUI.skin.box);
            GUILayout.Label("<b><size=13>👷 AI Worker Dispatcher (Station-to-Station Hauls)</size></b>");
            GUILayout.Space(4f);

            double playerMoney = Inventory.Instance != null ? Inventory.Instance.PlayerMoney : 0.0;
            GUILayout.Label(string.Format("<b>Player Wallet:</b> <color=#00FF88>${0:N0}</color>", playerMoney));
            GUILayout.Space(4f);

            // 1. Identify targeted train/locomotive
            var loco = GetPlayerSelectedLocomotive();
            if (loco == null)
            {
                GUILayout.Label("<i>No locomotive detected. Board a locomotive or stand near one to dispatch a Worker Train.</i>");
            }
            else
            {
                List<TrainCar> consist;
                float totalLen;
                float totalMass;
                GetConsistMetrics(loco, out consist, out totalLen, out totalMass);

                var curTrack = GetCurrentTrack(loco);
                var originStation = GetNearestStation(loco.transform.position);

                string origName = (originStation != null && originStation.stationInfo != null) ? originStation.stationInfo.Name : "Yard";
                string trackName = (curTrack != null) ? curTrack.name : "Unknown Track";

                GUILayout.Label(string.Format("<b>Target Train:</b> <color=#FFD700>{0}</color> ({1}) | <b>Cars:</b> {2} | <b>Length:</b> {3:F0}m | <b>Weight:</b> {4:F0}t",
                    ModCompatManager.GetCarId(loco), loco.carType, consist.Count, totalLen, totalMass));
                GUILayout.Label(string.Format("<b>Current Location:</b> {0} [Track: {1}]", origName, trackName));
                GUILayout.Space(6f);

                // Check if already under active contract
                HaulTask existingTask = null;
                for (int i = 0; i < ActiveTasks.Count; i++)
                {
                    if (ActiveTasks[i].LeadLocomotive == loco)
                    {
                        existingTask = ActiveTasks[i];
                        break;
                    }
                }

                if (existingTask != null)
                {
                    GUILayout.Label(string.Format("<color=#00FF88><b>Active Mission:</b></color> Hauling to <b>{0}</b> on track '{1}'",
                        existingTask.DestinationStation != null && existingTask.DestinationStation.stationInfo != null ? existingTask.DestinationStation.stationInfo.Name : "Destination",
                        existingTask.DestinationTrack != null ? existingTask.DestinationTrack.name : "Yard"));
                    GUILayout.Label(string.Format("<b>Speed:</b> {0:F0} km/h | <b>Remaining:</b> {1:F1} km",
                        existingTask.CurrentSpeedKmh, existingTask.RemainingDistance / 1000f));

                    if (GUILayout.Button("Cancel Task (Take Manual Control)", GUILayout.Height(24)))
                    {
                        CancelTask(existingTask);
                    }
                }
                else
                {
                    if (GUILayout.Button("Open Multi-Stop Itinerary Planner (Paperwork / Set-Outs / Dwells)", GUILayout.Height(24)))
                    {
                        DispatchConsoleManager.Instance.OpenPlannerRemote(loco);
                    }
                    var draftSheet = ItinerarySheet.FindDraftSheetForLocomotive(loco);
                    if (draftSheet != null && draftSheet.Data != null)
                    {
                        GUILayout.BeginHorizontal();
                        GUILayout.Label(string.Format("<color=#00FFCC><b>Draft Sheet Ready:</b></color> {0} stop(s), est. ${1:N0}",
                            draftSheet.Data.Legs.Count, draftSheet.Data.EstimatedTotalFee));
                        if (GUILayout.Button("Activate Sheet", GUILayout.Width(115), GUILayout.Height(22)))
                        {
                            string sheetMsg;
                            bool sheetOk = ActivateItinerarySheet(draftSheet, out sheetMsg);
                            _lastDispatchStatus = sheetOk ? string.Format("<color=#00FF88>{0}</color>", sheetMsg) : string.Format("<color=#FF4444>{0}</color>", sheetMsg);
                        }
                        GUILayout.EndHorizontal();
                    }
                    GUILayout.Space(4f);

                    // Destination Station Selector
                    var stations = StationController.allStations;
                    List<StationController> validStations = new List<StationController>();
                    if (stations != null && stations.Count > 0)
                    {
                        // Filter out stations without stationInfo and enforce [FLT-11] Military1 license gating
                        bool hasMilitary1 = TrafficScheduler.IsLicenseAcquired(DV.ThingTypes.JobLicenses.Military1);
                        for (int i = 0; i < stations.Count; i++)
                        {
                            if (stations[i] != null && stations[i].stationInfo != null)
                            {
                                if (!hasMilitary1 && TrafficScheduler.IsMilitaryYardId(stations[i].stationInfo.YardID))
                                    continue;
                                validStations.Add(stations[i]);
                            }
                        }
                    }

                    if (validStations.Count > 0)
                    {

                        if (_selectedStationIndex >= validStations.Count) _selectedStationIndex = 0;
                        if (_selectedStationIndex < 0) _selectedStationIndex = validStations.Count - 1;

                        var destStation = validStations[_selectedStationIndex];
                        string destStationName = destStation.stationInfo.Name;
                        string destYardId = destStation.stationInfo.YardID;

                        GUILayout.BeginHorizontal();
                        GUILayout.Label("<b>Destination:</b>", GUILayout.Width(95));
                        if (GUILayout.Button("<", GUILayout.Width(28)))
                        {
                            _selectedStationIndex = (_selectedStationIndex - 1 + validStations.Count) % validStations.Count;
                            _selectedTrackIndex = -1; // Reset track selection on station change
                        }
                        GUILayout.Label(string.Format("<b>{0}</b> [{1}]", destStationName, destYardId), GUILayout.MinWidth(180));
                        if (GUILayout.Button(">", GUILayout.Width(28)))
                        {
                            _selectedStationIndex = (_selectedStationIndex + 1) % validStations.Count;
                            _selectedTrackIndex = -1;
                        }
                        GUILayout.EndHorizontal();

                        // Track Selector (Auto vs Specific Yard Track)
                        List<RailTrack> stationTracks = destStation.AllStationTracks ?? new List<RailTrack>();
                        string trackDesc = "Auto Clear Siding";
                        RailTrack chosenTrack = null;

                        if (_selectedTrackIndex >= 0 && _selectedTrackIndex < stationTracks.Count)
                        {
                            chosenTrack = stationTracks[_selectedTrackIndex];
                            trackDesc = string.Format("{0} ({1:F0}m)", chosenTrack.name, chosenTrack.curve != null ? chosenTrack.curve.length : 0f);
                        }
                        else
                        {
                            _selectedTrackIndex = -1;
                        }

                        GUILayout.BeginHorizontal();
                        GUILayout.Label("<b>Arrival Track:</b>", GUILayout.Width(95));
                        if (GUILayout.Button("<", GUILayout.Width(28)))
                        {
                            _selectedTrackIndex--;
                            if (_selectedTrackIndex < -1) _selectedTrackIndex = stationTracks.Count - 1;
                        }
                        GUILayout.Label(string.Format("<b>{0}</b>", trackDesc), GUILayout.MinWidth(180));
                        if (GUILayout.Button(">", GUILayout.Width(28)))
                        {
                            _selectedTrackIndex++;
                            if (_selectedTrackIndex >= stationTracks.Count) _selectedTrackIndex = -1;
                        }
                        GUILayout.EndHorizontal();

                        // Route estimate & pricing
                        float estDistance = Vector3.Distance(loco.transform.position, destStation.transform.position) * 1.35f;
                        double estFee = CalculateDispatchFee(estDistance, totalMass);
                        bool canAfford = playerMoney >= estFee;

                        GUILayout.Space(2f);
                        string feeColor = canAfford ? "#00FF88" : "#FF4444";
                        GUILayout.Label(string.Format("<b>Est. Distance:</b> ~{0:F1} km | <b>Dispatch Fee:</b> <color={1}>${2:N0}</color>",
                            estDistance / 1000f, feeColor, estFee));

                        // Dispatch Button
                        GUI.enabled = canAfford && (destStation != originStation);
                        string buttonText = (destStation == originStation)
                            ? "Cannot haul to current station"
                            : (canAfford ? string.Format("Dispatch Worker (${0:N0})", estFee) : "Insufficient Funds");

                        if (GUILayout.Button(buttonText, GUILayout.Height(26)))
                        {
                            string msg;
                            bool ok = DispatchWorkerForHaul(loco, destStation, chosenTrack, out msg);
                            _lastDispatchStatus = ok ? string.Format("<color=#00FF88>{0}</color>", msg) : string.Format("<color=#FF4444>{0}</color>", msg);
                        }
                        GUI.enabled = true;

                        if (!string.IsNullOrEmpty(_lastDispatchStatus))
                        {
                            GUILayout.Label(_lastDispatchStatus);
                        }
                    }
                    else
                    {
                        GUILayout.Label("<i>Stations are still loading...</i>");
                    }
                }
            }

            // 2. Active Haul Tasks List
            GUILayout.Space(8f);
            GUILayout.Label(string.Format("<b>--- Active Haul Tasks ({0}) ---</b>", ActiveTasks.Count));

            if (ActiveTasks.Count == 0)
            {
                GUILayout.Label("<i>No workers currently on duty.</i>");
            }
            else
            {
                for (int i = 0; i < ActiveTasks.Count; i++)
                {
                    var task = ActiveTasks[i];
                    if (task == null || task.LeadLocomotive == null) continue;

                    string dName = (task.DestinationStation != null && task.DestinationStation.stationInfo != null) ? task.DestinationStation.stationInfo.Name : "Destination";
                    string tName = (task.DestinationTrack != null) ? task.DestinationTrack.name : "Track";

                    GUILayout.BeginHorizontal();
                    GUILayout.Label(string.Format("• <b>{0}</b> -> {1} [{2}] | <b>{3:F0} km/h</b> | {4:F1} km left",
                        ModCompatManager.GetCarId(task.LeadLocomotive), dName, tName, task.CurrentSpeedKmh, task.RemainingDistance / 1000f));

                    if (GUILayout.Button("Cancel Task", GUILayout.Width(90)))
                    {
                        CancelTask(task);
                        break;
                    }
                    GUILayout.EndHorizontal();
                }
            }

            GUILayout.EndVertical();
        }

        #endregion
    }
}
