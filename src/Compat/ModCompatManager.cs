using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityModManagerNet;
using HarmonyLib;
using DV.Logic.Job;

namespace AITraffic.Compat
{
    /// <summary>
    /// Lightweight runtime marker attached to TrainCars managed by AI Traffic.
    /// Used for fast identification and exclusion by save systems and external mods.
    /// </summary>
    public class AITrafficCarMarker : MonoBehaviour
    {
        public string RouteId;
        public float SpawnTime;

        private void Awake()
        {
            SpawnTime = Time.time;
        }
    }

    /// <summary>
    /// Manages compatibility, presence detection, and inter-mod coordination
    /// for DVSignals, DoubleTrack, PersistentJobs, SelfShunt (YardMaster), and PassengerJobs.
    /// </summary>
    public static class ModCompatManager
    {
        private static readonly object s_aiCarsLock = new object();
        private static readonly HashSet<string> s_aiCarGuids = new HashSet<string>();
        private static readonly HashSet<TrainCar> s_aiCars = new HashSet<TrainCar>();
        private static readonly HashSet<string> s_aiCarIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> s_historicalAmbientCarIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> s_knownNonAiCarIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Mod ID Constants
        private const string ModIdDVSignals = "DVSignals";
        private const string ModIdCommsRadioAPI = "CommsRadioAPI";
        private const string ModIdDoubleTrack = "DoubleTrack";
        private const string ModIdPersistentJobsMod = "PersistentJobsMod";
        private const string ModIdPersistentJobs = "PersistentJobs";
        private const string ModIdSelfShunt = "SelfShunt";
        private const string ModIdYardMaster = "YardMaster";
        private const string ModIdPassengerJobs = "PassengerJobs";
        private const string ModIdZCouplers = "ZCouplers";
        private const string ModIdBookletOrganizer = "BookletOrganizer";

        #region Presence Checks

        /// <summary>
        /// True if DVSignals is installed and active.
        /// </summary>
        public static bool IsDVSignalsLoaded
        {
            get
            {
                var mod = UnityModManager.FindMod(ModIdDVSignals);
                return mod != null && mod.Active;
            }
        }

        /// <summary>
        /// True if CommsRadioAPI is installed and active.
        /// </summary>
        public static bool IsCommsRadioAPILoaded
        {
            get
            {
                var mod = UnityModManager.FindMod(ModIdCommsRadioAPI);
                return mod != null && mod.Active;
            }
        }

        /// <summary>
        /// True if DoubleTrack is installed and active.
        /// </summary>
        public static bool IsDoubleTrackLoaded
        {
            get
            {
                var mod = UnityModManager.FindMod(ModIdDoubleTrack);
                return mod != null && mod.Active;
            }
        }

        /// <summary>
        /// True if PersistentJobs (or PersistentJobsMod) is installed and active.
        /// </summary>
        public static bool IsPersistentJobsLoaded
        {
            get
            {
                var mod = UnityModManager.FindMod(ModIdPersistentJobsMod) ?? UnityModManager.FindMod(ModIdPersistentJobs);
                return mod != null && mod.Active;
            }
        }

        /// <summary>
        /// True if SelfShunt (Yard Master) is installed and active.
        /// </summary>
        public static bool IsYardMasterLoaded
        {
            get
            {
                var mod = UnityModManager.FindMod(ModIdSelfShunt) ?? UnityModManager.FindMod(ModIdYardMaster);
                return mod != null && mod.Active;
            }
        }

        /// <summary>
        /// Alias for <see cref="IsYardMasterLoaded"/>.
        /// </summary>
        public static bool IsSelfShuntLoaded
        {
            get { return IsYardMasterLoaded; }
        }

        /// <summary>
        /// True if PassengerJobs is installed and active.
        /// </summary>
        public static bool IsPassengerJobsLoaded
        {
            get
            {
                var mod = UnityModManager.FindMod(ModIdPassengerJobs);
                return mod != null && mod.Active;
            }
        }

        /// <summary>
        /// True if Zeibach's Couplers (ZCouplers) is installed and active.
        /// </summary>
        public static bool IsZCouplersLoaded
        {
            get
            {
                var mod = UnityModManager.FindMod(ModIdZCouplers);
                return mod != null && mod.Active;
            }
        }

        /// <summary>
        /// True if BookletOrganizer is installed and active.
        /// </summary>
        public static bool IsBookletOrganizerLoaded
        {
            get
            {
                var mod = UnityModManager.FindMod(ModIdBookletOrganizer);
                return mod != null && mod.Active;
            }
        }

        #endregion

        #region Initialization

        /// <summary>
        /// Initializes compatibility adapters, logs detected integrations, and sets up save protection hooks.
        /// </summary>
        public static void Initialize()
        {
            try
            {
                if (Main.IsDebugLoggingEnabled)
                {
                    Main.LogDebug("Initializing AI Traffic Mod Compatibility Adapters...");
                    Main.LogDebug(string.Format("   • DVSignals: {0}", IsDVSignalsLoaded ? "Active [Signaling & Interlocking Enabled]" : "NOT DETECTED (Required)"));
                    Main.LogDebug(string.Format("   • CommsRadioAPI: {0}", IsCommsRadioAPILoaded ? "Active [In-Game Dispatcher Mode Enabled]" : "NOT DETECTED (Required)"));
                    Main.LogDebug(string.Format("   • DoubleTrack: {0}", IsDoubleTrackLoaded ? "Active [Multi-Track Mainlines Enabled]" : "Not Detected"));
                    Main.LogDebug(string.Format("   • PersistentJobs: {0}", IsPersistentJobsLoaded ? "Active [Dynamic Car Isolation Enabled]" : "Not Detected"));
                    Main.LogDebug(string.Format("   • SelfShunt (YardMaster): {0}", IsYardMasterLoaded ? "Active [Active Yard Protection Enabled]" : "Not Detected"));
                    Main.LogDebug(string.Format("   • PassengerJobs: {0}", IsPassengerJobsLoaded ? "Active [Passenger Platform Routing Enabled]" : "Not Detected"));
                    Main.LogDebug(string.Format("   • ZCouplers: {0}", IsZCouplersLoaded ? "Active [Coupler Stress Exemption Enabled]" : "Not Detected"));
                    Main.LogDebug(string.Format("   • BookletOrganizer: {0}", IsBookletOrganizerLoaded ? "Active [3D Dispatch Console Desk Strip & Grid Compat Enabled]" : "Not Detected"));
                }

                if (IsPersistentJobsLoaded)
                {
                    PersistentJobsPatches.Initialize(Main.ModEntry);
                }

                if (IsYardMasterLoaded)
                {
                    SelfShuntPatches.Initialize(Main.ModEntry);
                }

                if (IsZCouplersLoaded)
                {
                    InitializeZCouplersPatch(Main.ModEntry);
                }
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Error(string.Format("Error during ModCompatManager initialization: {0}", ex));
            }
        }

        private static void InitializeZCouplersPatch(UnityModManager.ModEntry modEntry)
        {
            try
            {
                Type breakerType = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    breakerType = asm.GetType("DvMod.ZCouplers.Physics.CouplerBreaker");
                    if (breakerType != null) break;
                }

                if (breakerType == null)
                {
                    if (modEntry != null && modEntry.Logger != null)
                        modEntry.Logger.Warning("[ModCompatManager] ZCouplers mod was detected but CouplerBreaker type could not be found.");
                    return;
                }

                MethodInfo fixedUpdateMethod = breakerType.GetMethod("FixedUpdate", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fixedUpdateMethod == null)
                {
                    if (modEntry != null && modEntry.Logger != null)
                        modEntry.Logger.Warning("[ModCompatManager] CouplerBreaker.FixedUpdate method could not be found.");
                    return;
                }

                MethodInfo prefixMethod = typeof(ModCompatManager).GetMethod("CouplerBreaker_FixedUpdate_Prefix", BindingFlags.NonPublic | BindingFlags.Static);
                if (prefixMethod == null) return;

                var harmony = new Harmony("dv_ai_traffic.zcouplers_compat");
                harmony.Patch(fixedUpdateMethod, prefix: new HarmonyMethod(prefixMethod));

                if (modEntry != null && modEntry.Logger != null)
                    modEntry.Logger.Log("[ModCompatManager] Successfully patched ZCouplers.CouplerBreaker.FixedUpdate with AI stress exemption.");
            }
            catch (Exception ex)
            {
                if (modEntry != null && modEntry.Logger != null)
                    modEntry.Logger.Warning(string.Format("[ModCompatManager] Failed to apply ZCouplers patch: {0}", ex));
            }
        }

        private static bool CouplerBreaker_FixedUpdate_Prefix(MonoBehaviour __instance)
        {
            if (__instance == null) return true;

            try
            {
                var coupler = __instance.GetComponent<Coupler>();
                if (coupler != null && coupler.train != null)
                {
                    var car = coupler.train;
                    if (IsAITrain(car) || (Main.Settings != null && Main.Settings.AIDamageImmunity && car.playerSpawnedCar))
                    {
                        return false;
                    }

                    if (car.trainset != null && car.trainset.cars != null)
                    {
                        for (int i = 0; i < car.trainset.cars.Count; i++)
                        {
                            var c = car.trainset.cars[i];
                            if (c != null && c.GetComponent<AITraffic.Driver.AIEngineer>() != null)
                            {
                                return false;
                            }
                        }
                    }
                }
            }
            catch { }

            return true;
        }

        #endregion

        #region Yard & Platform Track Helpers

        /// <summary>
        /// Gets the corresponding DV.Logic.Job.Track for a given RailTrack.
        /// </summary>
        public static DV.Logic.Job.Track GetLogicTrack(RailTrack track)
        {
            if (track == null) return null;
            if (RailTrackRegistry.RailTrackToLogicTrack != null)
            {
                DV.Logic.Job.Track logicTrack;
                if (RailTrackRegistry.RailTrackToLogicTrack.TryGetValue(track, out logicTrack))
                {
                    return logicTrack;
                }
            }
            return null;
        }

        /// <summary>
        /// Gets the corresponding RailTrack for a given DV.Logic.Job.Track.
        /// </summary>
        public static RailTrack GetRailTrack(DV.Logic.Job.Track logicTrack)
        {
            if (logicTrack == null) return null;
            if (RailTrackRegistry.LogicToRailTrack != null)
            {
                RailTrack railTrack;
                if (RailTrackRegistry.LogicToRailTrack.TryGetValue(logicTrack, out railTrack))
                {
                    return railTrack;
                }
            }
            return null;
        }

        /// <summary>
        /// Determines whether a given <see cref="RailTrack"/> belongs to an active yard, shunting zone,
        /// or warehouse loading track (avoiding interference with player shunting or SelfShunt jobs).
        /// </summary>
        /// <param name="track">The RailTrack to inspect.</param>
        /// <returns>True if the track is in an active yard zone.</returns>
        public static bool IsTrackActiveYardZone(RailTrack track)
        {
            if (track == null) return false;

            try
            {
                // Platforms [P] are always accessible
                if (IsPlatformTrack(track)) return false;

                DV.Logic.Job.Track logicTrack = GetLogicTrack(track);
                if (logicTrack != null && logicTrack.ID != null)
                {
                    string part = logicTrack.ID.TrackPartOnly ?? "";
                    string display = logicTrack.ID.FullDisplayID ?? "";

                    // Mainline [#], Inbound [I], Passenger [P], and Passing/Storage [S] are NEVER blocked as active yard zones
                    if (part.EndsWith(DV.Logic.Job.TrackID.MAIN_LINE_TYPE, StringComparison.OrdinalIgnoreCase) || display.Contains("[#]") ||
                        part.EndsWith(DV.Logic.Job.TrackID.REGULAR_IN_TYPE, StringComparison.OrdinalIgnoreCase) || display.EndsWith("I", StringComparison.OrdinalIgnoreCase) ||
                        part.EndsWith(DV.Logic.Job.TrackID.STORAGE_PASSENGER_TYPE, StringComparison.OrdinalIgnoreCase) || display.EndsWith("P", StringComparison.OrdinalIgnoreCase) ||
                        part.EndsWith(DV.Logic.Job.TrackID.STORAGE_TYPE, StringComparison.OrdinalIgnoreCase) || display.EndsWith("S", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    // Warehouse loading tracks [L] are active yard zones
                    if (part.EndsWith(DV.Logic.Job.TrackID.LOADING_TYPE, StringComparison.OrdinalIgnoreCase) || display.EndsWith("L", StringComparison.OrdinalIgnoreCase) || display.StartsWith("[L]"))
                    {
                        return true;
                    }
                }

                string trackName = track.name ?? string.Empty;
                string lower = trackName.ToLowerInvariant();
                if (lower.Contains("[#]") || lower.Contains("-i]") || lower.Contains("-p]") || lower.Contains("-s]") || lower.Contains("-m]") ||
                    lower.Contains("[i]") || lower.Contains("[p]") || lower.Contains("[s]"))
                {
                    return false;
                }

                if (lower.Contains("-l]") || lower.StartsWith("[l]"))
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Warning(string.Format("Error in IsTrackActiveYardZone for track '{0}': {1}", track.name, ex.Message));
            }

            return false;
        }

        /// <summary>
        /// Determines whether a given <see cref="RailTrack"/> is a passenger station platform track.
        /// Integrates with PassengerJobs station configs if loaded, and falls back to valley platform naming heuristics.
        /// </summary>
        /// <param name="track">The RailTrack to inspect.</param>
        /// <returns>True if the track is a passenger platform.</returns>
        public static bool IsPlatformTrack(RailTrack track)
        {
            if (track == null) return false;

            try
            {
                // 1. Query PassengerJobs RouteManager if available
                if (IsPassengerJobsLoaded)
                {
                    if (CheckPassengerJobsPlatformInternal(track))
                    {
                        return true;
                    }
                }

                // 2. Generic naming heuristics for platforms / passenger stops
                string trackName = track.name ?? string.Empty;
                if (trackName.IndexOf("Platform", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    trackName.IndexOf("[P]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    trackName.IndexOf("Pax", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    trackName.IndexOf("Passenger", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }

                // 3. Check logic track ID
                if (RailTrackRegistry.RailTrackToLogicTrack != null)
                {
                    DV.Logic.Job.Track logicTrack;
                    if (RailTrackRegistry.RailTrackToLogicTrack.TryGetValue(track, out logicTrack) && logicTrack != null && logicTrack.ID != null)
                    {
                        string fullId = logicTrack.ID.FullID ?? string.Empty;
                        if (fullId.IndexOf("LP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            fullId.IndexOf("SP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            fullId.IndexOf("-P", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Warning(string.Format("Error in IsPlatformTrack for track '{0}': {1}", track.name, ex.Message));
            }

            return false;
        }

        private static MethodInfo s_pjGetRouteTrackMethod;
        private static bool s_pjMethodSearched;

        private static bool CheckPassengerJobsPlatformInternal(RailTrack track)
        {
            try
            {
                if (track == null) return false;

                if (RailTrackRegistry.RailTrackToLogicTrack == null) return false;

                DV.Logic.Job.Track logicTrack;
                if (!RailTrackRegistry.RailTrackToLogicTrack.TryGetValue(track, out logicTrack) || logicTrack == null || logicTrack.ID == null)
                    return false;

                string fullId = logicTrack.ID.FullID;
                if (string.IsNullOrEmpty(fullId)) return false;

                if (!s_pjMethodSearched)
                {
                    s_pjMethodSearched = true;
                    var pjType = Type.GetType("PassengerJobs.Generation.RouteManager, PassengerJobs");
                    if (pjType != null)
                    {
                        s_pjGetRouteTrackMethod = pjType.GetMethod("GetRouteTrackById", BindingFlags.Public | BindingFlags.Static);
                    }
                }

                if (s_pjGetRouteTrackMethod != null)
                {
                    var result = s_pjGetRouteTrackMethod.Invoke(null, new object[] { fullId });
                    if (result != null)
                    {
                        var prop = result.GetType().GetProperty("HasValue");
                        if (prop != null)
                        {
                            return (bool)prop.GetValue(result, null);
                        }
                        return true;
                    }
                }
            }
            catch
            {
                // PassengerJobs internal data not ready or different version; fall back to heuristic
            }

            return false;
        }

        #endregion

        #region Safe TrainCar ID & GUID Helpers

        /// <summary>
        /// Safely retrieves the TrainCar logic ID without triggering Derail Valley's
        /// "logicCar not set, but ID accessed! Returning empty string." LogError when cars are
        /// suspended by PersistentJobs, uninitialized, or being destroyed.
        /// </summary>
        public static string GetCarId(TrainCar car)
        {
            if (car == null || car.logicCar == null) return string.Empty;
            return car.logicCar.ID ?? string.Empty;
        }

        /// <summary>
        /// Safely retrieves the TrainCar logic GUID without triggering Derail Valley's
        /// "logicCar not set, but CarGUID accessed! Returning empty string." LogError when cars are
        /// suspended by PersistentJobs, uninitialized, or being destroyed.
        /// </summary>
        public static string GetCarGuid(TrainCar car)
        {
            if (car == null || car.logicCar == null) return string.Empty;
            return car.logicCar.carGuid ?? string.Empty;
        }

        #endregion

        #region AI Train Tagging & Save Isolation

        /// <summary>
        /// Tags a single <see cref="TrainCar"/> as an Ambient Train immediately upon instantiation.
        /// </summary>
        public static void TagCarAsAITraffic(TrainCar car)
        {
            if (car == null) return;
            try
            {
                lock (s_aiCarsLock)
                {
                    string carId = GetCarId(car);
                    // Ensure only cars actively being spawned by TrainSpawner are tagged
                    if (!AITraffic.Fleet.TrainSpawner.IsCarSpawning(car) &&
                        (string.IsNullOrEmpty(carId) || !AITraffic.Fleet.TrainSpawner.IsCarSpawning(carId)) &&
                        !AITraffic.Fleet.TrainSpawner.IsSpawningAmbientTrain)
                    {
                        return;
                    }

                    car.playerSpawnedCar = true;
                    car.preventDebtDisplay = true;
                    if (car.gameObject != null && car.gameObject.GetComponent<AITrafficCarMarker>() == null)
                    {
                        car.gameObject.AddComponent<AITrafficCarMarker>();
                    }
                    string carGuid = GetCarGuid(car);
                    if (!string.IsNullOrEmpty(carGuid)) s_aiCarGuids.Add(carGuid);
                    if (!string.IsNullOrEmpty(carId))
                    {
                        s_aiCarIds.Add(carId);
                        s_historicalAmbientCarIds.Add(carId);
                        s_knownNonAiCarIds.Remove(carId);
                    }
                    s_aiCars.Add(car);
                    s_nonAiCarInstanceFrameCache.Remove(car.GetInstanceID());
                    if (s_frameLiveCarsByIdFrame == Time.frameCount && !string.IsNullOrEmpty(carId))
                    {
                        s_frameLiveCarsById[carId] = car;
                    }
                }
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Error(string.Format("Error tagging car as Ambient Train: {0}", ex));
            }
        }

        /// <summary>
        /// Tags a list of <see cref="TrainCar"/>s as an Ambient Train immediately upon spawning.
        /// </summary>
        public static void TagCarsAsAITraffic(List<TrainCar> cars)
        {
            if (cars == null) return;
            try
            {
                lock (s_aiCarsLock)
                {
                    for (int i = 0; i < cars.Count; i++)
                    {
                        var car = cars[i];
                        if (car == null) continue;

                        string carId = GetCarId(car);
                        if (!AITraffic.Fleet.TrainSpawner.IsCarSpawning(car) &&
                            (string.IsNullOrEmpty(carId) || !AITraffic.Fleet.TrainSpawner.IsCarSpawning(carId)) &&
                            !AITraffic.Fleet.TrainSpawner.IsSpawningAmbientTrain)
                        {
                            continue;
                        }

                        car.playerSpawnedCar = true;
                        car.preventDebtDisplay = true;
                        if (car.gameObject != null && car.gameObject.GetComponent<AITrafficCarMarker>() == null)
                        {
                            car.gameObject.AddComponent<AITrafficCarMarker>();
                        }
                        string carGuid = GetCarGuid(car);
                        if (!string.IsNullOrEmpty(carGuid)) s_aiCarGuids.Add(carGuid);
                        if (!string.IsNullOrEmpty(carId))
                        {
                            s_aiCarIds.Add(carId);
                            s_historicalAmbientCarIds.Add(carId);
                            s_knownNonAiCarIds.Remove(carId);
                        }
                        s_aiCars.Add(car);
                        s_nonAiCarInstanceFrameCache.Remove(car.GetInstanceID());
                        if (s_frameLiveCarsByIdFrame == Time.frameCount && !string.IsNullOrEmpty(carId))
                        {
                            s_frameLiveCarsById[carId] = car;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Error(string.Format("Error tagging cars as Ambient Train: {0}", ex));
            }
        }

        /// <summary>
        /// Tags an entire <see cref="Trainset"/> and its constituent <see cref="TrainCar"/>s as an Ambient Train.
        /// Sets playerSpawnedCar=true so PersistentJobs ignores them during procedural Job generation,
        /// attaches <see cref="AITrafficCarMarker"/>, and registers them to be skipped by save serializers.
        /// Strictly tags only newly instantiated Ambient Train cars from TrainSpawner, never pre-existing world equipment.
        /// </summary>
        /// <param name="trainset">The Trainset to tag.</param>
        public static void TagTrainAsAITraffic(Trainset trainset)
        {
            if (trainset == null || trainset.cars == null) return;

            try
            {
                lock (s_aiCarsLock)
                {
                    for (int i = 0; i < trainset.cars.Count; i++)
                    {
                        var car = trainset.cars[i];
                        if (car == null) continue;

                        string carId = GetCarId(car);
                        // Ensure it only tags newly instantiated Ambient Train cars from TrainSpawner, never pre-existing world equipment
                        bool isNewlySpawnedAi = AITraffic.Fleet.TrainSpawner.IsCarSpawning(car) ||
                                                (!string.IsNullOrEmpty(carId) && AITraffic.Fleet.TrainSpawner.IsCarSpawning(carId)) ||
                                                (car.gameObject != null && car.gameObject.GetComponent<AITrafficCarMarker>() != null) ||
                                                s_aiCars.Contains(car);

                        if (!isNewlySpawnedAi)
                        {
                            continue;
                        }

                        // 1. Tag as playerSpawnedCar so PersistentJobs treats it as a non-Job car
                        car.playerSpawnedCar = true;

                        // 2. Apply Debt Exemption so Ambient Train movements never charge career fees to the player
                        car.preventDebtDisplay = true;

                        // 3. Attach runtime marker component
                        if (car.gameObject != null && car.gameObject.GetComponent<AITrafficCarMarker>() == null)
                        {
                            car.gameObject.AddComponent<AITrafficCarMarker>();
                        }

                        // 4. Register GUID and instance for fast lookup
                        string carGuid = GetCarGuid(car);
                        if (!string.IsNullOrEmpty(carGuid))
                        {
                            s_aiCarGuids.Add(carGuid);
                        }
                        if (!string.IsNullOrEmpty(carId))
                        {
                            s_aiCarIds.Add(carId);
                            s_historicalAmbientCarIds.Add(carId);
                            s_knownNonAiCarIds.Remove(carId);
                        }
                        s_aiCars.Add(car);
                        s_nonAiCarInstanceFrameCache.Remove(car.GetInstanceID());
                        if (s_frameLiveCarsByIdFrame == Time.frameCount && !string.IsNullOrEmpty(carId))
                        {
                            s_frameLiveCarsById[carId] = car;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Error(string.Format("Error tagging Trainset '{0}' as Ambient Train: {1}", trainset != null ? trainset.id.ToString() : "null", ex));
            }
        }

        // CRITICAL INVARIANT [FLT-16]: Cars spawned for Ambient Trains must retain their AI tags while alive in AllCars.
        public static bool IsCarStillLiveInWorld(TrainCar car)
        {
            return car != null &&
                   car.gameObject != null &&
                   CarSpawner.Instance != null &&
                   CarSpawner.Instance.AllCars != null &&
                   CarSpawner.Instance.AllCars.Contains(car);
        }

        /// <summary>
        /// Untags a <see cref="Trainset"/> when it is despawned or returned to the normal pool.
        /// </summary>
        /// <param name="trainset">The Trainset to untag.</param>
        public static void UntagTrain(Trainset trainset)
        {
            if (trainset == null || trainset.cars == null) return;

            try
            {
                lock (s_aiCarsLock)
                {
                    for (int i = 0; i < trainset.cars.Count; i++)
                    {
                        var car = trainset.cars[i];
                        if (car == null) continue;

                        // CRITICAL INVARIANT [FLT-16]: Never strip AI tags from a car still alive in CarSpawner.Instance.AllCars.
                        if (IsCarStillLiveInWorld(car)) continue;

                        if (car.gameObject != null)
                        {
                            var marker = car.gameObject.GetComponent<AITrafficCarMarker>();
                            if (marker != null)
                            {
                                UnityEngine.Object.Destroy(marker);
                            }
                        }

                        string carGuid = GetCarGuid(car);
                        if (!string.IsNullOrEmpty(carGuid))
                        {
                            s_aiCarGuids.Remove(carGuid);
                        }
                        string carId = GetCarId(car);
                        if (!string.IsNullOrEmpty(carId))
                        {
                            s_historicalAmbientCarIds.Add(carId);
                            s_knownNonAiCarIds.Remove(carId);
                            s_aiCarIds.Remove(carId);
                        }
                        s_aiCars.Remove(car);
                    }
                }
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Error(string.Format("Error untagging Trainset '{0}': {1}", trainset != null ? trainset.id.ToString() : "null", ex));
            }
        }

        // CRITICAL INVARIANT [FLT-06]: Post-deletion untagging helper that accepts pre-captured GUIDs and IDs
        // because CarSpawner.DeleteCar / DeleteTrainCars sets car.logicCar = null during TrainCar.PrepareForDestroy().
        public static void UntagCars(IList<TrainCar> cars, IList<string> preCapturedGuids = null, IList<string> preCapturedIds = null)
        {
            if (cars == null) return;

            try
            {
                lock (s_aiCarsLock)
                {
                    for (int i = 0; i < cars.Count; i++)
                    {
                        var car = cars[i];

                        // CRITICAL INVARIANT [FLT-16]: Never strip AI tags from a car still alive in CarSpawner.Instance.AllCars.
                        if (IsCarStillLiveInWorld(car)) continue;

                        string carGuid = (preCapturedGuids != null && i < preCapturedGuids.Count) ? preCapturedGuids[i] : GetCarGuid(car);
                        if (!string.IsNullOrEmpty(carGuid))
                        {
                            s_aiCarGuids.Remove(carGuid);
                        }

                        string carId = (preCapturedIds != null && i < preCapturedIds.Count) ? preCapturedIds[i] : GetCarId(car);
                        if (!string.IsNullOrEmpty(carId))
                        {
                            s_historicalAmbientCarIds.Add(carId);
                            s_knownNonAiCarIds.Remove(carId);
                            s_aiCarIds.Remove(carId);
                        }

                        if (car != null)
                        {
                            if (car.gameObject != null)
                            {
                                var marker = car.gameObject.GetComponent<AITrafficCarMarker>();
                                if (marker != null)
                                {
                                    UnityEngine.Object.Destroy(marker);
                                }
                            }
                            s_aiCars.Remove(car);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Error(string.Format("Error untagging deleted cars: {0}", ex));
            }
        }

        /// <summary>
        /// Checks if a <see cref="TrainCar"/> belongs to an AI-operated Consist (Ambient Train or Worker Train).
        /// </summary>
        private static readonly Dictionary<int, int> s_nonAiCarInstanceFrameCache = new Dictionary<int, int>();

        public static bool IsAITrain(TrainCar car)
        {
            if (car == null) return false;

            lock (s_aiCarsLock)
            {
                string carGuid = GetCarGuid(car);
                if (s_aiCars.Contains(car) || (!string.IsNullOrEmpty(carGuid) && s_aiCarGuids.Contains(carGuid)))
                    return true;
            }

            if (car.gameObject != null && car.gameObject.GetComponent<AITrafficCarMarker>() != null)
            {
                return true;
            }

            // CRITICAL INVARIANT [WRK-13]: Uncoupled parked Worker Train wagons during Locomotive Run-Around remain protected under
            // AIDamageImmunityPatches and ZCouplers without being misclassified as Ambient Train (IsAmbientTrain still exits early via IsWorkerTrain).
            if (AITraffic.Workers.WorkerManager.IsTrainCarInActiveWorkerTask(car))
            {
                return true;
            }

            int instId = car.GetInstanceID();
            int curFrame = Time.frameCount;
            int lastCheckedFrame;
            if (s_nonAiCarInstanceFrameCache.TryGetValue(instId, out lastCheckedFrame) && (curFrame - lastCheckedFrame) < 30 && curFrame >= lastCheckedFrame)
            {
                return false;
            }

            if (AITraffic.Core.TrafficManager.Instance != null && AITraffic.Core.TrafficManager.Instance.ActiveEngineers != null)
            {
                var activeEngs = AITraffic.Core.TrafficManager.Instance.ActiveEngineers;
                var ts = car.trainset;
                for (int i = 0; i < activeEngs.Count; i++)
                {
                    var eng = activeEngs[i];
                    if (eng != null && eng.TrainCar != null)
                    {
                        if (eng.TrainCar == car || (ts != null && eng.TrainCar.trainset == ts))
                            return true;
                    }
                }
            }

            if (car.GetComponent<AITraffic.Driver.AIEngineer>() != null) return true;
            if (car.gameObject != null && car.gameObject.GetComponent<AITrafficCarMarker>() != null) return true;

            // Check if any car in the same Trainset has an AIEngineer or AI marker
            if (car.trainset != null && car.trainset.cars != null)
            {
                for (int i = 0; i < car.trainset.cars.Count; i++)
                {
                    var c = car.trainset.cars[i];
                    if (c != null && (c.GetComponent<AITraffic.Driver.AIEngineer>() != null || (c.gameObject != null && c.gameObject.GetComponent<AITrafficCarMarker>() != null)))
                    {
                        return true;
                    }
                }
            }

            if (s_nonAiCarInstanceFrameCache.Count > 1024)
            {
                s_nonAiCarInstanceFrameCache.Clear();
            }
            s_nonAiCarInstanceFrameCache[instId] = curFrame;

            return false;
        }

        /// <summary>
        /// Checks if a <see cref="Trainset"/> belongs to an AI-operated Consist (Ambient Train or Worker Train).
        /// </summary>
        public static bool IsAITrain(Trainset trainset)
        {
            if (trainset == null || trainset.cars == null || trainset.cars.Count == 0) return false;

            for (int i = 0; i < trainset.cars.Count; i++)
            {
                if (IsAITrain(trainset.cars[i])) return true;
            }

            return false;
        }

        /// <summary>
        /// Checks if a <see cref="TrainCar"/> belongs to a Worker Train driven by a player-employed AI worker.
        /// Worker Trains carry Despawn Immunity, haul legitimate vanilla Jobs, and must be saved in the game save file.
        /// </summary>
        public static bool IsWorkerTrain(TrainCar car)
        {
            if (car == null) return false;

            var directEng = car.GetComponent<AITraffic.Driver.AIEngineer>();
            if (directEng != null && directEng.IsWorkerDriven) return true;

            if (car.trainset != null && car.trainset.cars != null)
            {
                for (int i = 0; i < car.trainset.cars.Count; i++)
                {
                    var c = car.trainset.cars[i];
                    if (c != null)
                    {
                        var eng = c.GetComponent<AITraffic.Driver.AIEngineer>();
                        if (eng != null && eng.IsWorkerDriven) return true;
                    }
                }
            }

            if (AITraffic.Workers.WorkerManager.IsTrainCarInAnyWorkerTask(car)) return true;

            return false;
        }

        /// <summary>
        /// Checks if a <see cref="TrainCar"/> belongs to an Ambient Train (not a Worker Train).
        /// Only Ambient Trains are excluded from saves and granted player career Debt Exemption.
        /// </summary>
        public static bool IsAmbientTrain(TrainCar car)
        {
            if (car == null) return false;
            // CRITICAL INVARIANT [FLT-12]: Never use the global IsSpawningAmbientTrain flag to classify a specific car.
            // Spawn-time debt suppression lives in the [FLT-06] registration prefixes, which check the flag explicitly.
            if (AITraffic.Fleet.TrainSpawner.IsCarSpawning(car)) return true;
            if (IsWorkerTrain(car)) return false;
            return IsAITrain(car);
        }

        /// <summary>
        /// Checks if a train car ID belongs to an Ambient Train (active or historical).
        /// Used by debt controllers to enforce Debt Exemption so Ambient Trains never generate player career fees.
        /// </summary>
        // CRITICAL INVARIANT [FLT-06]: Never populate s_knownNonAiCarIds on transient false lookups in IsAmbientTrainId.
        // Querying IsAmbientTrainId during CarSpawner.SpawnCar (before TagCarAsAITraffic) or during despawn poisons the negative cache.
        private static int s_frameLiveCarsByIdFrame = -1;
        private static readonly Dictionary<string, TrainCar> s_frameLiveCarsById = new Dictionary<string, TrainCar>(StringComparer.OrdinalIgnoreCase);

        private static void EnsureFrameLiveCarsByIdCache()
        {
            int frame = Time.frameCount;
            if (s_frameLiveCarsByIdFrame == frame)
                return;

            s_frameLiveCarsByIdFrame = frame;
            s_frameLiveCarsById.Clear();

            if (CarSpawner.Instance != null && CarSpawner.Instance.AllCars != null)
            {
                var allCars = CarSpawner.Instance.AllCars;
                for (int i = 0; i < allCars.Count; i++)
                {
                    var car = allCars[i];
                    if (car != null)
                    {
                        string id = GetCarId(car);
                        if (!string.IsNullOrEmpty(id))
                        {
                            s_frameLiveCarsById[id] = car;
                        }
                    }
                }
            }
        }

        public static bool IsAmbientTrainId(string carId)
        {
            if (string.IsNullOrEmpty(carId)) return false;
            if (AITraffic.Fleet.TrainSpawner.IsCarSpawning(carId)) return true;

            // CRITICAL INVARIANT [FLT-12]: DV recycles car IDs. If a LIVE car currently carries this ID, judge it strictly by its own
            // physical/registered AI state. Historical/registry ID sets may only classify IDs of cars that no longer exist.
            EnsureFrameLiveCarsByIdCache();
            TrainCar liveCar;
            if (s_frameLiveCarsById.TryGetValue(carId, out liveCar) && liveCar != null)
            {
                bool isAi = IsAmbientTrain(liveCar);
                if (isAi)
                {
                    lock (s_aiCarsLock)
                    {
                        s_aiCarIds.Add(carId);
                        s_historicalAmbientCarIds.Add(carId);
                        s_knownNonAiCarIds.Remove(carId);
                    }
                }
                return isAi;
            }

            lock (s_aiCarsLock)
            {
                if (s_historicalAmbientCarIds.Contains(carId) || s_aiCarIds.Contains(carId))
                    return true;
            }

            return false;
        }

        private static bool TryCloseHttpListener(object listenerObj, out bool wasListening)
        {
            wasListening = false;
            if (listenerObj == null) return false;

            var httpListener = listenerObj as System.Net.HttpListener;
            if (httpListener != null)
            {
                try { wasListening = httpListener.IsListening; } catch { }
                try { if (httpListener.IsListening) httpListener.Stop(); } catch { }
                try { httpListener.Prefixes.Clear(); } catch { }
                try { httpListener.Abort(); } catch { }
                try { httpListener.Close(); } catch { }
                return true;
            }

            bool invoked = false;
            var listenerType = listenerObj.GetType();
            var isListeningProp = AccessTools.Property(listenerType, "IsListening");
            if (isListeningProp != null)
            {
                try { wasListening = Convert.ToBoolean(isListeningProp.GetValue(listenerObj, null)); } catch { }
            }
            foreach (string methodName in new[] { "Stop", "Abort", "Close" })
            {
                var method = AccessTools.Method(listenerType, methodName, Type.EmptyTypes);
                if (method != null)
                {
                    try
                    {
                        method.Invoke(listenerObj, null);
                        invoked = true;
                    }
                    catch { }
                }
            }
            return invoked;
        }

        private static void ShutdownCommunityMapLocation()
        {
            var cmlType = AccessTools.TypeByName("CommunityMapLocation.Main");
            if (cmlType == null) return;

            var apiServerField = AccessTools.Field(cmlType, "apiServer");
            if (apiServerField == null || !apiServerField.IsStatic) return;

            var apiServer = apiServerField.GetValue(null);
            bool wasListening;
            if (TryCloseHttpListener(apiServer, out wasListening) && wasListening && Main.ModEntry != null && Main.ModEntry.Logger != null)
            {
                Main.ModEntry.Logger.Log("[ModCompatManager] Stopped unclosed CommunityMapLocation HttpListener on exit to prevent Steam process hang.");
            }
        }

        private static void ShutdownRemoteDispatch()
        {
            var rdHttpType = AccessTools.TypeByName("DvMod.RemoteDispatch.HttpServer");
            var rdMainType = AccessTools.TypeByName("DvMod.RemoteDispatch.Main");
            if (rdHttpType == null && rdMainType == null) return;

            bool stoppedAny = false;
            bool rdActive = false;
            if (rdHttpType != null)
            {
                UnityEngine.Component serverComponent = null;
                var rootField = AccessTools.Field(rdHttpType, "rootObject");
                var rootGo = (rootField != null && rootField.IsStatic) ? (rootField.GetValue(null) as UnityEngine.GameObject) : null;
                if (rootGo != null)
                {
                    serverComponent = rootGo.GetComponent(rdHttpType);
                }
                if (serverComponent == null)
                {
                    serverComponent = UnityEngine.Object.FindObjectOfType(rdHttpType) as UnityEngine.Component;
                }

                if (serverComponent != null)
                {
                    rdActive = true;
                    var listenerField = AccessTools.Field(rdHttpType, "listener");
                    object listenerObj = (listenerField != null && !listenerField.IsStatic) ? listenerField.GetValue(serverComponent) : null;
                    bool wasListening;
                    if (TryCloseHttpListener(listenerObj, out wasListening) && wasListening)
                    {
                        stoppedAny = true;
                    }
                }
            }

            if (rdMainType != null && (rdActive || stoppedAny))
            {
                var stopMethod = AccessTools.Method(rdMainType, "Stop", Type.EmptyTypes);
                if (stopMethod != null && stopMethod.IsStatic)
                {
                    try
                    {
                        stopMethod.Invoke(null, null);
                    }
                    catch { }
                }
            }

            if (stoppedAny && Main.ModEntry != null && Main.ModEntry.Logger != null)
            {
                Main.ModEntry.Logger.Log("[ModCompatManager] Stopped and closed RemoteDispatch HttpListener on exit to prevent Steam process hang.");
            }
        }

        private static void ShutdownDVSeasonsGraphicsSampler()
        {
            var ngsType = AccessTools.TypeByName("DVSeasons.Mod.NvidiaGraphicsSample");
            if (ngsType == null) return;

            var stopMethod = AccessTools.Method(ngsType, "Stop", Type.EmptyTypes);
            if (stopMethod != null && stopMethod.IsStatic)
            {
                try { stopMethod.Invoke(null, null); } catch { }
            }
        }

        private static void InvokeShutdownSafely(string targetName, Action shutdownAction)
        {
            try
            {
                shutdownAction();
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Warning(string.Format("[ModCompatManager] Error stopping {0} on exit: {1}", targetName, ex));
            }
        }

        /// <summary>
        /// Idempotently closes third-party HTTP listeners and external diagnostic helper processes on application exit
        /// so Mono/Steam shutdown cannot hang waiting on listening sockets or child processes.
        /// </summary>
        public static void ShutdownThirdPartyNetworkListeners()
        {
            InvokeShutdownSafely("CommunityMapLocation", ShutdownCommunityMapLocation);
            InvokeShutdownSafely("RemoteDispatch", ShutdownRemoteDispatch);
            InvokeShutdownSafely("DVSeasons", ShutdownDVSeasonsGraphicsSampler);
        }

        #endregion
    }

    #region Save Game Harmony Patches

    /// <summary>
    /// Ensures that transient Ambient Train cars are omitted from game save files,
    /// preventing save corruption or ghost Consists on reload.
    /// </summary>
    [HarmonyPatch(typeof(CarsSaveManager), "GetCarSaveData")]
    internal static class CarsSaveManager_GetCarSaveData_Patch
    {
        [HarmonyPrefix]
        private static bool Prefix(TrainCar car, ref Newtonsoft.Json.Linq.JObject __result)
        {
            try
            {
                if (car != null && ModCompatManager.IsAmbientTrain(car))
                {
                    // Return null to skip saving this Ambient Train car
                    __result = null;
                    return false;
                }
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Error(string.Format("Error in CarsSaveManager.GetCarSaveData prefix patch: {0}", ex));
            }

            return true;
        }
    }

    /// <summary>
    /// Sanitizes the 'carsData' JArray in save data by removing any null elements produced
    /// by skipped Ambient Train cars, preventing NullReferenceExceptions and save recovery resets during load.
    /// </summary>
    [HarmonyPatch(typeof(CarsSaveManager), "GetCarsSaveData")]
    internal static class CarsSaveManager_GetCarsSaveData_Patch
    {
        [HarmonyPostfix]
        private static void Postfix(ref Newtonsoft.Json.Linq.JObject __result)
        {
            try
            {
                if (__result == null) return;
                var carsArray = __result["carsData"] as Newtonsoft.Json.Linq.JArray;
                if (carsArray != null)
                {
                    for (int i = carsArray.Count - 1; i >= 0; i--)
                    {
                        if (carsArray[i] == null || carsArray[i].Type == Newtonsoft.Json.Linq.JTokenType.Null)
                        {
                            carsArray.RemoveAt(i);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Error(string.Format("Error cleaning Ambient Train cars from save data in GetCarsSaveData: {0}", ex));
            }
        }
    }

    /// <summary>
    /// Guard against null carData elements when loading legacy savegames.
    /// </summary>
    [HarmonyPatch(typeof(CarsSaveManager), "InstantiateCarFromSavegame")]
    internal static class CarsSaveManager_InstantiateCarFromSavegame_Patch
    {
        [HarmonyPrefix]
        private static bool Prefix(Newtonsoft.Json.Linq.JObject carData, ref TrainCar __result)
        {
            if (carData == null)
            {
                __result = null;
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Guard against null carData elements when restoring car coupler connections.
    /// </summary>
    [HarmonyPatch(typeof(CarsSaveManager), "RestoreCarConnections")]
    internal static class CarsSaveManager_RestoreCarConnections_Patch
    {
        [HarmonyPrefix]
        private static bool Prefix(Newtonsoft.Json.Linq.JObject carData)
        {
            return carData != null;
        }
    }

    /// <summary>
    /// Purges all transient Ambient Train cars and orphaned crash fragments before a save game is loaded.
    /// Ensures that the world state is clean and zero Ambient Train cars persist into the loaded savegame.
    /// </summary>
    [HarmonyPatch(typeof(CarsSaveManager), "Load")]
    internal static class CarsSaveManager_Load_Patch
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            try
            {
                if (AITraffic.Core.TrafficManager.Instance != null)
                {
                    AITraffic.Core.TrafficManager.Instance.PurgeAllWorldAICars();
                }
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Error(string.Format("Error in CarsSaveManager.Load prefix patch: {0}", ex));
            }
        }
    }

    /// <summary>
    /// Despawns all Ambient Trains when returning to the main menu.
    /// </summary>
    [HarmonyPatch(typeof(DV.UI.MainMenu), "GoBackToMainMenu")]
    internal static class MainMenu_GoBackToMainMenu_Patch
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            try
            {
                if (AITraffic.Core.TrafficManager.IsRunning && AITraffic.Core.TrafficManager.Instance != null)
                {
                    AITraffic.Core.TrafficManager.Instance.PurgeAllWorldAICars();
                }
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Error(string.Format("Error in MainMenu.GoBackToMainMenu prefix patch: {0}", ex));
            }
        }
    }

    /// <summary>
    /// Despawns all Ambient Trains when quit is requested from the main menu.
    /// </summary>
    [HarmonyPatch(typeof(DV.UI.MainMenu), "OnQuitRequested")]
    internal static class MainMenu_OnQuitRequested_Patch
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            try
            {
                if (AITraffic.Core.TrafficManager.IsRunning && AITraffic.Core.TrafficManager.Instance != null)
                {
                    AITraffic.Core.TrafficManager.Instance.PurgeAllWorldAICars();
                }
                ModCompatManager.ShutdownThirdPartyNetworkListeners();
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Error(string.Format("Error in MainMenu.OnQuitRequested prefix patch: {0}", ex));
            }
        }
    }

    /// <summary>
    /// Despawns all Ambient Trains when the application begins quitting to ensure zero orphaned cars on disk.
    /// </summary>
    [HarmonyPatch(typeof(SaveGameManager), "OnApplicationQuitting")]
    internal static class SaveGameManager_OnApplicationQuitting_Patch
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            try
            {
                if (AITraffic.Core.TrafficManager.IsRunning && AITraffic.Core.TrafficManager.Instance != null)
                {
                    AITraffic.Core.TrafficManager.Instance.PurgeAllWorldAICars();
                }
                ModCompatManager.ShutdownThirdPartyNetworkListeners();
            }
            catch (Exception ex)
            {
                if (Main.ModEntry != null && Main.ModEntry.Logger != null)
                    Main.ModEntry.Logger.Error(string.Format("Error in SaveGameManager.OnApplicationQuitting prefix patch: {0}", ex));
            }
        }
    }

    #endregion
}
