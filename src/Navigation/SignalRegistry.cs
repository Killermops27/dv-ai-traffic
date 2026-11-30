using System;
using System.Collections.Generic;
using AITraffic.Compat;
using DV.Simulation.Cars;
using Signals.Game.Railway;
using UnityEngine;
using DVSignal = Signals.Game.Signal;

namespace AITraffic.Navigation
{
    /// <summary>
    /// Information about a single Switch inside a Signal Block.
    /// </summary>
    public struct SwitchInfo
    {
        public Junction Junction;
        public byte RequiredBranch;
        public byte CurrentBranch
        {
            get { return Junction != null ? Junction.selectedBranch : (byte)0; }
        }
        public bool IsAligned
        {
            get { return Junction != null && Junction.selectedBranch == RequiredBranch; }
        }
    }

    /// <summary>
    /// Represents a dynamic Signal Block along the active train route (e.g. Block 1: Train to S1, Block 2: S1 to S2).
    /// </summary>
    public class SignalBlockInfo
    {
        public int BlockIndex;
        public DVSignal EntrySignal;
        public DVSignal ExitSignal;
        public float DistanceToEntry;
        public float DistanceToExit;
        public float BlockLength;
        public List<RailTrack> Tracks = new List<RailTrack>();
        public List<SwitchInfo> Switches = new List<SwitchInfo>();
        public bool IsClear = true;
        public bool IsPlayerOccupied = false;
        public bool AreSwitchesAligned
        {
            get
            {
                if (Switches == null || Switches.Count == 0) return true;
                for (int s = 0; s < Switches.Count; s++)
                {
                    if (!Switches[s].IsAligned) return false;
                }
                return true;
            }
        }
        public string AspectName = "Hp 1 (Green / Clear)";
        public Color AspectColor = new Color(0.0f, 1.0f, 0.55f);
    }

    /// <summary>
    /// Registry for DVSignals indexing, lookahead scanning, and dynamic block calculation.
    /// </summary>
    public static class SignalRegistry
    {
        private static readonly Dictionary<RailTrack, List<DVSignal>> s_trackSignals = new Dictionary<RailTrack, List<DVSignal>>();
        private static readonly Dictionary<RailTrack, RailTrackBogiesOnTrack> s_bogiesCache = new Dictionary<RailTrack, RailTrackBogiesOnTrack>();
        private static bool s_isInitialized = false;
        private static float s_lastScanTime = 0f;

        // CRITICAL INVARIANT [SIG-IDX-1]: world-load invalidation + bounded main-thread re-scan state.
        // s_worldLoadTime < 0 means "no re-scan window armed"; MaybeRescan() is a no-op until ResetForWorldLoad(armRescan: true).
        private static int s_indexedSignalCount = 0;
        private static int s_skippedNoPlacement = 0;
        private static int s_skippedNoTrack = 0;
        private static float s_worldLoadTime = -1f;
        private static bool s_rescan2sDone = false;
        private static bool s_rescan15sDone = false;

        // CRITICAL INVARIANT [SIG-RSV-1]: Bounded per-signal failure retry cooldown preventing per-tick DVSignals reservation storms.
        private static readonly Dictionary<DVSignal, float> s_signalReserveCooldownUntil = new Dictionary<DVSignal, float>();
        private const float SignalReserveFailureCooldownSec = 5.0f;

        private static RailTrackBogiesOnTrack GetBogiesOnTrack(RailTrack track)
        {
            if (track == null) return null;
            RailTrackBogiesOnTrack comp;
            if (s_bogiesCache.TryGetValue(track, out comp))
            {
                if (comp != null) return comp;
                s_bogiesCache.Remove(track);
            }
            var fetched = track.GetComponent<RailTrackBogiesOnTrack>();
            if (fetched != null) s_bogiesCache[track] = fetched;
            return fetched;
        }

        /// <summary>
        /// Retrieves player trainset, locomotive position, and current speed if available.
        /// </summary>
        public static bool TryGetPlayerTrainInfo(out Trainset playerTrainset, out Vector3 playerPosition, out float playerSpeedKmh)
        {
            playerTrainset = null;
            playerPosition = Vector3.zero;
            playerSpeedKmh = 0f;

            try
            {
                if (PlayerManager.Car != null)
                {
                    playerTrainset = PlayerManager.Car.trainset;
                    playerPosition = PlayerManager.Car.transform.position;
                    playerSpeedKmh = Mathf.Abs(PlayerManager.Car.GetForwardSpeed()) * 3.6f;
                    return true;
                }
                else if (PlayerManager.PlayerTransform != null)
                {
                    playerPosition = PlayerManager.PlayerTransform.position;
                    if (PlayerManager.LastLoco != null && PlayerManager.LastLoco.trainset != null && !AITraffic.Compat.ModCompatManager.IsAITrain(PlayerManager.LastLoco))
                    {
                        bool isNearPlayerTrain = false;
                        if (Vector3.Distance(playerPosition, PlayerManager.LastLoco.transform.position) <= 250f)
                        {
                            isNearPlayerTrain = true;
                        }
                        else if (PlayerManager.LastLoco.trainset.cars != null)
                        {
                            for (int i = 0; i < PlayerManager.LastLoco.trainset.cars.Count; i++)
                            {
                                var car = PlayerManager.LastLoco.trainset.cars[i];
                                if (car != null && Vector3.Distance(playerPosition, car.transform.position) <= 250f)
                                {
                                    isNearPlayerTrain = true;
                                    break;
                                }
                            }
                        }

                        if (isNearPlayerTrain)
                        {
                            playerTrainset = PlayerManager.LastLoco.trainset;
                            playerSpeedKmh = Mathf.Abs(PlayerManager.LastLoco.GetForwardSpeed()) * 3.6f;
                        }
                    }

                    // Player is on foot, not in a train
                    return true;
                }
            }
            catch { }

            return false;
        }

        /// <summary>
        /// Checks whether a DVSignals controller is within wake distance of ANY active AI train.
        /// Used by Harmony patch on BasicSignalController.ShouldUpdate to keep signals awake across the map.
        /// </summary>
        public static bool IsSignalNearAnyAITrain(Signals.Game.Controllers.BasicSignalController ctrl, float maxDist = 1500f)
        {
            if (ctrl == null) return false;
            if (Core.TrafficManager.Instance == null) return false;

            var engineers = Core.TrafficManager.Instance.ActiveEngineers;
            if (engineers == null || engineers.Count == 0) return false;

            Vector3 sigPos = (ctrl.Definition != null && ctrl.Definition.transform != null) ? ctrl.Definition.transform.position : ctrl.Position;
            float maxDistSq = maxDist * maxDist;

            for (int i = 0; i < engineers.Count; i++)
            {
                var eng = engineers[i];
                if (eng == null || eng.TrainCar == null) continue;

                float distSq = (eng.TrainCar.transform.position - sigPos).sqrMagnitude;
                if (distSq <= maxDistSq)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Flags a signal's block as dirty and forces an immediate state re-evaluation.
        /// </summary>
        public static void WakeAndForceUpdateSignal(DVSignal signal)
        {
            if (signal == null || signal.Controller == null) return;
            try
            {
                signal.Controller.RequestUpdate(2);
                // CRITICAL INVARIANT [RGR-03]: Controller.Update(true, true) touches Unity objects and DVSignals
                // block state and is main-thread only. Off-thread callers still flag the block dirty and request
                // an update; the Unity Update loop performs the actual re-evaluation.
                if (Main.IsBackgroundThread)
                {
                    if (signal.Block != null)
                    {
                        signal.Block.FlagAsDirty();
                    }
                    return;
                }
                if (signal.Block != null)
                {
                    signal.Block.FlagAsDirty();
                }
                signal.Controller.Update(true, true);
            }
            catch { }
        }

        /// <summary>
        /// Captures an O(1) immutable snapshot of all tracks currently occupied by the player
        /// (either boarded train, player locomotive, or player rolling stock).
        /// Executed on the main thread in < 0.02ms for thread-safe asynchronous pathfinding.
        /// </summary>
        public static HashSet<RailTrack> GetPlayerOccupiedTracks(Trainset ignoringTrainset = null)
        {
            var occupied = new HashSet<RailTrack>();

            if (Main.Settings != null && Main.Settings.RideAlongMode)
            {
                return occupied;
            }

            try
            {
                Trainset pTrainset;
                Vector3 pPos;
                float pSpeed;
                if (TryGetPlayerTrainInfo(out pTrainset, out pPos, out pSpeed) && pTrainset != null && pTrainset.cars != null)
                {
                    bool isIgnoringTrain = (ignoringTrainset != null && pTrainset == ignoringTrainset);
                    bool isAITrain = AITraffic.Compat.ModCompatManager.IsAITrain(pTrainset);

                    if (!isIgnoringTrain && !isAITrain)
                    {
                        for (int i = 0; i < pTrainset.cars.Count; i++)
                        {
                            var car = pTrainset.cars[i];
                            if (car == null) continue;
                            if (car.FrontBogie != null && car.FrontBogie.track != null) occupied.Add(car.FrontBogie.track);
                            if (car.RearBogie != null && car.RearBogie.track != null) occupied.Add(car.RearBogie.track);
                        }
                    }
                }

                if (PlayerManager.Car != null && (ignoringTrainset == null || PlayerManager.Car.trainset != ignoringTrainset))
                {
                    if (!AITraffic.Compat.ModCompatManager.IsAITrain(PlayerManager.Car))
                    {
                        if (PlayerManager.Car.FrontBogie != null && PlayerManager.Car.FrontBogie.track != null) occupied.Add(PlayerManager.Car.FrontBogie.track);
                        if (PlayerManager.Car.RearBogie != null && PlayerManager.Car.RearBogie.track != null) occupied.Add(PlayerManager.Car.RearBogie.track);
                    }
                }
            }
            catch { }

            return occupied;
        }

        private static readonly List<UpcomingSignal> s_playerSignalCheckScratch = new List<UpcomingSignal>(16);
        private static readonly List<RailTrack> s_playerAheadTracksScratch = new List<RailTrack>(4);

        /// <summary>
        /// Main-thread only ([RGR-03]). Returns true when a stopped player Trainset (&lt; 1.5 km/h) has a
        /// Governing Signal with a red/stop aspect (DisallowPassing) within maxSignalDistance ahead along an active facing direction.
        /// Used to distinguish a signal-queued player train from a parked/mid-block obstruction.
        /// </summary>
        public static bool IsPlayerTrainWaitingAtRedSignal(
            Trainset playerTrainset,
            float maxSignalDistance,
            Vector3 expectedTravelDir,
            out bool matchesExpectedDir,
            out Vector3 matchedDirection)
        {
            matchesExpectedDir = false;
            matchedDirection = Vector3.zero;
            if (Main.IsBackgroundThread || playerTrainset == null || playerTrainset.cars == null || playerTrainset.cars.Count == 0 || !ModCompatManager.IsDVSignalsLoaded)
                return false;

            if (!s_isInitialized || s_trackSignals.Count == 0)
            {
                Initialize();
            }

            TrainCar refLoco = null;
            if (PlayerManager.Car != null && PlayerManager.Car.trainset == playerTrainset && PlayerManager.Car.IsLoco)
                refLoco = PlayerManager.Car;
            else if (PlayerManager.LastLoco != null && PlayerManager.LastLoco.trainset == playerTrainset && PlayerManager.LastLoco.IsLoco)
                refLoco = PlayerManager.LastLoco;
            else
            {
                for (int i = 0; i < playerTrainset.cars.Count; i++)
                {
                    var c = playerTrainset.cars[i];
                    if (c != null && c.IsLoco) { refLoco = c; break; }
                }
            }
            if (refLoco == null)
                refLoco = playerTrainset.cars[0];
            if (refLoco == null)
                return false;

            // Check both ends (lead bogie forward and tail car opposite) so push-pull / mid-consist locomotives also resolve ahead signals cleanly.
            for (int dirTry = 0; dirTry < 2; dirTry++)
            {
                TrainCar probeCar = (dirTry == 0) ? refLoco : playerTrainset.cars[playerTrainset.cars.Count - 1];
                if (probeCar == null) continue;
                Bogie probeBogie = (dirTry == 0) ? (probeCar.FrontBogie ?? probeCar.RearBogie) : (probeCar.RearBogie ?? probeCar.FrontBogie);
                RailTrack trk = (probeBogie != null) ? probeBogie.track : null;
                if (trk == null || trk.curve == null || probeBogie.traveller == null) continue;

                double span = probeBogie.traveller.Span;
                float len = trk.curve.length;
                float t = (len > 0.01f) ? Mathf.Clamp01((float)(span / len)) : 0.5f;
                Vector3 tan = trk.curve.GetTangentAt(t);
                tan.y = 0f;
                if (tan.sqrMagnitude < 0.0001f) continue;
                tan.Normalize();

                float travelDirSign;
                if (expectedTravelDir.sqrMagnitude > 0.01f)
                {
                    float dotExp = Vector3.Dot(expectedTravelDir.normalized, tan);
                    if (Mathf.Abs(dotExp) < 0.1f) continue;
                    travelDirSign = (dotExp >= 0f) ? 1f : -1f;
                }
                else
                {
                    var graph = RailGraph.Instance;
                    RailEdge re = (graph != null && graph.IsInitialized) ? graph.GetEdge(trk) : null;
                    if (re != null && re.IsDoubleTrackMainline && re.ParallelEdge != null)
                    {
                        travelDirSign = re.IsRightHandInDirection(true) ? 1f : -1f;
                    }
                    else
                    {
                        travelDirSign = (Vector3.Dot(probeCar.transform.forward, tan) >= 0f) ? 1f : -1f;
                    }
                }

                // Walk up to 2 aligned tracks ahead from probeCar so signals just past the current switch mast are visible.
                s_playerAheadTracksScratch.Clear();
                s_playerAheadTracksScratch.Add(trk);
                RailTrack walkTrack = trk;
                bool walkFwd = travelDirSign >= 0f;
                for (int step = 0; step < 2; step++)
                {
                    Junction exitJunc = walkFwd ? walkTrack.outJunction : walkTrack.inJunction;
                    RailTrack nextTrack = null;
                    if (exitJunc != null)
                    {
                        if (exitJunc.inBranch != null && exitJunc.inBranch.track == walkTrack && exitJunc.outBranches != null &&
                            exitJunc.selectedBranch >= 0 && exitJunc.selectedBranch < exitJunc.outBranches.Count)
                        {
                            nextTrack = exitJunc.outBranches[exitJunc.selectedBranch]?.track;
                        }
                        else if (exitJunc.inBranch != null && exitJunc.inBranch.track != walkTrack)
                        {
                            nextTrack = exitJunc.inBranch.track;
                        }
                    }
                    if (nextTrack == null || nextTrack.curve == null || s_playerAheadTracksScratch.Contains(nextTrack)) break;
                    Vector3 curExitPos = walkFwd ? walkTrack.curve.GetPointAt(1f) : walkTrack.curve.GetPointAt(0f);
                    walkFwd = Vector3.Distance(curExitPos, nextTrack.curve.GetPointAt(0f)) <= Vector3.Distance(curExitPos, nextTrack.curve.GetPointAt(1f));
                    s_playerAheadTracksScratch.Add(nextTrack);
                    walkTrack = nextTrack;
                }

                s_playerSignalCheckScratch.Clear();
                if (TryFindUpcomingSignals(trk, span, travelDirSign, s_playerAheadTracksScratch, s_playerSignalCheckScratch))
                {
                    for (int s = 0; s < s_playerSignalCheckScratch.Count; s++)
                    {
                        var us = s_playerSignalCheckScratch[s];
                        if (us.Signal == null || us.Distance < 0f || us.Distance > maxSignalDistance) continue;
                        var eff = us.Signal.Parent != null ? us.Signal.Parent : us.Signal;
                        if (!IsGoverningSignal(eff)) continue;
                        bool isRed = eff.IsOn && !eff.IsOff && eff.CurrentAspect != null && eff.CurrentAspect.DisallowPassing;
                        if (isRed)
                        {
                            Vector3 worldDir = tan * travelDirSign;
                            matchedDirection = worldDir;
                            matchesExpectedDir = expectedTravelDir.sqrMagnitude > 0.01f && Vector3.Dot(expectedTravelDir.normalized, worldDir) > 0.2f;
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        public static Vector3 GetPlayerPosition()
        {
            if (PlayerManager.PlayerTransform != null) return PlayerManager.PlayerTransform.position;
            if (Camera.main != null) return Camera.main.transform.position;
            return Vector3.zero;
        }

        /// <summary>
        /// Checks whether a track segment is currently occupied by the player's train, rolling stock, or player avatar.
        /// </summary>
        public static bool IsTrackOccupiedByPlayer(RailTrack track, Trainset ignoringTrainset = null)
        {
            if (track == null) return false;

            // In Ride-Along mode, completely suppress player obstacle checks so the player can ride or observe freely
            if (Main.Settings != null && Main.Settings.RideAlongMode)
            {
                return false;
            }

            // 1. Check player's active trainset (when boarded in a car)
            try
            {
                Trainset pTrainset;
                Vector3 pPos;
                float pSpeed;
                if (TryGetPlayerTrainInfo(out pTrainset, out pPos, out pSpeed) && pTrainset != null && pTrainset.cars != null)
                {
                    // If player is on or riding ANY AI train, do not flag it as an opposing player obstacle
                    bool isIgnoringTrain = (ignoringTrainset != null && pTrainset == ignoringTrainset);
                    bool isAITrain = AITraffic.Compat.ModCompatManager.IsAITrain(pTrainset);

                    if (!isIgnoringTrain && !isAITrain)
                    {
                        for (int i = 0; i < pTrainset.cars.Count; i++)
                        {
                            var car = pTrainset.cars[i];
                            if (car == null) continue;
                            if (car.FrontBogie != null && car.FrontBogie.track == track) return true;
                            if (car.RearBogie != null && car.RearBogie.track == track) return true;
                        }
                    }
                }
            }
            catch { }

            // 2. Check rolling stock on track that is player-controlled (not AI traffic)
            var bogiesComp = GetBogiesOnTrack(track);
            if (bogiesComp != null && bogiesComp.bogiesOnTrack != null)
            {
                Trainset lastLocoTrainset = (PlayerManager.LastLoco != null && !AITraffic.Compat.ModCompatManager.IsAITrain(PlayerManager.LastLoco)) ? PlayerManager.LastLoco.trainset : null;

                foreach (var bogie in bogiesComp.bogiesOnTrack)
                {
                    if (bogie == null || bogie.Car == null) continue;
                    if (ignoringTrainset != null)
                    {
                        if (bogie.Car.trainset == ignoringTrainset) continue;
                        if (ignoringTrainset.cars != null && ignoringTrainset.cars.Contains(bogie.Car)) continue;
                    }

                    // CRITICAL: Any rolling stock belonging to ANY AI train is NEVER a player train!
                    if (AITraffic.Compat.ModCompatManager.IsAITrain(bogie.Car))
                    {
                        continue;
                    }

                    // If player is currently boarded in this car/trainset
                    if (PlayerManager.Car == bogie.Car || (PlayerManager.Car != null && PlayerManager.Car.trainset == bogie.Car.trainset))
                    {
                        return true;
                    }

                    // If this car is the player's last operated loco or part of that consist/trainset
                    if (bogie.Car == PlayerManager.LastLoco || (lastLocoTrainset != null && bogie.Car.trainset == lastLocoTrainset))
                    {
                        return true;
                    }

                    // If this is an active player locomotive (engine running or moving)
                    if (bogie.Car.IsLoco && !bogie.Car.preventDebtDisplay)
                    {
                        float spd = Mathf.Abs(bogie.Car.GetForwardSpeed());
                        if (spd > 0.5f) return true;
                        var ctrl = (bogie.Car.SimController != null) ? bogie.Car.SimController.controlsOverrider : bogie.Car.GetComponent<BaseControlsOverrider>();
                        if (ctrl != null && ctrl.EngineOnReader != null && ctrl.EngineOnReader.IsOn)
                        {
                            return true;
                        }
                    }
                }
            }

            // 3. Check player avatar proximity to track curve (< 20m)
            try
            {
                if (PlayerManager.PlayerTransform != null && track.curve != null)
                {
                    // If player is standing on/in the AI train, do not treat as an external obstacle
                    bool playerOnIgnoringTrain = false;
                    if (ignoringTrainset != null && ignoringTrainset.cars != null)
                    {
                        Vector3 playerPos = PlayerManager.PlayerTransform.position;
                        for (int i = 0; i < ignoringTrainset.cars.Count; i++)
                        {
                            var c = ignoringTrainset.cars[i];
                            if (c != null && Vector3.Distance(playerPos, c.transform.position) < 8.0f)
                            {
                                playerOnIgnoringTrain = true;
                                break;
                            }
                        }
                    }

                    if (!playerOnIgnoringTrain)
                    {
                        Vector3 playerPos = PlayerManager.PlayerTransform.position;
                        Vector3 midPoint = track.curve.GetPointAt(0.5f);
                        float trackLen = track.curve.length;
                        if (Vector3.Distance(playerPos, midPoint) <= (trackLen * 0.5f + 25f))
                        {
                            float dStart = Vector3.Distance(playerPos, track.curve.GetPointAt(0.0f));
                            float dEnd = Vector3.Distance(playerPos, track.curve.GetPointAt(1.0f));
                            float dMid = Vector3.Distance(playerPos, midPoint);
                            if (Mathf.Min(dStart, Mathf.Min(dEnd, dMid)) < 20f)
                            {
                                return true;
                            }
                        }
                    }
                }
            }
            catch { }

            return false;
        }

        /// <summary>
        /// Checks whether a track segment is currently occupied by an actual player train, PlayerManager.Car,
        /// LastLoco, or active non-AI locomotive (excluding player-avatar on-foot proximity checks).
        /// </summary>
        public static bool IsTrackOccupiedByPlayerTrain(RailTrack track, Trainset ignoringTrainset = null)
        {
            return IsTrackOccupiedByPlayerTrainAhead(track, 0.0, 0f, ignoringTrainset, checkAheadOnly: false);
        }

        /// <summary>
        /// Checks whether a track segment is occupied by a player train/loco, optionally filtering bogies on
        /// the current track to those strictly ahead of currentSpan in direction.
        /// </summary>
        public static bool IsTrackOccupiedByPlayerTrainAhead(
            RailTrack track,
            double currentSpan,
            float direction,
            Trainset ignoringTrainset = null,
            bool checkAheadOnly = true)
        {
            if (track == null) return false;
            if (Main.Settings != null && Main.Settings.RideAlongMode)
            {
                return false;
            }

            try
            {
                Trainset pTrainset;
                Vector3 pPos;
                float pSpeed;
                if (TryGetPlayerTrainInfo(out pTrainset, out pPos, out pSpeed) && pTrainset != null && pTrainset.cars != null)
                {
                    bool isIgnoringTrain = (ignoringTrainset != null && pTrainset == ignoringTrainset);
                    bool isAITrain = AITraffic.Compat.ModCompatManager.IsAITrain(pTrainset);

                    if (!isIgnoringTrain && !isAITrain)
                    {
                        for (int i = 0; i < pTrainset.cars.Count; i++)
                        {
                            var car = pTrainset.cars[i];
                            if (car == null) continue;
                            if (IsBogieOnTrackMatchingAhead(car.FrontBogie, track, currentSpan, direction, checkAheadOnly)) return true;
                            if (IsBogieOnTrackMatchingAhead(car.RearBogie, track, currentSpan, direction, checkAheadOnly)) return true;
                        }
                    }
                }
            }
            catch { }

            var bogiesComp = GetBogiesOnTrack(track);
            if (bogiesComp != null && bogiesComp.bogiesOnTrack != null)
            {
                Trainset lastLocoTrainset = (PlayerManager.LastLoco != null && !AITraffic.Compat.ModCompatManager.IsAITrain(PlayerManager.LastLoco)) ? PlayerManager.LastLoco.trainset : null;

                foreach (var bogie in bogiesComp.bogiesOnTrack)
                {
                    if (bogie == null || bogie.Car == null) continue;
                    if (!IsBogieOnTrackMatchingAhead(bogie, track, currentSpan, direction, checkAheadOnly)) continue;

                    if (ignoringTrainset != null)
                    {
                        if (bogie.Car.trainset == ignoringTrainset) continue;
                        if (ignoringTrainset.cars != null && ignoringTrainset.cars.Contains(bogie.Car)) continue;
                    }

                    if (AITraffic.Compat.ModCompatManager.IsAITrain(bogie.Car))
                    {
                        continue;
                    }

                    if (PlayerManager.Car == bogie.Car || (PlayerManager.Car != null && PlayerManager.Car.trainset == bogie.Car.trainset))
                    {
                        return true;
                    }

                    if (bogie.Car == PlayerManager.LastLoco || (lastLocoTrainset != null && bogie.Car.trainset == lastLocoTrainset))
                    {
                        return true;
                    }

                    if (bogie.Car.IsLoco && !bogie.Car.preventDebtDisplay)
                    {
                        float spd = Mathf.Abs(bogie.Car.GetForwardSpeed());
                        if (spd > 0.5f) return true;
                        var ctrl = (bogie.Car.SimController != null) ? bogie.Car.SimController.controlsOverrider : bogie.Car.GetComponent<BaseControlsOverrider>();
                        if (ctrl != null && ctrl.EngineOnReader != null && ctrl.EngineOnReader.IsOn)
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        private static bool IsBogieOnTrackMatchingAhead(Bogie bogie, RailTrack track, double currentSpan, float direction, bool checkAheadOnly)
        {
            if (bogie == null || bogie.track != track) return false;
            if (!checkAheadOnly || bogie.traveller == null) return true;
            double bSpan = bogie.traveller.Span;
            return (direction >= 0f) ? (bSpan > currentSpan + 0.5) : (bSpan < currentSpan - 0.5);
        }

        /// <summary>
        /// Checks whether a Switch or any of its connecting branches is currently occupied by the player.
        /// </summary>
        public static bool IsSwitchOccupiedByPlayer(Junction junction, Trainset ignoringTrainset = null)
        {
            if (junction == null) return false;

            if (Main.Settings != null && Main.Settings.RideAlongMode)
            {
                return false;
            }

            // 1. Check inBranch
            if (junction.inBranch != null && junction.inBranch.track != null)
            {
                if (IsTrackOccupiedByPlayer(junction.inBranch.track, ignoringTrainset)) return true;
            }

            // 2. Check outBranches
            if (junction.outBranches != null)
            {
                for (int i = 0; i < junction.outBranches.Count; i++)
                {
                    var branch = junction.outBranches[i];
                    if (branch != null && branch.track != null)
                    {
                        if (IsTrackOccupiedByPlayer(branch.track, ignoringTrainset)) return true;
                    }
                }
            }

            // 3. Proximity to Switch stand mechanism (30m)
            try
            {
                if (PlayerManager.PlayerTransform != null)
                {
                    bool playerOnIgnoringTrain = false;
                    if (ignoringTrainset != null && ignoringTrainset.cars != null)
                    {
                        Vector3 playerPos = PlayerManager.PlayerTransform.position;
                        for (int i = 0; i < ignoringTrainset.cars.Count; i++)
                        {
                            var c = ignoringTrainset.cars[i];
                            if (c != null && Vector3.Distance(playerPos, c.transform.position) < 8.0f)
                            {
                                playerOnIgnoringTrain = true;
                                break;
                            }
                        }
                    }

                    if (!playerOnIgnoringTrain)
                    {
                        if (Vector3.Distance(PlayerManager.PlayerTransform.position, junction.position) < 30f)
                        {
                            return true;
                        }
                    }
                }
            }
            catch { }

            return false;
        }

        public static void Initialize(bool force = false)
        {
            if (!ModCompatManager.IsDVSignalsLoaded)
            {
                s_trackSignals.Clear();
                s_isInitialized = true;
                return;
            }

            if (!force && s_isInitialized && s_trackSignals.Count > 0)
            {
                return;
            }

            s_trackSignals.Clear();
            s_lastScanTime = Time.time;
            s_indexedSignalCount = 0;
            s_skippedNoPlacement = 0;
            s_skippedNoTrack = 0;

            try
            {
                // CRITICAL INVARIANT [SIG-IDX-2]: index ONLY running heads (Controller.Signals[]).
                // ShuntingSignals[] (dwarf heads) and DisplaySignals[] (repeater plates, AllowReserving == false,
                // Block == null) must never enter the index -- on combined Entry/Exit masts they share the parent Controller.Type.
                bool indexedAny = false;
                var signalManager = Signals.Game.SignalManager.Instance;
                if (signalManager != null && signalManager.AllControllers != null)
                {
                    List<Signals.Game.Controllers.BasicSignalController> controllers = signalManager.AllControllers;
                    for (int c = 0; c < controllers.Count; c++)
                    {
                        var controller = controllers[c];
                        if (controller == null || controller.Signals == null) continue;
                        for (int i = 0; i < controller.Signals.Length; i++)
                        {
                            if (IndexSignal(controller.Signals[i])) indexedAny = true;
                        }
                    }
                }

                // Fallback: SignalManager not populated yet -> legacy SignalLight sweep (guarded by IndexSignal).
                if (!indexedAny)
                {
                    var lights = UnityEngine.Object.FindObjectsOfType<Signals.Game.Lights.SignalLight>();
                    if (lights != null)
                    {
                        for (int i = 0; i < lights.Length; i++)
                        {
                            if (lights[i] == null) continue;
                            IndexSignal(lights[i].Signal);
                        }
                    }
                }

                s_isInitialized = true;

                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                {
                    Main.ModEntry.Logger.Log(string.Format(
                        "[SignalRegistry] Indexed {0} running heads across {1} tracks (skipped: {2} without placement, {3} without track).",
                        s_indexedSignalCount, s_trackSignals.Count, s_skippedNoPlacement, s_skippedNoTrack));
                }
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Warning(string.Format("[SignalRegistry] Error indexing signals: {0}", ex.Message));
            }
        }
        /// <summary>
        /// Adds one running signal head to the track index, mapping sub-heads from the legacy SignalLight fallback
        /// to their parent mast while excluding ShuntingSignals[], DisplaySignals[], BufferStopSignalController,
        /// and StaticSignalController before counting skips.
        /// </summary>
        // CRITICAL INVARIANT [SIG-IDX-2]: reject IsShunting, !AllowReserving, and placement-less BufferStop/Static controllers before counting skips.
        private static bool IndexSignal(DVSignal sig)
        {
            if (sig == null) return false;

            if (sig.Parent != null) sig = sig.Parent;
            if (sig.IsShunting || !sig.AllowReserving) return false;

            if (sig.Controller == null) return false;
            if (sig.Controller is Signals.Game.Controllers.BufferStopSignalController ||
                sig.Controller is Signals.Game.Controllers.StaticSignalController)
            {
                return false;
            }
            if (!sig.Controller.PlacementInfo.HasValue)
            {
                s_skippedNoPlacement++;
                return false;
            }

            var info = sig.Controller.PlacementInfo.Value;
            if (info.Track == null)
            {
                s_skippedNoTrack++;
                return false;
            }

            List<DVSignal> list;
            if (!s_trackSignals.TryGetValue(info.Track, out list))
            {
                list = new List<DVSignal>();
                s_trackSignals[info.Track] = list;
            }

            if (list.Contains(sig)) return false;
            list.Add(sig);
            s_indexedSignalCount++;
            return true;
        }

        /// <summary>
        /// Invalidates the signal index on world load, toggle-on, or scene unload, and arms the bounded
        /// main-thread re-scan window when armRescan is true (post-load TrackChecker shifts PlacementInfo.Span).
        /// </summary>
        // CRITICAL INVARIANT [SIG-IDX-1]: clear stale RailTrack/DVSignal references and optionally arm bounded 2s/15s rescan.
        public static void ResetForWorldLoad(bool armRescan = true)
        {
            s_trackSignals.Clear();
            s_bogiesCache.Clear();
            s_signalReserveCooldownUntil.Clear();
            s_isInitialized = false;
            s_lastScanTime = 0f;
            s_indexedSignalCount = 0;
            s_skippedNoPlacement = 0;
            s_skippedNoTrack = 0;
            s_worldLoadTime = armRescan ? Time.time : -1f;
            s_rescan2sDone = false;
            s_rescan15sDone = false;
        }

        /// <summary>
        /// Main-thread only. Re-indexes once at ~2s and once at ~15s after a world load so signals whose
        /// placement data settles late are not permanently missing, then disarms the timer.
        /// </summary>
        public static void MaybeRescan()
        {
            // CRITICAL INVARIANT [RGR-03]: Unity object traversal / DVSignals scan is main-thread only.
            if (Main.IsBackgroundThread) return;
            if (s_worldLoadTime < 0f || s_rescan15sDone) return;

            float elapsed = Time.time - s_worldLoadTime;
            if (!s_rescan2sDone && elapsed >= 2f)
            {
                s_rescan2sDone = true;
                Initialize(force: true);
                return;
            }
            if (!s_rescan15sDone && elapsed >= 15f)
            {
                s_rescan15sDone = true;
                s_worldLoadTime = -1f;
                Initialize(force: true);
            }
        }



        public struct UpcomingSignal
        {
            public DVSignal Signal;
            public float Distance;
        }

        /// <summary>
        /// Checks if a signal is facing towards oncoming traffic for the given track traversal direction.
        /// In DVSignals:
        /// - A signal facing traffic moving forward along track curve (0 -> Length) points its mast/lamps towards 0 (TrackDirection.In = 1).
        /// - A signal facing traffic moving reverse along track curve (Length -> 0) points its mast/lamps towards Length (TrackDirection.Out = 0).
        /// When facing an approaching train, the signal forward vector and train movement vector point towards each other (Dot < 0).
        /// </summary>
        public static bool IsSignalFacingTrain(DVSignal sig, float traversalDirection)
        {
            if (sig == null || sig.Controller == null || !sig.Controller.PlacementInfo.HasValue) return false;

            var pInfo = sig.Controller.PlacementInfo.Value;
            int sigDir = (int)pInfo.Direction; // In DVSignals: 0 = Out (governs Length -> 0 traffic), 1 = In (governs 0 -> Length traffic)

            // 1. Physical 3D Mast Orientation Validation (Most accurate & foolproof):
            // In DVSignals, Definition.transform.forward points in the direction the signal faces (where lamps shine).
            // A signal governing oncoming traffic points its lamps TOWARDS the approaching train.
            // When a train is moving in traversalDirection, its movement vector is tangent * traversalDirection.
            // Therefore, signalForward and trainMoveVector point in OPPOSITE directions: Dot(signalForward, trainMoveVector) < 0.
            // (If Dot > 0, the train is looking at the back of the signal mast, i.e. it is an opposing signal for traffic in the other direction).
            if (sig.Controller.Definition != null && pInfo.Track != null && pInfo.Track.curve != null)
            {
                double span = pInfo.Span;
                double trackLen = pInfo.Track.curve.length;
                float frac = (trackLen > 0.1) ? Mathf.Clamp01((float)(span / trackLen)) : 0.5f;
                Vector3 tangent = pInfo.Track.curve.GetTangentAt(frac);
                Vector3 trainMoveVector = tangent * traversalDirection;
                Vector3 signalForward = sig.Controller.Definition.transform.forward;

                // Account for Double Track mod crossovers where RealisticSignalPlacer.cs applies flipFlag = true
                // This inverts transform.localScale.z, which physically mirrors the mast and effectively reverses the forward vector
                if (sig.Controller.Definition.transform.localScale.z < 0.0f)
                {
                    signalForward = -signalForward;
                }

                float dot = Vector3.Dot(signalForward, trainMoveVector);
                if (Mathf.Abs(dot) > 0.2f)
                {
                    return dot < 0.0f;
                }
            }

            // 2. Logical DVSignals PlacementInfo Direction Mapping Fallback:
            // Forward travel (moving 0 -> Length, traversalDirection >= 0): governed by TrackDirection.In (1) (signal faces towards span 0)
            // Reverse travel (moving Length -> 0, traversalDirection < 0): governed by TrackDirection.Out (0) (signal faces towards span Length)
            return (traversalDirection >= 0.0f) ? (sigDir == 1) : (sigDir == 0);
        }

        /// <summary>
        /// Checks whether a DVSignals signal acts as a Governing Signal (governs train movement / block entry / exit).
        /// Includes Main Signals, Entry Signals, Exit Signals, and Shunting Signals (Sperrsignale).
        /// Filters out Distant Signals and repeaters.
        /// </summary>
        public static bool IsGoverningSignal(DVSignal signal)
        {
            if (signal == null) return false;
            if (signal.Parent != null) return false; // Sub-Distant Signal repeater head mounted on main mast
            if (!signal.AllowReserving || signal.IsShunting) return false;

            // 1. Controller type & flags from DVSignals
            if (signal.Controller != null)
            {
                if (signal.Controller.Type == Signals.Game.SignalType.Distant || signal.Controller.Type == Signals.Game.SignalType.Repeater)
                {
                    return false;
                }
                if (signal.Controller is Signals.Game.Controllers.DistantSignalController)
                {
                    return false;
                }

                // CRITICAL INVARIANT [SIG-CLS-3]: type precedence. A positively-typed running head is governing
                // regardless of name/NameOverride/Definition. Standalone SignalType.Shunting dwarfs remain eligible
                // below (for FindFirstGoverningSignal pass-2 fallback) while DisplaySignals/IsShunting are rejected above.
                if (signal.Controller.Type == Signals.Game.SignalType.Mainline ||
                    signal.Controller.Type == Signals.Game.SignalType.Entry ||
                    signal.Controller.Type == Signals.Game.SignalType.Exit ||
                    signal.Controller.Type == Signals.Game.SignalType.ExitPax ||
                    signal.Controller.Type == Signals.Game.SignalType.ExitMainline ||
                    signal.Controller.Type == Signals.Game.SignalType.Spacing)
                {
                    return true;
                }

                // NOTICE: Do NOT check signal.Controller.ActingAsDistant!
                // In DVSignals, ActingAsDistant is true on any Main Signal that has a Distant Signal repeater attached to its mast!
                string ctrlName = signal.Controller.NameOverride ?? "";
                if (ctrlName.StartsWith("Ps ", StringComparison.OrdinalIgnoreCase) ||
                    ctrlName.StartsWith("Pp ", StringComparison.OrdinalIgnoreCase) ||
                    ctrlName.IndexOf("DISTANT", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    ctrlName.IndexOf("REPEATER", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return false;
                }
            }

            // CRITICAL INVARIANT [SIG-CLS-1]: a mast flagged on its SignalDefinition as combining distant aspects
            // with Main/Entry indications is NOT a pure distant signal. Pure distant and repeater masts are already
            // rejected above via SignalType.Distant, SignalType.Repeater and DistantSignalController. Never demote
            // station entry signals (e.g. OWC east 'A') via that definition flag -- doing so blocks reservation (Hp 0).

            // 3. Signal name / prefix (DVSignals German pack uses "Ps {0}" format for Distant Signals / Vorsignale)
            string sigName = signal.NameOverride ?? "";
            if (sigName.StartsWith("Ps ", StringComparison.OrdinalIgnoreCase) ||
                sigName.StartsWith("Pp ", StringComparison.OrdinalIgnoreCase) ||
                sigName.IndexOf("DISTANT", StringComparison.OrdinalIgnoreCase) >= 0 ||
                sigName.IndexOf("REPEATER", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Checks whether a DVSignals signal is a pure Distant Signal (Vorsignal), sub-distant board, or repeater.
        /// Pure Distant Signals do not command stops at their own mast, but give advance warning of downstream restrictions.
        /// </summary>
        // CRITICAL INVARIANT [SIG-CLS-2]: positive, type-driven definition. Do NOT collapse to '!IsGoverningSignal'
        // and do NOT normalize signal = signal.Parent first (Parent != null is Signal.DistantSignal, a mounted sub-distant head).
        // Combined Main/Entry masts intentionally return false so AIEngineer.cs:2444 does not treat green Hp 1 + Vr 0
        // as a red-signal stop; SpeedProfileGenerator.cs:829 handles Vr 0 braking directly.
        public static bool IsDistantSignal(DVSignal signal)
        {
            if (signal == null) return false;
            if (signal.Parent != null) return true; // Signal.DistantSignal sub-head mounted on a parent mast

            var ctrl = signal.Controller;
            if (ctrl != null)
            {
                if (ctrl is Signals.Game.Controllers.DistantSignalController) return true;
                if (ctrl.Type == Signals.Game.SignalType.Distant || ctrl.Type == Signals.Game.SignalType.Repeater) return true;
                if (ctrl.Type == Signals.Game.SignalType.Mainline ||
                    ctrl.Type == Signals.Game.SignalType.Entry ||
                    ctrl.Type == Signals.Game.SignalType.Exit ||
                    ctrl.Type == Signals.Game.SignalType.ExitPax ||
                    ctrl.Type == Signals.Game.SignalType.ExitMainline ||
                    ctrl.Type == Signals.Game.SignalType.Spacing ||
                    ctrl.Type == Signals.Game.SignalType.Shunting)
                {
                    return false;
                }

                string ctrlName = ctrl.NameOverride ?? "";
                if (ctrlName.StartsWith("Ps ", StringComparison.OrdinalIgnoreCase) ||
                    ctrlName.StartsWith("Pp ", StringComparison.OrdinalIgnoreCase) ||
                    ctrlName.IndexOf("DISTANT", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    ctrlName.IndexOf("REPEATER", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            string sigName = signal.NameOverride ?? "";
            if (sigName.StartsWith("Ps ", StringComparison.OrdinalIgnoreCase) ||
                sigName.StartsWith("Pp ", StringComparison.OrdinalIgnoreCase) ||
                sigName.IndexOf("DISTANT", StringComparison.OrdinalIgnoreCase) >= 0 ||
                sigName.IndexOf("REPEATER", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// Checks whether a DVSignals signal acts as a Main Signal (governs mainline Signal Block entry/exit).
        /// Filters out Shunting Signals, non-reservable display plates, and Distant Signal repeaters.
        /// </summary>
        // CRITICAL INVARIANT [SIG-CLS-3]: a main signal is any running head a train must obey as a mainline block boundary --
        // Mainline, Entry, Exit, ExitPax, ExitMainline or Spacing. Requires AllowReserving && !IsShunting; Shunting dwarfs and
        // pure Distant/Repeater heads are excluded. Never gate this back onto IsGoverningSignal alone.
        public static bool IsMainSignal(DVSignal signal)
        {
            if (signal == null) return false;
            if (signal.Parent != null) signal = signal.Parent;
            if (!signal.AllowReserving || signal.IsShunting) return false;
            var ctrl = signal.Controller;
            if (ctrl != null)
            {
                if (ctrl is Signals.Game.Controllers.DistantSignalController) return false;
                switch (ctrl.Type)
                {
                    case Signals.Game.SignalType.Mainline:
                    case Signals.Game.SignalType.Entry:
                    case Signals.Game.SignalType.Exit:
                    case Signals.Game.SignalType.ExitPax:
                    case Signals.Game.SignalType.ExitMainline:
                    case Signals.Game.SignalType.Spacing:
                        return true;
                    case Signals.Game.SignalType.Shunting:
                    case Signals.Game.SignalType.Distant:
                    case Signals.Game.SignalType.Repeater:
                        return false;
                }
            }
            return IsGoverningSignal(signal);
        }

        /// <summary>
        /// Finds the first Governing Signal (home/Main Signal) in the upcoming signals list, bypassing advance Distant Signals.
        /// Prioritizes Main Signals over Shunting Signals (dwarf) to prevent premature Shunting Signal reservations.
        /// </summary>
        public static DVSignal FindFirstGoverningSignal(IList<UpcomingSignal> upcomingSignals, out float distance)
        {
            distance = float.PositiveInfinity;
            if (upcomingSignals == null) return null;
            for (int i = 0; i < upcomingSignals.Count; i++)
            {
                var sigEntry = upcomingSignals[i];
                if (sigEntry.Signal == null) continue;
                var rawSig = sigEntry.Signal.Parent != null ? sigEntry.Signal.Parent : sigEntry.Signal;
                if (IsGoverningSignal(rawSig) && IsMainSignal(rawSig))
                {
                    distance = sigEntry.Distance;
                    return rawSig;
                }
            }
            for (int j = 0; j < upcomingSignals.Count; j++)
            {
                var sigEntry2 = upcomingSignals[j];
                if (sigEntry2.Signal == null) continue;
                var rawSig2 = sigEntry2.Signal.Parent != null ? sigEntry2.Signal.Parent : sigEntry2.Signal;
                if (IsGoverningSignal(rawSig2))
                {
                    distance = sigEntry2.Distance;
                    return rawSig2;
                }
            }
            return null;
        }

        /// <summary>
        /// Checks whether a DVSignal acts as a station Entry Signal (E-Sig / Einfahrsignal)
        /// or explicitly requires a Signal Reservation to display a clear aspect into a station/yard.
        /// </summary>
        public static bool IsEntrySignal(DVSignal signal)
        {
            if (signal == null) return false;
            if (signal.Parent != null) signal = signal.Parent;

            // 1. DVSignals controller Type & PrefabType classification
            if (signal.Controller != null)
            {
                if (signal.Controller.Type == Signals.Game.SignalType.Entry ||
                    signal.Controller.PrefabType == Signals.Game.PrefabType.Entry)
                {
                    return true;
                }
            }

            // 2. Definition name inspection
            if (signal.Definition != null && signal.Definition.gameObject != null)
            {
                string defName = signal.Definition.gameObject.name;
                if (defName.IndexOf("Entry", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    defName.IndexOf("Esig", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            // 3. Signal name / prefix inspection (covers German signal pack Esig naming)
            string name = GetSignalName(signal);
            if (!string.IsNullOrEmpty(name))
            {
                if (name.IndexOf("Esig", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("E-Sig", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Entry", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Einfahr", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            // 4. Aspect inspection: signal implements SpecialRequireReservationAspect
            if (signal.AllAspects != null)
            {
                for (int i = 0; i < signal.AllAspects.Length; i++)
                {
                    var aspect = signal.AllAspects[i];
                    if (aspect is Signals.Game.Aspects.SpecialRequireReservationAspect)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Checks whether a DVSignal acts as a station Exit Signal (Ausfahrsignal / Asig).
        /// </summary>
        public static bool IsExitSignal(DVSignal signal)
        {
            if (signal == null) return false;
            if (signal.Parent != null) signal = signal.Parent;

            // 1. DVSignals controller Type & PrefabType classification
            if (signal.Controller != null)
            {
                if (signal.Controller.Type == Signals.Game.SignalType.Exit ||
                    signal.Controller.Type == Signals.Game.SignalType.ExitPax ||
                    signal.Controller.Type == Signals.Game.SignalType.ExitMainline ||
                    signal.Controller.PrefabType == Signals.Game.PrefabType.Exit ||
                    signal.Controller.PrefabType == Signals.Game.PrefabType.ExitPax ||
                    signal.Controller.PrefabType == Signals.Game.PrefabType.ExitMainline)
                {
                    return true;
                }
            }

            // 2. Definition name inspection
            if (signal.Definition != null && signal.Definition.gameObject != null)
            {
                string defName = signal.Definition.gameObject.name;
                if (defName.IndexOf("Exit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    defName.IndexOf("Asig", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            // 3. Signal name / prefix inspection (covers German signal pack Asig naming)
            string name = GetSignalName(signal);
            if (!string.IsNullOrEmpty(name))
            {
                if (name.IndexOf("Asig", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("A-Sig", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Exit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Ausfahr", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Checks whether a DVSignal acts as a line-authorizing Governing Signal / Main Signal (Hauptsignal: Main/Exit/Entry/Block signal)
        /// capable of transitioning an AI movement from On-Sight Shunting Mode into full Line Speed.
        /// Filters out pure dwarf Shunting Signals (Sperrsignale) and Distant Signals (Vorsignale).
        /// </summary>
        // CRITICAL INVARIANT [SIG-CLS-3]: only Main Signals (never standalone SignalType.Shunting dwarfs
        // or DisplaySignals) may transition an AI train out of On-Sight Shunting Mode into full Line Speed.
        public static bool IsLineSpeedAuthorizingSignal(DVSignal signal)
        {
            return IsMainSignal(signal);
        }

        /// <summary>
        /// Checks whether a DVSignal (or any main signal head on its controller) is displaying a proceed/GO aspect (!DisallowPassing).
        /// </summary>
        public static bool IsSignalDisplayingClear(DVSignal signal)
        {
            if (signal == null || !ModCompatManager.IsDVSignalsLoaded) return false;
            var effSig = (signal.Parent != null) ? signal.Parent : signal;

            if (effSig.IsOn && effSig.CurrentAspect != null)
            {
                var def = effSig.CurrentAspect.GetDefinition();
                if (!effSig.CurrentAspect.DisallowPassing && (def == null || !def.DisallowPassing))
                {
                    return true;
                }
            }

            if (effSig.Controller != null && effSig.Controller.Signals != null)
            {
                for (int i = 0; i < effSig.Controller.Signals.Length; i++)
                {
                    var s = effSig.Controller.Signals[i];
                    if (s != null && s.IsOn && s.CurrentAspect != null)
                    {
                        var def = s.CurrentAspect.GetDefinition();
                        if (!s.CurrentAspect.DisallowPassing && (def == null || !def.DisallowPassing))
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Checks whether a DVSignal requires an explicit Signal Reservation via TrackReserver
        /// before it can show a non-Hp0 (clear) aspect.
        /// Includes station Entry Signals and Exit Signals configured with SpecialRequireReservationAspect.
        /// </summary>
        public static bool RequiresRouteReservation(DVSignal signal)
        {
            if (signal == null) return false;
            if (signal.Parent != null) signal = signal.Parent;

            if (IsEntrySignal(signal)) return true;

            if (IsExitSignal(signal))
            {
                return true;
            }

            if (signal.AllAspects != null)
            {
                for (int i = 0; i < signal.AllAspects.Length; i++)
                {
                    if (signal.AllAspects[i] is Signals.Game.Aspects.SpecialRequireReservationAspect)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private struct AspectPresentation
        {
            public readonly string DisplayName;
            public readonly string ColorHex;
            public readonly Color ColorValue;

            public AspectPresentation(string displayName, string colorHex, Color colorValue)
            {
                DisplayName = displayName;
                ColorHex = colorHex;
                ColorValue = colorValue;
            }
        }

        // CRITICAL INVARIANT [SIG-DSP-1]: Classify combined/distant expectation aspects (NEXT_STOP, RESTRICTED_NEXT_STOP, VR0, ExpectStop)
        // when DisallowPassing == false BEFORE matching bare "STOP" tokens so passable amber indications never render as Hp 0 (Red / Stop).
        private static AspectPresentation GetAspectPresentation(DVSignal signal)
        {
            if (signal == null)
                return new AspectPresentation("Clear / Open Route", "#AAAAAA", new Color(0.7f, 0.7f, 0.7f));
            if (signal.IsOff)
                return new AspectPresentation("Off", "#AAAAAA", new Color(0.7f, 0.7f, 0.7f));
            if (signal.CurrentAspect == null)
                return new AspectPresentation("Off / Clear", "#AAAAAA", new Color(0.7f, 0.7f, 0.7f));

            string id = signal.CurrentAspect.Id ?? string.Empty;
            bool disallow = signal.CurrentAspect.DisallowPassing;

            // Shunting stop / clear
            if (id.IndexOf("SH0", StringComparison.OrdinalIgnoreCase) >= 0 ||
                id.IndexOf("SHUNTING_DISALLOWED", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return new AspectPresentation("Sh 0 (Red / Stop)", "#FF4444", new Color(1.0f, 0.25f, 0.25f));
            }
            if (id.IndexOf("SH1", StringComparison.OrdinalIgnoreCase) >= 0 ||
                id.IndexOf("WHITE", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (!disallow && id.IndexOf("SHUNTING", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return new AspectPresentation("Sh 1 (White / Shunt)", "#E0E0FF", new Color(0.9f, 0.9f, 1.0f));
            }

            // Combined main+distant & pure distant expectation aspects (when mast itself is passable)
            if (!disallow)
            {
                if (id.IndexOf("RESTRICTED_NEXT_STOP", StringComparison.OrdinalIgnoreCase) >= 0)
                    return new AspectPresentation("Hp 2+Vr 0 (Slow / Expect Stop)", "#FFA500", new Color(1.0f, 0.65f, 0.0f));

                if (id.IndexOf("NEXT_STOP", StringComparison.OrdinalIgnoreCase) >= 0)
                    return new AspectPresentation("Hp 1+Vr 0 (Proceed / Expect Stop)", "#FFA500", new Color(1.0f, 0.65f, 0.0f));

                if (id.IndexOf("RESTRICTED_NEXT_RESTRICTED", StringComparison.OrdinalIgnoreCase) >= 0)
                    return new AspectPresentation("Hp 2+Vr 2 (Slow / Expect Slow)", "#FFD700", new Color(1.0f, 0.85f, 0.1f));

                if (id.IndexOf("NEXT_RESTRICTED", StringComparison.OrdinalIgnoreCase) >= 0)
                    return new AspectPresentation("Hp 1+Vr 2 (Proceed / Expect Slow)", "#FFD700", new Color(1.0f, 0.85f, 0.1f));

                if (id.IndexOf("VR0", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (id.IndexOf("EXPECT", StringComparison.OrdinalIgnoreCase) >= 0 && id.IndexOf("STOP", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    return new AspectPresentation("Vr 0 (Expect Stop)", "#FFA500", new Color(1.0f, 0.65f, 0.0f));
                }

                if (id.IndexOf("VR2", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (id.IndexOf("EXPECT", StringComparison.OrdinalIgnoreCase) >= 0 &&
                     (id.IndexOf("RESTRICTED", StringComparison.OrdinalIgnoreCase) >= 0 || id.IndexOf("SLOW", StringComparison.OrdinalIgnoreCase) >= 0)))
                {
                    return new AspectPresentation("Vr 2 (Expect Slow)", "#FFD700", new Color(1.0f, 0.85f, 0.1f));
                }

                if (id.IndexOf("VR1", StringComparison.OrdinalIgnoreCase) >= 0)
                    return new AspectPresentation("Vr 1 (Expect Clear)", "#00FF88", new Color(0.0f, 1.0f, 0.55f));
            }

            // Absolute stop aspects
            if (disallow ||
                id.IndexOf("HP0", StringComparison.OrdinalIgnoreCase) >= 0 ||
                id.IndexOf("AGAINST_PATH", StringComparison.OrdinalIgnoreCase) >= 0 ||
                string.Equals(id, "STOP", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("STOP_", StringComparison.OrdinalIgnoreCase))
            {
                return new AspectPresentation("Hp 0 (Red / Stop)", "#FF4444", new Color(1.0f, 0.25f, 0.25f));
            }

            // Slow / restricted aspects
            if (id.IndexOf("HP2", StringComparison.OrdinalIgnoreCase) >= 0 ||
                id.IndexOf("RESTRICTED", StringComparison.OrdinalIgnoreCase) >= 0 ||
                id.IndexOf("YELLOW", StringComparison.OrdinalIgnoreCase) >= 0 ||
                id.IndexOf("CAUTION", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return new AspectPresentation("Hp 2 (Yellow / Slow)", "#FFD700", new Color(1.0f, 0.85f, 0.1f));
            }

            // Clear aspects
            if (id.IndexOf("HP1", StringComparison.OrdinalIgnoreCase) >= 0 ||
                id.IndexOf("GREEN", StringComparison.OrdinalIgnoreCase) >= 0 ||
                id.IndexOf("CLEAR", StringComparison.OrdinalIgnoreCase) >= 0 ||
                string.Equals(id, "GO", StringComparison.OrdinalIgnoreCase))
            {
                return new AspectPresentation("Hp 1 (Green / Clear)", "#00FF88", new Color(0.0f, 1.0f, 0.55f));
            }

            return new AspectPresentation(id, "#FFFFFF", Color.white);
        }

        /// <summary>
        /// Gets a clean display string for a signal's current aspect (e.g. "Hp 1 (Green)", "Hp 0 (Red)", "Hp 2 (Yellow)").
        /// </summary>
        public static string GetAspectDisplayName(DVSignal signal)
        {
            return GetAspectPresentation(signal).DisplayName;
        }

        /// <summary>
        /// Gets a color hex string for GUI rendering corresponding to the signal aspect.
        /// </summary>
        public static string GetAspectColorHex(DVSignal signal)
        {
            return GetAspectPresentation(signal).ColorHex;
        }

        /// <summary>
        /// Gets a Color value corresponding to the signal aspect.
        /// </summary>
        public static Color GetAspectColor(DVSignal signal)
        {
            return GetAspectPresentation(signal).ColorValue;
        }

        /// <summary>
        /// Gets the human-readable display name of a signal.
        /// </summary>
        public static string GetSignalName(DVSignal signal)
        {
            if (signal == null) return "Signal";
            if (!string.IsNullOrEmpty(signal.Name)) return signal.Name;
            if (!string.IsNullOrEmpty(signal.InternalName)) return signal.InternalName;
            if (signal.Controller != null && !string.IsNullOrEmpty(signal.Controller.Name)) return signal.Controller.Name;
            return "Signal";
        }

        /// <summary>
        /// Gets the world-space position of a signal mast/light.
        /// </summary>
        public static Vector3 GetSignalPosition(DVSignal signal)
        {
            if (signal == null) return Vector3.zero;
            if (signal.Controller != null) return signal.Controller.Position;
            return Vector3.zero;
        }

        /// <summary>
        /// Determines whether a signal guards or loops through a topological Balloon Loop.
        /// When detected, Signal Reservation via TrackReserver is bypassed to prevent self-locking Hp 0 deadlocks.
        /// </summary>
        public static bool IsBalloonLoopSignal(DVSignal signal)
        {
            if (signal == null)
            {
                return false;
            }
            var effSig = signal.Parent != null ? signal.Parent : signal;
            TrackBlock trackBlock = effSig.Block ?? signal.Block;
            if (trackBlock != null && trackBlock.IsSelfLoop)
            {
                return true;
            }
            RailTrack track;
            double span;
            if (!TryGetSignalPlacement(effSig, out track, out span) || track == null)
            {
                return false;
            }
            Initialize(force: false);
            Junction guardedJunction = null;
            if (effSig.Controller != null && effSig.Controller.PlacementInfo.HasValue)
            {
                var pInfo = effSig.Controller.PlacementInfo.Value;
                guardedJunction = (pInfo.Direction == Signals.Game.TrackDirection.In) ? track.outJunction : track.inJunction;
            }
            if (guardedJunction == null)
            {
                guardedJunction = track.outJunction ?? track.inJunction;
            }
            if (guardedJunction == null)
            {
                return false;
            }
            RailTrack val = null;
            if (guardedJunction.inBranch != null && guardedJunction.inBranch.track == track)
            {
                if (guardedJunction.outBranches != null && guardedJunction.selectedBranch >= 0 && guardedJunction.selectedBranch < guardedJunction.outBranches.Count)
                {
                    val = guardedJunction.outBranches[guardedJunction.selectedBranch]?.track;
                }
            }
            else if (guardedJunction.inBranch != null)
            {
                val = guardedJunction.inBranch.track;
            }
            if (val == null)
            {
                return false;
            }
            HashSet<RailTrack> hashSet = new HashSet<RailTrack>();
            RailTrack val2 = val;
            Junction val3 = guardedJunction;
            for (int i = 0; i < 6; i++)
            {
                if (val2 == null || !hashSet.Add(val2))
                {
                    break;
                }
                if (s_trackSignals.TryGetValue(val2, out var value) && value != null)
                {
                    for (int j = 0; j < value.Count; j++)
                    {
                        DVSignal signalInfo = value[j];
                        if (signalInfo != null && signalInfo != effSig && signalInfo != signal && IsMainSignal(signalInfo))
                        {
                            return false;
                        }
                    }
                }
                Junction val4 = ((val2.inJunction == val3) ? val2.outJunction : val2.inJunction);
                if (val4 == null)
                {
                    break;
                }
                if (val4 == guardedJunction)
                {
                    return true;
                }
                RailTrack val5 = null;
                if (val4.inBranch != null && val4.inBranch.track == val2)
                {
                    if (val4.outBranches != null && val4.selectedBranch >= 0 && val4.selectedBranch < val4.outBranches.Count)
                    {
                        val5 = val4.outBranches[val4.selectedBranch]?.track;
                    }
                }
                else if (val4.inBranch != null)
                {
                    val5 = val4.inBranch.track;
                }
                if (val5 == track)
                {
                    return true;
                }
                val3 = val4;
                val2 = val5;
            }
            return false;
        }

        private static void RecordSignalReserveFailureCooldown(DVSignal signal)
        {
            if (signal == null) return;
            float now = Time.time;
            if (s_signalReserveCooldownUntil.Count > 256)
            {
                var expired = new List<DVSignal>();
                foreach (var kvp in s_signalReserveCooldownUntil)
                {
                    if (kvp.Key == null || kvp.Value <= now)
                        expired.Add(kvp.Key);
                }
                for (int i = 0; i < expired.Count; i++)
                    s_signalReserveCooldownUntil.Remove(expired[i]);
            }
            s_signalReserveCooldownUntil[signal] = now + SignalReserveFailureCooldownSec;
        }

        public static void ClearSignalReserveCooldown(DVSignal signal)
        {
            if (signal == null) return;
            if (signal.Parent != null) signal = signal.Parent;
            s_signalReserveCooldownUntil.Remove(signal);
        }

        /// <summary>
        /// Attempts to create a Signal Reservation on a DVSignal via DVSignals TrackReserver.
        /// This satisfies SpecialRequireReservationAspect and turns station Entry/Exit Signals from Hp 0 to Hp 1/Hp 2.
        /// </summary>
        // CRITICAL INVARIANT [SIG-RSV-1]: Pre-check overlap and enforce per-signal cooldown on reservation failure to suppress per-tick warning storms.
        public static bool TryReserveDVSignal(DVSignal signal)
        {
            if (signal == null || !ModCompatManager.IsDVSignalsLoaded) return false;
            if (signal.Parent != null) signal = signal.Parent;
            if (IsBalloonLoopSignal(signal))
            {
                ClearDVSignalReservation(signal);
                return false;
            }
            try
            {
                bool reserved = Signals.Game.Railway.TrackReserver.HasReservation(signal);
                if (!reserved)
                {
                    float cooldownUntil;
                    if (s_signalReserveCooldownUntil.TryGetValue(signal, out cooldownUntil) && Time.time < cooldownUntil)
                    {
                        return false;
                    }
                    if (Signals.Game.Railway.TrackReserver.IsSignalReservedByAnother(signal))
                    {
                        RecordSignalReserveFailureCooldown(signal);
                        return false;
                    }
                    reserved = Signals.Game.Railway.TrackReserver.ReserveForSignal(signal);
                    if (!reserved)
                    {
                        RecordSignalReserveFailureCooldown(signal);
                    }
                }
                if (reserved)
                {
                    s_signalReserveCooldownUntil.Remove(signal);
                    if (signal.Controller != null)
                    {
                        signal.Controller.RequestUpdate(1);
                    }
                }
                return reserved;
            }
            catch (Exception ex)
            {
                RecordSignalReserveFailureCooldown(signal);
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Warning(string.Format("[SignalRegistry] Error reserving DVSignal '{0}': {1}", GetSignalName(signal), ex.Message));
                return false;
            }
        }

        /// <summary>
        /// Clears an active Signal Reservation on a DVSignal via DVSignals TrackReserver.
        /// </summary>
        public static void ClearDVSignalReservation(DVSignal signal)
        {
            if (signal == null || !ModCompatManager.IsDVSignalsLoaded) return;
            if (signal.Parent != null) signal = signal.Parent;
            s_signalReserveCooldownUntil.Remove(signal);
            try
            {
                Signals.Game.Railway.TrackReserver.ClearFromSignal(signal);
                if (signal.Controller != null)
                {
                    signal.Controller.RequestUpdate(1);
                }
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Warning(string.Format("[SignalRegistry] Error clearing DVSignal reservation '{0}': {1}", GetSignalName(signal), ex.Message));
            }
        }

        /// <summary>
        /// Purges self-owned and orphaned DVSignal Signal Reservations holding tracks downstream along the specified station route.
        /// Strictly skips Signal Reservations held by other active AI trains or the player to prevent ping-pong oscillation.
        /// </summary>
        public static int PurgeDownstreamRouteReservations(
            IList<RailTrack> downstreamTracks,
            DVSignal entrySignal,
            AITraffic.Driver.AIEngineer requestingEngineer,
            HashSet<DVSignal> outClearedSignals = null)
        {
            if (!ModCompatManager.IsDVSignalsLoaded || downstreamTracks == null || downstreamTracks.Count == 0) return 0;
            int clearedCount = 0;
            try
            {
                var effectiveEntrySig = (entrySignal != null && entrySignal.Parent != null) ? entrySignal.Parent : entrySignal;
                for (int i = 0; i < downstreamTracks.Count; i++)
                {
                    var trk = downstreamTracks[i];
                    if (trk == null) continue;

                    DVSignal bySig;
                    if (Signals.Game.Railway.TrackReserver.IsTrackReserved(trk, out bySig))
                    {
                        if (bySig != null)
                        {
                            var effectiveBySig = bySig.Parent != null ? bySig.Parent : bySig;
                            if (effectiveBySig != effectiveEntrySig)
                            {
                                // 1. Do not purge player-reserved signal routes!
                                if (IsTrackReservedByPlayerSignal(trk))
                                {
                                    continue;
                                }

                                // 2. Check if reserved by another active AI train
                                var holdingEng = GetEngineerHoldingSignalReservation(effectiveBySig);
                                if (holdingEng != null && holdingEng != requestingEngineer)
                                {
                                    // Strictly NEVER steal or purge a reservation held by another active AI train!
                                    continue;
                                }

                                // 3. Either held by requestingEngineer itself (stale pass) or orphaned/ghost reservation
                                if (outClearedSignals == null || outClearedSignals.Add(effectiveBySig))
                                {
                                    ClearDVSignalReservation(effectiveBySig);
                                    clearedCount++;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Warning(string.Format("[SignalRegistry] Error purging downstream reservations: {0}", ex.Message));
            }
            return clearedCount;
        }

        /// <summary>
        /// Retrieves the active AIEngineer holding a Signal Reservation on the given DVSignal, if any.
        /// </summary>
        public static AITraffic.Driver.AIEngineer GetEngineerHoldingSignalReservation(DVSignal signal)
        {
            if (signal == null) return null;
            if (signal.Parent != null) signal = signal.Parent;
            var mgr = AITraffic.Core.TrafficManager.Instance;
            if (mgr != null && mgr.ActiveEngineers != null)
            {
                for (int i = 0; i < mgr.ActiveEngineers.Count; i++)
                {
                    var eng = mgr.ActiveEngineers[i];
                    if (eng != null && eng.HoldsSignalReservation(signal))
                    {
                        return eng;
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Looks up the Governing Signal (Main Signal, if any) on the specified track facing the specified direction of travel.
        /// Returns the signal and its placement span along the track.
        /// </summary>
        public static bool TryGetGoverningMainSignal(RailTrack track, bool forward, out DVSignal mainSignal, out double signalSpan)
        {
            mainSignal = null;
            signalSpan = 0.0;
            if (track == null || !ModCompatManager.IsDVSignalsLoaded) return false;

            List<DVSignal> curSignals;
            if (s_trackSignals.TryGetValue(track, out curSignals) && curSignals != null)
            {
                float dir = forward ? 1.0f : -1.0f;
                for (int i = 0; i < curSignals.Count; i++)
                {
                    var sig = curSignals[i];
                    if (sig == null || sig.Controller == null || !sig.Controller.PlacementInfo.HasValue) continue;
                    if (!IsSignalFacingTrain(sig, dir)) continue;

                    var effSig = sig.Parent != null ? sig.Parent : sig;
                    if (IsMainSignal(effSig))
                    {
                        mainSignal = effSig;
                        signalSpan = sig.Controller.PlacementInfo.Value.Span;
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Looks up the primary stopping signal (Exit Signal, Shunting Signal, or non-Entry Governing Signal)
        /// on a destination track facing the arriving train's direction of travel along that track.
        /// Returns the first such signal encountered along the travel direction and its distance back from
        /// the exit end of the destination track.
        /// </summary>
        public static bool TryGetDestinationStopSignal(RailTrack destTrack, bool forward, out DVSignal stopSignal, out float distFromTrackExit)
        {
            stopSignal = null;
            distFromTrackExit = 0f;
            if (destTrack == null || destTrack.curve == null || !ModCompatManager.IsDVSignalsLoaded) return false;

            if (!s_isInitialized || s_trackSignals.Count == 0)
            {
                Initialize();
            }

            List<DVSignal> sigList;
            if (!s_trackSignals.TryGetValue(destTrack, out sigList) || sigList == null || sigList.Count == 0)
            {
                return false;
            }

            float trackLen = destTrack.curve.length;
            float dir = forward ? 1.0f : -1.0f;
            float bestDistFromEntry = float.PositiveInfinity;

            for (int i = 0; i < sigList.Count; i++)
            {
                var sig = sigList[i];
                if (sig == null || sig.Controller == null || !sig.Controller.PlacementInfo.HasValue) continue;
                if (!IsSignalFacingTrain(sig, dir)) continue;

                var effSig = sig.Parent != null ? sig.Parent : sig;
                if (IsEntrySignal(effSig)) continue;
                bool isExitOrShunt = IsExitSignal(effSig) ||
                                     (effSig.Controller != null && effSig.Controller.Type == Signals.Game.SignalType.Shunting) ||
                                     IsGoverningSignal(effSig);
                if (!isExitOrShunt) continue;

                double sigSpan = sig.Controller.PlacementInfo.Value.Span;
                float distFromEntry = forward ? (float)sigSpan : (trackLen - (float)sigSpan);
                distFromEntry = Mathf.Clamp(distFromEntry, 0f, trackLen);

                if (distFromEntry < bestDistFromEntry)
                {
                    bestDistFromEntry = distFromEntry;
                    stopSignal = effSig;
                }
            }

            if (stopSignal != null)
            {
                distFromTrackExit = Mathf.Max(0f, trackLen - bestDistFromEntry);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Retrieves the track and placement span for a DVSignal or its parent/controller.
        /// </summary>
        public static bool TryGetSignalPlacement(DVSignal signal, out RailTrack track, out double span)
        {
            track = null;
            span = 0.0;
            if (signal == null || !ModCompatManager.IsDVSignalsLoaded) return false;

            if (signal.Controller != null && signal.Controller.PlacementInfo.HasValue)
            {
                var p = signal.Controller.PlacementInfo.Value;
                track = p.Track;
                span = p.Span;
                if (track != null) return true;
            }

            if (signal.Parent != null && signal.Parent.Controller != null && signal.Parent.Controller.PlacementInfo.HasValue)
            {
                var p = signal.Parent.Controller.PlacementInfo.Value;
                track = p.Track;
                span = p.Span;
                if (track != null) return true;
            }

            return false;
        }

        /// <summary>
        /// Checks whether a DVSignal Signal Reservation is held by an active AI train.
        /// </summary>
        public static bool IsSignalReservedByAI(DVSignal signal)
        {
            if (signal == null) return false;
            if (signal.Parent != null) signal = signal.Parent;
            var mgr = AITraffic.Core.TrafficManager.Instance;
            if (mgr != null && mgr.ActiveEngineers != null)
            {
                for (int i = 0; i < mgr.ActiveEngineers.Count; i++)
                {
                    var eng = mgr.ActiveEngineers[i];
                    if (eng != null && eng.HoldsSignalReservation(signal))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Checks whether a track has a Signal Reservation from a player signal route in DVSignals.
        /// </summary>
        public static bool IsTrackReservedByPlayerSignal(RailTrack track)
        {
            if (track == null || !ModCompatManager.IsDVSignalsLoaded) return false;
            try
            {
                DVSignal by;
                if (Signals.Game.Railway.TrackReserver.IsTrackReserved(track, out by))
                {
                    if (by != null && !IsSignalReservedByAI(by))
                    {
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Checks whether currentTrack has a player signal reservation that is not solely from a
        /// same-direction signal already passed behind currentSpan.
        /// </summary>
        public static bool IsTrackReservedByAheadOrOpposingPlayerSignal(RailTrack currentTrack, double currentSpan, float direction)
        {
            if (currentTrack == null || !ModCompatManager.IsDVSignalsLoaded) return false;
            try
            {
                DVSignal by;
                if (Signals.Game.Railway.TrackReserver.IsTrackReserved(currentTrack, out by))
                {
                    if (by != null && !IsSignalReservedByAI(by))
                    {
                        RailTrack sigTrack;
                        double sigSpan;
                        if (TryGetSignalPlacement(by, out sigTrack, out sigSpan) &&
                            sigTrack == currentTrack &&
                            IsSignalFacingTrain(by, direction))
                        {
                            bool behindTrain = (direction >= 0f) ? (sigSpan < currentSpan - 0.5) : (sigSpan > currentSpan + 0.5);
                            if (behindTrain)
                            {
                                return false;
                            }
                        }
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Checks whether any branch connected to a Switch has a Signal Reservation from a player signal route in DVSignals.
        /// </summary>
        public static bool IsSwitchReservedByPlayerSignal(Junction junction)
        {
            if (junction == null || !ModCompatManager.IsDVSignalsLoaded) return false;
            try
            {
                if (junction.inBranch != null && junction.inBranch.track != null)
                {
                    if (IsTrackReservedByPlayerSignal(junction.inBranch.track)) return true;
                }
                if (junction.outBranches != null)
                {
                    for (int i = 0; i < junction.outBranches.Count; i++)
                    {
                        var b = junction.outBranches[i];
                        if (b != null && b.track != null)
                        {
                            if (IsTrackReservedByPlayerSignal(b.track)) return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        // CRITICAL INVARIANT [JNC-09]: Resolve AI engineer holding DVSignals Signal Reservation on any branch of a Switch for Crossover deadlock preemption
        /// <summary>
        /// Retrieves the active AIEngineer holding a DVSignals Signal Reservation on any branch connected to the given Switch, if any.
        /// </summary>
        public static AITraffic.Driver.AIEngineer GetEngineerReservingSwitchSignal(Junction junction)
        {
            if (junction == null || !ModCompatManager.IsDVSignalsLoaded) return null;
            try
            {
                DVSignal by;
                if (junction.inBranch != null && junction.inBranch.track != null)
                {
                    if (Signals.Game.Railway.TrackReserver.IsTrackReserved(junction.inBranch.track, out by) && by != null)
                    {
                        var eng = GetEngineerHoldingSignalReservation(by);
                        if (eng != null) return eng;
                    }
                }
                if (junction.outBranches != null)
                {
                    for (int i = 0; i < junction.outBranches.Count; i++)
                    {
                        var b = junction.outBranches[i];
                        if (b != null && b.track != null)
                        {
                            if (Signals.Game.Railway.TrackReserver.IsTrackReserved(b.track, out by) && by != null)
                            {
                                var eng = GetEngineerHoldingSignalReservation(by);
                                if (eng != null) return eng;
                            }
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// Finds the connecting Switch (DV Junction) between two consecutive route tracks and determines the required branch index.
        /// </summary>
        public static bool TryGetSwitchBetweenTracks(RailTrack trackA, RailTrack trackB, out Junction junction, out byte requiredBranch)
        {
            junction = null;
            requiredBranch = 0;

            if (trackA == null || trackB == null) return false;

            Junction[] candidates = new Junction[] { trackA.outJunction, trackA.inJunction, trackB.inJunction, trackB.outJunction };
            for (int c = 0; c < candidates.Length; c++)
            {
                var junc = candidates[c];
                if (junc == null) continue;

                // 1. Facing move: trackA is inBranch, diverging to trackB (one of outBranches)
                if (junc.inBranch != null && junc.inBranch.track == trackA)
                {
                    if (junc.outBranches != null)
                    {
                        for (byte i = 0; i < (byte)junc.outBranches.Count; i++)
                        {
                            var branch = junc.outBranches[i];
                            if (branch != null && branch.track == trackB)
                            {
                                junction = junc;
                                requiredBranch = i;
                                return true;
                            }
                        }
                    }
                }

                // 2. Trailing move: trackA is one of outBranches, converging to trackB (the inBranch)
                if (junc.inBranch != null && junc.inBranch.track == trackB)
                {
                    if (junc.outBranches != null)
                    {
                        for (byte i = 0; i < (byte)junc.outBranches.Count; i++)
                        {
                            var branch = junc.outBranches[i];
                            if (branch != null && branch.track == trackA)
                            {
                                junction = junc;
                                requiredBranch = i;
                                return true;
                            }
                        }
                    }
                }

                // 3. Out-to-out or multi-branch connectivity
                if (junc.outBranches != null)
                {
                    bool hasA = false;
                    bool hasB = false;
                    byte branchIdx = 0;
                    for (byte i = 0; i < (byte)junc.outBranches.Count; i++)
                    {
                        var branch = junc.outBranches[i];
                        if (branch != null)
                        {
                            if (branch.track == trackA) hasA = true;
                            if (branch.track == trackB) { hasB = true; branchIdx = i; }
                        }
                    }
                    if (hasA && hasB)
                    {
                        junction = junc;
                        requiredBranch = branchIdx;
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Calculates upcoming Signal Blocks along the active route tracks:
        /// - Block 1: From train's current track to next upcoming Main Signal (S1).
        /// - Block 2: From S1 to subsequent downstream Main Signal (S2), up to 1500m ahead.
        /// Extracts all Switches inside each Signal Block and computes clearance state.
        /// </summary>
        private sealed class UpcomingSignalDistanceComparer : IComparer<UpcomingSignal>
        {
            public int Compare(UpcomingSignal a, UpcomingSignal b)
            {
                return a.Distance.CompareTo(b.Distance);
            }
        }

        private static readonly UpcomingSignalDistanceComparer s_signalDistanceComparer = new UpcomingSignalDistanceComparer();
        private static readonly List<UpcomingSignal> s_aheadSignalsScratch = new List<UpcomingSignal>(16);

        // CRITICAL INVARIANT [RGR-11]: Per-train SignalBlockInfo isolation; never share static SignalBlockInfo instances across trains
        private static SignalBlockInfo GetOrCreatePooledBlock(List<SignalBlockInfo> results, int poolIdx, int blockIndex, DVSignal entrySignal, float distToEntry)
        {
            while (results.Count <= poolIdx)
            {
                results.Add(new SignalBlockInfo());
            }

            var blk = results[poolIdx];
            if (blk == null)
            {
                blk = new SignalBlockInfo();
                results[poolIdx] = blk;
            }
            blk.BlockIndex = blockIndex;
            blk.EntrySignal = entrySignal;
            blk.ExitSignal = null;
            blk.DistanceToEntry = distToEntry;
            blk.DistanceToExit = 0f;
            blk.BlockLength = 0f;
            blk.Tracks.Clear();
            blk.Switches.Clear();
            blk.IsClear = true;
            blk.IsPlayerOccupied = false;
            blk.AspectName = null;
            blk.AspectColor = Color.white;
            return blk;
        }

        public static bool CalculateUpcomingSignalBlocks(
            RailTrack currentTrack,
            double currentSpan,
            float direction,
            IList<RailTrack> upcomingRoute,
            Trainset myTrainset,
            List<SignalBlockInfo> results,
            float maxHorizon = 1500f)
        {
            if (results == null) return false;

            if (currentTrack == null)
            {
                results.Clear();
                return false;
            }

            if (!s_isInitialized || s_trackSignals.Count == 0)
            {
                Initialize();
            }

            int poolIdx = 0;
            var currentBlock = GetOrCreatePooledBlock(results, poolIdx++, 1, null, 0f);

            float accumulatedDist = 0.0f;
            RailTrack prevTrack = currentTrack;
            currentBlock.Tracks.Add(currentTrack);

            // 1. Check current track for physical train obstacles
            var curBogies = GetBogiesOnTrack(currentTrack);
            if (curBogies != null && curBogies.bogiesOnTrack != null)
            {
                foreach (var bogie in curBogies.bogiesOnTrack)
                {
                    if (bogie == null || bogie.Car == null) continue;
                    if (myTrainset != null && (bogie.Car.trainset == myTrainset || (myTrainset.cars != null && myTrainset.cars.Contains(bogie.Car)))) continue;

                    double bSpan = bogie.traveller != null ? bogie.traveller.Span : 0.0;
                    if ((direction >= 0.0f && bSpan > currentSpan) || (direction < 0.0f && bSpan < currentSpan))
                    {
                        currentBlock.IsClear = false;
                    }
                }
            }

            if (IsTrackOccupiedByPlayer(currentTrack, myTrainset))
            {
                currentBlock.IsPlayerOccupied = true;
                currentBlock.IsClear = false;
            }

            // Check current track for signals ahead of train (sorted by distance)
            List<DVSignal> curSignals;
            if (s_trackSignals.TryGetValue(currentTrack, out curSignals) && curSignals != null)
            {
                var aheadSignals = s_aheadSignalsScratch;
                aheadSignals.Clear();
                for (int i = 0; i < curSignals.Count; i++)
                {
                    var sig = curSignals[i];
                    if (sig == null || sig.Controller == null || !sig.Controller.PlacementInfo.HasValue) continue;
                    if (!IsSignalFacingTrain(sig, direction)) continue;

                    var pInfo = sig.Controller.PlacementInfo.Value;
                    double sigSpan = pInfo.Span;
                    float dist = (direction >= 0.0f) ? (float)(sigSpan - currentSpan) : (float)(currentSpan - sigSpan);

                    if (dist >= 0.0f)
                    {
                        aheadSignals.Add(new UpcomingSignal { Signal = sig, Distance = dist });
                    }
                }

                if (aheadSignals.Count > 1)
                {
                    aheadSignals.Sort(s_signalDistanceComparer);
                }

                for (int i = 0; i < aheadSignals.Count; i++)
                {
                    var sig = aheadSignals[i].Signal;
                    float dist = aheadSignals[i].Distance;
                    var effectiveSig = (sig != null && sig.Parent != null) ? sig.Parent : sig;
                    if (IsGoverningSignal(effectiveSig) && IsMainSignal(effectiveSig))
                    {
                        sig = effectiveSig;
                        if (currentBlock.BlockIndex == 1)
                        {
                            currentBlock.ExitSignal = sig;
                            currentBlock.DistanceToExit = dist;
                            currentBlock.BlockLength = dist - currentBlock.DistanceToEntry;
                            currentBlock.AspectName = GetAspectDisplayName(sig);
                            currentBlock.AspectColor = GetAspectColor(sig);

                            currentBlock = GetOrCreatePooledBlock(results, poolIdx++, 2, sig, dist);
                        }
                        else if (currentBlock.BlockIndex == 2)
                        {
                            currentBlock.ExitSignal = sig;
                            currentBlock.DistanceToExit = dist;
                            currentBlock.BlockLength = dist - currentBlock.DistanceToEntry;
                            currentBlock.AspectName = GetAspectDisplayName(sig);
                            currentBlock.AspectColor = GetAspectColor(sig);
                            break;
                        }
                    }
                }
            }

            double trackLen = currentTrack.curve != null ? currentTrack.curve.length : 100.0;
            accumulatedDist += (direction >= 0.0f) ? Mathf.Max(0.0f, (float)(trackLen - currentSpan)) : Mathf.Max(0.0f, (float)currentSpan);

            // 2. Traverse upcoming route tracks
            if (upcomingRoute != null && upcomingRoute.Count > 0)
            {
                Vector3 lastTrackExitPos = (currentTrack.curve != null)
                    ? ((direction >= 0.0f) ? currentTrack.curve.GetPointAt(1.0f) : currentTrack.curve.GetPointAt(0.0f))
                    : Vector3.zero;

                for (int r = 0; r < upcomingRoute.Count; r++)
                {
                    var rTrack = upcomingRoute[r];
                    if (rTrack == null || rTrack.curve == null) continue;
                    if (rTrack == currentTrack) continue;

                    Vector3 startPos = rTrack.curve.GetPointAt(0.0f);
                    Vector3 endPos = rTrack.curve.GetPointAt(1.0f);

                    float distToStart = Vector3.Distance(lastTrackExitPos, startPos);
                    float distToEnd = Vector3.Distance(lastTrackExitPos, endPos);
                    float routeDir = (distToStart <= distToEnd) ? 1.0f : -1.0f;
                    lastTrackExitPos = (routeDir >= 0.0f) ? endPos : startPos;

                    double rTrackLen = rTrack.curve.length;

                    // Check Switch between prevTrack and rTrack
                    Junction junction;
                    byte requiredBranch;
                    if (TryGetSwitchBetweenTracks(prevTrack, rTrack, out junction, out requiredBranch))
                    {
                        currentBlock.Switches.Add(new SwitchInfo
                        {
                            Junction = junction,
                            RequiredBranch = requiredBranch
                        });
                    }

                    currentBlock.Tracks.Add(rTrack);

                    // Check physical obstacles on rTrack
                    var rBogies = GetBogiesOnTrack(rTrack);
                    if (rBogies != null && rBogies.bogiesOnTrack != null && rBogies.bogiesOnTrack.Count > 0)
                    {
                        foreach (var bogie in rBogies.bogiesOnTrack)
                        {
                            if (bogie == null || bogie.Car == null) continue;
                            if (myTrainset != null && (bogie.Car.trainset == myTrainset || (myTrainset.cars != null && myTrainset.cars.Contains(bogie.Car)))) continue;
                            currentBlock.IsClear = false;
                        }
                    }

                    if (IsTrackOccupiedByPlayer(rTrack, myTrainset))
                    {
                        currentBlock.IsPlayerOccupied = true;
                        currentBlock.IsClear = false;
                    }

                    // Check signals on rTrack (sorted by distance)
                    bool reachedS2 = false;
                    List<DVSignal> rSignals;
                    if (s_trackSignals.TryGetValue(rTrack, out rSignals) && rSignals != null)
                    {
                        var trackAheadSignals = s_aheadSignalsScratch;
                        trackAheadSignals.Clear();
                        for (int i = 0; i < rSignals.Count; i++)
                        {
                            var sig = rSignals[i];
                            if (sig == null || sig.Controller == null || !sig.Controller.PlacementInfo.HasValue) continue;
                            if (!IsSignalFacingTrain(sig, routeDir)) continue;

                            var pInfo = sig.Controller.PlacementInfo.Value;
                            double sSpan = pInfo.Span;
                            float distFromEntry = (routeDir >= 0.0f) ? (float)sSpan : (float)(rTrackLen - sSpan);
                            float sigDist = accumulatedDist + distFromEntry;

                            trackAheadSignals.Add(new UpcomingSignal { Signal = sig, Distance = sigDist });
                        }

                        if (trackAheadSignals.Count > 1)
                        {
                            trackAheadSignals.Sort(s_signalDistanceComparer);
                        }

                        for (int i = 0; i < trackAheadSignals.Count; i++)
                        {
                            var sig = trackAheadSignals[i].Signal;
                            float sigDist = trackAheadSignals[i].Distance;
                            var effectiveSig = (sig != null && sig.Parent != null) ? sig.Parent : sig;

                            if (IsGoverningSignal(effectiveSig) && IsMainSignal(effectiveSig))
                            {
                                sig = effectiveSig;
                                currentBlock.ExitSignal = sig;
                                currentBlock.DistanceToExit = sigDist;
                                currentBlock.BlockLength = sigDist - currentBlock.DistanceToEntry;
                                currentBlock.AspectName = GetAspectDisplayName(sig);
                                currentBlock.AspectColor = GetAspectColor(sig);

                                int nextIdx = currentBlock.BlockIndex + 1;
                                if (nextIdx <= 4 && accumulatedDist < maxHorizon)
                                {
                                    currentBlock = GetOrCreatePooledBlock(results, poolIdx++, nextIdx, sig, sigDist);
                                }
                                else
                                {
                                    reachedS2 = true;
                                    break;
                                }
                            }
                        }
                    }

                    accumulatedDist += (float)rTrackLen;
                    prevTrack = rTrack;

                    if (reachedS2 || accumulatedDist >= maxHorizon)
                    {
                        break;
                    }
                }
            }

            while (results.Count > poolIdx)
            {
                results.RemoveAt(results.Count - 1);
            }

            // Finalize open blocks
            for (int b = 0; b < results.Count; b++)
            {
                var blk = results[b];
                if (blk.DistanceToExit <= 0f || float.IsInfinity(blk.DistanceToExit))
                {
                    blk.DistanceToExit = accumulatedDist;
                    blk.BlockLength = Mathf.Max(0f, accumulatedDist - blk.DistanceToEntry);
                    if (string.IsNullOrEmpty(blk.AspectName) || blk.AspectName == "Clear / Open Route")
                    {
                        blk.AspectName = (blk.ExitSignal != null) ? GetAspectDisplayName(blk.ExitSignal) : ((blk.EntrySignal != null) ? GetAspectDisplayName(blk.EntrySignal) : "Hp 1 (Clear / Open Route)");
                        blk.AspectColor = GetAspectColor(blk.ExitSignal ?? blk.EntrySignal);
                    }
                }
            }

            return results.Count > 0;
        }

        /// <summary>
        /// Scans and returns all upcoming signals along the active route within lookahead horizon,
        /// sorted in ascending order of distance, strictly filtering for signals facing oncoming traffic.
        /// </summary>
        public static bool TryFindUpcomingSignals(
            RailTrack currentTrack,
            double currentSpan,
            float direction,
            IList<RailTrack> upcomingRoute,
            List<UpcomingSignal> results)
        {
            if (results == null) return false;
            results.Clear();

            if (!ModCompatManager.IsDVSignalsLoaded || currentTrack == null)
            {
                return false;
            }

            if (!s_isInitialized || s_trackSignals.Count == 0)
            {
                Initialize();
            }

            float accumulatedDist = 0.0f;

            // 1. Check current track ahead of locomotive span
            List<DVSignal> curSignals;
            if (s_trackSignals.TryGetValue(currentTrack, out curSignals) && curSignals != null)
            {
                for (int i = 0; i < curSignals.Count; i++)
                {
                    var sig = curSignals[i];
                    if (sig == null || sig.Controller == null || !sig.Controller.PlacementInfo.HasValue) continue;

                    if (!IsSignalFacingTrain(sig, direction)) continue;

                    var pInfo = sig.Controller.PlacementInfo.Value;
                    double sigSpan = pInfo.Span;

                    if (direction >= 0.0f && sigSpan >= currentSpan)
                    {
                        float dist = (float)(sigSpan - currentSpan);
                        results.Add(new UpcomingSignal { Signal = sig, Distance = dist });
                    }
                    else if (direction < 0.0f && sigSpan <= currentSpan)
                    {
                        float dist = (float)(currentSpan - sigSpan);
                        results.Add(new UpcomingSignal { Signal = sig, Distance = dist });
                    }
                }
            }

            double trackLen = currentTrack.curve != null ? currentTrack.curve.length : 100.0;
            accumulatedDist += (direction >= 0.0f) ? Mathf.Max(0.0f, (float)(trackLen - currentSpan)) : Mathf.Max(0.0f, (float)currentSpan);

            // 2. Lookahead along upcomingRoute (up to 2500m horizon)
            if (upcomingRoute != null && upcomingRoute.Count > 0)
            {
                Vector3 lastTrackExitPos = (currentTrack.curve != null)
                    ? ((direction >= 0.0f) ? currentTrack.curve.GetPointAt(1.0f) : currentTrack.curve.GetPointAt(0.0f))
                    : Vector3.zero;

                for (int r = 0; r < upcomingRoute.Count; r++)
                {
                    var routeTrack = upcomingRoute[r];
                    if (routeTrack == null || routeTrack.curve == null)
                        continue;
                    if (routeTrack == currentTrack)
                        continue;

                    Vector3 startPos = routeTrack.curve.GetPointAt(0.0f);
                    Vector3 endPos = routeTrack.curve.GetPointAt(1.0f);

                    float distToStart = Vector3.Distance(lastTrackExitPos, startPos);
                    float distToEnd = Vector3.Distance(lastTrackExitPos, endPos);
                    float routeDir = (distToStart <= distToEnd) ? 1.0f : -1.0f;

                    lastTrackExitPos = (routeDir >= 0.0f) ? endPos : startPos;

                    double rTrackLen = routeTrack.curve.length;

                    List<DVSignal> rSignals;
                    if (s_trackSignals.TryGetValue(routeTrack, out rSignals) && rSignals != null)
                    {
                        for (int i = 0; i < rSignals.Count; i++)
                        {
                            var sig = rSignals[i];
                            if (sig == null || sig.Controller == null || !sig.Controller.PlacementInfo.HasValue) continue;

                            if (!IsSignalFacingTrain(sig, routeDir)) continue;

                            var pInfo = sig.Controller.PlacementInfo.Value;
                            double sSpan = pInfo.Span;
                            float distFromEntry = (routeDir >= 0.0f) ? (float)sSpan : (float)(rTrackLen - sSpan);

                            float dist = accumulatedDist + distFromEntry;
                            results.Add(new UpcomingSignal { Signal = sig, Distance = dist });
                        }
                    }

                    accumulatedDist += (float)rTrackLen;
                    if (accumulatedDist > 2500f) break;
                }
            }

            if (results.Count > 1)
            {
                results.Sort((a, b) => a.Distance.CompareTo(b.Distance));
            }

            return results.Count > 0;
        }

        public static bool TryFindUpcomingSignal(
            RailTrack currentTrack,
            double currentSpan,
            float direction,
            IList<RailTrack> upcomingRoute,
            out DVSignal upcomingSignal,
            out float distanceToSignal)
        {
            upcomingSignal = null;
            distanceToSignal = float.PositiveInfinity;

            var list = new List<UpcomingSignal>();
            if (TryFindUpcomingSignals(currentTrack, currentSpan, direction, upcomingRoute, list) && list.Count > 0)
            {
                upcomingSignal = list[0].Signal;
                distanceToSignal = list[0].Distance;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Scans upcoming tracks along the active route for any other train cars (AI, player, or rolling stock)
        /// to guarantee double-layer collision prevention.
        /// </summary>
        public static bool TryFindUpcomingObstacle(
            RailTrack currentTrack,
            double currentSpan,
            float direction,
            IList<RailTrack> upcomingRoute,
            Trainset myTrainset,
            out float distanceToObstacle)
        {
            RailTrack dummy;
            return TryFindUpcomingObstacle(currentTrack, currentSpan, direction, upcomingRoute, myTrainset, out distanceToObstacle, null, out dummy);
        }

        /// <summary>
        /// Scans upcoming tracks along the active route for any other train cars (AI, player, or rolling stock)
        /// to guarantee double-layer collision prevention. Filters out the locomotive itself and all cars in its Consist.
        /// </summary>
        public static bool TryFindUpcomingObstacle(
            RailTrack currentTrack,
            double currentSpan,
            float direction,
            IList<RailTrack> upcomingRoute,
            Trainset myTrainset,
            out float distanceToObstacle,
            TrainCar myLoco,
            out RailTrack obstacleTrack)
        {
            TrainCar unusedCar;
            Vector3 unusedDir;
            return TryFindUpcomingObstacle(
                currentTrack,
                currentSpan,
                direction,
                upcomingRoute,
                myTrainset,
                out distanceToObstacle,
                myLoco,
                out obstacleTrack,
                out unusedCar,
                out unusedDir);
        }

        // CRITICAL INVARIANT [AIE-15]: Output obstacleCar and local ourDirectionAtObstacle tangent so AIEngineer can distinguish same-direction traffic from head-on or stationary obstacles.
        public static bool TryFindUpcomingObstacle(
            RailTrack currentTrack,
            double currentSpan,
            float direction,
            IList<RailTrack> upcomingRoute,
            Trainset myTrainset,
            out float distanceToObstacle,
            TrainCar myLoco,
            out RailTrack obstacleTrack,
            out TrainCar obstacleCar,
            out Vector3 ourDirectionAtObstacle)
        {
            distanceToObstacle = float.PositiveInfinity;
            obstacleTrack = null;
            obstacleCar = null;
            ourDirectionAtObstacle = Vector3.zero;
            if (currentTrack == null) return false;

            float accumulatedDist = 0.0f;
            double trackLen = currentTrack.curve != null ? currentTrack.curve.length : 100.0;

            // 1. Check current track for other cars ahead
            var curBogiesComp = GetBogiesOnTrack(currentTrack);
            if (curBogiesComp != null && curBogiesComp.bogiesOnTrack != null)
            {
                foreach (var bogie in curBogiesComp.bogiesOnTrack)
                {
                    if (bogie == null || bogie.Car == null) continue;

                    // Exclude own locomotive
                    if (myLoco != null && bogie.Car == myLoco) continue;

                    // Exclude any car in the trainset
                    if (myTrainset != null && (bogie.Car.trainset == myTrainset || (myTrainset.cars != null && myTrainset.cars.Contains(bogie.Car)))) continue;
                    if (myLoco != null && myLoco.trainset != null && (bogie.Car.trainset == myLoco.trainset || (myLoco.trainset.cars != null && myLoco.trainset.cars.Contains(bogie.Car)))) continue;

                    double bSpan = bogie.traveller != null ? bogie.traveller.Span : 0.0;
                    if (direction >= 0.0f && bSpan > currentSpan)
                    {
                        float dist = (float)(bSpan - currentSpan);
                        // Micro-distance (< 0.5m) on locomotive's own current track is coupler/bogie overlap noise
                        if (dist >= 0.5f && dist < distanceToObstacle)
                        {
                            distanceToObstacle = dist;
                            obstacleTrack = currentTrack;
                            obstacleCar = bogie.Car;
                            if (currentTrack.curve != null)
                            {
                                float tNorm = (trackLen > 1.0) ? Mathf.Clamp01((float)(bSpan / trackLen)) : 0.5f;
                                Vector3 p0 = currentTrack.curve.GetPointAt(Mathf.Max(0.0f, tNorm - 0.05f));
                                Vector3 p1 = currentTrack.curve.GetPointAt(Mathf.Min(1.0f, tNorm + 0.05f));
                                ourDirectionAtObstacle = ((p1 - p0).sqrMagnitude > 0.0001f) ? (p1 - p0).normalized : Vector3.zero;
                            }
                        }
                    }
                    else if (direction < 0.0f && bSpan < currentSpan)
                    {
                        float dist = (float)(currentSpan - bSpan);
                        if (dist >= 0.5f && dist < distanceToObstacle)
                        {
                            distanceToObstacle = dist;
                            obstacleTrack = currentTrack;
                            obstacleCar = bogie.Car;
                            if (currentTrack.curve != null)
                            {
                                float tNorm = (trackLen > 1.0) ? Mathf.Clamp01((float)(bSpan / trackLen)) : 0.5f;
                                Vector3 p0 = currentTrack.curve.GetPointAt(Mathf.Max(0.0f, tNorm - 0.05f));
                                Vector3 p1 = currentTrack.curve.GetPointAt(Mathf.Min(1.0f, tNorm + 0.05f));
                                ourDirectionAtObstacle = ((p1 - p0).sqrMagnitude > 0.0001f) ? (p0 - p1).normalized : Vector3.zero;
                            }
                        }
                    }
                }
            }

            if (!float.IsInfinity(distanceToObstacle))
            {
                return true;
            }

            accumulatedDist += (direction >= 0.0f) ? Mathf.Max(0.0f, (float)(trackLen - currentSpan)) : Mathf.Max(0.0f, (float)currentSpan);

            // 2. Scan upcoming route tracks (up to 1500m lookahead) with geometric direction tracking
            if (upcomingRoute != null && upcomingRoute.Count > 0)
            {
                Vector3 lastTrackExitPos = (currentTrack.curve != null)
                    ? ((direction >= 0.0f) ? currentTrack.curve.GetPointAt(1.0f) : currentTrack.curve.GetPointAt(0.0f))
                    : Vector3.zero;

                for (int r = 0; r < upcomingRoute.Count; r++)
                {
                    var rTrack = upcomingRoute[r];
                    if (rTrack == null || rTrack.curve == null)
                        continue;
                    if (rTrack == currentTrack)
                        continue;

                    Vector3 startPos = rTrack.curve.GetPointAt(0.0f);
                    Vector3 endPos = rTrack.curve.GetPointAt(1.0f);

                    float distToStart = Vector3.Distance(lastTrackExitPos, startPos);
                    float distToEnd = Vector3.Distance(lastTrackExitPos, endPos);
                    float routeDir = (distToStart <= distToEnd) ? 1.0f : -1.0f;

                    lastTrackExitPos = (routeDir >= 0.0f) ? endPos : startPos;
                    double rTrackLen = rTrack.curve.length;

                    var rBogiesComp = GetBogiesOnTrack(rTrack);
                    if (rBogiesComp != null && rBogiesComp.bogiesOnTrack != null && rBogiesComp.bogiesOnTrack.Count > 0)
                    {
                        foreach (var bogie in rBogiesComp.bogiesOnTrack)
                        {
                            if (bogie == null || bogie.Car == null) continue;

                            // Exclude own locomotive
                            if (myLoco != null && bogie.Car == myLoco) continue;

                            // Exclude any car in the trainset
                            if (myTrainset != null && (bogie.Car.trainset == myTrainset || (myTrainset.cars != null && myTrainset.cars.Contains(bogie.Car)))) continue;
                            if (myLoco != null && myLoco.trainset != null && (bogie.Car.trainset == myLoco.trainset || (myLoco.trainset.cars != null && myLoco.trainset.cars.Contains(bogie.Car)))) continue;

                            double bSpan = bogie.traveller != null ? bogie.traveller.Span : 0.0;
                            float distFromEntry = (routeDir >= 0.0f) ? (float)bSpan : (float)(rTrackLen - bSpan);
                            float dist = accumulatedDist + distFromEntry;
                            if (dist < distanceToObstacle)
                            {
                                distanceToObstacle = dist;
                                obstacleTrack = rTrack;
                                obstacleCar = bogie.Car;
                                float tNorm = (rTrackLen > 1.0) ? Mathf.Clamp01((float)(bSpan / rTrackLen)) : 0.5f;
                                Vector3 p0 = rTrack.curve.GetPointAt(Mathf.Max(0.0f, tNorm - 0.05f));
                                Vector3 p1 = rTrack.curve.GetPointAt(Mathf.Min(1.0f, tNorm + 0.05f));
                                Vector3 segDir = ((p1 - p0).sqrMagnitude > 0.0001f) ? (p1 - p0).normalized : (endPos - startPos).normalized;
                                ourDirectionAtObstacle = (routeDir >= 0.0f) ? segDir : -segDir;
                            }
                        }

                        if (!float.IsInfinity(distanceToObstacle))
                        {
                            return true;
                        }
                    }

                    accumulatedDist += (float)rTrackLen;
                    if (accumulatedDist > 1500f) break;
                }
            }

            return !float.IsInfinity(distanceToObstacle);
        }
    }
}

