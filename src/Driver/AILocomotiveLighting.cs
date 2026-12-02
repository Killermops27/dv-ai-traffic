using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using DV.Simulation.Cars;
using DV.ThingTypes;
using DV.WeatherSystem;
using AITraffic.Config;
using AITraffic.Fleet;

namespace AITraffic.Driver
{
    /// <summary>
    /// Manages intelligent, environment-aware locomotive and Consist lighting for Ambient Trains and Worker Trains.
    /// Supports:
    /// - 4 Operating Modes: Automatic (Day/Night/Tunnel), Always High Beam, Always Low Beam, Always Off.
    /// - Direction-aware forward headlights.
    /// - Consist rear lighting:
    ///     * Passenger Wagons (Pax): illuminates native electric red marker/tail lights.
    ///     * Locomotives: illuminates native rear red marker lights.
    ///     * Freight Cars & Caboose: attaches the standalone ConsistEOTMarker to the rear coupler/bumper.
    /// - Interior cab gauge backlights and dome light during night or tunnels.
    /// </summary>
    public class AILocomotiveLighting : MonoBehaviour
    {
        public TrainCar Locomotive { get; private set; }
        public AIEngineer Engineer { get; set; }
        public AILightingMode Mode { get; set; }

        private void Awake()
        {
            Mode = AILightingMode.Automatic;
        }

        private BaseControlsOverrider _controlsOverrider;
        private TrainCar _lastRearCar;
        private TrainCar _activeCabLeadLoco;
        private readonly List<TrainCar> _muLocoScratch = new List<TrainCar>(8);
        private float _updateTimer = 0f;
        private const float UpdateInterval = 0.5f; // Stagger checks twice a second for high performance

        private bool _isNightOrTunnel = false;
        private bool _hasEvaluatedEnvironment = false;
        private float _lightingTransitionTimer = 0f;
        private AILightingMode _lastEvaluatedMode = AILightingMode.Automatic;
        private bool _isInitialized = false;

        // Twilight and weather hysteresis deadbands and confirmation intervals
        private const float DayStartEnterTime = 0.2916667f; // ~7:00 AM (enter dark < 0.2917)
        private const float DayStartExitTime = 0.2986111f;  // ~7:10 AM (exit dark >= 0.2986)
        private const float DayEndEnterTime = 0.8333333f;   // ~8:00 PM (enter dark > 0.8333)
        private const float DayEndExitTime = 0.8263889f;    // ~7:50 PM (exit dark <= 0.8264)
        private const float FogEnterThreshold = 0.45f;
        private const float FogExitThreshold = 0.38f;
        private const float TwilightWeatherHysteresisSeconds = 5.0f;
        private const float TunnelEnterHysteresisSeconds = 1.0f;

        public bool IsLightEngine
        {
            get
            {
                if (Locomotive == null) return true;
                bool rearCoupled = Locomotive.rearCoupler != null && Locomotive.rearCoupler.IsCoupled();
                bool frontCoupled = Locomotive.frontCoupler != null && Locomotive.frontCoupler.IsCoupled();
                if (!rearCoupled && !frontCoupled) return true;

                var cars = GetConsistCars();
                return cars == null || cars.Count <= 1;
            }
        }

        /// <summary>
        /// Retrieves or creates an AILocomotiveLighting manager component on the specified locomotive.
        /// </summary>
        public static AILocomotiveLighting GetOrCreate(TrainCar loco, AIEngineer engineer = null)
        {
            if (loco == null || loco.gameObject == null) return null;

            var lighting = loco.GetComponent<AILocomotiveLighting>();
            if (lighting == null)
            {
                lighting = loco.gameObject.AddComponent<AILocomotiveLighting>();
            }

            lighting.Initialize(loco, engineer);
            return lighting;
        }

        /// <summary>
        /// Direct static utility to configure Consist lighting on demand.
        /// </summary>
        public static void ApplyConsistLighting(TrainCar leadLoco, AILightingMode mode = AILightingMode.Automatic)
        {
            var lighting = GetOrCreate(leadLoco);
            if (lighting != null)
            {
                lighting.Mode = mode;
                lighting.UpdateLightingInstant();
            }
        }

        public void Initialize(TrainCar loco, AIEngineer engineer = null)
        {
            Locomotive = loco;
            Engineer = engineer;

            if (IniConfigManager.Instance != null && IniConfigManager.Instance.Lighting != null)
            {
                Mode = IniConfigManager.Instance.Lighting.Mode;
            }

            if (loco != null && loco.SimController != null)
            {
                _controlsOverrider = loco.SimController.controlsOverrider;
            }

            // Suppress native AutomaticHeadlightsController so base game does not conflict with AI lighting
            if (loco != null)
            {
                var auto = loco.GetComponent<AutomaticHeadlightsController>();
                if (auto != null)
                {
                    UnityEngine.Object.Destroy(auto);
                }
            }

            _hasEvaluatedEnvironment = false;
            _lightingTransitionTimer = 0f;
            _lastEvaluatedMode = Mode;
            _isInitialized = true;
            UpdateLightingInstant();
        }

        private void Update()
        {
            if (!_isInitialized || Locomotive == null || Locomotive.gameObject == null) return;

            _updateTimer += Time.deltaTime;
            if (_updateTimer >= UpdateInterval)
            {
                _updateTimer = 0f;
#if DEBUG
                long __wdStart = AITraffic.Diagnostics.HitchWatchdog.GetTimestamp();
                long __wdMem = AITraffic.Diagnostics.HitchWatchdog.GetCurrentMemory();
                try {
                    UpdateLighting(UpdateInterval);
                } finally {
                    AITraffic.Diagnostics.HitchWatchdog.RecordLighting(__wdStart, __wdMem);
                }
#else
                UpdateLighting(UpdateInterval);
#endif
            }
        }

        /// <summary>
        /// Periodic lighting evaluation.
        /// </summary>
        public void UpdateLighting(float dt)
        {
            if (Locomotive == null) return;

            // Ensure controls overrider reference is valid
            if (_controlsOverrider == null && Locomotive.SimController != null)
            {
                _controlsOverrider = Locomotive.SimController.controlsOverrider;
            }

            // Sync mode with IniConfigManager if updated
            if (IniConfigManager.Instance != null && IniConfigManager.Instance.Lighting != null)
            {
                Mode = IniConfigManager.Instance.Lighting.Mode;
            }

            // 1. Evaluate environmental illumination conditions
            float desiredIntensity = CalculateDesiredHeadlightIntensity(dt);

            // 2. Update direction-aware forward headlights
            UpdateForwardHeadlights(desiredIntensity);

            // 3. Update cab backlights and dome illumination
            UpdateCabLighting();

            // 4. Update Consist rear marker lighting
            UpdateConsistRearLighting();
        }

        /// <summary>
        /// Forces an immediate synchronous lighting refresh.
        /// </summary>
        public void UpdateLightingInstant()
        {
            UpdateLighting(0f);
        }

        #region Environmental Evaluation

        private float CalculateDesiredHeadlightIntensity(float dt)
        {
            if (_lastEvaluatedMode == AILightingMode.Off && Mode != AILightingMode.Off)
            {
                _hasEvaluatedEnvironment = false;
                _lightingTransitionTimer = 0f;
            }
            _lastEvaluatedMode = Mode;

            switch (Mode)
            {
                case AILightingMode.AlwaysHigh:
                    UpdateNightOrTunnelState(dt);
                    return 1.0f; // High beam

                case AILightingMode.AlwaysLow:
                    UpdateNightOrTunnelState(dt);
                    return 0.8f; // Low / Mid beam

                case AILightingMode.Off:
                    _isNightOrTunnel = false;
                    _hasEvaluatedEnvironment = false;
                    _lightingTransitionTimer = 0f;
                    return 0.4f; // Off (neutral)

                case AILightingMode.Automatic:
                default:
                    UpdateNightOrTunnelState(dt);
                    // High beam (1.0f) in dark/inclement conditions, low/normal beam (0.8f) during daytime for crossing warning
                    return _isNightOrTunnel ? 1.0f : 0.8f;
            }
        }

        private void UpdateNightOrTunnelState(float dt)
        {
            bool useExitDeadband = _hasEvaluatedEnvironment && _isNightOrTunnel;
            bool isTunnel;
            bool desiredDark = CheckNightOrTunnel(useExitDeadband, out isTunnel);

            if (!_hasEvaluatedEnvironment || dt <= 0f)
            {
                _isNightOrTunnel = desiredDark;
                _hasEvaluatedEnvironment = true;
                _lightingTransitionTimer = 0f;
                return;
            }

            if (desiredDark == _isNightOrTunnel)
            {
                _lightingTransitionTimer = 0f;
                return;
            }

            _lightingTransitionTimer += dt;
            float requiredConfirmSeconds = (desiredDark && isTunnel)
                ? TunnelEnterHysteresisSeconds
                : TwilightWeatherHysteresisSeconds;

            if (_lightingTransitionTimer >= requiredConfirmSeconds - 0.001f)
            {
                _isNightOrTunnel = desiredDark;
                _lightingTransitionTimer = 0f;
            }
        }

        private bool CheckNightOrTunnel(bool useExitDeadband, out bool isTunnel)
        {
            isTunnel = false;

            // 1. Check time of day (Night / Dawn / Dusk) with twilight deadband
            // Derail Valley timeOfDay is 0.0 to 1.0 (0.2917 ~ 7:00 AM, 0.8333 ~ 8:00 PM)
            float timeOfDay = 0.5f;
            try
            {
                if (WeatherDriver.Instance != null && WeatherDriver.Instance.manager != null)
                {
                    timeOfDay = WeatherDriver.Instance.manager.timeOfDay;
                }
            }
            catch { }

            float dayStartThreshold = useExitDeadband ? DayStartExitTime : DayStartEnterTime;
            float dayEndThreshold = useExitDeadband ? DayEndExitTime : DayEndEnterTime;
            bool isNight = (timeOfDay < dayStartThreshold || timeOfDay > dayEndThreshold);
            if (isNight) return true;

            // 2. Check inclement weather / fog / rain with fog hysteresis band
            try
            {
                if (WeatherDriver.Instance != null && WeatherDriver.Instance.IsRaining)
                {
                    return true;
                }

                if (WeatherDriver.Instance != null && Locomotive != null)
                {
                    float fog = WeatherDriver.Instance.GetFogDensity(Locomotive.transform.position);
                    float fogThreshold = useExitDeadband ? FogExitThreshold : FogEnterThreshold;
                    if (fog > fogThreshold) return true;
                }
            }
            catch { }

            // 3. Check if inside a tunnel or covered cavern
            if (Locomotive != null)
            {
                Vector3 origin = Locomotive.transform.position + Vector3.up * 1.5f;
                int mask = LayerMask.GetMask("Terrain", "World", "Default");
                if (mask == 0) mask = ~0;

                RaycastHit hit;
                if (Physics.Raycast(origin, Vector3.up, out hit, 35.0f, mask))
                {
                    if (hit.collider != null && !hit.collider.transform.IsChildOf(Locomotive.transform))
                    {
                        isTunnel = true;
                        return true;
                    }
                }
            }

            return false;
        }

        #endregion

        #region Headlight & Cab Control

        /// <summary>
        /// Derail Valley locomotives use 0.4f (HeadlightsControlBase.NEUTRAL_VALUE) as the neutral OFF notch.
        /// Setting 0.0f selects index 0 which corresponds to RED marker / taillights.
        /// This helper dynamically returns the exact control value corresponding to mainOffSetup on any locomotive.
        /// </summary>
        public static float GetOffControlValue(TrainCar loco, bool front)
        {
            if (loco != null)
            {
                var hmc = loco.GetComponent<HeadlightsMainController>();
                if (hmc != null)
                {
                    int count = hmc.GetSetupCount(front);
                    if (count > 1)
                    {
                        int offIndex = hmc.GetOffIndex(front);
                        return Mathf.Clamp01((float)offIndex / (float)(count - 1));
                    }
                }
            }
            return 0.4f; // Fallback to HeadlightsControlBase.NEUTRAL_VALUE
        }

        // CRITICAL INVARIANT [FLT-14]: Native DV MultipleUnitModule propagates Lead Locomotive headlight settings across connected MU cables
        // (inverting Front/Rear when coupled back-to-back) while HeadlightsSubControllerStandard.MUAllowsHeadlight() automatically extinguishes
        // physical lamps on any coupler with an active MU cable. Never call HeadlightsFront/Rear.Set() directly on MU Helpers,
        // and evaluate attached cars beyond the contiguous Head-End Traction Set without spurious IsHoseConnected checks.
        private static bool IsMUTractionUnit(TrainCar car)
        {
            return car != null && (car.IsLoco || (car.carLivery != null && CarTypes.IsSlug(car.carLivery)));
        }

        private bool IsLocoMUConnectedToLead(TrainCar targetCar)
        {
            if (Locomotive == null || targetCar == null || !IsMUTractionUnit(targetCar)) return false;
            if (targetCar == Locomotive) return true;
            if (Locomotive.muModule == null || targetCar.muModule == null) return false;

            for (int dir = 0; dir < 2; dir++)
            {
                TrainCar curr = Locomotive;
                bool checkFront = (dir == 0);
                for (int step = 0; step < 16 && curr != null; step++)
                {
                    Coupler c = checkFront ? curr.frontCoupler : curr.rearCoupler;
                    if (c == null || !c.IsCoupled()) break;
                    Coupler other = c.GetCoupled();
                    if (other == null || other.train == null) break;
                    TrainCar nextCar = other.train;
                    if (!IsMUTractionUnit(nextCar) || curr.muModule == null || nextCar.muModule == null) break;

                    var cableA = c.isFrontCoupler ? curr.muModule.FrontCable : curr.muModule.RearCable;
                    var cableB = other.isFrontCoupler ? nextCar.muModule.FrontCable : nextCar.muModule.RearCable;
                    if (cableA == null || cableB == null || !cableA.IsConnected || !cableB.IsConnected) break;

                    if (nextCar == targetCar) return true;
                    curr = nextCar;
                    checkFront = !other.isFrontCoupler;
                }
            }
            return false;
        }

        private bool HasCarsBeyondMUGroup(bool startFront)
        {
            if (Locomotive == null) return false;
            TrainCar curr = Locomotive;
            bool checkFront = startFront;

            for (int step = 0; step < 64 && curr != null; step++)
            {
                Coupler c = checkFront ? curr.frontCoupler : curr.rearCoupler;
                if (c == null || !c.IsCoupled()) return false;
                Coupler other = c.GetCoupled();
                if (other == null || other.train == null) return false;
                TrainCar nextCar = other.train;

                bool muConnected = false;
                if (curr.muModule != null && IsMUTractionUnit(nextCar) && nextCar.muModule != null)
                {
                    var cableA = c.isFrontCoupler ? curr.muModule.FrontCable : curr.muModule.RearCable;
                    var cableB = other.isFrontCoupler ? nextCar.muModule.FrontCable : nextCar.muModule.RearCable;
                    muConnected = (cableA != null && cableB != null && cableA.IsConnected && cableB.IsConnected);
                }

                if (!muConnected)
                {
                    return true;
                }

                curr = nextCar;
                checkFront = !other.isFrontCoupler;
            }
            return false;
        }

        private void UpdateForwardHeadlights(float desiredIntensity)
        {
            if (_controlsOverrider == null) return;

            float offValFront = GetOffControlValue(Locomotive, true);
            float offValRear = GetOffControlValue(Locomotive, false);

            if (Mode == AILightingMode.Off)
            {
                if (_controlsOverrider.HeadlightsFront != null) _controlsOverrider.HeadlightsFront.Set(offValFront);
                if (_controlsOverrider.HeadlightsRear != null) _controlsOverrider.HeadlightsRear.Set(offValRear);
                return;
            }

            // Determine active locomotive movement direction based on physical reverser gear
            float direction = 1.0f;
            // CRITICAL INVARIANT [FLT-13]: DV Reverser.Value is normalized [0,1] (0 = reverse, 0.5 = neutral, 1 = forward).
            // Always map it to signed [-1,1] before comparing against the signed AIEngineer reverser domain.
            float physicalReverserDir = (_controlsOverrider != null && _controlsOverrider.Reverser != null)
                ? (_controlsOverrider.Reverser.Value - 0.5f) * 2.0f
                : 0.0f;
            if (Mathf.Abs(physicalReverserDir) > 0.1f)
            {
                direction = physicalReverserDir;
            }
            else if (Engineer != null && Mathf.Abs(Engineer.CommandedReverser) > 0.1f)
            {
                direction = Engineer.CommandedReverser;
            }
            else if (Engineer != null && Mathf.Abs(Engineer.DesiredReverser) > 0.1f)
            {
                direction = Engineer.DesiredReverser;
            }
            else if (Engineer != null && Mathf.Abs(Engineer.CurrentReverser) > 0.1f)
            {
                direction = Engineer.CurrentReverser;
            }

            bool isForward = direction >= 0f;

            // CRITICAL INVARIANT [FLT-14]: Evaluate coupled non-MU cars beyond the contiguous Head-End Traction Set
            // without checking hoseAndCock.IsHoseConnected on uncoupled ends.
            bool frontHasCars = HasCarsBeyondMUGroup(true);
            bool rearHasCars = HasCarsBeyondMUGroup(false);

            float frontControlVal;
            float rearControlVal;

            if (isForward)
            {
                // Driving forward:
                // Front end is leading: illuminate forward headlights if no cars attached in front, otherwise off
                frontControlVal = frontHasCars ? offValFront : desiredIntensity;

                // Rear end is trailing:
                // Taillight is ONLY on/red (0.0f) when there aren't any non-MU cars attached behind the Head-End Traction Set
                // (e.g. solo light engine, light-engine Head-End Traction Set, or locomotive at the rear of the Consist).
                // If the Consist has cars attached behind, rear headlights are strictly turned OFF (offValRear = 0.4f).
                rearControlVal = rearHasCars ? offValRear : 0.0f;
            }
            else
            {
                // Driving in reverse:
                // Rear end is leading: illuminate rear headlights if no cars attached behind, otherwise off
                rearControlVal = rearHasCars ? offValRear : desiredIntensity;

                // Front end is trailing:
                // Taillight is ONLY on/red (0.0f) when there aren't any non-MU cars attached in front of the Head-End Traction Set.
                // If the Consist has cars attached in front, front headlights are strictly turned OFF (offValFront = 0.4f).
                frontControlVal = frontHasCars ? offValFront : 0.0f;
            }

            if (_controlsOverrider.HeadlightsFront != null)
            {
                _controlsOverrider.HeadlightsFront.Set(frontControlVal);
            }
            if (_controlsOverrider.HeadlightsRear != null)
            {
                _controlsOverrider.HeadlightsRear.Set(rearControlVal);
            }
        }

        private static bool IsCabbedLocomotive(TrainCar car)
        {
            return car != null
                && car.IsLoco
                && !(car.carLivery != null && CarTypes.IsSlug(car.carLivery))
                && car.SimController != null
                && car.SimController.controlsOverrider != null;
        }

        // CRITICAL INVARIANT [FLT-14]: Only write CabLight / IndCabLight on MU helpers — NEVER HeadlightsFront/Rear/Reverser/Brake.
        private static void SetLocoCabLights(TrainCar loco, float val)
        {
            if (loco == null || loco.SimController == null || loco.SimController.controlsOverrider == null) return;
            var overrider = loco.SimController.controlsOverrider;
            if (overrider.CabLight != null) overrider.CabLight.Set(val);
            if (overrider.IndCabLight != null) overrider.IndCabLight.Set(val);
        }

        private void CollectMUConnectedLocomotives(List<TrainCar> result)
        {
            result.Clear();
            if (Locomotive == null) return;
            result.Add(Locomotive);
            if (Locomotive.muModule == null) return;

            for (int dir = 0; dir < 2; dir++)
            {
                TrainCar curr = Locomotive;
                bool checkFront = (dir == 0);
                for (int step = 0; step < 16 && curr != null; step++)
                {
                    Coupler c = checkFront ? curr.frontCoupler : curr.rearCoupler;
                    if (c == null || !c.IsCoupled()) break;
                    Coupler other = c.GetCoupled();
                    if (other == null || other.train == null) break;
                    TrainCar nextCar = other.train;
                    if (!IsMUTractionUnit(nextCar) || curr.muModule == null || nextCar.muModule == null) break;

                    var cableA = c.isFrontCoupler ? curr.muModule.FrontCable : curr.muModule.RearCable;
                    var cableB = other.isFrontCoupler ? nextCar.muModule.FrontCable : nextCar.muModule.RearCable;
                    if (cableA == null || cableB == null || !cableA.IsConnected || !cableB.IsConnected) break;

                    if (!result.Contains(nextCar))
                    {
                        result.Add(nextCar);
                    }
                    curr = nextCar;
                    checkFront = !other.isFrontCoupler;
                }
            }
        }

        private TrainCar WalkOutermostCabbedMULoco(bool startFront)
        {
            TrainCar best = IsCabbedLocomotive(Locomotive) ? Locomotive : null;
            if (Locomotive == null || Locomotive.muModule == null) return best ?? Locomotive;

            TrainCar curr = Locomotive;
            bool checkFront = startFront;
            for (int step = 0; step < 16 && curr != null; step++)
            {
                Coupler c = checkFront ? curr.frontCoupler : curr.rearCoupler;
                if (c == null || !c.IsCoupled()) break;
                Coupler other = c.GetCoupled();
                if (other == null || other.train == null) break;
                TrainCar nextCar = other.train;
                if (!IsMUTractionUnit(nextCar) || curr.muModule == null || nextCar.muModule == null) break;

                var cableA = c.isFrontCoupler ? curr.muModule.FrontCable : curr.muModule.RearCable;
                var cableB = other.isFrontCoupler ? nextCar.muModule.FrontCable : nextCar.muModule.RearCable;
                if (cableA == null || cableB == null || !cableA.IsConnected || !cableB.IsConnected) break;

                if (IsCabbedLocomotive(nextCar))
                {
                    best = nextCar;
                }
                curr = nextCar;
                checkFront = !other.isFrontCoupler;
            }
            return best ?? Locomotive;
        }

        private TrainCar ResolveActiveCabLeadLocomotive()
        {
            if (Locomotive == null) return null;
            bool frontHasCars = HasCarsBeyondMUGroup(true);
            bool rearHasCars = HasCarsBeyondMUGroup(false);

            if (rearHasCars && !frontHasCars)
            {
                return WalkOutermostCabbedMULoco(true);
            }
            if (frontHasCars && !rearHasCars)
            {
                return WalkOutermostCabbedMULoco(false);
            }

            // Light engine or cars on both ends: use active travel direction ([FLT-13] normalized reverser domain)
            float direction = 1.0f;
            float physicalReverserDir = (_controlsOverrider != null && _controlsOverrider.Reverser != null)
                ? (_controlsOverrider.Reverser.Value - 0.5f) * 2.0f
                : 0.0f;
            if (Mathf.Abs(physicalReverserDir) > 0.1f) direction = physicalReverserDir;
            else if (Engineer != null && Mathf.Abs(Engineer.CommandedReverser) > 0.1f) direction = Engineer.CommandedReverser;
            else if (Engineer != null && Mathf.Abs(Engineer.DesiredReverser) > 0.1f) direction = Engineer.DesiredReverser;
            else if (Engineer != null && Mathf.Abs(Engineer.CurrentReverser) > 0.1f) direction = Engineer.CurrentReverser;

            return WalkOutermostCabbedMULoco(direction >= 0f);
        }

        private void UpdateCabLighting()
        {
            if (_controlsOverrider == null) return;

            bool cabConfig = true;
            if (IniConfigManager.Instance != null && IniConfigManager.Instance.Lighting != null)
            {
                cabConfig = IniConfigManager.Instance.Lighting.CabLightingAtNight;
            }
            bool enableCab = (Mode != AILightingMode.Off) && _isNightOrTunnel && cabConfig;
            float cabVal = enableCab ? 1.0f : 0.0f;

            TrainCar activeCabLoco = ResolveActiveCabLeadLocomotive();
            if (_activeCabLeadLoco != null && _activeCabLeadLoco != activeCabLoco)
            {
                SetLocoCabLights(_activeCabLeadLoco, 0.0f);
            }

            CollectMUConnectedLocomotives(_muLocoScratch);
            for (int i = 0; i < _muLocoScratch.Count; i++)
            {
                TrainCar muLoco = _muLocoScratch[i];
                if (muLoco == null) continue;
                SetLocoCabLights(muLoco, (muLoco == activeCabLoco) ? cabVal : 0.0f);
            }
            _activeCabLeadLoco = activeCabLoco;
        }

        #endregion

        #region Consist Rear Lighting & EOT Marker

        /// <summary>
        /// Evaluates Consist composition and updates the rear-most vehicle's marker lights.
        /// </summary>
        public void UpdateConsistRearLighting()
        {
            TrainCar rearCar = GetConsistRearCar();
            if (rearCar == null) return;

            // If the rear car changed, clean up previous car marker
            if (_lastRearCar != null && _lastRearCar != rearCar)
            {
                ConsistEOTMarker.RemoveFromCar(_lastRearCar);
                ExtinguishRearCarNativeLights(_lastRearCar);
            }
            _lastRearCar = rearCar;

            // Ensure intermediate Consist cars do not retain lingering tail markers or EOT Markers
            var consistCars = GetConsistCars();
            if (consistCars != null)
            {
                for (int i = 0; i < consistCars.Count; i++)
                {
                    var c = consistCars[i];
                    if (c != null && c != rearCar)
                    {
                        ConsistEOTMarker.RemoveFromCar(c);
                        // CRITICAL INVARIANT [FLT-14]: Never call ExtinguishRearCarNativeLights on MU Helpers connected to the Lead Locomotive.
                        if (IsPassengerCar(c) || (c.IsLoco && !IsLocoMUConnectedToLead(c)))
                        {
                            ExtinguishRearCarNativeLights(c);
                        }
                    }
                }
            }

            // If lighting mode is Off, extinguish markers
            if (Mode == AILightingMode.Off)
            {
                ConsistEOTMarker.RemoveFromCar(rearCar);
                ExtinguishRearCarNativeLights(rearCar);
                return;
            }

            // Case A: Passenger Wagon (Pax)
            if (IsPassengerCar(rearCar))
            {
                // Ensure standalone EOT Marker is removed
                ConsistEOTMarker.RemoveFromCar(rearCar);
                // Illuminate native electric red marker/tail lights
                IlluminatePassengerTailLights(rearCar);
            }
            // Case B: Trailing Locomotive (MU Helper / DPU / Light engine)
            else if (rearCar.IsLoco)
            {
                ConsistEOTMarker.RemoveFromCar(rearCar);
                IlluminateLocomotiveRearMarkers(rearCar);
            }
            // Case C: Freight Car or Caboose
            else
            {
                ExtinguishRearCarNativeLights(rearCar);

                bool eotEnabled = true;
                bool flashing = true;
                float flashRate = 1.0f;
                if (IniConfigManager.Instance != null && IniConfigManager.Instance.Lighting != null)
                {
                    eotEnabled = IniConfigManager.Instance.Lighting.EOTMarker;
                    flashing = IniConfigManager.Instance.Lighting.EOTMarkerFlashing;
                    flashRate = IniConfigManager.Instance.Lighting.EOTFlashRateHz;
                }

                if (eotEnabled)
                {
                    ConsistEOTMarker.AttachToRearCar(rearCar, flashing, flashRate);
                }
                else
                {
                    ConsistEOTMarker.RemoveFromCar(rearCar);
                }
            }
        }

        private static Type s_cachedCoachLightType;
        private static MethodInfo s_cachedChangeRearLights;
        private static MethodInfo s_cachedChangeFrontLights;
        private static readonly object[] s_boxedTrue = new object[] { true };
        private static readonly object[] s_boxedFalse = new object[] { false };
        private static MaterialPropertyBlock s_tailLightPropBlock;

        private void IlluminatePassengerTailLights(TrainCar car)
        {
            if (car == null) return;

            bool uncoupledIsRear = (car.rearCoupler != null && !car.rearCoupler.IsCoupled());

            // 1. Check for PassengerJobs mod CoachLightController via reflection
            try
            {
                var coachLight = car.GetComponent("CoachLightController");
                if (coachLight != null)
                {
                    Type t = coachLight.GetType();
                    if (t != s_cachedCoachLightType)
                    {
                        s_cachedCoachLightType = t;
                        s_cachedChangeRearLights = t.GetMethod("ChangeRearLights", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        s_cachedChangeFrontLights = t.GetMethod("ChangeFrontLights", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    }

                    // NOTE: Do NOT invoke SetLightsOn here. PassengerJobs manages interior coach lighting
                    // based on its own day/night/tunnel cycle via NightLightController. Forcing SetLightsOn(true)
                    // creates a race condition that causes interior lights to flash/strobe.

                    if (uncoupledIsRear)
                    {
                        if (s_cachedChangeRearLights != null) s_cachedChangeRearLights.Invoke(coachLight, s_boxedTrue);
                        if (s_cachedChangeFrontLights != null) s_cachedChangeFrontLights.Invoke(coachLight, s_boxedFalse);
                    }
                    else
                    {
                        if (s_cachedChangeFrontLights != null) s_cachedChangeFrontLights.Invoke(coachLight, s_boxedTrue);
                        if (s_cachedChangeRearLights != null) s_cachedChangeRearLights.Invoke(coachLight, s_boxedFalse);
                    }
                    return;
                }
            }
            catch { }

            // 2. Direct hierarchy search for red tail lamp GameObjects / Renderers on passenger wagon
            try
            {
                var renderers = car.GetComponentsInChildren<MeshRenderer>(true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    var rend = renderers[i];
                    if (rend == null) continue;
                    string name = rend.name;

                    bool isRearEndObject = uncoupledIsRear
                        ? (name.IndexOf("rear", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("r_", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("_r", StringComparison.OrdinalIgnoreCase) >= 0)
                        : (name.IndexOf("front", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("f_", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("_f", StringComparison.OrdinalIgnoreCase) >= 0);

                    if ((name.IndexOf("red", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         name.IndexOf("tail", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         name.IndexOf("marker", StringComparison.OrdinalIgnoreCase) >= 0) &&
                        (isRearEndObject || name.IndexOf("lamp", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        if (!rend.gameObject.activeSelf) rend.gameObject.SetActive(true);
                        if (rend.sharedMaterial != null)
                        {
                            rend.sharedMaterial.EnableKeyword("_EMISSION");
                            if (s_tailLightPropBlock == null) s_tailLightPropBlock = new MaterialPropertyBlock();
                            rend.GetPropertyBlock(s_tailLightPropBlock);
                            s_tailLightPropBlock.SetColor("_EmissionColor", new Color(1.0f, 0.05f, 0.05f));
                            rend.SetPropertyBlock(s_tailLightPropBlock);
                        }
                    }
                }
            }
            catch { }
        }

        private void IlluminateLocomotiveRearMarkers(TrainCar car)
        {
            if (car == null) return;

            // CRITICAL INVARIANT [FLT-14]: If the rear car is the Lead Locomotive itself or is an MU Helper connected to the Lead Locomotive,
            // UpdateForwardHeadlights and native DV MU cable propagation already govern its outer marker lights.
            if (car == Locomotive || IsLocoMUConnectedToLead(car)) return;

            if (car.SimController != null && car.SimController.controlsOverrider != null)
            {
                var overrider = car.SimController.controlsOverrider;
                bool uncoupledIsRear = (car.rearCoupler != null && !car.rearCoupler.IsCoupled());
                bool uncoupledIsFront = (car.frontCoupler != null && !car.frontCoupler.IsCoupled());

                float offFront = GetOffControlValue(car, true);
                float offRear = GetOffControlValue(car, false);

                if (uncoupledIsRear)
                {
                    if (overrider.HeadlightsRear != null) overrider.HeadlightsRear.Set(0.0f); // 0.0f = Red marker lights
                    if (overrider.HeadlightsFront != null) overrider.HeadlightsFront.Set(offFront);
                }
                else if (uncoupledIsFront)
                {
                    if (overrider.HeadlightsFront != null) overrider.HeadlightsFront.Set(0.0f); // 0.0f = Red marker lights
                    if (overrider.HeadlightsRear != null) overrider.HeadlightsRear.Set(offRear);
                }
                else
                {
                    // Neither end is uncoupled (surrounded by cars) -> strictly extinguish both ends!
                    if (overrider.HeadlightsFront != null) overrider.HeadlightsFront.Set(offFront);
                    if (overrider.HeadlightsRear != null) overrider.HeadlightsRear.Set(offRear);
                }
            }
        }

        private void ExtinguishRearCarNativeLights(TrainCar car)
        {
            if (car == null) return;

            // CRITICAL INVARIANT [FLT-14]: Turn off trailing locomotive lights only if NOT MU-connected to the Lead Locomotive;
            // calling Set() on an MU Helper transmits an MU override back to the Lead Locomotive.
            if (car.IsLoco && car != Locomotive && !IsLocoMUConnectedToLead(car) && car.SimController != null && car.SimController.controlsOverrider != null)
            {
                var overrider = car.SimController.controlsOverrider;
                if (overrider.HeadlightsFront != null) overrider.HeadlightsFront.Set(GetOffControlValue(car, true));
                if (overrider.HeadlightsRear != null) overrider.HeadlightsRear.Set(GetOffControlValue(car, false));
            }

            // Turn off passenger coach tail lights
            try
            {
                var coachLight = car.GetComponent("CoachLightController");
                if (coachLight != null)
                {
                    Type t = coachLight.GetType();
                    var rearMethod = t.GetMethod("ChangeRearLights", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    var frontMethod = t.GetMethod("ChangeFrontLights", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (rearMethod != null) rearMethod.Invoke(coachLight, new object[] { false });
                    if (frontMethod != null) frontMethod.Invoke(coachLight, new object[] { false });
                }
            }
            catch { }
        }

        private List<TrainCar> GetConsistCars()
        {
            if (Engineer != null && Engineer.RegisteredConsistCars != null && Engineer.RegisteredConsistCars.Count > 0)
            {
                return Engineer.RegisteredConsistCars;
            }

            if (Locomotive != null && Locomotive.trainset != null && Locomotive.trainset.cars != null && Locomotive.trainset.cars.Count > 0)
            {
                return Locomotive.trainset.cars;
            }

            return null;
        }

        private TrainCar GetConsistRearCar()
        {
            if (Engineer != null)
            {
                var engTail = Engineer.GetConsistTailCar();
                if (engTail != null) return engTail;
            }

            var cars = GetConsistCars();
            if (cars == null || cars.Count == 0) return Locomotive;
            if (cars.Count == 1) return cars[0];

            // In trainset.cars, the locomotive is typically at one end
            if (cars[0] == Locomotive)
            {
                return cars[cars.Count - 1];
            }
            if (cars[cars.Count - 1] == Locomotive)
            {
                return cars[0];
            }

            // Fallback: pick the car furthest from the Lead Locomotive
            TrainCar furthest = null;
            float maxDistSq = -1f;
            Vector3 locoPos = Locomotive.transform.position;

            for (int i = 0; i < cars.Count; i++)
            {
                var c = cars[i];
                if (c == null) continue;
                float d = (c.transform.position - locoPos).sqrMagnitude;
                if (d > maxDistSq)
                {
                    maxDistSq = d;
                    furthest = c;
                }
            }

            return furthest ?? Locomotive;
        }

        private static bool IsPassengerCar(TrainCar car)
        {
            if (car == null) return false;

            if (car.carType == TrainCarType.PassengerRed ||
                car.carType == TrainCarType.PassengerGreen ||
                car.carType == TrainCarType.PassengerBlue)
            {
                return true;
            }

            if (car.carLivery != null && !string.IsNullOrEmpty(car.carLivery.id))
            {
                string id = car.carLivery.id;
                if (id.IndexOf("Passenger", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf("Coach", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf("Pax", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            if (car.GetComponent("CoachLightController") != null)
            {
                return true;
            }

            return false;
        }

        #endregion

        // CRITICAL INVARIANT [WRK-03, WRK-14]: Immediate per-car lighting & EOT Marker cleanup for cars detached during an intermediate Set-Out.
        // Only invoked on cars already physically uncoupled and MU-disconnected from the retained Consist (safe under [FLT-14]).
        public static void CleanupDetachedCarLighting(TrainCar car)
        {
            if (car == null) return;

            var attachedLighting = car.GetComponent<AILocomotiveLighting>();
            if (attachedLighting != null)
            {
                attachedLighting.Shutdown();
                UnityEngine.Object.Destroy(attachedLighting);
            }

            ConsistEOTMarker.RemoveFromCar(car);

            if (car.IsLoco && car.SimController != null && car.SimController.controlsOverrider != null)
            {
                var overrider = car.SimController.controlsOverrider;
                if (overrider.HeadlightsFront != null) overrider.HeadlightsFront.Set(GetOffControlValue(car, true));
                if (overrider.HeadlightsRear != null) overrider.HeadlightsRear.Set(GetOffControlValue(car, false));
                if (overrider.CabLight != null) overrider.CabLight.Set(0.0f);
                if (overrider.IndCabLight != null) overrider.IndCabLight.Set(0.0f);
            }

            try
            {
                var coachLight = car.GetComponent("CoachLightController");
                if (coachLight != null)
                {
                    Type t = coachLight.GetType();
                    if (t != s_cachedCoachLightType)
                    {
                        s_cachedCoachLightType = t;
                        s_cachedChangeRearLights = t.GetMethod("ChangeRearLights", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        s_cachedChangeFrontLights = t.GetMethod("ChangeFrontLights", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    }
                    if (s_cachedChangeRearLights != null) s_cachedChangeRearLights.Invoke(coachLight, s_boxedFalse);
                    if (s_cachedChangeFrontLights != null) s_cachedChangeFrontLights.Invoke(coachLight, s_boxedFalse);
                }
            }
            catch { }
        }

        /// <summary>
        /// Gracefully shuts down all headlights, cab lighting, and removes Consist EOT Markers.
        /// </summary>
        public void Shutdown()
        {
            _isInitialized = false;
            _hasEvaluatedEnvironment = false;
            _lightingTransitionTimer = 0f;

            if (_controlsOverrider != null)
            {
                if (_controlsOverrider.HeadlightsFront != null) _controlsOverrider.HeadlightsFront.Set(GetOffControlValue(Locomotive, true));
                if (_controlsOverrider.HeadlightsRear != null) _controlsOverrider.HeadlightsRear.Set(GetOffControlValue(Locomotive, false));
                if (_controlsOverrider.CabLight != null) _controlsOverrider.CabLight.Set(0.0f);
                if (_controlsOverrider.IndCabLight != null) _controlsOverrider.IndCabLight.Set(0.0f);
            }

            if (_activeCabLeadLoco != null && _activeCabLeadLoco != Locomotive)
            {
                SetLocoCabLights(_activeCabLeadLoco, 0.0f);
            }
            _activeCabLeadLoco = null;

            if (_lastRearCar != null)
            {
                ConsistEOTMarker.RemoveFromCar(_lastRearCar);
                ExtinguishRearCarNativeLights(_lastRearCar);
            }

            var cars = GetConsistCars();
            if (cars != null)
            {
                for (int i = 0; i < cars.Count; i++)
                {
                    var c = cars[i];
                    if (c != null)
                    {
                        ConsistEOTMarker.RemoveFromCar(c);
                        ExtinguishRearCarNativeLights(c);
                        if (c.IsLoco)
                        {
                            SetLocoCabLights(c, 0.0f);
                        }
                    }
                }
            }
        }

        private void OnDestroy()
        {
            Shutdown();
        }
    }
}
