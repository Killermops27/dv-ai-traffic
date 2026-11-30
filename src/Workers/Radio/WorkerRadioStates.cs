using System;
using System.Collections.Generic;
using UnityEngine;
using CommsRadioAPI;
using DV;
using DV.InventorySystem;
using AITraffic.Core;
using AITraffic.Fleet;
using AITraffic.Navigation;
using AITraffic.Compat;
using AITraffic.Driver;
using AITraffic.Workers.Paperwork;

namespace AITraffic.Workers.Radio
{
    /// <summary>
    /// Initial scan/targeting state: player aims Comms Radio at any locomotive or consist wagon
    /// to inspect train parameters or dismiss an existing worker.
    /// </summary>
    public class WorkerRadioScanState : AStateBehaviour
    {
        private readonly TrainCar _hoveredLoco;
        private readonly HaulTask _hoveredTask;
        private readonly ItinerarySheet _hoveredSheet;
        private readonly int _raycastMask;

        public WorkerRadioScanState()
            : this(null, null, null)
        {
        }

        public WorkerRadioScanState(TrainCar hoveredLoco, HaulTask hoveredTask)
            : this(hoveredLoco, hoveredTask, null)
        {
        }

        private WorkerRadioScanState(TrainCar hoveredLoco, HaulTask hoveredTask, ItinerarySheet hoveredSheet)
            : base(BuildState(hoveredLoco, hoveredTask, hoveredSheet))
        {
            _hoveredLoco = hoveredLoco;
            _hoveredTask = hoveredTask;
            _hoveredSheet = hoveredSheet;
            _raycastMask = LayerMask.GetMask("Train_Big_Collider");
            if (_raycastMask == 0)
            {
                int layer = LayerMask.NameToLayer("Train_Big_Collider");
                _raycastMask = (layer != -1) ? (1 << layer) : ~0;
            }
        }

        private static CommsRadioState BuildState(TrainCar loco, HaulTask task, ItinerarySheet sheet)
        {
            int activeCount = (WorkerManager.Instance != null && WorkerManager.Instance.ActiveTasks != null)
                ? WorkerManager.Instance.ActiveTasks.Count
                : 0;
            HaulTask alertTask = (WorkerManager.Instance != null) ? WorkerManager.Instance.GetFirstAlertingTask() : null;

            if (sheet != null && sheet.Status == ItinerarySheetStatus.Draft && sheet.Data != null && task == null)
            {
                string sheetId = !string.IsNullOrEmpty(sheet.Data.SheetId) ? sheet.Data.SheetId : "DRAFT";
                string locoName = !string.IsNullOrEmpty(sheet.Data.LocoId) ? sheet.Data.LocoId : "Loco";
                int stops = sheet.Data.Legs != null ? sheet.Data.Legs.Count : 0;
                return new CommsRadioState(
                    "AI WORKER: SHEET",
                    string.Format("Sheet #{0}: {1}\n{2} stop(s) | Fee: ${3:N0}\n[Trigger: Review Sheet]",
                        sheetId, locoName, stops, sheet.Data.EstimatedTotalFee),
                    "ACTIVATE SHEET",
                    LCDArrowState.Right,
                    LEDState.On,
                    ButtonBehaviourType.Regular
                );
            }

            if (loco == null)
            {
                if (alertTask != null && alertTask.LeadLocomotive != null)
                {
                    return new CommsRadioState(
                        "AI WORKER: ALERT!",
                        string.Format("{0} BLOCKED >30s\n{1}\n[Trigger/Scroll: Orders]",
                            ModCompatManager.GetCarId(alertTask.LeadLocomotive),
                            alertTask.Engineer != null ? alertTask.Engineer.WorkerBlockedReason : "Awaiting orders"),
                        "RESOLVE ALERT",
                        LCDArrowState.Right,
                        LEDState.On,
                        ButtonBehaviourType.Regular
                    );
                }

                if (activeCount > 0)
                {
                    return new CommsRadioState(
                        "AI WORKER",
                        string.Format("Active Trains: {0}\nPoint to dispatch, or\npress Trigger/Scroll\nfor Active Fleet.", activeCount),
                        "ACTIVE TRAINS",
                        LCDArrowState.Right,
                        LEDState.On,
                        ButtonBehaviourType.Regular
                    );
                }

                return new CommsRadioState(
                    "AI WORKER",
                    "Point at train or\nprinted Itinerary Sheet\nto dispatch AI worker.",
                    "",
                    LCDArrowState.Off,
                    LEDState.Off,
                    ButtonBehaviourType.Regular
                );
            }

            if (task != null)
            {
                string destName = (task.DestinationStation != null && task.DestinationStation.stationInfo != null)
                    ? task.DestinationStation.stationInfo.Name
                    : "Destination";

                return new CommsRadioState(
                    task.HasPendingBlockedAlert ? "AI WORKER: BLOCKED" : "AI WORKER: ACTIVE",
                    string.Format("{0} -> {1}\nSpeed: {2:F0} km/h\nDist Rem: {3:F1} km",
                        ModCompatManager.GetCarId(loco), destName, task.CurrentSpeedKmh, task.RemainingDistance / 1000f),
                    "MANAGE TRAIN",
                    LCDArrowState.Right,
                    LEDState.On,
                    ButtonBehaviourType.Regular
                );
            }

            // CRITICAL INVARIANT [WRK-16]: an active Standalone Run-Around Order is a live monitor entry on the AI WORKER channel.
            AIEngineer standaloneEngineer = (WorkerManager.Instance != null && loco != null)
                ? WorkerManager.Instance.GetStandaloneRunAroundEngineer(loco)
                : null;
            if (standaloneEngineer != null)
            {
                string standaloneStage = !string.IsNullOrEmpty(standaloneEngineer.TurnaroundStatusText)
                    ? standaloneEngineer.TurnaroundStatusText
                    : "RUN-AROUND";
                return new CommsRadioState(
                    "AI WORKER: RUN-AROUND",
                    string.Format("{0}\n{1}\nSpd: {2:F0} km/h",
                        ModCompatManager.GetCarId(loco), standaloneStage, standaloneEngineer.CurrentSpeedKmh),
                    "MANAGE ORDER",
                    LCDArrowState.Right,
                    LEDState.On,
                    ButtonBehaviourType.Regular
                );
            }

            List<TrainCar> consist;
            float totalLen;
            float totalMass;
            WorkerManager.Instance.GetConsistMetrics(loco, out consist, out totalLen, out totalMass);

            return new CommsRadioState(
                "AI WORKER: READY",
                string.Format("{0} ({1})\nCars: {2} | Len: {3:F0}m\nMass: {4:F0}t",
                    ModCompatManager.GetCarId(loco), loco.carType, consist.Count, totalLen, totalMass),
                "SELECT TRAIN",
                LCDArrowState.Right,
                LEDState.On,
                ButtonBehaviourType.Regular
            );
        }

        public override AStateBehaviour OnUpdate(CommsRadioUtility utility)
        {
            TrainCar detectedLoco = null;
            ItinerarySheet directHitSheet = null;
            ItinerarySheet resolvedSheet = null;

            if (utility != null && utility.SignalOrigin != null)
            {
                // Short-range raycast for physical Draft Itinerary Sheets on desks, hands, or cab dashes (~0 includes Interactable layer).
                RaycastHit sheetHit;
                if (Physics.Raycast(utility.SignalOrigin.position, utility.SignalOrigin.forward, out sheetHit, 10f, ~0, QueryTriggerInteraction.Ignore))
                {
                    var hitSheet = sheetHit.collider != null ? sheetHit.collider.GetComponentInParent<ItinerarySheet>() : null;
                    if (hitSheet != null && hitSheet.Status == ItinerarySheetStatus.Draft && hitSheet.Data != null)
                    {
                        directHitSheet = hitSheet;
                        resolvedSheet = hitSheet;
                        if (hitSheet.Data.LeadLocomotive != null && TrainSpawner.IsSupportedAILocomotive(hitSheet.Data.LeadLocomotive))
                        {
                            detectedLoco = hitSheet.Data.LeadLocomotive;
                        }
                    }
                }

                if (directHitSheet == null)
                {
                    RaycastHit hit;
                    if (Physics.Raycast(utility.SignalOrigin.position, utility.SignalOrigin.forward, out hit, 100f, _raycastMask))
                    {
                        TrainCar car = TrainCar.Resolve(hit.transform.root);
                        if (car == null && hit.collider != null) car = hit.collider.GetComponentInParent<TrainCar>();

                        if (car != null)
                        {
                            if (car.IsLoco && TrainSpawner.IsSupportedAILocomotive(car))
                            {
                                detectedLoco = car;
                            }
                            else if (car.trainset != null && car.trainset.cars != null)
                            {
                                for (int i = 0; i < car.trainset.cars.Count; i++)
                                {
                                    var c = car.trainset.cars[i];
                                    if (c != null && c.IsLoco && TrainSpawner.IsSupportedAILocomotive(c))
                                    {
                                        detectedLoco = c;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            // Fallback: If player is standing inside a locomotive cab
            if (directHitSheet == null && detectedLoco == null && PlayerManager.Car != null && PlayerManager.Car.IsLoco && TrainSpawner.IsSupportedAILocomotive(PlayerManager.Car))
            {
                detectedLoco = PlayerManager.Car;
            }

            HaulTask newTask = (detectedLoco != null && WorkerManager.Instance != null)
                ? WorkerManager.Instance.GetActiveTask(detectedLoco)
                : null;

            if (directHitSheet == null)
            {
                if (detectedLoco != null && newTask == null)
                {
                    resolvedSheet = ItinerarySheet.FindHeldOrPocketDraftSheet(detectedLoco)
                        ?? ItinerarySheet.FindDraftSheetForLocomotive(detectedLoco);
                }
                else if (detectedLoco == null)
                {
                    int activeCount = (WorkerManager.Instance != null && WorkerManager.Instance.ActiveTasks != null)
                        ? WorkerManager.Instance.ActiveTasks.Count
                        : 0;
                    HaulTask alertTask = (WorkerManager.Instance != null) ? WorkerManager.Instance.GetFirstAlertingTask() : null;
                    if (alertTask == null && activeCount == 0)
                    {
                        resolvedSheet = ItinerarySheet.FindHeldOrPocketDraftSheet(null);
                    }
                }
            }

            if (detectedLoco != _hoveredLoco || resolvedSheet != _hoveredSheet || newTask != _hoveredTask)
            {
                bool newlyAimedTarget = (detectedLoco != null && detectedLoco != _hoveredLoco)
                    || (directHitSheet != null && directHitSheet != _hoveredSheet);
                if (newlyAimedTarget && utility != null)
                {
                    utility.PlaySound(VanillaSoundCommsRadio.HoverOver, utility.SignalOrigin);
                }
                return new WorkerRadioScanState(detectedLoco, newTask, resolvedSheet);
            }

            return this;
        }

        public override AStateBehaviour OnAction(CommsRadioUtility utility, InputAction action)
        {
            int activeCount = (WorkerManager.Instance != null && WorkerManager.Instance.ActiveTasks != null)
                ? WorkerManager.Instance.ActiveTasks.Count
                : 0;

            if (action == InputAction.Up || action == InputAction.Down)
            {
                if (activeCount > 0)
                {
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.HoverOver, utility.SignalOrigin);
                    return new WorkerRadioActiveListState(0);
                }
                return this;
            }

            if (action == InputAction.Activate)
            {
                if (_hoveredTask == null && _hoveredSheet != null && _hoveredSheet.Status == ItinerarySheetStatus.Draft)
                {
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                    return new WorkerRadioActivateSheetState(_hoveredSheet, _hoveredLoco, 0);
                }

                if (_hoveredLoco == null)
                {
                    HaulTask alertTask = (WorkerManager.Instance != null) ? WorkerManager.Instance.GetFirstAlertingTask() : null;
                    if (alertTask != null)
                    {
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                        return new WorkerRadioBlockedMenuState(alertTask, 0, 0);
                    }
                    if (activeCount > 0)
                    {
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                        return new WorkerRadioActiveListState(0);
                    }
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Warning, utility.SignalOrigin);
                    return new WorkerRadioScanState();
                }

                if (_hoveredTask != null)
                {
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                    if (_hoveredTask.HasPendingBlockedAlert)
                    {
                        return new WorkerRadioBlockedMenuState(_hoveredTask, 0, 0);
                    }
                    return new WorkerRadioTrainDetailState(_hoveredTask, 0);
                }

                if (utility != null)
                {
                    utility.PlayVehicleSound(VanillaSoundVehicle.SelectVehicle, _hoveredLoco, false);
                    utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                }

                // CRITICAL INVARIANT [WRK-16]: an idle consist opens the worker ORDER menu (Haul Task or Standalone
                // Run-Around) instead of jumping straight into the station picker; a running order opens its monitor.
                if (WorkerManager.Instance != null && WorkerManager.Instance.HasStandaloneRunAround(_hoveredLoco))
                {
                    return new WorkerRadioRunAroundMonitorState(_hoveredLoco, 0);
                }
                return new WorkerRadioOrdersState(_hoveredLoco, 0);
            }

            return this;
        }
    }

    /// <summary>
    /// Diegetic Comms Radio confirmation state for activating a printed Draft ItinerarySheet
    /// (with manual A-to-B bypass when a locomotive is selected).
    /// </summary>
    // CRITICAL INVARIANT [WRK-15]: Radio sheet dispatch activates strictly via WorkerManager.ActivateItinerarySheet so billing,
    // [WRK-13] turnaround planning, and [WRK-14] set-out validation match physical cab drop 1:1.
    public class WorkerRadioActivateSheetState : AStateBehaviour
    {
        private enum SheetAction
        {
            ActivateSheet,
            ManualDispatch,
            Back
        }

        private readonly ItinerarySheet _sheet;
        private readonly TrainCar _fallbackLoco;
        private readonly List<SheetAction> _actions;
        private readonly int _selectedIndex;
        private readonly string _errorText;

        public WorkerRadioActivateSheetState(ItinerarySheet sheet, TrainCar fallbackLoco, int selectedIndex = 0, string errorText = null)
            : this(sheet, fallbackLoco, BuildActions(sheet, fallbackLoco, errorText), selectedIndex, errorText)
        {
        }

        private WorkerRadioActivateSheetState(ItinerarySheet sheet, TrainCar fallbackLoco, List<SheetAction> actions, int rawIndex, string errorText)
            : base(BuildState(sheet, actions, NormalizeIndex(rawIndex, actions), errorText))
        {
            _sheet = sheet;
            _fallbackLoco = fallbackLoco;
            _actions = actions;
            _selectedIndex = NormalizeIndex(rawIndex, actions);
            _errorText = errorText;
        }

        private static int NormalizeIndex(int raw, List<SheetAction> actions)
        {
            if (actions == null || actions.Count == 0) return 0;
            return ((raw % actions.Count) + actions.Count) % actions.Count;
        }

        private static List<SheetAction> BuildActions(ItinerarySheet sheet, TrainCar fallbackLoco, string errorText)
        {
            var list = new List<SheetAction>();
            if (!string.IsNullOrEmpty(errorText) || sheet == null || sheet.Status != ItinerarySheetStatus.Draft || sheet.Data == null)
            {
                list.Add(SheetAction.Back);
                return list;
            }

            list.Add(SheetAction.ActivateSheet);
            if ((sheet.Data.LeadLocomotive ?? fallbackLoco) != null)
            {
                list.Add(SheetAction.ManualDispatch);
            }
            list.Add(SheetAction.Back);
            return list;
        }

        private static string FormatSheetRouteSummary(ItinerarySheetData data)
        {
            if (data == null || data.Legs == null || data.Legs.Count == 0) return "No stops";
            var parts = new List<string>(data.Legs.Count);
            for (int i = 0; i < data.Legs.Count && i < 3; i++)
            {
                var leg = data.Legs[i];
                string yard = (leg != null && leg.DestinationStation != null && leg.DestinationStation.stationInfo != null)
                    ? leg.DestinationStation.stationInfo.YardID
                    : "DST";
                parts.Add(yard);
            }
            string joined = string.Join("->", parts.ToArray());
            if (data.Legs.Count > 3) joined += string.Format(" (+{0})", data.Legs.Count - 3);
            return joined;
        }

        private static CommsRadioState BuildState(ItinerarySheet sheet, List<SheetAction> actions, int idx, string errorText)
        {
            if (!string.IsNullOrEmpty(errorText))
            {
                return new CommsRadioState(
                    "SHEET FAILED",
                    string.Format("{0}\n\n[Trigger: Return]", errorText),
                    "RETURN",
                    LCDArrowState.Off,
                    LEDState.Off,
                    ButtonBehaviourType.Override
                );
            }

            if (sheet == null || sheet.Status != ItinerarySheetStatus.Draft || sheet.Data == null || actions == null || actions.Count == 0)
            {
                return new CommsRadioState(
                    "SHEET INVALID",
                    "Itinerary sheet is\nno longer Draft.\n[Trigger: Return]",
                    "RETURN",
                    LCDArrowState.Off,
                    LEDState.Off,
                    ButtonBehaviourType.Override
                );
            }

            ItinerarySheetData data = sheet.Data;
            string sheetId = !string.IsNullOrEmpty(data.SheetId) ? data.SheetId : "DRAFT";
            string locoId = !string.IsNullOrEmpty(data.LocoId) ? data.LocoId : "Loco";
            SheetAction act = actions[idx];
            string title = string.Format("SHEET #{0} ({1}/{2})", sheetId, idx + 1, actions.Count);

            switch (act)
            {
                case SheetAction.ActivateSheet:
                    double wallet = Inventory.Instance != null ? Inventory.Instance.PlayerMoney : 0.0;
                    string routeSummary = FormatSheetRouteSummary(data);
                    string badge = !string.IsNullOrEmpty(data.TurnaroundBadge) ? (" [" + data.TurnaroundBadge + "]") : string.Empty;
                    string walletTag = wallet < data.EstimatedTotalFee ? " [LOW FUNDS]" : string.Empty;
                    return new CommsRadioState(
                        title,
                        string.Format("<b>{0}</b>: {1}{2}\n{3} stop(s) | ${4:N0}{5}\n[Scroll +/- for options]",
                            locoId, routeSummary, badge, data.Legs.Count, data.EstimatedTotalFee, walletTag),
                        "ACTIVATE & PAY",
                        LCDArrowState.Right,
                        LEDState.On,
                        ButtonBehaviourType.Override
                    );
                case SheetAction.ManualDispatch:
                    return new CommsRadioState(
                        title,
                        string.Format("Ignore sheet and\nconfigure single-leg\nA-to-B haul for {0}.", locoId),
                        "MANUAL A-TO-B",
                        LCDArrowState.Right,
                        LEDState.On,
                        ButtonBehaviourType.Override
                    );
                default:
                    return new CommsRadioState(
                        title,
                        "Return to Comms\nRadio scan mode.",
                        "BACK TO SCAN",
                        LCDArrowState.Left,
                        LEDState.Off,
                        ButtonBehaviourType.Override
                    );
            }
        }

        public override AStateBehaviour OnAction(CommsRadioUtility utility, InputAction action)
        {
            if (action == InputAction.Up)
            {
                if (_actions != null && _actions.Count > 1 && utility != null)
                {
                    utility.PlaySound(VanillaSoundCommsRadio.HoverOver, utility.SignalOrigin);
                }
                return new WorkerRadioActivateSheetState(_sheet, _fallbackLoco, _selectedIndex - 1, _errorText);
            }

            if (action == InputAction.Down)
            {
                if (_actions != null && _actions.Count > 1 && utility != null)
                {
                    utility.PlaySound(VanillaSoundCommsRadio.HoverOver, utility.SignalOrigin);
                }
                return new WorkerRadioActivateSheetState(_sheet, _fallbackLoco, _selectedIndex + 1, _errorText);
            }

            if (action == InputAction.Activate)
            {
                if (!string.IsNullOrEmpty(_errorText) || _actions == null || _actions.Count == 0)
                {
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                    return new WorkerRadioScanState();
                }

                SheetAction selected = _actions[_selectedIndex];
                if (selected == SheetAction.ManualDispatch)
                {
                    TrainCar targetLoco = (_sheet != null && _sheet.Data != null && _sheet.Data.LeadLocomotive != null)
                        ? _sheet.Data.LeadLocomotive
                        : _fallbackLoco;
                    if (targetLoco != null)
                    {
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                        return new WorkerRadioSelectStationState(targetLoco, 0);
                    }
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                    return new WorkerRadioScanState();
                }

                if (selected == SheetAction.ActivateSheet)
                {
                    if (_sheet == null || _sheet.Status != ItinerarySheetStatus.Draft || WorkerManager.Instance == null)
                    {
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Warning, utility.SignalOrigin);
                        return new WorkerRadioActivateSheetState(_sheet, _fallbackLoco, 0, "Sheet is no longer available.");
                    }

                    string msg;
                    if (WorkerManager.Instance.ActivateItinerarySheet(_sheet, out msg))
                    {
                        if (utility != null)
                        {
                            utility.PlaySound(VanillaSoundCommsRadio.MoneyRemoved, utility.SignalOrigin);
                            utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                        }
                        return new WorkerRadioScanState();
                    }

                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Warning, utility.SignalOrigin);
                    return new WorkerRadioActivateSheetState(_sheet, _fallbackLoco, 0,
                        !string.IsNullOrEmpty(msg) ? msg : "Could not dispatch itinerary.");
                }

                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                return new WorkerRadioScanState();
            }

            return this;
        }
    }

    /// <summary>
    /// Second configuration step: player scrolls to select the destination station.
    /// </summary>
    public class WorkerRadioSelectStationState : AStateBehaviour
    {
        private readonly TrainCar _loco;
        private readonly List<StationController> _stations;
        private readonly int _selectedIndex;

        public WorkerRadioSelectStationState(TrainCar loco, int initialIndex = 0)
            : this(loco, GetValidStations(), initialIndex)
        {
        }

        private WorkerRadioSelectStationState(TrainCar loco, List<StationController> stations, int selectedIndex)
            : base(BuildState(loco, stations, selectedIndex))
        {
            _loco = loco;
            _stations = stations;
            _selectedIndex = (stations != null && stations.Count > 0) ? Mathf.Clamp(selectedIndex, 0, stations.Count - 1) : 0;
        }

        private static List<StationController> GetValidStations()
        {
            var list = new List<StationController>();
            if (StationController.allStations != null)
            {
                // CRITICAL INVARIANT [FLT-11]: Gate all three military bases (MB, HMB, MFMB) behind Military1 license (See GRAVEYARD.md)
                bool hasMilitary1 = AITraffic.Core.TrafficScheduler.IsLicenseAcquired(DV.ThingTypes.JobLicenses.Military1);
                for (int i = 0; i < StationController.allStations.Count; i++)
                {
                    var s = StationController.allStations[i];
                    if (s != null && s.stationInfo != null && !string.IsNullOrEmpty(s.stationInfo.Name))
                    {
                        if (!hasMilitary1 && AITraffic.Core.TrafficScheduler.IsMilitaryYardId(s.stationInfo.YardID))
                            continue;
                        list.Add(s);
                    }
                }
                list.Sort((a, b) => string.Compare(a.stationInfo.Name, b.stationInfo.Name, StringComparison.OrdinalIgnoreCase));
            }
            return list;
        }

        private static CommsRadioState BuildState(TrainCar loco, List<StationController> stations, int index)
        {
            if (stations == null || stations.Count == 0)
            {
                return new CommsRadioState(
                    "DEST. STATION",
                    "No stations found!\nWorld not ready.",
                    "CANCEL",
                    LCDArrowState.Off,
                    LEDState.Off,
                    ButtonBehaviourType.Override
                );
            }

            int safeIndex = Mathf.Clamp(index, 0, stations.Count - 1);
            var station = stations[safeIndex];
            float distKm = (loco != null && station != null)
                ? Vector3.Distance(loco.transform.position, station.transform.position) / 1000f
                : 0f;

            return new CommsRadioState(
                "DEST. STATION",
                string.Format("<b>{0}</b>\nDist: ~{1:F1} km\n[{2}/{3}] (Scroll +/-)",
                    station.stationInfo.Name, distKm, safeIndex + 1, stations.Count),
                "SELECT STATION",
                LCDArrowState.Right,
                LEDState.On,
                ButtonBehaviourType.Override
            );
        }

        public override AStateBehaviour OnAction(CommsRadioUtility utility, InputAction action)
        {
            if (_loco == null)
            {
                return new WorkerRadioScanState();
            }

            if (action == InputAction.Up)
            {
                if (_stations != null && _stations.Count > 0)
                {
                    int nextIndex = (_selectedIndex + 1) % _stations.Count;
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Switch, utility.SignalOrigin);
                    return new WorkerRadioSelectStationState(_loco, _stations, nextIndex);
                }
                return this;
            }

            if (action == InputAction.Down)
            {
                if (_stations != null && _stations.Count > 0)
                {
                    int prevIndex = (_selectedIndex - 1 + _stations.Count) % _stations.Count;
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Switch, utility.SignalOrigin);
                    return new WorkerRadioSelectStationState(_loco, _stations, prevIndex);
                }
                return this;
            }

            if (action == InputAction.Activate)
            {
                if (_stations == null || _stations.Count == 0)
                {
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                    return new WorkerRadioScanState();
                }

                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                return new WorkerRadioSelectTrackState(_loco, _stations[_selectedIndex], 0);
            }

            if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
            return new WorkerRadioScanState();
        }
    }

    /// <summary>
    /// Third configuration step: player scrolls to select the arrival track (Auto Clear Siding vs Specific Track).
    /// </summary>
    public class WorkerRadioSelectTrackState : AStateBehaviour
    {
        private readonly TrainCar _loco;
        private readonly StationController _station;
        private readonly List<RailTrack> _trackOptions;
        private readonly int _selectedIndex;

        public WorkerRadioSelectTrackState(TrainCar loco, StationController station, int initialIndex = 0)
            : this(loco, station, GetTrackOptions(station), initialIndex)
        {
        }

        private WorkerRadioSelectTrackState(TrainCar loco, StationController station, List<RailTrack> trackOptions, int selectedIndex)
            : base(BuildState(station, trackOptions, selectedIndex))
        {
            _loco = loco;
            _station = station;
            _trackOptions = trackOptions;
            _selectedIndex = (trackOptions != null && trackOptions.Count > 0) ? Mathf.Clamp(selectedIndex, 0, trackOptions.Count - 1) : 0;
        }

        private static List<RailTrack> GetTrackOptions(StationController station)
        {
            var options = new List<RailTrack> { null }; // Index 0 = [Auto Clear Siding]
            if (station != null && station.AllStationTracks != null)
            {
                for (int i = 0; i < station.AllStationTracks.Count; i++)
                {
                    var t = station.AllStationTracks[i];
                    if (t != null && t.curve != null)
                    {
                        options.Add(t);
                    }
                }
            }
            return options;
        }

        private static CommsRadioState BuildState(StationController station, List<RailTrack> options, int index)
        {
            if (options == null || options.Count == 0)
            {
                return new CommsRadioState(
                    "ARRIVAL TRACK",
                    "No tracks found!",
                    "CANCEL",
                    LCDArrowState.Off,
                    LEDState.Off,
                    ButtonBehaviourType.Override
                );
            }

            int safeIndex = Mathf.Clamp(index, 0, options.Count - 1);
            string trackName = (safeIndex == 0 || options[safeIndex] == null)
                ? "[Auto Clear Siding]"
                : options[safeIndex].name;

            string stationName = (station != null && station.stationInfo != null) ? station.stationInfo.Name : "Yard";

            return new CommsRadioState(
                "ARRIVAL TRACK",
                string.Format("Station: {0}\nTrack: <b>{1}</b>\n[{2}/{3}] (Scroll +/-)",
                    stationName, trackName, safeIndex + 1, options.Count),
                "SELECT TRACK",
                LCDArrowState.Right,
                LEDState.On,
                ButtonBehaviourType.Override
            );
        }

        public override AStateBehaviour OnAction(CommsRadioUtility utility, InputAction action)
        {
            if (_loco == null || _station == null)
            {
                return new WorkerRadioScanState();
            }

            if (action == InputAction.Up)
            {
                int nextIndex = (_selectedIndex + 1) % _trackOptions.Count;
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Switch, utility.SignalOrigin);
                return new WorkerRadioSelectTrackState(_loco, _station, _trackOptions, nextIndex);
            }

            if (action == InputAction.Down)
            {
                int prevIndex = (_selectedIndex - 1 + _trackOptions.Count) % _trackOptions.Count;
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Switch, utility.SignalOrigin);
                return new WorkerRadioSelectTrackState(_loco, _station, _trackOptions, prevIndex);
            }

            if (action == InputAction.Activate)
            {
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                RailTrack chosenTrack = _trackOptions[_selectedIndex];
                return new WorkerRadioConfirmState(_loco, _station, chosenTrack);
            }

            if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
            return new WorkerRadioScanState();
        }
    }

    /// <summary>
    /// Final confirmation step: validates route, checks player wallet, calculates fee,
    /// and dispatches the AI worker upon trigger pull.
    /// </summary>
    public class WorkerRadioConfirmState : AStateBehaviour
    {
        private readonly TrainCar _loco;
        private readonly StationController _station;
        private readonly RailTrack _specificTrack;
        private readonly RailTrack _resolvedTrack;
        private readonly TurnaroundPlan _resolvedPlan;
        private readonly TurnaroundPlan _fallbackForwardPlan;
        private readonly float _totalMass;
        private readonly float _totalLength;
        private readonly RailTrack _originTrack;
        private readonly List<RailTrack> _autoCandidates;
        private readonly int _autoCandidateIndex;
        private readonly System.Threading.Tasks.Task<TurnaroundPlan> _pendingTurnaroundTask;
        private readonly bool _isValid;

        public WorkerRadioConfirmState(TrainCar loco, StationController station, RailTrack specificTrack)
            : this(loco, station, specificTrack, Evaluate(loco, station, specificTrack))
        {
        }

        private WorkerRadioConfirmState(TrainCar loco, StationController station, RailTrack specificTrack, EvaluationResult result)
            : base(result.State)
        {
            _loco = loco;
            _station = station;
            _specificTrack = specificTrack;
            _resolvedTrack = result.ResolvedTrack;
            _resolvedPlan = result.ResolvedPlan;
            _fallbackForwardPlan = result.FallbackForwardPlan;
            _totalMass = result.TotalMass;
            _totalLength = result.TotalLength;
            _originTrack = result.OriginTrack;
            _autoCandidates = result.AutoCandidates;
            _autoCandidateIndex = result.AutoCandidateIndex;
            _pendingTurnaroundTask = result.PendingTurnaroundTask;
            _isValid = result.IsValid;
        }

        private struct EvaluationResult
        {
            public bool IsValid;
            public RailTrack ResolvedTrack;
            public TurnaroundPlan ResolvedPlan;
            public TurnaroundPlan FallbackForwardPlan;
            public float TotalMass;
            public float TotalLength;
            public RailTrack OriginTrack;
            public List<RailTrack> AutoCandidates;
            public int AutoCandidateIndex;
            public System.Threading.Tasks.Task<TurnaroundPlan> PendingTurnaroundTask;
            public CommsRadioState State;
        }

        private static CommsRadioState BuildPlanningCommsState(TrainCar loco, StationController station, RailTrack destTrack, int candNum, int candTotal)
        {
            string stName = (station != null && station.stationInfo != null) ? station.stationInfo.Name : "Dest";
            string candSuffix = (candTotal > 1) ? string.Format(" ({0}/{1})", candNum, candTotal) : string.Empty;
            return new CommsRadioState(
                "PLANNING ROUTE...",
                string.Format("<b>{0} -> {1}</b>\nTrack: {2}\nChecking turnaround{3}...\n[Scroll: Cancel/Back]",
                    ModCompatManager.GetCarId(loco), stName, destTrack != null ? destTrack.name : "?", candSuffix),
                "WAIT...",
                LCDArrowState.Off,
                LEDState.On,
                ButtonBehaviourType.Override
            );
        }

        private static EvaluationResult BuildReadyOrErrorResult(TrainCar loco, StationController station, RailTrack destTrack, TurnaroundPlan plan, float totalMass)
        {
            var res = new EvaluationResult { ResolvedTrack = destTrack, ResolvedPlan = plan, TotalMass = totalMass };
            RailPath routePath = (plan != null) ? plan.EffectiveDeparturePath : null;
            if (routePath == null || !routePath.IsValid || routePath.Tracks == null || routePath.Tracks.Count < 2)
            {
                res.IsValid = false;
                res.State = CreateErrorState("No route or turnaround!\nLoop/shove tracks may\nbe occupied or blocked.");
                return res;
            }

            float routeDist = routePath.TotalDistance;
            double fee = WorkerManager.Instance.CalculateDispatchFee(routeDist, totalMass);
            double playerMoney = Inventory.Instance != null ? Inventory.Instance.PlayerMoney : 0.0;

            if (playerMoney < fee)
            {
                res.IsValid = false;
                res.State = CreateErrorState(string.Format("Funds: ${0:N0}\nCost: ${1:N0}", playerMoney, fee));
                return res;
            }

            res.IsValid = true;
            string stationName = station.stationInfo != null ? station.stationInfo.Name : "Dest";
            string previewTag = WorkerManager.GetTurnaroundPreviewLabel(plan);
            string maneuverLine = !string.IsNullOrEmpty(previewTag) ? string.Format("\nPlan: {0}", previewTag) : string.Empty;
            res.State = new CommsRadioState(
                "DISPATCH WORKER?",
                string.Format("<b>{0} -> {1}</b>\nTrack: {2}{3}\nFee: ${4:N0} ({5:F1}km)\n[Scroll: Cancel/Back]",
                    ModCompatManager.GetCarId(loco), stationName, destTrack.name, maneuverLine, fee, routeDist / 1000f),
                "CONFIRM & PAY",
                LCDArrowState.Right,
                LEDState.On,
                ButtonBehaviourType.Override
            );
            return res;
        }

        private static EvaluationResult Evaluate(TrainCar loco, StationController station, RailTrack specificTrack)
        {
            var res = new EvaluationResult();

            if (loco == null)
            {
                res.IsValid = false;
                res.State = CreateErrorState("Locomotive is missing!");
                return res;
            }

            if (station == null)
            {
                res.IsValid = false;
                res.State = CreateErrorState("Destination station missing!");
                return res;
            }

            RailTrack originTrack = WorkerManager.Instance.GetCurrentTrack(loco);
            if (originTrack == null)
            {
                res.IsValid = false;
                res.State = CreateErrorState("Locomotive not on a track!");
                return res;
            }

            List<TrainCar> consist;
            float totalLen, totalMass;
            WorkerManager.Instance.GetConsistMetrics(loco, out consist, out totalLen, out totalMass);
            res.TotalMass = totalMass;
            res.TotalLength = totalLen;
            res.OriginTrack = originTrack;

            if (specificTrack != null && TrafficScheduler.IsTrackOccupied(specificTrack))
            {
                res.IsValid = false;
                res.State = CreateErrorState(string.Format("Track '{0}' is\ncurrently occupied!", specificTrack.name));
                return res;
            }

            // CRITICAL INVARIANT [WRK-02, WRK-13]: Fast forward/spur pass first (zero sync turnaround freeze);
            // if direct succeeds and a shorter RunAround / ReverseShove / LightEngineFlip is possible, OR if direct/spur fails,
            // dispatch non-blocking async turnaround search across Pass-1 + Pass-2 [WRK-05] candidates and poll in OnUpdate.
            TurnaroundPlan plan = null;
            RailTrack destTrack = specificTrack;
            if (destTrack == null)
            {
                destTrack = WorkerManager.Instance.SelectBestArrivalTrack(station, totalLen, originTrack, loco, out plan, allowSyncTurnaroundFallback: false);
            }

            if (destTrack != null && destTrack == originTrack)
            {
                res.IsValid = false;
                res.State = CreateErrorState("Already at destination track!");
                return res;
            }

            var pathOptions = new PathfinderOptions
            {
                Requester = loco,
                RequesterTrainset = loco.trainset,
                ConsistLength = Mathf.Max(12f, totalLen),
                PreferSpeedOverDistance = true,
                AvoidOccupiedTracks = true,
                StrictlyAvoidOccupied = true,
                PreventPlayerOvertake = false,
                MaxSearchDistance = 5000000f
            };

            if (destTrack != null && plan != null)
            {
                if (plan.Kind == TurnaroundKind.None && plan.DirectPath != null
                    && WorkerManager.Instance.CanAttemptShorterTurnaround(loco, originTrack, plan.DirectPath))
                {
                    res.IsValid = false;
                    res.ResolvedTrack = destTrack;
                    res.FallbackForwardPlan = plan;
                    res.PendingTurnaroundTask = WorkerManager.Instance.BeginAsyncWorkerTurnaroundSearch(
                        loco, originTrack, destTrack, pathOptions, allowOriginRunAround: true, existingForwardPath: plan.DirectPath);
                    res.State = BuildPlanningCommsState(loco, station, destTrack, 1, 1);
                    return res;
                }
                return BuildReadyOrErrorResult(loco, station, destTrack, plan, totalMass);
            }

            if (destTrack != null)
            {
                var pathfinder = new Pathfinder(RailGraph.Instance);
                if (WorkerManager.Instance.FindWorkerRouteWithTurnaround(pathfinder, originTrack, destTrack, loco, pathOptions, out plan, allowFullTurnaroundSearch: false)
                    && plan != null && plan.EffectiveDeparturePath != null && plan.EffectiveDeparturePath.IsValid)
                {
                    if (plan.Kind == TurnaroundKind.None && plan.DirectPath != null
                        && WorkerManager.Instance.CanAttemptShorterTurnaround(loco, originTrack, plan.DirectPath))
                    {
                        res.IsValid = false;
                        res.ResolvedTrack = destTrack;
                        res.FallbackForwardPlan = plan;
                        res.PendingTurnaroundTask = WorkerManager.Instance.BeginAsyncWorkerTurnaroundSearch(
                            loco, originTrack, destTrack, pathOptions, allowOriginRunAround: true, existingForwardPath: plan.DirectPath);
                        res.State = BuildPlanningCommsState(loco, station, destTrack, 1, 1);
                        return res;
                    }
                    return BuildReadyOrErrorResult(loco, station, destTrack, plan, totalMass);
                }
            }
            else
            {
                // Auto-track fast pass found no direct/spur track: collect up to 3 unoccupied [WRK-05] candidates (Pass-1 >= totalLen+25m first, then Pass-2 >= 25m)
                var autoCands = new List<RailTrack>(3);
                var pass1 = new List<RailTrack>();
                WorkerManager.CollectWorkerArrivalCandidates(station, totalLen, originTrack, pass1);
                for (int i = 0; i < pass1.Count && autoCands.Count < 3; i++)
                {
                    if (pass1[i] != null && pass1[i] != originTrack && !TrafficScheduler.IsTrackOccupied(pass1[i]) && !autoCands.Contains(pass1[i]))
                    {
                        autoCands.Add(pass1[i]);
                    }
                }
                if (autoCands.Count < 3)
                {
                    var pass2 = new List<RailTrack>();
                    WorkerManager.CollectWorkerArrivalCandidates(station, 0f, originTrack, pass2);
                    for (int i = 0; i < pass2.Count && autoCands.Count < 3; i++)
                    {
                        if (pass2[i] != null && pass2[i] != originTrack && !TrafficScheduler.IsTrackOccupied(pass2[i]) && !autoCands.Contains(pass2[i]))
                        {
                            autoCands.Add(pass2[i]);
                        }
                    }
                }
                if (autoCands.Count > 0)
                {
                    res.AutoCandidates = autoCands;
                    res.AutoCandidateIndex = 0;
                    destTrack = autoCands[0];
                }
            }

            if (destTrack == null)
            {
                res.IsValid = false;
                res.State = CreateErrorState(string.Format("No clear track found\n(need len >= {0:F0}m)", totalLen + 25f));
                return res;
            }

            res.IsValid = false;
            res.ResolvedTrack = destTrack;
            res.PendingTurnaroundTask = WorkerManager.Instance.BeginAsyncWorkerTurnaroundSearch(loco, originTrack, destTrack, pathOptions, true);
            int totalCands = (res.AutoCandidates != null) ? res.AutoCandidates.Count : 1;
            res.State = BuildPlanningCommsState(loco, station, destTrack, 1, totalCands);
            return res;
        }

        private static CommsRadioState CreateErrorState(string message)
        {
            return new CommsRadioState(
                "CANNOT DISPATCH",
                string.Format("{0}\n\n[Trigger: Return to scan]", message),
                "RETURN",
                LCDArrowState.Off,
                LEDState.Off,
                ButtonBehaviourType.Override
            );
        }

        public override AStateBehaviour OnUpdate(CommsRadioUtility utility)
        {
            if (_pendingTurnaroundTask != null && _pendingTurnaroundTask.IsCompleted)
            {
                TurnaroundPlan asyncPlan = (_pendingTurnaroundTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                    ? _pendingTurnaroundTask.Result
                    : null;
                if (asyncPlan == null && _fallbackForwardPlan != null)
                {
                    asyncPlan = _fallbackForwardPlan;
                }
                if (asyncPlan != null && asyncPlan.Kind == TurnaroundKind.RunAround && asyncPlan.RunAround != null && _loco != null && WorkerManager.Instance != null)
                {
                    List<TrainCar> liveConsist;
                    float liveLen, liveMass;
                    WorkerManager.Instance.GetConsistMetrics(_loco, out liveConsist, out liveLen, out liveMass);
                    if (!AIEngineer.AreConsistBogiesClearOfRunAroundSwitches(liveConsist, asyncPlan.RunAround))
                    {
                        RailTrack liveOrigin = WorkerManager.Instance.GetCurrentTrack(_loco) ?? _originTrack;
                        if (liveOrigin != null && _resolvedTrack != null && _resolvedTrack != liveOrigin)
                        {
                            var retryOpts = new PathfinderOptions
                            {
                                Requester = _loco,
                                RequesterTrainset = _loco.trainset,
                                ConsistLength = Mathf.Max(12f, liveLen),
                                PreferSpeedOverDistance = true,
                                AvoidOccupiedTracks = true,
                                StrictlyAvoidOccupied = true,
                                PreventPlayerOvertake = false,
                                MaxSearchDistance = 5000000f
                            };
                            int totalCands = (_autoCandidates != null && _autoCandidates.Count > 0) ? _autoCandidates.Count : 1;
                            int candNum = (_autoCandidates != null && _autoCandidates.Count > 0) ? (_autoCandidateIndex + 1) : 1;
                            var retryRes = new EvaluationResult
                            {
                                IsValid = false,
                                ResolvedTrack = _resolvedTrack,
                                FallbackForwardPlan = _fallbackForwardPlan,
                                TotalMass = liveMass,
                                TotalLength = liveLen,
                                OriginTrack = liveOrigin,
                                AutoCandidates = _autoCandidates,
                                AutoCandidateIndex = _autoCandidateIndex,
                                PendingTurnaroundTask = WorkerManager.Instance.BeginAsyncWorkerTurnaroundSearch(
                                    _loco,
                                    liveOrigin,
                                    _resolvedTrack,
                                    retryOpts,
                                    allowOriginRunAround: false,
                                    existingForwardPath: _fallbackForwardPlan != null ? _fallbackForwardPlan.DirectPath : null),
                                State = BuildPlanningCommsState(_loco, _station, _resolvedTrack, candNum, totalCands)
                            };
                            return new WorkerRadioConfirmState(_loco, _station, _specificTrack, retryRes);
                        }
                        asyncPlan = _fallbackForwardPlan;
                    }
                }
                RailPath effPath = (asyncPlan != null) ? asyncPlan.EffectiveDeparturePath : null;
                bool hasValidDestShove = (asyncPlan == null || asyncPlan.DestinationReverseShove == null || Pathfinder.IsPathContiguous(asyncPlan.DestinationReverseShove.ShovePath));
                bool hasValidPlan = (asyncPlan != null && effPath != null && effPath.IsValid && effPath.Tracks != null && effPath.Tracks.Count >= 2 && hasValidDestShove);
                if (!hasValidPlan && _specificTrack == null && _autoCandidates != null && _loco != null && _station != null)
                {
                    RailTrack liveOrigin = WorkerManager.Instance.GetCurrentTrack(_loco) ?? _originTrack;
                    int nextCandIdx = _autoCandidateIndex + 1;
                    while (nextCandIdx < _autoCandidates.Count)
                    {
                        RailTrack nextTrack = _autoCandidates[nextCandIdx];
                        if (nextTrack != null && liveOrigin != null && nextTrack != liveOrigin && !TrafficScheduler.IsTrackOccupied(nextTrack))
                        {
                            var nextOpts = new PathfinderOptions
                            {
                                Requester = _loco,
                                RequesterTrainset = _loco.trainset,
                                ConsistLength = Mathf.Max(12f, _totalLength),
                                PreferSpeedOverDistance = true,
                                AvoidOccupiedTracks = true,
                                StrictlyAvoidOccupied = true,
                                PreventPlayerOvertake = false,
                                MaxSearchDistance = 5000000f
                            };
                            var nextRes = new EvaluationResult
                            {
                                IsValid = false,
                                ResolvedTrack = nextTrack,
                                TotalMass = _totalMass,
                                TotalLength = _totalLength,
                                OriginTrack = liveOrigin,
                                AutoCandidates = _autoCandidates,
                                AutoCandidateIndex = nextCandIdx,
                                PendingTurnaroundTask = WorkerManager.Instance.BeginAsyncWorkerTurnaroundSearch(_loco, liveOrigin, nextTrack, nextOpts, true),
                                State = BuildPlanningCommsState(_loco, _station, nextTrack, nextCandIdx + 1, _autoCandidates.Count)
                            };
                            return new WorkerRadioConfirmState(_loco, _station, _specificTrack, nextRes);
                        }
                        nextCandIdx++;
                    }
                }
                var finalRes = BuildReadyOrErrorResult(_loco, _station, _resolvedTrack, asyncPlan, _totalMass);
                return new WorkerRadioConfirmState(_loco, _station, _specificTrack, finalRes);
            }
            return this;
        }

        public override AStateBehaviour OnAction(CommsRadioUtility utility, InputAction action)
        {
            if (action == InputAction.Up || action == InputAction.Down)
            {
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                return new WorkerRadioSelectStationState(_loco, 0);
            }

            if (action == InputAction.Activate)
            {
                if (_pendingTurnaroundTask != null)
                {
                    return this;
                }
                if (!_isValid)
                {
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Warning, utility.SignalOrigin);
                    return new WorkerRadioScanState();
                }

                string dispatchStatus;
                // CRITICAL INVARIANT [WRK-10, WRK-13]: Preserve [AUTO] provenance by passing specificDestTrack: _specificTrack
                // and supplying _resolvedTrack via precomputedAutoTrack when _specificTrack == null.
                bool success = WorkerManager.Instance.DispatchWorkerForHaul(
                    _loco,
                    _station,
                    _specificTrack,
                    out dispatchStatus,
                    _resolvedPlan,
                    _specificTrack == null ? _resolvedTrack : null);
                if (success)
                {
                    if (utility != null)
                    {
                        utility.PlaySound(VanillaSoundCommsRadio.MoneyRemoved, utility.SignalOrigin);
                        utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                    }
                }
                else
                {
                    if (utility != null)
                    {
                        utility.PlaySound(VanillaSoundCommsRadio.Warning, utility.SignalOrigin);
                    }
                }

                return new WorkerRadioScanState();
            }

            return this;
        }
    }

    /// <summary>
    /// Valley-wide carousel of all active AI Worker trains plus a [+ Scan / New Haul] return entry.
    /// </summary>
    public class WorkerRadioActiveListState : AStateBehaviour
    {
        private readonly int _selectedIndex;
        private readonly int _totalEntries;
        private readonly HaulTask _selectedTask;
        private float _refreshTimer;

        public WorkerRadioActiveListState(int selectedIndex)
            : this(selectedIndex, (WorkerManager.Instance != null && WorkerManager.Instance.ActiveTasks != null)
                ? WorkerManager.Instance.ActiveTasks
                : new List<HaulTask>())
        {
        }

        private WorkerRadioActiveListState(int rawIndex, List<HaulTask> tasks)
            : this(tasks, tasks.Count + 1, ((rawIndex % (tasks.Count + 1) + (tasks.Count + 1)) % (tasks.Count + 1)))
        {
        }

        private WorkerRadioActiveListState(List<HaulTask> tasks, int totalEntries, int normalizedIndex)
            : base(BuildState(tasks, totalEntries, normalizedIndex))
        {
            _selectedIndex = normalizedIndex;
            _totalEntries = totalEntries;
            _selectedTask = (normalizedIndex < tasks.Count) ? tasks[normalizedIndex] : null;
            _refreshTimer = 0.5f;
        }

        private static CommsRadioState BuildState(List<HaulTask> tasks, int totalEntries, int idx)
        {
            if (idx == tasks.Count || tasks.Count == 0)
            {
                return new CommsRadioState(
                    string.Format("ACTIVE FLEET ({0})", tasks.Count),
                    "[+ Scan / New Haul]\nReturn to laser scan\nto dispatch a worker\nor inspect cars.",
                    "SCAN MODE",
                    LCDArrowState.Right,
                    LEDState.Off,
                    ButtonBehaviourType.Override
                );
            }

            HaulTask selectedTask = tasks[idx];
            string locoId = (selectedTask != null && selectedTask.LeadLocomotive != null)
                ? ModCompatManager.GetCarId(selectedTask.LeadLocomotive)
                : "Consist";
            string origName = (selectedTask != null && selectedTask.OriginStation != null && selectedTask.OriginStation.stationInfo != null)
                ? selectedTask.OriginStation.stationInfo.YardID
                : "ORG";
            string destName = (selectedTask != null && selectedTask.DestinationStation != null && selectedTask.DestinationStation.stationInfo != null)
                ? selectedTask.DestinationStation.stationInfo.YardID
                : "DST";
            string stateTag = "RUN";
            if (selectedTask != null)
            {
                if (selectedTask.HasPendingBlockedAlert) stateTag = "ALERT!";
                else if (selectedTask.Engineer != null && selectedTask.Engineer.State == EngineState.CoPilotStandby) stateTag = "CO-PILOT";
                else if (selectedTask.Engineer != null && selectedTask.Engineer.IsEmergencyStopped) stateTag = "E-STOP";
                else if (selectedTask.Engineer != null && selectedTask.Engineer.IsRunAroundActive) stateTag = "RUN-AROUND";
                else if (selectedTask.Engineer != null && (selectedTask.Engineer.IsReverseShoveActive || selectedTask.Engineer.IsDestinationShoveActive)) stateTag = "SHOVING";
                // CRITICAL INVARIANT [WRK-14]: Surface live SET-OUT state in the valley-wide active fleet carousel
                else if (selectedTask.Engineer != null && selectedTask.Engineer.IsSetOutActive) stateTag = "SET-OUT";
                else if (selectedTask.Engineer != null && selectedTask.Engineer.IsHoldingAtLoop) stateTag = "HOLD-LOOP";
                else if (selectedTask.Engineer != null && selectedTask.Engineer.IsWorkerApproachStaging) stateTag = "STAGING";
                else if (selectedTask.IsManualWaypointHold) stateTag = "HOLD-WPT";
                else if (selectedTask.Status == HaulTaskStatus.WaypointDwell) stateTag = "DWELL";
                else if (selectedTask.CurrentSpeedKmh < 0.5f) stateTag = "WAIT";
            }

            float speed = selectedTask != null ? selectedTask.CurrentSpeedKmh : 0f;
            float remKm = selectedTask != null ? (selectedTask.RemainingDistance / 1000f) : 0f;
            string legBadge = (selectedTask != null && selectedTask.IsMultiLeg)
                ? string.Format(" [L{0}/{1}]", selectedTask.CurrentLegIndex + 1, selectedTask.Legs.Count)
                : string.Empty;

            return new CommsRadioState(
                string.Format("TRAIN {0}/{1} [{2}]", idx + 1, tasks.Count, stateTag),
                string.Format("{0}: {1} -> {2}{3}\nSpd: {4:F0} km/h | Rem: {5:F1} km\n{6}",
                    locoId, origName, destName, legBadge, speed, remKm,
                    selectedTask != null ? selectedTask.StatusMessage : ""),
                selectedTask != null && selectedTask.HasPendingBlockedAlert ? "RESOLVE ALERT" : "INSPECT / CMD",
                LCDArrowState.Right,
                LEDState.On,
                ButtonBehaviourType.Override
            );
        }

        public override AStateBehaviour OnUpdate(CommsRadioUtility utility)
        {
            _refreshTimer -= Time.deltaTime;
            if (_refreshTimer <= 0f)
            {
                return new WorkerRadioActiveListState(_selectedIndex);
            }
            return this;
        }

        public override AStateBehaviour OnAction(CommsRadioUtility utility, InputAction action)
        {
            if (action == InputAction.Up)
            {
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.HoverOver, utility.SignalOrigin);
                return new WorkerRadioActiveListState(_selectedIndex - 1);
            }
            if (action == InputAction.Down)
            {
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.HoverOver, utility.SignalOrigin);
                return new WorkerRadioActiveListState(_selectedIndex + 1);
            }
            if (action == InputAction.Activate)
            {
                if (_selectedTask == null || _selectedTask.LeadLocomotive == null)
                {
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                    return new WorkerRadioScanState();
                }
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                if (_selectedTask.HasPendingBlockedAlert)
                {
                    return new WorkerRadioBlockedMenuState(_selectedTask, 0, _selectedIndex);
                }
                return new WorkerRadioTrainDetailState(_selectedTask, _selectedIndex);
            }
            return this;
        }
    }

    /// <summary>
    /// Live telemetry view for a selected active worker train (loco ID, car count, current track,
    /// speed, remaining distance, governing signal aspect, and current driver state).
    /// </summary>
    public class WorkerRadioTrainDetailState : AStateBehaviour
    {
        private readonly HaulTask _task;
        private readonly int _returnListIndex;
        private float _refreshTimer;

        public WorkerRadioTrainDetailState(HaulTask task, int returnListIndex)
            : base(BuildState(task))
        {
            _task = task;
            _returnListIndex = returnListIndex;
            _refreshTimer = 0.5f;
        }

        private static CommsRadioState BuildState(HaulTask task)
        {
            if (task == null || task.LeadLocomotive == null)
            {
                return new CommsRadioState(
                    "AI WORKER",
                    "Task ended or train\nno longer active.",
                    "BACK",
                    LCDArrowState.Off,
                    LEDState.Off,
                    ButtonBehaviourType.Override
                );
            }

            string locoId = ModCompatManager.GetCarId(task.LeadLocomotive);
            int carCount = task.Consist != null ? task.Consist.Count : 1;
            string destName = (task.DestinationStation != null && task.DestinationStation.stationInfo != null)
                ? task.DestinationStation.stationInfo.YardID
                : "DST";
            string trackName = (task.Engineer != null && task.Engineer.CurrentTrack != null)
                ? task.Engineer.CurrentTrack.name
                : "Unknown";
            if (trackName.Length > 16) trackName = trackName.Substring(0, 16);

            string sigInfo = "Clear";
            if (task.Engineer != null)
            {
                var sig = task.Engineer.GoverningSignal ?? task.Engineer.ApproachingSignal;
                if (sig != null)
                {
                    sigInfo = SignalRegistry.GetAspectDisplayName(sig);
                }
            }

            string stateInfo = task.Engineer != null ? task.Engineer.State.ToString() : task.Status.ToString();
            if (task.Engineer != null && task.Engineer.IsSetOutActive) stateInfo = task.Engineer.SetOutStatusText;
            else if (task.HasPendingBlockedAlert) stateInfo = "BLOCKED >30s";
            else if (task.Engineer != null && task.Engineer.State == EngineState.CoPilotStandby) stateInfo = "CO-PILOT STANDBY";
            else if (task.Engineer != null && task.Engineer.IsEmergencyStopped) stateInfo = "E-STOP (MAX BRK)";
            else if (task.Engineer != null && task.Engineer.IsTurnaroundActive) stateInfo = task.Engineer.TurnaroundStatusText;
            else if (task.Engineer != null && task.Engineer.IsHoldingAtLoop) stateInfo = "HOLD AT LOOP";
            else if (task.Engineer != null && task.Engineer.IsWorkerApproachStaging) stateInfo = "STAGING (TRACK OCCUPIED)";
            else if (task.IsManualWaypointHold) stateInfo = "HOLD AT WAYPOINT";

            int dropCount = task.CurrentLegSetOutCount;
            string detailTitle = task.IsMultiLeg
                ? string.Format("{0} ({1}c) L{2}/{3}->{4}", locoId, carCount, task.CurrentLegIndex + 1, task.Legs.Count, destName)
                : string.Format("{0} ({1}c) -> {2}", locoId, carCount, destName);
            string dropSuffix = (dropCount > 0) ? string.Format(" | Drop:{0}c", dropCount) : string.Empty;

            return new CommsRadioState(
                detailTitle,
                string.Format("Trk: {0}{1}\n{2:F0} km/h | {3:F1}km | Sig:{4}\nState: {5}",
                    trackName, dropSuffix, task.CurrentSpeedKmh, task.RemainingDistance / 1000f, sigInfo, stateInfo),
                "COMMANDS",
                LCDArrowState.Right,
                LEDState.On,
                ButtonBehaviourType.Override
            );
        }

        public override AStateBehaviour OnUpdate(CommsRadioUtility utility)
        {
            if (_task == null || _task.LeadLocomotive == null || (WorkerManager.Instance != null && !WorkerManager.Instance.ActiveTasks.Contains(_task)))
            {
                return new WorkerRadioActiveListState(0);
            }
            _refreshTimer -= Time.deltaTime;
            if (_refreshTimer <= 0f)
            {
                return new WorkerRadioTrainDetailState(_task, _returnListIndex);
            }
            return this;
        }

        public override AStateBehaviour OnAction(CommsRadioUtility utility, InputAction action)
        {
            if (action == InputAction.Up || action == InputAction.Down)
            {
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                return new WorkerRadioActiveListState(_returnListIndex);
            }
            if (action == InputAction.Activate)
            {
                if (_task == null || _task.LeadLocomotive == null)
                {
                    return new WorkerRadioActiveListState(0);
                }
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                if (_task.HasPendingBlockedAlert)
                {
                    return new WorkerRadioBlockedMenuState(_task, 0, _returnListIndex);
                }
                return new WorkerRadioInFlightCommandsState(_task, 0, _returnListIndex);
            }
            return this;
        }
    }

    /// <summary>
    /// Remote command menu for an active worker train:
    /// Resume Run, Hold at Next Loop, Emergency Stop, Blocked Menu (if blocked), Cancel Task, Back.
    /// </summary>
    public class WorkerRadioInFlightCommandsState : AStateBehaviour
    {
        private enum CommandOption
        {
            ResumeRun,
            ChangeDestTrack,
            HoldAtNextLoop,
            EmergencyStop,
            BlockedMenu,
            CancelTask,
            Back
        }

        private readonly HaulTask _task;
        private readonly int _selectedIndex;
        private readonly int _returnListIndex;
        private readonly List<CommandOption> _options;

        public WorkerRadioInFlightCommandsState(HaulTask task, int selectedIndex, int returnListIndex)
            : this(task, selectedIndex, returnListIndex, GetCommandOptions(task))
        {
        }

        private WorkerRadioInFlightCommandsState(HaulTask task, int rawIndex, int returnListIndex, List<CommandOption> options)
            : this(task, (options.Count > 0) ? ((rawIndex % options.Count + options.Count) % options.Count) : 0, returnListIndex, options, true)
        {
        }

        private WorkerRadioInFlightCommandsState(HaulTask task, int selectedIndex, int returnListIndex, List<CommandOption> options, bool dummy)
            : base(BuildState(task, selectedIndex, options))
        {
            _task = task;
            _selectedIndex = selectedIndex;
            _returnListIndex = returnListIndex;
            _options = options;
        }

        private static List<CommandOption> GetCommandOptions(HaulTask task)
        {
            var options = new List<CommandOption>();
            if (task == null || task.LeadLocomotive == null)
            {
                options.Add(CommandOption.Back);
                return options;
            }

            bool isCoPilotStandby = task.Engineer != null && task.Engineer.State == EngineState.CoPilotStandby;
            bool isSetOutActive = task.Engineer != null && task.Engineer.IsSetOutActive;
            bool needsResume = isCoPilotStandby
                || task.Status == HaulTaskStatus.WaypointDwell
                || (task.Engineer != null && (task.Engineer.IsEmergencyStopped || task.Engineer.IsHoldingAtLoop || task.Engineer.HoldAtNextLoopRequested));

            if (needsResume)
            {
                options.Add(CommandOption.ResumeRun);
            }
            if (task.HasPendingBlockedAlert)
            {
                options.Add(CommandOption.BlockedMenu);
            }
            ItineraryLeg unusedLeg;
            bool unusedIsNext;
            if (WorkerManager.Instance != null && WorkerManager.Instance.CanChangeDestinationTrack(task, out unusedLeg, out unusedIsNext))
            {
                options.Add(CommandOption.ChangeDestTrack);
            }
            if (!isSetOutActive)
            {
                options.Add(CommandOption.HoldAtNextLoop);
            }
            options.Add(CommandOption.EmergencyStop);
            if (!needsResume)
            {
                options.Add(CommandOption.ResumeRun);
            }
            options.Add(CommandOption.CancelTask);
            options.Add(CommandOption.Back);
            return options;
        }

        private static CommsRadioState BuildState(HaulTask task, int idx, List<CommandOption> options)
        {
            if (task == null || task.LeadLocomotive == null || options == null || options.Count == 0)
            {
                return new CommsRadioState("COMMANDS", "Train no longer active.", "BACK", LCDArrowState.Off, LEDState.Off, ButtonBehaviourType.Override);
            }

            CommandOption cmd = options[idx];
            string locoId = ModCompatManager.GetCarId(task.LeadLocomotive);

            string title = string.Format("CMD: {0} ({1}/{2})", locoId, idx + 1, options.Count);
            string body;
            string actionLabel;

            switch (cmd)
            {
                case CommandOption.ResumeRun:
                    if (task.Engineer != null && task.Engineer.State == EngineState.CoPilotStandby)
                    {
                        body = "Resume AI Driving:\nSmoothly blend cab levers\nover 2.0s and return\ncontrol to AI Co-Pilot.";
                        actionLabel = "RESUME AI DRIVING";
                    }
                    else
                    {
                        body = "Resume Run:\nRestart engine (if off),\nrelease brakes & proceed\nto destination.";
                        actionLabel = "RESUME RUN";
                    }
                    break;
                case CommandOption.ChangeDestTrack:
                    ItineraryLeg targetLeg;
                    bool isNextLeg;
                    string stName = "Destination";
                    string curTrk = "Auto";
                    if (WorkerManager.Instance != null && WorkerManager.Instance.CanChangeDestinationTrack(task, out targetLeg, out isNextLeg) && targetLeg != null)
                    {
                        if (targetLeg.DestinationStation != null && targetLeg.DestinationStation.stationInfo != null)
                        {
                            stName = targetLeg.DestinationStation.stationInfo.YardID;
                        }
                        curTrk = targetLeg.IsAutoSelectedTrack
                            ? (targetLeg.DestinationTrack != null ? targetLeg.DestinationTrack.name + " (Auto)" : "Auto")
                            : (targetLeg.DestinationTrack != null ? targetLeg.DestinationTrack.name : "Auto");
                        body = string.Format("Change Dest. Track:\n{0} {1} Track\nCurr: {2}",
                            isNextLeg ? "Next Leg" : "Active", stName, curTrk);
                    }
                    else
                    {
                        body = "Change Dest. Track:\nSelect an alternate clear\nYard Track en route.";
                    }
                    actionLabel = "CHANGE TRACK";
                    break;
                case CommandOption.HoldAtNextLoop:
                    body = "Hold at Next Loop:\nPull clear into the next\nPassing Loop on route\nand hold.";
                    actionLabel = "HOLD AT LOOP";
                    break;
                case CommandOption.EmergencyStop:
                    body = "Emergency Stop:\nApply full brakes and\nhold ALL brakes at MAX\nuntil Resumed.";
                    actionLabel = "E-STOP";
                    break;
                case CommandOption.BlockedMenu:
                    body = "Blocked-Track Orders:\nReview pre-calculated\nbypass, Yield Reverse,\nor wait timers.";
                    actionLabel = "BLOCKED MENU";
                    break;
                case CommandOption.CancelTask:
                    double refund = WorkerManager.Instance != null ? WorkerManager.Instance.CalculateCancellationRefund(task) : 0.0;
                    body = string.Format("Cancel Task:\nDismiss AI worker and\nreturn manual control.\nEst. Refund: ${0:F0}", refund);
                    actionLabel = "CANCEL TASK";
                    break;
                default:
                    body = "Return to train\ntelemetry overview.";
                    actionLabel = "BACK";
                    break;
            }

            return new CommsRadioState(title, body, actionLabel, LCDArrowState.Right, LEDState.On, ButtonBehaviourType.Override);
        }

        public override AStateBehaviour OnAction(CommsRadioUtility utility, InputAction action)
        {
            if (action == InputAction.Up)
            {
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.HoverOver, utility.SignalOrigin);
                return new WorkerRadioInFlightCommandsState(_task, _selectedIndex - 1, _returnListIndex);
            }
            if (action == InputAction.Down)
            {
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.HoverOver, utility.SignalOrigin);
                return new WorkerRadioInFlightCommandsState(_task, _selectedIndex + 1, _returnListIndex);
            }
            if (action == InputAction.Activate)
            {
                if (_task == null || _task.LeadLocomotive == null || _options == null || _options.Count == 0)
                {
                    return new WorkerRadioActiveListState(0);
                }
                CommandOption selected = _options[_selectedIndex];
                switch (selected)
                {
                    case CommandOption.ResumeRun:
                        WorkerManager.Instance.ResumeWorkerTask(_task);
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                        return new WorkerRadioTrainDetailState(_task, _returnListIndex);
                    case CommandOption.ChangeDestTrack:
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                        return new WorkerRadioChangeDestTrackState(_task, _returnListIndex);
                    case CommandOption.HoldAtNextLoop:
                        WorkerManager.Instance.RequestHoldAtNextLoop(_task);
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                        return new WorkerRadioTrainDetailState(_task, _returnListIndex);
                    case CommandOption.EmergencyStop:
                        WorkerManager.Instance.EmergencyStopWorkerTask(_task);
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Warning, utility.SignalOrigin);
                        return new WorkerRadioTrainDetailState(_task, _returnListIndex);
                    case CommandOption.BlockedMenu:
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                        return new WorkerRadioBlockedMenuState(_task, 0, _returnListIndex);
                    case CommandOption.CancelTask:
                        WorkerManager.Instance.CancelTask(_task);
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                        return new WorkerRadioActiveListState(0);
                    default:
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                        return new WorkerRadioTrainDetailState(_task, _returnListIndex);
                }
            }
            return this;
        }
    }

    /// <summary>
    /// Goal 4 in-flight arrival track selector and non-blocking async rerouter
    /// for an active worker haul (`EnRoute` or `WaypointDwell`).
    /// </summary>
    // CRITICAL INVARIANT [WRK-15]: In-flight track changes enforce [WRK-14] double-ended set-out safety,
    // [RGR-06] StrictlyAvoidOccupied, and non-blocking Pathfinder.FindPathAsync in OnUpdate.
    public class WorkerRadioChangeDestTrackState : AStateBehaviour
    {
        private struct TrackChoice
        {
            public RailTrack Track;
            public bool IsAuto;
            public bool IsBack;
        }

        private readonly HaulTask _task;
        private readonly int _returnListIndex;
        private readonly StationController _station;
        private readonly RailTrack _currentLegTrack;
        private readonly bool _isNextLeg;
        private readonly bool _requiresDoubleEnded;
        private readonly List<TrackChoice> _choices;
        private readonly int _selectedIndex;
        private readonly System.Threading.Tasks.Task<RailPath> _pendingPathTask;
        private readonly RailTrack _pendingTargetTrack;
        private readonly bool _pendingIsAuto;
        private readonly List<RailTrack> _autoCandidates;
        private readonly int _autoCandidateIdx;
        private readonly string _errorMessage;

        public WorkerRadioChangeDestTrackState(HaulTask task, int returnListIndex)
            : this(task, returnListIndex, CreateInitialData(task))
        {
        }

        private WorkerRadioChangeDestTrackState(HaulTask task, int returnListIndex, StateData data)
            : base(data.LcdState)
        {
            _task = task;
            _returnListIndex = returnListIndex;
            _station = data.Station;
            _currentLegTrack = data.CurrentLegTrack;
            _isNextLeg = data.IsNextLeg;
            _requiresDoubleEnded = data.RequiresDoubleEnded;
            _choices = data.Choices;
            _selectedIndex = data.SelectedIndex;
            _pendingPathTask = data.PendingPathTask;
            _pendingTargetTrack = data.PendingTargetTrack;
            _pendingIsAuto = data.PendingIsAuto;
            _autoCandidates = data.AutoCandidates;
            _autoCandidateIdx = data.AutoCandidateIdx;
            _errorMessage = data.ErrorMessage;
        }

        private struct StateData
        {
            public StationController Station;
            public RailTrack CurrentLegTrack;
            public bool IsNextLeg;
            public bool RequiresDoubleEnded;
            public List<TrackChoice> Choices;
            public int SelectedIndex;
            public System.Threading.Tasks.Task<RailPath> PendingPathTask;
            public RailTrack PendingTargetTrack;
            public bool PendingIsAuto;
            public List<RailTrack> AutoCandidates;
            public int AutoCandidateIdx;
            public string ErrorMessage;
            public CommsRadioState LcdState;
        }

        private static StateData CreateInitialData(HaulTask task)
        {
            var data = new StateData { Choices = new List<TrackChoice>() };
            ItineraryLeg targetLeg;
            bool isNextLeg;
            if (WorkerManager.Instance == null || !WorkerManager.Instance.CanChangeDestinationTrack(task, out targetLeg, out isNextLeg) || targetLeg == null)
            {
                data.ErrorMessage = "Cannot change track\nin current state.";
                data.LcdState = BuildErrorLcd(data.ErrorMessage);
                return data;
            }

            data.Station = targetLeg.DestinationStation;
            data.CurrentLegTrack = targetLeg.DestinationTrack;
            data.IsNextLeg = isNextLeg;
            int legIdx = isNextLeg ? (task.CurrentLegIndex + 1) : task.CurrentLegIndex;
            data.RequiresDoubleEnded = (legIdx < task.Legs.Count - 1 && targetLeg.SetOutCutCount > 0 && !targetLeg.SetOutCompleted);

            data.Choices.Add(new TrackChoice { IsAuto = true });
            if (data.Station != null && data.Station.AllStationTracks != null)
            {
                for (int i = 0; i < data.Station.AllStationTracks.Count; i++)
                {
                    RailTrack t = data.Station.AllStationTracks[i];
                    if (t == null || t.curve == null) continue;
                    if (data.RequiresDoubleEnded && !WorkerManager.IsDoubleEndedTrack(t)) continue;
                    data.Choices.Add(new TrackChoice { Track = t });
                }
            }
            data.Choices.Add(new TrackChoice { IsBack = true });
            data.SelectedIndex = 0;
            data.LcdState = BuildPickerLcd(data);
            return data;
        }

        private static int Normalize(int idx, int count)
        {
            if (count <= 0) return 0;
            return ((idx % count) + count) % count;
        }

        private static CommsRadioState BuildErrorLcd(string message)
        {
            return new CommsRadioState(
                "CANNOT REROUTE",
                string.Format("{0}\n\n[Trigger: Back]", message),
                "BACK",
                LCDArrowState.Off,
                LEDState.Off,
                ButtonBehaviourType.Override
            );
        }

        private static CommsRadioState BuildPlanningLcd(HaulTask task, RailTrack destTrack, int candNum, int candTotal)
        {
            string locoId = (task != null && task.LeadLocomotive != null) ? ModCompatManager.GetCarId(task.LeadLocomotive) : "Loco";
            string candNote = (candTotal > 1) ? string.Format(" ({0}/{1})", candNum, candTotal) : string.Empty;
            return new CommsRadioState(
                "REROUTING...",
                string.Format("{0}\n-> {1}{2}\nCalculating clear route...",
                    locoId, destTrack != null ? destTrack.name : "Track", candNote),
                "WAIT...",
                LCDArrowState.Off,
                LEDState.On,
                ButtonBehaviourType.Override
            );
        }

        private static CommsRadioState BuildPickerLcd(StateData data)
        {
            string stName = (data.Station != null && data.Station.stationInfo != null) ? data.Station.stationInfo.YardID : "DST";
            TrackChoice c = data.Choices[data.SelectedIndex];
            string title = string.Format("DEST TRACK {0} ({1}/{2})", stName, data.SelectedIndex + 1, data.Choices.Count);

            if (c.IsBack)
            {
                return new CommsRadioState(title, "Return to in-flight\ncommands menu.", "BACK", LCDArrowState.Left, LEDState.Off, ButtonBehaviourType.Override);
            }

            if (c.IsAuto)
            {
                string note = data.RequiresDoubleEnded ? "Double-ended track req." : "Any free receiving track.";
                return new CommsRadioState(
                    title,
                    string.Format("Track: <b>[Auto Clear Siding]</b>\n{0}\n[Scroll +/- | Trigger: Set]", note),
                    "SELECT AUTO",
                    LCDArrowState.Right,
                    LEDState.On,
                    ButtonBehaviourType.Override
                );
            }

            bool isCur = (c.Track == data.CurrentLegTrack);
            bool isOcc = TrafficScheduler.IsTrackOccupied(c.Track);
            float len = (c.Track != null && c.Track.curve != null) ? c.Track.curve.length : 0f;
            string flags = (isCur ? " (CURR)" : "") + (isOcc ? " [OCC]" : "");
            return new CommsRadioState(
                title,
                string.Format("Track: <b>{0}</b>{1}\nLength: {2:F0}m\n[Scroll +/- | Trigger: Set]",
                    c.Track.name, flags, len),
                data.IsNextLeg ? "SET NEXT TRACK" : "REROUTE TRACK",
                LCDArrowState.Right,
                LEDState.On,
                ButtonBehaviourType.Override
            );
        }

        private StateData SnapshotData()
        {
            return new StateData
            {
                Station = _station,
                CurrentLegTrack = _currentLegTrack,
                IsNextLeg = _isNextLeg,
                RequiresDoubleEnded = _requiresDoubleEnded,
                Choices = _choices,
                SelectedIndex = _selectedIndex,
                PendingPathTask = _pendingPathTask,
                PendingTargetTrack = _pendingTargetTrack,
                PendingIsAuto = _pendingIsAuto,
                AutoCandidates = _autoCandidates,
                AutoCandidateIdx = _autoCandidateIdx,
                ErrorMessage = _errorMessage
            };
        }

        public override AStateBehaviour OnUpdate(CommsRadioUtility utility)
        {
            if (_task == null || _task.LeadLocomotive == null || WorkerManager.Instance == null || !WorkerManager.Instance.ActiveTasks.Contains(_task))
            {
                return new WorkerRadioActiveListState(0);
            }

            if (_pendingPathTask == null || !_pendingPathTask.IsCompleted)
            {
                return this;
            }

            RailPath path = (_pendingPathTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                ? _pendingPathTask.Result
                : null;

            if (path != null && path.IsValid && path.Tracks != null && path.Tracks.Count >= 2)
            {
                string msg;
                if (WorkerManager.Instance.ApplyInFlightDestinationTrackChange(_task, _pendingTargetTrack, _pendingIsAuto, path, out msg))
                {
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                    return new WorkerRadioTrainDetailState(_task, _returnListIndex);
                }

                if (!_pendingIsAuto)
                {
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Warning, utility.SignalOrigin);
                    var errData = SnapshotData();
                    errData.PendingPathTask = null;
                    errData.ErrorMessage = !string.IsNullOrEmpty(msg) ? msg : "Unable to adopt track.";
                    errData.LcdState = BuildErrorLcd(errData.ErrorMessage);
                    return new WorkerRadioChangeDestTrackState(_task, _returnListIndex, errData);
                }
            }

            if (_pendingIsAuto && _autoCandidates != null)
            {
                int nextIdx = _autoCandidateIdx + 1;
                while (nextIdx < _autoCandidates.Count)
                {
                    RailTrack cand = _autoCandidates[nextIdx];
                    if (cand != null && !TrafficScheduler.IsTrackOccupied(cand))
                    {
                        var nextTask = WorkerManager.Instance.BeginAsyncInFlightTrackChangeSearch(_task, cand);
                        if (nextTask != null)
                        {
                            var nextData = SnapshotData();
                            nextData.PendingPathTask = nextTask;
                            nextData.PendingTargetTrack = cand;
                            nextData.AutoCandidateIdx = nextIdx;
                            nextData.LcdState = BuildPlanningLcd(_task, cand, nextIdx + 1, _autoCandidates.Count);
                            return new WorkerRadioChangeDestTrackState(_task, _returnListIndex, nextData);
                        }
                    }
                    nextIdx++;
                }
            }

            if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Warning, utility.SignalOrigin);
            var failData = SnapshotData();
            failData.PendingPathTask = null;
            failData.ErrorMessage = _pendingIsAuto
                ? "No clear reachable\nauto track found!"
                : string.Format("No clear route to\n'{0}'!", _pendingTargetTrack != null ? _pendingTargetTrack.name : "track");
            failData.LcdState = BuildErrorLcd(failData.ErrorMessage);
            return new WorkerRadioChangeDestTrackState(_task, _returnListIndex, failData);
        }

        public override AStateBehaviour OnAction(CommsRadioUtility utility, InputAction action)
        {
            if (_pendingPathTask != null)
            {
                if (action == InputAction.Up || action == InputAction.Down)
                {
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                    return new WorkerRadioInFlightCommandsState(_task, 0, _returnListIndex);
                }
                return this;
            }

            if (!string.IsNullOrEmpty(_errorMessage))
            {
                if (action == InputAction.Activate)
                {
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                    return new WorkerRadioInFlightCommandsState(_task, 0, _returnListIndex);
                }
                return this;
            }

            if (action == InputAction.Up)
            {
                var nextData = SnapshotData();
                nextData.SelectedIndex = Normalize(_selectedIndex - 1, _choices.Count);
                nextData.LcdState = BuildPickerLcd(nextData);
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Switch, utility.SignalOrigin);
                return new WorkerRadioChangeDestTrackState(_task, _returnListIndex, nextData);
            }

            if (action == InputAction.Down)
            {
                var nextData = SnapshotData();
                nextData.SelectedIndex = Normalize(_selectedIndex + 1, _choices.Count);
                nextData.LcdState = BuildPickerLcd(nextData);
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Switch, utility.SignalOrigin);
                return new WorkerRadioChangeDestTrackState(_task, _returnListIndex, nextData);
            }

            if (action == InputAction.Activate)
            {
                if (_task == null || _task.LeadLocomotive == null || WorkerManager.Instance == null || _choices == null || _choices.Count == 0)
                {
                    return new WorkerRadioActiveListState(0);
                }

                TrackChoice chosen = _choices[_selectedIndex];
                if (chosen.IsBack)
                {
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                    return new WorkerRadioInFlightCommandsState(_task, 0, _returnListIndex);
                }

                if (_isNextLeg)
                {
                    string msg;
                    if (WorkerManager.Instance.UpdateIntermediateNextLegTrack(_task, chosen.Track, chosen.IsAuto, out msg))
                    {
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                        return new WorkerRadioTrainDetailState(_task, _returnListIndex);
                    }
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Warning, utility.SignalOrigin);
                    var errData = SnapshotData();
                    errData.ErrorMessage = !string.IsNullOrEmpty(msg) ? msg : "Track update rejected.";
                    errData.LcdState = BuildErrorLcd(errData.ErrorMessage);
                    return new WorkerRadioChangeDestTrackState(_task, _returnListIndex, errData);
                }

                if (!chosen.IsAuto)
                {
                    if (chosen.Track == null || TrafficScheduler.IsTrackOccupied(chosen.Track))
                    {
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Warning, utility.SignalOrigin);
                        var errData = SnapshotData();
                        errData.ErrorMessage = string.Format("Track '{0}' is\ncurrently occupied!", chosen.Track != null ? chosen.Track.name : "Track");
                        errData.LcdState = BuildErrorLcd(errData.ErrorMessage);
                        return new WorkerRadioChangeDestTrackState(_task, _returnListIndex, errData);
                    }

                    var taskHandle = WorkerManager.Instance.BeginAsyncInFlightTrackChangeSearch(_task, chosen.Track);
                    if (taskHandle == null)
                    {
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Warning, utility.SignalOrigin);
                        var errData = SnapshotData();
                        errData.ErrorMessage = "Cannot route from\ntrain's current track.";
                        errData.LcdState = BuildErrorLcd(errData.ErrorMessage);
                        return new WorkerRadioChangeDestTrackState(_task, _returnListIndex, errData);
                    }

                    var waitData = SnapshotData();
                    waitData.PendingPathTask = taskHandle;
                    waitData.PendingTargetTrack = chosen.Track;
                    waitData.PendingIsAuto = false;
                    waitData.LcdState = BuildPlanningLcd(_task, chosen.Track, 1, 1);
                    return new WorkerRadioChangeDestTrackState(_task, _returnListIndex, waitData);
                }
                else
                {
                    List<TrainCar> unusedConsist;
                    float totalLen, totalMass;
                    WorkerManager.Instance.GetConsistMetrics(_task.LeadLocomotive, out unusedConsist, out totalLen, out totalMass);
                    RailTrack curTrack = _task.Engineer != null ? (_task.Engineer.CurrentTrack ?? WorkerManager.Instance.GetCurrentTrack(_task.LeadLocomotive)) : null;

                    var cands = new List<RailTrack>(6);
                    var pass1 = new List<RailTrack>();
                    WorkerManager.CollectWorkerArrivalCandidates(_station, totalLen, curTrack, pass1, _requiresDoubleEnded);
                    for (int i = 0; i < pass1.Count && cands.Count < 6; i++)
                    {
                        if (pass1[i] != null && !cands.Contains(pass1[i])) cands.Add(pass1[i]);
                    }
                    if (cands.Count < 6)
                    {
                        var pass2 = new List<RailTrack>();
                        WorkerManager.CollectWorkerArrivalCandidates(_station, 0f, curTrack, pass2, _requiresDoubleEnded);
                        for (int i = 0; i < pass2.Count && cands.Count < 6; i++)
                        {
                            if (pass2[i] != null && !cands.Contains(pass2[i])) cands.Add(pass2[i]);
                        }
                    }

                    for (int i = 0; i < cands.Count; i++)
                    {
                        var taskHandle = WorkerManager.Instance.BeginAsyncInFlightTrackChangeSearch(_task, cands[i]);
                        if (taskHandle != null)
                        {
                            var waitData = SnapshotData();
                            waitData.PendingPathTask = taskHandle;
                            waitData.PendingTargetTrack = cands[i];
                            waitData.PendingIsAuto = true;
                            waitData.AutoCandidates = cands;
                            waitData.AutoCandidateIdx = i;
                            waitData.LcdState = BuildPlanningLcd(_task, cands[i], i + 1, cands.Count);
                            return new WorkerRadioChangeDestTrackState(_task, _returnListIndex, waitData);
                        }
                    }

                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Warning, utility.SignalOrigin);
                    var errData = SnapshotData();
                    errData.ErrorMessage = "No clear arrival\nYard Tracks found!";
                    errData.LcdState = BuildErrorLcd(errData.ErrorMessage);
                    return new WorkerRadioChangeDestTrackState(_task, _returnListIndex, errData);
                }
            }

            return this;
        }
    }

    /// <summary>
    /// Blocked-Track Escalation Menu (Goal 9):
    /// Presents pre-calculated bypass/Yield Reverse options alongside multiple "Wait for X time" timers
    /// (Wait 1 Min, Wait 3 Min, Wait 5 Min) and Cancel Task.
    /// </summary>
    public class WorkerRadioBlockedMenuState : AStateBehaviour
    {
        private enum BlockedAction
        {
            Wait1Min,
            Wait3Min,
            Wait5Min,
            RerouteBypass,
            YieldReverse,
            CancelTask,
            Back
        }

        private readonly HaulTask _task;
        private readonly int _selectedIndex;
        private readonly int _returnListIndex;
        private readonly List<BlockedAction> _actions;

        public WorkerRadioBlockedMenuState(HaulTask task, int selectedIndex, int returnListIndex)
            : this(task, selectedIndex, returnListIndex, GetBlockedActions(task))
        {
        }

        private WorkerRadioBlockedMenuState(HaulTask task, int rawIndex, int returnListIndex, List<BlockedAction> actions)
            : this(task, (actions.Count > 0) ? ((rawIndex % actions.Count + actions.Count) % actions.Count) : 0, returnListIndex, actions, true)
        {
        }

        private WorkerRadioBlockedMenuState(HaulTask task, int selectedIndex, int returnListIndex, List<BlockedAction> actions, bool dummy)
            : base(BuildState(task, selectedIndex, actions))
        {
            _task = task;
            _selectedIndex = selectedIndex;
            _returnListIndex = returnListIndex;
            _actions = actions;
        }

        private static List<BlockedAction> GetBlockedActions(HaulTask task)
        {
            var actions = new List<BlockedAction>();
            if (task == null || task.LeadLocomotive == null || task.Engineer == null)
            {
                actions.Add(BlockedAction.Back);
                return actions;
            }

            if (!task.Engineer.IsTurnaroundActive && task.Engineer.HasPrecalculatedWorkerBypass && !task.Engineer.IsSetOutActive)
            {
                actions.Add(BlockedAction.RerouteBypass);
            }
            if (!task.Engineer.IsTurnaroundActive && task.Engineer.HasPrecalculatedWorkerPassingLoop && !task.Engineer.IsSetOutActive)
            {
                actions.Add(BlockedAction.YieldReverse);
            }
            actions.Add(BlockedAction.Wait1Min);
            actions.Add(BlockedAction.Wait3Min);
            actions.Add(BlockedAction.Wait5Min);
            actions.Add(BlockedAction.CancelTask);
            actions.Add(BlockedAction.Back);
            return actions;
        }

        private static CommsRadioState BuildState(HaulTask task, int idx, List<BlockedAction> actions)
        {
            if (task == null || task.LeadLocomotive == null || task.Engineer == null || actions == null || actions.Count == 0)
            {
                return new CommsRadioState("BLOCKED MENU", "Train no longer active.", "BACK", LCDArrowState.Off, LEDState.Off, ButtonBehaviourType.Override);
            }

            BlockedAction act = actions[idx];
            string locoId = ModCompatManager.GetCarId(task.LeadLocomotive);
            string reason = !string.IsNullOrEmpty(task.Engineer.WorkerBlockedReason)
                ? task.Engineer.WorkerBlockedReason
                : "Track obstructed";

            string title = string.Format("ALERT: {0} ({1}/{2})", locoId, idx + 1, actions.Count);
            string body;
            string buttonText;

            switch (act)
            {
                case BlockedAction.RerouteBypass:
                    body = string.Format("{0}\nOption: Reroute via\nclear {1} bypass.",
                        reason, task.Engineer.PrecalculatedWorkerBypassIsShunting ? "shunting" : "mainline");
                    buttonText = "REROUTE BYPASS";
                    break;
                case BlockedAction.YieldReverse:
                    body = string.Format("{0}\nOption: Reverse into\nclear Passing Loop\nto yield right-of-way.", reason);
                    buttonText = "YIELD REVERSE";
                    break;
                case BlockedAction.Wait1Min:
                    body = string.Format("{0}\nOption: Hold position\nfor 1 minute (60s)\nbefore re-checking.", reason);
                    buttonText = "WAIT 1 MIN";
                    break;
                case BlockedAction.Wait3Min:
                    body = string.Format("{0}\nOption: Hold position\nfor 3 minutes (180s)\nbefore re-checking.", reason);
                    buttonText = "WAIT 3 MIN";
                    break;
                case BlockedAction.Wait5Min:
                    body = string.Format("{0}\nOption: Hold position\nfor 5 minutes (300s)\nbefore re-checking.", reason);
                    buttonText = "WAIT 5 MIN";
                    break;
                case BlockedAction.CancelTask:
                    double refund = WorkerManager.Instance != null ? WorkerManager.Instance.CalculateCancellationRefund(task) : 0.0;
                    body = string.Format("{0}\nOption: Cancel Task &\nreturn manual control.\nEst. Refund: ${1:F0}", reason, refund);
                    buttonText = "CANCEL TASK";
                    break;
                default:
                    body = "Return to train\ntelemetry screen.";
                    buttonText = "BACK";
                    break;
            }

            return new CommsRadioState(title, body, buttonText, LCDArrowState.Right, LEDState.On, ButtonBehaviourType.Override);
        }

        public override AStateBehaviour OnAction(CommsRadioUtility utility, InputAction action)
        {
            if (action == InputAction.Up)
            {
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.HoverOver, utility.SignalOrigin);
                return new WorkerRadioBlockedMenuState(_task, _selectedIndex - 1, _returnListIndex);
            }
            if (action == InputAction.Down)
            {
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.HoverOver, utility.SignalOrigin);
                return new WorkerRadioBlockedMenuState(_task, _selectedIndex + 1, _returnListIndex);
            }
            if (action == InputAction.Activate)
            {
                if (_task == null || _task.LeadLocomotive == null || _actions == null || _actions.Count == 0)
                {
                    return new WorkerRadioActiveListState(0);
                }
                BlockedAction act = _actions[_selectedIndex];
                switch (act)
                {
                    case BlockedAction.RerouteBypass:
                        WorkerManager.Instance.RerouteBlockedTask(_task);
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                        return new WorkerRadioTrainDetailState(_task, _returnListIndex);
                    case BlockedAction.YieldReverse:
                        WorkerManager.Instance.YieldReverseBlockedTask(_task);
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                        return new WorkerRadioTrainDetailState(_task, _returnListIndex);
                    case BlockedAction.Wait1Min:
                        WorkerManager.Instance.WaitOnBlockedTask(_task, 60f);
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                        return new WorkerRadioTrainDetailState(_task, _returnListIndex);
                    case BlockedAction.Wait3Min:
                        WorkerManager.Instance.WaitOnBlockedTask(_task, 180f);
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                        return new WorkerRadioTrainDetailState(_task, _returnListIndex);
                    case BlockedAction.Wait5Min:
                        WorkerManager.Instance.WaitOnBlockedTask(_task, 300f);
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                        return new WorkerRadioTrainDetailState(_task, _returnListIndex);
                    case BlockedAction.CancelTask:
                        WorkerManager.Instance.CancelTask(_task);
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                        return new WorkerRadioActiveListState(0);
                    default:
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                        return new WorkerRadioTrainDetailState(_task, _returnListIndex);
                }
            }
            return this;
        }
    }

    /// <summary>
    /// Worker ORDER menu for an idle consist targeted with the Comms Radio: Haul Task (existing A-to-B dispatch)
    /// or the Standalone Run-Around Order ([WRK-16]).
    /// </summary>
    public class WorkerRadioOrdersState : AStateBehaviour
    {
        private enum OrderOption
        {
            HaulTask,
            RunAround,
            Back
        }

        private readonly TrainCar _loco;
        private readonly int _selectedIndex;
        private readonly List<OrderOption> _options;

        public WorkerRadioOrdersState(TrainCar loco, int selectedIndex = 0)
            : this(loco, selectedIndex, BuildOptions(loco))
        {
        }

        private WorkerRadioOrdersState(TrainCar loco, int rawIndex, List<OrderOption> options)
            : this(loco, (options.Count > 0) ? ((rawIndex % options.Count + options.Count) % options.Count) : 0, options, true)
        {
        }

        private WorkerRadioOrdersState(TrainCar loco, int selectedIndex, List<OrderOption> options, bool dummy)
            : base(BuildState(loco, selectedIndex, options))
        {
            _loco = loco;
            _selectedIndex = selectedIndex;
            _options = options;
        }

        private static List<OrderOption> BuildOptions(TrainCar loco)
        {
            var options = new List<OrderOption>();
            if (loco == null)
            {
                options.Add(OrderOption.Back);
                return options;
            }
            options.Add(OrderOption.HaulTask);
            options.Add(OrderOption.RunAround);
            options.Add(OrderOption.Back);
            return options;
        }

        private static CommsRadioState BuildState(TrainCar loco, int idx, List<OrderOption> options)
        {
            if (loco == null || options == null || options.Count == 0)
            {
                return new CommsRadioState("ORDERS", "No train selected.", "BACK", LCDArrowState.Off, LEDState.Off, ButtonBehaviourType.Override);
            }

            OrderOption opt = options[idx];
            string locoId = ModCompatManager.GetCarId(loco);
            string title = string.Format("ORDERS: {0} ({1}/{2})", locoId, idx + 1, options.Count);
            string body;
            string actionLabel;

            switch (opt)
            {
                case OrderOption.HaulTask:
                    body = "Haul Task:\nPick destination station\nand arrival track, then\npay the Dispatch Fee.";
                    actionLabel = "HAUL TASK";
                    break;
                case OrderOption.RunAround:
                    double fee = WorkerManager.GetStandaloneRunAroundFee();
                    body = string.Format("Standalone Run-Around:\nAI loops the traction set\naround its wagons & parks.\nFee: ${0:N0}", fee);
                    actionLabel = "RUN-AROUND";
                    break;
                default:
                    body = "Return to Comms Radio\nlaser scan mode.";
                    actionLabel = "BACK TO SCAN";
                    break;
            }

            return new CommsRadioState(title, body, actionLabel, LCDArrowState.Right, LEDState.On, ButtonBehaviourType.Override);
        }

        public override AStateBehaviour OnAction(CommsRadioUtility utility, InputAction action)
        {
            if (_loco == null || _options == null || _options.Count == 0)
            {
                return new WorkerRadioScanState();
            }

            if (action == InputAction.Up)
            {
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.HoverOver, utility.SignalOrigin);
                return new WorkerRadioOrdersState(_loco, _selectedIndex - 1);
            }

            if (action == InputAction.Down)
            {
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.HoverOver, utility.SignalOrigin);
                return new WorkerRadioOrdersState(_loco, _selectedIndex + 1);
            }

            if (action == InputAction.Activate)
            {
                OrderOption selected = _options[_selectedIndex];
                if (selected == OrderOption.HaulTask)
                {
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                    return new WorkerRadioSelectStationState(_loco, 0);
                }
                if (selected == OrderOption.RunAround)
                {
                    string reason = string.Empty;
                    bool canOrder = WorkerManager.Instance != null && WorkerManager.Instance.CanOrderStandaloneRunAround(_loco, out reason);
                    if (!canOrder)
                    {
                        if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Warning, utility.SignalOrigin);
                        return new WorkerRadioRunAroundOrderState(_loco, !string.IsNullOrEmpty(reason) ? reason : "Run-Around unavailable.");
                    }
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                    return new WorkerRadioRunAroundOrderState(_loco);
                }
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                return new WorkerRadioScanState();
            }

            return this;
        }
    }

    /// <summary>
    /// Standalone Run-Around Order screen ([WRK-16]): background loop search, fee/wallet confirmation and dispatch.
    /// </summary>
    public class WorkerRadioRunAroundOrderState : AStateBehaviour
    {
        private readonly TrainCar _loco;
        private readonly System.Threading.Tasks.Task<StandaloneRunAroundSearchResult> _pendingSearch;
        private readonly RunAroundPlan _resolvedPlan;
        private readonly double _fee;

        public WorkerRadioRunAroundOrderState(TrainCar loco)
            : this(loco, BeginSearch(loco), null, null, WorkerManager.GetStandaloneRunAroundFee())
        {
        }

        public WorkerRadioRunAroundOrderState(TrainCar loco, string errorText)
            : this(loco, null, null, errorText, WorkerManager.GetStandaloneRunAroundFee())
        {
        }

        private WorkerRadioRunAroundOrderState(TrainCar loco, System.Threading.Tasks.Task<StandaloneRunAroundSearchResult> pending, RunAroundPlan plan, string errorText, double fee)
            : base(BuildState(loco, pending, plan, errorText, fee))
        {
            _loco = loco;
            _pendingSearch = pending;
            _resolvedPlan = plan;
            _fee = fee;
        }

        // CRITICAL INVARIANT [WRK-16, RGR-03]: the loop search always runs on the Pathfinder background thread — never
        // synchronously inside a Comms Radio state constructor.
        private static System.Threading.Tasks.Task<StandaloneRunAroundSearchResult> BeginSearch(TrainCar loco)
        {
            if (loco == null || WorkerManager.Instance == null) return null;
            RailTrack originTrack = WorkerManager.Instance.GetCurrentTrack(loco);
            if (originTrack == null) return null;

            var opts = new PathfinderOptions
            {
                Requester = loco,
                RequesterTrainset = loco.trainset,
                ConsistLength = 12f,
                PreferSpeedOverDistance = true,
                AvoidOccupiedTracks = true,
                StrictlyAvoidOccupied = true,
                PreventPlayerOvertake = false,
                MaxSearchDistance = 5000000f
            };
            return WorkerManager.Instance.BeginAsyncStandaloneRunAroundSearchWithDiagnostics(loco, originTrack, opts);
        }

        private static string FormatRunAroundFailureMessage(RunAroundDiagnostics diag)
        {
            switch (diag.Reason)
            {
                case RunAroundFailureReason.FrontExitDeadEnd:
                    return "Cannot run around:\nloco end faces a dead-end\nspur with no switch.";
                case RunAroundFailureReason.RearExitDeadEnd:
                    return "Cannot run around:\nwagon tail faces a dead-end\nspur with no switch.";
                case RunAroundFailureReason.FrontSwitchFouled:
                    return "Run-Around unavailable:\ncars are fouling the\nfront switch. Move clear\nof switches first.";
                case RunAroundFailureReason.RearSwitchFouled:
                    return "Run-Around unavailable:\nwagons are fouling the\nrear switch. Move clear\nof switches first.";
                case RunAroundFailureReason.FrontPocketTooShort:
                    return string.Format("Not enough headshunt\nspace in front ({0:F0}m\nclear / {1:F0}m req).",
                        diag.AvailableLengthMeters, diag.RequiredLengthMeters);
                case RunAroundFailureReason.RearPocketTooShort:
                    return string.Format("Not enough tailshunt\nspace behind ({0:F0}m\nclear / {1:F0}m req).",
                        diag.AvailableLengthMeters, diag.RequiredLengthMeters);
                case RunAroundFailureReason.FrontPocketOccupied:
                    return "Front headshunt track\nis occupied by other\nrolling stock.";
                case RunAroundFailureReason.RearPocketOccupied:
                    return "Rear tailshunt track\nis occupied by other\nrolling stock.";
                case RunAroundFailureReason.InvalidTopology:
                    return "Run-Around unavailable:\nconsist track topology\ncould not be resolved.";
                default:
                    return "No clear parallel\nrun-around loop found\naround this cut.";
            }
        }

        private static CommsRadioState BuildState(TrainCar loco, System.Threading.Tasks.Task<StandaloneRunAroundSearchResult> pending, RunAroundPlan plan, string errorText, double fee)
        {
            if (!string.IsNullOrEmpty(errorText))
            {
                return new CommsRadioState(
                    "CANNOT RUN-AROUND",
                    string.Format("{0}\n\n[Trigger: Return]", errorText),
                    "RETURN",
                    LCDArrowState.Off,
                    LEDState.Off,
                    ButtonBehaviourType.Override
                );
            }

            if (loco == null)
            {
                return new CommsRadioState(
                    "CANNOT RUN-AROUND",
                    "No train selected.\n\n[Trigger: Return]",
                    "RETURN",
                    LCDArrowState.Off,
                    LEDState.Off,
                    ButtonBehaviourType.Override
                );
            }

            string locoId = ModCompatManager.GetCarId(loco);
            if (plan == null)
            {
                return new CommsRadioState(
                    "PLANNING RUN-AROUND...",
                    string.Format("{0}\nSearching for a clear\nloop around the wagons...", locoId),
                    "WAIT...",
                    LCDArrowState.Off,
                    LEDState.On,
                    ButtonBehaviourType.Override
                );
            }

            double wallet = Inventory.Instance != null ? Inventory.Instance.PlayerMoney : 0.0;
            string walletTag = wallet < fee ? " [LOW FUNDS]" : string.Empty;
            float loopDist = (plan.LoopPath != null) ? plan.LoopPath.TotalDistance : 0f;

            return new CommsRadioState(
                "RUN-AROUND READY",
                string.Format("<b>{0}</b>\nLoop: {1:F0}m | Fee: ${2:N0}{3}\n[Trigger: Order & Pay]",
                    locoId, loopDist, fee, walletTag),
                "ORDER RUN-AROUND",
                LCDArrowState.Right,
                LEDState.On,
                ButtonBehaviourType.Override
            );
        }

        public override AStateBehaviour OnUpdate(CommsRadioUtility utility)
        {
            if (_pendingSearch != null && _pendingSearch.IsCompleted)
            {
                StandaloneRunAroundSearchResult searchResult = (_pendingSearch.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                    ? _pendingSearch.Result
                    : null;
                RunAroundPlan plan = (searchResult != null) ? searchResult.Plan : null;
                if (plan == null)
                {
                    RunAroundDiagnostics diag = (searchResult != null)
                        ? searchResult.Diagnostics
                        : new RunAroundDiagnostics { Reason = RunAroundFailureReason.InvalidTopology };
                    Main.Log(string.Format("[WorkerRadio] Standalone Run-Around failed on '{0}': {1} (track='{2}', avail={3:F1}m, req={4:F1}m, deadEnd={5}).",
                        ModCompatManager.GetCarId(_loco), diag.Reason, diag.TrackName ?? "null",
                        diag.AvailableLengthMeters, diag.RequiredLengthMeters, diag.IsDeadEndPocket));
                    return new WorkerRadioRunAroundOrderState(_loco, FormatRunAroundFailureMessage(diag));
                }
                List<TrainCar> consist = null;
                if (WorkerManager.Instance != null && _loco != null)
                {
                    float len, mass;
                    WorkerManager.Instance.GetConsistMetrics(_loco, out consist, out len, out mass);
                }
                else if (_loco != null && _loco.trainset != null)
                {
                    consist = _loco.trainset.cars;
                }
                if (!AIEngineer.AreConsistBogiesClearOfRunAroundSwitches(consist, plan))
                {
                    return new WorkerRadioRunAroundOrderState(_loco, "Run-Around unavailable:\ntrailing cars are fouling\na switch. Move clear\nof switches first.");
                }
                return new WorkerRadioRunAroundOrderState(_loco, null, plan, null, _fee);
            }
            return this;
        }

        public override AStateBehaviour OnAction(CommsRadioUtility utility, InputAction action)
        {
            if (action == InputAction.Up || action == InputAction.Down)
            {
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                return new WorkerRadioOrdersState(_loco, 0);
            }

            if (action == InputAction.Activate)
            {
                if (_pendingSearch != null && !_pendingSearch.IsCompleted)
                {
                    return this;
                }
                if (_resolvedPlan == null || _loco == null || WorkerManager.Instance == null)
                {
                    if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Warning, utility.SignalOrigin);
                    return new WorkerRadioScanState();
                }

                string status;
                if (WorkerManager.Instance.DispatchStandaloneRunAround(_loco, _resolvedPlan, out status))
                {
                    if (utility != null)
                    {
                        utility.PlaySound(VanillaSoundCommsRadio.MoneyRemoved, utility.SignalOrigin);
                        utility.PlaySound(VanillaSoundCommsRadio.Confirm, utility.SignalOrigin);
                    }
                    return new WorkerRadioScanState();
                }

                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Warning, utility.SignalOrigin);
                return new WorkerRadioRunAroundOrderState(_loco, !string.IsNullOrEmpty(status) ? status : "Run-Around could not be ordered.");
            }

            return this;
        }
    }

    /// <summary>
    /// Live monitor for an active Standalone Run-Around Order ([WRK-16]) with a single, always-available CANCEL entry.
    /// </summary>
    public class WorkerRadioRunAroundMonitorState : AStateBehaviour
    {
        private enum MonitorOption
        {
            Back,
            CancelOrder
        }

        private readonly TrainCar _loco;
        private readonly int _selectedIndex;
        private readonly List<MonitorOption> _options;
        private float _refreshTimer;

        public WorkerRadioRunAroundMonitorState(TrainCar loco, int selectedIndex = 0)
            : this(loco, selectedIndex, BuildOptions())
        {
        }

        private WorkerRadioRunAroundMonitorState(TrainCar loco, int rawIndex, List<MonitorOption> options)
            : this(loco, (options.Count > 0) ? ((rawIndex % options.Count + options.Count) % options.Count) : 0, options, true)
        {
        }

        private WorkerRadioRunAroundMonitorState(TrainCar loco, int selectedIndex, List<MonitorOption> options, bool dummy)
            : base(BuildState(loco, selectedIndex, options))
        {
            _loco = loco;
            _selectedIndex = selectedIndex;
            _options = options;
            _refreshTimer = 0.5f;
        }

        private static List<MonitorOption> BuildOptions()
        {
            return new List<MonitorOption> { MonitorOption.Back, MonitorOption.CancelOrder };
        }

        private static CommsRadioState BuildState(TrainCar loco, int idx, List<MonitorOption> options)
        {
            AIEngineer engineer = (WorkerManager.Instance != null && loco != null)
                ? WorkerManager.Instance.GetStandaloneRunAroundEngineer(loco)
                : null;

            if (loco == null || engineer == null)
            {
                return new CommsRadioState(
                    "RUN-AROUND",
                    "No Run-Around Order is\nactive on this consist.\n[Trigger: Return]",
                    "BACK TO SCAN",
                    LCDArrowState.Off,
                    LEDState.Off,
                    ButtonBehaviourType.Override
                );
            }

            MonitorOption opt = options[idx];
            string locoId = ModCompatManager.GetCarId(loco);
            string title = string.Format("RUN-AROUND {0} ({1}/{2})", locoId, idx + 1, options.Count);

            if (opt == MonitorOption.CancelOrder)
            {
                return new CommsRadioState(
                    title,
                    "Cancel Run-Around:\nPark the consist now and\nreturn manual control.\nFee is not refunded.",
                    "CANCEL ORDER",
                    LCDArrowState.Right,
                    LEDState.On,
                    ButtonBehaviourType.Override
                );
            }

            string stage = !string.IsNullOrEmpty(engineer.TurnaroundStatusText)
                ? engineer.TurnaroundStatusText
                : "RUN-AROUND";
            int carCount = (loco.trainset != null && loco.trainset.cars != null) ? loco.trainset.cars.Count : 1;

            return new CommsRadioState(
                title,
                string.Format("{0} ({1}c)\n{2}\nSpd: {3:F0} km/h | [Scroll]",
                    locoId, carCount, stage, engineer.CurrentSpeedKmh),
                "BACK TO SCAN",
                LCDArrowState.Right,
                LEDState.On,
                ButtonBehaviourType.Override
            );
        }

        public override AStateBehaviour OnUpdate(CommsRadioUtility utility)
        {
            _refreshTimer -= Time.deltaTime;
            if (_refreshTimer <= 0f)
            {
                return new WorkerRadioRunAroundMonitorState(_loco, _selectedIndex);
            }
            return this;
        }

        public override AStateBehaviour OnAction(CommsRadioUtility utility, InputAction action)
        {
            if (_loco == null || _options == null || _options.Count == 0)
            {
                return new WorkerRadioScanState();
            }

            if (action == InputAction.Up)
            {
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.HoverOver, utility.SignalOrigin);
                return new WorkerRadioRunAroundMonitorState(_loco, _selectedIndex - 1);
            }

            if (action == InputAction.Down)
            {
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.HoverOver, utility.SignalOrigin);
                return new WorkerRadioRunAroundMonitorState(_loco, _selectedIndex + 1);
            }

            if (action == InputAction.Activate)
            {
                MonitorOption selected = _options[_selectedIndex];
                if (selected == MonitorOption.CancelOrder && WorkerManager.Instance != null)
                {
                    string message;
                    bool cancelled = WorkerManager.Instance.CancelStandaloneRunAround(_loco, out message);
                    if (utility != null)
                    {
                        utility.PlaySound(cancelled ? VanillaSoundCommsRadio.Cancel : VanillaSoundCommsRadio.Warning, utility.SignalOrigin);
                    }
                    return new WorkerRadioScanState();
                }
                if (utility != null) utility.PlaySound(VanillaSoundCommsRadio.Cancel, utility.SignalOrigin);
                return new WorkerRadioScanState();
            }

            return this;
        }
    }
}
