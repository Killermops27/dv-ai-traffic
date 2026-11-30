using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using AITraffic.Compat;
using AITraffic.Config;
using AITraffic.Core;
using AITraffic.Fleet;
using AITraffic.Navigation;
using AITraffic.Workers;
using DV.CabControls;
using DV.Simulation.Cars;
using DV.Simulation.Controllers;
using DV.Simulation.Fuses;
using DV.ThingTypes;
using DV.Utils;
using DV.WeatherSystem;
using LocoSim.Definitions;
using LocoSim.Implementations;
using LocoSim.Implementations.Wheels;
using Signals.Common;
using Signals.Common.Aspects;
using Signals.Game;
using Signals.Game.Railway;
using UnityEngine;

namespace AITraffic.Driver
{
	public enum EngineState
	{
		Idle,
		Starting,
		Accelerating,
		Cruising,
		Coasting,
		Braking,
		StationHold,
		TerminusStop,
		CoPilotStandby
	}

	// CRITICAL INVARIANT [RGR-06]: Absolute Prohibition of traversing occupied tracks in train routing
	public class AIEngineer : MonoBehaviour
	{
		public enum HillLaunchStage
		{
			None,
			CleanStart,
			SandedRetry,
			GradeRetreat,
			MomentumRunUp,
			PermanentStall
		}

		public enum YieldReverseStage
		{
			None,
			HaltAndYield,
			SoundingHorn,
			SettingLights,
			ReversingToPassingLoop,
			DuckingIntoPassingLoop,
			SecuredInPassingLoop
		}

		public enum OffRouteRecoveryStage
		{
			None,
			Halting,
			ReversingBehindSwitch,
			RealigningAndResuming
		}

		// CRITICAL INVARIANT [WRK-13]: Package 5 8-stage Locomotive Run-Around & On-Sight Shunting Reverse Shove enums
		public enum RunAroundStage
		{
			None,
			SecureConsist,
			UncoupleLocomotive,
			AdvancePastThroat,
			TraverseLoop,
			SwitchBack,
			CouplingApproach,
			ConsistRecommission,
			ReadyForDeparture
		}

		public enum ReverseShoveStage
		{
			None,
			HaltingForShove,
			ShovingToTurnaround,
			AligningAndResuming
		}

		// CRITICAL INVARIANT [WRK-18]: Destination Reverse Shove arrival protocol state machine
		public enum DestinationShoveStage
		{
			None,
			HaltingForShove,
			ShovingToDestination
		}

		// CRITICAL INVARIANT [WRK-14]: Package 6 3-stage Intermediate Consist Set-Out state machine
		public enum SetOutStage
		{
			None,
			SecuringCut,
			UncouplingCut,
			VerifyingRetainedPipe
		}

		private const float RerouteConsumedTtlSeconds = 10f;

		private const float DestinationSignalStopOffsetMeters = 10.0f;

		private const float DestinationSwitchStopOffsetMeters = 20.0f;

		[SerializeField]
		private TrainCar _trainCar;

		private string _cachedLocoId;

		[SerializeField]
		private EngineState _state;

		private readonly List<RailTrack> _upcomingTracks = new List<RailTrack>();

		private readonly List<Vector3> _levelCrossings = new List<Vector3>();

		private readonly List<SignalBlockInfo> _upcomingSignalBlocks = new List<SignalBlockInfo>();

		private readonly List<TrainCar> _registeredConsistCars = new List<TrainCar>();

		private DM3TransmissionController _dm3Controller;

		private BaseControlsOverrider _controlsOverrider;

		private bool _hasDynamicBrake;

		private float _commandedThrottle;

		private float _commandedTrainBrake;

		private float _commandedDynamicBrake;

		private float _commandedIndependentBrake;

		private float _commandedReverser;

		private float _desiredReverser = 1f;

		private float _ambientLockedReverser = 0f;

		private float _currentThrottle;

		private float _currentTrainBrake;

		private float _currentDynamicBrake;

		private float _currentIndependentBrake;

		private float _currentReverser;

		private float _brakeHoldTimer;

		private bool _isWheelSlipping;

		private bool _isWheelSliding;

		private bool _isLocoWheelSliding;

		private float _wspBrakeAuthority = 1f;

		private float _sanderActiveTimer;

		private float _sanderRestTimer;

		private bool _sanderRequested;

		private float _sandHoldTimer;

		private float _slipThrottleReduction;

		private const float MaxDM3SpeedKmh = 65f;

		private const float ThermalDerateStartTempC = 85f;

		private const float ThermalOverheatCutTempC = 95f;

		private const float ThermalOverheatClearTempC = 85f;

		private const float DynamicBrakeCutTempC = 90f;

		private const float DynamicBrakeClearTempC = 85f;

		private ConsistType _consistType = ConsistType.RegionalFreight;

		private float _thermalThrottleLimit;

		private float _overcurrentThrottleLimit;

		private bool _isOverheated;

		private bool _isDynamicBrakeThermalCut;

		private bool _isRollbackDetected;

		private bool _isHoldingForCorridor;

		private bool _isHoldingInMultiTrack;

		private string _corridorHoldReason;

		private float _corridorCheckCooldown;

		private float _corridorHoldDistance = float.PositiveInfinity;

		private float _switchHoldDistance = float.PositiveInfinity;

		private float _stoppedSwitchAlignCooldown = 0f;

		private readonly Dictionary<Junction, float> _switchAlignCooldownUntil = new Dictionary<Junction, float>();

		private readonly Dictionary<Junction, byte> _lastRequestedSwitchBranch = new Dictionary<Junction, byte>();

		private readonly Dictionary<Junction, float> _lastRequestedSwitchTime = new Dictionary<Junction, float>();

		// CRITICAL INVARIANT [AIE-18]: Main Signal Yield Protocol State for Player Switch Contention
		private float _playerYieldWaitTimer = 0f;

		private Junction _yieldContendedSwitch = null;

		private Signals.Game.Signal _yieldGoverningSignal = null;

		private bool _portsInitialized;

		private readonly List<Port> _temperaturePorts = new List<Port>();

		private readonly List<Port> _amperagePorts = new List<Port>();

		// CRITICAL INVARIANT [WRK-09]: Physical Resource Ports & Co-Pilot Smooth Handover State
		private readonly List<Port> _resourcePorts = new List<Port>();

		private readonly List<bool> _resourcePortIsSand = new List<bool>();

		private readonly List<float> _lastResourcePortValues = new List<float>();

		private const float CoPilotBlendDuration = 2.0f;

		private float _copilotBlendTimer = 0f;

		private float _copilotStartThrottle = 0f;

		private float _copilotStartTrainBrake = 0f;

		private float _copilotStartIndBrake = 0f;

		private float _copilotStartDynBrake = 0f;

		private float _playerTakeoverGraceTimer = 0f;

		private Port _portAmpsPerTM;

		private Port _portTotalAmps;

		private Port _portEngineOn;

		private Port _portEngineRpm;

		private float _rollbackClearTimer;

		private float _flatRollbackDebounceTimer;

		private float _lastSpeedMs;

		private float _smoothAccMs2;

		private float _rampThrottle;

		private float _hillAssistBoost;

		private float _stallRestartCooldown;

		private float _hillStagnationTimer;

		private Vector3 _rollbackStartPosition;

		private bool _hasAttemptedMomentumRunUp;

		private float _stalledNotificationCooldown;

		private float _hillGroundProgressWindowTimer;

		private Vector3 _hillGroundWindowStartPos;

		private float _stage2ContinuousSandingTimer;

		private float _tmZeroCurrentTimer;

		private readonly HashSet<RailTrack> _activeCorridorTracks = new HashSet<RailTrack>();

		private YieldReverseStage _yieldReverseStage = YieldReverseStage.None;

		private float _yieldReverseTimer;

		private Junction _trailingLoopSwitch;

		private byte _trailingLoopBranch;

		private RailTrack _trailingLoopTrack;

		private OffRouteRecoveryStage _offRouteRecoveryStage = OffRouteRecoveryStage.None;

		private float _offRouteRecoveryTimer = 0f;

		private RailTrack _offRouteRecoveryTargetTrack = null;

		private Junction _offRouteDivergingSwitch = null;

		private byte _offRouteMainlineBranch = 0;

		private byte _trailingLoopMainlineBranch = 0;

		// CRITICAL INVARIANT [AIE-26]: Yield Reverse path, non-conflicting refuge exclusion, and multi-corridor scratch state
		private readonly List<RailTrack> _yieldReversePathTracks = new List<RailTrack>();

		private readonly HashSet<RailTrack> _yieldReverseAvoidTracks = new HashSet<RailTrack>();

		private readonly HashSet<RailTrack> _corridorTracksSetScratch = new HashSet<RailTrack>();

		private readonly List<string> _corridorIdsScratch = new List<string>();

		private int _trailingLoopMainlineStartIdx = 0;

		private AIEngineer _yieldReverseTargetEngineer = null;

		private float _corridorClearConfirmTimer = 0f;

		// Package 5 [WRK-13]: Autonomous Locomotive Run-Around & On-Sight Shunting Reverse Shove state
		private RunAroundStage _runAroundStage = RunAroundStage.None;

		private RunAroundPlan _runAroundPlan = null;

		private float _runAroundStageTimer = 0f;

		private float _runAroundBlockedTimer = 0f;

		private float _runAroundStallTimer = 0f;

		private Vector3 _runAroundLastProgressPos = Vector3.zero;

		private float _runAroundInitialPullingReverser = 1f;

		private readonly List<TrainCar> _runAroundLocoSet = new List<TrainCar>();

		private readonly List<TrainCar> _runAroundParkedCars = new List<TrainCar>();

		private TrainCar _runAroundTargetWagon = null;

		private Coupler _runAroundTargetCoupler = null;

		private bool _runAroundUncoupled = false;

		private bool _runAroundPassedFrontThroat = false;

		private bool _runAroundPassedRearThroat = false;

		private float _runAroundRecommissionTimer = 0f;

		private int _runAroundSubPathIndex = 0;

		// CRITICAL INVARIANT [WRK-16]: Standalone Run-Around Order latch — a Haul-Task-free maneuver that parks on completion.
		private bool _standaloneRunAround = false;

		private bool _runAroundAbortCheckingForward = false;

		private float _runAroundAbortPullRev = 1f;

		private ReverseShoveStage _reverseShoveStage = ReverseShoveStage.None;

		private ReverseShovePlan _reverseShovePlan = null;

		private float _reverseShoveTimer = 0f;

		private float _reverseShoveBlockedTimer = 0f;

		private float _reverseShoveStallTimer = 0f;

		private Vector3 _reverseShoveLastProgressPos = Vector3.zero;

		private float _reverseShoveInitialPullingReverser = 1f;

		private bool _reverseShoveReachedStem = false;

		private int _reverseShovePathIndex = 0;

		private DestinationShoveStage _destinationShoveStage = DestinationShoveStage.None;

		private DestinationReverseShovePlan _destinationShovePlan = null;

		private float _destinationShoveTimer = 0f;

		private float _destinationShoveBlockedTimer = 0f;

		private float _destinationShoveStallTimer = 0f;

		private Vector3 _destinationShoveLastProgressPos = Vector3.zero;

		private int _destinationShovePathIndex = 0;

		private float _destinationShovePullingReverser = 1f;

		private readonly Dictionary<Junction, float> _turnaroundSwitchCooldowns = new Dictionary<Junction, float>();

		// CRITICAL INVARIANT [WRK-14]: Intermediate Consist Set-Out runtime state
		private SetOutStage _setOutStage = SetOutStage.None;

		private int _setOutRequestedCount = 0;

		private float _setOutStageTimer = 0f;

		private float _setOutPipeVerifyTimer = 0f;

		private bool _setOutUncoupled = false;

		private bool _setOutClearanceBlockedNotified = false;

		private RailTrack _setOutDestTrack = null;

		private bool _setOutDestForward = true;

		private readonly List<TrainCar> _setOutKeptCars = new List<TrainCar>();

		private readonly List<TrainCar> _setOutDroppedCars = new List<TrainCar>();

		private Coupler _setOutKeepCoupler = null;

		private Coupler _setOutDropCoupler = null;

		private bool _isApproachStaging;

		private float _approachStagingPollTimer;

		private float _approachStagingToastCooldown;

		// CRITICAL INVARIANT [WRK-10]: approach-staging state; do not clear _workerStagingStopDistToDest/_workerCandidateTracksScratch on reset
		private bool _isWorkerApproachStaging;

		private bool _workerStagingHasStopLine;

		private float _workerStagingStopDistToDest;

		private bool _workerStagingIsAutoTrack;

		private StationController _workerStagingStation;

		private bool _workerAltSearchExhausted;

		private bool _workerAltCandidatesReady;

		private float _workerApproachAuditTimer;

		private readonly List<RailTrack> _workerCandidateTracksScratch = new List<RailTrack>();

		private static readonly Dictionary<Signals.Game.Signal, float> s_signalWakeupCooldowns = new Dictionary<Signals.Game.Signal, float>();

		private bool _isHornPatternActive;

		private float _hornStepTimer;

		private int _hornStepIndex;

		private bool _isStartingEngine;

		private bool _isEmergencyStop;

		private bool _holdAtNextLoopRequested;

		private bool _isHoldingAtLoop;

		private float _workerObstructionHoldTimer;

		private float _workerBlockedAlertCooldown;

		private bool _workerBlockedEvalInProgress;

		private int _workerBlockedEvalStep;

		private bool _hasPendingWorkerBlockedAlert;

		private string _workerBlockedReason = string.Empty;

		private RailPath _precalculatedWorkerBypassPath;

		private bool _precalculatedWorkerBypassIsShunting;

		private Signals.Game.Signal _precalculatedWorkerBypassSignal;

		private Signals.Game.Signal _precalculatedWorkerBypassTargetSignal;

		private bool _hasPrecalculatedWorkerPassingLoop;

		private Junction _precalculatedWorkerLoopSwitch;

		private byte _precalculatedWorkerLoopBranch;

		private RailTrack _precalculatedWorkerLoopTrack;

		private readonly List<SignalRegistry.UpcomingSignal> _upcomingSignals = new List<SignalRegistry.UpcomingSignal>();

		private readonly List<SignalRegistry.UpcomingSignal> _filteredSignalsCache = new List<SignalRegistry.UpcomingSignal>();

		private readonly List<RailTrack> _corridorTracksCache = new List<RailTrack>();

		private readonly HashSet<RailTrack> _reservedTracks = new HashSet<RailTrack>();

		private readonly HashSet<Signals.Game.Signal> _reservedDVSignals = new HashSet<Signals.Game.Signal>();

		// CRITICAL INVARIANT [WRK-GATE-1]: origin-yard clearance window — starts true (main-only reservations), re-armed false at leg start, self-clears on yard exit (D1)
		private bool _hasClearedOriginYard = true;

		private string _originYardId;

		// TrackID.yardId is a public FIELD (not a property) on DV.Logic.Job.TrackID; AccessTools.PropertyGetter would return null and throw.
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

		private RailTrack _obstacleTrack;

		private float _obstacleRerouteCooldown;

		private float _signalRerouteCooldown;

		private float _signalWaitRetryTimer = 5f;

		private float _stoppedAtRedTimer;

		private float _stuckRecoveryCooldown = 10f;

		private bool _isOnSightShuntingMode;

		private bool _isSelfBlockedShunting;

		private Signals.Game.Signal _shuntingBypassedSignal;

		private Signals.Game.Signal _shuntingTargetSignal;

		private RailTrack _shuntingTargetTrack;

		private double _shuntingTargetSpan;

		private int _shuntingTargetTrackPathIndex = -1;

		private float _lastShuntingTargetDistance = float.PositiveInfinity;

		private bool _shuntingTargetWasClear;

		private readonly HashSet<Junction> _seenSwitchesThisPass = new HashSet<Junction>();

		private readonly HashSet<RailTrack> _selfOccupiedTracksScratch = new HashSet<RailTrack>();

		private readonly HashSet<string> _keepCorridorIdsScratch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		private float _heavySensorUpdateCooldown = 0f;

		private float _pathUpdateCooldown = 0f;

		private readonly HashSet<RailTrack> _desiredReservationsScratch = new HashSet<RailTrack>();

		private readonly HashSet<Signals.Game.Signal> _desiredSignalReservationsScratch = new HashSet<Signals.Game.Signal>();

		private readonly List<Signals.Game.Signal> _sigsToReleaseScratch = new List<Signals.Game.Signal>();

		private readonly List<RailTrack> _tracksToReleaseScratch = new List<RailTrack>();

		private readonly List<Junction> _lockedSwitchesScratch = new List<Junction>();

		private readonly List<RailTrack> _candidateTracksScratch = new List<RailTrack>();

		private bool _isObstacleComingHeadOn;

		private bool _isObstacleSameDirection;

		private bool _hasPendingDivergingSwitchHold;

		private float _pendingDivergingSwitchDistance = float.PositiveInfinity;

		private float _obstacleWaitTimer;

		private Task<RailPath> _rerouteTask;

		private string _rerouteTaskKey;

		private bool _reroutePending;

		private readonly Dictionary<string, float> _consumedRerouteKeys = new Dictionary<string, float>();

		private float _rightHandRealignCooldown = 8f;

		private Task<RailPath> _rightHandRealignTask;

		private int _rightHandRealignAnchorIndex = -1;

		private RailTrack _rightHandRealignAnchorTrack;

		private RailTrack _rightHandRealignDestTrack;

		private int _rightHandRealignBaselineWrongEdges;

		private float _rightHandRealignBaselineWrongMeters;

		private float _speedProfileUpdateCooldown = 0f;

		private readonly List<bool> _amperagePortIsTotal = new List<bool>();

		private bool _cachedLocoIdentityInitialized;

		private bool _cachedIsDE2;

		private bool _cachedIsDE6;

		private bool _cachedIsBE2;

		private int _cachedNumMotors = 1;

		private float _breakerCheckCooldown = 0f;

		// CRITICAL INVARIANT [WRK-10]: zero-latency, read-only staging latch consumed by WorkerManager & radio readers; consumers never write the backing field
		public bool IsWorkerApproachStaging
		{
			get
			{
				return _isWorkerApproachStaging;
			}
		}

		public bool IsApproachStaging
		{
			get
			{
				return _isApproachStaging;
			}
		}

		public TrainCar TrainCar
		{
			get
			{
				return _trainCar;
			}
		}

		public string LocoId
		{
			get
			{
				if (!string.IsNullOrEmpty(_cachedLocoId))
				{
					return _cachedLocoId;
				}
				if (_trainCar != null && _trainCar.logicCar != null)
				{
					string carId = ModCompatManager.GetCarId(_trainCar);
					if (!string.IsNullOrEmpty(carId))
					{
						_cachedLocoId = carId;
						return _cachedLocoId;
					}
				}
				return "Loco";
			}
		}

		public EngineState State
		{
			get
			{
				return _state;
			}
			private set
			{
				if (_state != value)
				{
					EngineState state = _state;
					_state = value;
					if (this.OnStateChanged != null)
					{
						this.OnStateChanged(state, _state);
					}
				}
			}
		}

		public float CurrentSpeedKmh { get; private set; }

		public float CurrentSpeedMs { get; private set; }

		public float TargetSpeedKmh { get; private set; }

		public float TargetSpeedMs { get; private set; }

		public float TargetDirection { get; set; }

		public PIDController ThrottlePID { get; private set; }

		public PIDController BrakePID { get; private set; }

		public SpeedProfileGenerator SpeedProfiler { get; private set; }

		public List<RailTrack> UpcomingTracks
		{
			get
			{
				return _upcomingTracks;
			}
		}

		public List<Vector3> LevelCrossings
		{
			get
			{
				return _levelCrossings;
			}
		}

		public Signals.Game.Signal ApproachingSignal { get; set; }

		public float DistanceToSignal { get; set; }

		public Signals.Game.Signal GoverningSignal { get; set; }

		public float DistanceToGoverningSignal { get; set; }

		public float DistanceToRedSignal
		{
			get
			{
				if (ApproachingSignal != null && DistanceToSignal < 2000f)
				{
					Signals.Game.Signal signal = ((ApproachingSignal.Parent != null) ? ApproachingSignal.Parent : ApproachingSignal);
					Signals.Game.Signal signal2 = ((_shuntingBypassedSignal != null && _shuntingBypassedSignal.Parent != null) ? _shuntingBypassedSignal.Parent : _shuntingBypassedSignal);
					if ((!_isOnSightShuntingMode || (signal != signal2 && ApproachingSignal != signal2)) && signal != null && signal.IsOn && signal.CurrentAspect != null)
					{
						AspectBaseDefinition definition = signal.CurrentAspect.GetDefinition();
						if (signal.CurrentAspect.DisallowPassing || (definition != null && definition.DisallowPassing))
						{
							return DistanceToSignal;
						}
					}
				}
				if (_upcomingSignals != null && _upcomingSignals.Count > 0)
				{
					for (int i = 0; i < _upcomingSignals.Count; i++)
					{
						SignalRegistry.UpcomingSignal upcomingSignal = _upcomingSignals[i];
						if (upcomingSignal.Signal == null)
						{
							continue;
						}
						Signals.Game.Signal signal3 = ((upcomingSignal.Signal.Parent != null) ? upcomingSignal.Signal.Parent : upcomingSignal.Signal);
						Signals.Game.Signal signal2 = ((_shuntingBypassedSignal != null && _shuntingBypassedSignal.Parent != null) ? _shuntingBypassedSignal.Parent : _shuntingBypassedSignal);
						if ((!_isOnSightShuntingMode || (signal3 != signal2 && upcomingSignal.Signal != signal2)) && signal3 != null && signal3.IsOn && signal3.CurrentAspect != null)
						{
							AspectBaseDefinition definition = signal3.CurrentAspect.GetDefinition();
							if (signal3.CurrentAspect.DisallowPassing || (definition != null && definition.DisallowPassing))
							{
								return upcomingSignal.Distance;
							}
						}
					}
				}
				return float.PositiveInfinity;
			}
		}

		public float DistanceToObstacle { get; set; }

		public float EffectiveObstacleDistance
		{
			get
			{
				return Mathf.Min(DistanceToObstacle, Mathf.Min(_corridorHoldDistance, _switchHoldDistance));
			}
		}

		public float DistanceToDestination { get; set; }

		public bool IsStationDestination { get; set; }

		public bool IsTerminusDestination { get; set; }

		public float TerminusArrivalTime { get; private set; }

		public bool HasArrivedAtDestination { get; private set; }

		public bool IsEmergencyStopped
		{
			get
			{
				return _isEmergencyStop;
			}
		}

		public bool HoldAtNextLoopRequested
		{
			get
			{
				return _holdAtNextLoopRequested;
			}
		}

		public bool IsHoldingAtLoop
		{
			get
			{
				return _isHoldingAtLoop;
			}
		}

		public bool HasPendingWorkerBlockedAlert
		{
			get
			{
				return _hasPendingWorkerBlockedAlert;
			}
		}

		public string WorkerBlockedReason
		{
			get
			{
				return _workerBlockedReason;
			}
		}

		public bool HasPrecalculatedWorkerBypass
		{
			get
			{
				return _precalculatedWorkerBypassPath != null && _precalculatedWorkerBypassPath.IsValid && _precalculatedWorkerBypassPath.Tracks != null && _precalculatedWorkerBypassPath.Tracks.Count > 1;
			}
		}

		public bool PrecalculatedWorkerBypassIsShunting
		{
			get
			{
				return _precalculatedWorkerBypassIsShunting;
			}
		}

		public bool HasPrecalculatedWorkerPassingLoop
		{
			get
			{
				return _hasPrecalculatedWorkerPassingLoop && _precalculatedWorkerLoopSwitch != null && _precalculatedWorkerLoopTrack != null;
			}
		}

		public bool IsOnSightShuntingMode
		{
			get
			{
				return _isOnSightShuntingMode;
			}
		}

		public List<SignalBlockInfo> UpcomingSignalBlocks
		{
			get
			{
				return _upcomingSignalBlocks;
			}
		}

		public List<TrainCar> RegisteredConsistCars
		{
			get
			{
				return _registeredConsistCars;
			}
		}

		public float ConsistLengthMeters
		{
			get
			{
				List<TrainCar> list = ((_registeredConsistCars.Count > 0) ? _registeredConsistCars : ((_trainCar != null && _trainCar.trainset != null) ? _trainCar.trainset.cars : null));
				if (list == null || list.Count == 0)
				{
					return 20f;
				}
				float num = 0f;
				for (int i = 0; i < list.Count; i++)
				{
					TrainCar trainCar = list[i];
					if (!(trainCar == null))
					{
						num += ((trainCar.InterCouplerDistance > 0f) ? trainCar.InterCouplerDistance : 15f);
					}
				}
				return num;
			}
		}

		public int ConsistCarCount
		{
			get
			{
				List<TrainCar> list = ((_registeredConsistCars.Count > 0) ? _registeredConsistCars : ((_trainCar != null && _trainCar.trainset != null) ? _trainCar.trainset.cars : null));
				return (list == null || list.Count <= 0) ? 1 : list.Count;
			}
		}

		public float ConsistTotalMassTons
		{
			get
			{
				List<TrainCar> list = ((_registeredConsistCars.Count > 0) ? _registeredConsistCars : ((_trainCar != null && _trainCar.trainset != null) ? _trainCar.trainset.cars : null));
				if (list == null || list.Count == 0)
				{
					if (_trainCar != null && _trainCar.massController != null && _trainCar.massController.TotalMass > 0f)
					{
						return _trainCar.massController.TotalMass / 1000f;
					}
					return 80f;
				}
				float num = 0f;
				for (int i = 0; i < list.Count; i++)
				{
					TrainCar trainCar = list[i];
					if (!(trainCar == null))
					{
						float num2 = ((trainCar.massController != null && trainCar.massController.TotalMass > 0f) ? trainCar.massController.TotalMass : 45000f);
						num += num2;
					}
				}
				return num / 1000f;
			}
		}

		public bool HasConsistDerailed { get; private set; }

		public string OriginStationName { get; set; }

		public string DestinationStationName { get; set; }

		public string DestinationTrackName { get; set; }

		public RailPath CurrentPath { get; set; }

		public int CurrentPathTrackIndex { get; private set; }

		public float StationDwellDuration { get; set; }

		public float DwellTimeRemaining { get; private set; }

		public float SpeedToleranceKmh { get; set; }

		public float ThrottleSlewRate { get; set; }

		public float BrakeSlewRate { get; set; }

		public float DynamicBrakeSlewRate { get; set; }

		public float CommandedThrottle
		{
			get
			{
				return _commandedThrottle;
			}
		}

		public float CommandedTrainBrake
		{
			get
			{
				return _commandedTrainBrake;
			}
		}

		public float CommandedDynamicBrake
		{
			get
			{
				return _commandedDynamicBrake;
			}
		}

		public float CommandedIndependentBrake
		{
			get
			{
				return _commandedIndependentBrake;
			}
		}

		public float CommandedReverser
		{
			get
			{
				return _commandedReverser;
			}
		}

		public float DesiredReverser
		{
			get
			{
				return _desiredReverser;
			}
		}

		public float CurrentThrottle
		{
			get
			{
				return _currentThrottle;
			}
		}

		public float CurrentTrainBrake
		{
			get
			{
				return _currentTrainBrake;
			}
		}

		public float CurrentDynamicBrake
		{
			get
			{
				return _currentDynamicBrake;
			}
		}

		public float CurrentIndependentBrake
		{
			get
			{
				return _currentIndependentBrake;
			}
		}

		public float CurrentReverser
		{
			get
			{
				return _currentReverser;
			}
		}

		public RailTrack CurrentTrack
		{
			get
			{
				if (_trainCar != null)
				{
					if (_trainCar.FrontBogie != null && _trainCar.FrontBogie.track != null)
					{
						return _trainCar.FrontBogie.track;
					}
					if (_trainCar.RearBogie != null && _trainCar.RearBogie.track != null)
					{
						return _trainCar.RearBogie.track;
					}
				}
				return null;
			}
		}

		public DM3TransmissionController DM3Controller
		{
			get
			{
				return _dm3Controller;
			}
		}

		public SpeedProfileResult CurrentSpeedProfile { get; private set; }

		public float SpawnTime { get; private set; }

		public float StationaryTimer { get; private set; }

		public bool IsWorkerDriven { get; set; }

		public bool IsPassingEncounter { get; set; }

		public bool IsWheelSlipping
		{
			get
			{
				return _isWheelSlipping;
			}
		}

		public bool IsWheelSliding
		{
			get
			{
				return _isWheelSliding;
			}
		}

		public bool IsLocoWheelSliding
		{
			get
			{
				return _isLocoWheelSliding;
			}
		}

		public float SlipThrottleReduction
		{
			get
			{
				return _slipThrottleReduction;
			}
		}

		public float WspBrakeAuthority
		{
			get
			{
				return _wspBrakeAuthority;
			}
		}

		public HillLaunchStage HillStage { get; private set; }

		public bool IsPermanentlyStalled { get; private set; }

		public float HillEquilibriumThrottle { get; private set; }

		public float StalledTime { get; private set; }

		public bool IsLocoDE2
		{
			get
			{
				if (_trainCar == null)
				{
					return false;
				}
				if (_trainCar.carType == TrainCarType.LocoShunter)
				{
					return true;
				}
				string text = ((_trainCar.carLivery != null) ? _trainCar.carLivery.id : "");
				return text.IndexOf("DE2", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Shunter", StringComparison.OrdinalIgnoreCase) >= 0;
			}
		}

		public bool IsLocoDE6
		{
			get
			{
				if (_trainCar == null)
				{
					return false;
				}
				if (_trainCar.carType == TrainCarType.LocoDiesel)
				{
					return true;
				}
				string text = ((_trainCar.carLivery != null) ? _trainCar.carLivery.id : "");
				return text.IndexOf("DE6", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Diesel", StringComparison.OrdinalIgnoreCase) >= 0;
			}
		}

		public bool IsLocoDH4
		{
			get
			{
				if (_trainCar == null)
				{
					return false;
				}
				if (_trainCar.carType == TrainCarType.LocoDH4)
				{
					return true;
				}
				string text = ((_trainCar.carLivery != null) ? _trainCar.carLivery.id : "");
				return text.IndexOf("DH4", StringComparison.OrdinalIgnoreCase) >= 0;
			}
		}

		public float MaxRatedTractiveEffortNewtons
		{
			get
			{
				if (IsLocoDE6)
				{
					return 420000f;
				}
				if (IsLocoDH4)
				{
					return 220000f;
				}
				if (IsLocoDM3)
				{
					return 160000f;
				}
				if (IsLocoDE2)
				{
					return 120000f;
				}
				return 100000f;
			}
		}

		public float CurrentMaxTemperature { get; private set; }

		public float CurrentAmpsPerTM { get; private set; }

		public float ThermalThrottleLimit { get; private set; }

		public float OvercurrentThrottleLimit { get; private set; }

		public bool IsOverheated { get; private set; }

		public bool IsDynamicBrakeThermalCut { get; private set; }

		public bool IsRollbackDetected { get; private set; }

		public bool IsHillLaunching { get; private set; }

		public bool IsLocoDM3
		{
			get
			{
				if (_dm3Controller != null && _dm3Controller.IsDM3)
				{
					return true;
				}
				if (_trainCar != null)
				{
					if (_trainCar.carType == TrainCarType.LocoDM3)
					{
						return true;
					}
					string text = ((_trainCar.carLivery != null) ? _trainCar.carLivery.id : "");
					if (text.IndexOf("DM3", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						return true;
					}
				}
				return false;
			}
		}

		public bool IsHoldingForCorridor
		{
			get
			{
				return _isHoldingForCorridor;
			}
		}

		public string CorridorHoldReason
		{
			get
			{
				return _corridorHoldReason;
			}
		}

		public ConsistType ConsistType
		{
			get
			{
				return _consistType;
			}
			set
			{
				_consistType = value;
			}
		}

		public float CurrentAccelerationMs2 { get; private set; }

		public bool HasAttemptedMomentumRunUp
		{
			get
			{
				return _hasAttemptedMomentumRunUp;
			}
		}

		public bool IsIntentionalReverseActive
		{
			get
			{
				return _yieldReverseStage == YieldReverseStage.ReversingToPassingLoop
					|| _yieldReverseStage == YieldReverseStage.DuckingIntoPassingLoop
					|| _offRouteRecoveryStage == OffRouteRecoveryStage.ReversingBehindSwitch
					|| _reverseShoveStage == ReverseShoveStage.ShovingToTurnaround
					|| _destinationShoveStage == DestinationShoveStage.ShovingToDestination;
			}
		}

		public RunAroundStage CurrentRunAroundStage { get { return _runAroundStage; } }

		public ReverseShoveStage CurrentReverseShoveStage { get { return _reverseShoveStage; } }

		public DestinationShoveStage CurrentDestinationShoveStage { get { return _destinationShoveStage; } }

		public bool IsRunAroundActive { get { return _runAroundStage != RunAroundStage.None; } }

		/// <summary>True while the active Locomotive Run-Around was ordered as a Standalone Run-Around Order ([WRK-16]).</summary>
		public bool IsStandaloneRunAround { get { return _standaloneRunAround; } }

		public bool IsReverseShoveActive { get { return _reverseShoveStage != ReverseShoveStage.None; } }

		public bool IsDestinationShoveActive { get { return _destinationShoveStage != DestinationShoveStage.None; } }

		public bool HasPendingDestinationShovePlan { get { return _destinationShovePlan != null; } }

		public bool IsTurnaroundActive { get { return _runAroundStage != RunAroundStage.None || _reverseShoveStage != ReverseShoveStage.None || _destinationShoveStage != DestinationShoveStage.None; } }

		public IReadOnlyList<TrainCar> RunAroundParkedCars { get { return _runAroundParkedCars; } }

		public Trainset RunAroundParkedTrainset
		{
			get
			{
				if (_runAroundStage == RunAroundStage.None || !_runAroundUncoupled || _runAroundParkedCars.Count == 0)
					return null;
				for (int i = 0; i < _runAroundParkedCars.Count; i++)
				{
					var c = _runAroundParkedCars[i];
					if (c != null && c.trainset != null && (_trainCar == null || c.trainset != _trainCar.trainset))
						return c.trainset;
				}
				return null;
			}
		}

		public string TurnaroundStatusText
		{
			get
			{
				if (_runAroundStage != RunAroundStage.None)
				{
					switch (_runAroundStage)
					{
						case RunAroundStage.SecureConsist: return "RUN-AROUND: SECURING";
						case RunAroundStage.UncoupleLocomotive: return "RUN-AROUND: UNCOUPLING";
						case RunAroundStage.AdvancePastThroat: return "RUN-AROUND: HEADSHUNT";
						case RunAroundStage.TraverseLoop: return "RUN-AROUND: LOOP";
						case RunAroundStage.SwitchBack: return "RUN-AROUND: SWITCHBACK";
						case RunAroundStage.CouplingApproach: return "RUN-AROUND: COUPLING";
						case RunAroundStage.ConsistRecommission: return "RUN-AROUND: CHARGING AIR";
						case RunAroundStage.ReadyForDeparture: return "RUN-AROUND: DEPARTING";
					}
				}
				if (_reverseShoveStage != ReverseShoveStage.None)
				{
					switch (_reverseShoveStage)
					{
						case ReverseShoveStage.HaltingForShove: return "SHOVE: PREPARING";
						case ReverseShoveStage.ShovingToTurnaround: return "SHOVING <=15 KM/H";
						case ReverseShoveStage.AligningAndResuming: return "SHOVE: REALIGNING";
					}
				}
				if (_destinationShoveStage != DestinationShoveStage.None)
				{
					switch (_destinationShoveStage)
					{
						case DestinationShoveStage.HaltingForShove: return "DEST SHOVE: PREPARING";
						case DestinationShoveStage.ShovingToDestination: return "DEST SHOVE <=15 KM/H";
					}
				}
				return string.Empty;
			}
		}

		public SetOutStage CurrentSetOutStage { get { return _setOutStage; } }

		public bool IsSetOutActive { get { return _setOutStage != SetOutStage.None; } }

		public int SetOutRequestedCount { get { return _setOutRequestedCount; } }

		public IReadOnlyList<TrainCar> SetOutDroppedCars { get { return _setOutDroppedCars; } }

		public string SetOutStatusText
		{
			get
			{
				switch (_setOutStage)
				{
					case SetOutStage.SecuringCut:
						return _hasPendingWorkerBlockedAlert
							? "SET-OUT: CLEARANCE HOLD"
							: string.Format("SET-OUT: SECURING {0}c", _setOutRequestedCount);
					case SetOutStage.UncouplingCut:
						return string.Format("SET-OUT: UNCOUPLING {0}c", _setOutRequestedCount);
					case SetOutStage.VerifyingRetainedPipe:
						return "SET-OUT: VERIFYING AIR";
					default:
						return string.Empty;
				}
			}
		}

		public float DistToCorridorStart { get; private set; }

		public event Action<EngineState, EngineState> OnStateChanged;

		public event Action<AIEngineer> OnTerminusArrival;

		// CRITICAL INVARIANT [WRK-16]: fired exactly once after a Standalone Run-Around Order has parked the consist through
		// EnterTerminusStop(fireArrivalEvent: false), i.e. AFTER every switch lock / signal reservation has been released.
		public event Action<AIEngineer> OnStandaloneRunAroundCompleted;

		public void RegisterConsistCars(List<TrainCar> cars)
		{
			_registeredConsistCars.Clear();
			if (cars == null)
			{
				return;
			}
			for (int i = 0; i < cars.Count; i++)
			{
				TrainCar trainCar = cars[i];
				if (trainCar != null && !_registeredConsistCars.Contains(trainCar))
				{
					_registeredConsistCars.Add(trainCar);
				}
			}
			_portsInitialized = false;
		}

		public bool HoldsSignalReservation(Signals.Game.Signal signal)
		{
			if (signal == null)
			{
				return false;
			}
			return _reservedDVSignals.Contains(signal) || (signal.Parent != null && _reservedDVSignals.Contains(signal.Parent));
		}

		public bool HasActiveSignalReservation()
		{
			return _reservedDVSignals != null && _reservedDVSignals.Count > 0;
		}

		public float CalculateStoppingDistance()
		{
			float currentSpeedMs = CurrentSpeedMs;
			if (currentSpeedMs <= 0.5f)
			{
				return 20f;
			}
			float num = 0.5f;
			float trackWetness = GetTrackWetness();
			float b = ((IniConfigManager.Instance != null && IniConfigManager.Instance.Physics != null) ? IniConfigManager.Instance.Physics.WetDecelerationMultiplier : 0.6f);
			float num2 = Mathf.Lerp(1f, b, trackWetness);
			float num3 = Mathf.Max(0.2f, num * num2);
			float num4 = 2.5f;
			return currentSpeedMs * currentSpeedMs / (2f * num3) + currentSpeedMs * num4 + 20f;
		}

		public bool ShouldProtectSwitchLock(Junction junction)
		{
			if (junction == null)
			{
				return false;
			}
			// CRITICAL INVARIANT [AIE-20]: Once in TerminusStop, the parked train must immediately release and never re-lock any switches or track reservations.
			if (State == EngineState.TerminusStop || IsSetOutActive)
			{
				return false;
			}
			if (_trainCar != null)
			{
				TrainCar occupyingCar;
				if (SwitchController.IsSwitchPhysicallyOccupied(junction, out occupyingCar, _trainCar.trainset, RunAroundParkedTrainset))
				{
					return true;
				}
				// CRITICAL INVARIANT [WRK-13, JNC-04, QUIRK-05]: During turnaround maneuvers, yield switch locks FIRST when in
				// Co-Pilot Standby, blocked alert, or stationary E-stop (not trapped behind clearance monitors), check clearance
				// monitors and stationary player signal reservation (< 1.5 km/h), and protect only upcoming switches on the active stage.
				if (IsTurnaroundActive)
				{
					if (State == EngineState.CoPilotStandby
						|| _hasPendingWorkerBlockedAlert
						|| (_isEmergencyStop && CurrentSpeedKmh < 0.2f))
					{
						return false;
					}
					if (SwitchController.Instance != null && SwitchController.Instance.IsSwitchMonitoredForClearance(junction, this))
					{
						return true;
					}
					if (CurrentSpeedKmh < 1.5f && SignalRegistry.IsSwitchReservedByPlayerSignal(junction))
					{
						return false;
					}
					return IsJunctionOnActiveTurnaroundPath(junction);
				}
				if (SwitchController.Instance != null && SwitchController.Instance.IsSwitchMonitoredForClearance(junction, this))
				{
					return true;
				}
				// CRITICAL INVARIANT [AIE-26]: During Yield Reverse, never protect forward switches (such as a contested T-junction);
				// protect only the active trailing refuge switch and intermediate reverse-path switches while backing up.
				if (_yieldReverseStage != YieldReverseStage.None)
				{
					if (_yieldReverseStage == YieldReverseStage.ReversingToPassingLoop || _yieldReverseStage == YieldReverseStage.DuckingIntoPassingLoop)
					{
						if (junction == _trailingLoopSwitch || IsJunctionOnYieldReversePath(junction))
						{
							return !SignalRegistry.IsSwitchReservedByPlayerSignal(junction);
						}
					}
					return false;
				}
				Vector3 trailingCarPosition = GetTrailingCarPosition();
				Vector3 rhs = junction.position - trailingCarPosition;
				Vector3 lhs = _trainCar.transform.forward * ((TargetDirection >= 0f) ? 1f : (-1f));
				if (Vector3.Dot(lhs, rhs) < -20f)
				{
					return false;
				}
			}
			bool flag = false;
			Signals.Game.Signal signal = ((ApproachingSignal != null) ? ApproachingSignal : GoverningSignal);
			if (signal == null && _upcomingSignalBlocks != null && _upcomingSignalBlocks.Count > 0)
			{
				signal = _upcomingSignalBlocks[0].ExitSignal;
			}
			if (signal != null && (DistanceToSignal < 2000f || DistanceToGoverningSignal < 2000f))
			{
				Signals.Game.Signal signal2 = ((signal.Parent != null) ? signal.Parent : signal);
				if (signal2 != null && signal2.IsOn && signal2.CurrentAspect != null)
				{
					flag = signal2.CurrentAspect.DisallowPassing;
				}
			}
			if ((CurrentSpeedKmh < 1.5f && (State == EngineState.StationHold || State == EngineState.TerminusStop || DistanceToObstacle < 150f || _isHoldingForCorridor || _isHoldingInMultiTrack)) || _isApproachStaging)
			{
				return false;
			}
			// CRITICAL INVARIANT [AIE-19]: Protect switches in the immediate pre-signal block (Block 0) even when halted at Hp 0
			bool flag2 = false;
			if (_upcomingSignalBlocks != null && _upcomingSignalBlocks.Count > 0)
			{
				SignalBlockInfo signalBlockInfo = _upcomingSignalBlocks[0];
				if (signalBlockInfo != null && signalBlockInfo.Switches != null)
				{
					for (int i = 0; i < signalBlockInfo.Switches.Count; i++)
					{
						if (signalBlockInfo.Switches[i].Junction == junction)
						{
							flag2 = true;
							break;
						}
					}
				}
			}
			// CRITICAL INVARIANT [JNC-09]: Protect switches in the reserved signal block (Block 1 / direct signal reservation) when holding an active DVSignals reservation or actively aligning clear unaligned Block-1 crossover switches so ReleasePassedAndConflictingSwitches does not drop locks before Hp 1/Hp 2 clears
			bool canProtectClearUnalignedBlock1 = false;
			if (!flag2 && _playerYieldWaitTimer <= 0f && !_isHoldingForCorridor && !_isHoldingInMultiTrack && !_isEmergencyStop && !IsPermanentlyStalled && DistanceToObstacle >= 150f && State != EngineState.StationHold && State != EngineState.TerminusStop && State != EngineState.CoPilotStandby && !_isApproachStaging && _upcomingSignalBlocks != null && _upcomingSignalBlocks.Count > 1)
			{
				SignalBlockInfo block0 = _upcomingSignalBlocks[0];
				SignalBlockInfo block1 = _upcomingSignalBlocks[1];
				if (block0 != null && block0.IsClear && !block0.IsPlayerOccupied && block1 != null && block1.IsClear && !block1.IsPlayerOccupied && !block1.AreSwitchesAligned)
				{
					canProtectClearUnalignedBlock1 = true;
				}
			}
			if (!flag2 && _playerYieldWaitTimer <= 0f && (HasActiveSignalReservation() || canProtectClearUnalignedBlock1) && !SignalRegistry.IsSwitchReservedByPlayerSignal(junction))
			{
				if (HasActiveSignalReservation() && SignalRegistry.GetEngineerReservingSwitchSignal(junction) == this)
				{
					flag2 = true;
				}
				else if (_upcomingSignalBlocks != null && _upcomingSignalBlocks.Count > 1)
				{
					SignalBlockInfo reservedBlockInfo = _upcomingSignalBlocks[1];
					if (reservedBlockInfo != null && reservedBlockInfo.Switches != null)
					{
						for (int i = 0; i < reservedBlockInfo.Switches.Count; i++)
						{
							if (reservedBlockInfo.Switches[i].Junction == junction)
							{
								flag2 = true;
								break;
							}
						}
					}
				}
			}
			if (flag2)
			{
				return true;
			}
			if (CurrentSpeedKmh < 1.5f && flag)
			{
				return false;
			}
			// CRITICAL INVARIANT [AIE-18]: Never protect switches beyond the immediate entered block while yielding at a main signal
			if (_playerYieldWaitTimer > 0f)
			{
				return false;
			}
			if (_upcomingTracks != null && _upcomingTracks.Count > 1)
			{
				int num = Math.Min(_upcomingTracks.Count, 6);
				for (int j = 1; j < num; j++)
				{
					Junction junction2;
					byte requiredBranch;
					if (SignalRegistry.TryGetSwitchBetweenTracks(_upcomingTracks[j - 1], _upcomingTracks[j], out junction2, out requiredBranch) && junction2 == junction)
					{
						if (SignalRegistry.IsSwitchReservedByPlayerSignal(junction))
						{
							return false;
						}
						return true;
					}
				}
			}
			if (CurrentSpeedKmh < 1.5f)
			{
				return false;
			}
			if (_upcomingSignalBlocks != null && _upcomingSignalBlocks.Count > 1)
			{
				SignalBlockInfo signalBlockInfo = _upcomingSignalBlocks[0];
				SignalBlockInfo signalBlockInfo2 = _upcomingSignalBlocks[1];
				bool flag3 = false;
				if (signalBlockInfo2 != null && signalBlockInfo2.Switches != null)
				{
					for (int i = 0; i < signalBlockInfo2.Switches.Count; i++)
					{
						if (signalBlockInfo2.Switches[i].Junction == junction)
						{
							flag3 = true;
							break;
						}
					}
				}
				if (flag3)
				{
					Signals.Game.Signal signal3 = ((signalBlockInfo != null) ? signalBlockInfo.ExitSignal : ApproachingSignal);
					if (signal3 != null && signal3.Parent != null)
					{
						signal3 = signal3.Parent;
					}
					if (signal3 != null && signal3.IsOn && signal3.CurrentAspect != null && !signal3.CurrentAspect.DisallowPassing)
					{
						float num2 = ((signalBlockInfo != null && signalBlockInfo.DistanceToExit > 0f) ? signalBlockInfo.DistanceToExit : DistanceToSignal);
						float num3 = CalculateStoppingDistance();
						if (num2 <= num3)
						{
							return true;
						}
					}
					return false;
				}
			}
			return false;
		}

		// CRITICAL INVARIANT [AIE-18]: Main Signal Yield Feasibility & 120s Hold Execution for Player Switch Contention
		public bool CanYieldToPlayerAtSwitch(Junction targetJunction)
		{
			if (targetJunction == null || _trainCar == null)
			{
				return false;
			}
			// CRITICAL INVARIANT [WRK-13]: Turnaround trains reverse with stale TargetDirection and no mainline governing signal;
			// never allow main-signal yield to unlock switches ahead of a moving turnaround consist (standby/blocked yield runs in ShouldProtectSwitchLock).
			if (IsTurnaroundActive)
			{
				return false;
			}
			TrainCar occupyingCar;
			if (SwitchController.IsSwitchPhysicallyOccupied(targetJunction, out occupyingCar, _trainCar.trainset))
			{
				return false;
			}
			if (SwitchController.Instance != null && SwitchController.Instance.IsSwitchMonitoredForClearance(targetJunction, this))
			{
				return false;
			}
			Vector3 trailingCarPosition = GetTrailingCarPosition();
			Vector3 rhs = targetJunction.position - trailingCarPosition;
			Vector3 lhs = _trainCar.transform.forward * ((TargetDirection >= 0f) ? 1f : (-1f));
			if (Vector3.Dot(lhs, rhs) < -20f)
			{
				return true;
			}
			if (_upcomingSignalBlocks != null && _upcomingSignalBlocks.Count > 0)
			{
				SignalBlockInfo block0 = _upcomingSignalBlocks[0];
				if (block0 != null && block0.EntrySignal == null && block0.Switches != null)
				{
					for (int i = 0; i < block0.Switches.Count; i++)
					{
						if (block0.Switches[i].Junction == targetJunction)
						{
							return false;
						}
					}
				}
			}
			if (_playerYieldWaitTimer > 0f && _yieldGoverningSignal != null)
			{
				return true;
			}
			Signals.Game.Signal govSig = GoverningSignal;
			float distToGovSig = DistanceToGoverningSignal;
			if (govSig == null || !SignalRegistry.IsMainSignal(govSig) || distToGovSig <= 0f || float.IsInfinity(distToGovSig))
			{
				return false;
			}
			float distanceToSwitch = Vector3.Distance(_trainCar.transform.position, targetJunction.position);
			if (_upcomingTracks != null && _upcomingTracks.Count > 1)
			{
				float accumDist = 0f;
				bool foundFirstJunc = false;
				for (int j = 1; j < _upcomingTracks.Count; j++)
				{
					Junction junc;
					byte reqBranch;
					if (SignalRegistry.TryGetSwitchBetweenTracks(_upcomingTracks[j - 1], _upcomingTracks[j], out junc, out reqBranch) && junc != null)
					{
						if (!foundFirstJunc)
						{
							accumDist = Vector3.Distance(_trainCar.transform.position, junc.position);
							foundFirstJunc = true;
						}
						if (junc == targetJunction)
						{
							distanceToSwitch = Mathf.Max(distanceToSwitch, accumDist);
							break;
						}
					}
					if (foundFirstJunc && _upcomingTracks[j] != null && _upcomingTracks[j].curve != null)
					{
						accumDist += _upcomingTracks[j].curve.length;
					}
				}
			}
			if (distToGovSig >= distanceToSwitch)
			{
				return false;
			}
			if (distToGovSig < CalculateStoppingDistance())
			{
				return false;
			}
			return true;
		}

		public bool TryRequestPlayerSwitchYield(Junction targetJunction)
		{
			if (!CanYieldToPlayerAtSwitch(targetJunction))
			{
				return false;
			}
			if (_trainCar != null && targetJunction != null)
			{
				Vector3 trailingCarPosition = GetTrailingCarPosition();
				Vector3 rhs = targetJunction.position - trailingCarPosition;
				Vector3 lhs = _trainCar.transform.forward * ((TargetDirection >= 0f) ? 1f : (-1f));
				if (Vector3.Dot(lhs, rhs) < -20f)
				{
					if (SwitchController.Instance != null)
					{
						SwitchController.Instance.ReleaseSwitch(targetJunction, this);
					}
					return true;
				}
			}
			Signals.Game.Signal govSig = ((GoverningSignal != null) ? GoverningSignal : _yieldGoverningSignal);
			_playerYieldWaitTimer = 120f;
			_yieldContendedSwitch = targetJunction;
			_yieldGoverningSignal = govSig;
			_stoppedSwitchAlignCooldown = Mathf.Max(_stoppedSwitchAlignCooldown, 5f);
			_stoppedAtRedTimer = 0f;
			_obstacleWaitTimer = 0f;
			if (!float.IsInfinity(DistanceToGoverningSignal))
			{
				_switchHoldDistance = Mathf.Min(_switchHoldDistance, Mathf.Max(0f, DistanceToGoverningSignal - 15f));
			}
			IList<SwitchInfo> immediateSwitches = null;
			if (_upcomingSignalBlocks != null && _upcomingSignalBlocks.Count > 0 && _upcomingSignalBlocks[0] != null && _upcomingSignalBlocks[0].EntrySignal == null)
			{
				immediateSwitches = _upcomingSignalBlocks[0].Switches;
			}
			if (SwitchController.Instance != null)
			{
				SwitchController.Instance.ReleaseDownstreamLocksForYield(this, targetJunction, immediateSwitches);
			}
			if (_reservedDVSignals.Count > 0)
			{
				_sigsToReleaseScratch.Clear();
				foreach (Signals.Game.Signal sig in _reservedDVSignals)
				{
					_sigsToReleaseScratch.Add(sig);
				}
				for (int i = 0; i < _sigsToReleaseScratch.Count; i++)
				{
					SignalRegistry.ClearDVSignalReservation(_sigsToReleaseScratch[i]);
				}
				_reservedDVSignals.Clear();
			}
			if (ApproachingSignal != null)
			{
				SignalRegistry.ClearDVSignalReservation(ApproachingSignal);
			}
			if (govSig != null && govSig != ApproachingSignal)
			{
				SignalRegistry.ClearDVSignalReservation(govSig);
			}
			Main.LogDebug(string.Format("[AITraffic] Train '{0}' yielding switch '{1}' to player before main signal '{2}' (dist={3:F1}m, stopDist={4:F1}m). Holding for 120s.", LocoId, targetJunction.name, SignalRegistry.GetSignalName(govSig), DistanceToGoverningSignal, CalculateStoppingDistance()));
			return true;
		}

		private static bool DoesPathTraverseJunction(IList<RailTrack> tracks, int startIndex, Junction targetJunction)
		{
			if (tracks == null || targetJunction == null || startIndex < 0 || startIndex >= tracks.Count - 1)
			{
				return false;
			}
			for (int i = startIndex; i < tracks.Count - 1; i++)
			{
				Junction sw;
				byte br;
				if (SignalRegistry.TryGetSwitchBetweenTracks(tracks[i], tracks[i + 1], out sw, out br) && sw == targetJunction)
				{
					return true;
				}
			}
			return false;
		}

		private void ClearPlayerYieldHoldIfSwitchAbandoned(IList<RailTrack> tracks, int startIndex)
		{
			if (_playerYieldWaitTimer <= 0f)
			{
				return;
			}
			if (_yieldContendedSwitch != null && DoesPathTraverseJunction(tracks, startIndex, _yieldContendedSwitch))
			{
				return;
			}
			_playerYieldWaitTimer = 0f;
			_yieldContendedSwitch = null;
			_yieldGoverningSignal = null;
			_stoppedSwitchAlignCooldown = 0f;
			_switchHoldDistance = float.PositiveInfinity;
		}

		private void OnDynamicPathAdopted(RailPath newPath, int startIndex)
		{
			if (newPath != null && newPath.Tracks != null)
			{
				ClearPlayerYieldHoldIfSwitchAbandoned(newPath.Tracks, startIndex);
			}
			_isHoldingForCorridor = false;
			_isHoldingInMultiTrack = false;
			_corridorHoldReason = null;
			_corridorHoldDistance = float.PositiveInfinity;
			_corridorClearConfirmTimer = 0f;
			_heavySensorUpdateCooldown = 0f;
			_corridorCheckCooldown = 0f;
			_speedProfileUpdateCooldown = 0f;
		}

		// CRITICAL INVARIANT [QUIRK-04]: Event-Driven Signal Wake-Up Debouncing
		public static void ClearSignalWakeupCooldowns()
		{
			s_signalWakeupCooldowns.Clear();
		}

		private static void DebouncedWakeAndForceUpdateSignal(Signals.Game.Signal signal)
		{
			if (signal != null)
			{
				float time = Time.time;
				float value;
				if (!s_signalWakeupCooldowns.TryGetValue(signal, out value) || !(time - value < 0.5f))
				{
					s_signalWakeupCooldowns[signal] = time;
					SignalRegistry.WakeAndForceUpdateSignal(signal);
				}
			}
		}

		private void ClearShuntingState()
		{
			_isOnSightShuntingMode = false;
			_isSelfBlockedShunting = false;
			_shuntingBypassedSignal = null;
			_shuntingTargetSignal = null;
			_shuntingTargetTrack = null;
			_shuntingTargetSpan = 0.0;
			_shuntingTargetTrackPathIndex = -1;
			_shuntingTargetWasClear = false;
			_lastShuntingTargetDistance = float.PositiveInfinity;
		}

		private void SetShuntingTarget(Signals.Game.Signal signal, float distance = float.PositiveInfinity, bool isClear = false)
		{
			_shuntingTargetSignal = signal;
			_lastShuntingTargetDistance = distance;
			_shuntingTargetWasClear = isClear;
			_shuntingTargetTrack = null;
			_shuntingTargetSpan = 0.0;
			_shuntingTargetTrackPathIndex = -1;
			if (signal == null)
			{
				return;
			}
			Signals.Game.Signal signal2 = ((signal.Parent != null) ? signal.Parent : signal);
			RailTrack track;
			double span;
			if (SignalRegistry.TryGetSignalPlacement(signal2, out track, out span))
			{
				_shuntingTargetTrack = track;
				_shuntingTargetSpan = span;
				if (CurrentPath != null && CurrentPath.Tracks != null && track != null)
				{
					_shuntingTargetTrackPathIndex = CurrentPath.Tracks.IndexOf(track);
				}
			}
		}

		private void Awake()
		{
			_state = EngineState.Idle;
			TargetDirection = 1f;
			DistanceToSignal = float.PositiveInfinity;
			DistanceToObstacle = float.PositiveInfinity;
			DistanceToDestination = float.PositiveInfinity;
			StationDwellDuration = 45f;
			SpeedToleranceKmh = 1f;
			ThrottleSlewRate = 0.08f;
			BrakeSlewRate = 0.85f;
			DynamicBrakeSlewRate = 0.85f;
			_slipThrottleReduction = 1f;
			_thermalThrottleLimit = 1f;
			_overcurrentThrottleLimit = 1f;
			_isOverheated = false;
			_isDynamicBrakeThermalCut = false;
			IsOverheated = false;
			IsDynamicBrakeThermalCut = false;
			_rampThrottle = 0f;
			ClearShuntingState();
			SpawnTime = Time.time;
			StationaryTimer = 0f;
			_heavySensorUpdateCooldown = UnityEngine.Random.Range(0.25f, 0.5f);
			if (_trainCar == null)
			{
				_trainCar = GetComponent<TrainCar>();
			}
			InitializeControllers();
			if (TrafficManager.IsRunning && TrafficManager.Instance != null)
			{
				TrafficManager.Instance.RegisterEngineer(this);
			}
		}

		public void SetLockedPullingReverser(float pullingReverser)
		{
			_ambientLockedReverser = ((pullingReverser >= 0f) ? 1f : (-1f));
			_desiredReverser = _ambientLockedReverser;
			_commandedReverser = _ambientLockedReverser;
		}

		public void InitiateSpurEscape(Junction divergingSwitch, RailTrack recoveryTargetTrack, byte mainlineBranch, float pullingReverser)
		{
			SetLockedPullingReverser(pullingReverser);
			_offRouteDivergingSwitch = divergingSwitch;
			_offRouteRecoveryTargetTrack = recoveryTargetTrack;
			_offRouteMainlineBranch = mainlineBranch;
			_offRouteRecoveryStage = OffRouteRecoveryStage.Halting;
			_offRouteRecoveryTimer = 0f;
		}

		// CRITICAL INVARIANT [WRK-07]: Seamless multi-leg itinerary continuation without destroying AIEngineer or shutting down prime mover
		public void AssignNextItineraryLeg(
			RailPath nextPath,
			string originStationName,
			string destStationName,
			string destTrackName,
			float pullingReverser,
			Junction spurSwitch = null,
			RailTrack spurStemTrack = null,
			byte spurMainlineBranch = 0,
			TurnaroundPlan turnaroundPlan = null,
			RailTrack actualOriginTrack = null)
		{
			ClearTurnaroundState();
			ClearDestinationShoveState();
			ClearSetOutState();
			CurrentPath = nextPath;
			CurrentPathTrackIndex = 0;
			DistanceToDestination = ((nextPath != null) ? nextPath.TotalDistance : 0f);
			OriginStationName = originStationName ?? "Yard";
			DestinationStationName = destStationName ?? "Destination";
			DestinationTrackName = destTrackName ?? string.Empty;
			IsStationDestination = false;
			IsTerminusDestination = true;
			HasArrivedAtDestination = false;
			StationaryTimer = 0f;
			_isApproachStaging = false;
			_approachStagingPollTimer = 0f;
			// D1: re-arm the origin-yard clearance window for this leg (use actualOriginTrack when turnaround departs from a distant stem)
			_hasClearedOriginYard = false;
			_originYardId = null;
			RailTrack yardOriginTrack = actualOriginTrack ?? ((nextPath != null && nextPath.Tracks != null && nextPath.Tracks.Count > 0) ? nextPath.Tracks[0] : null);
			if (yardOriginTrack != null)
			{
				var originLogicTrack = AITraffic.Compat.ModCompatManager.GetLogicTrack(yardOriginTrack);
				if (originLogicTrack?.ID != null)
				{
					_originYardId = s_trackYardIdGetter(originLogicTrack.ID);
				}
			}
			// CS-2: CRITICAL INVARIANT [WRK-10] — frame-atomic staging reset on leg assignment
			ClearWorkerApproachStaging();
			ClearRightHandRealignState();
			_isEmergencyStop = false;
			_holdAtNextLoopRequested = false;
			_isHoldingAtLoop = false;
			ResetWorkerBlockedAlertState(0f);
			ClearShuntingState();

			bool isRunAroundStart = (turnaroundPlan != null && turnaroundPlan.Kind == TurnaroundKind.RunAround && turnaroundPlan.RunAround != null);
			if (!isRunAroundStart)
			{
				ReleaseAllConsistHandbrakes();
				if (_controlsOverrider != null && _controlsOverrider.Handbrake != null)
				{
					_controlsOverrider.Handbrake.Set(0f);
				}
				if (_trainCar != null && _trainCar.brakeSystem != null)
				{
					_trainCar.brakeSystem.SetHandbrakePosition(0f, true);
				}
			}

			_offRouteRecoveryStage = OffRouteRecoveryStage.None;
			_offRouteDivergingSwitch = null;
			_offRouteRecoveryTargetTrack = null;

			// CRITICAL INVARIANT [WRK-13]: Configure turnaround state BEFORE BeginWorkerCoPilotSession() and EnsureEngineRunning()
			// so StartEngineSequence never drops brakes or flips reverser to forward mid-turnaround.
			if (isRunAroundStart)
			{
				if (!InitiateRunAround(turnaroundPlan.RunAround, pullingReverser))
				{
					SetLockedPullingReverser(pullingReverser);
				}
			}
			else if (turnaroundPlan != null
				&& (turnaroundPlan.Kind == TurnaroundKind.ReverseShoveSwitchback || turnaroundPlan.Kind == TurnaroundKind.ReverseShoveToLoop)
				&& turnaroundPlan.ReverseShove != null)
			{
				InitiateReverseShove(turnaroundPlan.ReverseShove, pullingReverser);
			}
			else if (turnaroundPlan != null && turnaroundPlan.Kind == TurnaroundKind.LightEngineFlip)
			{
				SetLockedPullingReverser(-pullingReverser);
			}
			else if (turnaroundPlan != null && turnaroundPlan.Kind == TurnaroundKind.SpurEscape && turnaroundPlan.SpurSwitch != null && turnaroundPlan.SpurStemTrack != null)
			{
				InitiateSpurEscape(turnaroundPlan.SpurSwitch, turnaroundPlan.SpurStemTrack, turnaroundPlan.SpurMainlineBranch, pullingReverser);
			}
			else if (spurSwitch != null && spurStemTrack != null)
			{
				InitiateSpurEscape(spurSwitch, spurStemTrack, spurMainlineBranch, pullingReverser);
			}
			else
			{
				SetLockedPullingReverser(pullingReverser);
			}
			SetDestinationReverseShovePlan(turnaroundPlan != null ? turnaroundPlan.DestinationReverseShove : null);

			if (_dm3Controller != null && _dm3Controller.IsDM3)
			{
				_dm3Controller.SetParked(false);
			}
			// CRITICAL INVARIANT [AIE-23]: re-arm the 3.0 s takeover grace window, unlatch terminal park,
			// and sync control baselines on multi-leg departure before State becomes Idle / EnsureEngineRunning().
			BeginWorkerCoPilotSession();

			State = EngineState.Idle;
			EnsureEngineRunning();
		}

		private void OnDestroy()
		{
			try
			{
				if (_trainCar != null)
				{
					AILocomotiveLighting component = _trainCar.GetComponent<AILocomotiveLighting>();
					if (component != null)
					{
						component.Shutdown();
						UnityEngine.Object.Destroy(component);
					}
					ConsistEOTMarker.RemoveFromCar(_trainCar);
				}
				for (int i = 0; i < _registeredConsistCars.Count; i++)
				{
					TrainCar trainCar = _registeredConsistCars[i];
					if (trainCar != null)
					{
						AILocomotiveLighting component2 = trainCar.GetComponent<AILocomotiveLighting>();
						if (component2 != null)
						{
							component2.Shutdown();
							UnityEngine.Object.Destroy(component2);
						}
						ConsistEOTMarker.RemoveFromCar(trainCar);
					}
				}
				for (int i = 0; i < _runAroundParkedCars.Count; i++)
				{
					TrainCar parkedCar = _runAroundParkedCars[i];
					if (parkedCar != null)
					{
						AILocomotiveLighting parkedLight = parkedCar.GetComponent<AILocomotiveLighting>();
						if (parkedLight != null)
						{
							parkedLight.Shutdown();
							UnityEngine.Object.Destroy(parkedLight);
						}
						ConsistEOTMarker.RemoveFromCar(parkedCar);
					}
				}
				for (int i = 0; i < _setOutDroppedCars.Count; i++)
				{
					TrainCar droppedCar = _setOutDroppedCars[i];
					if (droppedCar != null)
					{
						AILocomotiveLighting.CleanupDetachedCarLighting(droppedCar);
					}
				}
				if (IsWorkerDriven)
				{
					if (_trainCar != null)
					{
						AIDamageImmunityPatches.UnregisterAISimComponents(_trainCar);
					}
					for (int i = 0; i < _registeredConsistCars.Count; i++)
					{
						TrainCar trainCar = _registeredConsistCars[i];
						if (trainCar != null && trainCar.IsLoco)
						{
							AIDamageImmunityPatches.UnregisterAISimComponents(trainCar);
						}
					}
					for (int i = 0; i < _runAroundParkedCars.Count; i++)
					{
						TrainCar parkedCar = _runAroundParkedCars[i];
						if (parkedCar != null)
						{
							AIDamageImmunityPatches.UnregisterAISimComponents(parkedCar);
						}
					}
					for (int i = 0; i < _setOutDroppedCars.Count; i++)
					{
						TrainCar droppedCar = _setOutDroppedCars[i];
						if (droppedCar != null)
						{
							AIDamageImmunityPatches.UnregisterAISimComponents(droppedCar);
						}
					}
				}
			}
			catch
			{
			}
			try
			{
				if (RailGraph.Instance != null && RailGraph.Instance.IsInitialized)
				{
					RailGraph.Instance.ReleaseAllReservationsFor(this);
					RailGraph.Instance.ReleaseAllCorridorTokensFor(this);
				}
			}
			catch
			{
			}
			_reservedTracks.Clear();
			_activeCorridorTracks.Clear();
			_switchAlignCooldownUntil.Clear();
			_lastRequestedSwitchBranch.Clear();
			_lastRequestedSwitchTime.Clear();
			ClearRightHandRealignState();
			ClearTurnaroundState();
			ClearSetOutState();
			ClearYieldReversePlanState();
			ReleaseAllSignalReservations();
			ClearShuntingState();
			if (TrafficManager.IsRunning && TrafficManager.Instance != null)
			{
				TrafficManager.Instance.UnregisterEngineer(this);
			}
			try
			{
				if (SwitchController.Instance != null)
				{
					// CRITICAL INVARIANT [WRK-04]: ReleaseAllLocksFor
				SwitchController.Instance.ReleaseAllLocksFor(this);
				}
			}
			catch
			{
			}
		}

		public void ReleaseAllSignalReservations()
		{
			if (_reservedDVSignals.Count <= 0)
			{
				return;
			}
			foreach (Signals.Game.Signal reservedDVSignal in _reservedDVSignals)
			{
				if (reservedDVSignal != null)
				{
					SignalRegistry.ClearDVSignalReservation(reservedDVSignal);
				}
			}
			_reservedDVSignals.Clear();
		}

		private void Start()
		{
			if (!(_trainCar != null))
			{
				return;
			}
			InitializeControls();
			if (_registeredConsistCars.Count == 0 && _trainCar.trainset != null && _trainCar.trainset.cars != null)
			{
				RegisterConsistCars(_trainCar.trainset.cars);
			}
			TrainSpawner.RemoveLocoZoneBlockers(_trainCar);
			TrainSpawner.ApplyAIDamageImmunity(_trainCar);
			for (int i = 0; i < _registeredConsistCars.Count; i++)
			{
				TrainCar trainCar = _registeredConsistCars[i];
				if (trainCar != null && trainCar.IsLoco)
				{
					TrainSpawner.RemoveLocoZoneBlockers(trainCar);
					TrainSpawner.ApplyAIDamageImmunity(trainCar);
				}
			}
			try
			{
				AILocomotiveLighting.GetOrCreate(_trainCar, this);
			}
			catch
			{
			}
		}

		private void Update()
		{
			if (_trainCar == null)
			{
				return;
			}
#if DEBUG
			long __wdStart = AITraffic.Diagnostics.HitchWatchdog.GetTimestamp();
			long __wdMem = AITraffic.Diagnostics.HitchWatchdog.GetCurrentMemory();
			try {
#endif
			bool flag = _trainCar.derailed || (_trainCar.FrontBogie != null && _trainCar.FrontBogie.HasDerailed) || (_trainCar.RearBogie != null && _trainCar.RearBogie.HasDerailed);
			bool flag2 = flag;
			if (!flag2 && _registeredConsistCars.Count > 0)
			{
				for (int i = 0; i < _registeredConsistCars.Count; i++)
				{
					TrainCar trainCar = _registeredConsistCars[i];
					if (trainCar != null && (trainCar.derailed || (trainCar.FrontBogie != null && trainCar.FrontBogie.HasDerailed) || (trainCar.RearBogie != null && trainCar.RearBogie.HasDerailed)))
					{
						flag2 = true;
						break;
					}
				}
			}
			if (!flag2 && _runAroundParkedCars.Count > 0)
			{
				for (int i = 0; i < _runAroundParkedCars.Count; i++)
				{
					TrainCar parkedCar = _runAroundParkedCars[i];
					if (parkedCar != null && (parkedCar.derailed || (parkedCar.FrontBogie != null && parkedCar.FrontBogie.HasDerailed) || (parkedCar.RearBogie != null && parkedCar.RearBogie.HasDerailed)))
					{
						flag2 = true;
						break;
					}
				}
			}
			float deltaTime = Time.deltaTime;
			if (flag2)
			{
				HasConsistDerailed = true;
				if (State != EngineState.TerminusStop)
				{
					if (Main.ModEntry != null && Main.ModEntry.Logger != null)
					{
						Main.ModEntry.Logger.Warning(string.Format("[AIEngineer] Consist derailment detected on train '{0}'! Triggering emergency crash shutdown and releasing reservations.", ModCompatManager.GetCarId(_trainCar)));
					}
					EmergencyCrashShutdown();
				}
				if (deltaTime > 0f)
				{
					float derailedSpeedKmh = Mathf.Abs(_trainCar.GetForwardSpeed()) * 3.6f;
					CurrentSpeedKmh = derailedSpeedKmh;
					if (derailedSpeedKmh < 0.2f)
					{
						StationaryTimer += deltaTime;
					}
					else
					{
						StationaryTimer = 0f;
					}
				}
				return;
			}
			if (deltaTime <= 0f)
			{
				return;
			}
			// CRITICAL INVARIANT [AIE-23]: the takeover grace window is decayed HERE — the only always-run site that
			// both the reverse-protocol fast path (returns at 1832) and the normal path pass through. It must never be
			// decayed inside UpdatePlayerTakeover (frozen for the whole manoeuvre) nor in two places at once
			// (halves the window). Exactly one decay exists in the whole file after this edit.
			if (_playerTakeoverGraceTimer > 0f)
			{
				_playerTakeoverGraceTimer = Mathf.Max(0f, _playerTakeoverGraceTimer - deltaTime);
			}
			if (CurrentSpeedKmh < 0.2f && State != EngineState.TerminusStop && State != EngineState.StationHold)
			{
				StationaryTimer += deltaTime;
			}
			else
			{
				StationaryTimer = 0f;
			}
			// CRITICAL INVARIANT [WRK-13]: Package 5 Locomotive Run-Around & On-Sight Shunting Reverse Shove execution loop
			// Keeps UpdatePlayerTakeover ([WRK-09]), Co-Pilot manual destination arrival detection,
			// UpdateWheelTractionAndSlideProtection ([AIE-02]), UpdatePowertrainProtection ([AIE-24]), and DM3 shifting ([AIE-21]) active.
			if (IsTurnaroundActive)
			{
				if (_workerBlockedAlertCooldown > 0f)
				{
					_workerBlockedAlertCooldown = Mathf.Max(0f, _workerBlockedAlertCooldown - deltaTime);
				}
				if (!(_trainCar == null))
				{
					UpdateSensors(deltaTime);
					UpdatePlayerTakeover(deltaTime);
					if (State == EngineState.CoPilotStandby)
					{
						if (IsWorkerDriven)
						{
							UpdateResourceConsumptionStallCapping(deltaTime);
						}
						CheckCoPilotTurnaroundDestinationArrival();
						return;
					}
					UpdateWheelTractionAndSlideProtection(deltaTime);
					UpdatePowertrainProtection(deltaTime);
					if (_isEmergencyStop)
					{
						TargetSpeedKmh = 0f;
						TargetSpeedMs = 0f;
						State = ((CurrentSpeedKmh < 0.2f) ? EngineState.Idle : EngineState.Braking);
						_commandedThrottle = 0f;
						_rampThrottle = 0f;
						_currentThrottle = 0f;
						_commandedDynamicBrake = 0f;
						_commandedTrainBrake = 1f;
						_commandedIndependentBrake = ((CurrentSpeedKmh < 0.2f) ? 1f : 0f);
					}
					else if (_runAroundStage != RunAroundStage.None)
					{
						UpdateRunAroundProtocol(deltaTime);
					}
					else if (_reverseShoveStage != ReverseShoveStage.None)
					{
						UpdateReverseShoveProtocol(deltaTime);
					}
					else if (_destinationShoveStage != DestinationShoveStage.None)
					{
						UpdateDestinationReverseShoveProtocol(deltaTime);
					}
					// Post-protocol safety gate: dead engine or overheat ([AIE-24]) must never release holding brakes during turnaround
					if (IsTurnaroundActive && (!IsEngineRunning() || _isOverheated))
					{
						_commandedThrottle = 0f;
						_rampThrottle = 0f;
						_commandedDynamicBrake = 0f;
						_commandedTrainBrake = 1f;
						_commandedIndependentBrake = ((CurrentSpeedKmh < 0.2f) ? 1f : 0f);
					}
					if (_dm3Controller != null && _dm3Controller.IsDM3 && State != EngineState.CoPilotStandby && State != EngineState.TerminusStop && !_parkedStateLatched)
					{
						_dm3Controller.Update(deltaTime);
					}
					ExecuteControlOutputs(deltaTime);
				}
				return;
			}
			// CRITICAL INVARIANT [WRK-14]: Package 6 Intermediate Consist Set-Out execution loop.
			// Keeps Co-Pilot handover ([WRK-09], allowing player nudge-forward on clearance holds), powertrain protection, and zero-drain capping active
			// while bypassing mainline path/switch lookahead and speed profile overrides.
			if (IsSetOutActive)
			{
				if (_workerBlockedAlertCooldown > 0f)
				{
					_workerBlockedAlertCooldown = Mathf.Max(0f, _workerBlockedAlertCooldown - deltaTime);
				}
				if (!(_trainCar == null))
				{
					UpdateSensors(deltaTime);
					UpdatePlayerTakeover(deltaTime);
					if (State == EngineState.CoPilotStandby)
					{
						if (IsWorkerDriven)
						{
							UpdateResourceConsumptionStallCapping(deltaTime);
						}
						return;
					}
					UpdateWheelTractionAndSlideProtection(deltaTime);
					UpdatePowertrainProtection(deltaTime);
					if (_isEmergencyStop)
					{
						TargetSpeedKmh = 0f;
						TargetSpeedMs = 0f;
						State = ((CurrentSpeedKmh < 0.2f) ? EngineState.Idle : EngineState.Braking);
						_commandedThrottle = 0f;
						_rampThrottle = 0f;
						_currentThrottle = 0f;
						_commandedDynamicBrake = 0f;
						_commandedTrainBrake = 1f;
						_commandedIndependentBrake = ((CurrentSpeedKmh < 0.2f) ? 1f : 0f);
					}
					else
					{
						UpdateConsistSetOutProtocol(deltaTime);
					}
					ExecuteControlOutputs(deltaTime);
				}
				return;
			}
			if (_yieldReverseStage != 0 || _offRouteRecoveryStage != 0)
			{
				if (_offRouteRecoveryStage == OffRouteRecoveryStage.None)
				{
					UpdatePathAndJunctions(deltaTime);
				}
				if (!(_trainCar == null))
				{
					UpdateSensors(deltaTime);
					UpdateWheelTractionAndSlideProtection(deltaTime);
					UpdatePowertrainProtection(deltaTime);
					if (_yieldReverseStage != 0)
					{
						UpdateYieldReverseProtocol(deltaTime);
					}
					else if (_offRouteRecoveryStage != 0)
					{
						UpdateOffRouteRecoveryProtocol(deltaTime);
					}
					if (IsWorkerDriven && State != EngineState.CoPilotStandby)
					{
						ClearCoPilotLeverPauseStates();
					}
					ExecuteControlOutputs(deltaTime);
				}
				return;
			}
			UpdatePathAndJunctions(deltaTime);
			if (!(_trainCar == null))
			{
				UpdateSensors(deltaTime);
				UpdateSingleTrackCorridorProtection(deltaTime);
				// CRITICAL INVARIANT [WRK-09]: Touch-to-Yield In-Cab Co-Pilot Detection & Hotkey Resumption
				UpdatePlayerTakeover(deltaTime);
				UpdateWheelTractionAndSlideProtection(deltaTime);
				UpdatePowertrainProtection(deltaTime);
				UpdateLevelCrossingHorn(deltaTime);
				UpdateSpeedProfile(deltaTime);
				UpdateStateMachine(deltaTime);
				// CRITICAL INVARIANT [AIE-22]: never tick the DM3 transmission on a parked or terminal train. The
				// controller upshifts from gear 1 at 0 km/h (UpshiftKmh == 0.0f) and re-shifts forever against a
				// zero commanded throttle — the mechanical half of the Issue 3 loop.
				if (_dm3Controller != null && _dm3Controller.IsDM3 && State != EngineState.CoPilotStandby && State != EngineState.TerminusStop && !_parkedStateLatched)
				{
					_dm3Controller.Update(deltaTime);
				}
				ExecuteControlOutputs(deltaTime);
			}
#if DEBUG
			}
			finally
			{
				AITraffic.Diagnostics.HitchWatchdog.RecordEngineer(this, __wdStart, __wdMem);
			}
#endif
		}

		public void Initialize(TrainCar locomotive)
		{
			_trainCar = locomotive;
			InitializeControllers();
			InitializeControls();
		}

		private void InitializeControllers()
		{
			PhysicsConfig physicsConfig = ((IniConfigManager.Instance != null && IniConfigManager.Instance.Physics != null) ? IniConfigManager.Instance.Physics : new PhysicsConfig());
			ThrottlePID = new PIDController(physicsConfig.ThrottleKp, physicsConfig.ThrottleKi, physicsConfig.ThrottleKd, 0f, 1f, 0.15f);
			BrakePID = new PIDController(physicsConfig.BrakeKp, physicsConfig.BrakeKi, physicsConfig.BrakeKd);
			SpeedProfiler = new SpeedProfileGenerator();
			SpeedProfiler.ServiceDeceleration = 0.45f * physicsConfig.DecelerationMultiplier;
			_dm3Controller = new DM3TransmissionController(this, _trainCar);
		}

		private void InitializeControls()
		{
			if (_trainCar.SimController != null)
			{
				_controlsOverrider = _trainCar.SimController.controlsOverrider;
				InitializeSimulationPorts();
			}
			if (_controlsOverrider != null)
			{
				_hasDynamicBrake = _controlsOverrider.DynamicBrake != null;
				EnsureEngineRunning();
			}
			if (!IsRunAroundActive)
			{
				ReleaseAllConsistHandbrakes();
			}
		}

		private void UpdateSensors(float dt)
		{
			float forwardSpeed = _trainCar.GetForwardSpeed();
			CurrentSpeedMs = Mathf.Abs(forwardSpeed);
			CurrentSpeedKmh = CurrentSpeedMs * 3.6f;
			float b = ((dt > 0.001f) ? ((CurrentSpeedMs - _lastSpeedMs) / dt) : 0f);
			_lastSpeedMs = CurrentSpeedMs;
			_smoothAccMs2 = Mathf.Lerp(_smoothAccMs2, b, Mathf.Clamp01(dt * 3f));
			CurrentAccelerationMs2 = _smoothAccMs2;
			if (_controlsOverrider == null && _trainCar.SimController != null)
			{
				_controlsOverrider = _trainCar.SimController.controlsOverrider;
				if (_controlsOverrider != null)
				{
					_hasDynamicBrake = _controlsOverrider.DynamicBrake != null;
				}
			}
			// CRITICAL INVARIANT [WRK-13, WRK-14]: During turnaround or set-out maneuvers, keep kinematics & _controlsOverrider fresh
			// while skipping forward DistanceToDestination decrement, _ambientLockedReverser overwrites, and UpdateShuntingHandover.
			if (IsTurnaroundActive || IsSetOutActive)
			{
				return;
			}
			float num = CurrentSpeedMs * dt;
			if (!float.IsInfinity(DistanceToSignal))
			{
				DistanceToSignal = Mathf.Max(0f, DistanceToSignal - num);
			}
			if (!float.IsInfinity(DistanceToObstacle))
			{
				DistanceToObstacle = Mathf.Max(0f, DistanceToObstacle - num);
			}
			if (!float.IsInfinity(_corridorHoldDistance))
			{
				_corridorHoldDistance = Mathf.Max(0f, _corridorHoldDistance - num);
			}
			if (!float.IsInfinity(_switchHoldDistance))
			{
				_switchHoldDistance = Mathf.Max(0f, _switchHoldDistance - num);
			}
			if (!float.IsInfinity(DistanceToDestination))
			{
				DistanceToDestination = Mathf.Max(0f, DistanceToDestination - num);
			}
			if (!float.IsInfinity(_lastShuntingTargetDistance))
			{
				_lastShuntingTargetDistance = Mathf.Max(0f, _lastShuntingTargetDistance - num);
			}
			_heavySensorUpdateCooldown -= dt;
			if (_heavySensorUpdateCooldown > 0f)
			{
				return;
			}
			_heavySensorUpdateCooldown = 0.25f + UnityEngine.Random.Range(0f, 0.05f);
			RailTrack railTrack = null;
			double num2 = 0.0;
			if (_trainCar != null)
			{
				if (_trainCar.FrontBogie != null && _trainCar.FrontBogie.track != null)
				{
					railTrack = _trainCar.FrontBogie.track;
					num2 = ((_trainCar.FrontBogie.traveller != null) ? _trainCar.FrontBogie.traveller.Span : 0.0);
				}
				else if (_trainCar.RearBogie != null && _trainCar.RearBogie.track != null)
				{
					railTrack = _trainCar.RearBogie.track;
					num2 = ((_trainCar.RearBogie.traveller != null) ? _trainCar.RearBogie.traveller.Span : 0.0);
				}
			}
			if (railTrack != null && railTrack.curve != null && _trainCar != null)
			{
				float length = railTrack.curve.length;
				float t = ((length > 0.1f) ? Mathf.Clamp01((float)(num2 / (double)length)) : 0.5f);
				Vector3 tangentAt = railTrack.curve.GetTangentAt(t);
				if (CurrentPath != null && CurrentPath.Tracks != null && CurrentPath.Tracks.Count > CurrentPathTrackIndex + 1)
				{
					RailTrack railTrack2 = CurrentPath.Tracks[CurrentPathTrackIndex + 1];
					if (railTrack2 != null && railTrack2.curve != null)
					{
						Vector3 pointAt = railTrack.curve.GetPointAt(0f);
						Vector3 pointAt2 = railTrack.curve.GetPointAt(1f);
						Vector3 pointAt3 = railTrack2.curve.GetPointAt(0f);
						Vector3 pointAt4 = railTrack2.curve.GetPointAt(1f);
						float num3 = Mathf.Min(Vector3.Distance(pointAt2, pointAt3), Vector3.Distance(pointAt2, pointAt4));
						float num4 = Mathf.Min(Vector3.Distance(pointAt, pointAt3), Vector3.Distance(pointAt, pointAt4));
						TargetDirection = ((num3 <= num4) ? 1f : (-1f));
					}
				}
				else if (CurrentPath != null && CurrentPath.Tracks != null && CurrentPathTrackIndex > 0 && CurrentPathTrackIndex == CurrentPath.Tracks.Count - 1)
				{
					RailTrack railTrack3 = CurrentPath.Tracks[CurrentPathTrackIndex - 1];
					if (railTrack3 != null && railTrack3.curve != null)
					{
						Vector3 pointAt = railTrack.curve.GetPointAt(0f);
						Vector3 pointAt2 = railTrack.curve.GetPointAt(1f);
						Vector3 pointAt5 = railTrack3.curve.GetPointAt(0f);
						Vector3 pointAt6 = railTrack3.curve.GetPointAt(1f);
						float num5 = Mathf.Min(Vector3.Distance(pointAt, pointAt5), Vector3.Distance(pointAt, pointAt6));
						float num6 = Mathf.Min(Vector3.Distance(pointAt2, pointAt5), Vector3.Distance(pointAt2, pointAt6));
						TargetDirection = ((num5 <= num6) ? 1f : (-1f));
					}
				}
				else
				{
					Vector3 forward = _trainCar.transform.forward;
					TargetDirection = ((Vector3.Dot(forward, tangentAt) >= 0f) ? 1f : (-1f));
				}
				Vector3 rhs = tangentAt * TargetDirection;
				_desiredReverser = ((Vector3.Dot(_trainCar.transform.forward, rhs) >= 0f) ? 1f : (-1f));
				if (_ambientLockedReverser == 0f)
				{
					_ambientLockedReverser = _desiredReverser;
				}
				if (IsIntentionalReverseActive)
				{
					_commandedReverser = ((_ambientLockedReverser != 0f) ? (0f - _ambientLockedReverser) : (0f - TargetDirection));
					_desiredReverser = _commandedReverser;
				}
				else
				{
					_desiredReverser = _ambientLockedReverser;
				}
				float num7 = ((_ambientLockedReverser != 0f) ? _ambientLockedReverser : _desiredReverser);
				Vector3 lhs = _trainCar.transform.forward * num7;
				TargetDirection = ((Vector3.Dot(lhs, tangentAt) >= 0f) ? 1f : (-1f));
			}
			else if (TargetDirection == 0f)
			{
				TargetDirection = 1f;
			}
			SignalRegistry.TryFindUpcomingSignals(railTrack, num2, TargetDirection, UpcomingTracks, _upcomingSignals);
			if (_upcomingSignals.Count > 0)
			{
				ApproachingSignal = _upcomingSignals[0].Signal;
				DistanceToSignal = _upcomingSignals[0].Distance;
				float distance;
				GoverningSignal = SignalRegistry.FindFirstGoverningSignal(_upcomingSignals, out distance);
				DistanceToGoverningSignal = distance;
			}
			else
			{
				ApproachingSignal = null;
				DistanceToSignal = float.PositiveInfinity;
				GoverningSignal = null;
				DistanceToGoverningSignal = float.PositiveInfinity;
			}
			float distanceToObstacle;
			RailTrack obstacleTrack;
			TrainCar obstacleCar;
			Vector3 ourDirectionAtObstacle;
			if (SignalRegistry.TryFindUpcomingObstacle(railTrack, num2, TargetDirection, UpcomingTracks, (_trainCar != null) ? _trainCar.trainset : null, out distanceToObstacle, _trainCar, out obstacleTrack, out obstacleCar, out ourDirectionAtObstacle))
			{
				_obstacleTrack = obstacleTrack;
				ClassifyUpcomingObstacle(obstacleCar, ourDirectionAtObstacle, out _isObstacleComingHeadOn, out _isObstacleSameDirection);
				// CRITICAL INVARIANT [WRK-08]: Pre-Switch Standoff Clamping for Both Ambient and Worker Trains
				// Worker trains must also clamp DistanceToObstacle 15m prior to the last facing diverging switch
				// before an occupied track so player-authorized Comms Radio bypass rerouting remains topologically valid.
				float switchDistance;
				if (obstacleTrack != null && obstacleTrack != railTrack && !_isObstacleSameDirection && TryGetUpcomingDivergingSwitchDistance(railTrack, num2, obstacleTrack, out switchDistance))
				{
					float b2 = Mathf.Max(7.5f, switchDistance - 15f);
					DistanceToObstacle = Mathf.Min(distanceToObstacle, b2);
					_hasPendingDivergingSwitchHold = true;
					_pendingDivergingSwitchDistance = switchDistance;
				}
				else
				{
					DistanceToObstacle = distanceToObstacle;
					_hasPendingDivergingSwitchHold = false;
					_pendingDivergingSwitchDistance = float.PositiveInfinity;
				}
			}
			else
			{
				DistanceToObstacle = float.PositiveInfinity;
				_obstacleTrack = null;
				_isObstacleComingHeadOn = false;
				_isObstacleSameDirection = false;
				_hasPendingDivergingSwitchHold = false;
				_pendingDivergingSwitchDistance = float.PositiveInfinity;
			}
			SignalRegistry.CalculateUpcomingSignalBlocks(railTrack, num2, TargetDirection, UpcomingTracks, (_trainCar != null) ? _trainCar.trainset : null, _upcomingSignalBlocks, 3000f);
			UpdateShuntingHandover(railTrack, num2);
		}

		private void UpdateShuntingHandover(RailTrack currentTrack, double currentSpan)
		{
			if (!_isOnSightShuntingMode)
			{
				return;
			}
			if (!_isSelfBlockedShunting && currentTrack != null && CurrentPathTrackIndex >= 2)
			{
				RailEdge edge = RailGraph.Instance.GetEdge(currentTrack);
				bool flag = (edge != null && edge.IsYardTrack) || Pathfinder.IsIndustrialYardOrStorageTrack(currentTrack);
				if ((edge != null && edge.IsDoubleTrackMainline) || (currentTrack.name != null && (currentTrack.name.IndexOf("doubletrack", StringComparison.OrdinalIgnoreCase) >= 0 || currentTrack.name.IndexOf("DT-", StringComparison.OrdinalIgnoreCase) >= 0)) || (!flag && edge != null && edge.SpeedLimit >= 30f))
				{
					ClearShuntingState();
					if (Main.IsDebugLoggingEnabled)
					{
						Main.LogDebug(string.Format("[AITraffic] Train '{0}' reached mainline track '{1}' (index {2}). Cleared On-Sight Shunting Mode via mainline safety net.", LocoId, currentTrack.name, CurrentPathTrackIndex));
					}
					return;
				}
			}
			Signals.Game.Signal signal = ((_shuntingBypassedSignal != null && _shuntingBypassedSignal.Parent != null) ? _shuntingBypassedSignal.Parent : _shuntingBypassedSignal);
			Signals.Game.Signal signal2 = null;
			float distance = float.PositiveInfinity;
			bool isClear = false;
			if (_upcomingSignals != null)
			{
				for (int i = 0; i < _upcomingSignals.Count; i++)
				{
					SignalRegistry.UpcomingSignal upcomingSignal = _upcomingSignals[i];
					Signals.Game.Signal signal3 = upcomingSignal.Signal;
					if (signal3 != null)
					{
						Signals.Game.Signal signal4 = ((signal3.Parent != null) ? signal3.Parent : signal3);
						if ((signal4 == null || signal4 != signal) && SignalRegistry.IsLineSpeedAuthorizingSignal(signal4))
						{
							signal2 = signal4;
							distance = upcomingSignal.Distance;
							isClear = SignalRegistry.IsSignalDisplayingClear(signal4);
							break;
						}
					}
				}
			}
			if (_shuntingTargetSignal != null)
			{
				Signals.Game.Signal signal5 = ((_shuntingTargetSignal.Parent != null) ? _shuntingTargetSignal.Parent : _shuntingTargetSignal);
				bool flag2 = false;
				float num = float.PositiveInfinity;
				if (_upcomingSignals != null)
				{
					for (int i = 0; i < _upcomingSignals.Count; i++)
					{
						SignalRegistry.UpcomingSignal upcomingSignal = _upcomingSignals[i];
						Signals.Game.Signal signal3 = upcomingSignal.Signal;
						if (signal3 != null)
						{
							Signals.Game.Signal signal4 = ((signal3.Parent != null) ? signal3.Parent : signal3);
							if (signal4 == signal5 || (signal4.Controller != null && signal5.Controller != null && signal4.Controller == signal5.Controller))
							{
								flag2 = true;
								num = upcomingSignal.Distance;
								break;
							}
						}
					}
				}
				bool flag3 = SignalRegistry.IsSignalDisplayingClear(signal5);
				if (flag3)
				{
					_shuntingTargetWasClear = true;
				}
				RailTrack track;
				double span;
				if (_shuntingTargetTrack == null && SignalRegistry.TryGetSignalPlacement(signal5, out track, out span))
				{
					_shuntingTargetTrack = track;
					_shuntingTargetSpan = span;
				}
				if (_shuntingTargetTrack != null && CurrentPath != null && CurrentPath.Tracks != null && _shuntingTargetTrackPathIndex < 0)
				{
					_shuntingTargetTrackPathIndex = CurrentPath.Tracks.IndexOf(_shuntingTargetTrack);
				}
				bool flag4 = false;
				if ((CurrentSpeedKmh >= 0.5f || _commandedThrottle > 0.05f) && (_shuntingTargetWasClear || flag3))
				{
					if (_lastShuntingTargetDistance <= 120f && (!flag2 || num <= 1.5f))
					{
						flag4 = true;
					}
					else if (_shuntingTargetTrackPathIndex >= 0 && CurrentPathTrackIndex > _shuntingTargetTrackPathIndex)
					{
						flag4 = true;
					}
					else if (_shuntingTargetTrack != null && currentTrack == _shuntingTargetTrack && ((TargetDirection >= 0f) ? (currentSpan >= _shuntingTargetSpan - 1.0) : (currentSpan <= _shuntingTargetSpan + 1.0)))
					{
						flag4 = true;
					}
				}
				if (flag4)
				{
					Signals.Game.Signal shuntingTargetSignal = _shuntingTargetSignal;
					ClearShuntingState();
					if (Main.IsDebugLoggingEnabled)
					{
						Main.LogDebug(string.Format("[AITraffic] Train '{0}' passed governing Hauptsignal '{1}' ({2}) displaying GO aspect. Cleared On-Sight Shunting Mode, transitioning to line speed.", LocoId, SignalRegistry.GetSignalName(shuntingTargetSignal), SignalRegistry.GetAspectDisplayName(shuntingTargetSignal)));
					}
					return;
				}
				if (flag2)
				{
					_lastShuntingTargetDistance = num;
				}
				else
				{
					bool flag5 = _shuntingTargetTrack != null && CurrentPath != null && CurrentPath.Tracks != null && !CurrentPath.Tracks.Contains(_shuntingTargetTrack);
					bool flag6 = _shuntingTargetTrackPathIndex >= 0 && CurrentPathTrackIndex > _shuntingTargetTrackPathIndex;
					bool flag7 = _lastShuntingTargetDistance <= 30f && CurrentSpeedKmh >= 1f;
					if (flag5 || flag6 || flag7)
					{
						_shuntingTargetSignal = null;
						_shuntingTargetTrack = null;
						_shuntingTargetSpan = 0.0;
						_shuntingTargetTrackPathIndex = -1;
						_shuntingTargetWasClear = false;
						_lastShuntingTargetDistance = float.PositiveInfinity;
					}
				}
			}
			if (_shuntingTargetSignal == null && signal2 != null)
			{
				SetShuntingTarget(signal2, distance, isClear);
			}
		}

		private bool GetDestinationTrackOrientation(out RailTrack destTrack, out bool destForward, out bool isTwoOpenSides)
		{
			destTrack = null;
			destForward = TargetDirection >= 0f;
			isTwoOpenSides = false;
			if (CurrentPath == null || CurrentPath.Tracks == null || CurrentPath.Tracks.Count == 0)
			{
				return false;
			}
			int lastIdx = CurrentPath.Tracks.Count - 1;
			destTrack = CurrentPath.Tracks[lastIdx];
			if (destTrack == null)
			{
				return false;
			}
			if (lastIdx >= 1)
			{
				RailTrack prevTrack = CurrentPath.Tracks[lastIdx - 1];
				if (prevTrack != null)
				{
					bool resolvedDir = false;
					if (RailGraph.Instance != null && RailGraph.Instance.IsInitialized)
					{
						RailEdge prevEdge = RailGraph.Instance.GetEdge(prevTrack);
						RailEdge destEdge = RailGraph.Instance.GetEdge(destTrack);
						if (prevEdge != null && destEdge != null)
						{
							RailNode sharedNode = RailGraph.Instance.GetConnectingNode(prevEdge, destEdge);
							if (sharedNode == destEdge.FromNode)
							{
								destForward = true;
								resolvedDir = true;
							}
							else if (sharedNode == destEdge.ToNode)
							{
								destForward = false;
								resolvedDir = true;
							}
						}
					}
					if (!resolvedDir && destTrack.curve != null && prevTrack.curve != null)
					{
						Vector3 destStart = destTrack.curve.GetPointAt(0f);
						Vector3 destEnd = destTrack.curve.GetPointAt(1f);
						Vector3 prevStart = prevTrack.curve.GetPointAt(0f);
						Vector3 prevEnd = prevTrack.curve.GetPointAt(1f);
						float dStart = Mathf.Min(Vector3.Distance(destStart, prevStart), Vector3.Distance(destStart, prevEnd));
						float dEnd = Mathf.Min(Vector3.Distance(destEnd, prevStart), Vector3.Distance(destEnd, prevEnd));
						destForward = dStart <= dEnd;
					}
				}
			}
			if (RailGraph.Instance != null && RailGraph.Instance.IsInitialized)
			{
				RailEdge destEdge = RailGraph.Instance.GetEdge(destTrack);
				if (destEdge != null && destEdge.FromNode != null && destEdge.ToNode != null)
				{
					isTwoOpenSides = !destEdge.FromNode.IsDeadEnd && !destEdge.ToNode.IsDeadEnd;
					return true;
				}
			}
			isTwoOpenSides = destTrack.inJunction != null && destTrack.outJunction != null;
			return true;
		}

		private float GetDestinationStopSetback(out Signals.Game.Signal destStopSignal, out bool isTwoOpenSides)
		{
			destStopSignal = null;
			isTwoOpenSides = false;
			if (!IsStationDestination && !IsTerminusDestination)
			{
				return 0f;
			}
			// CRITICAL INVARIANT [WRK-18]: While pulling forward past PullPastSwitch for a Destination Reverse Shove,
			// place the stop line at PullPastClearanceMeters (+ leading MU overhang) past PullPastSwitch rather than
			// running to the far end of a long mainline/headshunt block.
			if (_destinationShovePlan != null && _destinationShoveStage == DestinationShoveStage.None
				&& CurrentPath != null && CurrentPath.Tracks != null && _destinationShovePlan.PullPastStemTrack != null)
			{
				int stemIdx = CurrentPath.Tracks.LastIndexOf(_destinationShovePlan.PullPastStemTrack);
				if (stemIdx >= 0)
				{
					float pullPastChainLen = 0f;
					for (int i = stemIdx; i < CurrentPath.Tracks.Count; i++)
					{
						RailTrack trk = CurrentPath.Tracks[i];
						if (trk != null && trk.curve != null)
						{
							pullPastChainLen += trk.curve.length;
						}
					}
					bool endsInDeadEnd = (CurrentPath.Nodes != null && CurrentPath.Nodes.Count > 0
						&& CurrentPath.Nodes[CurrentPath.Nodes.Count - 1] != null
						&& CurrentPath.Nodes[CurrentPath.Nodes.Count - 1].IsDeadEnd);
					float maxSafePullPast = endsInDeadEnd ? Mathf.Max(26f, pullPastChainLen - 10f) : pullPastChainLen;
					float desiredPastSwitch = Mathf.Min(_destinationShovePlan.PullPastClearanceMeters + GetLeadingMUOverhangMeters(), maxSafePullPast);
					return Mathf.Max(0f, pullPastChainLen - desiredPastSwitch);
				}
			}
			RailTrack destTrack;
			bool destForward;
			if (!GetDestinationTrackOrientation(out destTrack, out destForward, out isTwoOpenSides) || destTrack == null || destTrack.curve == null)
			{
				return 0f;
			}
			if (!isTwoOpenSides)
			{
				return 0f;
			}
			float distFromExit;
			float setback;
			if (SignalRegistry.TryGetDestinationStopSignal(destTrack, destForward, out destStopSignal, out distFromExit))
			{
				setback = Mathf.Max(distFromExit + DestinationSignalStopOffsetMeters, DestinationSwitchStopOffsetMeters);
			}
			else
			{
				setback = DestinationSwitchStopOffsetMeters;
			}
			float destLen = destTrack.curve.length;
			return Mathf.Min(setback, Mathf.Max(0f, destLen - 15f));
		}

		private bool IsDestinationTerminalSignal(Signals.Game.Signal signal, float signalDistance)
		{
			if (signal == null || (!IsStationDestination && !IsTerminusDestination))
			{
				return false;
			}
			Signals.Game.Signal effSig = ((signal.Parent != null) ? signal.Parent : signal);
			if (SignalRegistry.IsEntrySignal(effSig))
			{
				return false;
			}
			Signals.Game.Signal destStopSignal;
			bool unusedTwoOpen;
			GetDestinationStopSetback(out destStopSignal, out unusedTwoOpen);
			if (destStopSignal != null)
			{
				Signals.Game.Signal effDestSig = ((destStopSignal.Parent != null) ? destStopSignal.Parent : destStopSignal);
				if (effSig == effDestSig)
				{
					return true;
				}
			}
			RailTrack destTrack = ((CurrentPath != null && CurrentPath.Tracks != null && CurrentPath.Tracks.Count > 0) ? CurrentPath.Tracks[CurrentPath.Tracks.Count - 1] : null);
			RailTrack sigTrack;
			double sigSpan;
			if (destTrack != null && SignalRegistry.TryGetSignalPlacement(effSig, out sigTrack, out sigSpan) && sigTrack == destTrack)
			{
				return true;
			}
			if (!float.IsInfinity(DistanceToDestination) && !float.IsInfinity(signalDistance) && signalDistance > DistanceToDestination + 2.0f)
			{
				return true;
			}
			return false;
		}

		public TrainCar GetConsistTailCar()
		{
			if (_trainCar == null)
			{
				return null;
			}
			if (_trainCar.trainset == null || _trainCar.trainset.cars == null || _trainCar.trainset.cars.Count == 0)
			{
				return _trainCar;
			}
			List<TrainCar> cars = _trainCar.trainset.cars;
			if (cars.Count == 1)
			{
				return cars[0] ?? _trainCar;
			}
			int leadIdx = cars.IndexOf(_trainCar);
			if (leadIdx == 0)
			{
				return cars[cars.Count - 1] ?? _trainCar;
			}
			if (leadIdx == cars.Count - 1)
			{
				return cars[0] ?? _trainCar;
			}
			TrainCar first = cars[0];
			TrainCar last = cars[cars.Count - 1];
			// CRITICAL INVARIANT [AIE-04, WRK-13]: When lead _trainCar sits at an interior index (e.g. [Loco2, Loco1, Wagons]
			// after an MU run-around), prefer the non-traction wagon end or the end opposite the pulling direction — never the leading helper loco.
			bool firstIsTraction = IsHeadEndTractionUnit(first, _trainCar);
			bool lastIsTraction = IsHeadEndTractionUnit(last, _trainCar);
			if (firstIsTraction && !lastIsTraction)
			{
				return last ?? _trainCar;
			}
			if (lastIsTraction && !firstIsTraction)
			{
				return first ?? _trainCar;
			}
			float dir = ((_ambientLockedReverser != 0f) ? _ambientLockedReverser : ((_desiredReverser != 0f) ? _desiredReverser : ((TargetDirection >= 0f) ? 1f : -1f)));
			Vector3 travelFwd = _trainCar.transform.forward * ((dir >= 0f) ? 1f : -1f);
			Vector3 pos = _trainCar.transform.position;
			float dotFirst = (first != null) ? Vector3.Dot(travelFwd, first.transform.position - pos) : float.MaxValue;
			float dotLast = (last != null) ? Vector3.Dot(travelFwd, last.transform.position - pos) : float.MaxValue;
			return (dotFirst <= dotLast) ? (first ?? _trainCar) : (last ?? _trainCar);
		}

		private float GetLeadingMUOverhangMeters()
		{
			if (_trainCar == null || _trainCar.trainset == null || _trainCar.trainset.cars == null || _trainCar.trainset.cars.Count <= 1)
			{
				return 0f;
			}
			List<TrainCar> cars = _trainCar.trainset.cars;
			int leadIdx = cars.IndexOf(_trainCar);
			if (leadIdx <= 0 || leadIdx >= cars.Count - 1)
			{
				return 0f;
			}
			TrainCar tailCar = GetConsistTailCar();
			float overhang = 0f;
			if (tailCar == cars[cars.Count - 1])
			{
				for (int i = 0; i < leadIdx; i++)
				{
					if (cars[i] != null) overhang += (cars[i].InterCouplerDistance > 0f) ? cars[i].InterCouplerDistance : 15f;
				}
			}
			else if (tailCar == cars[0])
			{
				for (int i = leadIdx + 1; i < cars.Count; i++)
				{
					if (cars[i] != null) overhang += (cars[i].InterCouplerDistance > 0f) ? cars[i].InterCouplerDistance : 15f;
				}
			}
			return overhang;
		}

		private Bogie GetConsistTailBogie(TrainCar tailCar)
		{
			if (tailCar == null)
			{
				return null;
			}
			if (tailCar.FrontBogie != null && tailCar.RearBogie != null)
			{
				if (_trainCar != null)
				{
					Vector3 pos = _trainCar.transform.position;
					if (tailCar == _trainCar)
					{
						float reverserDir = ((_desiredReverser != 0f) ? _desiredReverser : ((_ambientLockedReverser != 0f) ? _ambientLockedReverser : 1f));
						Vector3 travelFwd = _trainCar.transform.forward * ((reverserDir >= 0f) ? 1f : -1f);
						float dotFront = Vector3.Dot(travelFwd, tailCar.FrontBogie.transform.position - pos);
						float dotRear = Vector3.Dot(travelFwd, tailCar.RearBogie.transform.position - pos);
						return (dotFront < dotRear) ? tailCar.FrontBogie : tailCar.RearBogie;
					}
					float dFront = Vector3.Distance(pos, tailCar.FrontBogie.transform.position);
					float dRear = Vector3.Distance(pos, tailCar.RearBogie.transform.position);
					return (dFront > dRear) ? tailCar.FrontBogie : tailCar.RearBogie;
				}
				return tailCar.RearBogie;
			}
			return tailCar.RearBogie ?? tailCar.FrontBogie;
		}

		private bool IsConsistClearOnDestinationTrack(RailTrack destTrack, bool destForward, bool isTwoOpenSides)
		{
			if (destTrack == null || _trainCar == null || _trainCar.trainset == null)
			{
				return true;
			}
			TrainCar tailCar = GetConsistTailCar();
			Bogie tailBogie = GetConsistTailBogie(tailCar);
			RailTrack tailTrack = ((tailBogie != null) ? tailBogie.track : null);
			if (tailTrack != destTrack)
			{
				return false;
			}
			TrainCar occCar;
			if (isTwoOpenSides)
			{
				Junction entryJunction = (destForward ? destTrack.inJunction : destTrack.outJunction);
				Junction forwardJunction = (destForward ? destTrack.outJunction : destTrack.inJunction);
				if (entryJunction != null && SwitchController.IsSwitchPhysicallyOccupied(entryJunction, out occCar, null))
				{
					return false;
				}
				if (forwardJunction != null && SwitchController.IsSwitchPhysicallyOccupied(forwardJunction, out occCar, _trainCar.trainset))
				{
					return false;
				}
				return true;
			}
			if ((destTrack.inJunction != null && SwitchController.IsSwitchPhysicallyOccupied(destTrack.inJunction, out occCar, null)) ||
			    (destTrack.outJunction != null && SwitchController.IsSwitchPhysicallyOccupied(destTrack.outJunction, out occCar, null)))
			{
				return false;
			}
			return true;
		}

		private void UpdatePathAndJunctions(float dt)
		{
			if (State == EngineState.TerminusStop)
			{
				return;
			}
			if (CurrentPath == null || !CurrentPath.IsValid)
			{
				return;
			}
			if (_stoppedSwitchAlignCooldown > 0f)
			{
				_stoppedSwitchAlignCooldown -= dt;
			}
			// CRITICAL INVARIANT [AIE-18]: Maintain 120s player switch yield hold & suppress realignment/detour timers
			if (_playerYieldWaitTimer > 0f)
			{
				if (_yieldContendedSwitch != null && CurrentPath != null && CurrentPath.Tracks != null && !DoesPathTraverseJunction(CurrentPath.Tracks, Mathf.Max(0, CurrentPathTrackIndex), _yieldContendedSwitch))
				{
					_playerYieldWaitTimer = 0f;
					_yieldContendedSwitch = null;
					_yieldGoverningSignal = null;
					_stoppedSwitchAlignCooldown = 0f;
					_switchHoldDistance = float.PositiveInfinity;
				}
				else
				{
					_playerYieldWaitTimer -= dt;
					_stoppedSwitchAlignCooldown = Mathf.Max(_stoppedSwitchAlignCooldown, 5f);
					_stoppedAtRedTimer = 0f;
					_obstacleWaitTimer = 0f;
					if (_playerYieldWaitTimer <= 0f)
					{
						_playerYieldWaitTimer = 0f;
						_yieldContendedSwitch = null;
						_yieldGoverningSignal = null;
					}
				}
			}
			_pathUpdateCooldown -= dt;
			if (_pathUpdateCooldown > 0f)
			{
				return;
			}
			float pathDt = 0.4f - _pathUpdateCooldown;
			_pathUpdateCooldown = 0.4f;
			dt = pathDt;
			RailTrack railTrack = null;
			if (_trainCar != null && _trainCar.FrontBogie != null)
			{
				railTrack = _trainCar.FrontBogie.track;
			}
			if (railTrack == null && _trainCar != null && _trainCar.RearBogie != null)
			{
				railTrack = _trainCar.RearBogie.track;
			}
			if (railTrack != null && CurrentPath.Tracks != null)
			{
				int num = Mathf.Max(0, CurrentPathTrackIndex - 1);
				int num2 = ((num < CurrentPath.Tracks.Count) ? CurrentPath.Tracks.IndexOf(railTrack, num) : (-1));
				if (num2 < 0)
				{
					num2 = CurrentPath.Tracks.IndexOf(railTrack);
				}
				if (num2 >= 0)
				{
					CurrentPathTrackIndex = num2;
				}
				else if (!IsIntentionalReverseActive && _yieldReverseStage == YieldReverseStage.None && _offRouteRecoveryStage == OffRouteRecoveryStage.None)
				{
					bool flag = false;
					if (_trainCar != null && _trainCar.RearBogie != null && _trainCar.RearBogie.track != null)
					{
						int num3 = CurrentPath.Tracks.IndexOf(_trainCar.RearBogie.track);
						if (num3 >= 0)
						{
							flag = true;
						}
					}
					if (!flag)
					{
						RailTrack railTrack2 = ((CurrentPath.Tracks.Count > 0) ? CurrentPath.Tracks[CurrentPath.Tracks.Count - 1] : null);
						bool flag2 = false;
						if (railTrack2 != null && railTrack2 != railTrack && RailGraph.Instance != null && RailGraph.Instance.IsInitialized)
						{
							PathfinderOptions pathfinderOptions = new PathfinderOptions();
							pathfinderOptions.Requester = this;
							pathfinderOptions.RequesterTrainset = ((_trainCar != null) ? _trainCar.trainset : null);
							pathfinderOptions.PreventPlayerOvertake = false;
							pathfinderOptions.AvoidOccupiedTracks = true;
							pathfinderOptions.StrictlyAvoidOccupied = true;
							PathfinderOptions pathfinderOptions2 = pathfinderOptions;
							Pathfinder pathfinder = new Pathfinder(RailGraph.Instance);
							bool flag3 = TargetDirection >= 0f;
							if (_trainCar != null && _trainCar.FrontBogie != null && _trainCar.RearBogie != null && _trainCar.FrontBogie.traveller != null && _trainCar.RearBogie.traveller != null && _trainCar.FrontBogie.track == _trainCar.RearBogie.track)
							{
								flag3 = _trainCar.FrontBogie.traveller.Span >= _trainCar.RearBogie.traveller.Span;
							}
							string text = BuildRerouteKey("OFF1", railTrack, null, railTrack2, flag3);
							RailPath path;
							if (!TryGetAsyncReroute(text, railTrack, railTrack2, flag3, pathfinderOptions2, out path))
							{
								_reroutePending = true;
								_switchHoldDistance = 0f;
								_pathUpdateCooldown = 0.05f;
								return;
							}
							if (path != null && path.IsValid && path.Tracks != null && path.Tracks.Count > 1)
							{
								CurrentPath = path;
								CurrentPathTrackIndex = 0;
								_upcomingTracks.Clear();
								for (int i = 0; i < CurrentPath.Tracks.Count; i++)
								{
									_upcomingTracks.Add(CurrentPath.Tracks[i]);
								}
								OnDynamicPathAdopted(CurrentPath, 0);
								flag2 = true;
								if (Main.IsDebugLoggingEnabled)
								{
									Main.LogDebug(string.Format("[AITraffic] Ambient train '{0}' diverted off route onto '{1}'. Successfully rerouted forward to '{2}' ({3} tracks).", LocoId, railTrack.name, DestinationStationName ?? railTrack2.name, path.Tracks.Count));
								}
							}
							else
							{
								pathfinderOptions2.AllowShuntingDetour = true;
								pathfinderOptions2.MaxSearchDistance = 2.5E+07f;
								string text2 = BuildRerouteKey("OFF2", railTrack, null, railTrack2, flag3);
								if (!TryGetAsyncReroute(text2, railTrack, railTrack2, flag3, pathfinderOptions2, out path))
								{
									_reroutePending = true;
									_switchHoldDistance = 0f;
									_pathUpdateCooldown = 0.05f;
									return;
								}
								if (path != null && path.IsValid && path.Tracks != null && path.Tracks.Count > 1)
								{
									CurrentPath = path;
									CurrentPathTrackIndex = 0;
									_upcomingTracks.Clear();
									for (int i = 0; i < CurrentPath.Tracks.Count; i++)
									{
										_upcomingTracks.Add(CurrentPath.Tracks[i]);
									}
									OnDynamicPathAdopted(CurrentPath, 0);
									flag2 = true;
									StartInOnSightShuntingMode(FindNextGoverningMainSignal(null));
									if (Main.IsDebugLoggingEnabled)
									{
										Main.LogDebug(string.Format("[AITraffic] Ambient train '{0}' diverted off route onto '{1}'. Found detour in On-Sight Shunting Mode to '{2}' ({3} tracks).", LocoId, railTrack.name, DestinationStationName ?? railTrack2.name, path.Tracks.Count));
									}
								}
								else
								{
									_consumedRerouteKeys.Remove(text);
									_consumedRerouteKeys.Remove(text2);
								}
							}
						}
						if (!flag2)
						{
							bool flag4 = false;
							int num4 = Mathf.Clamp(CurrentPathTrackIndex, 0, CurrentPath.Tracks.Count - 1);
							RailTrack railTrack3 = ((CurrentPath.Tracks != null && CurrentPath.Tracks.Count > num4) ? CurrentPath.Tracks[num4] : null);
							Junction junction;
							byte requiredBranch;
							if (railTrack3 != null && railTrack3 != railTrack && (SignalRegistry.TryGetSwitchBetweenTracks(railTrack3, railTrack, out junction, out requiredBranch) || SignalRegistry.TryGetSwitchBetweenTracks(railTrack, railTrack3, out junction, out requiredBranch)) && junction != null)
							{
								_offRouteRecoveryTargetTrack = railTrack3;
								_offRouteDivergingSwitch = junction;
								byte offRouteMainlineBranch = 0;
								if (num4 + 1 < CurrentPath.Tracks.Count)
								{
									RailTrack trackB = CurrentPath.Tracks[num4 + 1];
									Junction junction2;
									byte requiredBranch2;
									if (SignalRegistry.TryGetSwitchBetweenTracks(railTrack3, trackB, out junction2, out requiredBranch2) && junction2 == junction)
									{
										offRouteMainlineBranch = requiredBranch2;
									}
								}
								_offRouteMainlineBranch = offRouteMainlineBranch;
								_offRouteRecoveryStage = OffRouteRecoveryStage.Halting;
								_offRouteRecoveryTimer = 0f;
								flag4 = true;
								if (Main.IsDebugLoggingEnabled)
								{
									Main.LogDebug(string.Format("[AITraffic] Train '{0}' off route on dead-end spur '{1}'. Initiating Pass 3 reverse recovery back to '{2}'.", LocoId, railTrack.name, railTrack3.name));
								}
							}
							if (!flag4)
							{
								if (Main.ModEntry != null && Main.ModEntry.Logger != null)
								{
									Main.ModEntry.Logger.Warning(string.Format("[AITraffic] Ambient train '{0}' diverted off route onto '{1}' with no recovery possible. Securing at terminus stop.", LocoId, railTrack.name));
								}
								EnterTerminusStop();
								return;
							}
						}
					}
				}
			}
			if (!IsWorkerDriven && railTrack != null && _obstacleTrack != null && _obstacleTrack != railTrack && !_isObstacleSameDirection && DistanceToObstacle < 2500f)
			{
				_obstacleRerouteCooldown = Mathf.Max(0f, _obstacleRerouteCooldown - dt);
				if (CurrentSpeedKmh < 2f || (_hasPendingDivergingSwitchHold && _pendingDivergingSwitchDistance <= 75f && CurrentSpeedKmh < 5f))
				{
					_obstacleWaitTimer += dt;
				}
				float num5 = (_isObstacleComingHeadOn ? 6f : 12f);
				float requiredWait = num5;
			if (_obstacleWaitTimer >= requiredWait && _obstacleRerouteCooldown <= 0f && _hasPendingDivergingSwitchHold)
				{
					_reroutePending = false;
					bool flag2 = TryDynamicObstacleReroute(railTrack, _obstacleTrack);
					if (!_reroutePending)
					{
						_obstacleRerouteCooldown = (flag2 ? 8f : 15f);
					}
					if (flag2)
					{
						_obstacleWaitTimer = 0f;
					}
				}
			}
			else
			{
				_obstacleWaitTimer = 0f;
			}
			Signals.Game.Signal signal = ((GoverningSignal != null && DistanceToGoverningSignal < 350f) ? GoverningSignal : ApproachingSignal);
			float num6 = ((signal == GoverningSignal) ? DistanceToGoverningSignal : DistanceToSignal);
			Signals.Game.Signal signal3;
			bool flag5 = false;
			if (railTrack != null && signal != null && num6 < 350f)
			{
				Signals.Game.Signal signal2 = ((signal.Parent != null) ? signal.Parent : signal);
				signal3 = ((_shuntingBypassedSignal != null && _shuntingBypassedSignal.Parent != null) ? _shuntingBypassedSignal.Parent : _shuntingBypassedSignal);
				AspectBaseDefinition aspectBaseDefinition = ((signal.CurrentAspect != null) ? signal.CurrentAspect.GetDefinition() : null);
				flag5 = signal.CurrentAspect != null && (signal.CurrentAspect.DisallowPassing || (aspectBaseDefinition != null && aspectBaseDefinition.DisallowPassing));
				if (!flag5 && ApproachingSignal != null && SignalRegistry.IsDistantSignal(ApproachingSignal) && ApproachingSignal.CurrentAspect != null)
				{
					string text3 = ApproachingSignal.CurrentAspect.Id ?? "";
					if (text3.IndexOf("VR0", StringComparison.OrdinalIgnoreCase) >= 0 || text3.IndexOf("DISTANT_STOP", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						flag5 = true;
					}
				}
				if (_isOnSightShuntingMode && signal2 != null && signal2 == signal3)
				{
					flag5 = false;
				}
				if ((_isSelfBlockedShunting || _shuntingBypassedSignal != null) && (_isHoldingForCorridor || _isHoldingInMultiTrack || !float.IsInfinity(DistanceToObstacle)))
				{
					_shuntingBypassedSignal = null;
					_isSelfBlockedShunting = false;
				}
				bool isDestTerminalSig = IsDestinationTerminalSignal(signal, num6);
				// CRITICAL INVARIANT [AIE-19]: Decay _stoppedAtRedTimer on transient aspect flicker while stationary; hard-zero on movement or player yield
				if (_playerYieldWaitTimer > 0f || CurrentSpeedKmh >= 1.5f || (isDestTerminalSig && DistanceToDestination <= 25f))
				{
					_stoppedAtRedTimer = 0f;
				}
				else if (!flag5)
				{
					_stoppedAtRedTimer = Mathf.Max(0f, _stoppedAtRedTimer - 2f * dt);
				}
				if (flag5 && CurrentSpeedKmh < 1f && _playerYieldWaitTimer <= 0f && !(isDestTerminalSig && DistanceToDestination <= 25f))
				{
					_stoppedAtRedTimer += dt;
					if (_stoppedAtRedTimer >= 12f && !_isSelfBlockedShunting && !_isHoldingForCorridor && !_isHoldingInMultiTrack && float.IsInfinity(DistanceToObstacle) && (IsSignalBlockedOnlyBySelf(signal) || CanPassBalloonLoopEntrySignalAtHp0(signal)))
					{
						_isOnSightShuntingMode = true;
						_isSelfBlockedShunting = true;
						_shuntingBypassedSignal = signal;
						SetShuntingTarget(FindNextGoverningMainSignal(signal));
						_stoppedAtRedTimer = 0f;
						if (Main.ModEntry != null && Main.ModEntry.Logger != null)
						{
							Main.ModEntry.Logger.Log(string.Format("[AITraffic] Train '{0}' stopped at signal '{1}' for 12s. Entering On-Sight Shunting Mode (<= 15 km/h) on sight to enter loop/clear interlocking. Next governing signal: '{2}'.", LocoId, SignalRegistry.GetSignalName(signal), (_shuntingTargetSignal != null) ? SignalRegistry.GetSignalName(_shuntingTargetSignal) : "None (Line Clear)"));
						}
					}
					if (_stoppedAtRedTimer >= 30f && !IsWorkerDriven)
					{
						_signalRerouteCooldown -= dt;
						if (_signalRerouteCooldown <= 0f)
						{
							bool flag6 = SignalRegistry.IsEntrySignal(signal);
							bool flag2 = false;
							_reroutePending = false;
							if (!flag6 || !IsStationDestination)
							{
								flag2 = TryDynamicRedSignalReroute(railTrack);
							}
							if (!flag2 && !_reroutePending)
							{
								flag2 = TryDynamicShuntingDetour(railTrack);
							}
							if (!_reroutePending)
							{
								_signalRerouteCooldown = (flag2 ? 8f : 15f);
							}
						}
					}
				}
				else
				{
					_stoppedAtRedTimer = 0f;
				}
				if (flag5 && _playerYieldWaitTimer <= 0f && !isDestTerminalSig)
				{
					if (CurrentSpeedKmh < 1f)
					{
						_signalWaitRetryTimer -= dt;
						if (_signalWaitRetryTimer <= 0f)
						{
							_signalWaitRetryTimer = 5f;
							if (!(CurrentSpeedKmh < 1.5f) || !(DistanceToObstacle < 150f))
							{
								UpdateOriginYardClearedLatch();
								if (_reservedDVSignals.Count == 0 && (SignalRegistry.IsMainSignal(signal) || (!_hasClearedOriginYard && SignalRegistry.RequiresRouteReservation(signal))) && SignalRegistry.TryReserveDVSignal(signal))
								{
									DebouncedWakeAndForceUpdateSignal(signal);
									Signals.Game.Signal signal4 = ((signal != null && signal.Parent != null) ? signal.Parent : signal);
									if (signal4 != null && !_reservedDVSignals.Contains(signal4))
									{
										_reservedDVSignals.Add(signal4);
									}
								}
							}
							else if (signal != null)
							{
								Signals.Game.Signal signal4 = ((signal.Parent != null) ? signal.Parent : signal);
								SignalRegistry.ClearDVSignalReservation(signal);
								_reservedDVSignals.Remove(signal);
								if (signal4 != null)
								{
									_reservedDVSignals.Remove(signal4);
								}
							}
						}
					}
					else
					{
						_signalWaitRetryTimer = 5f;
					}
				}
			}
			if (IsWorkerDriven)
			{
				UpdateWorkerLoopHoldAndBlockedEscalation(railTrack, signal, flag5, dt);
			}
			if (railTrack != null && CurrentSpeedKmh < 1f && CurrentPath != null && CurrentPath.Tracks != null && CurrentPath.Tracks.Count > 1)
			{
				bool flag7 = false;
				int currentPathTrackIndex = CurrentPathTrackIndex;
				for (int j = currentPathTrackIndex; j < CurrentPath.Tracks.Count - 1 && j < currentPathTrackIndex + 4; j++)
				{
					RailTrack railTrack4 = CurrentPath.Tracks[j];
					RailTrack railTrack5 = CurrentPath.Tracks[j + 1];
					if (!(railTrack4 != null) || !(railTrack4.curve != null) || !(railTrack5 != null) || !(railTrack5.curve != null))
					{
						continue;
					}
					RailEdge edge = RailGraph.Instance.GetEdge(railTrack4);
					RailEdge edge2 = RailGraph.Instance.GetEdge(railTrack5);
					if (edge == null || edge2 == null)
					{
						continue;
					}
					RailNode connectingNode = RailGraph.Instance.GetConnectingNode(edge, edge2);
					if (connectingNode != null)
					{
						Vector3 incomingVector = RailGraph.GetIncomingVector(connectingNode, edge);
						Vector3 departingVector = RailGraph.GetDepartingVector(connectingNode, edge2);
						if (Vector3.Dot(incomingVector, departingVector) < 0.2f)
						{
							flag7 = true;
							break;
						}
					}
				}
				if (flag7)
				{
					_stuckRecoveryCooldown -= dt;
					if (_stuckRecoveryCooldown <= 0f)
					{
						RailTrack railTrack2 = CurrentPath.Tracks[CurrentPath.Tracks.Count - 1];
						if (railTrack2 != null && railTrack2 != railTrack)
						{
							bool flag3 = TargetDirection >= 0f;
							if (_trainCar != null && _trainCar.FrontBogie != null && _trainCar.RearBogie != null && _trainCar.FrontBogie.traveller != null && _trainCar.RearBogie.traveller != null && _trainCar.FrontBogie.track == _trainCar.RearBogie.track)
							{
								flag3 = _trainCar.FrontBogie.traveller.Span >= _trainCar.RearBogie.traveller.Span;
							}
							PathfinderOptions pathfinderOptions3 = new PathfinderOptions();
							pathfinderOptions3.Requester = this;
							pathfinderOptions3.RequesterTrainset = ((_trainCar != null) ? _trainCar.trainset : null);
							pathfinderOptions3.PreventPlayerOvertake = false;
							pathfinderOptions3.PreferSpeedOverDistance = true;
							pathfinderOptions3.AvoidOccupiedTracks = true;
							pathfinderOptions3.StrictlyAvoidOccupied = true;
							pathfinderOptions3.MaxSearchDistance = 5000000f;
							PathfinderOptions pathfinderOptions2 = pathfinderOptions3;
							string text4 = BuildRerouteKey("HAIRPIN", railTrack, null, railTrack2, flag3);
							RailPath path2;
							if (!TryGetAsyncReroute(text4, railTrack, railTrack2, flag3, pathfinderOptions2, out path2))
							{
								_reroutePending = true;
								_switchHoldDistance = 0f;
								_pathUpdateCooldown = 0.05f;
								return;
							}
							_stuckRecoveryCooldown = 10f;
							_consumedRerouteKeys.Remove(text4);
							if (Main.ModEntry != null && Main.ModEntry.Logger != null)
							{
								Main.ModEntry.Logger.Warning(string.Format("[AITraffic] Train '{0}' detected upcoming hairpin loop in planned route on track '{1}'. Recalculating route.", LocoId, railTrack.name));
							}
							if (path2 != null && path2.IsValid && path2.Tracks != null && path2.Tracks.Count > 1)
							{
								CurrentPath = path2;
								CurrentPathTrackIndex = 0;
								_upcomingTracks.Clear();
								for (int i = 0; i < CurrentPath.Tracks.Count; i++)
								{
									_upcomingTracks.Add(CurrentPath.Tracks[i]);
								}
							}
						}
						else
						{
							_stuckRecoveryCooldown = 10f;
						}
					}
				}
			}
			TryRightHandCorridorRealignment(railTrack, dt);
			if (CurrentPath.Tracks != null && CurrentPath.Tracks.Count > CurrentPathTrackIndex)
			{
				_upcomingTracks.Clear();
				for (int k = CurrentPathTrackIndex; k < CurrentPath.Tracks.Count; k++)
				{
					_upcomingTracks.Add(CurrentPath.Tracks[k]);
				}
			}
			if (railTrack != null && railTrack.curve != null)
			{
				double num7 = ((_trainCar != null && _trainCar.FrontBogie != null && _trainCar.FrontBogie.traveller != null) ? _trainCar.FrontBogie.traveller.Span : 0.0);
				float t = Mathf.Clamp01((float)(num7 / (double)railTrack.curve.length));
				Vector3 tangentAt = railTrack.curve.GetTangentAt(t);
				if (CurrentPath.Tracks != null && CurrentPath.Tracks.Count > CurrentPathTrackIndex + 1)
				{
					RailTrack railTrack6 = CurrentPath.Tracks[CurrentPathTrackIndex + 1];
					if (railTrack6 != null && railTrack6.curve != null)
					{
						Vector3 pointAt = railTrack.curve.GetPointAt(0f);
						Vector3 pointAt2 = railTrack.curve.GetPointAt(1f);
						Vector3 pointAt3 = railTrack6.curve.GetPointAt(0f);
						Vector3 pointAt4 = railTrack6.curve.GetPointAt(1f);
						float num8 = Mathf.Min(Vector3.Distance(pointAt2, pointAt3), Vector3.Distance(pointAt2, pointAt4));
						float num9 = Mathf.Min(Vector3.Distance(pointAt, pointAt3), Vector3.Distance(pointAt, pointAt4));
						TargetDirection = ((num8 <= num9) ? 1f : (-1f));
					}
				}
				else if (CurrentPath.Tracks != null && CurrentPathTrackIndex > 0 && CurrentPathTrackIndex == CurrentPath.Tracks.Count - 1)
				{
					RailTrack railTrack3 = CurrentPath.Tracks[CurrentPathTrackIndex - 1];
					if (railTrack3 != null && railTrack3.curve != null)
					{
						Vector3 pointAt = railTrack.curve.GetPointAt(0f);
						Vector3 pointAt2 = railTrack.curve.GetPointAt(1f);
						Vector3 pointAt5 = railTrack3.curve.GetPointAt(0f);
						Vector3 pointAt6 = railTrack3.curve.GetPointAt(1f);
						float num10 = Mathf.Min(Vector3.Distance(pointAt, pointAt5), Vector3.Distance(pointAt, pointAt6));
						float num11 = Mathf.Min(Vector3.Distance(pointAt2, pointAt5), Vector3.Distance(pointAt2, pointAt6));
						TargetDirection = ((num10 <= num11) ? 1f : (-1f));
					}
				}
				else
				{
					Vector3 lhs = ((_trainCar != null) ? _trainCar.transform.forward : Vector3.forward);
					TargetDirection = ((Vector3.Dot(lhs, tangentAt) >= 0f) ? 1f : (-1f));
				}
				Vector3 rhs = tangentAt * TargetDirection;
				Vector3 vector = ((_trainCar != null) ? _trainCar.transform.forward : Vector3.forward);
				_desiredReverser = ((Vector3.Dot(vector, rhs) >= 0f) ? 1f : (-1f));
				if (_ambientLockedReverser == 0f)
				{
					_ambientLockedReverser = _desiredReverser;
				}
				if (IsIntentionalReverseActive)
				{
					_commandedReverser = ((_ambientLockedReverser != 0f) ? (0f - _ambientLockedReverser) : (0f - TargetDirection));
					_desiredReverser = _commandedReverser;
				}
				else
				{
					_desiredReverser = _ambientLockedReverser;
				}
				Vector3 lhs2 = vector * _ambientLockedReverser;
				TargetDirection = ((Vector3.Dot(lhs2, tangentAt) >= 0f) ? 1f : (-1f));
			}
			double num12;
			if (CurrentPath.Tracks != null && CurrentPath.Tracks.Count > CurrentPathTrackIndex)
			{
				num12 = 0.0;
				if (_trainCar != null && _trainCar.FrontBogie != null && _trainCar.FrontBogie.traveller != null)
				{
					num12 = _trainCar.FrontBogie.traveller.Span;
				}
				else if (_trainCar != null && _trainCar.RearBogie != null && _trainCar.RearBogie.traveller != null)
				{
					num12 = _trainCar.RearBogie.traveller.Span;
				}
				float num13 = 0f;
				if (railTrack != null && railTrack.curve != null)
				{
					float length = railTrack.curve.length;
					num13 = ((TargetDirection >= 0f) ? Mathf.Max(0f, length - (float)num12) : Mathf.Max(0f, (float)num12));
				}
				for (int k = CurrentPathTrackIndex + 1; k < CurrentPath.Tracks.Count; k++)
				{
					RailTrack railTrack7 = CurrentPath.Tracks[k];
					if (railTrack7 != null && railTrack7.curve != null)
					{
						num13 += railTrack7.curve.length;
					}
				}
				if (IsStationDestination || IsTerminusDestination)
				{
					Signals.Game.Signal unusedDestStopSig;
					bool unusedTwoOpenSides;
					float destStopSetback = GetDestinationStopSetback(out unusedDestStopSig, out unusedTwoOpenSides);
					DistanceToDestination = Mathf.Max(0f, num13 - destStopSetback);
				}
				else
				{
					DistanceToDestination = float.PositiveInfinity;
				}
			}
			if (IsStationDestination && (DistanceToDestination < 2000f || _isApproachStaging))
			{
				ApproachDestination(dt);
			}
			// CRITICAL INVARIANT [WRK-10]: worker-approach staging audit — only on a terminus approach toe (≤2000 m); never on ambient station holds
			if (IsWorkerDriven && !IsStationDestination && IsTerminusDestination && (DistanceToDestination <= 2000f || _isWorkerApproachStaging))
			{
				AuditWorkerApproachCongestion(dt);
			}
			if (CurrentPath.Tracks == null || CurrentPath.Tracks.Count <= 1 || !(_trainCar != null) || _yieldReverseStage != 0 || _offRouteRecoveryStage != 0)
			{
				return;
			}
			Vector3 position = _trainCar.transform.position;
			Bogie bogie = null;
			TrainCar tailCarForPass = GetConsistTailCar();
			if (tailCarForPass != null)
			{
				bogie = GetConsistTailBogie(tailCarForPass);
			}
			if (bogie == null)
			{
				bogie = _trainCar.RearBogie ?? _trainCar.FrontBogie;
			}
			num12 = 0.0;
			if (_trainCar.FrontBogie != null && _trainCar.FrontBogie.traveller != null)
			{
				num12 = _trainCar.FrontBogie.traveller.Span;
			}
			float num19 = ((railTrack != null && railTrack.curve != null) ? railTrack.curve.length : 0f);
			float num20 = ((TargetDirection >= 0f) ? Mathf.Max(0f, num19 - (float)num12) : Mathf.Max(0f, (float)num12));
			float num21 = num20;
			_switchHoldDistance = float.PositiveInfinity;
			bool flag8 = State == EngineState.StationHold || State == EngineState.TerminusStop;
			bool flag9 = CurrentSpeedKmh < 1f && (flag8 || State == EngineState.Idle || (State == EngineState.Braking && TargetSpeedKmh <= 1f));
			if ((State == EngineState.TerminusStop || (State == EngineState.StationHold && DwellTimeRemaining > 10f)) && SwitchController.Instance != null)
			{
				// CRITICAL INVARIANT [WRK-04]: ReleaseAllLocksFor
				SwitchController.Instance.ReleaseAllLocksFor(this);
			}
			ReleasePassedAndConflictingSwitches();
			bool flag10 = Main.Settings != null && Main.Settings.RideAlongMode;
			// CRITICAL INVARIANT [AIE-17]: Resolve governing signal before distant ApproachingSignal so Vr 0 never masks Hp 0
			Signals.Game.Signal signal5 = null;
			float signal5Dist = float.PositiveInfinity;
			bool flag11 = false;
			Signals.Game.Signal candidateSig = (GoverningSignal != null && DistanceToGoverningSignal < 2000f)
				? GoverningSignal
				: ((ApproachingSignal != null && DistanceToSignal < 2000f) ? ApproachingSignal : null);
			if (candidateSig != null)
			{
				signal5 = ((candidateSig.Parent != null) ? candidateSig.Parent : candidateSig);
				signal5Dist = ((candidateSig == GoverningSignal) ? DistanceToGoverningSignal : DistanceToSignal);
				if (signal5 != null && signal5.IsOn && signal5.CurrentAspect != null)
				{
					flag11 = signal5.CurrentAspect.DisallowPassing;
					if (!flag11 && CurrentSpeedKmh >= 1.5f)
					{
						_stoppedSwitchAlignCooldown = 0f;
					}
				}
			}
			if ((signal5 == null || !SignalRegistry.IsGoverningSignal(signal5)) && _upcomingSignalBlocks != null && _upcomingSignalBlocks.Count > 0 && _upcomingSignalBlocks[0].ExitSignal != null && _upcomingSignalBlocks[0].DistanceToExit < 2000f)
			{
				signal5 = _upcomingSignalBlocks[0].ExitSignal;
				signal5Dist = _upcomingSignalBlocks[0].DistanceToExit;
				if (signal5 != null && signal5.IsOn && signal5.CurrentAspect != null)
				{
					flag11 = signal5.CurrentAspect.DisallowPassing;
					if (!flag11 && CurrentSpeedKmh >= 1.5f)
					{
						_stoppedSwitchAlignCooldown = 0f;
					}
				}
			}
			bool isDestTerminalSig5 = signal5 != null && IsDestinationTerminalSignal(signal5, signal5Dist);
			signal3 = ((_shuntingBypassedSignal != null && _shuntingBypassedSignal.Parent != null) ? _shuntingBypassedSignal.Parent : _shuntingBypassedSignal);
			if (_isOnSightShuntingMode && signal5 != null && signal5 == signal3)
			{
				flag11 = false;
			}
			int num22 = (flag11 ? Math.Min(_upcomingTracks.Count, 40) : Math.Min(_upcomingTracks.Count, 30));
			float num23 = (flag11 ? 2500f : 1500f);
			var governingSig = signal5;
			// CRITICAL INVARIANT [AIE-08]: Entry Signal lookahead exemption
			if ((_isHoldingForCorridor || _isHoldingInMultiTrack) && (governingSig == null || !AITraffic.Navigation.SignalRegistry.IsEntrySignal(governingSig)))
			{
				float num24 = (float.IsInfinity(_corridorHoldDistance) ? 0f : _corridorHoldDistance);
				if (num24 > 15f)
				{
					num23 = Mathf.Min(num23, num24 - 15f);
				}
				else if (_isHoldingInMultiTrack)
				{
					// CRITICAL INVARIANT [JNC-09]: Once stopped/halted at a Bottleneck Hold boundary (num24 <= 15f), never reach past the hold point to throw crossover/bottleneck switches.
					num23 = 0f;
				}
			}
			if (!float.IsInfinity(DistanceToObstacle))
			{
				num23 = Mathf.Min(num23, Mathf.Max(0f, DistanceToObstacle - 25f));
			}
			bool flag12 = CurrentSpeedKmh < 1.5f && (flag11 || flag8);
			_seenSwitchesThisPass.Clear();
			int num25 = 0;
			bool anySwitchChanged = false;
			for (int k = 1; k < _upcomingTracks.Count && k < num22 && !(num21 > num23) && !(num23 <= 0f); k++)
			{
				RailTrack railTrack8 = _upcomingTracks[k - 1];
				RailTrack railTrack9 = _upcomingTracks[k];
				Junction junction3;
				byte requiredBranch3;
				if (railTrack8 != null && railTrack9 != null && railTrack8 != railTrack9 && SignalRegistry.TryGetSwitchBetweenTracks(railTrack8, railTrack9, out junction3, out requiredBranch3))
				{
					if (_isOnSightShuntingMode && _isSelfBlockedShunting && num25 >= 2)
					{
						if (railTrack9 != null && railTrack9.curve != null)
						{
							num21 += railTrack9.curve.length;
						}
						continue;
					}
					if (!_seenSwitchesThisPass.Add(junction3))
					{
						if (railTrack9 != null && railTrack9.curve != null)
						{
							num21 += railTrack9.curve.length;
						}
						continue;
					}
					float num26 = Vector3.Distance(position, junction3.position);
					float num27 = num21;
					bool flag13 = false;
					bool flag14 = false;
					if (_upcomingSignalBlocks != null && _upcomingSignalBlocks.Count > 0)
					{
						SignalBlockInfo signalBlockInfo = _upcomingSignalBlocks[0];
						if (signalBlockInfo != null && signalBlockInfo.Switches != null)
						{
							for (int l = 0; l < signalBlockInfo.Switches.Count; l++)
							{
								if (signalBlockInfo.Switches[l].Junction == junction3)
								{
									flag14 = true;
									break;
								}
							}
						}
						if (!flag10)
						{
							for (int m = 1; m < _upcomingSignalBlocks.Count; m++)
							{
								SignalBlockInfo signalBlockInfo2 = _upcomingSignalBlocks[m];
								if (signalBlockInfo2 != null && signalBlockInfo2.EntrySignal != null && SignalRegistry.IsEntrySignal(signalBlockInfo2.EntrySignal))
								{
									continue;
								}
								if (signalBlockInfo2 != null && signalBlockInfo2.IsPlayerOccupied && signalBlockInfo2.Switches != null)
								{
									for (int l = 0; l < signalBlockInfo2.Switches.Count; l++)
									{
										if (signalBlockInfo2.Switches[l].Junction == junction3)
										{
											flag13 = true;
											break;
										}
									}
								}
								if (flag13)
								{
									break;
								}
							}
						}
					}
					bool flag15 = !flag10 && SignalRegistry.IsSwitchOccupiedByPlayer(junction3, (_trainCar != null) ? _trainCar.trainset : null);
					bool flag16 = !flag10 && SignalRegistry.IsSwitchReservedByPlayerSignal(junction3);
					bool flag17 = ShouldProtectSwitchLock(junction3);
					Trainset playerTrainset;
					Vector3 playerPosition;
					float playerSpeedKmh;
					bool flag18 = SignalRegistry.TryGetPlayerTrainInfo(out playerTrainset, out playerPosition, out playerSpeedKmh) && playerSpeedKmh >= 1f;
					if (!flag10 && !flag17 && (flag13 || flag16 || (flag15 && flag18)))
					{
						SwitchController.Instance.ReleaseSwitch(junction3, this);
						if (railTrack9 != null && railTrack9.curve != null)
						{
							num21 += railTrack9.curve.length;
						}
						if (num21 > num23 || k >= num22)
						{
							break;
						}
						continue;
					}
					bool flag19 = CurrentSpeedKmh < 1.5f && DistanceToObstacle < 150f;
					flag12 = CurrentSpeedKmh < 1.5f && (flag11 || flag8);
					bool flag20 = junction3.selectedBranch == requiredBranch3;
					bool flag21 = !flag19 && State != EngineState.TerminusStop && (State != EngineState.StationHold || DwellTimeRemaining <= 10f);
					bool flag22 = CurrentSpeedKmh < 1.5f;
					if (_stoppedSwitchAlignCooldown > 0f)
					{
						flag21 = false;
					}
					if ((flag12 || flag22) && !flag20 && flag21)
					{
						TrainCar occupyingCar;
						bool flag23 = SwitchController.IsSwitchPhysicallyOccupied(junction3, out occupyingCar, (_trainCar != null) ? _trainCar.trainset : null);
						bool flag24 = flag15 && flag18;
						bool flag25 = flag16;
						if (flag23 || flag24 || flag25)
						{
							_stoppedSwitchAlignCooldown = 30f;
							flag21 = false;
						}
					}
					bool flag26 = false;
					float jCooldownUntil;
					if (flag11 && CurrentSpeedKmh < 1.5f && !flag14 && num27 > 600f)
					{
						flag21 = false;
					}
					if (flag21 && _switchAlignCooldownUntil.TryGetValue(junction3, out jCooldownUntil) && Time.time < jCooldownUntil)
					{
						flag21 = false;
					}
					if (!flag20 && flag21 && !flag14 && (CurrentSpeedKmh < 1.5f || (num27 >= 150f && num26 >= 150f)))
					{
						byte lastReqBranch;
						float lastReqTime;
						if (_lastRequestedSwitchBranch.TryGetValue(junction3, out lastReqBranch) &&
							lastReqBranch == requiredBranch3 &&
							_lastRequestedSwitchTime.TryGetValue(junction3, out lastReqTime) &&
							Time.time - lastReqTime <= 3.0f)
						{
							_switchAlignCooldownUntil[junction3] = Time.time + 6.0f;
							flag21 = false;
						}
					}
					if (_isHoldingInMultiTrack && (!flag14 || (!float.IsInfinity(_corridorHoldDistance) && num27 >= _corridorHoldDistance)))
					{
						flag21 = false;
					}
					if (!flag20 && flag21)
					{
						int selectedBranch = junction3.selectedBranch;
						flag20 = SwitchController.Instance.RequestSwitchAlignment(junction3, requiredBranch3, this, false);
						if (flag20)
						{
							_lastRequestedSwitchBranch[junction3] = requiredBranch3;
							_lastRequestedSwitchTime[junction3] = Time.time;
							if (junction3.selectedBranch != selectedBranch)
							{
								flag26 = true;
								anySwitchChanged = true;
							}
						}
						else
						{
							float denyCooldown = (CurrentSpeedKmh >= 1.5f) ? 3f : 5f;
							_switchAlignCooldownUntil[junction3] = Time.time + denyCooldown;
							if (_stoppedSwitchAlignCooldown <= 0f)
							{
								// CRITICAL INVARIANT [JNC-09]: Enforce switch alignment retry cooldown when denied (3s moving, 5s stationary) to prevent 0.4s crossover lock thrashing
								_stoppedSwitchAlignCooldown = denyCooldown;
							}
						}
					}
					if (_isOnSightShuntingMode && _isSelfBlockedShunting)
					{
						num25++;
					}
					if (flag26 && flag11 && signal5 != null)
					{
						SignalRegistry.ClearSignalReserveCooldown(signal5);
						DebouncedWakeAndForceUpdateSignal(signal5);
						if (signal5.IsOn && signal5.CurrentAspect != null)
						{
							flag11 = signal5.CurrentAspect.DisallowPassing;
							if (!flag11)
							{
								_stoppedSwitchAlignCooldown = ((CurrentSpeedKmh >= 1.5f) ? 0f : 5f);
								_switchHoldDistance = float.PositiveInfinity;
								num22 = Math.Min(num22, Math.Max(k + 3, 20));
								num23 = Mathf.Min(num23, Mathf.Max(num21 + 300f, 1200f));
							}
						}
					}
					if (!flag20 && num27 < 600f)
					{
						float routeDist = num27;
			// CRITICAL INVARIANT [AIE-10]: Unified 35m Unaligned Switch Stop Boundary
			float b = Mathf.Max(0.0f, routeDist - 35.0f);
						if (CurrentSpeedKmh < 1.5f && num27 <= 45f)
						{
							b = 0f;
						}
						_switchHoldDistance = Mathf.Min(_switchHoldDistance, b);
					}
					if (_isOnSightShuntingMode && num27 < 300f)
					{
						bool flag27 = !flag20;
						if (!flag27 && railTrack9 != null)
						{
							object holder;
							if (RailGraph.Instance.IsTrackOccupied(railTrack9, null, _trainCar.trainset) || SignalRegistry.IsTrackOccupiedByPlayer(railTrack9, _trainCar.trainset) || SignalRegistry.IsTrackReservedByPlayerSignal(railTrack9))
							{
								flag27 = true;
							}
							else if (RailGraph.Instance.TryGetTrackReservationHolder(railTrack9, this, out holder) && !object.ReferenceEquals(holder, this))
							{
								flag27 = true;
							}
						}
						if (flag27)
						{
							float b2 = Mathf.Max(0f, num27 - 50f);
							if (CurrentSpeedKmh < 1.5f && num27 <= 60f)
							{
								b2 = 0f;
							}
							_switchHoldDistance = Mathf.Min(_switchHoldDistance, b2);
						}
					}
					bool flag28 = !flag11 && !flag8 && TargetSpeedKmh > 0f && (_commandedThrottle > 0.05f || State == EngineState.Accelerating || CurrentSpeedKmh >= 0.5f);
					bool flag29 = CurrentSpeedKmh >= 0.5f && !flag11 && !flag8;
					bool flag30 = _isOnSightShuntingMode && _isSelfBlockedShunting && (CurrentSpeedKmh >= 0.5f || _commandedThrottle > 0.05f) && !flag8;
					// CRITICAL INVARIANT [AIE-19]: Lock aligned Block-0 / protected throat switches while waiting at Hp 0 when not holding/yielding
					bool flagRedBlock0Lock = flag11 && !flag8 && !flag19 && !_isHoldingForCorridor && !_isHoldingInMultiTrack && !_isApproachStaging && _playerYieldWaitTimer <= 0f && flag20 && (flag14 || flag17);
					// CRITICAL INVARIANT [JNC-09]: Lock aligned route switches when ready to depart (including from stationary switch-hold) so lower-priority trains cannot flip unlocked crossover switches back.
					bool flagReadyToDepartLock = !flag11 && !flag8 && !flag19 && !_isHoldingForCorridor && !_isHoldingInMultiTrack && !_isApproachStaging && !_isEmergencyStop && !IsPermanentlyStalled && State != EngineState.CoPilotStandby && _playerYieldWaitTimer <= 0f && flag20 && (flag14 || flag17 || num27 < 250f || num26 < 250f);
					bool flag31 = flag29 || flag28 || flag30 || flagRedBlock0Lock || flagReadyToDepartLock;
					bool flag32 = !flag11 && !flag8 && TargetSpeedKmh > 0f && (num27 < 50f || num26 < 50f);
					bool suppressHoldLock = (CurrentSpeedKmh < 1.5f && (_isHoldingForCorridor || _isHoldingInMultiTrack)) || (_isHoldingInMultiTrack && (!flag14 || (!float.IsInfinity(_corridorHoldDistance) && num27 >= _corridorHoldDistance)));
					if ((flag31 || flag32) && (flag14 || flag17 || flag30 || num27 < 250f || num26 < 250f))
					{
						if (!flag19 && !suppressHoldLock)
						{
							SwitchController.Instance.TryLockSwitch(junction3, this, 60f);
							if (!flag11 && (num27 < 40f || num26 < 40f) && bogie != null)
							{
								SwitchController.Instance.RegisterTrainPassing(this, junction3, bogie, railTrack9, 90f);
							}
						}
						else if (flag19)
						{
							SwitchController.Instance.ReleaseSwitch(junction3, this);
						}
					}
				}
				if (railTrack9 != null && railTrack9.curve != null)
				{
					num21 += railTrack9.curve.length;
				}
				if (num21 > num23 || k >= num22)
				{
					break;
				}
			}
			if (anySwitchChanged)
			{
				SignalRegistry.CalculateUpcomingSignalBlocks(railTrack, num12, TargetDirection, UpcomingTracks, (_trainCar != null) ? _trainCar.trainset : null, _upcomingSignalBlocks, 3000f);
				_speedProfileUpdateCooldown = 0f;
				if (signal5 != null)
				{
					SignalRegistry.ClearSignalReserveCooldown(signal5);
				}
			}
			// CRITICAL INVARIANT [AIE-19]: Pre-gate signal5 reservation with !flag33 && _playerYieldWaitTimer <= 0f to prevent same-tick reserve-then-purge storms, and enforce 5s retry cooldown per [AIE-08]
			bool flag33PreGate = (CurrentSpeedKmh < 1.5f && DistanceToObstacle < 150f) || _isHoldingForCorridor || _isHoldingInMultiTrack;
			if (flag12 && flag11 && _stoppedSwitchAlignCooldown <= 0f && !flag33PreGate && _playerYieldWaitTimer <= 0f)
			{
				if (signal5 != null && SignalRegistry.IsEntrySignal(signal5))
				{
					HashSet<Signals.Game.Signal> hashSet = new HashSet<Signals.Game.Signal>();
					List<Signals.Game.Signal> list = null;
					foreach (Signals.Game.Signal reservedDVSignal in _reservedDVSignals)
					{
						Signals.Game.Signal signal6 = ((reservedDVSignal != null && reservedDVSignal.Parent != null) ? reservedDVSignal.Parent : reservedDVSignal);
						Signals.Game.Signal signal7 = ((signal5 != null && signal5.Parent != null) ? signal5.Parent : signal5);
						if (signal6 != null && signal6 != signal7)
						{
							if (list == null)
							{
								list = new List<Signals.Game.Signal>();
							}
							list.Add(signal6);
						}
					}
					if (list != null)
					{
						for (int l = 0; l < list.Count; l++)
						{
							Signals.Game.Signal signal8 = list[l];
							SignalRegistry.ClearDVSignalReservation(signal8);
							_reservedDVSignals.Remove(signal8);
							hashSet.Add(signal8);
						}
					}
					List<RailTrack> list2 = new List<RailTrack>();
					if (_upcomingSignalBlocks != null && _upcomingSignalBlocks.Count > 1)
					{
						for (int m = 1; m < _upcomingSignalBlocks.Count; m++)
						{
							SignalBlockInfo signalBlockInfo3 = _upcomingSignalBlocks[m];
							if (signalBlockInfo3 == null || signalBlockInfo3.Tracks == null)
							{
								continue;
							}
							for (int i = 0; i < signalBlockInfo3.Tracks.Count; i++)
							{
								RailTrack railTrack10 = signalBlockInfo3.Tracks[i];
								if (railTrack10 != null && !list2.Contains(railTrack10))
								{
									list2.Add(railTrack10);
								}
							}
						}
					}
					if (_upcomingTracks != null)
					{
						int currentPathTrackIndex = Math.Min(1, _upcomingTracks.Count);
						int num28 = Math.Min(_upcomingTracks.Count, 40);
						for (int i = currentPathTrackIndex; i < num28; i++)
						{
							RailTrack railTrack10 = _upcomingTracks[i];
							if (railTrack10 != null && !list2.Contains(railTrack10))
							{
								list2.Add(railTrack10);
							}
						}
					}
					int num29 = SignalRegistry.PurgeDownstreamRouteReservations(list2, signal5, this, hashSet);
					if ((hashSet.Count > 0 || num29 > 0) && Main.ModEntry != null && Main.ModEntry.Logger != null)
					{
						Main.ModEntry.Logger.Log(string.Format("[AITraffic] Train '{0}' held at Entry Signal '{1}' with Hp 0. Purged downstream reservations ({2} signals). Retrying Entry Signal...", LocoId, SignalRegistry.GetSignalName(signal5), hashSet.Count + num29));
					}
					if (SignalRegistry.TryReserveDVSignal(signal5))
					{
						DebouncedWakeAndForceUpdateSignal(signal5);
						Signals.Game.Signal signal7 = ((signal5 != null && signal5.Parent != null) ? signal5.Parent : signal5);
						if (signal7 != null && !_reservedDVSignals.Contains(signal7))
						{
							_reservedDVSignals.Add(signal7);
						}
					}
					if (signal5.IsOn && signal5.CurrentAspect != null)
					{
						flag11 = signal5.CurrentAspect.DisallowPassing;
						if (!flag11)
						{
							_stoppedSwitchAlignCooldown = ((CurrentSpeedKmh >= 1.5f) ? 0f : 5f);
							_switchHoldDistance = float.PositiveInfinity;
						}
						else
						{
							_stoppedSwitchAlignCooldown = 5f;
						}
					}
					else
					{
						_stoppedSwitchAlignCooldown = 5f;
					}
				}
				else if (signal5 != null && !isDestTerminalSig5)
				{
					if (SignalRegistry.TryReserveDVSignal(signal5))
					{
						DebouncedWakeAndForceUpdateSignal(signal5);
						Signals.Game.Signal signal7 = ((signal5 != null && signal5.Parent != null) ? signal5.Parent : signal5);
						if (signal7 != null && !_reservedDVSignals.Contains(signal7))
						{
							_reservedDVSignals.Add(signal7);
						}
					}
					if (signal5.IsOn && signal5.CurrentAspect != null)
					{
						flag11 = signal5.CurrentAspect.DisallowPassing;
						if (!flag11)
						{
							_stoppedSwitchAlignCooldown = ((CurrentSpeedKmh >= 1.5f) ? 0f : 5f);
							_switchHoldDistance = float.PositiveInfinity;
						}
						else
						{
							_stoppedSwitchAlignCooldown = 5f;
						}
					}
					else
					{
						_stoppedSwitchAlignCooldown = 5f;
					}
				}
			}
			HashSet<RailTrack> desiredReservationsScratch = _desiredReservationsScratch;
			desiredReservationsScratch.Clear();
			bool suppressDownstreamSingleTrackRes = _isHoldingForCorridor || _isHoldingInMultiTrack;
			for (int m = 0; m < _upcomingSignalBlocks.Count; m++)
			{
				SignalBlockInfo signalBlockInfo2 = _upcomingSignalBlocks[m];
				if (signalBlockInfo2 == null || signalBlockInfo2.Tracks == null)
				{
					continue;
				}
				if (suppressDownstreamSingleTrackRes && m > 0)
				{
					continue;
				}
				for (int i = 0; i < signalBlockInfo2.Tracks.Count; i++)
				{
					RailTrack railTrack10 = signalBlockInfo2.Tracks[i];
					if (railTrack10 == null)
					{
						continue;
					}
					if (suppressDownstreamSingleTrackRes && railTrack10 != railTrack && !_activeCorridorTracks.Contains(railTrack10))
					{
						RailEdge resEdge = (RailGraph.Instance != null) ? RailGraph.Instance.GetEdge(railTrack10) : null;
						if (resEdge != null && !IsPassingLoopOrPairedDoubleTrack(resEdge, railTrack10) && !resEdge.IsYardTrack)
						{
							continue;
						}
					}
					desiredReservationsScratch.Add(railTrack10);
					if (!_reservedTracks.Contains(railTrack10))
					{
						if (RailGraph.Instance != null && RailGraph.Instance.IsInitialized)
						{
							RailGraph.Instance.TryReserveTrack(railTrack10, this);
						}
						_reservedTracks.Add(railTrack10);
					}
				}
			}
			HashSet<Signals.Game.Signal> desiredSignalReservationsScratch = _desiredSignalReservationsScratch;
			desiredSignalReservationsScratch.Clear();
			Signals.Game.Signal signal9 = null;
			bool flag33 = (CurrentSpeedKmh < 1.5f && DistanceToObstacle < 150f) || _isHoldingForCorridor || _isHoldingInMultiTrack;
			if (!flag33)
			{
				Signals.Game.Signal signal10 = null;
				float signal10Dist = float.PositiveInfinity;
				if (signal5 != null)
				{
					signal10 = ((signal5.Parent != null) ? signal5.Parent : signal5);
					signal10Dist = signal5Dist;
				}
				else if (ApproachingSignal != null && DistanceToSignal < 2000f)
				{
					Signals.Game.Signal signal11 = ((ApproachingSignal.Parent != null) ? ApproachingSignal.Parent : ApproachingSignal);
					if (SignalRegistry.IsGoverningSignal(signal11))
					{
						signal10 = signal11;
						signal10Dist = DistanceToSignal;
					}
				}
				if (signal10 == null && GoverningSignal != null && DistanceToGoverningSignal < 2000f)
				{
					Signals.Game.Signal signal12 = ((GoverningSignal.Parent != null) ? GoverningSignal.Parent : GoverningSignal);
					if (SignalRegistry.IsGoverningSignal(signal12))
					{
						signal10 = signal12;
						signal10Dist = DistanceToGoverningSignal;
					}
				}
				if (signal10 == null && _upcomingSignalBlocks.Count > 0 && _upcomingSignalBlocks[0].ExitSignal != null && _upcomingSignalBlocks[0].DistanceToExit < 2000f)
				{
					signal10 = _upcomingSignalBlocks[0].ExitSignal;
					signal10Dist = _upcomingSignalBlocks[0].DistanceToExit;
				}
				if (_isOnSightShuntingMode && signal10 != null && signal10 == signal3)
				{
					signal10 = null;
				}
				if (signal10 != null && IsDestinationTerminalSignal(signal10, signal10Dist))
				{
					signal10 = null;
				}
				if (signal10 != null && SignalRegistry.IsGoverningSignal(signal10))
				{
					Signals.Game.Signal signal13 = ((signal10.Parent != null) ? signal10.Parent : signal10);
					SignalBlockInfo signalBlockInfo4 = ((_upcomingSignalBlocks.Count > 0) ? _upcomingSignalBlocks[0] : null);
					SignalBlockInfo signalBlockInfo5 = ((signalBlockInfo4 != null && signalBlockInfo4.ExitSignal == signal13 && _upcomingSignalBlocks.Count > 1) ? _upcomingSignalBlocks[1] : null);
					bool flag34 = (signalBlockInfo4 == null || !signalBlockInfo4.IsPlayerOccupied) && (signalBlockInfo5 == null || !signalBlockInfo5.IsPlayerOccupied);
					if (HoldsSignalReservation(signal13) && flag34)
					{
						signal9 = signal13;
						desiredSignalReservationsScratch.Add(signal13);
					}
					else
					{
						bool flag35 = SignalRegistry.IsEntrySignal(signal13);
						bool flag36 = true;
						bool flag37 = true;
						if (signalBlockInfo4 != null)
						{
							flag36 = signalBlockInfo4.AreSwitchesAligned && signalBlockInfo4.IsClear;
							if (signalBlockInfo5 != null)
							{
								flag37 = ((!flag35) ? (signalBlockInfo5.AreSwitchesAligned && signalBlockInfo5.IsClear) : (signalBlockInfo5.AreSwitchesAligned && !signalBlockInfo5.IsPlayerOccupied));
							}
						}
						if (flag36 && flag37 && flag34)
						{
							signal9 = signal13;
						}
					}
				}
				else if (_upcomingSignalBlocks.Count > 0 && _upcomingSignalBlocks[0].ExitSignal != null)
				{
					SignalBlockInfo signalBlockInfo4 = _upcomingSignalBlocks[0];
					float distanceToExit = signalBlockInfo4.DistanceToExit;
					if (distanceToExit < 2000f && signalBlockInfo4.AreSwitchesAligned && signalBlockInfo4.IsClear && !IsDestinationTerminalSignal(signalBlockInfo4.ExitSignal, distanceToExit))
					{
						Signals.Game.Signal exitSignal = signalBlockInfo4.ExitSignal;
						Signals.Game.Signal signal14 = ((exitSignal.Parent != null) ? exitSignal.Parent : exitSignal);
						SignalBlockInfo signalBlockInfo5 = ((_upcomingSignalBlocks.Count > 1 && _upcomingSignalBlocks[1].EntrySignal == signal14) ? _upcomingSignalBlocks[1] : null);
						bool flag38 = !signalBlockInfo4.IsPlayerOccupied && (signalBlockInfo5 == null || !signalBlockInfo5.IsPlayerOccupied);
						if (HoldsSignalReservation(signal14) && flag38)
						{
							signal9 = signal14;
							desiredSignalReservationsScratch.Add(signal14);
						}
						else
						{
							bool flag35 = SignalRegistry.IsEntrySignal(signal14);
							bool flag37 = true;
							if (signalBlockInfo5 != null)
							{
								flag37 = ((!flag35) ? (signalBlockInfo5.AreSwitchesAligned && signalBlockInfo5.IsClear) : (signalBlockInfo5.AreSwitchesAligned && !signalBlockInfo5.IsPlayerOccupied));
							}
							if (flag37 && flag38)
							{
								signal9 = signal14;
							}
						}
					}
				}
				if (signal5 != null && HoldsSignalReservation(signal5) && !isDestTerminalSig5)
				{
					Signals.Game.Signal signal7 = ((signal5.Parent != null) ? signal5.Parent : signal5);
					SignalBlockInfo signalBlockInfo4 = ((_upcomingSignalBlocks.Count > 0) ? _upcomingSignalBlocks[0] : null);
					SignalBlockInfo signalBlockInfo5 = ((_upcomingSignalBlocks.Count > 1) ? _upcomingSignalBlocks[1] : null);
					if ((signalBlockInfo4 == null || !signalBlockInfo4.IsPlayerOccupied) && (signalBlockInfo5 == null || !signalBlockInfo5.IsPlayerOccupied))
					{
						desiredSignalReservationsScratch.Add(signal7);
					}
				}
				if (signal9 != null)
				{
					desiredSignalReservationsScratch.Add(signal9);
				}
			}
			List<Signals.Game.Signal> sigsToReleaseScratch = _sigsToReleaseScratch;
			sigsToReleaseScratch.Clear();
			foreach (Signals.Game.Signal reservedDVSignal2 in _reservedDVSignals)
			{
				if (!desiredSignalReservationsScratch.Contains(reservedDVSignal2))
				{
					sigsToReleaseScratch.Add(reservedDVSignal2);
				}
			}
			if (sigsToReleaseScratch.Count > 0)
			{
				for (int l = 0; l < sigsToReleaseScratch.Count; l++)
				{
					SignalRegistry.ClearDVSignalReservation(sigsToReleaseScratch[l]);
					_reservedDVSignals.Remove(sigsToReleaseScratch[l]);
				}
			}
			// CRITICAL INVARIANT [AIE-17] [AIE-18]: Release ApproachingSignal, governing signal5, and yielded main signal reservations when holding
			if (flag33 || _playerYieldWaitTimer > 0f)
			{
				if (ApproachingSignal != null)
				{
					SignalRegistry.ClearDVSignalReservation(ApproachingSignal);
					_reservedDVSignals.Remove(ApproachingSignal);
				}
				if (signal5 != null && signal5 != ApproachingSignal)
				{
					SignalRegistry.ClearDVSignalReservation(signal5);
					_reservedDVSignals.Remove(signal5);
				}
				if (_yieldGoverningSignal != null && _yieldGoverningSignal != ApproachingSignal && _yieldGoverningSignal != signal5)
				{
					SignalRegistry.ClearDVSignalReservation(_yieldGoverningSignal);
					_reservedDVSignals.Remove(_yieldGoverningSignal);
				}
			}
			UpdateOriginYardClearedLatch();
			if (_playerYieldWaitTimer <= 0f && signal9 != null && _reservedDVSignals.Count == 0 && (SignalRegistry.IsMainSignal(signal9) || (!_hasClearedOriginYard && SignalRegistry.RequiresRouteReservation(signal9))) && !_reservedDVSignals.Contains(signal9) && SignalRegistry.TryReserveDVSignal(signal9))
			{
				DebouncedWakeAndForceUpdateSignal(signal9);
				_reservedDVSignals.Add(signal9);
			}
			List<RailTrack> tracksToReleaseScratch = _tracksToReleaseScratch;
			tracksToReleaseScratch.Clear();
			foreach (RailTrack reservedTrack in _reservedTracks)
			{
				if (!desiredReservationsScratch.Contains(reservedTrack) && !_activeCorridorTracks.Contains(reservedTrack))
				{
					tracksToReleaseScratch.Add(reservedTrack);
				}
			}
			if (tracksToReleaseScratch.Count <= 0)
			{
				return;
			}
			for (int n = 0; n < tracksToReleaseScratch.Count; n++)
			{
				if (RailGraph.Instance != null && RailGraph.Instance.IsInitialized)
				{
					RailGraph.Instance.ReleaseTrackReservation(tracksToReleaseScratch[n], this);
				}
				_reservedTracks.Remove(tracksToReleaseScratch[n]);
			}
		}

		private void ReleasePassedAndConflictingSwitches()
		{
			if (SwitchController.Instance == null)
			{
				return;
			}
			List<Junction> lockedJunctionsScratch = _lockedSwitchesScratch;
			SwitchController.Instance.GetLockedSwitchesFor(this, lockedJunctionsScratch);
			if (lockedJunctionsScratch.Count == 0)
			{
				return;
			}
			for (int i = 0; i < lockedJunctionsScratch.Count; i++)
			{
				Junction junction = lockedJunctionsScratch[i];
				TrainCar occupyingCar;
				if (junction == null || SwitchController.IsSwitchPhysicallyOccupied(junction, out occupyingCar, (_trainCar != null) ? _trainCar.trainset : null) || SwitchController.Instance.IsSwitchMonitoredForClearance(junction, this))
				{
					continue;
				}
				bool flag = false;
				float distAlongRoute = float.PositiveInfinity;
				if (_upcomingTracks != null && _upcomingTracks.Count > 1)
				{
					float accumRouteDist = 0f;
					RailTrack firstTrack = _upcomingTracks[0];
					if (firstTrack != null && firstTrack.curve != null)
					{
						if (_trainCar != null && _trainCar.FrontBogie != null && _trainCar.FrontBogie.track == firstTrack && _trainCar.FrontBogie.traveller != null)
						{
							double span0 = _trainCar.FrontBogie.traveller.Span;
							accumRouteDist = (TargetDirection >= 0f) ? Mathf.Max(0f, firstTrack.curve.length - (float)span0) : Mathf.Max(0f, (float)span0);
						}
						else
						{
							accumRouteDist = firstTrack.curve.length;
						}
					}
					int num = Math.Min(_upcomingTracks.Count, 64);
					for (int j = 1; j < num; j++)
					{
						Junction junction2;
						byte requiredBranch;
						if (SignalRegistry.TryGetSwitchBetweenTracks(_upcomingTracks[j - 1], _upcomingTracks[j], out junction2, out requiredBranch) && junction2 == junction)
						{
							flag = true;
							distAlongRoute = accumRouteDist;
							break;
						}
						RailTrack nextTrk = _upcomingTracks[j];
						if (nextTrk != null && nextTrk.curve != null)
						{
							accumRouteDist += nextTrk.curve.length;
						}
					}
				}
				if (!flag)
				{
					Vector3 trailingCarPosition = GetTrailingCarPosition();
					Vector3 rhs = junction.position - trailingCarPosition;
					Vector3 lhs = ((_trainCar != null) ? (_trainCar.transform.forward * ((TargetDirection >= 0f) ? 1f : (-1f))) : Vector3.zero);
					if (Vector3.Dot(lhs, rhs) < -10f)
					{
						SwitchController.Instance.ReleaseSwitch(junction, this);
					}
				}
				else
				{
					if (_isHoldingInMultiTrack && !float.IsInfinity(_corridorHoldDistance) && distAlongRoute >= _corridorHoldDistance)
					{
						SwitchController.Instance.ReleaseSwitch(junction, this);
						continue;
					}
					if (ShouldProtectSwitchLock(junction))
					{
						continue;
					}
					bool flag2 = SignalRegistry.IsSwitchReservedByPlayerSignal(junction);
					bool flag3 = SignalRegistry.IsSwitchOccupiedByPlayer(junction, (_trainCar != null) ? _trainCar.trainset : null);
					Trainset playerTrainset;
					Vector3 playerPosition;
					float playerSpeedKmh;
					bool flag4 = SignalRegistry.TryGetPlayerTrainInfo(out playerTrainset, out playerPosition, out playerSpeedKmh) && playerSpeedKmh >= 1f;
					bool flag5 = false;
					Signals.Game.Signal signal = ((ApproachingSignal != null) ? ApproachingSignal : GoverningSignal);
					if (signal == null && _upcomingSignalBlocks != null && _upcomingSignalBlocks.Count > 0)
					{
						signal = _upcomingSignalBlocks[0].ExitSignal;
					}
					if (signal != null && (DistanceToSignal < 2000f || DistanceToGoverningSignal < 2000f))
					{
						Signals.Game.Signal signal2 = ((signal.Parent != null) ? signal.Parent : signal);
						if (signal2 != null && signal2.IsOn && signal2.CurrentAspect != null)
						{
							flag5 = signal2.CurrentAspect.DisallowPassing;
						}
					}
					if ((CurrentSpeedKmh < 1.5f && (flag5 || State == EngineState.StationHold || State == EngineState.TerminusStop || _isHoldingForCorridor || _isHoldingInMultiTrack)) || flag2 || (flag3 && flag4))
					{
						_switchAlignCooldownUntil[junction] = Time.time + 5f;
						SwitchController.Instance.ReleaseSwitch(junction, this);
					}
				}
			}
		}

		private void ApproachDestination(float dt)
		{
			if (!IsStationDestination || CurrentPath == null || CurrentPath.Tracks == null || CurrentPath.Tracks.Count == 0)
			{
				return;
			}
			RailTrack railTrack = CurrentPath.Tracks[CurrentPath.Tracks.Count - 1];
			if (railTrack == null || (!TrafficScheduler.IsTrackOccupied(railTrack) && !RailGraph.Instance.IsTrackOccupied(railTrack, (_trainCar != null) ? _trainCar.trainset : null) && !SignalRegistry.IsTrackOccupiedByPlayer(railTrack, (_trainCar != null) ? _trainCar.trainset : null) && !_isApproachStaging))
			{
				return;
			}
			if (!_isApproachStaging && TargetSpeedKmh > 30f)
			{
				TargetSpeedKmh = 30f;
			}
			if (_isApproachStaging)
			{
				_approachStagingPollTimer -= dt;
				if (_approachStagingPollTimer > 0f)
				{
					_approachStagingToastCooldown -= dt;
					if (_approachStagingToastCooldown <= 0f)
					{
						_approachStagingToastCooldown = 30f;
						string locoId = LocoId;
						string arg = DestinationStationName ?? "Destination";
						if (WorkerManager.Instance != null)
						{
							WorkerManager.Instance.ShowToast(string.Format("[AI Traffic] Train {0} waiting outside {1}: all arrival tracks occupied.", locoId, arg), "[AI Traffic]", 8f);
						}
					}
					return;
				}
			}
			StationController stationController = null;
			if (!string.IsNullOrEmpty(DestinationStationName))
			{
				stationController = TrafficScheduler.FindStation(DestinationStationName);
			}
			if (stationController == null && StationController.allStations != null)
			{
				for (int i = 0; i < StationController.allStations.Count; i++)
				{
					StationController stationController2 = StationController.allStations[i];
					if (stationController2 != null && stationController2.AllStationTracks != null && stationController2.AllStationTracks.Contains(railTrack))
					{
						stationController = stationController2;
						break;
					}
				}
			}
			if (stationController == null || stationController.AllStationTracks == null || stationController.AllStationTracks.Count == 0)
			{
				return;
			}
			float num = ConsistLengthMeters + 25f;
			List<RailTrack> candidateTracksScratch = _candidateTracksScratch;
			candidateTracksScratch.Clear();
			if (stationController.transferInRailtracksGONames != null && stationController.transferInRailtracksGONames.Count > 0)
			{
				for (int j = 0; j < stationController.AllStationTracks.Count; j++)
				{
					RailTrack railTrack2 = stationController.AllStationTracks[j];
					if (railTrack2 != null && railTrack2.curve != null && stationController.transferInRailtracksGONames.Contains(railTrack2.name))
					{
						candidateTracksScratch.Add(railTrack2);
					}
				}
			}
			if (candidateTracksScratch.Count == 0 && stationController.storageRailtracksGONames != null)
			{
				for (int j = 0; j < stationController.AllStationTracks.Count; j++)
				{
					RailTrack railTrack2 = stationController.AllStationTracks[j];
					if (railTrack2 != null && railTrack2.curve != null && stationController.storageRailtracksGONames.Contains(railTrack2.name))
					{
						candidateTracksScratch.Add(railTrack2);
					}
				}
			}
			if (candidateTracksScratch.Count == 0)
			{
				candidateTracksScratch.AddRange(stationController.AllStationTracks);
			}
			RailTrack railTrack3 = CurrentTrack;
			if (railTrack3 == null && _trainCar != null)
			{
				if (_trainCar.FrontBogie != null && _trainCar.FrontBogie.track != null)
				{
					railTrack3 = _trainCar.FrontBogie.track;
				}
				else if (_trainCar.RearBogie != null && _trainCar.RearBogie.track != null)
				{
					railTrack3 = _trainCar.RearBogie.track;
				}
			}
			RailTrack railTrack4 = null;
			RailPath railPath = null;
			PathfinderOptions pathfinderOptions = new PathfinderOptions();
			pathfinderOptions.Requester = this;
			pathfinderOptions.RequesterTrainset = ((_trainCar != null) ? _trainCar.trainset : null);
			pathfinderOptions.PreferSpeedOverDistance = true;
			pathfinderOptions.AvoidOccupiedTracks = true;
			pathfinderOptions.StrictlyAvoidOccupied = true;
			pathfinderOptions.AvoidReservedTracks = true;
			pathfinderOptions.StrictlyAvoidReserved = false;
			pathfinderOptions.PreventPlayerOvertake = false;
			pathfinderOptions.MaxSearchDistance = 5000000f;
			PathfinderOptions options = pathfinderOptions;
			bool flag = TargetDirection >= 0f;
			if (_trainCar != null && _trainCar.FrontBogie != null && _trainCar.RearBogie != null && _trainCar.FrontBogie.traveller != null && _trainCar.RearBogie.traveller != null && _trainCar.FrontBogie.track == _trainCar.RearBogie.track)
			{
				flag = _trainCar.FrontBogie.traveller.Span >= _trainCar.RearBogie.traveller.Span;
			}
			for (int j = 0; j < candidateTracksScratch.Count; j++)
			{
				RailTrack railTrack5 = candidateTracksScratch[j];
				if (!(railTrack5 == null) && !(railTrack5.curve == null) && !(railTrack5.curve.length < num) && !TrafficScheduler.IsTrackOccupied(railTrack5) && !RailGraph.Instance.IsTrackOccupied(railTrack5, (_trainCar != null) ? _trainCar.trainset : null) && !SignalRegistry.IsTrackOccupiedByPlayer(railTrack5, (_trainCar != null) ? _trainCar.trainset : null) && railTrack3 != null)
				{
					string requestKey = BuildRerouteKey("DestSiding", railTrack3, railTrack, railTrack5, flag);
					RailPath path;
					if (!TryGetAsyncReroute(requestKey, railTrack3, railTrack5, flag, options, out path))
					{
						_reroutePending = true;
						return;
					}
					if (path != null && path.Tracks != null && path.Tracks.Count > 0)
					{
						railTrack4 = railTrack5;
						railPath = path;
						break;
					}
				}
			}
			_approachStagingPollTimer = 30f;
			if (railTrack4 != null && railPath != null)
			{
				CurrentPath = railPath;
				_upcomingTracks.Clear();
				int num2 = CurrentPath.Tracks.IndexOf(railTrack3);
				if (num2 >= 0)
				{
					CurrentPathTrackIndex = num2;
				}
				for (int j = CurrentPathTrackIndex; j < CurrentPath.Tracks.Count; j++)
				{
					_upcomingTracks.Add(CurrentPath.Tracks[j]);
				}
				OnDynamicPathAdopted(CurrentPath, CurrentPathTrackIndex);
				DestinationTrackName = railTrack4.name;
				_isApproachStaging = false;
				TargetSpeedKmh = 15f;
				if (Main.IsDebugLoggingEnabled)
				{
					Main.LogDebug(string.Format("[AITraffic] Train '{0}' repathed into unoccupied destination Yard Track '{1}' at '{2}'.", LocoId, railTrack4.name, (stationController.stationInfo != null) ? stationController.stationInfo.YardID : "Station"));
				}
			}
			else
			{
				_isApproachStaging = true;
				TargetSpeedKmh = 0f;
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_commandedTrainBrake = 1f;
				// CRITICAL INVARIANT [WRK-04]: ReleaseAllLocksFor
				SwitchController.Instance.ReleaseAllLocksFor(this);
				_approachStagingToastCooldown = 30f;
				string locoId2 = LocoId;
				string arg2 = DestinationStationName ?? ((stationController.stationInfo != null) ? stationController.stationInfo.YardID : "Station");
				string message = string.Format("[AI Traffic] Train {0} waiting outside {1}: all arrival tracks occupied.", locoId2, arg2);
				if (WorkerManager.Instance != null)
				{
					WorkerManager.Instance.ShowToast(message, "[AI Traffic]", 8f);
				}
			}
		}

		// CRITICAL INVARIANT [AIE-15]: Head-On vs Same-Direction Obstacle Discrimination & Worker Reroute Prohibition
		private void ClassifyUpcomingObstacle(TrainCar obstCar, Vector3 ourDirAtObst, out bool isComingHeadOn, out bool isSameDirectionTraffic)
		{
			isComingHeadOn = false;
			isSameDirectionTraffic = false;
			if (obstCar == null)
			{
				return;
			}
			if (ourDirAtObst.sqrMagnitude < 0.001f && _trainCar != null)
			{
				float num = ((Mathf.Abs(_desiredReverser) > 0.01f) ? Mathf.Sign(_desiredReverser) : ((_ambientLockedReverser < 0f) ? (-1f) : 1f));
				ourDirAtObst = _trainCar.transform.forward * num;
			}
			if (ourDirAtObst.sqrMagnitude < 0.001f)
			{
				return;
			}
			Vector3 normalized = ourDirAtObst.normalized;
			Vector3 vector = ((obstCar.rb != null) ? obstCar.rb.velocity : (obstCar.transform.forward * obstCar.GetForwardSpeed()));
			float magnitude = vector.magnitude;
			if (magnitude >= 0.4f)
			{
				float num2 = Vector3.Dot(normalized, vector.normalized);
				if (num2 < -0.2f)
				{
					isComingHeadOn = true;
					return;
				}
				if (num2 > 0.2f)
				{
					isSameDirectionTraffic = true;
					return;
				}
			}
			if (!(TrafficManager.Instance != null) || TrafficManager.Instance.ActiveEngineers == null)
			{
				return;
			}
			bool matchedActiveAI = false;
			List<AIEngineer> activeEngineers = TrafficManager.Instance.ActiveEngineers;
			for (int i = 0; i < activeEngineers.Count; i++)
			{
				AIEngineer aIEngineer = activeEngineers[i];
				if (aIEngineer == null || aIEngineer == this || aIEngineer._trainCar == null || (!(aIEngineer._trainCar == obstCar) && (aIEngineer._trainCar.trainset == null || obstCar.trainset != aIEngineer._trainCar.trainset) && (aIEngineer._registeredConsistCars == null || !aIEngineer._registeredConsistCars.Contains(obstCar))))
				{
					continue;
				}
				matchedActiveAI = true;
				if (aIEngineer.IsPermanentlyStalled ||
				    aIEngineer.IsEmergencyStopped ||
				    aIEngineer.HasArrivedAtDestination ||
				    aIEngineer.State == EngineState.TerminusStop ||
				    aIEngineer.State == EngineState.StationHold)
				{
					// Permanently stalled or terminus/station-holding AI is treated as a stationary obstacle for bypass rather than moving traffic.
					break;
				}
				if (aIEngineer._trainCar != obstCar)
				{
					Vector3 vector2 = aIEngineer._trainCar.transform.position - obstCar.transform.position;
					if (vector2.sqrMagnitude > 1f)
					{
						float num3 = Vector3.Dot(normalized, vector2.normalized);
						if (num3 > 0.15f)
						{
							isSameDirectionTraffic = true;
							break;
						}
						if (num3 < -0.15f)
						{
							isComingHeadOn = true;
							break;
						}
					}
				}
				float num4 = ((Mathf.Abs(aIEngineer._desiredReverser) > 0.01f) ? Mathf.Sign(aIEngineer._desiredReverser) : ((aIEngineer._ambientLockedReverser < 0f) ? (-1f) : 1f));
				float num5 = Vector3.Dot(normalized, (aIEngineer._trainCar.transform.forward * num4).normalized);
				if (num5 > 0.2f)
				{
					isSameDirectionTraffic = true;
					break;
				}
				if (num5 < -0.2f)
				{
					isComingHeadOn = true;
					break;
				}
			}

			// A stopped player trainset actively waiting at a governing red signal in our travel direction is queued behind rather than detoured around wrong-way.
			// Stopped player trains NOT at a red signal and uncrewed parked cars remain stationary obstacles (isSameDirectionTraffic == false).
			if (!matchedActiveAI && !isComingHeadOn && obstCar.trainset != null && !AITraffic.Compat.ModCompatManager.IsAITrain(obstCar.trainset))
			{
				bool matchesDir;
				Vector3 redDir;
				if (SignalRegistry.IsPlayerTrainWaitingAtRedSignal(obstCar.trainset, 250f, normalized, out matchesDir, out redDir) && matchesDir)
				{
					isSameDirectionTraffic = true;
				}
			}
		}

		// CRITICAL INVARIANT [AIE-15]: TryGetUpcomingDivergingSwitchDistance
		private bool TryGetUpcomingDivergingSwitchDistance(RailTrack curTrack, double curSpan, RailTrack blockedTrack, out float switchDistance)
		{
			switchDistance = float.PositiveInfinity;
			if (curTrack == null || blockedTrack == null || CurrentPath == null || CurrentPath.Tracks == null || CurrentPath.Tracks.Count <= 1)
			{
				return false;
			}
			int num = Mathf.Max(0, CurrentPathTrackIndex - 1);
			int num2 = ((num < CurrentPath.Tracks.Count) ? CurrentPath.Tracks.IndexOf(curTrack, num) : (-1));
			if (num2 < 0)
			{
				num2 = CurrentPath.Tracks.IndexOf(curTrack);
			}
			if (num2 < 0)
			{
				return false;
			}
			int num3 = CurrentPath.Tracks.IndexOf(blockedTrack, num2);
			if (num3 <= num2)
			{
				return false;
			}
			double num4 = ((curTrack.curve != null) ? ((double)curTrack.curve.length) : 100.0);
			float num5 = ((TargetDirection >= 0f) ? Mathf.Max(0f, (float)(num4 - curSpan)) : Mathf.Max(0f, (float)curSpan));
			for (int i = num2; i < num3; i++)
			{
				RailTrack railTrack = CurrentPath.Tracks[i];
				RailTrack railTrack2 = CurrentPath.Tracks[i + 1];
				if (railTrack == null || railTrack2 == null)
				{
					break;
				}
				if (i > num2)
				{
					num5 += ((railTrack.curve != null) ? railTrack.curve.length : 100f);
				}
				if ((num5 < 15f && CurrentSpeedKmh >= 1.5f) || num5 < 7.5f)
				{
					continue;
				}
				Junction junction;
				byte requiredBranch;
				if (SignalRegistry.TryGetSwitchBetweenTracks(railTrack, railTrack2, out junction, out requiredBranch) && junction != null && junction.inBranch != null && junction.inBranch.track == railTrack && junction.outBranches != null && junction.outBranches.Count > 1)
				{
					bool flag = false;
					for (int j = 0; j < junction.outBranches.Count; j++)
					{
						Junction.Branch branch = junction.outBranches[j];
						if (branch != null && !(branch.track == null) && !(branch.track == railTrack2) && (RailGraph.Instance == null || !RailGraph.Instance.IsTrackOccupied(branch.track, null, (_trainCar != null) ? _trainCar.trainset : null)))
						{
							flag = true;
							break;
						}
					}
					if (flag)
					{
						switchDistance = num5;
						return true;
					}
				}
				if (num5 > 1500f)
				{
					break;
				}
			}
			return false;
		}

		private static string BuildRerouteKey(string kind, RailTrack startTrack, RailTrack excludedTrack, RailTrack destTrack, bool forward)
		{
			return kind + "|" + ((startTrack != null) ? startTrack.GetInstanceID().ToString() : "0") + "|" + ((excludedTrack != null) ? excludedTrack.GetInstanceID().ToString() : "0") + "|" + ((destTrack != null) ? destTrack.GetInstanceID().ToString() : "0") + "|" + (forward ? "F" : "R");
		}

		// CRITICAL INVARIANT [AIE-16]: Background Reroute Requests for Stationary Triggers
		private bool TryGetAsyncReroute(string requestKey, RailTrack startTrack, RailTrack destTrack, bool startForward, PathfinderOptions options, out RailPath path)
		{
			path = null;
			float value;
			if (_consumedRerouteKeys.TryGetValue(requestKey, out value))
			{
				if (Time.time - value < 10f)
				{
					return true;
				}
				_consumedRerouteKeys.Remove(requestKey);
			}
			if (_rerouteTask != null)
			{
				if (!_rerouteTask.IsCompleted)
				{
					return false;
				}
				if (_rerouteTaskKey == requestKey)
				{
					if (_rerouteTask.Status == TaskStatus.RanToCompletion)
					{
						path = _rerouteTask.Result;
					}
					else if (Main.IsDebugLoggingEnabled)
					{
						Main.LogDebug(string.Format("[AIEngineer] Async reroute '{0}' ended with status {1}.", requestKey, _rerouteTask.Status));
					}
					_rerouteTask = null;
					_rerouteTaskKey = null;
					MarkRerouteKeyConsumed(requestKey);
					return true;
				}
				_rerouteTask = null;
				_rerouteTaskKey = null;
			}
			_rerouteTask = Pathfinder.FindPathAsync(startTrack, destTrack, startForward, options);
			_rerouteTaskKey = requestKey;
			return false;
		}

		private void MarkRerouteKeyConsumed(string requestKey)
		{
			if (_consumedRerouteKeys.Count >= 64)
			{
				List<string> list = new List<string>();
				foreach (KeyValuePair<string, float> consumedRerouteKey in _consumedRerouteKeys)
				{
					if (Time.time - consumedRerouteKey.Value >= 10f)
					{
						list.Add(consumedRerouteKey.Key);
					}
				}
				for (int i = 0; i < list.Count; i++)
				{
					_consumedRerouteKeys.Remove(list[i]);
				}
			}
			_consumedRerouteKeys[requestKey] = Time.time;
		}

		private bool TryDynamicObstacleReroute(RailTrack curTrack, RailTrack blockedTrack)
		{
			if (IsWorkerDriven) return false;
			if (curTrack == null || blockedTrack == null || CurrentPath == null || CurrentPath.Tracks == null || CurrentPath.Tracks.Count <= 1)
			{
				return false;
			}
			if (_trainCar == null)
			{
				return false;
			}
			RailTrack railTrack = CurrentPath.Tracks[CurrentPath.Tracks.Count - 1];
			if (railTrack == null)
			{
				return false;
			}
			if (blockedTrack == railTrack)
			{
				ApproachDestination(0f);
				return !_isApproachStaging;
			}
			int num = Mathf.Max(0, CurrentPathTrackIndex);
			int num2 = ((num < CurrentPath.Tracks.Count) ? CurrentPath.Tracks.IndexOf(blockedTrack, num) : (-1));
			if (num2 <= CurrentPathTrackIndex)
			{
				return false;
			}
			PathfinderOptions pathfinderOptions = new PathfinderOptions();
			pathfinderOptions.Requester = this;
			pathfinderOptions.RequesterTrainset = _trainCar.trainset;
			pathfinderOptions.PreferSpeedOverDistance = true;
			pathfinderOptions.AvoidOccupiedTracks = true;
			pathfinderOptions.StrictlyAvoidOccupied = true;
			pathfinderOptions.AvoidReservedTracks = true;
			pathfinderOptions.StrictlyAvoidReserved = false;
			pathfinderOptions.PreventPlayerOvertake = false;
			pathfinderOptions.MaxSearchDistance = 5000000f;
			pathfinderOptions.ExcludedTracks = new HashSet<RailTrack> { blockedTrack };
			PathfinderOptions options = pathfinderOptions;
			bool flag = TargetDirection >= 0f;
			if (_trainCar != null && _trainCar.FrontBogie != null && _trainCar.RearBogie != null && _trainCar.FrontBogie.traveller != null && _trainCar.RearBogie.traveller != null && _trainCar.FrontBogie.track == _trainCar.RearBogie.track)
			{
				flag = _trainCar.FrontBogie.traveller.Span >= _trainCar.RearBogie.traveller.Span;
				if (_ambientLockedReverser < 0f)
				{
					flag = !flag;
				}
			}
			RailPath path;
			if (!TryGetAsyncReroute(BuildRerouteKey("OBS", curTrack, blockedTrack, railTrack, flag), curTrack, railTrack, flag, options, out path))
			{
				_reroutePending = true;
				return false;
			}
			if (path == null || !path.IsValid || path.Tracks == null || path.Tracks.Count < 2)
			{
				return false;
			}
			if (path.Tracks.Contains(blockedTrack))
			{
				return false;
			}
			bool flag2 = false;
			int num3 = ((CurrentPathTrackIndex >= 0 && CurrentPathTrackIndex < CurrentPath.Tracks.Count && CurrentPath.Tracks[CurrentPathTrackIndex] == curTrack) ? CurrentPathTrackIndex : CurrentPath.Tracks.IndexOf(curTrack));
			if (num3 > 0)
			{
				RailTrack railTrack2 = CurrentPath.Tracks[num3 - 1];
				RailTrack railTrack3 = path.Tracks[1];
				if (railTrack2 != null && curTrack.curve != null && railTrack3 != null)
				{
					RailEdge edge = RailGraph.Instance.GetEdge(railTrack2);
					RailEdge edge2 = RailGraph.Instance.GetEdge(curTrack);
					RailEdge edge3 = RailGraph.Instance.GetEdge(railTrack3);
					if (edge != null && edge2 != null && edge3 != null)
					{
						RailNode connectingNode = RailGraph.Instance.GetConnectingNode(edge, edge2);
						RailNode connectingNode2 = RailGraph.Instance.GetConnectingNode(edge2, edge3);
						if (connectingNode != null && connectingNode2 != null)
						{
							if (connectingNode == connectingNode2)
							{
								flag2 = true;
							}
							else
							{
								Vector3 incomingVector = RailGraph.GetIncomingVector(connectingNode, edge);
								Vector3 departingVector = RailGraph.GetDepartingVector(connectingNode, edge2);
								if (Vector3.Dot(incomingVector, departingVector) < -0.3f)
								{
									flag2 = true;
								}
							}
						}
					}
				}
			}
			if (!flag2)
			{
				for (int i = 0; i < path.Tracks.Count - 1; i++)
				{
					RailTrack railTrack4 = path.Tracks[i];
					RailTrack railTrack5 = path.Tracks[i + 1];
					if (!(railTrack4 != null) || !(railTrack4.curve != null) || !(railTrack5 != null) || !(railTrack5.curve != null))
					{
						continue;
					}
					RailEdge edge4 = RailGraph.Instance.GetEdge(railTrack4);
					RailEdge edge5 = RailGraph.Instance.GetEdge(railTrack5);
					if (edge4 == null || edge5 == null)
					{
						continue;
					}
					RailNode connectingNode3 = RailGraph.Instance.GetConnectingNode(edge4, edge5);
					if (connectingNode3 != null)
					{
						Vector3 incomingVector = RailGraph.GetIncomingVector(connectingNode3, edge4);
						Vector3 departingVector = RailGraph.GetDepartingVector(connectingNode3, edge5);
						if (Vector3.Dot(incomingVector, departingVector) < -0.3f)
						{
							flag2 = true;
							break;
						}
					}
				}
			}
			if (flag2)
			{
				return false;
			}
			CurrentPath = path;
			CurrentPathTrackIndex = 0;
			_upcomingTracks.Clear();
			for (int j = 0; j < CurrentPath.Tracks.Count; j++)
			{
				_upcomingTracks.Add(CurrentPath.Tracks[j]);
			}
			OnDynamicPathAdopted(CurrentPath, 0);
			_obstacleTrack = null;
			DistanceToObstacle = float.PositiveInfinity;
			_obstacleWaitTimer = 0f;
			_hasPendingDivergingSwitchHold = false;
			_pendingDivergingSwitchDistance = float.PositiveInfinity;
			if (Main.ModEntry != null && Main.ModEntry.Logger != null)
			{
				Main.ModEntry.Logger.Log(string.Format("[AITraffic] Dynamic Detour: Route ahead was blocked by cars on '{0}'. Successfully re-routed via alternative clear path ({1} tracks) to destination '{2}'.", blockedTrack.name, CurrentPath.Tracks.Count, DestinationStationName ?? railTrack.name));
			}
			return true;
		}

		private bool TryDynamicRedSignalReroute(RailTrack curTrack)
		{
			if (IsWorkerDriven) return false;
			if (curTrack == null || CurrentPath == null || CurrentPath.Tracks == null || CurrentPath.Tracks.Count <= 1)
			{
				return false;
			}
			int currentPathTrackIndex = CurrentPathTrackIndex;
			for (int i = currentPathTrackIndex; i < CurrentPath.Tracks.Count - 1 && i < currentPathTrackIndex + 6; i++)
			{
				RailTrack railTrack = CurrentPath.Tracks[i];
				RailTrack railTrack2 = CurrentPath.Tracks[i + 1];
				Junction junction;
				byte requiredBranch;
				if (railTrack == null || railTrack2 == null || !SignalRegistry.TryGetSwitchBetweenTracks(railTrack, railTrack2, out junction, out requiredBranch) || !(junction != null) || junction.outBranches == null || junction.outBranches.Count <= 1)
				{
					continue;
				}
				for (int j = 0; j < junction.outBranches.Count; j++)
				{
					Junction.Branch branch = junction.outBranches[j];
					if (branch == null || branch.track == null || branch.track == railTrack2)
					{
						continue;
					}
					RailEdge railEdge = ((RailGraph.Instance != null) ? RailGraph.Instance.GetEdge(branch.track) : null);
					string text = branch.track.name ?? "";
					bool flag = (railEdge != null && railEdge.IsYardTrack) || text.StartsWith("[Y]", StringComparison.OrdinalIgnoreCase) || text.StartsWith("[L]", StringComparison.OrdinalIgnoreCase) || text.StartsWith("[C]", StringComparison.OrdinalIgnoreCase) || text.IndexOf("-S]", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("-L]", StringComparison.OrdinalIgnoreCase) >= 0;
					bool flag2 = (railEdge != null && railEdge.IsDoubleTrackMainline) || text.IndexOf("doubletrack", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("DT-", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("[#]", StringComparison.OrdinalIgnoreCase) >= 0;
					if ((flag && !flag2) || (RailGraph.Instance != null && RailGraph.Instance.IsTrackOccupied(branch.track, null, (_trainCar != null) ? _trainCar.trainset : null)))
					{
						continue;
					}
					bool flag3 = TryDynamicObstacleReroute(curTrack, railTrack2);
					if (!flag3 && _reroutePending)
					{
						return false;
					}
					if (flag3)
					{
						if (Main.ModEntry != null && Main.ModEntry.Logger != null)
						{
							Main.ModEntry.Logger.Log(string.Format("[AITraffic] Dynamic Red Signal Detour: Train '{0}' stopped at Hp 0 signal before switch '{1}'. Successfully rerouted via clear alternative branch to destination.", LocoId, junction.name));
						}
						return true;
					}
				}
			}
			return false;
		}

		private bool TryDynamicShuntingDetour(RailTrack curTrack)
		{
			if (curTrack == null || CurrentPath == null || CurrentPath.Tracks == null || CurrentPath.Tracks.Count <= 1)
			{
				return false;
			}
			if (_trainCar == null)
			{
				return false;
			}
			RailTrack railTrack = CurrentPath.Tracks[CurrentPath.Tracks.Count - 1];
			if (railTrack == null)
			{
				return false;
			}
			int currentPathTrackIndex = CurrentPathTrackIndex;
			int num = Mathf.Min(CurrentPath.Tracks.Count - 1, currentPathTrackIndex + 6);
			for (int i = currentPathTrackIndex; i < num; i++)
			{
				RailTrack railTrack2 = CurrentPath.Tracks[i];
				RailTrack railTrack3 = CurrentPath.Tracks[i + 1];
				Junction junction;
				byte requiredBranch;
				if (railTrack2 == null || railTrack3 == null || !SignalRegistry.TryGetSwitchBetweenTracks(railTrack2, railTrack3, out junction, out requiredBranch) || junction == null || junction.outBranches == null || junction.outBranches.Count <= 1)
				{
					continue;
				}
				PathfinderOptions pathfinderOptions = new PathfinderOptions();
				pathfinderOptions.Requester = this;
				pathfinderOptions.RequesterTrainset = _trainCar.trainset;
				pathfinderOptions.PreferSpeedOverDistance = true;
				pathfinderOptions.AvoidOccupiedTracks = true;
				pathfinderOptions.StrictlyAvoidOccupied = true;
				pathfinderOptions.AvoidReservedTracks = true;
				pathfinderOptions.StrictlyAvoidReserved = false;
				pathfinderOptions.PreventPlayerOvertake = false;
				pathfinderOptions.AllowShuntingDetour = true;
				pathfinderOptions.MaxSearchDistance = 5000000f;
				pathfinderOptions.ExcludedTracks = new HashSet<RailTrack> { railTrack3 };
				PathfinderOptions options = pathfinderOptions;
				bool flag = TargetDirection >= 0f;
				if (_trainCar.FrontBogie != null && _trainCar.RearBogie != null && _trainCar.FrontBogie.traveller != null && _trainCar.RearBogie.traveller != null && _trainCar.FrontBogie.track == _trainCar.RearBogie.track)
				{
					flag = _trainCar.FrontBogie.traveller.Span >= _trainCar.RearBogie.traveller.Span;
				}
				RailPath path;
				if (!TryGetAsyncReroute(BuildRerouteKey("SHU", curTrack, railTrack3, railTrack, flag), curTrack, railTrack, flag, options, out path))
				{
					_reroutePending = true;
					return false;
				}
				if (path == null || !path.IsValid || path.Tracks == null || path.Tracks.Count < 2 || path.Tracks.Contains(railTrack3))
				{
					continue;
				}
				bool flag2 = false;
				for (int j = 0; j < path.Tracks.Count; j++)
				{
					if (Pathfinder.IsStorageOrShuntingTrack(path.Tracks[j]))
					{
						flag2 = true;
						break;
					}
				}
				if (!flag2)
				{
					continue;
				}
				List<RailTrack> list = new List<RailTrack>();
				for (int k = 0; k <= currentPathTrackIndex; k++)
				{
					list.Add(CurrentPath.Tracks[k]);
				}
				for (int k = 1; k < path.Tracks.Count; k++)
				{
					RailTrack item = path.Tracks[k];
					if (!list.Contains(item))
					{
						list.Add(item);
					}
				}
				Pathfinder pathfinder = new Pathfinder(RailGraph.Instance);
				RailPath railPath = pathfinder.BuildPathFromTracks(list);
				if (railPath == null || !railPath.IsValid)
				{
					continue;
				}
				bool flag3 = false;
				for (int l = 0; l < railPath.Tracks.Count - 1; l++)
				{
					RailTrack railTrack4 = railPath.Tracks[l];
					RailTrack railTrack5 = railPath.Tracks[l + 1];
					if (!(railTrack4 != null) || !(railTrack4.curve != null) || !(railTrack5 != null) || !(railTrack5.curve != null))
					{
						continue;
					}
					RailEdge edge = RailGraph.Instance.GetEdge(railTrack4);
					RailEdge edge2 = RailGraph.Instance.GetEdge(railTrack5);
					if (edge == null || edge2 == null)
					{
						continue;
					}
					RailNode connectingNode = RailGraph.Instance.GetConnectingNode(edge, edge2);
					if (connectingNode != null)
					{
						Vector3 incomingVector = RailGraph.GetIncomingVector(connectingNode, edge);
						Vector3 departingVector = RailGraph.GetDepartingVector(connectingNode, edge2);
						if (Vector3.Dot(incomingVector, departingVector) < -0.3f)
						{
							flag3 = true;
							break;
						}
					}
				}
				if (flag3)
				{
					continue;
				}
				double currentSpan = 0.0;
				if (_trainCar.FrontBogie != null && _trainCar.FrontBogie.traveller != null)
				{
					currentSpan = _trainCar.FrontBogie.traveller.Span;
				}
				else if (_trainCar.RearBogie != null && _trainCar.RearBogie.traveller != null)
				{
					currentSpan = _trainCar.RearBogie.traveller.Span;
				}
				List<RailTrack> list2 = new List<RailTrack>();
				int num2 = railPath.Tracks.IndexOf(curTrack);
				if (num2 < 0)
				{
					num2 = 0;
				}
				for (int j = num2; j < railPath.Tracks.Count; j++)
				{
					list2.Add(railPath.Tracks[j]);
				}
				List<SignalRegistry.UpcomingSignal> list3 = new List<SignalRegistry.UpcomingSignal>();
				SignalRegistry.TryFindUpcomingSignals(curTrack, currentSpan, TargetDirection, list2, list3);
				Signals.Game.Signal approachingSignal = ApproachingSignal;
				Signals.Game.Signal signal = null;
				float num3 = float.PositiveInfinity;
				for (int m = 0; m < list3.Count; m++)
				{
					Signals.Game.Signal signal2 = list3[m].Signal;
					if (signal2 != null)
					{
						Signals.Game.Signal signal3 = ((signal2.Parent != null) ? signal2.Parent : signal2);
						Signals.Game.Signal signal4 = ((approachingSignal != null && approachingSignal.Parent != null) ? approachingSignal.Parent : approachingSignal);
						if (signal3 != signal4 && list3[m].Distance > 10f && SignalRegistry.IsLineSpeedAuthorizingSignal(signal2))
						{
							signal = signal2;
							num3 = list3[m].Distance;
							break;
						}
					}
				}
				bool flag4 = true;
				float num4 = 0f;
				for (int j = 0; j < list2.Count; j++)
				{
					RailTrack item = list2[j];
					if (!(item == null) && !(item == curTrack))
					{
						if (RailGraph.Instance.IsTrackOccupied(item, null, _trainCar.trainset) || SignalRegistry.IsTrackOccupiedByPlayer(item, _trainCar.trainset))
						{
							flag4 = false;
							break;
						}
						if (item.curve != null)
						{
							num4 += item.curve.length;
						}
						if (signal != null && num4 >= num3 + 10f)
						{
							break;
						}
					}
				}
				if (flag4)
				{
					CurrentPath = railPath;
					CurrentPathTrackIndex = num2;
					_upcomingTracks.Clear();
					for (int j = CurrentPathTrackIndex; j < CurrentPath.Tracks.Count; j++)
					{
						_upcomingTracks.Add(CurrentPath.Tracks[j]);
					}
					OnDynamicPathAdopted(CurrentPath, CurrentPathTrackIndex);
					_obstacleTrack = null;
					DistanceToObstacle = float.PositiveInfinity;
					_stoppedAtRedTimer = 0f;
					_isOnSightShuntingMode = true;
					_isSelfBlockedShunting = false;
					_shuntingBypassedSignal = approachingSignal;
					SetShuntingTarget(signal);
					if (Main.ModEntry != null && Main.ModEntry.Logger != null)
					{
						Main.ModEntry.Logger.Log(string.Format("[AITraffic] Shunting Detour Adopted: Train '{0}' bypassing red signal '{1}' via yard shunting detour ({2} tracks). Next governing signal: '{3}'. Speed capped to 15 km/h.", LocoId, SignalRegistry.GetSignalName(approachingSignal), railPath.Tracks.Count, (signal != null) ? SignalRegistry.GetSignalName(signal) : "None (Destination Yard Track)"));
					}
					return true;
				}
			}
			return false;
		}

		public void StartInOnSightShuntingMode(Signals.Game.Signal nextGoverningSignal = null)
		{
			_isOnSightShuntingMode = true;
			_isSelfBlockedShunting = false;
			_shuntingBypassedSignal = null;
			SetShuntingTarget(nextGoverningSignal);
			if (Main.ModEntry != null && Main.ModEntry.Logger != null)
			{
				Main.ModEntry.Logger.Log(string.Format("[AITraffic] Train '{0}' starting in On-Sight Shunting Mode on Yard Track. Speed capped to 15 km/h until governing main signal clear.", LocoId));
			}
		}

		public bool IsSignalBlockedOnlyBySelf(Signals.Game.Signal signal)
		{
			if (signal == null)
			{
				return false;
			}
			Trainset playerTrainset;
			Vector3 playerPosition;
			float playerSpeedKmh;
			if (SignalRegistry.TryGetPlayerTrainInfo(out playerTrainset, out playerPosition, out playerSpeedKmh))
			{
				bool flag = _trainCar != null && (PlayerManager.Car == _trainCar || (playerTrainset != null && playerTrainset == _trainCar.trainset));
				bool flag2 = Main.Settings != null && Main.Settings.RideAlongMode;
				if (!flag && !flag2 && Vector3.Distance(SignalRegistry.GetSignalPosition(signal), playerPosition) < 150f)
				{
					return false;
				}
			}
			SignalBlockInfo signalBlockInfo = null;
			if (_upcomingSignalBlocks != null && _upcomingSignalBlocks.Count > 0)
			{
				for (int i = 0; i < _upcomingSignalBlocks.Count; i++)
				{
					SignalBlockInfo signalBlockInfo2 = _upcomingSignalBlocks[i];
					if (signalBlockInfo2 != null && signalBlockInfo2.EntrySignal == signal)
					{
						signalBlockInfo = signalBlockInfo2;
						break;
					}
				}
				if (signalBlockInfo == null && _upcomingSignalBlocks.Count > 1 && _upcomingSignalBlocks[0].ExitSignal == signal)
				{
					signalBlockInfo = _upcomingSignalBlocks[1];
				}
			}
			HashSet<RailTrack> hashSet = new HashSet<RailTrack>();
			bool flag3 = false;
			Signals.Game.Signal signal2 = ((signal.Parent != null) ? signal.Parent : signal);
			RailTrack track;
			double span;
			SignalRegistry.TryGetSignalPlacement(signal2, out track, out span);
			TrackBlock trackBlock = signal2.Block ?? signal.Block;
			if (trackBlock != null)
			{
				if (trackBlock.IsSelfLoop)
				{
					flag3 = true;
				}
				if (trackBlock.Tracks != null)
				{
					for (int j = 0; j < trackBlock.Tracks.Length; j++)
					{
						RailTrack track2 = trackBlock.Tracks[j].Track;
						if (track2 != null)
						{
							hashSet.Add(track2);
						}
					}
				}
				if (trackBlock.ExtraTracks != null)
				{
					for (int j = 0; j < trackBlock.ExtraTracks.Length; j++)
					{
						RailTrack track2 = trackBlock.ExtraTracks[j];
						if (track2 != null)
						{
							hashSet.Add(track2);
						}
					}
				}
			}
			bool flag4 = flag3;
			if (!flag4 && _upcomingTracks != null && _upcomingTracks.Count > 1)
			{
				HashSet<RailTrack> hashSet2 = new HashSet<RailTrack>();
				for (int j = 0; j < _upcomingTracks.Count; j++)
				{
					RailTrack track2 = _upcomingTracks[j];
					if (!(track2 == null) && !hashSet2.Add(track2))
					{
						flag4 = true;
						break;
					}
				}
			}
			if (!flag4)
			{
				return false;
			}
			if (signalBlockInfo != null && signalBlockInfo.Tracks != null && signalBlockInfo.Tracks.Count > 0)
			{
				if (!signalBlockInfo.AreSwitchesAligned)
				{
					return false;
				}
				if (signalBlockInfo.IsPlayerOccupied)
				{
					return false;
				}
				for (int k = 0; k < signalBlockInfo.Tracks.Count; k++)
				{
					RailTrack railTrack = signalBlockInfo.Tracks[k];
					if (railTrack != null)
					{
						hashSet.Add(railTrack);
					}
				}
			}
			else if (hashSet.Count == 0)
			{
				float num = 0f;
				for (int k = 0; k < _upcomingTracks.Count; k++)
				{
					RailTrack railTrack = _upcomingTracks[k];
					if (!(railTrack == null))
					{
						hashSet.Add(railTrack);
						if (railTrack.curve != null)
						{
							num += railTrack.curve.length;
						}
						if (num > 500f)
						{
							break;
						}
					}
				}
			}
			if (hashSet.Count == 0)
			{
				return false;
			}
			Trainset trainset = ((_trainCar != null) ? _trainCar.trainset : null);
			bool flag5 = false;
			foreach (RailTrack item in hashSet)
			{
				if (item == null)
				{
					continue;
				}
				if (SignalRegistry.IsTrackOccupiedByPlayer(item, trainset))
				{
					return false;
				}
				HashSet<Bogie> hashSet3 = item.BogiesOnTrack();
				if (hashSet3 != null && hashSet3.Count > 0)
				{
					foreach (Bogie item2 in hashSet3)
					{
						if (!(item2 == null) && !(item2.Car == null))
						{
							if ((trainset == null || (item2.Car.trainset != trainset && (trainset.cars == null || !trainset.cars.Contains(item2.Car)))) && (_registeredConsistCars == null || !_registeredConsistCars.Contains(item2.Car)))
							{
								return false;
							}
							if (item != CurrentTrack && item != track)
							{
								flag5 = true;
							}
						}
					}
				}
				Signals.Game.Signal by;
				if (TrackReserver.IsTrackReserved(item, out by) && by != null)
				{
					Signals.Game.Signal signal3 = ((by.Parent != null) ? by.Parent : by);
					Signals.Game.Signal signal4 = ((signal.Parent != null) ? signal.Parent : signal);
					if (signal3 != signal4)
					{
						return false;
					}
				}
			}
			return (flag5 || flag3) && flag4;
		}

		public bool CanEnterLoopOnSight(Signals.Game.Signal signal)
		{
			if (signal == null)
			{
				return false;
			}
			Trainset playerTrainset;
			Vector3 playerPosition;
			float playerSpeedKmh;
			if (SignalRegistry.TryGetPlayerTrainInfo(out playerTrainset, out playerPosition, out playerSpeedKmh))
			{
				bool flag = _trainCar != null && (PlayerManager.Car == _trainCar || (playerTrainset != null && playerTrainset == _trainCar.trainset));
				bool flag2 = Main.Settings != null && Main.Settings.RideAlongMode;
				if (!flag && !flag2 && Vector3.Distance(SignalRegistry.GetSignalPosition(signal), playerPosition) < 150f)
				{
					return false;
				}
			}
			bool flag3 = false;
			if (_upcomingTracks != null && _upcomingTracks.Count > 1)
			{
				HashSet<RailTrack> hashSet = new HashSet<RailTrack>();
				for (int i = 0; i < _upcomingTracks.Count; i++)
				{
					RailTrack railTrack = _upcomingTracks[i];
					if (!(railTrack == null) && !hashSet.Add(railTrack))
					{
						flag3 = true;
						break;
					}
				}
			}
			Signals.Game.Signal signal2 = ((signal.Parent != null) ? signal.Parent : signal);
			TrackBlock trackBlock = signal2.Block ?? signal.Block;
			if (trackBlock != null && trackBlock.IsSelfLoop)
			{
				flag3 = true;
			}
			if (!flag3)
			{
				return false;
			}
			Trainset trainset = ((_trainCar != null) ? _trainCar.trainset : null);
			float num = 0f;
			if (_upcomingTracks != null)
			{
				for (int i = 0; i < _upcomingTracks.Count; i++)
				{
					RailTrack railTrack2 = _upcomingTracks[i];
					if (railTrack2 == null)
					{
						continue;
					}
					if (SignalRegistry.IsTrackOccupiedByPlayer(railTrack2, trainset))
					{
						return false;
					}
					HashSet<Bogie> hashSet2 = railTrack2.BogiesOnTrack();
					if (hashSet2 != null && hashSet2.Count > 0)
					{
						foreach (Bogie item in hashSet2)
						{
							if (item == null || item.Car == null || (trainset != null && (item.Car.trainset == trainset || (trainset.cars != null && trainset.cars.Contains(item.Car)))) || (_registeredConsistCars != null && _registeredConsistCars.Contains(item.Car)))
							{
								continue;
							}
							return false;
						}
					}
					if (railTrack2.curve != null)
					{
						num += railTrack2.curve.length;
					}
					if (num > 500f)
					{
						break;
					}
				}
			}
			if (DistanceToObstacle < 100f)
			{
				return false;
			}
			return true;
		}

		private bool CanPassBalloonLoopEntrySignalAtHp0(Signals.Game.Signal sig)
		{
			if (sig == null || _trainCar == null)
			{
				return false;
			}
			// Condition 5: Must be the balloon loop entry signal
			bool isBalloonSig = SignalRegistry.IsBalloonLoopSignal(sig);
			Signals.Game.Signal effSig = ((sig.Parent != null) ? sig.Parent : sig);
			TrackBlock trackBlock = effSig.Block ?? sig.Block;
			if (!isBalloonSig && (trackBlock == null || !trackBlock.IsSelfLoop))
			{
				return false;
			}
			// Condition 1: Verified topological balloon loop in _upcomingTracks with no intermediate Main Signal
			RailTrack sigTrack;
			double sigSpan;
			SignalRegistry.TryGetSignalPlacement(effSig, out sigTrack, out sigSpan);
			Junction val = (sigTrack != null) ? (sigTrack.outJunction ?? sigTrack.inJunction) : null;
			int num = -1;
			int num2 = -1;
			if (_upcomingTracks != null && val != null)
			{
				for (int i = 0; i < _upcomingTracks.Count; i++)
				{
					RailTrack val2 = _upcomingTracks[i];
					if (val2 == null)
					{
						continue;
					}
					bool flag3 = val2.inJunction == val || val2.outJunction == val;
					if (flag3)
					{
						if (num < 0)
						{
							num = i;
						}
						else if (i > num + 1)
						{
							num2 = i;
							break;
						}
					}
				}
			}
			if (num < 0 || num2 < 0)
			{
				return false;
			}
			// Condition 2 & 3: All loop switches aligned & locked for this train, and all loop tracks clear of other rolling stock
			Trainset trainset = _trainCar.trainset;
			for (int j = num; j <= num2; j++)
			{
				RailTrack val3 = _upcomingTracks[j];
				if (val3 == null)
				{
					continue;
				}
				if (j > num && j < num2)
				{
					if (RailGraph.Instance.IsTrackOccupied(val3, null, trainset) || SignalRegistry.IsTrackOccupiedByPlayer(val3, trainset))
					{
						return false;
					}
				}
				if (j < num2)
				{
					RailTrack nextTrack = _upcomingTracks[j + 1];
					Junction sharedJunction;
					byte requiredBranch;
					if (SignalRegistry.TryGetSwitchBetweenTracks(val3, nextTrack, out sharedJunction, out requiredBranch) && sharedJunction != null)
					{
						if (sharedJunction.selectedBranch != requiredBranch)
						{
							if (!SwitchController.Instance.RequestSwitchAlignment(sharedJunction, requiredBranch, this, true))
							{
								return false;
							}
						}
					}
				}
			}
			// Condition 4: Self-block verification (only blocked by own consist / circular loop return)
			if (!IsSignalBlockedOnlyBySelf(sig) && !CanEnterLoopOnSight(sig))
			{
				return false;
			}
			return true;
		}

		private Signals.Game.Signal FindNextGoverningMainSignal(Signals.Game.Signal currentSignal)
		{
			Signals.Game.Signal signal = ((currentSignal != null && currentSignal.Parent != null) ? currentSignal.Parent : currentSignal);
			if (_upcomingSignals != null)
			{
				for (int i = 0; i < _upcomingSignals.Count; i++)
				{
					Signals.Game.Signal signal2 = _upcomingSignals[i].Signal;
					if (signal2 != null)
					{
						Signals.Game.Signal signal3 = ((signal2.Parent != null) ? signal2.Parent : signal2);
						if (signal3 != signal && _upcomingSignals[i].Distance > 10f && SignalRegistry.IsLineSpeedAuthorizingSignal(signal2))
						{
							return signal2;
						}
					}
				}
			}
			if (_upcomingSignalBlocks != null && _upcomingSignalBlocks.Count > 1)
			{
				for (int j = 0; j < _upcomingSignalBlocks.Count; j++)
				{
					SignalBlockInfo signalBlockInfo = _upcomingSignalBlocks[j];
					if (signalBlockInfo == null)
					{
						continue;
					}
					Signals.Game.Signal signal2 = signalBlockInfo.ExitSignal ?? signalBlockInfo.EntrySignal;
					if (signal2 != null)
					{
						Signals.Game.Signal signal3 = ((signal2.Parent != null) ? signal2.Parent : signal2);
						if (signal3 != signal && signalBlockInfo.DistanceToExit > 10f && SignalRegistry.IsLineSpeedAuthorizingSignal(signal2))
						{
							return signal2;
						}
					}
				}
			}
			return null;
		}

		public static int GetTrainPriority(AIEngineer eng)
		{
			if (eng == null)
			{
				return 999;
			}
			if (eng.IsWorkerDriven)
			{
				return 500;
			}
			switch (eng.ConsistType)
			{
			case ConsistType.PassengerCommuter:
				return 400;
			case ConsistType.MainlineHeavy:
				return 300;
			case ConsistType.RegionalFreight:
				return 200;
			case ConsistType.ShunterFreight:
				return 100;
			default:
				return 200;
			}
		}

		private bool TryDynamicPassingReroute(RailTrack curTrack)
		{
			if (IsWorkerDriven) return false;
			if (curTrack == null || CurrentPath == null || CurrentPath.Tracks == null || CurrentPath.Tracks.Count <= 1)
			{
				return false;
			}
			int currentPathTrackIndex = CurrentPathTrackIndex;
			for (int i = currentPathTrackIndex; i < CurrentPath.Tracks.Count - 1 && i < currentPathTrackIndex + 8; i++)
			{
				RailTrack railTrack = CurrentPath.Tracks[i];
				RailTrack railTrack2 = CurrentPath.Tracks[i + 1];
				Junction junction;
				byte requiredBranch;
				if (railTrack == null || railTrack2 == null || !SignalRegistry.TryGetSwitchBetweenTracks(railTrack, railTrack2, out junction, out requiredBranch) || !(junction != null) || junction.outBranches == null || junction.outBranches.Count <= 1)
				{
					continue;
				}
				for (int j = 0; j < junction.outBranches.Count; j++)
				{
					Junction.Branch branch = junction.outBranches[j];
					if (branch == null || branch.track == null || branch.track == railTrack2)
					{
						continue;
					}
					RailTrack track = branch.track;
					bool flag = Pathfinder.IsPassingLoopTrack(track) || (track.name != null && (track.name.IndexOf("[S]", StringComparison.OrdinalIgnoreCase) >= 0 || track.name.IndexOf("doubletrack", StringComparison.OrdinalIgnoreCase) >= 0 || track.name.IndexOf("DT-", StringComparison.OrdinalIgnoreCase) >= 0 || track.name.IndexOf("Main", StringComparison.OrdinalIgnoreCase) >= 0));
					bool flag2 = Pathfinder.IsIndustrialYardOrStorageTrack(track) || (track.inJunction == null && track.outJunction == null);
					if (!flag || flag2)
					{
						continue;
					}
					bool flag3 = SignalRegistry.IsTrackOccupiedByPlayer(track);
					bool flag4 = RailGraph.Instance != null && RailGraph.Instance.IsTrackOccupied(track, null, (_trainCar != null) ? _trainCar.trainset : null);
					if (!flag3 && !flag4)
					{
						if (Main.ModEntry != null && Main.ModEntry.Logger != null)
						{
							Main.ModEntry.Logger.Log(string.Format("[AITraffic] Dynamic Passing: Yielding train '{0}' adopting passing loop '{1}' to allow through traffic on '{2}'.", LocoId, track.name, railTrack2.name));
						}
						return TryDynamicObstacleReroute(curTrack, railTrack2);
					}
				}
			}
			return false;
		}

		// CRITICAL INVARIANT [AIE-11]: Full-Route Corridor Conflict Lookahead Immunity
		private void UpdateSingleTrackCorridorProtection(float dt)
		{
			// CRITICAL INVARIANT [AIE-13]: Multi-track hold on reverse protocol
			if (_yieldReverseStage != YieldReverseStage.None) { _isHoldingForCorridor = true; return; }
			if (CurrentPath == null || CurrentPath.Tracks == null || _trainCar == null || RailGraph.Instance == null || !RailGraph.Instance.IsInitialized)
			{
				return;
			}
			if (_yieldReverseStage != 0)
			{
				_isHoldingForCorridor = true;
				return;
			}
			_corridorCheckCooldown -= dt;
			if (_corridorCheckCooldown > 0f)
			{
				return;
			}
			_corridorCheckCooldown = 0.3f;
			RailTrack railTrack = null;
			if (_trainCar.FrontBogie != null)
			{
				railTrack = _trainCar.FrontBogie.track;
			}
			if (railTrack == null && _trainCar.RearBogie != null)
			{
				railTrack = _trainCar.RearBogie.track;
			}
			if (railTrack == null)
			{
				return;
			}
			_corridorTracksCache.Clear();
			List<RailTrack> corridorTracksCache = _corridorTracksCache;
			float num = 0f;
			float num2 = 0f;
			bool flag = false;
			double num3 = ((_trainCar.FrontBogie != null && _trainCar.FrontBogie.traveller != null) ? _trainCar.FrontBogie.traveller.Span : 0.0);
			float num4 = ((railTrack.curve != null) ? railTrack.curve.length : 50f);
			float num5 = ((TargetDirection >= 0f) ? Mathf.Max(0f, num4 - (float)num3) : Mathf.Max(0f, (float)num3));
			num2 = num5;
			// CRITICAL INVARIANT [AIE-26]: Classify paired Double-Track Corridors via ParallelEdge != null so unpaired
			// DoubleTrack-mod single-track connectors/T-junction legs are never misclassified as multi-track holding zones.
			RailEdge edge = RailGraph.Instance.GetEdge(railTrack);
			bool flag2 = IsPairedDoubleTrackEdge(edge);
			bool flag3 = (edge != null && edge.IsPassingLoop) || Pathfinder.IsPassingLoopTrack(railTrack);
			bool flag4 = edge != null && !flag2 && !edge.IsYardTrack && !flag3;
			if (flag4)
			{
				flag = true;
				num = 0f;
				corridorTracksCache.Add(railTrack);
			}
			for (int i = Math.Max(0, CurrentPathTrackIndex + 1); i < CurrentPath.Tracks.Count; i++)
			{
				if (!flag && num2 > 1200f)
				{
					break;
				}
				if (flag && num2 > 15000f)
				{
					break;
				}
				RailTrack railTrack2 = CurrentPath.Tracks[i];
				if (railTrack2 == null || railTrack2 == railTrack)
				{
					continue;
				}
				RailEdge edge2 = RailGraph.Instance.GetEdge(railTrack2);
				bool flag5 = IsPairedDoubleTrackEdge(edge2);
				bool flag6 = (edge2 != null && edge2.IsPassingLoop) || Pathfinder.IsPassingLoopTrack(railTrack2);
				if (!flag && edge2 != null && edge2.IsYardTrack)
				{
					break;
				}
				if (edge2 != null && !flag5 && !edge2.IsYardTrack && !flag6)
				{
					if (!flag)
					{
						flag = true;
						num = num2;
					}
					corridorTracksCache.Add(railTrack2);
				}
				else if (flag)
				{
					break;
				}
				num2 += ((railTrack2.curve != null) ? railTrack2.curve.length : 50f);
			}
			DistToCorridorStart = num;
			if (corridorTracksCache.Count == 0)
			{
				ReleaseClearedCorridorTracksAndTokens(null, false);
				_isHoldingInMultiTrack = false;
				_isHoldingForCorridor = false;
				_corridorHoldReason = null;
				_corridorHoldDistance = float.PositiveInfinity;
				return;
			}
			bool flag7 = false;
			bool flag8 = false;
			bool flag9 = false;
			bool hasOpposingConflict = false;
			bool workerConflictViaIntentOnly = false;
			bool workerCommittedOnSingleTrack = false;
			AIEngineer aIEngineer = null;
			string text = null;
			bool flag10 = Main.Settings != null && Main.Settings.RideAlongMode;
			for (int j = 0; j < corridorTracksCache.Count; j++)
			{
				RailTrack track = corridorTracksCache[j];
				bool isSelfCurTrack = (j == 0 && track == railTrack);
				if (!flag10)
				{
					bool playerOnTrack = isSelfCurTrack
						? SignalRegistry.IsTrackOccupiedByPlayerTrainAhead(track, num3, TargetDirection, _trainCar.trainset)
						: SignalRegistry.IsTrackOccupiedByPlayerTrain(track, _trainCar.trainset);
					bool playerSigOnTrack = isSelfCurTrack
						? SignalRegistry.IsTrackReservedByAheadOrOpposingPlayerSignal(track, num3, TargetDirection)
						: SignalRegistry.IsTrackReservedByPlayerSignal(track);
					if (playerOnTrack || playerSigOnTrack)
					{
						flag7 = true;
						hasOpposingConflict = true;
						text = FormatCorridorConflictReason("Player train", track, null);
						break;
					}
				}
				object holder;
				if (RailGraph.Instance.TryGetTrackReservationHolder(track, this, out holder))
				{
					AIEngineer aIEngineer2 = holder as AIEngineer;
					if (aIEngineer2 != null && aIEngineer2.IsWorkerDriven)
					{
						if (isSelfCurTrack && !IsEngineerAheadOnCurrentTrack(aIEngineer2, railTrack, num3, TargetDirection))
						{
							continue;
						}
						bool isOppWorker = IsOpposingOnCorridorTrack(aIEngineer2, track);
						if (isOppWorker)
						{
							flag8 = true;
							hasOpposingConflict = true;
							RailEdge wEdge = (aIEngineer2.CurrentTrack != null) ? RailGraph.Instance.GetEdge(aIEngineer2.CurrentTrack) : null;
							bool wPhysicallyOnSingleTrack = aIEngineer2.CurrentTrack != null &&
								(corridorTracksCache.Contains(aIEngineer2.CurrentTrack) ||
								 (wEdge != null && !IsPassingLoopOrPairedDoubleTrack(wEdge, aIEngineer2.CurrentTrack) && !wEdge.IsYardTrack && string.IsNullOrEmpty(wEdge.StationYardId)));
							workerCommittedOnSingleTrack = wPhysicallyOnSingleTrack;
							aIEngineer = aIEngineer2;
							text = FormatCorridorConflictReason("Worker " + aIEngineer2.LocoId, track, aIEngineer2);
							break;
						}
						if (aIEngineer2.CurrentSpeedKmh < 1.5f)
						{
							flag9 = true;
							aIEngineer = aIEngineer2;
							text = FormatCorridorConflictReason("Stopped AI " + aIEngineer2.LocoId, track, aIEngineer2);
							break;
						}
						continue;
					}
					if (aIEngineer2 == null)
					{
						flag9 = true;
						hasOpposingConflict = true;
						text = FormatCorridorConflictReason("Unknown reservation", track, null);
						break;
					}
					if (isSelfCurTrack && !IsEngineerAheadOnCurrentTrack(aIEngineer2, railTrack, num3, TargetDirection))
					{
						continue;
					}
					bool flag11 = IsOpposingOnCorridorTrack(aIEngineer2, track);
					bool flag12 = aIEngineer2.CurrentSpeedKmh < 1.5f;
					if (flag11 || flag12)
					{
						flag9 = true;
						if (flag11)
						{
							hasOpposingConflict = true;
						}
						aIEngineer = aIEngineer2;
						string role = (flag11 ? "Opposing AI " : "Stopped AI ") + aIEngineer2.LocoId;
						text = FormatCorridorConflictReason(role, track, aIEngineer2);
						break;
					}
				}
			}
			if (!flag7 && !flag8 && TrafficManager.Instance != null && TrafficManager.Instance.ActiveEngineers != null)
			{
				List<AIEngineer> activeEngineers = TrafficManager.Instance.ActiveEngineers;
				for (int k = 0; k < activeEngineers.Count; k++)
				{
					AIEngineer aIEngineer3 = activeEngineers[k];
					if (aIEngineer3 != null && aIEngineer3 != this && aIEngineer3.IsWorkerDriven && aIEngineer3.CurrentTrack != null && corridorTracksCache.Contains(aIEngineer3.CurrentTrack))
					{
						if (aIEngineer3.CurrentTrack == railTrack && !IsEngineerAheadOnCurrentTrack(aIEngineer3, railTrack, num3, TargetDirection))
						{
							continue;
						}
						if (IsOpposingOnCorridorTrack(aIEngineer3, aIEngineer3.CurrentTrack))
						{
							flag8 = true;
							hasOpposingConflict = true;
							workerCommittedOnSingleTrack = true;
							aIEngineer = aIEngineer3;
							text = FormatCorridorConflictReason("Worker " + aIEngineer3.LocoId, aIEngineer3.CurrentTrack, aIEngineer3);
							break;
						}
						if (aIEngineer3.CurrentSpeedKmh < 1.5f)
						{
							flag9 = true;
							aIEngineer = aIEngineer3;
							text = FormatCorridorConflictReason("Stopped AI " + aIEngineer3.LocoId, aIEngineer3.CurrentTrack, aIEngineer3);
							break;
						}
						continue;
					}
				}
			}
			// CRITICAL INVARIANT [AIE-26]: Proactive Worker Train route-intent conflict detection (Ambient Trains only).
			// Detects active Worker Trains intending to enter our Single-Track Corridor in the opposing topological direction
			// (including across 3-way T-junctions where the Worker Train approaches on a third leg).
			if (!IsWorkerDriven && !flag7 && !flag8)
			{
				AIEngineer intentWorker;
				RailTrack intentTrack;
				bool intentWorkerCommitted;
				if (TryFindConflictingWorkerRouteIntent(corridorTracksCache, out intentWorker, out intentTrack, out intentWorkerCommitted))
				{
					flag8 = true;
					hasOpposingConflict = true;
					workerConflictViaIntentOnly = true;
					workerCommittedOnSingleTrack = intentWorkerCommitted;
					aIEngineer = intentWorker;
					text = FormatCorridorConflictReason("Worker " + intentWorker.LocoId + " route intent", intentTrack, intentWorker);
				}
			}
			bool flag13 = false;
			if ((flag2 || flag3) && _upcomingSignals != null && _upcomingSignals.Count > 0)
			{
				for (int l = 0; l < _upcomingSignals.Count; l++)
				{
					SignalRegistry.UpcomingSignal upcomingSig = _upcomingSignals[l];
					SignalRegistry.UpcomingSignal upcomingSignal = upcomingSig;
					if (upcomingSig.Signal == null)
					{
						continue;
					}
					// CRITICAL INVARIANT [AIE-08]: Entry Signal Bottleneck Hold boundary guard
					if (upcomingSig.Distance > 1200f || AITraffic.Navigation.SignalRegistry.IsEntrySignal(upcomingSig.Signal))
					{
						break;
					}
					if (upcomingSignal.Signal.CurrentAspect == null || !upcomingSignal.Signal.CurrentAspect.DisallowPassing || !(upcomingSignal.Distance >= Mathf.Max(0f, num - 10f)))
					{
						continue;
					}
					bool flag14 = upcomingSignal.Signal.Block != null && upcomingSignal.Signal.Block.IsOccupied(CrossingCheckMode.WholeTrack);
					bool flag15 = TrackReserver.IsSignalReservedByAnother(upcomingSignal.Signal);
					if (flag14 || flag15 || flag7 || flag8 || flag9 || aIEngineer != null)
					{
						flag13 = true;
						if (string.IsNullOrEmpty(text))
						{
							text = "Switch exit signal is RED (Hp 0) and bottleneck occupied";
						}
						break;
					}
				}
			}
			// CRITICAL INVARIANT [AIE-26]: When an Ambient Train is already inside a Single-Track Corridor and a conflicting
			// Worker Train is detected via planned-route intent only, allow the Ambient Train to finish clearing forward if:
			// (a) the Worker Train is still safely in multi-track/yard (!workerCommittedOnSingleTrack) AND we are not stopped/blocked, OR
			// (b) the Worker Train is on a diverging third T-junction leg (not on our remaining corridor) AND we are moving freely
			//     with a non-red Governing Signal and clear track ahead to clear the branch forward.
			// As soon as the Ambient Train is stopped/blocked at a red Governing Signal or facing a committed head-on Worker Train,
			// it yields and executes Yield Reverse immediately.
			bool isSelfBlockedOnSingleTrack = CurrentSpeedKmh < 1.5f
				|| !float.IsInfinity(DistanceToObstacle);
			if (flag8 && workerConflictViaIntentOnly && !flag7 && !flag9 && !flag13 && flag4 && num <= 10f)
			{
				bool workerOnOurCorridor = aIEngineer != null && aIEngineer.CurrentTrack != null && corridorTracksCache.Contains(aIEngineer.CurrentTrack);
				if (!isSelfBlockedOnSingleTrack && (!workerCommittedOnSingleTrack || !workerOnOurCorridor))
				{
					flag8 = false;
					hasOpposingConflict = false;
					aIEngineer = null;
					text = null;
				}
			}
			if (flag7 || flag8 || flag9 || flag13)
			{
				_corridorClearConfirmTimer = 4f;
				bool flag16 = flag7 || flag8 || flag13;
				if (!flag16 && aIEngineer != null)
				{
					bool flag17 = CurrentSpeedKmh < 1.5f && DistanceToObstacle < 150f;
					bool flag18 = aIEngineer.CurrentSpeedKmh < 1.5f && aIEngineer.DistanceToObstacle < 150f;
					if (flag17 && !flag18)
					{
						flag16 = true;
					}
					else if (!flag17 && flag18)
					{
						flag16 = false;
					}
					else
					{
						bool flag19 = flag4;
						bool flag20 = aIEngineer.DistToCorridorStart <= 5f || (aIEngineer.CurrentTrack != null && corridorTracksCache.Contains(aIEngineer.CurrentTrack));
						if (flag19 && !flag20)
						{
							flag16 = false;
						}
						else if (!flag19 && flag20)
						{
							flag16 = true;
						}
						else
						{
							int trainPriority = GetTrainPriority(this);
							int trainPriority2 = GetTrainPriority(aIEngineer);
							if (trainPriority < trainPriority2)
							{
								flag16 = true;
							}
							else if (trainPriority == trainPriority2)
							{
								float distToCorridorStart = aIEngineer.DistToCorridorStart;
								if (Mathf.Abs(num - distToCorridorStart) > 5f)
								{
									flag16 = num > distToCorridorStart;
								}
								else
								{
									string locoId = LocoId;
									string locoId2 = aIEngineer.LocoId;
									flag16 = string.CompareOrdinal(locoId, locoId2) < 0;
								}
							}
							else
							{
								flag16 = false;
							}
						}
					}
				}
				if (flag16 && !IsWorkerDriven)
				{
					_reroutePending = false;
					if (TryDynamicPassingReroute(railTrack))
					{
						float num6 = 0f;
						bool flag21 = false;
						for (int m = 0; m < _upcomingTracks.Count; m++)
						{
							RailTrack railTrack3 = _upcomingTracks[m];
							if (!(railTrack3 == null))
							{
								float num7 = ((railTrack3.curve != null) ? railTrack3.curve.length : 50f);
								num6 += num7;
								if (Pathfinder.IsPassingLoopTrack(railTrack3))
								{
									flag21 = true;
									break;
								}
							}
						}
						_isHoldingForCorridor = true;
						_corridorHoldReason = text;
						if (flag21)
						{
							float b = Mathf.Max(15f, num6 - 45f);
							_corridorHoldDistance = Mathf.Min(_corridorHoldDistance, b);
						}
						else
						{
							float b2 = Mathf.Max(5f, num - 45f);
							_corridorHoldDistance = Mathf.Min(_corridorHoldDistance, b2);
						}
						return;
					}
					if (_reroutePending)
					{
						_isHoldingForCorridor = true;
						_corridorHoldReason = text ?? "Evaluating forward Passing Loop detour";
						float bPending = ((CurrentSpeedKmh < 1.5f) ? 0f : Mathf.Min(50f, Mathf.Max(5f, num - 45f)));
						_corridorHoldDistance = Mathf.Min(_corridorHoldDistance, bPending);
						return;
					}
					bool flag22 = flag2 || flag3 || num > 10f;
					if (!flag22)
					{
						_isHoldingInMultiTrack = false;
					}
					if (flag22)
					{
						if (!_isHoldingInMultiTrack && Main.IsDebugLoggingEnabled)
						{
							Main.LogDebug(string.Format("[AITraffic] Train '{0}' holding in Bottleneck Hold before switch bottleneck. Reason: {1}", LocoId, text));
						}
						_isHoldingInMultiTrack = true;
						_isHoldingForCorridor = true;
						_corridorHoldReason = text ?? "Bottleneck Hold in multi-track section";
						_corridorClearConfirmTimer = 4f;
						float b2 = Mathf.Max(0f, num - 40f);
						if (CurrentSpeedKmh < 1.5f && num <= 50f)
						{
							b2 = 0f;
						}
						_corridorHoldDistance = Mathf.Min(_corridorHoldDistance, b2);
					}
					else if (hasOpposingConflict && (DistanceToObstacle < 500f || CurrentSpeedKmh < 1.5f || (flag8 && (workerCommittedOnSingleTrack || isSelfBlockedOnSingleTrack))) && TryPrepareYieldReverseForConflict(aIEngineer))
					{
						if (_yieldReverseStage == YieldReverseStage.None)
						{
							_yieldReverseStage = YieldReverseStage.HaltAndYield;
							_yieldReverseTimer = 0f;
							ReleaseForwardLocksAndSignalReservationsForYieldReverse();
							if (Main.IsDebugLoggingEnabled)
							{
								Main.LogDebug(string.Format("[AITraffic] Single-track conflict! Train '{0}' initiating Yield Reverse into trailing refuge '{1}'. Reason: {2}", LocoId, _trailingLoopTrack != null ? _trailingLoopTrack.name : "unknown", text));
							}
						}
						_isHoldingForCorridor = true;
						_corridorHoldReason = text ?? "Yielding and reversing on single track";
					}
					else
					{
						_isHoldingForCorridor = true;
						_corridorHoldReason = text ?? "Holding on single track";
						float b3 = ((CurrentSpeedKmh < 1.5f) ? 0f : Mathf.Min(50f, Mathf.Max(0f, DistanceToObstacle - 45f)));
						_corridorHoldDistance = Mathf.Min(_corridorHoldDistance, b3);
					}
					return;
				}
				bool flag23 = false;
				if (aIEngineer != null)
				{
					RailTrack currentTrack = aIEngineer.CurrentTrack;
					flag23 = aIEngineer.DistToCorridorStart <= 5f || (currentTrack != null && corridorTracksCache.Contains(currentTrack));
				}
				else if (flag7 || flag8)
				{
					flag23 = true;
				}
				if (flag23)
				{
					bool flag22 = flag2 || flag3 || num > 10f;
					if (!flag22)
					{
						_isHoldingInMultiTrack = false;
					}
					if (flag22)
					{
						_isHoldingInMultiTrack = true;
						_isHoldingForCorridor = true;
						_corridorHoldReason = text ?? "Bottleneck Hold in multi-track section";
						float b2 = Mathf.Max(0f, num - 40f);
						if (CurrentSpeedKmh < 1.5f && num <= 50f)
						{
							b2 = 0f;
						}
						_corridorHoldDistance = Mathf.Min(_corridorHoldDistance, b2);
					}
					else if (!IsWorkerDriven && hasOpposingConflict && (((flag7 || flag8) && (DistanceToObstacle < 500f || CurrentSpeedKmh < 1.5f || workerCommittedOnSingleTrack)) || (aIEngineer != null && DistanceToObstacle < 120f)) && TryPrepareYieldReverseForConflict(aIEngineer))
					{
						if (_yieldReverseStage == YieldReverseStage.None)
						{
							_yieldReverseStage = YieldReverseStage.HaltAndYield;
							_yieldReverseTimer = 0f;
							ReleaseForwardLocksAndSignalReservationsForYieldReverse();
							if (Main.IsDebugLoggingEnabled)
							{
								Main.LogDebug(string.Format("[AITraffic] Standoff on single track! Train '{0}' yielding and reversing into '{1}' for opposing train.", LocoId, _trailingLoopTrack != null ? _trailingLoopTrack.name : "unknown"));
							}
						}
						_isHoldingForCorridor = true;
						_corridorHoldReason = text ?? "Yielding and reversing on single track";
					}
					else
					{
						_isHoldingForCorridor = true;
						_corridorHoldReason = text ?? "Holding in single track";
						float b3 = ((CurrentSpeedKmh < 1.5f) ? 0f : Mathf.Min(50f, Mathf.Max(0f, DistanceToObstacle - 45f)));
						_corridorHoldDistance = Mathf.Min(_corridorHoldDistance, b3);
					}
					return;
				}
				if (_isHoldingForCorridor || _isHoldingInMultiTrack)
				{
					_corridorClearConfirmTimer -= 0.3f;
					if (_corridorClearConfirmTimer > 0f)
					{
						return;
					}
				}
				bool flag24 = _isHoldingForCorridor || _isHoldingInMultiTrack;
				_isHoldingInMultiTrack = false;
				_isHoldingForCorridor = false;
				_corridorHoldReason = null;
				_corridorHoldDistance = float.PositiveInfinity;
				if (flag24)
				{
					if (Main.IsDebugLoggingEnabled)
					{
						Main.LogDebug(string.Format("[AITraffic] Train '{0}' cleared corridor hold. Resuming mainline transit.", LocoId));
					}
					_pathUpdateCooldown = 0f;
					_speedProfileUpdateCooldown = 0f;
					_stoppedSwitchAlignCooldown = 0f;
					for (int n = 0; n < _upcomingSignalBlocks.Count; n++)
					{
						Signals.Game.Signal signal = _upcomingSignalBlocks[n].EntrySignal ?? _upcomingSignalBlocks[n].ExitSignal;
						if (signal != null)
						{
							DebouncedWakeAndForceUpdateSignal(signal);
						}
					}
				}
			}
			else
			{
				if (num > 150f)
				{
					ReleaseClearedCorridorTracksAndTokens(corridorTracksCache, flag4);
					if (_isHoldingForCorridor && num > 180f)
					{
						_isHoldingForCorridor = false;
						_isHoldingInMultiTrack = false;
						_corridorHoldDistance = float.PositiveInfinity;
						_corridorHoldReason = null;
					}
					return;
				}
				if (!_isHoldingForCorridor && (flag2 || flag3 || num > 10f) && num <= 150f && corridorTracksCache.Count > 0)
				{
					string blockingCorridorId;
					if (!RailGraph.Instance.TryAcquireCorridorTokens(corridorTracksCache, this, out blockingCorridorId))
					{
						ReleaseClearedCorridorTracksAndTokens(null, false);
						_isHoldingInMultiTrack = true;
						_isHoldingForCorridor = true;
						string corridorId = !string.IsNullOrEmpty(blockingCorridorId) ? blockingCorridorId : RailGraph.Instance.GetCanonicalCorridorId(corridorTracksCache);
						object tokHolder;
						AIEngineer tokEng = (!string.IsNullOrEmpty(corridorId) && RailGraph.Instance.TryGetCorridorTokenHolder(corridorId, out tokHolder)) ? (tokHolder as AIEngineer) : null;
						string tokenOwner = (tokEng != null) ? ("Token held by " + tokEng.LocoId) : "Waiting for corridor token";
						_corridorHoldReason = FormatCorridorConflictReason(tokenOwner, corridorTracksCache[0], tokEng);
						_corridorClearConfirmTimer = 4f;
						float b2 = Mathf.Max(0f, num - 40f);
						if (CurrentSpeedKmh < 1.5f && num <= 50f)
						{
							b2 = 0f;
						}
						_corridorHoldDistance = Mathf.Min(_corridorHoldDistance, b2);
						return;
					}
					for (int j = 0; j < corridorTracksCache.Count; j++)
					{
						RailTrack track = corridorTracksCache[j];
						_activeCorridorTracks.Add(track);
						_reservedTracks.Add(track);
					}
				}
				if (_isHoldingForCorridor || _isHoldingInMultiTrack)
				{
					_corridorClearConfirmTimer -= 0.3f;
					if (_corridorClearConfirmTimer > 0f)
					{
						return;
					}
				}
				bool flag24 = _isHoldingForCorridor || _isHoldingInMultiTrack;
				_isHoldingInMultiTrack = false;
				_isHoldingForCorridor = false;
				_corridorHoldReason = null;
				_corridorHoldDistance = float.PositiveInfinity;
				if (flag24)
				{
					if (Main.IsDebugLoggingEnabled)
					{
						Main.LogDebug(string.Format("[AITraffic] Train '{0}' cleared corridor hold. Resuming mainline transit.", LocoId));
					}
					_pathUpdateCooldown = 0f;
					_speedProfileUpdateCooldown = 0f;
					_stoppedSwitchAlignCooldown = 0f;
					for (int n = 0; n < _upcomingSignalBlocks.Count; n++)
					{
						Signals.Game.Signal signal = _upcomingSignalBlocks[n].EntrySignal ?? _upcomingSignalBlocks[n].ExitSignal;
						if (signal != null)
						{
							DebouncedWakeAndForceUpdateSignal(signal);
						}
					}
				}
			}
			if (State == EngineState.TerminusStop)
			{
				foreach (RailTrack reservedTrack in _reservedTracks)
				{
					RailGraph.Instance.ReleaseTrackReservation(reservedTrack, this);
				}
				_reservedTracks.Clear();
				ReleaseActiveCorridorToken();
			}
			else if (!_isHoldingForCorridor)
			{
				for (int j = 0; j < corridorTracksCache.Count; j++)
				{
					RailTrack track = corridorTracksCache[j];
					if (!_reservedTracks.Contains(track) && RailGraph.Instance.TryReserveTrack(track, this))
					{
						_reservedTracks.Add(track);
						_activeCorridorTracks.Add(track);
					}
				}
				ReleaseClearedCorridorTracksAndTokens(corridorTracksCache, flag4 || num <= 150f);
			}
		}

		// CRITICAL INVARIANT [AIE-24]: Enforce per-track trailing corridor release behind the rear bogie
		// and immediate prior-corridor token teardown upon leaving double-track/Passing Loops/yards or entering a new corridor.
		private void ReleaseClearedCorridorTracksAndTokens(List<RailTrack> currentCorridorTracks, bool keepCurrentCorridorToken)
		{
			if (RailGraph.Instance == null || !RailGraph.Instance.IsInitialized)
				return;

			_selfOccupiedTracksScratch.Clear();
			_keepCorridorIdsScratch.Clear();

			if (_trainCar != null && _trainCar.trainset != null && _trainCar.trainset.cars != null)
			{
				List<TrainCar> cars = _trainCar.trainset.cars;
				for (int j = 0; j < cars.Count; j++)
				{
					TrainCar car = cars[j];
					if (car == null) continue;
					if (car.FrontBogie != null && car.FrontBogie.track != null)
						_selfOccupiedTracksScratch.Add(car.FrontBogie.track);
					if (car.RearBogie != null && car.RearBogie.track != null)
						_selfOccupiedTracksScratch.Add(car.RearBogie.track);
				}
			}

			if (keepCurrentCorridorToken && currentCorridorTracks != null && currentCorridorTracks.Count > 0)
			{
				RailGraph.Instance.CollectCorridorIdsForTracks(currentCorridorTracks, _corridorIdsScratch);
				for (int cidIdx = 0; cidIdx < _corridorIdsScratch.Count; cidIdx++)
				{
					string currentId = _corridorIdsScratch[cidIdx];
					if (!string.IsNullOrEmpty(currentId))
						_keepCorridorIdsScratch.Add(currentId);
				}
			}

			if (_activeCorridorTracks.Count > 0)
			{
				_tracksToReleaseScratch.Clear();
				foreach (RailTrack activeTrack in _activeCorridorTracks)
				{
					if (activeTrack == null)
					{
						_tracksToReleaseScratch.Add(activeTrack);
						continue;
					}
					bool selfOnTrack = _selfOccupiedTracksScratch.Contains(activeTrack);
					if (selfOnTrack)
					{
						string occCid = RailGraph.Instance.GetCorridorIdForTrack(activeTrack);
						if (!string.IsNullOrEmpty(occCid))
							_keepCorridorIdsScratch.Add(occCid);
					}
					bool stillAheadInCurrentCorridor = keepCurrentCorridorToken && currentCorridorTracks != null && currentCorridorTracks.Contains(activeTrack);
					if (!selfOnTrack && !stillAheadInCurrentCorridor)
					{
						_tracksToReleaseScratch.Add(activeTrack);
					}
				}
				for (int i = 0; i < _tracksToReleaseScratch.Count; i++)
				{
					RailTrack relTrack = _tracksToReleaseScratch[i];
					if (relTrack != null)
					{
						RailGraph.Instance.ReleaseTrackReservation(relTrack, this);
						_reservedTracks.Remove(relTrack);
					}
					_activeCorridorTracks.Remove(relTrack);
				}
			}

			if (_keepCorridorIdsScratch.Count == 0)
			{
				RailGraph.Instance.ReleaseAllCorridorTokensFor(this);
			}
			else
			{
				RailGraph.Instance.ReleaseAllCorridorTokensExcept(_keepCorridorIdsScratch, this);
			}
		}

		private string FormatCorridorConflictReason(string actorLabel, RailTrack conflictTrack, AIEngineer blockerEng)
		{
			string trackName = (conflictTrack != null && !string.IsNullOrEmpty(conflictTrack.name)) ? conflictTrack.name : "corridor";
			if (_trainCar != null)
			{
				if (blockerEng != null && blockerEng.TrainCar != null)
				{
					float distM = Vector3.Distance(_trainCar.transform.position, blockerEng.TrainCar.transform.position);
					return string.Format("{0} ({1:F0}m) on {2}", actorLabel, distM, trackName);
				}
				if (conflictTrack != null && conflictTrack.curve != null)
				{
					float distM = Vector3.Distance(_trainCar.transform.position, conflictTrack.curve.GetPointAt(0.5f));
					return string.Format("{0} ({1:F0}m) on {2}", actorLabel, distM, trackName);
				}
			}
			return string.Format("{0} on {1}", actorLabel, trackName);
		}

		private void ReleaseActiveCorridorToken()
		{
			if (RailGraph.Instance != null && RailGraph.Instance.IsInitialized)
			{
				RailGraph.Instance.ReleaseAllCorridorTokensFor(this);
			}
			if (_activeCorridorTracks.Count == 0)
			{
				return;
			}
			foreach (RailTrack activeCorridorTrack in _activeCorridorTracks)
			{
				if (RailGraph.Instance != null && RailGraph.Instance.IsInitialized)
				{
					RailGraph.Instance.ReleaseTrackReservation(activeCorridorTrack, this);
				}
				_reservedTracks.Remove(activeCorridorTrack);
			}
			_activeCorridorTracks.Clear();
		}

		// CRITICAL INVARIANT [AIE-26]: True paired Double-Track Corridor predicate (excludes unpaired DoubleTrack-mod single-track splines).
		private static bool IsPairedDoubleTrackEdge(RailEdge edge)
		{
			return edge != null && edge.IsDoubleTrackMainline && edge.ParallelEdge != null;
		}

		private static bool IsPassingLoopOrPairedDoubleTrack(RailEdge edge, RailTrack track)
		{
			if (IsPairedDoubleTrackEdge(edge)) return true;
			if (edge != null && edge.IsPassingLoop) return true;
			return track != null && Pathfinder.IsPassingLoopTrack(track);
		}

		private static int GetPathEdgeTravelSign(AIEngineer eng, int pathIdx)
		{
			if (eng == null || eng.CurrentPath == null || eng.CurrentPath.Tracks == null || RailGraph.Instance == null)
			{
				return 0;
			}
			List<RailTrack> tracks = eng.CurrentPath.Tracks;
			if (pathIdx < 0 || pathIdx >= tracks.Count || tracks[pathIdx] == null)
			{
				return 0;
			}
			RailEdge edge = RailGraph.Instance.GetEdge(tracks[pathIdx]);
			if (edge == null)
			{
				return 0;
			}
			if (pathIdx + 1 < tracks.Count && tracks[pathIdx + 1] != null)
			{
				RailEdge nextEdge = RailGraph.Instance.GetEdge(tracks[pathIdx + 1]);
				if (nextEdge != null)
				{
					if (edge.ToNode != null && (edge.ToNode == nextEdge.FromNode || edge.ToNode == nextEdge.ToNode)) return 1;
					if (edge.FromNode != null && (edge.FromNode == nextEdge.FromNode || edge.FromNode == nextEdge.ToNode)) return -1;
				}
			}
			if (pathIdx - 1 >= 0 && tracks[pathIdx - 1] != null)
			{
				RailEdge prevEdge = RailGraph.Instance.GetEdge(tracks[pathIdx - 1]);
				if (prevEdge != null)
				{
					if (edge.FromNode != null && (edge.FromNode == prevEdge.FromNode || edge.FromNode == prevEdge.ToNode)) return 1;
					if (edge.ToNode != null && (edge.ToNode == prevEdge.FromNode || edge.ToNode == prevEdge.ToNode)) return -1;
				}
			}
			if (pathIdx == eng.CurrentPathTrackIndex)
			{
				return (eng.TargetDirection >= 0f) ? 1 : -1;
			}
			return 0;
		}

		private bool IsEngineerAheadOnCurrentTrack(AIEngineer other, RailTrack currentTrack, double myFrontSpan, float myDirection)
		{
			if (other == null || currentTrack == null) return false;
			TrainCar otherCar = other.TrainCar;
			if (otherCar == null) return false;
			if (otherCar.trainset != null && otherCar.trainset.cars != null)
			{
				List<TrainCar> cars = otherCar.trainset.cars;
				for (int i = 0; i < cars.Count; i++)
				{
					TrainCar c = cars[i];
					if (c == null) continue;
					if (c.FrontBogie != null && c.FrontBogie.track == currentTrack && c.FrontBogie.traveller != null)
					{
						double s = c.FrontBogie.traveller.Span;
						if ((myDirection >= 0f && s > myFrontSpan + 0.5) || (myDirection < 0f && s < myFrontSpan - 0.5)) return true;
					}
					if (c.RearBogie != null && c.RearBogie.track == currentTrack && c.RearBogie.traveller != null)
					{
						double s = c.RearBogie.traveller.Span;
						if ((myDirection >= 0f && s > myFrontSpan + 0.5) || (myDirection < 0f && s < myFrontSpan - 0.5)) return true;
					}
				}
				return false;
			}
			return true;
		}

		private bool IsOpposingOnCorridorTrack(AIEngineer other, RailTrack sharedTrack)
		{
			if (other == null)
			{
				return false;
			}
			if (sharedTrack != null && CurrentPath != null && CurrentPath.Tracks != null && other.CurrentPath != null && other.CurrentPath.Tracks != null)
			{
				int myStart = Mathf.Clamp(CurrentPathTrackIndex, 0, Math.Max(0, CurrentPath.Tracks.Count - 1));
				int myIdx = CurrentPath.Tracks.IndexOf(sharedTrack, myStart);
				if (myIdx < 0) myIdx = CurrentPath.Tracks.IndexOf(sharedTrack);

				int otherStart = Mathf.Clamp(other.CurrentPathTrackIndex, 0, Math.Max(0, other.CurrentPath.Tracks.Count - 1));
				int otherIdx = other.CurrentPath.Tracks.IndexOf(sharedTrack, otherStart);
				if (otherIdx < 0) otherIdx = other.CurrentPath.Tracks.IndexOf(sharedTrack);

				if (myIdx >= 0 && otherIdx >= 0)
				{
					int mySign = GetPathEdgeTravelSign(this, myIdx);
					int otherSign = GetPathEdgeTravelSign(other, otherIdx);
					if (mySign != 0 && otherSign != 0)
					{
						return mySign != otherSign;
					}
				}
			}
			float myRev = (_ambientLockedReverser != 0f) ? _ambientLockedReverser : ((_desiredReverser != 0f) ? _desiredReverser : 1f);
			float otherRev = (other._ambientLockedReverser != 0f) ? other._ambientLockedReverser : ((other._desiredReverser != 0f) ? other._desiredReverser : 1f);
			Vector3 lhs = ((_trainCar != null) ? (_trainCar.transform.forward * myRev) : Vector3.zero);
			Vector3 rhs = ((other._trainCar != null) ? (other._trainCar.transform.forward * otherRev) : Vector3.zero);
			return Vector3.Dot(lhs, rhs) < 0f;
		}

		private static bool IsWorkerEligibleForRouteIntentYield(AIEngineer other)
		{
			if (other == null || !other.IsWorkerDriven || other.TrainCar == null)
			{
				return false;
			}
			if (other.HasArrivedAtDestination || other.State == EngineState.TerminusStop || other.State == EngineState.StationHold || other.State == EngineState.CoPilotStandby)
			{
				return false;
			}
			if (other.IsPermanentlyStalled || other.IsEmergencyStopped || other.IsTurnaroundActive || other.IsSetOutActive)
			{
				return false;
			}
			return other.CurrentPath != null && other.CurrentPath.Tracks != null && other.CurrentPath.Tracks.Count > 0;
		}

		// CRITICAL INVARIANT [AIE-26]: Worker-Train-only proactive planned-route intent conflict scanner.
		// Detects active Worker Trains intending to enter our Single-Track Corridor in the opposite topological direction
		// within 2,000 m (or up to 15,000 m when already committed on uninterrupted single track leading into the junction).
		private bool TryFindConflictingWorkerRouteIntent(List<RailTrack> myCorridorTracks, out AIEngineer conflictWorker, out RailTrack conflictTrack, out bool workerCommittedOnSingleTrack)
		{
			conflictWorker = null;
			conflictTrack = null;
			workerCommittedOnSingleTrack = false;
			if (IsWorkerDriven || myCorridorTracks == null || myCorridorTracks.Count == 0 || RailGraph.Instance == null || !RailGraph.Instance.IsInitialized)
			{
				return false;
			}
			if (TrafficManager.Instance == null || TrafficManager.Instance.ActiveEngineers == null)
			{
				return false;
			}

			_corridorTracksSetScratch.Clear();
			for (int i = 0; i < myCorridorTracks.Count; i++)
			{
				if (myCorridorTracks[i] != null) _corridorTracksSetScratch.Add(myCorridorTracks[i]);
			}
			if (_corridorTracksSetScratch.Count == 0)
			{
				return false;
			}

			const float MultiTrackWorkerIntentHorizonMeters = 2000f;
			float bestDist = float.PositiveInfinity;
			bool bestCommitted = false;
			List<AIEngineer> activeEngineers = TrafficManager.Instance.ActiveEngineers;
			for (int i = 0; i < activeEngineers.Count; i++)
			{
				AIEngineer other = activeEngineers[i];
				if (other == null || other == this || !IsWorkerEligibleForRouteIntentYield(other))
				{
					continue;
				}
				List<RailTrack> otherTracks = other.CurrentPath.Tracks;
				int otherStartIdx = Mathf.Clamp(other.CurrentPathTrackIndex, 0, otherTracks.Count - 1);
				RailTrack otherCurTrack = other.CurrentTrack ?? otherTracks[otherStartIdx];
				RailEdge otherCurEdge = (otherCurTrack != null) ? RailGraph.Instance.GetEdge(otherCurTrack) : null;
				bool uninterruptedSingleTrack = otherCurEdge != null && !IsPassingLoopOrPairedDoubleTrack(otherCurEdge, otherCurTrack) && !otherCurEdge.IsYardTrack && string.IsNullOrEmpty(otherCurEdge.StationYardId);

				float distFromWorker = 0f;
				if (otherCurTrack != null && otherCurTrack.curve != null && other.TrainCar != null && other.TrainCar.FrontBogie != null && other.TrainCar.FrontBogie.traveller != null)
				{
					float curLen = otherCurTrack.curve.length;
					double curSpan = other.TrainCar.FrontBogie.traveller.Span;
					distFromWorker = (other.TargetDirection >= 0f) ? Mathf.Max(0f, curLen - (float)curSpan) : Mathf.Max(0f, (float)curSpan);
				}

				for (int k = otherStartIdx; k < otherTracks.Count; k++)
				{
					RailTrack wtTrack = otherTracks[k];
					if (wtTrack == null) continue;
					if (k > otherStartIdx)
					{
						if (!uninterruptedSingleTrack && distFromWorker > MultiTrackWorkerIntentHorizonMeters)
						{
							break;
						}
						if (distFromWorker > 15000f)
						{
							break;
						}
					}

					if (_corridorTracksSetScratch.Contains(wtTrack))
					{
						int myStart = Mathf.Clamp(CurrentPathTrackIndex, 0, Math.Max(0, CurrentPath.Tracks.Count - 1));
						int myIdx = CurrentPath.Tracks.IndexOf(wtTrack, myStart);
						if (myIdx < 0) myIdx = CurrentPath.Tracks.IndexOf(wtTrack);
						int mySign = (myIdx >= 0) ? GetPathEdgeTravelSign(this, myIdx) : 0;
						int wtSign = GetPathEdgeTravelSign(other, k);
						bool isOpposing = (mySign != 0 && wtSign != 0) ? (mySign != wtSign) : (IsOpposingOnCorridorTrack(other, wtTrack) || other.CurrentSpeedKmh < 1.5f);
						if (isOpposing)
						{
							bool isCommitted = uninterruptedSingleTrack || (otherCurTrack != null && _corridorTracksSetScratch.Contains(otherCurTrack));
							if (conflictWorker == null || (isCommitted && !bestCommitted) || (isCommitted == bestCommitted && distFromWorker < bestDist))
							{
								conflictWorker = other;
								conflictTrack = wtTrack;
								bestCommitted = isCommitted;
								bestDist = distFromWorker;
							}
						}
						break;
					}

					if (k > otherStartIdx)
					{
						RailEdge wtEdge = RailGraph.Instance.GetEdge(wtTrack);
						if (wtEdge == null || IsPassingLoopOrPairedDoubleTrack(wtEdge, wtTrack) || wtEdge.IsYardTrack || !string.IsNullOrEmpty(wtEdge.StationYardId))
						{
							uninterruptedSingleTrack = false;
						}
						distFromWorker += ((wtTrack.curve != null) ? wtTrack.curve.length : 50f);
					}
				}
			}

			if (conflictWorker != null)
			{
				workerCommittedOnSingleTrack = bestCommitted;
				return true;
			}
			return false;
		}

		private bool IsWorkerStillRequestingCorridorTracks(RailTrack mainlineTrack, RailTrack stemTrack)
		{
			if (RailGraph.Instance == null || !RailGraph.Instance.IsInitialized)
			{
				return false;
			}
			if (mainlineTrack != null && RailGraph.Instance.IsTrackReservedByOther(mainlineTrack, this))
			{
				return true;
			}
			if (stemTrack != null && RailGraph.Instance.IsTrackReservedByOther(stemTrack, this))
			{
				return true;
			}
			if (TrafficManager.Instance == null || TrafficManager.Instance.ActiveEngineers == null)
			{
				return false;
			}
			List<AIEngineer> activeEngineers = TrafficManager.Instance.ActiveEngineers;
			for (int i = 0; i < activeEngineers.Count; i++)
			{
				AIEngineer other = activeEngineers[i];
				if (other == null || other == this || !IsWorkerEligibleForRouteIntentYield(other))
				{
					continue;
				}
				List<RailTrack> otherTracks = other.CurrentPath.Tracks;
				int startIdx = Mathf.Clamp(other.CurrentPathTrackIndex, 0, otherTracks.Count - 1);
				RailTrack otherCurTrack = other.CurrentTrack ?? otherTracks[startIdx];
				RailEdge otherCurEdge = (otherCurTrack != null) ? RailGraph.Instance.GetEdge(otherCurTrack) : null;
				bool uninterruptedSingle = otherCurEdge != null && !IsPassingLoopOrPairedDoubleTrack(otherCurEdge, otherCurTrack) && !otherCurEdge.IsYardTrack;
				float dist = 0f;
				for (int k = startIdx; k < otherTracks.Count; k++)
				{
					RailTrack t = otherTracks[k];
					if (t == null) continue;
					if (k > startIdx && !uninterruptedSingle && dist > 2000f) break;
					if (dist > 15000f) break;
					if ((stemTrack != null && t == stemTrack) || (mainlineTrack != null && t == mainlineTrack))
					{
						return true;
					}
					if (k > startIdx)
					{
						RailEdge e = RailGraph.Instance.GetEdge(t);
						if (e == null || IsPassingLoopOrPairedDoubleTrack(e, t) || e.IsYardTrack)
						{
							uninterruptedSingle = false;
						}
						dist += ((t.curve != null) ? t.curve.length : 50f);
					}
				}
			}
			return false;
		}

		private void PopulateYieldReverseAvoidTracks(AIEngineer conflictEngineer)
		{
			_yieldReverseAvoidTracks.Clear();
			_yieldReverseTargetEngineer = conflictEngineer;
			if (conflictEngineer == null)
			{
				return;
			}
			if (conflictEngineer.CurrentTrack != null)
			{
				_yieldReverseAvoidTracks.Add(conflictEngineer.CurrentTrack);
			}
			if (conflictEngineer.CurrentPath != null && conflictEngineer.CurrentPath.Tracks != null && conflictEngineer.CurrentPath.Tracks.Count > 0)
			{
				List<RailTrack> tracks = conflictEngineer.CurrentPath.Tracks;
				int startIdx = Mathf.Clamp(conflictEngineer.CurrentPathTrackIndex, 0, tracks.Count - 1);
				float accum = 0f;
				for (int i = startIdx; i < tracks.Count && i < startIdx + 40 && accum <= 6000f; i++)
				{
					RailTrack t = tracks[i];
					if (t == null) continue;
					_yieldReverseAvoidTracks.Add(t);
					accum += ((t.curve != null) ? t.curve.length : 50f);
				}
			}
		}

		private bool TryPrepareYieldReverseForConflict(AIEngineer conflictEngineer)
		{
			PopulateYieldReverseAvoidTracks(conflictEngineer);
			byte mainBranch;
			if (FindNearestTrailingPassingLoop(out _trailingLoopSwitch, out _trailingLoopBranch, out _trailingLoopTrack, out mainBranch))
			{
				return true;
			}
			_yieldReverseAvoidTracks.Clear();
			_yieldReverseTargetEngineer = null;
			return false;
		}

		private void ReleaseNonOccupiedTrackReservations()
		{
			if (RailGraph.Instance == null || !RailGraph.Instance.IsInitialized || _reservedTracks.Count == 0)
			{
				return;
			}
			_selfOccupiedTracksScratch.Clear();
			if (_trainCar != null && _trainCar.trainset != null && _trainCar.trainset.cars != null)
			{
				List<TrainCar> cars = _trainCar.trainset.cars;
				for (int i = 0; i < cars.Count; i++)
				{
					TrainCar c = cars[i];
					if (c == null) continue;
					if (c.FrontBogie != null && c.FrontBogie.track != null) _selfOccupiedTracksScratch.Add(c.FrontBogie.track);
					if (c.RearBogie != null && c.RearBogie.track != null) _selfOccupiedTracksScratch.Add(c.RearBogie.track);
				}
			}
			_tracksToReleaseScratch.Clear();
			foreach (RailTrack rt in _reservedTracks)
			{
				if (rt == null || !_selfOccupiedTracksScratch.Contains(rt))
				{
					_tracksToReleaseScratch.Add(rt);
				}
			}
			for (int i = 0; i < _tracksToReleaseScratch.Count; i++)
			{
				RailTrack rt = _tracksToReleaseScratch[i];
				if (rt != null)
				{
					RailGraph.Instance.ReleaseTrackReservation(rt, this);
				}
				_reservedTracks.Remove(rt);
			}
		}

		// CRITICAL INVARIANT [AIE-26]: Immediately release forward DVSignals Signal Reservations, Corridor Tokens,
		// non-occupied track reservations, and forward Switch Locks when initiating Yield Reverse so the higher-priority
		// train can immediately align the contested switch and clear its Governing Signal.
		private void ReleaseForwardLocksAndSignalReservationsForYieldReverse()
		{
			ReleaseAllSignalReservations();
			if (GoverningSignal != null && SignalRegistry.GetEngineerHoldingSignalReservation(GoverningSignal) == this)
			{
				SignalRegistry.ClearDVSignalReservation(GoverningSignal);
			}
			if (ApproachingSignal != null && ApproachingSignal != GoverningSignal && SignalRegistry.GetEngineerHoldingSignalReservation(ApproachingSignal) == this)
			{
				SignalRegistry.ClearDVSignalReservation(ApproachingSignal);
			}
			ReleaseActiveCorridorToken();
			ReleaseNonOccupiedTrackReservations();
			if (SwitchController.Instance != null)
			{
				SwitchController.Instance.ReleaseAllLocksFor(this);
			}
		}

		private void ClearYieldReversePlanState()
		{
			_yieldReversePathTracks.Clear();
			_yieldReverseAvoidTracks.Clear();
			_trailingLoopMainlineStartIdx = 0;
			_yieldReverseTargetEngineer = null;
		}

		private bool IsJunctionOnYieldReversePath(Junction junction)
		{
			if (junction == null || _yieldReversePathTracks.Count < 2)
			{
				return false;
			}
			for (int i = 0; i < _yieldReversePathTracks.Count - 1; i++)
			{
				Junction sw;
				byte reqBranch;
				if (SignalRegistry.TryGetSwitchBetweenTracks(_yieldReversePathTracks[i], _yieldReversePathTracks[i + 1], out sw, out reqBranch) && sw == junction)
				{
					return true;
				}
			}
			return false;
		}

		private bool FindNearestTrailingPassingLoop(out Junction trailingSwitch, out byte sidingBranch, out RailTrack sidingTrack, out byte mainlineBranch)
		{
			trailingSwitch = null;
			sidingBranch = 0;
			sidingTrack = null;
			mainlineBranch = 0;
			_yieldReversePathTracks.Clear();
			_trailingLoopMainlineStartIdx = 0;

			if (CurrentPath != null && CurrentPath.Tracks != null && CurrentPathTrackIndex >= 0 && CurrentPathTrackIndex < CurrentPath.Tracks.Count)
			{
				float num = 0f;
				for (int num2 = CurrentPathTrackIndex; num2 >= 0; num2--)
				{
					RailTrack railTrack2 = CurrentPath.Tracks[num2];
					if (!(railTrack2 == null))
					{
						_yieldReversePathTracks.Add(railTrack2);
						if (railTrack2.curve != null)
						{
							num += railTrack2.curve.length;
							float accumulatedDist = num;
							if (accumulatedDist > 10000.0f)
							{
								break;
							}
						}
						RailTrack forwardNeighbor = (num2 + 1 < CurrentPath.Tracks.Count) ? CurrentPath.Tracks[num2 + 1] : null;
						RailTrack preferredOrigin = (num2 - 1 >= 0) ? CurrentPath.Tracks[num2 - 1] : null;
						bool skipInJunction = (forwardNeighbor != null && DoesJunctionConnectTrack(railTrack2.inJunction, forwardNeighbor))
							|| (num2 == CurrentPathTrackIndex && forwardNeighbor == null && TargetDirection < 0f);
						bool skipOutJunction = (forwardNeighbor != null && DoesJunctionConnectTrack(railTrack2.outJunction, forwardNeighbor))
							|| (num2 == CurrentPathTrackIndex && forwardNeighbor == null && TargetDirection >= 0f);
						if (!skipInJunction && CheckSwitchForPassingLoopBranch(railTrack2.inJunction, railTrack2, preferredOrigin, out sidingBranch, out sidingTrack, out mainlineBranch) && IsPassingLoopClear(sidingTrack))
						{
							trailingSwitch = railTrack2.inJunction;
							_trailingLoopMainlineBranch = mainlineBranch;
							_trailingLoopMainlineStartIdx = num2;
							_yieldReversePathTracks.Add(sidingTrack);
							AppendLoopContinuationTracks(trailingSwitch, railTrack2, sidingTrack, 65f, _yieldReversePathTracks);
							return true;
						}
						if (!skipOutJunction && CheckSwitchForPassingLoopBranch(railTrack2.outJunction, railTrack2, preferredOrigin, out sidingBranch, out sidingTrack, out mainlineBranch) && IsPassingLoopClear(sidingTrack))
						{
							trailingSwitch = railTrack2.outJunction;
							_trailingLoopMainlineBranch = mainlineBranch;
							_trailingLoopMainlineStartIdx = num2;
							_yieldReversePathTracks.Add(sidingTrack);
							AppendLoopContinuationTracks(trailingSwitch, railTrack2, sidingTrack, 65f, _yieldReversePathTracks);
							return true;
						}
					}
				}
			}

			// Fallback: bounded backward RailGraph walk when CurrentPath history was trimmed (e.g. CurrentPathTrackIndex == 0 after a reroute).
			_yieldReversePathTracks.Clear();
			RailTrack curTrack = CurrentTrack;
			if (curTrack == null || RailGraph.Instance == null || !RailGraph.Instance.IsInitialized)
			{
				return false;
			}
			RailEdge curEdge = RailGraph.Instance.GetEdge(curTrack);
			if (curEdge == null)
			{
				return false;
			}
			RailNode rearNode = (TargetDirection >= 0f) ? curEdge.FromNode : curEdge.ToNode;
			RailEdge prevEdge = curEdge;
			_yieldReversePathTracks.Add(curTrack);
			var visitedEdges = new HashSet<RailEdge> { curEdge };
			float walkedDist = curEdge.Length;
			for (int hop = 0; hop < 40 && rearNode != null && walkedDist <= 10000.0f; hop++)
			{
				if (rearNode.IsDeadEnd) break;
				if (rearNode.IsSwitch && rearNode.Junction != null)
				{
					if (CheckSwitchForPassingLoopBranch(rearNode.Junction, prevEdge.Track, null, out sidingBranch, out sidingTrack, out mainlineBranch) && IsPassingLoopClear(sidingTrack))
					{
						trailingSwitch = rearNode.Junction;
						_trailingLoopMainlineBranch = mainlineBranch;
						_trailingLoopMainlineStartIdx = Mathf.Max(0, CurrentPathTrackIndex);
						_yieldReversePathTracks.Add(sidingTrack);
						AppendLoopContinuationTracks(trailingSwitch, prevEdge.Track, sidingTrack, 65f, _yieldReversePathTracks);
						return true;
					}
				}
				RailEdge nextEdge = null;
				if (rearNode.IncidentEdges != null)
				{
					for (int e = 0; e < rearNode.IncidentEdges.Count; e++)
					{
						RailEdge cand = rearNode.IncidentEdges[e];
						if (cand == null || cand == prevEdge || visitedEdges.Contains(cand) || cand.Track == null || cand.IsGatedMilitaryTrack) continue;
						RailNode farNode = cand.GetOtherNode(rearNode);
						if (farNode == null || farNode.IsDeadEnd) continue;
						if (rearNode.IsSwitch && rearNode.Junction != null)
						{
							if (rearNode.IsTrailing(prevEdge) && rearNode.Junction.inBranch != null && rearNode.Junction.inBranch.track != cand.Track) continue;
							if (rearNode.IsFacing(prevEdge) && rearNode.Junction.inBranch != null && rearNode.Junction.inBranch.track == cand.Track) continue;
						}
						if (!IsPassingLoopClear(cand.Track)) continue;
						nextEdge = cand;
						break;
					}
				}
				if (nextEdge == null) break;
				visitedEdges.Add(nextEdge);
				_yieldReversePathTracks.Add(nextEdge.Track);
				walkedDist += nextEdge.Length;
				rearNode = nextEdge.GetOtherNode(rearNode);
				prevEdge = nextEdge;
			}
			_yieldReversePathTracks.Clear();
			return false;
		}

		private static bool DoesJunctionConnectTrack(Junction j, RailTrack targetTrack)
		{
			if (j == null || targetTrack == null)
			{
				return false;
			}
			if (j.inBranch != null && j.inBranch.track == targetTrack)
			{
				return true;
			}
			if (j.outBranches != null)
			{
				for (int i = 0; i < j.outBranches.Count; i++)
				{
					if (j.outBranches[i] != null && j.outBranches[i].track == targetTrack)
					{
						return true;
					}
				}
			}
			return false;
		}

		private bool FindNearestTrailingPassingLoop(out Junction trailingSwitch, out byte sidingBranch, out RailTrack sidingTrack)
		{
			byte mainlineBranch;
			return FindNearestTrailingPassingLoop(out trailingSwitch, out sidingBranch, out sidingTrack, out mainlineBranch);
		}

		private bool IsPassingLoopClear(RailTrack sidingTrack)
		{
			if (sidingTrack == null)
			{
				return false;
			}
			Trainset trainset = ((_trainCar != null) ? _trainCar.trainset : null);
			if (SignalRegistry.IsTrackOccupiedByPlayer(sidingTrack, trainset))
			{
				return false;
			}
			if (RailGraph.Instance != null && RailGraph.Instance.IsTrackOccupied(sidingTrack, null, trainset))
			{
				return false;
			}
			return true;
		}

		private float MeasureClearLoopBranchLength(Junction entrySwitch, RailTrack approachingTrack, RailTrack firstBranchTrack, float maxNeededMeters, List<RailTrack> outContinuationTracks = null, float continuationLimitMeters = 0f)
		{
			if (firstBranchTrack == null) return 0f;
			float firstLen = (firstBranchTrack.curve != null) ? firstBranchTrack.curve.length : 50f;
			if (RailGraph.Instance == null || !RailGraph.Instance.IsInitialized)
			{
				return firstLen;
			}
			RailEdge curEdge = RailGraph.Instance.GetEdge(firstBranchTrack);
			if (curEdge == null) return firstLen;
			RailEdge appEdge = (approachingTrack != null) ? RailGraph.Instance.GetEdge(approachingTrack) : null;
			RailNode entryNode = (appEdge != null) ? RailGraph.Instance.GetConnectingNode(appEdge, curEdge) : null;
			if (entryNode == null && entrySwitch != null)
			{
				if (curEdge.FromNode != null && curEdge.FromNode.Junction == entrySwitch) entryNode = curEdge.FromNode;
				else if (curEdge.ToNode != null && curEdge.ToNode.Junction == entrySwitch) entryNode = curEdge.ToNode;
			}
			if (entryNode == null) return curEdge.Length;

			float totalLen = curEdge.Length;
			RailNode walkNode = curEdge.GetOtherNode(entryNode);
			var visited = new HashSet<RailEdge> { curEdge };
			for (int hop = 0; hop < 20 && totalLen < maxNeededMeters && walkNode != null && !walkNode.IsDeadEnd; hop++)
			{
				RailEdge nextEdge = null;
				if (walkNode.IncidentEdges != null)
				{
					Vector3 inDir = RailGraph.GetIncomingVector(walkNode, curEdge);
					for (int e = 0; e < walkNode.IncidentEdges.Count; e++)
					{
						RailEdge cand = walkNode.IncidentEdges[e];
						if (cand == null || cand == curEdge || visited.Contains(cand) || cand.Track == null) continue;
						if (cand.IsGatedMilitaryTrack || _yieldReverseAvoidTracks.Contains(cand.Track)) continue;
						if ((cand.FromNode != null && cand.FromNode.IsDeadEnd) || (cand.ToNode != null && cand.ToNode.IsDeadEnd)) continue;
						if (!IsPassingLoopClear(cand.Track)) continue;
						bool isLoopOrDt = IsPassingLoopOrPairedDoubleTrack(cand, cand.Track);
						if (!isLoopOrDt && (walkNode.IsSwitch || cand.IsYardTrack || Pathfinder.IsIndustrialYardOrStorageTrack(cand.Track))) continue;
						if (Vector3.Dot(inDir, RailGraph.GetDepartingVector(walkNode, cand)) <= 0.2f) continue;
						nextEdge = cand;
						break;
					}
				}
				if (nextEdge == null) break;
				visited.Add(nextEdge);
				if (outContinuationTracks != null && totalLen < continuationLimitMeters && !outContinuationTracks.Contains(nextEdge.Track))
				{
					outContinuationTracks.Add(nextEdge.Track);
				}
				totalLen += nextEdge.Length;
				walkNode = nextEdge.GetOtherNode(walkNode);
				curEdge = nextEdge;
			}
			return totalLen;
		}

		private void AppendLoopContinuationTracks(Junction entrySwitch, RailTrack approachingTrack, RailTrack firstBranchTrack, float limitMeters, List<RailTrack> pathTracks)
		{
			if (pathTracks == null || firstBranchTrack == null) return;
			float firstLen = (firstBranchTrack.curve != null) ? firstBranchTrack.curve.length : 50f;
			if (firstLen >= limitMeters) return;
			MeasureClearLoopBranchLength(entrySwitch, approachingTrack, firstBranchTrack, limitMeters + 50f, pathTracks, limitMeters);
		}

		private bool CheckSwitchForPassingLoopBranch(Junction j, RailTrack approachingTrack, RailTrack preferredOriginTrack, out byte sidingBranch, out RailTrack sidingTrack, out byte mainlineBranch)
		{
			sidingBranch = 0;
			sidingTrack = null;
			mainlineBranch = 0;
			if (j == null || j.outBranches == null || j.outBranches.Count < 2)
			{
				return false;
			}
			bool isStemApproach = j.inBranch != null && j.inBranch.track == approachingTrack;
			if (!isStemApproach)
			{
				return false;
			}
			float requiredLoopLength = ConsistLengthMeters + 45.0f;
			int bestScore = int.MinValue;
			byte bestBranch = 0;
			RailTrack bestTrack = null;
			byte avoidedBranchIdx = 255;

			for (byte b3 = 0; b3 < j.outBranches.Count; b3 = (byte)(b3 + 1))
			{
				Junction.Branch branch = j.outBranches[b3];
				if (branch == null || branch.track == null)
				{
					continue;
				}
				RailTrack bTrack = branch.track;
				bool isAvoided = _yieldReverseAvoidTracks.Contains(bTrack);
				if (isAvoided && avoidedBranchIdx == 255)
				{
					avoidedBranchIdx = b3;
				}
				if (!IsPassingLoopClear(bTrack))
				{
					continue;
				}
				RailEdge bEdge = (RailGraph.Instance != null && RailGraph.Instance.IsInitialized) ? RailGraph.Instance.GetEdge(bTrack) : null;
				// CRITICAL INVARIANT [FLT-11, AIE-26]: Never Yield Reverse into gated military tracks or dead-end stubs.
				if (bEdge != null)
				{
					if (bEdge.IsGatedMilitaryTrack) continue;
					if ((bEdge.FromNode != null && bEdge.FromNode.IsDeadEnd) || (bEdge.ToNode != null && bEdge.ToNode.IsDeadEnd)) continue;
				}
				bool isDedicatedLoop = Pathfinder.IsPassingLoopTrack(bTrack)
					|| (bEdge != null && bEdge.IsPassingLoop)
					|| (bTrack.name != null && (bTrack.name.IndexOf("siding", StringComparison.OrdinalIgnoreCase) >= 0 || bTrack.name.IndexOf("loop", StringComparison.OrdinalIgnoreCase) >= 0));
				bool isPairedDoubleTrack = IsPairedDoubleTrackEdge(bEdge);
				if (!isDedicatedLoop && Pathfinder.IsIndustrialYardOrStorageTrack(bTrack))
				{
					continue;
				}

				float clearLoopLen = MeasureClearLoopBranchLength(j, approachingTrack, bTrack, requiredLoopLength);
				if (clearLoopLen < requiredLoopLength)
				{
					continue;
				}

				bool isPlayerSigReserved = SignalRegistry.IsTrackReservedByPlayerSignal(bTrack);
				bool isPreferredOrigin = (preferredOriginTrack != null && bTrack == preferredOriginTrack);
				int score;
				if (!isPlayerSigReserved && !isAvoided)
				{
					if (isPairedDoubleTrack)
					{
						score = isPreferredOrigin ? 115 : 95;
					}
					else if (isDedicatedLoop)
					{
						score = isPreferredOrigin ? 110 : 100;
					}
					else
					{
						// Stem approach fallback to clear non-dead-end alternate branch
						score = isPreferredOrigin ? 50 : 40;
					}
				}
				else if (!isAvoided && isPlayerSigReserved)
				{
					score = 10;
				}
				else
				{
					// Do not reverse onto the conflicting Worker Train's planned branch when avoidable
					continue;
				}

				if (score > bestScore)
				{
					bestScore = score;
					bestBranch = b3;
					bestTrack = bTrack;
				}
			}

			if (bestTrack != null)
			{
				sidingBranch = bestBranch;
				sidingTrack = bestTrack;
				if (avoidedBranchIdx != 255 && avoidedBranchIdx != sidingBranch)
				{
					mainlineBranch = avoidedBranchIdx;
				}
				else
				{
					mainlineBranch = (byte)((sidingBranch == 0) ? 1u : 0u);
				}
				return true;
			}
			return false;
		}

		private Vector3 GetTrailingCarPosition()
		{
			if (_trainCar == null)
			{
				return Vector3.zero;
			}
			// CRITICAL INVARIANT [AIE-04, WRK-13]: Always resolve the true tail car opposite the lead locomotive
			// (after a Run-Around, _trainCar may sit at index Count - 1 or an interior MU index rather than index 0).
			TrainCar tailCar = GetConsistTailCar();
			if (tailCar != null)
			{
				return tailCar.transform.position;
			}
			return _trainCar.transform.position;
		}

		private bool IsAnyCarOnTrack(RailTrack trk)
		{
			if (trk == null || _trainCar == null || _trainCar.trainset == null || _trainCar.trainset.cars == null)
			{
				return false;
			}
			List<TrainCar> cars = _trainCar.trainset.cars;
			for (int i = 0; i < cars.Count; i++)
			{
				TrainCar trainCar = cars[i];
				if (!(trainCar == null))
				{
					if (trainCar.FrontBogie != null && trainCar.FrontBogie.track == trk)
					{
						return true;
					}
					if (trainCar.RearBogie != null && trainCar.RearBogie.track == trk)
					{
						return true;
					}
				}
			}
			return false;
		}

		// CRITICAL INVARIANT [AIE-12]: Dynamic Detour Direct Path Adoption & Recalculation Exit Gate
		private bool RecalculateRouteToDestination(bool allowAsync = false)
		{
			if (CurrentTrack == null || RailGraph.Instance == null || !RailGraph.Instance.IsInitialized)
			{
				return false;
			}
			RailTrack railTrack = ((CurrentPath != null && CurrentPath.Tracks != null && CurrentPath.Tracks.Count > 0) ? CurrentPath.Tracks[CurrentPath.Tracks.Count - 1] : null);
			if (railTrack == null && !string.IsNullOrEmpty(DestinationTrackName))
			{
				railTrack = RailGraph.Instance.GetTrackByName(DestinationTrackName);
			}
			if (railTrack == null || railTrack == CurrentTrack)
			{
				return false;
			}
			PathfinderOptions pathfinderOptions = new PathfinderOptions();
			pathfinderOptions.Requester = this;
			pathfinderOptions.RequesterTrainset = ((_trainCar != null) ? _trainCar.trainset : null);
			pathfinderOptions.PreventPlayerOvertake = false;
			pathfinderOptions.AvoidOccupiedTracks = true;
			pathfinderOptions.StrictlyAvoidOccupied = true;
			PathfinderOptions options = pathfinderOptions;
			Pathfinder pathfinder = new Pathfinder(RailGraph.Instance);
			bool flag = TargetDirection >= 0f;
			if (_trainCar != null && _trainCar.FrontBogie != null && _trainCar.RearBogie != null && _trainCar.FrontBogie.traveller != null && _trainCar.RearBogie.traveller != null && _trainCar.FrontBogie.track == _trainCar.RearBogie.track)
			{
				flag = _trainCar.FrontBogie.traveller.Span >= _trainCar.RearBogie.traveller.Span;
				if (_ambientLockedReverser < 0f)
				{
					flag = !flag;
				}
			}
			string text = null;
			string text2 = null;
			RailPath path;
			if (allowAsync)
			{
				text = BuildRerouteKey("RCF", CurrentTrack, null, railTrack, flag);
				if (!TryGetAsyncReroute(text, CurrentTrack, railTrack, flag, options, out path))
				{
					_reroutePending = true;
					return false;
				}
				if (!IsWorkerDriven && (path == null || !path.IsValid || path.Tracks == null || path.Tracks.Count <= 1))
				{
					text2 = BuildRerouteKey("RCB", CurrentTrack, null, railTrack, !flag);
					if (!TryGetAsyncReroute(text2, CurrentTrack, railTrack, !flag, options, out path))
					{
						_reroutePending = true;
						return false;
					}
				}
				if (path == null || !path.IsValid || path.Tracks == null || path.Tracks.Count <= 1)
				{
					if (text != null)
					{
						_consumedRerouteKeys.Remove(text);
					}
					if (text2 != null)
					{
						_consumedRerouteKeys.Remove(text2);
					}
				}
			}
			else
			{
				path = pathfinder.FindPath(CurrentTrack, railTrack, flag, options);
				if (!IsWorkerDriven && (path == null || !path.IsValid || path.Tracks == null || path.Tracks.Count <= 1))
				{
					path = pathfinder.FindPath(CurrentTrack, railTrack, !flag, options);
				}
			}
			if (path != null && path.IsValid && path.Tracks != null && path.Tracks.Count > 1)
			{
				CurrentPath = path;
				CurrentPathTrackIndex = 0;
				if (!IsWorkerDriven)
				{
					_ambientLockedReverser = 0f;
				}
				_upcomingTracks.Clear();
				for (int i = 0; i < CurrentPath.Tracks.Count; i++)
				{
					_upcomingTracks.Add(CurrentPath.Tracks[i]);
				}
				return true;
			}
			return false;
		}

		private void ClearRightHandRealignState()
		{
			_rightHandRealignTask = null;
			_rightHandRealignAnchorIndex = -1;
			_rightHandRealignAnchorTrack = null;
			_rightHandRealignDestTrack = null;
			_rightHandRealignBaselineWrongEdges = 0;
			_rightHandRealignBaselineWrongMeters = 0f;
			_rightHandRealignCooldown = 8f;
		}

		private static void MeasureWrongWayCorridorUsage(RailPath path, int startEdgeIndex, out int wrongEdges, out float wrongMeters)
		{
			wrongEdges = 0;
			wrongMeters = 0f;
			if (path == null || path.Edges == null || path.Nodes == null || path.Nodes.Count != path.Edges.Count + 1)
				return;

			int fromIdx = Mathf.Max(0, startEdgeIndex);
			for (int i = fromIdx; i < path.Edges.Count; i++)
			{
				RailEdge e = path.Edges[i];
				if (e == null || !e.IsDoubleTrackMainline || e.ParallelEdge == null || e.IsIndustrialYardOrStorageTrack)
					continue;
				bool fwd = e.IsForward(path.Nodes[i], path.Nodes[i + 1]);
				if (!e.IsRightHandInDirection(fwd))
				{
					wrongEdges++;
					wrongMeters += e.Length;
				}
			}
		}

		// CRITICAL INVARIANT [RGR-07] & [AIE-12] & [AIE-16] & [WRK-02] & [WRK-10]:
		// Background-async right-hand corridor re-alignment anchored >= max(250m, stopDist + 100m) ahead so switches within
		// braking/locking distance are never disturbed and Worker explicit/auto destination tracks & pulling heading stay invariant.
		private void TryRightHandCorridorRealignment(RailTrack curTrack, float dt)
		{
			if (_trainCar == null || curTrack == null || RailGraph.Instance == null || !RailGraph.Instance.IsInitialized)
				return;

			if (_parkedStateLatched || HasArrivedAtDestination || IsPermanentlyStalled || _isEmergencyStop ||
			    State == EngineState.TerminusStop || State == EngineState.StationHold || State == EngineState.CoPilotStandby ||
			    _isHoldingForCorridor || _isHoldingInMultiTrack || _isHoldingAtLoop ||
			    _isApproachStaging || _isWorkerApproachStaging || IsStationDestination ||
			    _isOnSightShuntingMode || IsIntentionalReverseActive ||
			    _yieldReverseStage != YieldReverseStage.None || _offRouteRecoveryStage != OffRouteRecoveryStage.None ||
			    _playerYieldWaitTimer > 0f || _reroutePending || _rerouteTask != null ||
			    DistanceToDestination <= 600f)
			{
				if (_rightHandRealignTask != null) _rightHandRealignTask = null;
				return;
			}

			if (CurrentPath == null || !CurrentPath.IsValid || CurrentPath.Tracks == null || CurrentPath.Edges == null || CurrentPath.Nodes == null ||
			    CurrentPath.Tracks.Count <= 2 || CurrentPath.Edges.Count != CurrentPath.Tracks.Count || CurrentPath.Nodes.Count != CurrentPath.Edges.Count + 1 ||
			    CurrentPathTrackIndex < 0 || CurrentPathTrackIndex >= CurrentPath.Tracks.Count || CurrentPath.Tracks[CurrentPathTrackIndex] != curTrack)
			{
				_rightHandRealignTask = null;
				return;
			}

			float safeAnchorLeadDist = Mathf.Max(250f, CalculateStoppingDistance() + 100f);

			if (_rightHandRealignTask != null)
			{
				if (!_rightHandRealignTask.IsCompleted)
					return;

				RailPath subPath = (_rightHandRealignTask.Status == TaskStatus.RanToCompletion) ? _rightHandRealignTask.Result : null;
				_rightHandRealignTask = null;
				_rightHandRealignCooldown = 15f;

				int anchorIdx = _rightHandRealignAnchorIndex;
				RailTrack anchorTrack = _rightHandRealignAnchorTrack;
				RailTrack destTrack = _rightHandRealignDestTrack;
				if (subPath == null || !subPath.IsValid || subPath.Tracks == null || subPath.Tracks.Count < 2 ||
				    anchorTrack == null || destTrack == null || anchorIdx < CurrentPathTrackIndex || anchorIdx >= CurrentPath.Tracks.Count - 1 ||
				    CurrentPath.Tracks[anchorIdx] != anchorTrack || CurrentPath.Tracks[CurrentPath.Tracks.Count - 1] != destTrack ||
				    subPath.Tracks[0] != anchorTrack || subPath.Tracks[subPath.Tracks.Count - 1] != destTrack)
				{
					return;
				}

				// Confirm anchorTrack exit still sits beyond braking/locking horizon before committing any downstream switch change.
				double leadSpan = (_trainCar.FrontBogie != null && _trainCar.FrontBogie.traveller != null) ? _trainCar.FrontBogie.traveller.Span : 0.0;
				float curTrackLen = (curTrack.curve != null) ? curTrack.curve.length : 100f;
				float distToAnchorExit = (TargetDirection >= 0f) ? Mathf.Max(0f, curTrackLen - (float)leadSpan) : Mathf.Max(0f, (float)leadSpan);
				for (int i = CurrentPathTrackIndex + 1; i <= anchorIdx; i++)
				{
					RailTrack tMid = CurrentPath.Tracks[i];
					distToAnchorExit += (tMid != null && tMid.curve != null) ? tMid.curve.length : 100f;
				}
				if (distToAnchorExit < safeAnchorLeadDist)
					return;

				int curWrongEdges;
				float curWrongMeters;
				MeasureWrongWayCorridorUsage(CurrentPath, anchorIdx, out curWrongEdges, out curWrongMeters);
				int subWrongEdges;
				float subWrongMeters;
				MeasureWrongWayCorridorUsage(subPath, 0, out subWrongEdges, out subWrongMeters);

				if (subWrongEdges >= curWrongEdges && subWrongMeters + 40f >= curWrongMeters)
					return;

				// Reject subPaths that re-enter current/rear consist or prefix tracks (cycle) or flip travel direction at the splice boundary.
				int cycleCheckStart = Mathf.Max(0, CurrentPathTrackIndex - 2);
				for (int p = cycleCheckStart; p < anchorIdx; p++)
				{
					RailTrack prefixTrack = CurrentPath.Tracks[p];
					if (prefixTrack != null && subPath.Tracks.Contains(prefixTrack))
						return;
				}

				int prefixLen = Mathf.Max(0, anchorIdx - CurrentPathTrackIndex);
				var stitchedTracks = new List<RailTrack>(prefixLen + subPath.Tracks.Count);
				for (int p = CurrentPathTrackIndex; p < anchorIdx; p++)
				{
					stitchedTracks.Add(CurrentPath.Tracks[p]);
				}
				for (int s = 0; s < subPath.Tracks.Count; s++)
				{
					stitchedTracks.Add(subPath.Tracks[s]);
				}

				RailPath stitched = new Pathfinder(RailGraph.Instance).BuildPathFromTracks(stitchedTracks);
				if (stitched == null || !stitched.IsValid || stitched.Tracks == null || stitched.Tracks.Count < 2 ||
				    stitched.Edges == null || stitched.Nodes == null || stitched.Nodes.Count != stitched.Edges.Count + 1 ||
				    stitched.Tracks[0] != curTrack ||
				    stitched.Tracks[stitched.Tracks.Count - 1] != destTrack)
				{
					return;
				}

				bool curFwdNow = CurrentPath.Edges[CurrentPathTrackIndex].IsForward(CurrentPath.Nodes[CurrentPathTrackIndex], CurrentPath.Nodes[CurrentPathTrackIndex + 1]);
				bool newFwdNow = stitched.Edges[0].IsForward(stitched.Nodes[0], stitched.Nodes[1]);
				if (curFwdNow != newFwdNow)
					return;

				for (int k = 0; k < stitched.Edges.Count - 1; k++)
				{
					RailEdge eA = stitched.Edges[k];
					RailEdge eB = stitched.Edges[k + 1];
					RailNode joinNode = stitched.Nodes[k + 1];
					if (eA == null || eB == null || joinNode == null) return;
					Vector3 inV = RailGraph.GetIncomingVector(joinNode, eA);
					Vector3 outV = RailGraph.GetDepartingVector(joinNode, eB);
					if (Vector3.Dot(inV, outV) <= 0.2f) return;
				}

				CurrentPath = stitched;
				CurrentPathTrackIndex = 0;
				_upcomingTracks.Clear();
				for (int i = 0; i < CurrentPath.Tracks.Count; i++)
				{
					_upcomingTracks.Add(CurrentPath.Tracks[i]);
				}
				if (Main.IsDebugLoggingEnabled)
				{
					Main.LogDebug(string.Format("[AITraffic] Right-Hand Realignment: '{0}' re-aligned back to right-hand corridor at anchor '{1}' (wrong-way {2:F0}m -> {3:F0}m).",
						LocoId, anchorTrack.name, curWrongMeters, subWrongMeters));
				}
				return;
			}

			_rightHandRealignCooldown -= dt;
			if (_rightHandRealignCooldown > 0f)
				return;

			int checkCurWrongEdges;
			float checkCurWrongMeters;
			MeasureWrongWayCorridorUsage(CurrentPath, CurrentPathTrackIndex, out checkCurWrongEdges, out checkCurWrongMeters);
			if (checkCurWrongEdges == 0)
			{
				_rightHandRealignCooldown = 6f;
				return;
			}

			double fSpan = (_trainCar.FrontBogie != null && _trainCar.FrontBogie.traveller != null) ? _trainCar.FrontBogie.traveller.Span : 0.0;
			float firstLen = (curTrack.curve != null) ? curTrack.curve.length : 100f;
			float accumDist = (TargetDirection >= 0f) ? Mathf.Max(0f, firstLen - (float)fSpan) : Mathf.Max(0f, (float)fSpan);

			int candidateAnchorIdx = -1;
			for (int idx = CurrentPathTrackIndex; idx < CurrentPath.Tracks.Count - 2; idx++)
			{
				if (idx > CurrentPathTrackIndex)
				{
					RailTrack tSeg = CurrentPath.Tracks[idx];
					accumDist += (tSeg != null && tSeg.curve != null) ? tSeg.curve.length : 100f;
				}
				if (accumDist >= safeAnchorLeadDist)
				{
					candidateAnchorIdx = idx;
					break;
				}
			}

			if (candidateAnchorIdx < 0 || candidateAnchorIdx >= CurrentPath.Tracks.Count - 2)
			{
				_rightHandRealignCooldown = 6f;
				return;
			}

			int anchorWrongEdges;
			float anchorWrongMeters;
			MeasureWrongWayCorridorUsage(CurrentPath, candidateAnchorIdx, out anchorWrongEdges, out anchorWrongMeters);
			if (anchorWrongEdges == 0)
			{
				_rightHandRealignCooldown = 6f;
				return;
			}

			RailTrack cAnchorTrack = CurrentPath.Tracks[candidateAnchorIdx];
			RailTrack cDestTrack = CurrentPath.Tracks[CurrentPath.Tracks.Count - 1];
			RailEdge cAnchorEdge = CurrentPath.Edges[candidateAnchorIdx];
			if (cAnchorTrack == null || cDestTrack == null || cAnchorEdge == null || cAnchorTrack == cDestTrack)
			{
				_rightHandRealignCooldown = 10f;
				return;
			}

			bool anchorForward = cAnchorEdge.IsForward(CurrentPath.Nodes[candidateAnchorIdx], CurrentPath.Nodes[candidateAnchorIdx + 1]);
			var realignOpts = new PathfinderOptions
			{
				Requester = this,
				RequesterTrainset = _trainCar.trainset,
				PreferSpeedOverDistance = true,
				AvoidOccupiedTracks = true,
				StrictlyAvoidOccupied = true,
				AvoidReservedTracks = true,
				StrictlyAvoidReserved = false,
				PreventPlayerOvertake = false,
				ConsistLength = ConsistLengthMeters,
				MaxSearchDistance = 5000000f
			};

			_rightHandRealignAnchorIndex = candidateAnchorIdx;
			_rightHandRealignAnchorTrack = cAnchorTrack;
			_rightHandRealignDestTrack = cDestTrack;
			_rightHandRealignBaselineWrongEdges = anchorWrongEdges;
			_rightHandRealignBaselineWrongMeters = anchorWrongMeters;
			_rightHandRealignCooldown = 15f;
			_rightHandRealignTask = Pathfinder.FindPathAsync(cAnchorTrack, cDestTrack, anchorForward, realignOpts);
		}

		private void ApplyClosedLoopReverseControl(float targetReverseSpeedKmh, float dt)
		{
			TargetSpeedKmh = targetReverseSpeedKmh;
			float num = ((_ambientLockedReverser != 0f) ? (0f - _ambientLockedReverser) : (0f - TargetDirection));
			if (num == 0f)
			{
				num = -1f;
			}
			_desiredReverser = num;
			_commandedReverser = num;
			float obstDist;
			if (IsRearRollbackPathObstructed(out obstDist) && obstDist < 30f)
			{
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_commandedTrainBrake = 1f;
				_commandedIndependentBrake = 0f;
				return;
			}
			if (Mathf.Abs(_currentReverser - _commandedReverser) > 0.1f)
			{
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_commandedTrainBrake = Mathf.Max(_commandedTrainBrake, 0.6f);
				_commandedIndependentBrake = 0f;
				return;
			}
			float currentSpeedKmh = CurrentSpeedKmh;
			if (currentSpeedKmh > targetReverseSpeedKmh + 1.5f)
			{
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				float num2 = currentSpeedKmh - targetReverseSpeedKmh;
				float target = Mathf.Clamp(num2 * 0.1f, 0.25f, 0.75f);
				_commandedTrainBrake = Mathf.MoveTowards(_commandedTrainBrake, target, 0.6f * dt);
				_commandedIndependentBrake = 0f;
			}
			else if (currentSpeedKmh > targetReverseSpeedKmh - 1f)
			{
				_commandedTrainBrake = Mathf.MoveTowards(_commandedTrainBrake, 0f, 0.5f * dt);
				_commandedIndependentBrake = 0f;
				_commandedThrottle = Mathf.MoveTowards(_commandedThrottle, 0.1f, 0.15f * dt);
				_rampThrottle = _commandedThrottle;
			}
			else
			{
				_commandedTrainBrake = Mathf.MoveTowards(_commandedTrainBrake, 0f, 0.8f * dt);
				_commandedIndependentBrake = 0f;
				float target2 = ((currentSpeedKmh < 3f) ? 0.35f : 0.25f);
				_commandedThrottle = Mathf.MoveTowards(_commandedThrottle, target2, 0.2f * dt);
				_rampThrottle = _commandedThrottle;
			}
		}

		private void UpdateYieldReverseProtocol(float dt)
		{
			if (_yieldReverseStage == YieldReverseStage.None)
			{
				return;
			}
			switch (_yieldReverseStage)
			{
			// CRITICAL INVARIANT [AIE-13]: SingleTrackReverse HaltAndYield
			case YieldReverseStage.HaltAndYield:
				TargetSpeedKmh = 0f;
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_commandedTrainBrake = 1f;
				_commandedIndependentBrake = 0f;
				if (CurrentSpeedKmh < 0.2f)
				{
					_commandedIndependentBrake = 1f;
					_yieldReverseTimer = 0f;
					_yieldReverseStage = YieldReverseStage.SoundingHorn;
					if (Main.IsDebugLoggingEnabled)
					{
						Main.LogDebug(string.Format("[AITraffic] Train '{0}' stopped and yielded on single track. Sounding reverse horn bursts.", LocoId));
					}
				}
				break;
			// CRITICAL INVARIANT [AIE-13]: SingleTrackReverse SoundingHorn
			case YieldReverseStage.SoundingHorn:
			{
				_yieldReverseTimer += dt;
				float reverseProtocolTimer = _yieldReverseTimer;
				if (reverseProtocolTimer < 2f)
				{
					if (_controlsOverrider != null && _controlsOverrider.Horn != null)
					{
						_controlsOverrider.Horn.Set(1f);
					}
					break;
				}
				if (reverseProtocolTimer < 3f)
				{
					if (_controlsOverrider != null && _controlsOverrider.Horn != null)
					{
						_controlsOverrider.Horn.Set(0f);
					}
					break;
				}
				if (reverseProtocolTimer < 5f)
				{
					if (_controlsOverrider != null && _controlsOverrider.Horn != null)
					{
						_controlsOverrider.Horn.Set(1f);
					}
					break;
				}
				if (reverseProtocolTimer < 6f)
				{
					if (_controlsOverrider != null && _controlsOverrider.Horn != null)
					{
						_controlsOverrider.Horn.Set(0f);
					}
					break;
				}
				if (reverseProtocolTimer < 8f)
				{
					if (_controlsOverrider != null && _controlsOverrider.Horn != null)
					{
						_controlsOverrider.Horn.Set(1f);
					}
					break;
				}
				if (_controlsOverrider != null && _controlsOverrider.Horn != null)
				{
					_controlsOverrider.Horn.Set(0f);
				}
				_yieldReverseStage = YieldReverseStage.SettingLights;
				break;
			}
			case YieldReverseStage.SettingLights:
				if (_controlsOverrider != null)
				{
					if (_controlsOverrider.HeadlightsFront != null)
					{
						_controlsOverrider.HeadlightsFront.Set(0f);
					}
					if (_controlsOverrider.HeadlightsRear != null)
					{
						_controlsOverrider.HeadlightsRear.Set(1f);
					}
				}
				ReleaseForwardLocksAndSignalReservationsForYieldReverse();
				if (_trailingLoopSwitch == null || _trailingLoopTrack == null || !IsPassingLoopClear(_trailingLoopTrack) || _yieldReversePathTracks.Count == 0)
				{
					FindNearestTrailingPassingLoop(out _trailingLoopSwitch, out _trailingLoopBranch, out _trailingLoopTrack, out _trailingLoopMainlineBranch);
				}
				_yieldReverseStage = YieldReverseStage.ReversingToPassingLoop;
				_yieldReverseTimer = 0f;
				break;
			// CRITICAL INVARIANT [AIE-13]: ReversingToPassingLoop stall-only reverse timer
			case YieldReverseStage.ReversingToPassingLoop:
				if (CurrentSpeedKmh < 1.0f)
				{
					_yieldReverseTimer += dt;
				}
				else
				{
					_yieldReverseTimer = 0f;
				}
				if (_yieldReverseTimer > 120f)
				{
					if (Main.ModEntry != null && Main.ModEntry.Logger != null)
					{
						Main.ModEntry.Logger.Warning(string.Format("[AITraffic] Train '{0}' Yield Reverse to Passing Loop stalled for {1:F0}s. Securing train at terminus stop.", LocoId, _yieldReverseTimer));
					}
					_yieldReverseStage = YieldReverseStage.None;
					_yieldReverseTimer = 0f;
					ClearYieldReversePlanState();
					EnterTerminusStop();
					break;
				}
				ApplyClosedLoopReverseControl(15f, dt);
				if (SwitchController.Instance != null)
				{
					Vector3 trailingCarPosition = GetTrailingCarPosition();
					if (_yieldReversePathTracks.Count >= 2)
					{
						for (int rp = 0; rp < _yieldReversePathTracks.Count - 1; rp++)
						{
							Junction pathSw;
							byte pathBranch;
							if (SignalRegistry.TryGetSwitchBetweenTracks(_yieldReversePathTracks[rp], _yieldReversePathTracks[rp + 1], out pathSw, out pathBranch) && pathSw != null && pathSw != _trailingLoopSwitch)
							{
								if (Vector3.Distance(trailingCarPosition, pathSw.transform.position) < 120f)
								{
									SwitchController.Instance.RequestSwitchAlignment(pathSw, pathBranch, this);
								}
							}
						}
					}
					if (_trailingLoopSwitch != null)
					{
						Vector3 position = _trailingLoopSwitch.transform.position;
						float num = Vector3.Distance(trailingCarPosition, position);
						if (num < 120f)
						{
							SwitchController.Instance.RequestSwitchAlignment(_trailingLoopSwitch, _trailingLoopBranch, this);
						}
					}
				}
				if (_trailingLoopSwitch != null)
				{
					if (_trailingLoopTrack != null && IsAnyCarOnTrack(_trailingLoopTrack))
					{
						_yieldReverseStage = YieldReverseStage.DuckingIntoPassingLoop;
						_yieldReverseTimer = 0f;
					}
				}
				else if (CurrentTrack != null && (Pathfinder.IsPassingLoopTrack(CurrentTrack) || IsPairedDoubleTrackEdge(RailGraph.Instance != null ? RailGraph.Instance.GetEdge(CurrentTrack) : null) || CurrentTrack.name.IndexOf("siding", StringComparison.OrdinalIgnoreCase) >= 0))
				{
					_yieldReverseStage = YieldReverseStage.DuckingIntoPassingLoop;
					_yieldReverseTimer = 0f;
				}
				break;
			case YieldReverseStage.DuckingIntoPassingLoop:
			{
				if (CurrentSpeedKmh < 1f)
				{
					_yieldReverseTimer += dt;
				}
				else
				{
					_yieldReverseTimer = 0f;
				}
				if (_yieldReverseTimer > 120f)
				{
					if (Main.ModEntry != null && Main.ModEntry.Logger != null)
					{
						Main.ModEntry.Logger.Warning(string.Format("[AITraffic] Train '{0}' ducking into Passing Loop timed out after {1:F0}s. Securing train in Passing Loop.", LocoId, _yieldReverseTimer));
					}
					_yieldReverseStage = YieldReverseStage.SecuredInPassingLoop;
					_yieldReverseTimer = 0f;
					break;
				}
				bool flag5 = false;
				float duckTargetSpeedKmh = 10f;
				if (_trailingLoopSwitch != null)
				{
					RailTrack railTrack3 = null;
					if (_trailingLoopSwitch.outBranches != null && _trailingLoopMainlineBranch < _trailingLoopSwitch.outBranches.Count)
					{
						Junction.Branch branch = _trailingLoopSwitch.outBranches[_trailingLoopMainlineBranch];
						if (branch != null)
						{
							railTrack3 = branch.track;
						}
					}
					RailTrack railTrack4 = ((_trailingLoopSwitch.inBranch != null && _trailingLoopSwitch.inBranch.track != _trailingLoopTrack) ? _trailingLoopSwitch.inBranch.track : null);
					RailTrack railTrack5 = ((_trainCar != null && _trainCar.FrontBogie != null) ? _trainCar.FrontBogie.track : null);
					RailTrack railTrack6 = ((_trainCar != null && _trainCar.RearBogie != null) ? _trainCar.RearBogie.track : null);
					bool flag6 = railTrack5 != null && railTrack6 != null && railTrack5 != railTrack3 && railTrack6 != railTrack3 && railTrack5 != railTrack4 && railTrack6 != railTrack4;
					// CRITICAL INVARIANT [AIE-26]: Check only forward/single-track CurrentPath tracks from _trailingLoopMainlineStartIdx onward
					// so backing into a multi-spline Double-Track Corridor or Passing Loop behind _trailingLoopSwitch does not self-block clearance.
					if (flag6 && CurrentPath != null && CurrentPath.Tracks != null)
					{
						int mainlineStartIdx = Mathf.Clamp(_trailingLoopMainlineStartIdx, 0, CurrentPath.Tracks.Count);
						for (int j = mainlineStartIdx; j < CurrentPath.Tracks.Count; j++)
						{
							RailTrack railTrack7 = CurrentPath.Tracks[j];
							if (!(railTrack7 == null) && !(railTrack7 == _trailingLoopTrack) && (railTrack5 == railTrack7 || railTrack6 == railTrack7 || IsAnyCarOnTrack(railTrack7)))
							{
								flag6 = false;
								break;
							}
						}
					}
					Vector3 a2 = ((_trainCar != null) ? _trainCar.transform.position : Vector3.zero);
					Vector3 position = _trailingLoopSwitch.transform.position;
					float num2 = Vector3.Distance(a2, position);
					float closestLocoBogieDist = num2;
					if (_trainCar != null)
					{
						if (_trainCar.FrontBogie != null && _trainCar.RearBogie != null)
						{
							closestLocoBogieDist = Mathf.Min(
								Vector3.Distance(_trainCar.FrontBogie.transform.position, position),
								Vector3.Distance(_trainCar.RearBogie.transform.position, position));
						}
						else if (_trainCar.FrontBogie != null)
						{
							closestLocoBogieDist = Vector3.Distance(_trainCar.FrontBogie.transform.position, position);
						}
						else if (_trainCar.RearBogie != null)
						{
							closestLocoBogieDist = Vector3.Distance(_trainCar.RearBogie.transform.position, position);
						}
					}
					if (flag6 && closestLocoBogieDist >= 30f)
					{
						duckTargetSpeedKmh = 5f;
					}
					bool flag7 = (railTrack3 != null && IsAnyCarOnTrack(railTrack3)) || (railTrack4 != null && IsAnyCarOnTrack(railTrack4));
					Trainset requesterTrainset = ((_trainCar != null) ? _trainCar.trainset : null);
					TrainCar occCar;
					Trainset reqTrainset = requesterTrainset;
					// CRITICAL INVARIANT [AIE-12]: Passing Loop reverse clearance (>= 42m closest loco bogie, >= 50m center to clear 35m Frog Zone)
					bool flag = SwitchController.IsSwitchPhysicallyOccupied(_trailingLoopSwitch, out occCar, reqTrainset);
					bool flag8 = GoverningSignal == null || DistanceToGoverningSignal > 65f || DistanceToGoverningSignal >= 5f;
					bool signalClearanceMet = flag8;
					if (GoverningSignal != null && DistanceToGoverningSignal < 5f && num2 < 60f)
					{
						flag8 = false;
					}
					if (flag6 && num2 >= 50f && closestLocoBogieDist >= 42f && !flag7 && !flag && (flag8 || num2 >= 60f))
					{
						flag5 = true;
					}
				}
				else
				{
					flag5 = CurrentSpeedKmh < 1f;
				}
				ApplyClosedLoopReverseControl(duckTargetSpeedKmh, dt);
				if (flag5)
				{
					_yieldReverseStage = YieldReverseStage.SecuredInPassingLoop;
					_yieldReverseTimer = 0f;
				}
				break;
			}
			case YieldReverseStage.SecuredInPassingLoop:
			{
				TargetSpeedKmh = 0f;
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_commandedTrainBrake = 1f;
				_commandedIndependentBrake = ((CurrentSpeedKmh < 0.2f) ? 1f : 0f);
				if (CurrentSpeedKmh < 0.2f && _controlsOverrider != null && _controlsOverrider.Handbrake != null)
				{
					_controlsOverrider.Handbrake.Set(1f);
				}
				ReleaseActiveCorridorToken();
				ReleaseNonOccupiedTrackReservations();
				if (_reservedDVSignals.Count > 0)
				{
					ReleaseAllSignalReservations();
				}
				State = EngineState.Idle;
				RailTrack railTrack = null;
				if (_trailingLoopSwitch != null && _trailingLoopSwitch.outBranches != null && _trailingLoopMainlineBranch < _trailingLoopSwitch.outBranches.Count)
				{
					Junction.Branch branch = _trailingLoopSwitch.outBranches[_trailingLoopMainlineBranch];
					if (branch != null)
					{
						railTrack = branch.track;
					}
				}
				RailTrack railTrack2 = ((_trailingLoopSwitch != null && _trailingLoopSwitch.inBranch != null && _trailingLoopSwitch.inBranch.track != _trailingLoopTrack) ? _trailingLoopSwitch.inBranch.track : null);
				if (_trailingLoopSwitch != null && SwitchController.Instance != null)
				{
					Trainset requesterTrainset = ((_trainCar != null) ? _trainCar.trainset : null);
					TrainCar occupyingCar2;
					bool flag = SwitchController.IsSwitchPhysicallyOccupied(_trailingLoopSwitch, out occupyingCar2, requesterTrainset);
					bool flag2 = (railTrack != null && IsAnyCarOnTrack(railTrack)) || (railTrack2 != null && IsAnyCarOnTrack(railTrack2));
					if (!flag && !flag2)
					{
						if (_trailingLoopSwitch.selectedBranch != _trailingLoopMainlineBranch)
						{
							SwitchController.Instance.RequestSwitchAlignment(_trailingLoopSwitch, _trailingLoopMainlineBranch, this, false);
						}
						SwitchController.Instance.ReleaseSwitch(_trailingLoopSwitch, this);
					}
				}
				bool flag3 = false;
				Trainset trainset = ((_trainCar != null) ? _trainCar.trainset : null);
				Vector3 a = ((_trainCar != null) ? _trainCar.transform.position : Vector3.zero);
				if (railTrack != null && (SignalRegistry.IsTrackOccupiedByPlayer(railTrack, trainset) || SignalRegistry.IsTrackReservedByPlayerSignal(railTrack) || (RailGraph.Instance != null && RailGraph.Instance.IsTrackOccupied(railTrack, null, trainset))))
				{
					flag3 = true;
				}
				if (!flag3 && railTrack2 != null && (SignalRegistry.IsTrackOccupiedByPlayer(railTrack2, trainset) || SignalRegistry.IsTrackReservedByPlayerSignal(railTrack2) || (RailGraph.Instance != null && RailGraph.Instance.IsTrackOccupied(railTrack2, null, trainset))))
				{
					flag3 = true;
				}
				if (!flag3 && IsWorkerStillRequestingCorridorTracks(railTrack, railTrack2))
				{
					flag3 = true;
				}
				if (!flag3 && PlayerManager.PlayerTransform != null && Vector3.Distance(a, PlayerManager.PlayerTransform.position) < 400f)
				{
					flag3 = true;
				}
				if (!flag3 && TrafficManager.Instance != null && TrafficManager.Instance.ActiveEngineers != null)
				{
					List<AIEngineer> activeEngineers = TrafficManager.Instance.ActiveEngineers;
					for (int i = 0; i < activeEngineers.Count; i++)
					{
						AIEngineer aIEngineer = activeEngineers[i];
						if (aIEngineer != null && aIEngineer != this && aIEngineer.TrainCar != null && Vector3.Distance(a, aIEngineer.TrainCar.transform.position) < 400f)
						{
							flag3 = true;
							break;
						}
					}
				}
				if (flag3)
				{
					_yieldReverseTimer = 0f;
					break;
				}
				_yieldReverseTimer += dt;
				if (!(_yieldReverseTimer >= 10f))
				{
					break;
				}
				_reroutePending = false;
				bool flag4 = RecalculateRouteToDestination(true);
				if (!flag4 && _reroutePending)
				{
					break;
				}
				if (flag4)
				{
					if (_controlsOverrider != null)
					{
						if (_controlsOverrider.Handbrake != null)
						{
							_controlsOverrider.Handbrake.Set(0f);
						}
						if (_controlsOverrider.HeadlightsFront != null)
						{
							_controlsOverrider.HeadlightsFront.Set(1f);
						}
						if (_controlsOverrider.HeadlightsRear != null)
						{
							_controlsOverrider.HeadlightsRear.Set(0f);
						}
					}
					_commandedIndependentBrake = 0f;
					_commandedTrainBrake = 0f;
					_yieldReverseStage = YieldReverseStage.None;
					_yieldReverseTimer = 0f;
					ClearYieldReversePlanState();
					if (Main.IsDebugLoggingEnabled)
					{
						Main.LogDebug(string.Format("[AITraffic] Train '{0}' Passing Loop wait complete (corridor clear for 10s). Resuming forward route to destination.", LocoId));
					}
					State = EngineState.Accelerating;
				}
				else
				{
					_yieldReverseTimer = 5f;
				}
				break;
			}
			}
		}

		// CRITICAL INVARIANT [AIE-09]: Off-Route Spur Reverse Interlocking
		private void UpdateOffRouteRecoveryProtocol(float dt)
		{
			if (_offRouteRecoveryStage == OffRouteRecoveryStage.None)
			{
				return;
			}
			_offRouteRecoveryTimer += dt;
			if (_offRouteRecoveryTimer > 90f)
			{
				if (Main.ModEntry != null && Main.ModEntry.Logger != null)
				{
					Main.ModEntry.Logger.Warning(string.Format("[AITraffic] Train '{0}' Off-Route Recovery protocol timed out after {1:F0}s. Parking train safely.", LocoId, _offRouteRecoveryTimer));
				}
				_offRouteRecoveryStage = OffRouteRecoveryStage.None;
				_offRouteRecoveryTimer = 0f;
				EnterTerminusStop();
				return;
			}
			switch (_offRouteRecoveryStage)
			{
			case OffRouteRecoveryStage.Halting:
				TargetSpeedKmh = 0f;
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_commandedTrainBrake = 1f;
				_commandedIndependentBrake = 0f;
				if (CurrentSpeedKmh < 0.2f)
				{
					_commandedIndependentBrake = 1f;
					_offRouteRecoveryStage = OffRouteRecoveryStage.ReversingBehindSwitch;
					_offRouteRecoveryTimer = 0f;
					if (Main.IsDebugLoggingEnabled)
					{
						Main.LogDebug(string.Format("[AITraffic] Train '{0}' halted on spur. Commencing reverse behind switch '{1}'.", LocoId, (_offRouteDivergingSwitch != null) ? _offRouteDivergingSwitch.name : "unknown"));
					}
				}
				break;
			// CRITICAL INVARIANT [AIE-09]: OffRouteReverse ReversingBehindSwitch
			case OffRouteRecoveryStage.ReversingBehindSwitch:
			{
				Trainset trainset = ((_trainCar != null) ? _trainCar.trainset : null);
				if (_offRouteRecoveryTargetTrack != null && ((RailGraph.Instance != null && RailGraph.Instance.IsTrackOccupied(_offRouteRecoveryTargetTrack, null, trainset)) || SignalRegistry.IsTrackOccupiedByPlayer(_offRouteRecoveryTargetTrack, trainset)))
				{
					TargetSpeedKmh = 0f;
					_commandedThrottle = 0f;
					_rampThrottle = 0f;
					_commandedTrainBrake = 1f;
					_commandedIndependentBrake = ((CurrentSpeedKmh < 0.2f) ? 1f : 0f);
					_offRouteRecoveryTimer = Mathf.Max(0f, _offRouteRecoveryTimer - dt);
					break;
				}
				Junction junction;
				byte requiredBranch;
				if (_offRouteDivergingSwitch != null && _offRouteRecoveryTargetTrack != null && CurrentTrack != null && CurrentTrack != _offRouteRecoveryTargetTrack && (SignalRegistry.TryGetSwitchBetweenTracks(_offRouteRecoveryTargetTrack, CurrentTrack, out junction, out requiredBranch) || SignalRegistry.TryGetSwitchBetweenTracks(CurrentTrack, _offRouteRecoveryTargetTrack, out junction, out requiredBranch)) && junction == _offRouteDivergingSwitch && _offRouteDivergingSwitch.selectedBranch != requiredBranch)
				{
					SwitchController.Instance.RequestSwitchAlignment(_offRouteDivergingSwitch, requiredBranch, this, false);
				}
				ApplyClosedLoopReverseControl(15f, dt);
				bool flag2 = false;
				if (_offRouteDivergingSwitch != null)
				{
					Vector3 position = _offRouteDivergingSwitch.transform.position;
					TrainCar occupyingCar;
					bool flag3 = SwitchController.IsSwitchPhysicallyOccupied(_offRouteDivergingSwitch, out occupyingCar);
					bool flag4 = false;
					List<TrainCar> list = ((_trainCar != null && _trainCar.trainset != null) ? _trainCar.trainset.cars : null);
					if (list != null && list.Count > 0)
					{
						for (int i = 0; i < list.Count; i++)
						{
							TrainCar trainCar = list[i];
							if (trainCar == null)
							{
								continue;
							}
							if (Vector3.Distance(trainCar.transform.position, position) < 22f)
							{
								flag3 = true;
							}
							if (_offRouteRecoveryTargetTrack != null)
							{
								bool flag5 = trainCar.FrontBogie == null || trainCar.FrontBogie.track == null || trainCar.FrontBogie.track == _offRouteRecoveryTargetTrack || (CurrentPath != null && CurrentPath.Tracks != null && CurrentPath.Tracks.Contains(trainCar.FrontBogie.track));
								bool flag6 = trainCar.RearBogie == null || trainCar.RearBogie.track == null || trainCar.RearBogie.track == _offRouteRecoveryTargetTrack || (CurrentPath != null && CurrentPath.Tracks != null && CurrentPath.Tracks.Contains(trainCar.RearBogie.track));
								if (!flag5 || !flag6)
								{
									flag4 = true;
								}
							}
						}
					}
					else if (_trainCar != null && Vector3.Distance(_trainCar.transform.position, position) < 22f)
					{
						flag3 = true;
					}
					if (!flag3 && !flag4 && CurrentTrack == _offRouteRecoveryTargetTrack)
					{
						flag2 = true;
					}
				}
				else if (CurrentTrack == _offRouteRecoveryTargetTrack)
				{
					flag2 = true;
				}
				if (flag2)
				{
					_offRouteRecoveryStage = OffRouteRecoveryStage.RealigningAndResuming;
					_offRouteRecoveryTimer = 0f;
					if (Main.IsDebugLoggingEnabled)
					{
						Main.LogDebug(string.Format("[AITraffic] Train '{0}' cleared switch into target track '{1}'. Realigning and resuming.", LocoId, (_offRouteRecoveryTargetTrack != null) ? _offRouteRecoveryTargetTrack.name : "unknown"));
					}
				}
				break;
			}
			// CRITICAL INVARIANT [AIE-09]: OffRouteReverse RealigningAndResuming
			case OffRouteRecoveryStage.RealigningAndResuming:
			{
				TargetSpeedKmh = 0f;
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_commandedTrainBrake = 1f;
				_commandedIndependentBrake = ((CurrentSpeedKmh < 0.2f) ? 1f : 0f);
				if (!(CurrentSpeedKmh < 0.2f))
				{
					break;
				}
				bool flag = true;
				if (_offRouteDivergingSwitch != null)
				{
					flag = SwitchController.Instance.RequestSwitchAlignment(_offRouteDivergingSwitch, _offRouteMainlineBranch, this, false);
					SwitchController.Instance.ReleaseSwitch(_offRouteDivergingSwitch, this);
				}
				if (!flag)
				{
					_offRouteRecoveryTimer = Mathf.Max(0f, _offRouteRecoveryTimer - dt);
					break;
				}
				_reroutePending = false;
				if (!RecalculateRouteToDestination(true) && _reroutePending)
				{
					_offRouteRecoveryTimer = Mathf.Max(0f, _offRouteRecoveryTimer - dt);
					break;
				}
				float ambientLockedReverser = (_commandedReverser = (_desiredReverser = ((_ambientLockedReverser != 0f) ? _ambientLockedReverser : ((TargetDirection != 0f) ? TargetDirection : 1f))));
				_commandedIndependentBrake = 0f;
				_commandedTrainBrake = 0f;
				_offRouteRecoveryStage = OffRouteRecoveryStage.None;
				_offRouteRecoveryTimer = 0f;
				_ambientLockedReverser = ambientLockedReverser;
				State = EngineState.Accelerating;
				if (Main.IsDebugLoggingEnabled)
				{
					Main.LogDebug(string.Format("[AITraffic] Train '{0}' off-route recovery complete. Resuming forward journey.", LocoId));
				}
				break;
			}
			}
		}

		private void UpdateSpeedProfile(float dt)
		{
			if (_isEmergencyStop || _isHoldingAtLoop || _isApproachStaging)
			{
				TargetSpeedKmh = 0f;
				TargetSpeedMs = 0f;
				return;
			}
			_speedProfileUpdateCooldown -= dt;
			if (_speedProfileUpdateCooldown > 0f)
			{
				return;
			}
			_speedProfileUpdateCooldown = 0.25f + UnityEngine.Random.Range(0f, 0.05f);
			RailTrack currentTrack = null;
			if (_trainCar != null)
			{
				if (_trainCar.FrontBogie != null && _trainCar.FrontBogie.track != null)
				{
					currentTrack = _trainCar.FrontBogie.track;
				}
				else if (_trainCar.RearBogie != null && _trainCar.RearBogie.track != null)
				{
					currentTrack = _trainCar.RearBogie.track;
				}
			}
			double currentSpan = 0.0;
			if (_trainCar != null && _trainCar.FrontBogie != null && _trainCar.FrontBogie.traveller != null)
			{
				currentSpan = _trainCar.FrontBogie.traveller.Span;
			}
			else if (_trainCar != null && _trainCar.RearBogie != null && _trainCar.RearBogie.traveller != null)
			{
				currentSpan = _trainCar.RearBogie.traveller.Span;
			}
			_filteredSignalsCache.Clear();
			List<SignalRegistry.UpcomingSignal> filteredSignalsCache = _filteredSignalsCache;
			float num = DistanceToObstacle;
			float corridorHoldDist = _corridorHoldDistance;
			float switchHoldDist = _switchHoldDistance;
			// CRITICAL INVARIANT [WRK-10]: graded worker staging stop line — clamp the target-approach distance short of the occupied receiving track
			if (_isWorkerApproachStaging && _workerStagingHasStopLine)
			{
				num = Mathf.Min(num, GetWorkerStagingLiveStopDistance());
			}
			// CRITICAL INVARIANT [AIE-18]: Enforce service stop 15m before governing main signal during 120s player switch yield
			if (_playerYieldWaitTimer > 0f && !float.IsInfinity(DistanceToGoverningSignal))
			{
				float yieldStopDist = ((CurrentSpeedKmh < 1.5f && DistanceToGoverningSignal <= 25f) ? 0f : Mathf.Max(0f, DistanceToGoverningSignal - 15f));
				switchHoldDist = Mathf.Min(switchHoldDist, yieldStopDist);
			}
			if (_upcomingSignals != null)
			{
				for (int i = 0; i < _upcomingSignals.Count; i++)
				{
					SignalRegistry.UpcomingSignal item = _upcomingSignals[i];
					if (_isOnSightShuntingMode)
					{
						Signals.Game.Signal signal = ((item.Signal != null && item.Signal.Parent != null) ? item.Signal.Parent : item.Signal);
						Signals.Game.Signal signal2 = ((_shuntingBypassedSignal != null && _shuntingBypassedSignal.Parent != null) ? _shuntingBypassedSignal.Parent : _shuntingBypassedSignal);
						if (signal != null && signal == signal2)
						{
							continue;
						}
					}
					// CRITICAL INVARIANT [AIE-17]: Block occupancy & unaligned switch stop enforcement at governing signal boundary
					bool switchesUnalignedHold = false;
					bool blockOccupiedHold = false;
					if (item.Distance < 400f && _upcomingSignalBlocks != null && _upcomingSignalBlocks.Count > 0)
					{
						SignalBlockInfo signalBlockInfo = _upcomingSignalBlocks[0];
						if (signalBlockInfo != null && (signalBlockInfo.EntrySignal == item.Signal || signalBlockInfo.ExitSignal == item.Signal) && SignalRegistry.IsGoverningSignal(item.Signal))
						{
							bool switchesUnaligned = signalBlockInfo.Switches != null && signalBlockInfo.Switches.Count > 0 && !signalBlockInfo.AreSwitchesAligned;
							bool blockOccupied = !signalBlockInfo.IsClear || signalBlockInfo.IsPlayerOccupied;
							blockOccupiedHold = blockOccupied;
							switchesUnalignedHold = !blockOccupied && switchesUnaligned;
						}
					}
					if (blockOccupiedHold)
					{
						num = Mathf.Min(num, Mathf.Max(0f, item.Distance - 15f));
					}
					else if (switchesUnalignedHold)
					{
						switchHoldDist = Mathf.Min(switchHoldDist, Mathf.Max(0f, item.Distance - 15f));
					}
					filteredSignalsCache.Add(item);
				}
			}
			float trackWetness = GetTrackWetness();
			float num2 = 0.45f;
			if (IniConfigManager.Instance != null && IniConfigManager.Instance.Physics != null)
			{
				num2 *= IniConfigManager.Instance.Physics.DecelerationMultiplier;
			}
			float b = ((IniConfigManager.Instance != null && IniConfigManager.Instance.Physics != null) ? IniConfigManager.Instance.Physics.WetDecelerationMultiplier : 0.6f);
			float num3 = Mathf.Lerp(1f, b, trackWetness);
			SpeedProfiler.ServiceDeceleration = Mathf.Max(0.2f, num2 * num3);
			float leadOverhang = GetLeadingMUOverhangMeters();
			float effObs = (leadOverhang > 0.5f && !float.IsInfinity(num)) ? Mathf.Max(0f, num - leadOverhang) : num;
			float effDest = (leadOverhang > 0.5f && !float.IsInfinity(DistanceToDestination)) ? Mathf.Max(0f, DistanceToDestination - leadOverhang) : DistanceToDestination;
			float effCorridor = (leadOverhang > 0.5f && !float.IsInfinity(corridorHoldDist)) ? Mathf.Max(0f, corridorHoldDist - leadOverhang) : corridorHoldDist;
			float effSwitch = (leadOverhang > 0.5f && !float.IsInfinity(switchHoldDist)) ? Mathf.Max(0f, switchHoldDist - leadOverhang) : switchHoldDist;
			if (leadOverhang > 0.5f)
			{
				for (int sIdx = 0; sIdx < filteredSignalsCache.Count; sIdx++)
				{
					SignalRegistry.UpcomingSignal sItem = filteredSignalsCache[sIdx];
					sItem.Distance = Mathf.Max(0f, sItem.Distance - leadOverhang);
					filteredSignalsCache[sIdx] = sItem;
				}
			}
			SpeedProfileResult currentSpeedProfile = SpeedProfiler.CalculateTargetSpeed(currentTrack, currentSpan, TargetDirection, UpcomingTracks, filteredSignalsCache, effObs, effDest, IsStationDestination, IsTerminusDestination, effCorridor, effSwitch);
			float num4 = 120f;
			List<TrainCar> list = ((_registeredConsistCars.Count > 0) ? _registeredConsistCars : ((_trainCar != null && _trainCar.trainset != null) ? _trainCar.trainset.cars : null));
			if (list != null && list.Count > 0 && SpeedProfiler != null)
			{
				for (int j = 0; j < list.Count; j++)
				{
					TrainCar trainCar = list[j];
					if (trainCar == null)
					{
						continue;
					}
					if (trainCar.FrontBogie != null && trainCar.FrontBogie.track != null)
					{
						float trackSpeedLimit = SpeedProfiler.GetTrackSpeedLimit(trainCar.FrontBogie.track);
						if (trackSpeedLimit < num4)
						{
							num4 = trackSpeedLimit;
						}
					}
					if (trainCar.RearBogie != null && trainCar.RearBogie.track != null)
					{
						float trackSpeedLimit2 = SpeedProfiler.GetTrackSpeedLimit(trainCar.RearBogie.track);
						if (trackSpeedLimit2 < num4)
						{
							num4 = trackSpeedLimit2;
						}
					}
				}
			}
			if (num4 < currentSpeedProfile.TargetSpeedKmh)
			{
				currentSpeedProfile.TargetSpeedKmh = num4;
				currentSpeedProfile.TargetSpeedMs = SpeedProfileGenerator.KmHToMs(num4);
				currentSpeedProfile.LimitingReason = SpeedLimitReason.CurvatureRadius;
			}
			if (IsLocoDM3 && currentSpeedProfile.TargetSpeedKmh > MaxDM3SpeedKmh)
			{
				currentSpeedProfile.TargetSpeedKmh = MaxDM3SpeedKmh;
				currentSpeedProfile.TargetSpeedMs = SpeedProfileGenerator.KmHToMs(MaxDM3SpeedKmh);
				if (currentSpeedProfile.TrackLimitKmh > MaxDM3SpeedKmh)
				{
					currentSpeedProfile.TrackLimitKmh = MaxDM3SpeedKmh;
				}
				if (currentSpeedProfile.LimitingReason == SpeedLimitReason.TrackSignLimit)
				{
					currentSpeedProfile.LimitingReason = SpeedLimitReason.DefaultLineSpeed;
				}
			}
			if (_isOnSightShuntingMode && currentSpeedProfile.TargetSpeedKmh > 15f)
			{
				currentSpeedProfile.TargetSpeedKmh = 15f;
				currentSpeedProfile.TargetSpeedMs = SpeedProfileGenerator.KmHToMs(15f);
				currentSpeedProfile.LimitingReason = SpeedLimitReason.YardRestriction;
			}
			CurrentSpeedProfile = currentSpeedProfile;
			TargetSpeedKmh = currentSpeedProfile.TargetSpeedKmh;
			TargetSpeedMs = currentSpeedProfile.TargetSpeedMs;
		}

		private void EnsureLocoIdentityCached()
		{
			if (!_cachedLocoIdentityInitialized && !(_trainCar == null))
			{
				string text = ((_trainCar.carLivery != null) ? _trainCar.carLivery.id : "");
				_cachedIsDE2 = _trainCar.carType == TrainCarType.LocoShunter || text.IndexOf("DE2", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Shunter", StringComparison.OrdinalIgnoreCase) >= 0;
				_cachedIsDE6 = _trainCar.carType == TrainCarType.LocoDiesel || text.IndexOf("DE6", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Diesel", StringComparison.OrdinalIgnoreCase) >= 0;
				_cachedIsBE2 = _trainCar.carType == TrainCarType.LocoMicroshunter || text.IndexOf("BE2", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Microshunter", StringComparison.OrdinalIgnoreCase) >= 0;
				if (_cachedIsDE2)
				{
					_cachedNumMotors = 2;
				}
				else if (_cachedIsDE6)
				{
					_cachedNumMotors = 6;
				}
				else
				{
					_cachedNumMotors = 1;
				}
				_cachedLocoIdentityInitialized = true;
			}
		}

		private void InitializeSimulationPorts()
		{
			_temperaturePorts.Clear();
			_amperagePorts.Clear();
			_amperagePortIsTotal.Clear();
			_resourcePorts.Clear();
			_resourcePortIsSand.Clear();
			_lastResourcePortValues.Clear();
			_portAmpsPerTM = null;
			_portTotalAmps = null;
			_portEngineOn = null;
			_portsInitialized = false;
			_cachedLocoIdentityInitialized = false;
			if (_trainCar == null || _trainCar.SimController == null || _trainCar.SimController.SimulationFlow == null)
			{
				return;
			}
			EnsureLocoIdentityCached();
			AIDamageImmunityPatches.RegisterAISimComponents(_trainCar);
			CollectSimulationPortsFromLoco(_trainCar, true);
			List<TrainCar> list = ((_registeredConsistCars.Count > 0) ? _registeredConsistCars : ((_trainCar.trainset != null) ? _trainCar.trainset.cars : null));
			if (list != null)
			{
				for (int i = 0; i < list.Count; i++)
				{
					TrainCar trainCar = list[i];
					if (trainCar != null && trainCar != _trainCar && trainCar.IsLoco && TrainSpawner.IsSupportedAILocomotive(trainCar))
					{
						AIDamageImmunityPatches.RegisterAISimComponents(trainCar);
						CollectSimulationPortsFromLoco(trainCar, false);
					}
				}
			}
			_portsInitialized = true;
		}

		// CRITICAL INVARIANT [AIE-14]: CollectSimulationPortsFromLoco
		private void CollectSimulationPortsFromLoco(TrainCar loco, bool isLead)
		{
			if (loco == null || loco.SimController == null || loco.SimController.SimulationFlow == null)
			{
				return;
			}
			IReadOnlyList<Port> allPorts = loco.SimController.SimulationFlow.AllPorts;
			if (allPorts == null)
			{
				return;
			}
			for (int i = 0; i < allPorts.Count; i++)
			{
				Port port = allPorts[i];
				if (port == null || string.IsNullOrEmpty(port.id))
				{
					continue;
				}
				if ((port.valueType == PortValueType.TEMPERATURE || port.id.IndexOf("TEMPERATURE", StringComparison.OrdinalIgnoreCase) >= 0 || port.id.IndexOf("engineTemp", StringComparison.OrdinalIgnoreCase) >= 0 || port.id.IndexOf("oilTemp", StringComparison.OrdinalIgnoreCase) >= 0 || port.id.IndexOf("waterTemp", StringComparison.OrdinalIgnoreCase) >= 0 || port.id.IndexOf("tmTemp", StringComparison.OrdinalIgnoreCase) >= 0) && port.id.IndexOf("LIMIT", StringComparison.OrdinalIgnoreCase) < 0 && port.id.IndexOf("EXT_IN", StringComparison.OrdinalIgnoreCase) < 0)
				{
					_temperaturePorts.Add(port);
				}
				if ((port.valueType == PortValueType.AMPS || port.id.IndexOf("AMPS", StringComparison.OrdinalIgnoreCase) >= 0) && port.id.IndexOf("MAX", StringComparison.OrdinalIgnoreCase) < 0 && port.id.IndexOf("LIMIT", StringComparison.OrdinalIgnoreCase) < 0 && port.id.IndexOf("EXT_IN", StringComparison.OrdinalIgnoreCase) < 0)
				{
					_amperagePorts.Add(port);
					_amperagePortIsTotal.Add(port.id.IndexOf("TOTAL", StringComparison.OrdinalIgnoreCase) >= 0);
					if (isLead)
					{
						if (port.id.IndexOf("AMPS_PER_TM", StringComparison.OrdinalIgnoreCase) >= 0)
						{
							_portAmpsPerTM = port;
						}
						else if (port.id.IndexOf("TOTAL_AMPS", StringComparison.OrdinalIgnoreCase) >= 0)
						{
							_portTotalAmps = port;
						}
					}
				}
				// CRITICAL INVARIANT [WRK-09]: Collect physical FUEL, SAND, and OIL reservoir ports across consist locomotives
				if ((port.valueType == PortValueType.FUEL || port.valueType == PortValueType.SAND || port.valueType == PortValueType.OIL)
					&& port.id.IndexOf("CONSUMPTION", StringComparison.OrdinalIgnoreCase) < 0
					&& port.id.IndexOf("RATE", StringComparison.OrdinalIgnoreCase) < 0
					&& port.id.IndexOf("FLOW", StringComparison.OrdinalIgnoreCase) < 0
					&& port.id.IndexOf("MAX", StringComparison.OrdinalIgnoreCase) < 0
					&& port.id.IndexOf("CAP", StringComparison.OrdinalIgnoreCase) < 0
					&& port.id.IndexOf("EMPTY", StringComparison.OrdinalIgnoreCase) < 0
					&& port.id.IndexOf("CHANGE", StringComparison.OrdinalIgnoreCase) < 0
					&& port.id.IndexOf("NORMALIZED", StringComparison.OrdinalIgnoreCase) < 0)
				{
					_resourcePorts.Add(port);
					_resourcePortIsSand.Add(port.valueType == PortValueType.SAND || port.id.IndexOf("SAND", StringComparison.OrdinalIgnoreCase) >= 0);
					_lastResourcePortValues.Add(port.Value);
				}
				if (isLead)
				{
					if (_portEngineOn == null && (port.id.IndexOf("ENGINE_ON", StringComparison.OrdinalIgnoreCase) >= 0 || port.id.IndexOf("engineOn", StringComparison.OrdinalIgnoreCase) >= 0))
					{
						_portEngineOn = port;
					}
					else if (_portEngineRpm == null && (port.id.IndexOf("ENGINE_RPM", StringComparison.OrdinalIgnoreCase) >= 0 || port.id.IndexOf("engineRpm", StringComparison.OrdinalIgnoreCase) >= 0 || port.id.EndsWith(".RPM", StringComparison.OrdinalIgnoreCase)))
					{
						_portEngineRpm = port;
					}
				}
			}
		}

		public bool IsEngineRunning()
		{
			if (_controlsOverrider != null && _controlsOverrider.EngineOnReader != null)
			{
				return _controlsOverrider.EngineOnReader.IsOn;
			}
			if (_portEngineOn != null)
			{
				return _portEngineOn.Value > 0.5f;
			}
			if (_portEngineRpm != null)
			{
				return _portEngineRpm.Value > 100f;
			}
			return true;
		}

		private float GetTractionAuthorityMultiplier()
		{
			return Mathf.Min(_slipThrottleReduction, Mathf.Min(_thermalThrottleLimit, _overcurrentThrottleLimit));
		}

		private static float MapDirectionToReverserControl(float dir)
		{
			if (dir > 0.1f)
			{
				return 1f;
			}
			if (dir < -0.1f)
			{
				return 0f;
			}
			return 0.5f;
		}

		public float GetTrackWetness()
		{
			try
			{
				WeatherDriver instance = SingletonBehaviour<WeatherDriver>.Instance;
				if (instance != null)
				{
					if (instance.WetnessValue != null)
					{
						return Mathf.Clamp01(instance.WetnessValue.CurrentValue);
					}
					if (instance.IsRaining)
					{
						return 1f;
					}
				}
			}
			catch
			{
			}
			return 0f;
		}

		public bool IsPrecipitationActive()
		{
			try
			{
				WeatherDriver instance = SingletonBehaviour<WeatherDriver>.Instance;
				if (instance != null)
				{
					if (instance.IsRaining)
					{
						return true;
					}
					if (instance.RainValue != null && instance.RainValue.CurrentValue > 0.05f)
					{
						return true;
					}
					if (instance.WetnessValue != null && instance.WetnessValue.CurrentValue > 0.1f)
					{
						return true;
					}
				}
			}
			catch
			{
			}
			return false;
		}

		// Active rain only. Damp rail (wetness > 0.1 persists long after rain) no longer promotes the hill ladder
		// into SandedRetry — that promotion was the root cause of the DM3 sander over-use.
		private bool IsSanderWetConditionMet()
		{
			try
			{
				WeatherDriver weather = SingletonBehaviour<WeatherDriver>.Instance;
				if (weather != null)
				{
					if (weather.IsRaining) return true;
					if (weather.RainValue != null && weather.RainValue.CurrentValue > 0.05f) return true;
				}
			}
			catch
			{
			}
			return false;
		}

		// CRITICAL INVARIANT [AIE-01] (amended): SandedRetry / MomentumRunUp still mandate sanding, but the
		// actuator sands CONTINUOUSLY only while the launch is failing — actual slip, actual slide, an armed sand
		// hold, the aggressive MomentumRunUp escalation, or a Stage2 retry with NO measured progress while
		// stagnating for longer than 0.5 s. A Stage2 retry that is measurably moving gets the existing
		// 3 s-on / 1 s-off duty cycle instead of a permanently open sand valve.
		private bool IsSandingWarranted()
		{
			if (_isWheelSlipping || _isWheelSliding || _sandHoldTimer > 0f) return true;
			if (HillStage == HillLaunchStage.MomentumRunUp) return true;
			if (HillStage == HillLaunchStage.SandedRetry)
			{
				return !_hasMadeProgressSinceStageEntry && _hillStagnationTimer > 0.5f;
			}
			return false;
		}

		private void UpdateWheelTractionAndSlideProtection(float dt)
		{
			_isWheelSlipping = false;
			_isWheelSliding = false;
			_isLocoWheelSliding = false;
			if (_trainCar != null && _trainCar.SimController != null && _trainCar.SimController.wheelslipController != null && _trainCar.SimController.wheelslipController.IsWheelslipping)
			{
				_isWheelSlipping = true;
			}
			bool flag = IniConfigManager.Instance == null || IniConfigManager.Instance.Physics == null || IniConfigManager.Instance.Physics.EnableWheelSlideProtection;
			if (flag && (_currentTrainBrake > 0.05f || _currentDynamicBrake > 0.05f || _commandedTrainBrake > 0.05f || _commandedDynamicBrake > 0.05f))
			{
				if (_trainCar != null && _trainCar.adhesionController != null && _trainCar.adhesionController.IsWheelSliding)
				{
					_isLocoWheelSliding = true;
					_isWheelSliding = true;
				}
				if (!_isWheelSliding)
				{
					List<TrainCar> list = ((_registeredConsistCars.Count > 0) ? _registeredConsistCars : ((_trainCar != null && _trainCar.trainset != null) ? _trainCar.trainset.cars : null));
					if (list != null)
					{
						for (int i = 0; i < list.Count; i++)
						{
							TrainCar trainCar = list[i];
							if (!(trainCar == null) && trainCar.adhesionController != null && trainCar.adhesionController.IsWheelSliding)
							{
								_isWheelSliding = true;
								break;
							}
						}
					}
				}
			}
			if (_isWheelSlipping)
			{
				_sanderRequested = true;
				_sandHoldTimer = Mathf.Max(_sandHoldTimer, 3f);
				float num = ((IniConfigManager.Instance != null && IniConfigManager.Instance.Physics != null) ? IniConfigManager.Instance.Physics.SlipCutFactor : 0.6f);
				float target = (IsLocoDM3 ? Mathf.Max(0.7f, _slipThrottleReduction - 0.15f) : (IsHillLaunching ? Mathf.Max(0.5f, HillEquilibriumThrottle) : num));
				_slipThrottleReduction = Mathf.MoveTowards(_slipThrottleReduction, target, 4f * dt);
			}
			else
			{
				float recoveryRate = (IsLocoDM3 ? 1.5f : 0.4f);
				_slipThrottleReduction = Mathf.MoveTowards(_slipThrottleReduction, 1f, recoveryRate * dt);
			}
			if (_isWheelSliding && CurrentSpeedKmh > 1f && flag)
			{
				_sanderRequested = true;
				_sandHoldTimer = 3f;
				if (_isLocoWheelSliding && _hasDynamicBrake)
				{
					_commandedDynamicBrake = 0f;
				}
				_wspBrakeAuthority = Mathf.MoveTowards(_wspBrakeAuthority, 0.55f, 3f * dt);
			}
			else
			{
				_wspBrakeAuthority = Mathf.MoveTowards(_wspBrakeAuthority, 1f, 0.6f * dt);
				if (_sandHoldTimer > 0f)
				{
					_sandHoldTimer -= dt;
					_sanderRequested = true;
				}
			}
			UpdateSanderActuation(dt);
		}

		private void UpdateSanderActuation(float dt)
		{
			if (_controlsOverrider == null || _controlsOverrider.Sander == null || State == EngineState.CoPilotStandby)
			{
				return;
			}
			if (HillStage == HillLaunchStage.CleanStart && IsSanderWetConditionMet())
			{
				HillStage = HillLaunchStage.SandedRetry;
				_sanderRequested = true;
				_stage2ContinuousSandingTimer = 0f;
			}
			if (HillStage == HillLaunchStage.CleanStart)
			{
				_sanderRequested = false;
				_sanderActiveTimer = 0f;
				_sanderRestTimer = 0f;
				_controlsOverrider.Sander.Set(0f);
				return;
			}
			if ((CurrentSpeedKmh < 0.2f && _commandedThrottle < 0.01f && !_isWheelSlipping && !_isWheelSliding) || State == EngineState.Idle || State == EngineState.StationHold || State == EngineState.TerminusStop)
			{
				_sanderRequested = false;
				_sanderActiveTimer = 0f;
				_sanderRestTimer = 0f;
				_controlsOverrider.Sander.Set(0f);
				return;
			}
			if (_sanderRequested)
			{
				if (IsSandingWarranted())
				{
					_controlsOverrider.Sander.Set(1f);
					_sanderActiveTimer += dt;
					_sanderRestTimer = 0f;
				}
				else if (_sanderRestTimer <= 0f)
				{
					_controlsOverrider.Sander.Set(1f);
					_sanderActiveTimer += dt;
					if (_sanderActiveTimer >= 3f)
					{
						_controlsOverrider.Sander.Set(0f);
						_sanderActiveTimer = 0f;
						_sanderRestTimer = 1f;
					}
				}
				else
				{
					_controlsOverrider.Sander.Set(0f);
					_sanderRestTimer -= dt;
				}
			}
			else
			{
				_controlsOverrider.Sander.Set(0f);
				_sanderActiveTimer = 0f;
				if (_sanderRestTimer > 0f)
				{
					_sanderRestTimer -= dt;
				}
			}
			_sanderRequested = false;
		}

		// CRITICAL INVARIANT [AIE-14]: Dynamic Closed-Loop Current Governor
		private void UpdatePowertrainProtection(float dt)
		{
			if (!_portsInitialized && _trainCar != null && _trainCar.SimController != null && _trainCar.SimController.SimulationFlow != null)
			{
				InitializeSimulationPorts();
			}
			float num = 0f;
			for (int i = 0; i < _temperaturePorts.Count; i++)
			{
				Port tempPort = _temperaturePorts[i];
				if (tempPort == null)
				{
					continue;
				}
				float value = tempPort.Value;
				if (!float.IsNaN(value) && !float.IsInfinity(value) && value > num)
				{
					num = value;
				}
			}
			CurrentMaxTemperature = num;
			if (num >= ThermalOverheatCutTempC)
			{
				_isOverheated = true;
			}
			else if (num < ThermalOverheatClearTempC)
			{
				_isOverheated = false;
			}
			IsOverheated = _isOverheated;
			if (num > DynamicBrakeCutTempC)
			{
				_isDynamicBrakeThermalCut = true;
			}
			else if (num < DynamicBrakeClearTempC)
			{
				_isDynamicBrakeThermalCut = false;
			}
			IsDynamicBrakeThermalCut = _isDynamicBrakeThermalCut;
			if (_isOverheated)
			{
				_thermalThrottleLimit = 0f;
			}
			else if (num > ThermalDerateStartTempC)
			{
				float t = Mathf.Clamp01((num - ThermalDerateStartTempC) / Mathf.Max(1f, ThermalOverheatCutTempC - ThermalDerateStartTempC));
				_thermalThrottleLimit = Mathf.Lerp(1f, 0.15f, t);
			}
			else
			{
				_thermalThrottleLimit = 1f;
			}
			ThermalThrottleLimit = _thermalThrottleLimit;
			EnsureLocoIdentityCached();
			bool cachedIsDE = _cachedIsDE2;
			bool cachedIsDE2 = _cachedIsDE6;
			bool cachedIsBE = _cachedIsBE2;
			int cachedNumMotors = _cachedNumMotors;
			float num2 = 0f;
			if (_portAmpsPerTM != null)
			{
				float value2 = _portAmpsPerTM.Value;
				if (!float.IsNaN(value2) && !float.IsInfinity(value2))
				{
					num2 = value2;
				}
			}
			else if (_portTotalAmps != null)
			{
				float value2 = _portTotalAmps.Value;
				if (!float.IsNaN(value2) && !float.IsInfinity(value2))
				{
					num2 = value2 / (float)Mathf.Max(1, cachedNumMotors);
				}
			}
			if (_amperagePorts.Count > 0)
			{
				for (int i = 0; i < _amperagePorts.Count; i++)
				{
					Port port = _amperagePorts[i];
					if (port == null)
					{
						continue;
					}
					float num3 = port.Value;
					if (!float.IsNaN(num3) && !float.IsInfinity(num3) && !float.IsInfinity(num2))
					{
						if (i < _amperagePortIsTotal.Count && _amperagePortIsTotal[i])
						{
							num3 /= (float)Mathf.Max(1, cachedNumMotors);
						}
						if (num3 > num2)
						{
							num2 = num3;
						}
					}
				}
			}
			CurrentAmpsPerTM = num2;
			if (!cachedIsDE && !cachedIsDE2 && !cachedIsBE)
			{
				_overcurrentThrottleLimit = 1f;
			}
			else
			{
				float num4 = (cachedIsDE2 ? 800f : (cachedIsDE ? 520f : 400f));
				float num5 = (cachedIsDE2 ? 1000.0f : (cachedIsDE ? 650.0f : 500.0f));
				if (num2 >= num5)
				{
					float t2 = Mathf.Clamp01((num2 - num5) / 150f);
					float target = Mathf.Lerp(0.25f, 0.15f, t2);
					_overcurrentThrottleLimit = Mathf.MoveTowards(_overcurrentThrottleLimit, target, 0.6f * dt);
				}
				else if (num2 > num4)
				{
					float t = (num2 - num4) / Mathf.Max(1f, num5 - num4);
					float target = Mathf.Lerp(1f, 0.25f, t);
					_overcurrentThrottleLimit = Mathf.MoveTowards(_overcurrentThrottleLimit, target, 0.4f * dt);
				}
				else
				{
					_overcurrentThrottleLimit = Mathf.MoveTowards(_overcurrentThrottleLimit, 1f, 0.35f * dt);
				}
				_overcurrentThrottleLimit = Mathf.Clamp(_overcurrentThrottleLimit, 0.15f, 1f);
			}
			OvercurrentThrottleLimit = _overcurrentThrottleLimit;
			// CRITICAL INVARIANT [WRK-09]: Enforce Physical Consumables Stall Capping & Yield Powertrain Servo Writes in Co-Pilot Standby
			if (IsWorkerDriven)
			{
				UpdateResourceConsumptionStallCapping(dt);
			}
			if (State == EngineState.CoPilotStandby)
			{
				return;
			}
			bool flag = IsEngineRunning();
			if ((cachedIsDE || cachedIsDE2 || cachedIsBE || _portAmpsPerTM != null || _portTotalAmps != null || _amperagePorts.Count > 0) && flag && (_commandedThrottle >= 0.1f || _rampThrottle >= 0.1f || _currentThrottle >= 0.1f) && num2 <= 0.02f)
			{
				_tmZeroCurrentTimer += dt;
				if (_tmZeroCurrentTimer > 3.5f)
				{
					_commandedThrottle = 0f;
					_rampThrottle = 0f;
					_currentThrottle = 0f;
					if (_controlsOverrider != null && _controlsOverrider.Throttle != null && CanActuateCoPilotLever(ref _copilotThrottleState))
					{
						_controlsOverrider.Throttle.Set(0f);
						RecordCoPilotPostWrite(ref _copilotThrottleState, _controlsOverrider.Throttle.Value, 0f);
					}
					_tmZeroCurrentTimer = 0f;
					if (_breakerCheckCooldown <= 0f)
					{
						_breakerCheckCooldown = 4f;
						CycleBreakerLever();
					}
				}
			}
			else
			{
				_tmZeroCurrentTimer = 0f;
			}
			float forwardSpeed = _trainCar.GetForwardSpeed();
			float num6 = ((_commandedReverser != 0f) ? _commandedReverser : _desiredReverser);
			float num7 = forwardSpeed * num6;
			bool isActiveDriveState = State == EngineState.Accelerating || State == EngineState.Cruising || State == EngineState.Starting;
			if (Mathf.Abs(forwardSpeed) < 0.15f)
			{
				_rollbackClearTimer += dt;
			}
			else
			{
				_rollbackClearTimer = 0f;
			}
			if (!IsHillLaunching && HillStage != HillLaunchStage.GradeRetreat && !IsIntentionalReverseActive && !IsTurnaroundActive && (State == EngineState.Accelerating || State == EngineState.Starting) && num7 < -0.25f)
			{
				_flatRollbackDebounceTimer += dt;
			}
			else
			{
				_flatRollbackDebounceTimer = 0f;
			}
			if (num7 > 0.15f || (CurrentSpeedKmh > 3f && (State == EngineState.Cruising || State == EngineState.Accelerating)) || IsIntentionalReverseActive || IsTurnaroundActive || HillStage == HillLaunchStage.GradeRetreat)
			{
				_isRollbackDetected = false;
			}
			else if (!flag)
			{
				if (num7 < -0.3f && isActiveDriveState)
				{
					_isRollbackDetected = true;
				}
				else if (num7 > -0.1f || _rollbackClearTimer > 0.4f)
				{
					_isRollbackDetected = false;
				}
			}
			else if (num7 < -0.6f && isActiveDriveState)
			{
				_isRollbackDetected = true;
			}
			else if (num7 > -0.1f || _rollbackClearTimer > 0.4f)
			{
				_isRollbackDetected = false;
			}
			if (IsIntentionalReverseActive || IsTurnaroundActive || HillStage == HillLaunchStage.GradeRetreat)
			{
				_isRollbackDetected = false;
			}
			IsRollbackDetected = _isRollbackDetected;
			if (HillStage != HillLaunchStage.GradeRetreat && !IsIntentionalReverseActive && !IsTurnaroundActive)
			{
				bool hillImmediateRollback = IsHillLaunching && num7 < -0.4f && (State == EngineState.Accelerating || State == EngineState.Starting);
				bool flatSustainedRollback = !IsHillLaunching && _flatRollbackDebounceTimer >= 0.25f && (State == EngineState.Accelerating || State == EngineState.Starting);
				if (hillImmediateRollback || flatSustainedRollback)
				{
					_commandedThrottle = 0f;
					_rampThrottle = 0f;
					_commandedIndependentBrake = 0f;
					_commandedTrainBrake = 1f;
					_currentTrainBrake = 1f;
				}
				if (_isRollbackDetected)
				{
					_commandedThrottle = 0f;
					_rampThrottle = 0f;
					_commandedTrainBrake = 1f;
					_commandedIndependentBrake = 0f;
					_currentTrainBrake = 1f;
				}
			}
			if (!flag && (State == EngineState.Accelerating || State == EngineState.Cruising || State == EngineState.Starting))
			{
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_commandedIndependentBrake = 0f;
				_commandedTrainBrake = Mathf.Max(_commandedTrainBrake, 0.85f);
			}
			_breakerCheckCooldown -= dt;
			if (!(_breakerCheckCooldown <= 0f) || State == EngineState.TerminusStop)
			{
				return;
			}
			if (HasAnyBlownFuse() || HasAnyStoppedConsistLoco())
			{
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_currentThrottle = 0f;
				if (_controlsOverrider != null && _controlsOverrider.Throttle != null && CanActuateCoPilotLever(ref _copilotThrottleState))
				{
					_controlsOverrider.Throttle.Set(0f);
					RecordCoPilotPostWrite(ref _copilotThrottleState, _controlsOverrider.Throttle.Value, 0f);
				}
				_breakerCheckCooldown = 3f;
				CycleBreakerLever();
			}
			else
			{
				_breakerCheckCooldown = 2f;
			}
		}

		private static bool HasBlownFuseOnLoco(TrainCar loco)
		{
			if (loco == null || loco.SimController == null || loco.SimController.SimulationFlow == null)
			{
				return false;
			}
			IReadOnlyList<Fuse> allFuses = loco.SimController.SimulationFlow.AllFuses;
			if (allFuses != null)
			{
				for (int i = 0; i < allFuses.Count; i++)
				{
					Fuse fuse = allFuses[i];
					if (fuse != null && !fuse.State)
					{
						return true;
					}
				}
			}
			return false;
		}

		private bool HasAnyBlownFuse()
		{
			if (HasBlownFuseOnLoco(_trainCar))
			{
				return true;
			}
			List<TrainCar> list = ((_registeredConsistCars.Count > 0) ? _registeredConsistCars : ((_trainCar != null && _trainCar.trainset != null) ? _trainCar.trainset.cars : null));
			if (list != null)
			{
				for (int i = 0; i < list.Count; i++)
				{
					TrainCar trainCar = list[i];
					if (trainCar != null && trainCar != _trainCar && trainCar.IsLoco && TrainSpawner.IsSupportedAILocomotive(trainCar) && HasBlownFuseOnLoco(trainCar))
					{
						return true;
					}
				}
			}
			return false;
		}

		private bool HasAnyStoppedConsistLoco()
		{
			if (State == EngineState.TerminusStop)
			{
				return false;
			}
			List<TrainCar> list = ((_registeredConsistCars.Count > 0) ? _registeredConsistCars : ((_trainCar != null && _trainCar.trainset != null) ? _trainCar.trainset.cars : null));
			if (list != null)
			{
				for (int i = 0; i < list.Count; i++)
				{
					TrainCar trainCar = list[i];
					if (trainCar != null && trainCar.IsLoco && TrainSpawner.IsSupportedAILocomotive(trainCar) && trainCar.SimController != null && trainCar.SimController.controlsOverrider != null && trainCar.SimController.controlsOverrider.EngineOnReader != null && !trainCar.SimController.controlsOverrider.EngineOnReader.IsOn)
					{
						return true;
					}
				}
			}
			return false;
		}

		private void CycleBreakerLever()
		{
			if (_trainCar == null)
			{
				return;
			}
			CycleBreakerLeverForLoco(_trainCar, true);
			List<TrainCar> list = ((_registeredConsistCars.Count > 0) ? _registeredConsistCars : ((_trainCar.trainset != null) ? _trainCar.trainset.cars : null));
			if (list == null)
			{
				return;
			}
			for (int i = 0; i < list.Count; i++)
			{
				TrainCar trainCar = list[i];
				if (trainCar != null && trainCar != _trainCar && trainCar.IsLoco && TrainSpawner.IsSupportedAILocomotive(trainCar))
				{
					CycleBreakerLeverForLoco(trainCar, false);
				}
			}
		}

		private void CycleBreakerLeverForLoco(TrainCar loco, bool isLead)
		{
			if (loco == null)
			{
				return;
			}
			try
			{
				bool flag = false;
				AIDamageImmunityPatches.RegisterAISimComponents(loco);
				BaseControlsOverrider baseControlsOverrider = ((loco.SimController != null) ? loco.SimController.controlsOverrider : loco.GetComponent<BaseControlsOverrider>());
				if (baseControlsOverrider != null)
				{
					if (baseControlsOverrider.Throttle != null && (!isLead || CanActuateCoPilotLever(ref _copilotThrottleState)))
					{
						baseControlsOverrider.Throttle.Set(0f);
						if (isLead)
						{
							RecordCoPilotPostWrite(ref _copilotThrottleState, baseControlsOverrider.Throttle.Value, 0f);
						}
					}
					if (baseControlsOverrider.DynamicBrake != null && (!isLead || CanActuateCoPilotLever(ref _copilotDynBrakeState)))
					{
						baseControlsOverrider.DynamicBrake.Set(0f);
						if (isLead)
						{
							RecordCoPilotPostWrite(ref _copilotDynBrakeState, baseControlsOverrider.DynamicBrake.Value, 0f);
						}
					}
				}
				PoweredWheelsManager componentInChildren = loco.GetComponentInChildren<PoweredWheelsManager>();
				if (componentInChildren != null)
				{
					componentInChildren.RepairAllPoweredWheels();
				}
				if (loco.SimController != null && loco.SimController.SimulationFlow != null)
				{
					IReadOnlyList<Fuse> allFuses = loco.SimController.SimulationFlow.AllFuses;
					if (allFuses != null)
					{
						for (int i = 0; i < allFuses.Count; i++)
						{
							Fuse fuse = allFuses[i];
							if (fuse != null && !fuse.State)
							{
								fuse.ChangeState(true);
								flag = true;
							}
						}
					}
				}
				InteractableFuseFeedersController componentInChildren2 = loco.GetComponentInChildren<InteractableFuseFeedersController>();
				if (componentInChildren2 != null && componentInChildren2.entries != null)
				{
					FieldInfo field = typeof(InteractableFuseFeeder).GetField("ctrl", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					FieldInfo field2 = typeof(InteractableFuseFeeder).GetField("fuse", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					for (int j = 0; j < componentInChildren2.entries.Length; j++)
					{
						InteractableFuseFeeder interactableFuseFeeder = componentInChildren2.entries[j];
						if (interactableFuseFeeder == null)
						{
							continue;
						}
						if (field != null)
						{
							ControlImplBase controlImplBase = field.GetValue(interactableFuseFeeder) as ControlImplBase;
							if (controlImplBase != null)
							{
								controlImplBase.SetValue(0f);
								controlImplBase.SetValue(1f);
							}
						}
						if (field2 != null)
						{
							Fuse fuse = field2.GetValue(interactableFuseFeeder) as Fuse;
							if (fuse != null && !fuse.State)
							{
								fuse.ChangeState(true);
								flag = true;
							}
						}
					}
				}
				StartupHelper.Startup(loco);
				if (isLead && baseControlsOverrider != null && baseControlsOverrider.Reverser != null && CanActuateCoPilotLever(ref _copilotReverserState) && (!IsTurnaroundActive || CurrentSpeedMs < 0.15f))
				{
					float dir = IsTurnaroundActive
						? ((_desiredReverser != 0f) ? _desiredReverser : ((_ambientLockedReverser != 0f) ? _ambientLockedReverser : 1f))
						: ((_ambientLockedReverser != 0f) ? _ambientLockedReverser : ((_desiredReverser != 0f) ? _desiredReverser : 1f));
					float revCtrl = MapDirectionToReverserControl(dir);
					_currentReverser = dir;
					baseControlsOverrider.Reverser.Set(revCtrl);
					RecordCoPilotPostWrite(ref _copilotReverserState, baseControlsOverrider.Reverser.Value, revCtrl);
				}
				if (flag && Main.ModEntry != null && Main.ModEntry.Logger != null)
				{
					Main.ModEntry.Logger.Log(string.Format("[AITraffic] Cycled TM breaker lever and restored fuses on '{0}'.", ModCompatManager.GetCarId(loco)));
				}
			}
			catch (Exception ex)
			{
				if (Main.ModEntry != null && Main.ModEntry.Logger != null)
				{
					Main.ModEntry.Logger.Warning(string.Format("[AITraffic] Exception cycling breaker lever on '{0}': {1}", (loco != null) ? ModCompatManager.GetCarId(loco) : "Loco", ex.Message));
				}
			}
		}

		private void UpdateLevelCrossingHorn(float dt)
		{
			if (_controlsOverrider == null || _controlsOverrider.Horn == null || State == EngineState.CoPilotStandby)
			{
				return;
			}
			float num = float.PositiveInfinity;
			Vector3 position = _trainCar.transform.position;
			for (int i = 0; i < LevelCrossings.Count; i++)
			{
				float num2 = Vector3.Distance(position, LevelCrossings[i]);
				if (num2 < num)
				{
					num = num2;
				}
			}
			if (num <= 200f && num >= 5f && CurrentSpeedKmh > 2f)
			{
				if (!_isHornPatternActive)
				{
					_isHornPatternActive = true;
					_hornStepTimer = 0f;
					_hornStepIndex = 0;
				}
				ExecuteHornPattern(dt);
			}
			else if (_isHornPatternActive)
			{
				_isHornPatternActive = false;
				_controlsOverrider.Horn.Set(0f);
			}
		}

		private void ExecuteHornPattern(float dt)
		{
			_hornStepTimer += dt;
			float[] array = new float[8] { 2f, 0.4f, 2f, 0.4f, 0.8f, 0.4f, 2.5f, 2f };
			bool flag = _hornStepIndex % 2 == 0 && _hornStepIndex < 7;
			if (_controlsOverrider != null && _controlsOverrider.Horn != null)
			{
				_controlsOverrider.Horn.Set(flag ? 1f : 0f);
			}
			if (_hornStepTimer >= array[_hornStepIndex])
			{
				_hornStepTimer = 0f;
				_hornStepIndex = (_hornStepIndex + 1) % array.Length;
			}
		}

		// CRITICAL INVARIANT [AIE-03]: Grade Equilibrium Model
		public void ComputeHillLaunchEquilibrium(out float reqForceN, out float eqThrottle, out float targetLaunchThrottle)
		{
			float num = ((_commandedReverser != 0f) ? _commandedReverser : ((_desiredReverser != 0f) ? _desiredReverser : TargetDirection));
			if (num == 0f)
			{
				num = 1f;
			}
			float b = ((_trainCar != null) ? (_trainCar.transform.forward.y * num) : 0f);
			float num2 = ConsistTotalMassTons * 1000f;
			float num3 = num2 * 9.81f * Mathf.Max(0f, b);
			float num4 = num2 * 9.81f * 0.002f;
			float num5 = num2 * 0.1f;
			float num6 = num3 + num4;
			reqForceN = num6 + num5;
			float maxRatedTractiveEffortNewtons = MaxRatedTractiveEffortNewtons;
			eqThrottle = Mathf.Clamp01(num6 / maxRatedTractiveEffortNewtons);
			targetLaunchThrottle = Mathf.Clamp01(reqForceN / maxRatedTractiveEffortNewtons);
			if (IsLocoDM3)
			{
				eqThrottle = Mathf.Max(eqThrottle, 0.7f);
				targetLaunchThrottle = Mathf.Max(targetLaunchThrottle, 0.85f);
			}
			else if (IsLocoDH4)
			{
				eqThrottle = Mathf.Max(eqThrottle, 0.45f);
				targetLaunchThrottle = Mathf.Max(targetLaunchThrottle, 0.6f);
			}
			else if (IsLocoDE2)
			{
				eqThrottle = Mathf.Max(eqThrottle, 0.25f);
				targetLaunchThrottle = Mathf.Max(targetLaunchThrottle, 0.4f);
			}
			else if (IsLocoDE6)
			{
				eqThrottle = Mathf.Max(eqThrottle, 0.2f);
				targetLaunchThrottle = Mathf.Max(targetLaunchThrottle, 0.35f);
			}
		}

		private bool IsRearRollbackPathObstructed(out float obstDist)
		{
			obstDist = float.PositiveInfinity;
			if (_trainCar == null)
			{
				return false;
			}

			float revDir = (_commandedReverser != 0f)
				? _commandedReverser
				: ((_desiredReverser != 0f) ? _desiredReverser : ((_ambientLockedReverser != 0f) ? (0f - _ambientLockedReverser) : -1f));

			TrainCar revLeadCar;
			Bogie revLeadBogie;
			TrainCar revTrailCar;
			Bogie revTrailBogie;
			ResolveTurnaroundLeadingAndTrailingCars(revDir, out revLeadCar, out revLeadBogie, out revTrailCar, out revTrailBogie);

			TrainCar trainCar = revLeadCar ?? _trainCar;
			RailTrack curTrack = (revLeadBogie != null && revLeadBogie.track != null) ? revLeadBogie.track : null;
			double curSpan = (revLeadBogie != null && revLeadBogie.traveller != null) ? revLeadBogie.traveller.Span : 0.0;

			if (curTrack == null)
			{
				List<TrainCar> list = ((_registeredConsistCars.Count > 0) ? _registeredConsistCars : ((_trainCar.trainset != null) ? _trainCar.trainset.cars : null));
				if (list != null && list.Count > 1)
				{
					float maxDist = 0f;
					Vector3 position = _trainCar.transform.position;
					for (int i = 0; i < list.Count; i++)
					{
						TrainCar candidate = list[i];
						if (candidate == null) continue;
						float d = Vector3.Distance(position, candidate.transform.position);
						if (d > maxDist)
						{
							maxDist = d;
							trainCar = candidate;
						}
					}
				}
				if (trainCar == null)
				{
					return false;
				}
				Bogie fallbackBogie = (trainCar.RearBogie != null && trainCar.RearBogie.track != null)
					? trainCar.RearBogie
					: trainCar.FrontBogie;
				if (fallbackBogie == null || fallbackBogie.track == null)
				{
					return false;
				}
				curTrack = fallbackBogie.track;
				curSpan = (fallbackBogie.traveller != null) ? fallbackBogie.traveller.Span : 0.0;
			}

			Trainset myTrainset = (trainCar.trainset != null) ? trainCar.trainset : _trainCar.trainset;
			if (RailGraph.Instance != null && RailGraph.Instance.IsTrackOccupied(curTrack, null, myTrainset))
			{
				obstDist = 15f;
				return true;
			}

			Vector3 worldDir = _trainCar.transform.forward * ((revDir >= 0f) ? 1f : -1f);
			float scanDir = 1f;
			if (curTrack.curve != null && curTrack.curve.length > 0.1f)
			{
				float tBogie = Mathf.Clamp01((float)(curSpan / (double)curTrack.curve.length));
				Vector3 trackTan = curTrack.curve.GetTangentAt(tBogie);
				if (trackTan.sqrMagnitude > 0.001f)
				{
					scanDir = (Vector3.Dot(worldDir, trackTan) >= 0f) ? 1f : -1f;
				}
			}

			var upcoming = new List<RailTrack>(6);
			float accumDist = (curTrack.curve != null)
				? ((scanDir >= 0f) ? Mathf.Max(0f, curTrack.curve.length - (float)curSpan) : Mathf.Max(0f, (float)curSpan))
				: 0f;

			RailTrack walkTrack = curTrack;
			bool walkFwd = scanDir >= 0f;
			for (int step = 0; step < 6 && accumDist <= 100f; step++)
			{
				RailTrack nextTrack = null;
				Junction exitJunc = walkFwd ? walkTrack.outJunction : walkTrack.inJunction;
				if (exitJunc != null)
				{
					if (exitJunc.inBranch != null && exitJunc.inBranch.track == walkTrack)
					{
						if (exitJunc.outBranches != null && exitJunc.selectedBranch >= 0 && exitJunc.selectedBranch < exitJunc.outBranches.Count &&
							exitJunc.outBranches[exitJunc.selectedBranch] != null)
						{
							nextTrack = exitJunc.outBranches[exitJunc.selectedBranch].track;
						}
					}
					else if (exitJunc.inBranch != null && exitJunc.inBranch.track != walkTrack)
					{
						nextTrack = exitJunc.inBranch.track;
					}
				}
				else if (RailGraph.Instance != null)
				{
					RailEdge walkEdge = RailGraph.Instance.GetEdge(walkTrack);
					RailNode exitNode = (walkEdge != null) ? (walkFwd ? walkEdge.ToNode : walkEdge.FromNode) : null;
					if (exitNode != null && !exitNode.IsDeadEnd && exitNode.IncidentEdges != null)
					{
						for (int e = 0; e < exitNode.IncidentEdges.Count; e++)
						{
							RailEdge other = exitNode.IncidentEdges[e];
							if (other != null && other.Track != null && other.Track != walkTrack)
							{
								nextTrack = other.Track;
								break;
							}
						}
					}
				}

				if (nextTrack == null || nextTrack.curve == null || nextTrack == curTrack || upcoming.Contains(nextTrack))
					break;

				upcoming.Add(nextTrack);

				if (RailGraph.Instance != null && RailGraph.Instance.IsTrackOccupied(nextTrack, null, myTrainset))
				{
					obstDist = Mathf.Max(1f, accumDist);
					return true;
				}

				Vector3 curExitPos = (walkTrack.curve != null)
					? (walkFwd ? walkTrack.curve.GetPointAt(1f) : walkTrack.curve.GetPointAt(0f))
					: nextTrack.curve.GetPointAt(0f);
				walkFwd = Vector3.Distance(curExitPos, nextTrack.curve.GetPointAt(0f)) <= Vector3.Distance(curExitPos, nextTrack.curve.GetPointAt(1f));
				accumDist += nextTrack.curve.length;
				walkTrack = nextTrack;
			}

			float liveObsDist;
			RailTrack obsTrack;
			TrainCar obsCar;
			Vector3 obsDir;
			if (SignalRegistry.TryFindUpcomingObstacle(
				curTrack,
				curSpan,
				scanDir,
				upcoming,
				myTrainset,
				out liveObsDist,
				trainCar,
				out obsTrack,
				out obsCar,
				out obsDir) && liveObsDist <= 100f)
			{
				obstDist = liveObsDist;
				return true;
			}

			return false;
		}

		public static string GetCardinalBearing(Vector3 fromPos, Vector3 toPos)
		{
			Vector3 vector = toPos - fromPos;
			vector.y = 0f;
			if (vector.sqrMagnitude < 100f)
			{
				return "near";
			}
			float num = Mathf.Atan2(vector.x, vector.z) * 57.29578f;
			if (num < 0f)
			{
				num += 360f;
			}
			if (num >= 337.5f || num < 22.5f)
			{
				return "North";
			}
			if (num >= 22.5f && num < 67.5f)
			{
				return "Northeast";
			}
			if (num >= 67.5f && num < 112.5f)
			{
				return "East";
			}
			if (num >= 112.5f && num < 157.5f)
			{
				return "Southeast";
			}
			if (num >= 157.5f && num < 202.5f)
			{
				return "South";
			}
			if (num >= 202.5f && num < 247.5f)
			{
				return "Southwest";
			}
			if (num >= 247.5f && num < 292.5f)
			{
				return "West";
			}
			return "Northwest";
		}

		private void NotifyPermanentStall()
		{
			if (_stalledNotificationCooldown > 0f)
			{
				return;
			}
			_stalledNotificationCooldown = 30f;
			string locoId = LocoId;
			if (IsWorkerDriven)
			{
				StationController stationController = null;
				float num = float.MaxValue;
				Vector3 vector = ((_trainCar != null) ? _trainCar.transform.position : Vector3.zero);
				if (StationController.allStations != null)
				{
					foreach (StationController allStation in StationController.allStations)
					{
						if (!(allStation == null))
						{
							float num2 = Vector3.Distance(vector, allStation.transform.position);
							if (num2 < num)
							{
								num = num2;
								stationController = allStation;
							}
						}
					}
				}
				string text = "Yard";
				string text2 = "near";
				if (stationController != null)
				{
					text = ((stationController.stationInfo != null && !string.IsNullOrEmpty(stationController.stationInfo.Name)) ? stationController.stationInfo.Name : ((stationController.stationInfo != null) ? stationController.stationInfo.YardID : "Yard"));
					text2 = GetCardinalBearing(stationController.transform.position, vector);
				}
				float num3 = num / 1000f;
				string message = string.Format("Worker {0} failed to deliver: Consist stalled on steep grade. Location: {1:F1} km {2} of {3}. Train secured with brakes.", locoId, num3, text2, text);
				if (WorkerManager.Instance != null)
				{
					WorkerManager.Instance.ShowToast(message, "[AI Worker Dispatcher]", 10f);
				}
				return;
			}
			if (TrafficManager.Instance != null)
			{
				TrafficManager.Instance.RegisterStalledAmbientEngineer(this);
			}
			string message2 = string.Format("AI Train {0} stalled on grade. Consist exceeds hauling capacity. [Press K to Despawn]", locoId);
			if (WorkerManager.Instance == null)
			{
				return;
			}
			WorkerManager.Instance.ShowToast(message2, "[AI Traffic]", 10f, "Despawn Stalled Train (K)", delegate
			{
				if (TrafficManager.Instance != null)
				{
					TrafficManager.Instance.DespawnFirstStalledAmbientTrain();
				}
			});
		}

		private float ComputeAcceleratingThrottle(float dt)
		{
			float num = TargetSpeedKmh - CurrentSpeedKmh;
			if (num <= 0f)
			{
				_rampThrottle = Mathf.MoveTowards(_rampThrottle, 0f, 0.2f * dt);
				_hillAssistBoost = Mathf.MoveTowards(_hillAssistBoost, 0f, 0.2f * dt);
				return 0f;
			}
			float num2 = ((_commandedReverser != 0f) ? _commandedReverser : ((_desiredReverser != 0f) ? _desiredReverser : TargetDirection));
			if (num2 == 0f)
			{
				num2 = 1f;
			}
			float num3 = 0f;
			if (_trainCar != null)
			{
				num3 = _trainCar.transform.forward.y * num2;
			}
			bool isLocoDM = IsLocoDM3;
			bool flag = num3 > 0.0015f;
			bool flag2 = CurrentAccelerationMs2 < 0.08f && num > 3f;
			string text = ((_trainCar != null && _trainCar.carLivery != null) ? _trainCar.carLivery.id : "");
			bool flag3 = _trainCar != null && (_trainCar.carType == TrainCarType.LocoShunter || text.IndexOf("DE2", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Shunter", StringComparison.OrdinalIgnoreCase) >= 0);
			float num4 = 0.28f;
			if (HillStage == HillLaunchStage.MomentumRunUp)
			{
				num4 = 1f;
			}
			else if (IsHillLaunching || HillStage != 0)
			{
				num4 = Mathf.Max(0.4f, Mathf.Min(1f, HillEquilibriumThrottle + 0.2f));
			}
			else if (CurrentSpeedKmh < 6f)
			{
				// CRITICAL INVARIANT [AIE-25]: 0.40 x 120 kN = 48 kN is below the grade resistance of a normal
				// 3-4 car worker consist, which is why a DE2 could never hold the band and pumped power/brake.
				// Only the DE2 / LocoShunter "on a grade" branch moves (0.40 -> 0.55 = 66 kN); the flat-ground
				// ceilings, the flag3 shortcut and every other locomotive are untouched.
				num4 = ((!flag) ? (isLocoDM ? 0.85f : 0.28f) : (isLocoDM ? 1f : ((!flag3) ? ((num3 > 0.015f) ? 0.85f : 0.7f) : 0.55f)));
			}
			else if (!(CurrentSpeedKmh < 15f))
			{
				num4 = ((!(CurrentSpeedKmh < 25f)) ? 1f : Mathf.Lerp(isLocoDM ? 0.9f : 0.75f, 1f, (CurrentSpeedKmh - 15f) / 10f));
			}
			else
			{
				float a = ((!flag) ? (isLocoDM ? 0.85f : 0.28f) : (isLocoDM ? 0.95f : 0.65f));
				num4 = Mathf.Lerp(a, isLocoDM ? 1f : 0.75f, (CurrentSpeedKmh - 6f) / 9f);
			}
			if (CurrentSpeedKmh < 20f && (flag || flag2))
			{
				if (CurrentAccelerationMs2 < 0.1f)
				{
					float num5 = ((flag && num3 > 0.015f) ? 0.16f : 0.1f);
					float target = (isLocoDM ? 0.85f : 0.6f);
					_hillAssistBoost = Mathf.MoveTowards(_hillAssistBoost, target, num5 * dt);
				}
				else if (CurrentAccelerationMs2 > 0.2f)
				{
					_hillAssistBoost = Mathf.MoveTowards(_hillAssistBoost, 0f, 0.06f * dt);
				}
			}
			else
			{
				_hillAssistBoost = Mathf.MoveTowards(_hillAssistBoost, 0f, 0.1f * dt);
			}
			float num6 = Mathf.Clamp01(num4 + _hillAssistBoost);
			if (_rampThrottle < 0.15f && (CurrentSpeedKmh < 1f || isLocoDM))
			{
				if (HillStage == HillLaunchStage.MomentumRunUp)
				{
					_rampThrottle = 0.85f;
				}
				else if (IsHillLaunching || HillStage != 0)
				{
					_rampThrottle = Mathf.Max(0.2f, HillEquilibriumThrottle);
				}
				else if (isLocoDM)
				{
					_rampThrottle = ((!flag) ? 0.75f : ((num3 > 0.01f) ? 0.8f : 0.75f));
				}
				else
				{
					_rampThrottle = ((!flag) ? 0.12f : (flag3 ? 0.22f : 0.35f));
				}
			}
			if (CurrentAccelerationMs2 < 0.12f)
			{
				float num7 = ((CurrentSpeedKmh < 6f) ? 0.05f : 0.07f);
				if ((flag || flag2) && CurrentAccelerationMs2 < 0.05f)
				{
					num7 = (isLocoDM ? 1.4f : 0.12f);
				}
				if (HillStage != HillLaunchStage.SandedRetry && HillStage != HillLaunchStage.MomentumRunUp)
				{
					float trackWetness = GetTrackWetness();
					if (trackWetness > 0.01f)
					{
						num7 *= 1f - 0.35f * trackWetness;
					}
				}
				_rampThrottle += num7 * dt;
			}
			else if (CurrentAccelerationMs2 > 0.3f)
			{
				_rampThrottle -= 0.07f * dt;
			}
			if (num < 4f)
			{
				float b = Mathf.Clamp01(num / 4f);
				num6 = Mathf.Min(num6, b);
			}
			_rampThrottle = Mathf.Clamp(_rampThrottle, 0f, num6);
			float tractionAuthorityMultiplier = GetTractionAuthorityMultiplier();
			if (_rampThrottle > num6 * tractionAuthorityMultiplier)
			{
				_rampThrottle = Mathf.MoveTowards(_rampThrottle, num6 * tractionAuthorityMultiplier, 2f * dt);
			}
			return _rampThrottle;
		}

		private float ComputeCruisingThrottle(float dt)
		{
			float num = TargetSpeedKmh - CurrentSpeedKmh;
			float target = ThrottlePID.Update(TargetSpeedKmh, CurrentSpeedKmh, dt);
			// CRITICAL INVARIANT [AIE-25]: cruise regulation carries a grade feed-forward term. A pure PID cannot
			// hold target speed on a grade with a DE2 (120 kN) or DH4 (220 kN), so `num` crossed the bands and the
			// FSM pumped Cruise->Coast->Brake->Accelerate. gradeSin * 20f mirrors the proven equilibrium model
			// already used by ApplyTurnaroundDriveControl and ComputeAcceleratingThrottle. Slew 0.06 -> 0.10/s
			// (full travel 10 s instead of 16.7 s) still smooth, ~40 % faster recovery. No brake authority added.
			float fleetDir = ((_commandedReverser != 0f) ? _commandedReverser : ((_desiredReverser != 0f) ? _desiredReverser : TargetDirection));
			float gradeSin = ((_trainCar != null) ? Vector3.Dot(_trainCar.transform.forward * fleetDir, Vector3.up) : 0f);
			if (gradeSin > 0.002f)
			{
				target = Mathf.Max(target, Mathf.Clamp(gradeSin * 20f, 0f, 0.55f));
			}
			_rampThrottle = Mathf.MoveTowards(_rampThrottle, Mathf.Clamp01(target), 0.10f * dt);
			return _rampThrottle * GetTractionAuthorityMultiplier();
		}

		private void UpdateStateMachine(float dt)
		{
			float num = TargetSpeedKmh - CurrentSpeedKmh;
			if ((State == EngineState.Accelerating || State == EngineState.Cruising || State == EngineState.Starting) && ((_controlsOverrider != null && _controlsOverrider.EngineOnReader != null && !_controlsOverrider.EngineOnReader.IsOn) || HasAnyStoppedConsistLoco()))
			{
				_stallRestartCooldown -= dt;
				if (_stallRestartCooldown <= 0f)
				{
					_stallRestartCooldown = 2f;
					CycleBreakerLever();
				}
			}
			if (_brakeHoldTimer > 0f)
			{
				_brakeHoldTimer -= dt;
			}
			bool flag = CurrentPath != null && CurrentPath.Tracks != null && CurrentPath.Tracks.Count > 0 && CurrentPathTrackIndex >= CurrentPath.Tracks.Count - 1;
			RailTrack railTrack = null;
			if (_trainCar != null)
			{
				if (_trainCar.FrontBogie != null && _trainCar.FrontBogie.track != null)
				{
					railTrack = _trainCar.FrontBogie.track;
				}
				else if (_trainCar.RearBogie != null && _trainCar.RearBogie.track != null)
				{
					railTrack = _trainCar.RearBogie.track;
				}
			}
			if (!flag && railTrack != null && CurrentPath != null && CurrentPath.Tracks != null && CurrentPath.Tracks.Count > 0)
			{
				RailTrack railTrack2 = CurrentPath.Tracks[CurrentPath.Tracks.Count - 1];
				if (railTrack == railTrack2 || (!string.IsNullOrEmpty(DestinationTrackName) && railTrack.name == DestinationTrackName))
				{
					flag = true;
				}
			}
			bool flag2 = false;
			bool arrivedWithEntryOverhang = false;
			if ((IsStationDestination || IsTerminusDestination) && CurrentSpeedKmh < 0.5f && StationaryTimer >= 2f)
			{
				// If Co-Pilot manually pushed onto the final Destination Reverse Shove track and parked cleanly, finalize arrival.
				if (State == EngineState.CoPilotStandby && _destinationShovePlan != null && _destinationShoveStage == DestinationShoveStage.None
					&& IsDestinationShoveConsistParkedCleanly(_destinationShovePlan.DestTrack, _destinationShovePlan.DestEntrySwitch))
				{
					ClearDestinationShoveState();
					HasArrivedAtDestination = true;
					EnterTerminusStop();
					return;
				}

				RailTrack resolvedDestTrack;
				bool destForward;
				bool isTwoOpenSides;
				GetDestinationTrackOrientation(out resolvedDestTrack, out destForward, out isTwoOpenSides);
				if (resolvedDestTrack == null && CurrentPath != null && CurrentPath.Tracks != null && CurrentPath.Tracks.Count > 0)
				{
					resolvedDestTrack = CurrentPath.Tracks[CurrentPath.Tracks.Count - 1];
				}
				float effDistToDest = Mathf.Max(0f, DistanceToDestination - GetLeadingMUOverhangMeters());
				if (effDistToDest <= 6f)
				{
					if (_destinationShovePlan != null && _destinationShoveStage == DestinationShoveStage.None)
					{
						if (IsDestinationShovePullPastClear())
						{
							flag2 = true;
						}
						else if (State != EngineState.CoPilotStandby && DistanceToObstacle > 12f)
						{
							TargetSpeedKmh = Mathf.Max(TargetSpeedKmh, 5f);
						}
					}
					else
					{
						flag2 = true;
						if (flag && resolvedDestTrack != null && !IsConsistClearOnDestinationTrack(resolvedDestTrack, destForward, isTwoOpenSides))
						{
							arrivedWithEntryOverhang = true;
						}
					}
				}
				else if (flag)
				{
					bool flag3 = DistanceToObstacle < 12f;
					bool flag4 = effDistToDest <= 12f;
					bool flag5 = (_destinationShovePlan != null && _destinationShoveStage == DestinationShoveStage.None)
						? IsDestinationShovePullPastClear()
						: IsConsistClearOnDestinationTrack(resolvedDestTrack, destForward, isTwoOpenSides);
					if (!flag5 && !flag3 && effDistToDest > 6f)
					{
						TargetSpeedKmh = Mathf.Max(TargetSpeedKmh, 5f);
					}
					if (effDistToDest <= 6f || (flag3 && CurrentSpeedKmh < 1.5f) || (flag4 && flag5))
					{
						if (_destinationShovePlan != null && _destinationShoveStage == DestinationShoveStage.None)
						{
							if (IsDestinationShovePullPastClear())
							{
								flag2 = true;
							}
						}
						else
						{
							flag2 = true;
							if (!flag5)
							{
								arrivedWithEntryOverhang = true;
							}
						}
					}
				}
			}
			if (flag2 && _destinationShovePlan != null && _destinationShoveStage == DestinationShoveStage.None)
			{
				if (State != EngineState.CoPilotStandby)
				{
					InitiateDestinationReverseShove();
				}
				return;
			}
			if (flag2)
			{
				HasArrivedAtDestination = true;
			}
			if (flag2 && State != EngineState.TerminusStop && State != EngineState.StationHold)
			{
				if (arrivedWithEntryOverhang && Main.ModEntry != null && Main.ModEntry.Logger != null)
				{
					Main.ModEntry.Logger.Warning(string.Format("[AITraffic] Train '{0}' arrived at destination '{1}' at primary stop point with rear overhanging entry switch (consist longer than clear headroom before exit signal/switch).", LocoId, DestinationTrackName ?? "Destination"));
				}
				if (IsTerminusDestination)
				{
					EnterTerminusStop();
					return;
				}
				if (IsStationDestination)
				{
					EnterStationHold();
					return;
				}
			}
			if (State == EngineState.CoPilotStandby)
			{
				return;
			}
			switch (State)
			{
			case EngineState.Idle:
			{
				_commandedThrottle = 0f;
				_commandedDynamicBrake = 0f;
				_rampThrottle = 0f;
				_commandedReverser = _desiredReverser;
				float f = ((_trainCar != null) ? _trainCar.transform.forward.y : 0f);
				bool flag6 = Mathf.Abs(f) > 0.002f || _isEmergencyStop || _isHoldingAtLoop;
				_commandedTrainBrake = (flag6 ? 1f : 0.85f);
				_commandedIndependentBrake = 1f;
				if (TargetSpeedKmh > 1f && !_isEmergencyStop && !_isHoldingAtLoop)
				{
					State = EngineState.Starting;
				}
				break;
			}
			case EngineState.Starting:
			{
				_commandedReverser = _desiredReverser;
				float num9 = ((_trainCar != null) ? (_trainCar.transform.forward.y * _desiredReverser) : 0f);
				bool flag7 = Mathf.Abs(num9) > 0.002f || (_trainCar != null && Mathf.Abs(_trainCar.transform.forward.y) > 0.002f);
				_commandedTrainBrake = (flag7 ? 1f : 0.85f);
				_commandedDynamicBrake = 0f;
				_rampThrottle = 0f;
				bool flag8 = ConsistCarCount <= 1;
				_commandedIndependentBrake = (flag8 ? 1f : 0f);
				ReleaseAllConsistHandbrakes();
				if (!(Mathf.Abs(_currentReverser - _desiredReverser) < 0.1f))
				{
					break;
				}
				if (num9 > 0.005f)
				{
					if (HillStage == HillLaunchStage.None)
					{
						HillStage = ((!IsPrecipitationActive()) ? HillLaunchStage.CleanStart : HillLaunchStage.SandedRetry);
						_hillStagnationTimer = 0f;
						_stage2ContinuousSandingTimer = 0f;
						_hillGroundProgressWindowTimer = 0f;
						if (_trainCar != null)
						{
							_hillGroundWindowStartPos = _trainCar.transform.position;
						}
						// CRITICAL INVARIANT [AIE-21]: a brand-new launch starts with zero run-up history and zero
						// progress credit; the latch is armed from the position the locomotive is standing on.
						_momentumRunUpAttempts = 0;
						_stageEntryPosition = ((_trainCar != null) ? _trainCar.transform.position : Vector3.zero);
						_hasMadeProgressSinceStageEntry = false;
					}
				}
				else
				{
					HillStage = HillLaunchStage.None;
					_hillStagnationTimer = 0f;
					_stage2ContinuousSandingTimer = 0f;
					_hillGroundProgressWindowTimer = 0f;
					_momentumRunUpAttempts = 0;
					_hasMadeProgressSinceStageEntry = false;
				}
				State = EngineState.Accelerating;
				break;
			}
			case EngineState.Accelerating:
			{
				_commandedReverser = _desiredReverser;
				_commandedDynamicBrake = 0f;
				float num10 = ((_commandedReverser != 0f) ? _commandedReverser : ((_desiredReverser != 0f) ? _desiredReverser : TargetDirection));
				if (num10 == 0f)
				{
					num10 = 1f;
				}
				float num11 = ((_trainCar != null) ? (_trainCar.transform.forward.y * num10) : 0f);
				float num12 = ((_trainCar != null) ? _trainCar.GetForwardSpeed() : 0f);
				float num13 = num12 * num10;
				bool isLocoDM = IsLocoDM3;
				bool flag9 = isLocoDM && (_dm3Controller == null || _dm3Controller.IsInNeutral || _dm3Controller.IsShifting || _dm3Controller.CurrentGearIndex <= 1);
				bool flag10 = num11 > 0.005f;
				bool flag11 = num11 < -0.003f;
				bool flag12 = flag10 && CurrentSpeedKmh < 5f;
				bool flag13 = ConsistCarCount <= 1;
				// CRITICAL INVARIANT [AIE-21]: while the DM3 transmission is shifting (or re-engaging inside its 3.5 s
				// re-engage cooldown) the locomotive physically CANNOT pull. That interval is expected downtime, not
				// stagnation: it freezes the stagnation/ladder evidence and suppresses the brake slam below, otherwise
				// a healthy L-020 launch is scored as a permanent stall.
				bool dm3GearboxBusy = _dm3Controller != null && _dm3Controller.IsDM3 && (_dm3Controller.IsShifting || _dm3Controller.IsInNeutral);
				IsHillLaunching = flag12 && num13 < 0.2f;
				if (flag12)
				{
					if (HillStage == HillLaunchStage.None)
					{
						HillStage = ((!IsSanderWetConditionMet()) ? HillLaunchStage.CleanStart : HillLaunchStage.SandedRetry);
						_hillStagnationTimer = 0f;
						_stage2ContinuousSandingTimer = 0f;
						_hillGroundProgressWindowTimer = 0f;
						if (_trainCar != null)
						{
							_hillGroundWindowStartPos = _trainCar.transform.position;
						}
						// CRITICAL INVARIANT [AIE-21]: a brand-new launch starts with zero run-up history and zero
						// progress credit; the latch is armed from the position the locomotive is standing on.
						_momentumRunUpAttempts = 0;
						_stageEntryPosition = ((_trainCar != null) ? _trainCar.transform.position : Vector3.zero);
						_hasMadeProgressSinceStageEntry = false;
					}
					if (HillStage == HillLaunchStage.GradeRetreat)
					{
						_commandedReverser = (_desiredReverser = 0f - num10);
						_commandedThrottle = 0f;
						_rampThrottle = 0f;
						_commandedIndependentBrake = 0f;
						if (_controlsOverrider != null && _controlsOverrider.Sander != null)
						{
							_controlsOverrider.Sander.Set(0f);
						}
						float obstDist;
						bool flag14 = IsRearRollbackPathObstructed(out obstDist);
						if (flag14 && obstDist < 30f)
						{
							_commandedTrainBrake = 1f;
							_currentTrainBrake = 1f;
						}
						else
						{
							float num14 = Mathf.Abs(num12) * 3.6f;
							if (num14 > 9f)
							{
								_commandedTrainBrake = Mathf.MoveTowards(_commandedTrainBrake, 0.75f, 0.8f * dt);
							}
							else if (num14 < 6f)
							{
								_commandedTrainBrake = Mathf.MoveTowards(_commandedTrainBrake, 0.2f, 0.5f * dt);
							}
							else
							{
								_commandedTrainBrake = Mathf.MoveTowards(_commandedTrainBrake, 0.45f, 0.3f * dt);
							}
						}
						float num15 = Vector3.Distance(_trainCar.transform.position, _rollbackStartPosition);
						float num16 = Mathf.Abs(_trainCar.transform.forward.y);
						bool flag15 = num16 < 0.005f;
						bool flag16 = num15 >= 200f;
						if (flag15 || flag16 || (flag14 && obstDist < 30f))
						{
							_commandedTrainBrake = 1f;
							_currentTrainBrake = 1f;
							if (Mathf.Abs(num12) < 0.08f)
							{
								_desiredReverser = num10;
								_commandedReverser = num10;
								_hasAttemptedMomentumRunUp = true;
								_hillStagnationTimer = 0f;
								// CRITICAL INVARIANT [AIE-22]: count only real run-up attempts and re-arm the progress
								// latch from the launch position. This is the ONLY increment site of
								// _momentumRunUpAttempts in the whole file.
								_momentumRunUpAttempts++;
								_stageEntryPosition = ((_trainCar != null) ? _trainCar.transform.position : Vector3.zero);
								_hasMadeProgressSinceStageEntry = false;
								HillStage = HillLaunchStage.MomentumRunUp;
							}
						}
					}
					else
					{
						if (HillStage == HillLaunchStage.PermanentStall)
						{
							// CRITICAL INVARIANT [AIE-22]: terminal and ONE-SHOT. The old body re-clamped and re-toasted
							// on every frame that still satisfied flag12, faked a terminus arrival (which COMPLETED the
							// job through HandleTaskTerminusArrival) and never released reservations. Now the train is
							// secured once through the non-arrival terminus path and the stall is logged once.
							if (!_parkedStateLatched)
							{
								IsPermanentlyStalled = true;
								// §7.3 of the scout report: the ladder and NotifyPermanentStall never wrote to the
								// logger, which is why Issue 2 could not be diagnosed. This is the missing breadcrumb.
								if (Main.ModEntry != null)
								{
									Main.ModEntry.Logger.Warning(string.Format("[AITraffic] '{0}' PERMANENTLY STALLED: stage {1}, speed {2:0.00} km/h, gear {3}, run-up attempts {4}.", LocoId, HillStage, CurrentSpeedKmh, ((_dm3Controller != null) ? _dm3Controller.CurrentGearIndex : 0), _momentumRunUpAttempts));
								}
								NotifyPermanentStall();
								EnterTerminusStop(false);
							}
							break;
						}
						if (HillStage == HillLaunchStage.CleanStart && IsSanderWetConditionMet())
						{
							HillStage = HillLaunchStage.SandedRetry;
							_hillStagnationTimer = 0f;
							_stage2ContinuousSandingTimer = 0f;
							_stageEntryPosition = ((_trainCar != null) ? _trainCar.transform.position : Vector3.zero);
							_hasMadeProgressSinceStageEntry = false;
						}
						if (HillStage == HillLaunchStage.SandedRetry)
						{
							// CRITICAL INVARIANT [AIE-21] preserved: dm3GearboxBusy still freezes the STAGNATION clock and
							// its 6 s ground-progress window everywhere else. It is dropped ONLY here, because freezing
							// _stage2ContinuousSandingTimer during low-gear shifting is what made continuous sanding
							// impossible to time out during DM3 run-around work.
							bool canClockStage2 = _commandedTrainBrake <= 0.15f && _currentTrainBrake <= 0.15f;
							if (canClockStage2)
							{
								_stage2ContinuousSandingTimer += dt;
							}
							// CRITICAL INVARIANT [AIE-21]: a rolling, progressing launch is never abandoned for a rollback
							// just because the sand window expired — that transition manufactured the very rollback →
							// run-up → stall chain this SPEC removes.
							if (_stage2ContinuousSandingTimer >= 11f && CurrentSpeedKmh < 1f && !_hasMadeProgressSinceStageEntry && num11 >= 0.005f)
							{
								_stage2ContinuousSandingTimer = 0f;
								_hillStagnationTimer = 0f;
								_hillGroundProgressWindowTimer = 0f;
								// CRITICAL INVARIANT [AIE-21]: a new descending stage starts its own evidence window.
								_stageEntryPosition = ((_trainCar != null) ? _trainCar.transform.position : Vector3.zero);
								_hasMadeProgressSinceStageEntry = false;
								_commandedTrainBrake = 1f;
								_currentTrainBrake = 1f;
								_commandedThrottle = 0f;
								_rampThrottle = 0f;
								HillStage = HillLaunchStage.GradeRetreat;
								_rollbackStartPosition = ((_trainCar != null) ? _trainCar.transform.position : Vector3.zero);
								if (Main.IsDebugLoggingEnabled)
								{
									Main.LogDebug(string.Format("[AITraffic] Train '{0}' exceeded continuous sanding timeout (11s) on hill. Initiating Grade Retreat.", LocoId));
								}
								break;
							}
						}
						else
						{
							_stage2ContinuousSandingTimer = 0f;
						}
						float reqForceN;
						float eqThrottle;
						float targetLaunchThrottle;
						ComputeHillLaunchEquilibrium(out reqForceN, out eqThrottle, out targetLaunchThrottle);
						HillEquilibriumThrottle = eqThrottle;
						if (HillStage == HillLaunchStage.CleanStart)
						{
							_sanderRequested = false;
							if (_controlsOverrider != null && _controlsOverrider.Sander != null)
							{
								_controlsOverrider.Sander.Set(0f);
							}
						}
						else
						{
							_sanderRequested = true;
							// CRITICAL INVARIANT [AIE-25]: this ladder runs at :2213, i.e. AFTER UpdateSanderActuation
							// at :2209, so it is the last sander write of the frame. It may therefore only force the
							// valve OPEN while the launch is genuinely failing; writing 0f here would overwrite the
							// 3 s-on / 1 s-off duty cycle that the progressing SandedRetry retry must get. The
							// OFF half of the duty cycle is owned by UpdateSanderActuation (7653-7686).
							if (_controlsOverrider != null && _controlsOverrider.Sander != null && IsSandingWarranted())
							{
								_controlsOverrider.Sander.Set(1f);
							}
						}
						if (isLocoDM && _dm3Controller != null)
						{
							if (_dm3Controller.IsInNeutral || _dm3Controller.IsShifting)
							{
								// CRITICAL INVARIANT [AIE-21]: cut tractive effort ONLY. Never slam the train brake for a
								// gear change: the old `_commandedTrainBrake = 1f` here re-applied a full service
								// application on every 0.95 s shift cycle (plus 3.5 s cooldown), which is exactly what
								// prevented the DM3 from ever regaining 1 km/h on a grade.
								_commandedThrottle = 0f;
								_rampThrottle = 0f;
								break;
							}
							if (_dm3Controller.CurrentGearIndex > 1 && !_dm3Controller.IsShifting)
							{
								_dm3Controller.BeginShift(1);
							}
						}
						_commandedThrottle = ComputeAcceleratingThrottle(dt);
						float currentThrottle = _currentThrottle;
						if (_isOverheated)
						{
							_commandedThrottle = 0f;
							_rampThrottle = 0f;
						}
						else if (HillStage == HillLaunchStage.MomentumRunUp)
						{
							_commandedThrottle = Mathf.Max(_commandedThrottle, 0.95f * GetTractionAuthorityMultiplier());
						}
						if (currentThrottle >= eqThrottle * 0.85f)
						{
							float num17 = ((HillStage == HillLaunchStage.MomentumRunUp) ? 0.6f : 0.35f);
							_commandedTrainBrake = Mathf.MoveTowards(_commandedTrainBrake, 0f, num17 * dt);
						}
						else
						{
							_commandedTrainBrake = 1f;
						}
						if (num13 < -0.04f)
						{
							float b = Mathf.Clamp01((0f - num13 - 0.04f) * 4f);
							_commandedTrainBrake = Mathf.Max(_commandedTrainBrake, b);
						}
						_commandedIndependentBrake = ((!flag13) ? 0f : ((currentThrottle < eqThrottle) ? 1f : Mathf.MoveTowards(_commandedIndependentBrake, 0f, 0.5f * dt)));
						if (num13 >= 0.15f || CurrentSpeedKmh >= 1f)
						{
							_commandedTrainBrake = 0f;
							if (CurrentSpeedKmh >= 5f && CurrentAccelerationMs2 >= 0.08f)
							{
								HillStage = HillLaunchStage.None;
								_sanderRequested = false;
								_hillStagnationTimer = 0f;
								_stage2ContinuousSandingTimer = 0f;
								_hillGroundProgressWindowTimer = 0f;
								// CRITICAL INVARIANT [AIE-22]: a successful launch wipes the run-up budget.
								_momentumRunUpAttempts = 0;
								_hasMadeProgressSinceStageEntry = false;
								if (_controlsOverrider != null && _controlsOverrider.Sander != null)
								{
									_controlsOverrider.Sander.Set(0f);
								}
							}
						}
						// CRITICAL INVARIANT [AIE-21]: stage progress latch. One metre of SIGNED forward movement, or
						// 1 km/h, permanently disarms escalation out of the CURRENT stage. The projection is taken along
						// the locomotive's own forward axis and flipped by the commanded travel direction, never a
						// direction-agnostic Vector3.Distance, so a rollback cannot be mistaken for progress.
						if (_trainCar != null)
						{
							Vector3 stageDelta = _trainCar.transform.position - _stageEntryPosition;
							float travelSign = ((_currentReverser < 0f) ? (-1f) : 1f);
							float signedProgress = Vector3.Dot(_trainCar.transform.forward, stageDelta) * travelSign;
							if (CurrentSpeedKmh >= StageProgressSpeedKmh || signedProgress >= StageProgressResetDistance)
							{
								_hasMadeProgressSinceStageEntry = true;
							}
						}
						bool flag17 = _commandedTrainBrake <= 0.15f && _currentTrainBrake <= 0.15f;
						// CRITICAL INVARIANT [AIE-21]: freeze, never decay, the 6 s ground window while the gearbox is busy or brakes are venting.
						if (!dm3GearboxBusy && flag17)
						{
							_hillGroundProgressWindowTimer += dt;
						}
						if (_hillGroundProgressWindowTimer >= 6f)
						{
							float num18 = ((_trainCar != null) ? Vector3.Distance(_trainCar.transform.position, _hillGroundWindowStartPos) : 0f);
							if (num18 < 1f && _commandedThrottle > 0.2f && CurrentSpeedKmh < 0.5f)
							{
								_hillStagnationTimer = Mathf.Max(_hillStagnationTimer, 3f);
							}
							_hillGroundProgressWindowTimer = 0f;
							if (_trainCar != null)
							{
								_hillGroundWindowStartPos = _trainCar.transform.position;
							}
						}
						bool flag18 = currentThrottle >= Mathf.Min(0.9f, targetLaunchThrottle * 0.9f);
						bool flag19 = CurrentAccelerationMs2 <= 0.02f && num13 < 0.2f;
						bool flag20 = _isWheelSlipping && num13 < 0.2f;
						bool flag21 = _commandedThrottle > 0.1f;
						bool flag22 = flag10 && flag17 && CurrentSpeedKmh < 0.5f && flag21;
						// CRITICAL INVARIANT [AIE-21]: while the DM3 gearbox is busy or brakes are still venting, the stagnation clock is FROZEN —
						// neither incremented nor decayed. Adding a `else` decay branch here would re-introduce the
						// [AIE-01] slip-grip ping-pong; removing this guard re-introduces the L-020 false stall.
						if (dm3GearboxBusy || !flag17)
						{
							// CRITICAL INVARIANT [AIE-21]: FROZEN - neither incremented nor decayed while the
							// gearbox is busy or the brakes are still venting. Do NOT delete this branch: the
							// trailing `else` would then decay the clock inside the freeze window ([AIE-01]
							// slip-grip ping-pong / L-020 false stall).
						}
						else if (flag17 && flag18 && flag19)
						{
							_hillStagnationTimer += dt;
						}
						else if (flag17 && flag20)
						{
							_hillStagnationTimer += dt * 0.8f;
						}
						else if (flag22)
						{
							_hillStagnationTimer += dt * 0.6f;
						}
						else
						{
							_hillStagnationTimer = Mathf.Max(0f, _hillStagnationTimer - 0.5f * dt);
						}
						// CRITICAL INVARIANT [AIE-21]: a stage that has demonstrably moved the train is never escalated
						// out of. The ladder advances only on fresh, progress-free evidence.
						if (_hillStagnationTimer >= 3f && !_hasMadeProgressSinceStageEntry)
						{
							_hillStagnationTimer = 0f;
							_stage2ContinuousSandingTimer = 0f;
							_hillGroundProgressWindowTimer = 0f;
							if (_trainCar != null)
							{
								_hillGroundWindowStartPos = _trainCar.transform.position;
							}
							// CRITICAL INVARIANT [AIE-21]: every stage entry re-arms the progress latch from the position
							// the stage actually starts from — evidence of a previous stage's launch is NEVER carried
							// over (that carry-over was the "started moving, then declared permanently stuck" bug).
							_stageEntryPosition = ((_trainCar != null) ? _trainCar.transform.position : Vector3.zero);
							_hasMadeProgressSinceStageEntry = false;
							_commandedTrainBrake = 1f;
							_currentTrainBrake = 1f;
							_commandedThrottle = 0f;
							_rampThrottle = 0f;
							if (HillStage == HillLaunchStage.CleanStart)
							{
								HillStage = HillLaunchStage.SandedRetry;
							}
							else if (HillStage == HillLaunchStage.SandedRetry && num11 >= 0.005f)
							{
								HillStage = HillLaunchStage.GradeRetreat;
								_rollbackStartPosition = ((_trainCar != null) ? _trainCar.transform.position : Vector3.zero);
							}
							else if (HillStage == HillLaunchStage.MomentumRunUp)
							{
								// CRITICAL INVARIANT [AIE-22]: a run-up may only be declared failed after
								// MaxMomentumRunUpAttempts real attempts AND with no progress since the stage began.
								// Otherwise fall back to a controlled rollback and try again — one bad run-up is not a
								// permanent stall.
								if (_momentumRunUpAttempts >= MaxMomentumRunUpAttempts && !_hasMadeProgressSinceStageEntry)
								{
									HillStage = HillLaunchStage.PermanentStall;
								}
								else
								{
									HillStage = HillLaunchStage.GradeRetreat;
									_rollbackStartPosition = ((_trainCar != null) ? _trainCar.transform.position : Vector3.zero);
									_stageEntryPosition = _rollbackStartPosition;
									_hasMadeProgressSinceStageEntry = false;
								}
							}
						}
					}
				}
				else if (flag11 && CurrentSpeedKmh < 3f)
				{
					_commandedThrottle = ComputeAcceleratingThrottle(dt);
					_commandedTrainBrake = Mathf.MoveTowards(_commandedTrainBrake, 0f, 0.35f * dt);
					_commandedIndependentBrake = (flag13 ? Mathf.MoveTowards(_commandedIndependentBrake, 0f, 0.5f * dt) : 0f);
				}
				else
				{
					_commandedIndependentBrake = 0f;
					if (_isOverheated && CurrentSpeedKmh < 0.5f)
					{
						_commandedTrainBrake = 1f;
						// CRITICAL INVARIANT [AIE-03]: Independent brake only when < 0.2 km/h.
						_commandedIndependentBrake = ((CurrentSpeedKmh < 0.2f) ? 1f : 0f);
					}
					else if (flag10 && num13 < -0.15f)
					{
						_commandedTrainBrake = Mathf.Max(_commandedTrainBrake, 0.2f);
					}
					else
					{
						_commandedTrainBrake = 0f;
					}
					_commandedThrottle = (_isOverheated ? 0f : ComputeAcceleratingThrottle(dt));
					HillStage = HillLaunchStage.None;
				}
				BrakePID.Reset();
				if (TargetSpeedKmh <= 0.01f || num < -3.5f)
				{
					_rampThrottle = 0f;
					_brakeHoldTimer = 3f;
					State = EngineState.Braking;
				}
				else if (Mathf.Abs(num) <= SpeedToleranceKmh)
				{
					State = EngineState.Cruising;
				}
				break;
			}
			case EngineState.Cruising:
			{
				_commandedReverser = _desiredReverser;
				_commandedIndependentBrake = 0f;
				_commandedTrainBrake = 0f;
				_commandedDynamicBrake = 0f;
				_commandedThrottle = ComputeCruisingThrottle(dt);
				BrakePID.Reset();
				float cruiseBrakeEntryDelta = (IsLocoDM3 && CurrentSpeedKmh >= 64.5f) ? -1.5f : -4f;
				if (TargetSpeedKmh <= 0.01f || num < cruiseBrakeEntryDelta)
				{
					_rampThrottle = 0f;
					_brakeHoldTimer = 3f;
					State = EngineState.Braking;
				}
				// CRITICAL INVARIANT [AIE-25]: split enter/exit bands. With SpeedToleranceKmh = 1f the FSM now
				// tolerates +-2.5 km/h inside Cruising and leaving it, so a 1 km/h wobble is no longer a state
				// change that wipes _rampThrottle. The Accelerating->Cruising |num| <= 1 test (9074) and every
				// Braking entry (+-3.5 / -4 km/h and _brakeHoldTimer = 3f) are deliberately unchanged.
				else if (num < -SpeedToleranceKmh * 2.5f)
				{
					State = EngineState.Coasting;
				}
				else if (num > SpeedToleranceKmh * 2.5f)
				{
					State = EngineState.Accelerating;
				}
				else if (TargetSpeedKmh > 0f && Mathf.Abs(_commandedThrottle) < 0.02f)
				{
					State = EngineState.Coasting;
				}
				break;
			}
			case EngineState.Coasting:
			{
				_commandedReverser = _desiredReverser;
				_commandedThrottle = 0f;
				// CRITICAL INVARIANT [AIE-25]: the COMMAND still goes to zero, only the stored ramp is retained and
				// bled off at 0.25/s, so leaving a coast no longer restarts the throttle from absolute zero (that
				// restart, at 0.08-0.10/s build-up against a 3.5/s brake, was the audible pump). No other state
				// may inherit this treatment without re-deriving the [AIE-01] hill-ladder timing.
				_rampThrottle = Mathf.MoveTowards(_rampThrottle, 0f, 0.25f * dt);
				bool canUseDynamicBrake = _hasDynamicBrake && !_isDynamicBrakeThermalCut && !_isOverheated;
				if (canUseDynamicBrake && num < 0f)
				{
					_commandedDynamicBrake = Mathf.Clamp01((0f - num) / 5f);
					_commandedTrainBrake = 0f;
				}
				else if (!canUseDynamicBrake && num < -0.8f)
				{
					_commandedDynamicBrake = 0f;
					_commandedTrainBrake = Mathf.Clamp((0f - num) * 0.04f, 0f, 0.2f);
				}
				else
				{
					_commandedDynamicBrake = 0f;
					_commandedTrainBrake = 0f;
				}
				float coastBrakeEntryDelta = (IsLocoDM3 && CurrentSpeedKmh >= 64.5f) ? -1.5f : -4f;
				if (TargetSpeedKmh <= 0.01f || num < coastBrakeEntryDelta)
				{
					_brakeHoldTimer = 3f;
					State = EngineState.Braking;
				}
				else if (num > SpeedToleranceKmh * 0.5f)
				{
					_commandedDynamicBrake = 0f;
					_commandedTrainBrake = 0f;
					State = EngineState.Accelerating;
				}
				break;
			}
			case EngineState.Braking:
			{
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				ThrottlePID.Reset();
				float num2 = BrakePID.Update(CurrentSpeedKmh, TargetSpeedKmh, dt);
				float trackWetness = GetTrackWetness();
				float num3 = Mathf.Min(DistanceToRedSignal, Mathf.Min(EffectiveObstacleDistance, DistanceToDestination));
				if (trackWetness > 0.1f && num3 < 250f && CurrentSpeedKmh > 5f && num2 > 0.2f)
				{
					_sanderRequested = true;
				}
				if (num3 < 600f && TargetSpeedKmh <= 15f)
				{
					float num4 = Mathf.Max(0.5f, num3 - 20f);
					float num5 = CurrentSpeedMs * CurrentSpeedMs / (2f * num4);
					if (num5 > 0.15f)
					{
						float num6 = Mathf.Clamp01((num5 - 0.15f) / 0.3f);
						float num7 = ((IniConfigManager.Instance != null && IniConfigManager.Instance.Physics != null) ? IniConfigManager.Instance.Physics.MaxWetServiceBrakeDemand : 0.55f);
						float a = ((trackWetness > 0.1f && !_sanderRequested && _sandHoldTimer <= 0f) ? num7 : 1f);
						num2 = Mathf.Min(a, Mathf.Max(num2, 0.45f + num6 * 0.55f));
					}
					if (num3 <= 3.5f || (num3 <= 20f && TargetSpeedKmh <= 0.1f && CurrentSpeedKmh < 3f))
					{
						num2 = 1f;
					}
					else if (num3 < 35f && CurrentSpeedKmh > 6f)
					{
						num2 = 1f;
						_sanderRequested = true;
					}
					else if (num3 < 60f && CurrentSpeedKmh > 15f)
					{
						num2 = 1f;
						_sanderRequested = true;
					}
					else if (num3 < 120f && CurrentSpeedKmh > 30f)
					{
						num2 = ((trackWetness > 0.1f) ? 0.7f : 0.85f);
						if (trackWetness > 0.1f)
						{
							_sanderRequested = true;
						}
					}
					if (CurrentSpeedKmh < 0.4f)
					{
						num2 = Mathf.Max(0.6f, num2);
					}
				}
				if (CurrentSpeedProfile.LimitingReason == SpeedLimitReason.CurvatureRadius && num < -2f)
				{
					float num8 = Mathf.Clamp01((0f - num - 2f) / 10f);
					num2 = Mathf.Max(num2, 0.4f + num8 * 0.6f);
				}
				if (_isEmergencyStop)
				{
					num2 = 1f;
				}
				ApplyBrakeBlending(num2);
				if (_isEmergencyStop)
				{
					_commandedTrainBrake = 1f;
				}
				if (TargetSpeedKmh <= 0.01f && CurrentSpeedKmh < 0.3f)
				{
					if (IsStationDestination && flag2)
					{
						EnterStationHold();
					}
					else if (IsTerminusDestination && flag2)
					{
						EnterTerminusStop();
					}
					else
					{
						State = EngineState.Idle;
					}
				}
				else if (TargetSpeedKmh > 1f && num >= -0.5f && _brakeHoldTimer <= 0f)
				{
					_commandedTrainBrake = 0f;
					_commandedIndependentBrake = 0f;
					State = EngineState.Accelerating;
				}
				break;
			}
			case EngineState.StationHold:
				_commandedThrottle = 0f;
				_commandedDynamicBrake = 0f;
				_commandedTrainBrake = 0.5f;
				_commandedIndependentBrake = 1f;
				_commandedReverser = _desiredReverser;
				DwellTimeRemaining -= dt;
				if (DwellTimeRemaining <= 0f)
				{
					IsStationDestination = false;
					State = EngineState.Starting;
				}
				break;
			case EngineState.TerminusStop:
				// CRITICAL INVARIANT [AIE-22]: the parked state is written exactly ONCE, by
				// SecureTrainForTerminalStop(). This case is now a pure command mirror: no per-frame Throttle /
				// Reverser / Headlights writes (the 0.4f headlight ping-pong against AILocomotiveLighting's red
				// markers and the ±1-vs-0 reverser servo were the audible/visual actuation loop of Issue 3).
				// It also makes EVERY entry into TerminusStop — worker, ambient or stall — idempotent.
				if (_parkedStateLatched)
				{
					break;
				}
				SecureTrainForTerminalStop();
				if (!AITraffic.Workers.WorkerManager.ShouldKeepEngineRunningOnArrival(this) && _controlsOverrider != null && _controlsOverrider.EngineOnReader != null && _controlsOverrider.EngineOnReader.IsOn && _controlsOverrider.PowerOff != null)
				{
					_controlsOverrider.PowerOff.Set(1f);
				}
				break;
			}
		}

		private void ApplyBrakeBlending(float brakeDemand)
		{
			float trackWetness = GetTrackWetness();
			_commandedTrainBrake = brakeDemand * _wspBrakeAuthority;
			if (trackWetness > 0.1f && !_sanderRequested && _sandHoldTimer <= 0f)
			{
				float a = ((IniConfigManager.Instance != null && IniConfigManager.Instance.Physics != null) ? IniConfigManager.Instance.Physics.MaxWetServiceBrakeDemand : 0.55f);
				_commandedTrainBrake = Mathf.Min(a, _commandedTrainBrake);
			}
			bool canUseDynamicBrake = _hasDynamicBrake && !_isDynamicBrakeThermalCut && !_isOverheated;
			if (canUseDynamicBrake && CurrentSpeedKmh > 5f && !_isLocoWheelSliding)
			{
				float num = Mathf.Lerp(1.25f, 0.7f, trackWetness);
				if (trackWetness > 0.1f && _commandedTrainBrake > 0.35f)
				{
					num *= 0.5f;
				}
				_commandedDynamicBrake = Mathf.Clamp01(brakeDemand * num);
			}
			else
			{
				_commandedDynamicBrake = 0f;
			}
			_commandedIndependentBrake = 0f;
			float effectiveObstacleDistance = EffectiveObstacleDistance;
			if (effectiveObstacleDistance < 30f || (effectiveObstacleDistance < 80f && CurrentSpeedKmh > 25f))
			{
				_commandedTrainBrake = 1f;
				if (canUseDynamicBrake && !_isLocoWheelSliding)
				{
					_commandedDynamicBrake = 1f;
				}
				else
				{
					_commandedDynamicBrake = 0f;
				}
			}
			if (CurrentSpeedKmh < 0.2f && (TargetSpeedKmh <= 0.1f || effectiveObstacleDistance <= 45f))
			{
				_commandedTrainBrake = Mathf.Max(0.6f, brakeDemand);
				_commandedIndependentBrake = 1f;
			}
		}

		private void EnterStationHold()
		{
			State = EngineState.StationHold;
			DwellTimeRemaining = ((StationDwellDuration > 0f) ? StationDwellDuration : UnityEngine.Random.Range(30f, 60f));
		}

		private void EmergencyCrashShutdown()
		{
			_commandedThrottle = 0f;
			_rampThrottle = 0f;
			_currentThrottle = 0f;
			_commandedDynamicBrake = 0f;
			_currentDynamicBrake = 0f;
			_commandedTrainBrake = 1f;
			_currentTrainBrake = 1f;
			_commandedIndependentBrake = 1f;
			_currentIndependentBrake = 1f;
			_desiredReverser = 0f;
			_commandedReverser = 0f;
			_currentReverser = 0f;
			if (_controlsOverrider != null)
			{
				if (_controlsOverrider.Throttle != null)
				{
					_controlsOverrider.Throttle.Set(0f);
				}
				if (_controlsOverrider.Brake != null)
				{
					_controlsOverrider.Brake.Set(1f);
				}
				if (_controlsOverrider.IndependentBrake != null)
				{
					_controlsOverrider.IndependentBrake.Set(1f);
				}
				if (_controlsOverrider.Handbrake != null)
				{
					_controlsOverrider.Handbrake.Set(1f);
				}
				if (_controlsOverrider.Reverser != null)
				{
					_controlsOverrider.Reverser.Set(0.5f);
				}
			}
			ClearTurnaroundState();
			ClearSetOutState();
			EnterTerminusStop(fireArrivalEvent: false);
		}

		private void EnterTerminusStop()
		{
			EnterTerminusStop(true);
		}

		// CRITICAL INVARIANT [AIE-22]: the arrival callback is now a REQUEST parameter, not a side effect. A stall
		// must secure the train without telling WorkerManager that the delivery succeeded.
		private void EnterTerminusStop(bool fireArrivalEvent)
		{
			State = EngineState.TerminusStop;
			TerminusArrivalTime = Time.time;
			// CRITICAL INVARIANT [WRK-07]: Preserve running prime mover during intermediate multi-leg dwells
			if (!AITraffic.Workers.WorkerManager.ShouldKeepEngineRunningOnArrival(this))
			{
				ShutdownEngine();
			}
			if (_reservedTracks.Count > 0)
			{
				foreach (RailTrack reservedTrack in _reservedTracks)
				{
					if (reservedTrack != null && RailGraph.Instance != null)
					{
						RailGraph.Instance.ReleaseTrackReservation(reservedTrack, this);
					}
				}
				_reservedTracks.Clear();
			}
			if (SwitchController.Instance != null)
			{
				// CRITICAL INVARIANT [WRK-04]: ReleaseAllLocksFor
				SwitchController.Instance.ReleaseAllLocksFor(this);
			}
			ReleaseAllSignalReservations();
			_yieldReverseStage = YieldReverseStage.None;
			_yieldReverseTimer = 0f;
			ClearYieldReversePlanState();
			ClearDestinationShoveState();
			_isHoldingForCorridor = false;
			_isHoldingInMultiTrack = false;
			_corridorHoldReason = null;
			_corridorHoldDistance = float.PositiveInfinity;
			SecureTrainForTerminalStop();
			if (!fireArrivalEvent)
			{
				return;
			}
			try
			{
				if (this.OnTerminusArrival != null)
				{
					this.OnTerminusArrival(this);
				}
			}
			catch (Exception arg)
			{
				Debug.LogError(string.Format("[AITraffic] Error in OnTerminusArrival callback: {0}", arg));
			}
		}

		// CRITICAL INVARIANT [AIE-22]: the ONE place a train is put to bed. Idempotent; after the first call
		// _parkedStateLatched is true and no code path may write a control again (§3.4).
		private void SecureTrainForTerminalStop()
		{
			if (_parkedStateLatched)
			{
				return;
			}
			_parkedStateLatched = true;
			_ambientLockedReverser = 0f;
			_commandedReverser = 0f;
			_currentReverser = 0f;
			_commandedThrottle = 0f;
			_rampThrottle = 0f;
			_currentThrottle = 0f;
			_commandedDynamicBrake = 0f;
			_currentDynamicBrake = 0f;
			_commandedTrainBrake = 1f;
			_currentTrainBrake = 1f;
			_hillStagnationTimer = 0f;
			_stage2ContinuousSandingTimer = 0f;
			_hillGroundProgressWindowTimer = 0f;
			// CRITICAL INVARIANT [AIE-03]: never apply the independent brake while the consist is still moving.
			if (CurrentSpeedKmh < 0.2f)
			{
				_commandedIndependentBrake = 1f;
				_currentIndependentBrake = 1f;
			}
			else
			{
				_commandedIndependentBrake = 0f;
				_currentIndependentBrake = 0f;
			}
			if (IsWorkerDriven && _controlsOverrider != null && _controlsOverrider.Handbrake != null)
			{
				_controlsOverrider.Handbrake.Set(1f);
			}
			if (_trainCar != null && _trainCar.brakeSystem != null)
			{
				_trainCar.brakeSystem.SetHandbrakePosition(1f, true);
			}
			// CRITICAL INVARIANT [AIE-22]: the ONLY physical lever writes on a parked train, executed once here.
			// ExecuteControlOutputs() returns immediately while _parkedStateLatched is set (§3.4.1), so nothing can
			// re-open the throttle/reverser servo loop that produced the audible back-and-forth of Issue 3.
			if (_controlsOverrider != null)
			{
				if (_controlsOverrider.Throttle != null)
				{
					_controlsOverrider.Throttle.Set(0f);
				}
				if (_controlsOverrider.Reverser != null)
				{
					_controlsOverrider.Reverser.Set(0.5f);
				}
			}
			if (_dm3Controller != null && _dm3Controller.IsDM3)
			{
				_dm3Controller.SetParked(true);
				_dm3Controller.ForceNeutral();
			}
			if (Main.ModEntry != null)
			{
				Main.ModEntry.Logger.Log(string.Format("[AITraffic] '{0}' parked: state TerminusStop, reverser lock dropped, gearbox neutralised, brakes secured.", LocoId));
			}
		}

		// NOTE: there is deliberately NO "notify WorkerManager of failure" helper here — see the boxed rationale in
		// §3.3.1. The engineer stays alive and inert in the parked latch so AILocomotiveLighting keeps the markers.

		private void ExecuteControlOutputs(float dt)
		{
			if (_controlsOverrider == null)
			{
				return;
			}
			// CRITICAL INVARIANT [WRK-09]: Zero Control Actuation During CoPilotStandby & Smooth 2.0s Resumption Blend
			if (State == EngineState.CoPilotStandby)
			{
				SyncCurrentControlsFromCabLevers();
				return;
			}
			// CRITICAL INVARIANT [AIE-22]: a parked train is never touched again. Everything below this line writes a
			// control; SecureTrainForTerminalStop() already performed the single legal write pass. Without this
			// return the reverser lock (±1) at 8371-8374 fought `case TerminusStop`'s 0f every frame, the
			// handbrake else-branch at 8426 released what the secure pass applied, and the servo cycle was audible.
			if (_parkedStateLatched)
			{
				return;
			}
			if (!IsIntentionalReverseActive && !IsTurnaroundActive && !IsSetOutActive && (DistanceToObstacle < 45f || (DistanceToRedSignal < 12f && !_isSelfBlockedShunting)))
			{
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_currentThrottle = 0f;
				_commandedTrainBrake = 1f;
				_currentTrainBrake = 1f;
			}
			if (_isRollbackDetected && HillStage != HillLaunchStage.GradeRetreat && !IsIntentionalReverseActive && !IsTurnaroundActive && !IsSetOutActive)
			{
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_currentThrottle = 0f;
				_commandedIndependentBrake = 0f;
				_commandedTrainBrake = 1f;
				_currentIndependentBrake = 0f;
				_currentTrainBrake = 1f;
			}
			else if (_isOverheated)
			{
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_currentThrottle = 0f;
				_copilotStartThrottle = 0f;
				if (IsTurnaroundActive)
				{
					_commandedTrainBrake = 1f;
					_currentTrainBrake = 1f;
				}
				if (ThrottlePID != null)
				{
					ThrottlePID.Reset();
				}
			}
			if (_isDynamicBrakeThermalCut || _isOverheated)
			{
				_commandedDynamicBrake = 0f;
			}
			// CRITICAL INVARIANT [WRK-13]: Resolve turnaround _commandedReverser BEFORE _copilotBlendTimer > 0f so Co-Pilot resume
			// during Run-Around/Reverse Shove never writes a stale reverser during the 2.0s Hermite blend.
			if (IsTurnaroundActive && _desiredReverser != 0f)
			{
				_commandedReverser = _desiredReverser;
			}
			if ((IsIntentionalReverseActive || IsTurnaroundActive) && Mathf.Abs(_currentReverser - _commandedReverser) > 0.1f)
			{
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_commandedTrainBrake = Mathf.Max(_commandedTrainBrake, 0.6f);
			}
			float num = _commandedThrottle;
			if (_dm3Controller != null && _dm3Controller.IsDM3 && _dm3Controller.IsShifting)
			{
				num = 0f;
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_currentThrottle = 0f;
			}
			if (_copilotBlendTimer > 0f)
			{
				_copilotBlendTimer = Mathf.Max(0f, _copilotBlendTimer - dt);
				float blendT = Mathf.SmoothStep(0f, 1f, 1f - (_copilotBlendTimer / CoPilotBlendDuration));
				_currentThrottle = Mathf.Lerp(_copilotStartThrottle, num, blendT);
				_rampThrottle = _currentThrottle;
				_currentTrainBrake = Mathf.Lerp(_copilotStartTrainBrake, _commandedTrainBrake, blendT);
				if (_controlsOverrider.Throttle != null)
				{
					_controlsOverrider.Throttle.Set(_currentThrottle);
					RecordCoPilotPostWrite(ref _copilotThrottleState, _controlsOverrider.Throttle.Value, _currentThrottle);
				}
				if (_controlsOverrider.Brake != null)
				{
					_controlsOverrider.Brake.Set(_currentTrainBrake);
					RecordCoPilotPostWrite(ref _copilotBrakeState, _controlsOverrider.Brake.Value, _currentTrainBrake);
				}
				if (_hasDynamicBrake && _controlsOverrider.DynamicBrake != null)
				{
					_currentDynamicBrake = Mathf.Lerp(_copilotStartDynBrake, _commandedDynamicBrake, blendT);
					_controlsOverrider.DynamicBrake.Set(_currentDynamicBrake);
					RecordCoPilotPostWrite(ref _copilotDynBrakeState, _controlsOverrider.DynamicBrake.Value, _currentDynamicBrake);
				}
				// CRITICAL INVARIANT [AIE-03]: Decoupled Hill-Start Balanced Bleed & Independent Brake Motion Invariant
				if (CurrentSpeedKmh >= 0.2f)
				{
					_commandedIndependentBrake = 0.0f;
					_currentIndependentBrake = 0f;
				}
				else
				{
					_currentIndependentBrake = Mathf.Lerp(_copilotStartIndBrake, _commandedIndependentBrake, blendT);
				}
				if (_controlsOverrider.IndependentBrake != null)
				{
					_controlsOverrider.IndependentBrake.Set(_currentIndependentBrake);
					RecordCoPilotPostWrite(ref _copilotIndBrakeState, _controlsOverrider.IndependentBrake.Value, _currentIndependentBrake);
				}
				if (CurrentSpeedMs < 0.15f)
				{
					_currentReverser = _commandedReverser;
					if (_controlsOverrider.Reverser != null)
					{
						float revCtrl = MapDirectionToReverserControl(_currentReverser);
						_controlsOverrider.Reverser.Set(revCtrl);
						RecordCoPilotPostWrite(ref _copilotReverserState, _controlsOverrider.Reverser.Value, revCtrl);
					}
				}
				if (_controlsOverrider.Handbrake != null && !_isEmergencyStop && State != EngineState.TerminusStop && !IsSetOutActive && _yieldReverseStage != YieldReverseStage.SecuredInPassingLoop && _runAroundStage != RunAroundStage.SecureConsist && _runAroundStage != RunAroundStage.UncoupleLocomotive)
				{
					_controlsOverrider.Handbrake.Set(0f);
				}
				return;
			}
			float num2 = ((IsHillLaunching && num > _currentThrottle) ? Mathf.Max(ThrottleSlewRate, 0.16f) : ThrottleSlewRate);
			if (IsTurnaroundActive)
			{
				if (num <= 0.01f && _commandedTrainBrake >= 0.5f)
				{
					_currentThrottle = 0f;
				}
				else
				{
					num2 = Mathf.Max(num2, 0.35f);
				}
			}
			if (num < _currentThrottle && (_thermalThrottleLimit < 0.999f || _overcurrentThrottleLimit < 0.999f || _slipThrottleReduction < 0.999f))
			{
				num2 = Mathf.Max(num2, 1.0f);
			}
			_currentThrottle = Mathf.MoveTowards(_currentThrottle, num, num2 * dt);
			if (_controlsOverrider.Throttle != null && CanActuateCoPilotLever(ref _copilotThrottleState))
			{
				_controlsOverrider.Throttle.Set(_currentThrottle);
				RecordCoPilotPostWrite(ref _copilotThrottleState, _controlsOverrider.Throttle.Value, _currentThrottle);
			}
			float trackWetness = GetTrackWetness();
			float num3 = ((trackWetness > 0.1f) ? 1.2f : 3.5f);
			float num4 = ((_commandedTrainBrake > _currentTrainBrake) ? num3 : 0.45f);
			float num5 = Mathf.Min(DistanceToRedSignal, Mathf.Min(EffectiveObstacleDistance, DistanceToDestination));
			if (_commandedTrainBrake >= 0.85f && (num5 < 40f || EffectiveObstacleDistance < 40f || (!IsIntentionalReverseActive && !IsTurnaroundActive && (DistanceToObstacle < 45f || (DistanceToRedSignal < 12f && !_isSelfBlockedShunting))) || (_isRollbackDetected && HillStage != HillLaunchStage.GradeRetreat && !IsIntentionalReverseActive && !IsTurnaroundActive) || (IsTurnaroundActive && (TargetSpeedKmh <= 0.1f || CurrentSpeedKmh < 1.5f)) || State == EngineState.Idle || State == EngineState.Starting || State == EngineState.StationHold || State == EngineState.TerminusStop))
			{
				_currentTrainBrake = _commandedTrainBrake;
			}
			else
			{
				_currentTrainBrake = Mathf.MoveTowards(_currentTrainBrake, _commandedTrainBrake, num4 * dt);
			}
			if (_controlsOverrider.Brake != null && CanActuateCoPilotLever(ref _copilotBrakeState))
			{
				_controlsOverrider.Brake.Set(_currentTrainBrake);
				RecordCoPilotPostWrite(ref _copilotBrakeState, _controlsOverrider.Brake.Value, _currentTrainBrake);
			}
			if (_hasDynamicBrake && _controlsOverrider.DynamicBrake != null)
			{
				float dynSlew = ((_isDynamicBrakeThermalCut || _isOverheated) ? Mathf.Max(DynamicBrakeSlewRate, 3.0f) : DynamicBrakeSlewRate);
				_currentDynamicBrake = Mathf.MoveTowards(_currentDynamicBrake, _commandedDynamicBrake, dynSlew * dt);
				if (CanActuateCoPilotLever(ref _copilotDynBrakeState))
				{
					_controlsOverrider.DynamicBrake.Set(_currentDynamicBrake);
					RecordCoPilotPostWrite(ref _copilotDynBrakeState, _controlsOverrider.DynamicBrake.Value, _currentDynamicBrake);
				}
			}
			// CRITICAL INVARIANT [AIE-03]: Decoupled Hill-Start Balanced Bleed & Independent Brake Motion Invariant
			if (CurrentSpeedKmh >= 0.2f)
			{
				_commandedIndependentBrake = 0.0f;
				_currentIndependentBrake = 0f;
			}
			float num6 = ((_commandedIndependentBrake > _currentIndependentBrake) ? 4f : 1f);
			if (_commandedIndependentBrake >= 0.9f && (CurrentSpeedMs < 0.15f || State == EngineState.Idle || State == EngineState.StationHold || State == EngineState.TerminusStop))
			{
				_currentIndependentBrake = _commandedIndependentBrake;
			}
			else
			{
				_currentIndependentBrake = Mathf.MoveTowards(_currentIndependentBrake, _commandedIndependentBrake, num6 * dt);
			}
			if (_controlsOverrider.IndependentBrake != null && CanActuateCoPilotLever(ref _copilotIndBrakeState))
			{
				_controlsOverrider.IndependentBrake.Set(_currentIndependentBrake);
				RecordCoPilotPostWrite(ref _copilotIndBrakeState, _controlsOverrider.IndependentBrake.Value, _currentIndependentBrake);
			}
			if (IsTurnaroundActive)
			{
				if (_desiredReverser != 0f)
				{
					_commandedReverser = _desiredReverser;
				}
			}
			else if (IsIntentionalReverseActive)
			{
				_commandedReverser = ((_ambientLockedReverser != 0f) ? (0f - _ambientLockedReverser) : (0f - TargetDirection));
				if (_commandedReverser == 0f)
				{
					_commandedReverser = -1f;
				}
			}
			else if (_ambientLockedReverser != 0f)
			{
				_commandedReverser = _ambientLockedReverser;
			}
			if (CurrentSpeedMs < 0.15f)
			{
				_currentReverser = _commandedReverser;
				if (_controlsOverrider.Reverser != null && CanActuateCoPilotLever(ref _copilotReverserState))
				{
					float revCtrl = MapDirectionToReverserControl(_currentReverser);
					_controlsOverrider.Reverser.Set(revCtrl);
					RecordCoPilotPostWrite(ref _copilotReverserState, _controlsOverrider.Reverser.Value, revCtrl);
				}
			}
			// CRITICAL INVARIANT [WRK-10]: approach-staging holding brake during stop-line wait; never engages the handbrake (unlike the WRK-08 block below)
			if (_isWorkerApproachStaging && _isApproachStaging && CurrentSpeedKmh < 0.2f)
			{
				_commandedTrainBrake = 1f;
				_currentTrainBrake = 1f;
				_commandedIndependentBrake = 1f;
				_currentIndependentBrake = 1f;
				if (_controlsOverrider != null)
				{
					if (_controlsOverrider.Brake != null && CanActuateCoPilotLever(ref _copilotBrakeState))
					{
						_controlsOverrider.Brake.Set(1f);
						RecordCoPilotPostWrite(ref _copilotBrakeState, _controlsOverrider.Brake.Value, 1f);
					}
					if (_controlsOverrider.IndependentBrake != null && CanActuateCoPilotLever(ref _copilotIndBrakeState))
					{
						_controlsOverrider.IndependentBrake.Set(1f);
						RecordCoPilotPostWrite(ref _copilotIndBrakeState, _controlsOverrider.IndependentBrake.Value, 1f);
					}
				}
			}
			// CRITICAL INVARIANT [WRK-08]: E-Stop & Loop-Hold Stationary Max-Brake Lock (Respecting [AIE-03] >= 0.2 km/h Motion Invariant)
			if ((_isEmergencyStop || _isHoldingAtLoop) && CurrentSpeedKmh < 0.2f)
			{
				_commandedTrainBrake = 1f;
				_currentTrainBrake = 1f;
				_commandedIndependentBrake = 1f;
				_currentIndependentBrake = 1f;
				if (_controlsOverrider.Brake != null && CanActuateCoPilotLever(ref _copilotBrakeState))
				{
					_controlsOverrider.Brake.Set(1f);
					RecordCoPilotPostWrite(ref _copilotBrakeState, _controlsOverrider.Brake.Value, 1f);
				}
				if (_controlsOverrider.IndependentBrake != null && CanActuateCoPilotLever(ref _copilotIndBrakeState))
				{
					_controlsOverrider.IndependentBrake.Set(1f);
					RecordCoPilotPostWrite(ref _copilotIndBrakeState, _controlsOverrider.IndependentBrake.Value, 1f);
				}
				if (_controlsOverrider.Handbrake != null)
				{
					_controlsOverrider.Handbrake.Set(1f);
				}
				if (_trainCar != null && _trainCar.brakeSystem != null)
				{
					_trainCar.brakeSystem.SetHandbrakePosition(1f, true);
				}
				// CRITICAL INVARIANT [WRK-14] (D3/D4): only a genuine Emergency Stop may exceed one handbrake; Hold-at-Next-Loop stays lead-only.
				if (_isEmergencyStop && _trainCar != null && _trainCar.trainset != null && _trainCar.trainset.cars != null)
				{
					for (int i = 0; i < _trainCar.trainset.cars.Count; i++)
					{
						TrainCar ec = _trainCar.trainset.cars[i];
						if (ec != null && ec.brakeSystem != null)
						{
							ec.brakeSystem.SetHandbrakePosition(1f, true);
						}
					}
				}
			}
			else if (_controlsOverrider.Handbrake != null && State != EngineState.TerminusStop && !IsSetOutActive && _yieldReverseStage != YieldReverseStage.SecuredInPassingLoop && _runAroundStage != RunAroundStage.SecureConsist && _runAroundStage != RunAroundStage.UncoupleLocomotive)
			{
				_controlsOverrider.Handbrake.Set(0f);
			}
		}

		public void EnsureEngineRunning()
		{
			if (!(_trainCar == null) && State != EngineState.TerminusStop && !_parkedStateLatched)
			{
				if (_controlsOverrider == null && _trainCar.SimController != null)
				{
					_controlsOverrider = _trainCar.SimController.controlsOverrider;
				}
				if (_controlsOverrider != null && _controlsOverrider.EngineOnReader != null && !_controlsOverrider.EngineOnReader.IsOn && !_isStartingEngine && base.gameObject.activeInHierarchy)
				{
					StartCoroutine(StartEngineSequence());
				}
			}
		}

		private IEnumerator StartEngineSequence()
		{
			_isStartingEngine = true;
			if (_dm3Controller != null && _dm3Controller.IsDM3)
			{
				_dm3Controller.ForceNeutral();
			}
			try
			{
				StartupHelper.Startup(_trainCar);
			}
			catch (Exception ex)
			{
				if (Main.ModEntry != null && Main.ModEntry.Logger != null)
				{
					Main.ModEntry.Logger.Warning(string.Format("StartupHelper warning in AIEngineer: {0}", ex.Message));
				}
			}
			if (_controlsOverrider != null)
			{
				bool holdTurnaroundBrakes = _isEmergencyStop
					|| IsSetOutActive
					|| _runAroundStage == RunAroundStage.SecureConsist
					|| _runAroundStage == RunAroundStage.UncoupleLocomotive
					|| _runAroundStage == RunAroundStage.ConsistRecommission
					|| _reverseShoveStage == ReverseShoveStage.HaltingForShove;
				if (!holdTurnaroundBrakes)
				{
					if (_controlsOverrider.Handbrake != null)
					{
						_controlsOverrider.Handbrake.Set(0f);
					}
					if (_controlsOverrider.IndependentBrake != null)
					{
						_controlsOverrider.IndependentBrake.Set(0f);
					}
					if (_controlsOverrider.Brake != null && !IsTurnaroundActive)
					{
						_controlsOverrider.Brake.Set(0f);
					}
				}
				float dir = IsTurnaroundActive
					? ((_desiredReverser != 0f) ? _desiredReverser : ((_ambientLockedReverser != 0f) ? _ambientLockedReverser : 1f))
					: ((_ambientLockedReverser != 0f) ? _ambientLockedReverser : ((_desiredReverser != 0f) ? _desiredReverser : 1f));
				if (_controlsOverrider.Reverser != null && !IsSetOutActive && (!IsTurnaroundActive || CurrentSpeedMs < 0.15f))
				{
					_currentReverser = dir;
					_controlsOverrider.Reverser.Set(MapDirectionToReverserControl(dir));
				}
				if (_controlsOverrider.BrakeCutout != null)
				{
					_controlsOverrider.BrakeCutout.Set(1f);
				}
				if (_controlsOverrider.HeadlightsFront != null && !IsTurnaroundActive && !IsSetOutActive)
				{
					_controlsOverrider.HeadlightsFront.Set(1f);
				}
			}
			float timeout = 6f;
			while (timeout > 0f && (!(_controlsOverrider != null) || !(_controlsOverrider.EngineOnReader != null) || !_controlsOverrider.EngineOnReader.IsOn))
			{
				timeout -= 0.5f;
				yield return new WaitForSeconds(0.5f);
			}
			_isStartingEngine = false;
		}

		public void ShutdownEngine()
		{
			if (_trainCar == null)
			{
				return;
			}
			if (_controlsOverrider == null && _trainCar.SimController != null)
			{
				_controlsOverrider = _trainCar.SimController.controlsOverrider;
			}
			_commandedThrottle = 0f;
			_rampThrottle = 0f;
			_currentThrottle = 0f;
			_commandedDynamicBrake = 0f;
			_commandedTrainBrake = 1f;
			_commandedIndependentBrake = 1f;
			_commandedReverser = 0f;
			_desiredReverser = 0f;
			if (_dm3Controller != null && _dm3Controller.IsDM3)
			{
				_dm3Controller.ForceNeutral();
			}
			if (_controlsOverrider != null)
			{
				if (_controlsOverrider.Throttle != null)
				{
					_controlsOverrider.Throttle.Set(0f);
				}
				if (_controlsOverrider.Brake != null)
				{
					_controlsOverrider.Brake.Set(1f);
				}
				if (_controlsOverrider.IndependentBrake != null)
				{
					_controlsOverrider.IndependentBrake.Set(1f);
				}
				if (_controlsOverrider.Handbrake != null)
				{
					_controlsOverrider.Handbrake.Set(1f);
				}
				if (_controlsOverrider.Reverser != null)
				{
					_controlsOverrider.Reverser.Set(0.5f);
				}
				if (_controlsOverrider.HeadlightsFront != null)
				{
					_controlsOverrider.HeadlightsFront.Set(0.4f);
				}
				if (_controlsOverrider.HeadlightsRear != null)
				{
					_controlsOverrider.HeadlightsRear.Set(0.4f);
				}
				if (_controlsOverrider.CabLight != null)
				{
					_controlsOverrider.CabLight.Set(0f);
				}
				if (_controlsOverrider.IndCabLight != null)
				{
					_controlsOverrider.IndCabLight.Set(0f);
				}
				if (_controlsOverrider.Wipers != null)
				{
					_controlsOverrider.Wipers.Set(0f);
				}
				if (_controlsOverrider.Starter != null)
				{
					_controlsOverrider.Starter.Set(0f);
				}
				if (_controlsOverrider.PowerOff != null)
				{
					_controlsOverrider.PowerOff.Set(1f);
				}
			}
			// CRITICAL INVARIANT [WRK-14]: exactly ONE handbrake per consist — the lead loco only (never a per-car sweep).
			if (_trainCar.brakeSystem != null)
			{
				_trainCar.brakeSystem.SetHandbrakePosition(1f);
			}
			if (_trainCar.trainset == null || _trainCar.trainset.cars == null)
			{
				return;
			}
			foreach (TrainCar car in _trainCar.trainset.cars)
			{
				if (car != null && car != _trainCar && car.IsLoco && car.SimController != null && car.SimController.controlsOverrider != null)
				{
					BaseControlsOverrider controlsOverrider = car.SimController.controlsOverrider;
					if (controlsOverrider.Throttle != null)
					{
						controlsOverrider.Throttle.Set(0f);
					}
					if (controlsOverrider.Brake != null)
					{
						controlsOverrider.Brake.Set(1f);
					}
					if (controlsOverrider.IndependentBrake != null)
					{
						controlsOverrider.IndependentBrake.Set(1f);
					}
					if (controlsOverrider.Reverser != null)
					{
						controlsOverrider.Reverser.Set(0.5f);
					}
					if (controlsOverrider.HeadlightsFront != null)
					{
						controlsOverrider.HeadlightsFront.Set(0.4f);
					}
					if (controlsOverrider.HeadlightsRear != null)
					{
						controlsOverrider.HeadlightsRear.Set(0.4f);
					}
					if (controlsOverrider.CabLight != null)
					{
						controlsOverrider.CabLight.Set(0f);
					}
					if (controlsOverrider.IndCabLight != null)
					{
						controlsOverrider.IndCabLight.Set(0f);
					}
					if (controlsOverrider.Starter != null)
					{
						controlsOverrider.Starter.Set(0f);
					}
					if (controlsOverrider.PowerOff != null)
					{
						controlsOverrider.PowerOff.Set(1f);
					}
				}
			}
		}

		public void ReleaseAllConsistHandbrakes()
		{
			if (_controlsOverrider != null && _controlsOverrider.Handbrake != null)
			{
				_controlsOverrider.Handbrake.Set(0f);
			}
			if (_trainCar != null && _trainCar.brakeSystem != null)
			{
				_trainCar.brakeSystem.SetHandbrakePosition(0f);
			}
			if (!(_trainCar != null) || _trainCar.trainset == null || _trainCar.trainset.cars == null)
			{
				return;
			}
			for (int i = 0; i < _trainCar.trainset.cars.Count; i++)
			{
				TrainCar trainCar = _trainCar.trainset.cars[i];
				if (!(trainCar == null))
				{
					if (trainCar.brakeSystem != null)
					{
						trainCar.brakeSystem.SetHandbrakePosition(0f);
					}
					if (trainCar.SimController != null && trainCar.SimController.controlsOverrider != null && trainCar.SimController.controlsOverrider.Handbrake != null)
					{
						trainCar.SimController.controlsOverrider.Handbrake.Set(0f);
					}
				}
			}
		}

		public void SetDestination(float distance, bool isStation, bool isTerminus, float dwellTime)
		{
			DistanceToDestination = distance;
			IsStationDestination = isStation;
			IsTerminusDestination = isTerminus;
			StationDwellDuration = Mathf.Clamp(dwellTime, 10f, 300f);
		}

		public void ClearDestination()
		{
			DistanceToDestination = float.PositiveInfinity;
			IsStationDestination = false;
			IsTerminusDestination = false;
			HasArrivedAtDestination = false;
		}

		// CRITICAL INVARIANT [WRK-08]: EmergencyStop respects [AIE-03] while moving (>= 0.2 km/h) and clamps all 3 brakes once stopped
		public void EmergencyStop(bool secureAllCars = true)
		{
			_isEmergencyStop = true;
			_holdAtNextLoopRequested = false;
			TargetSpeedKmh = 0f;
			TargetSpeedMs = 0f;
			State = ((CurrentSpeedKmh < 0.2f) ? EngineState.Idle : EngineState.Braking);
			_commandedThrottle = 0f;
			_rampThrottle = 0f;
			_currentThrottle = 0f;
			_commandedTrainBrake = 1f;
			_currentTrainBrake = 1f;
			bool isStopped = CurrentSpeedKmh < 0.2f;
			_commandedIndependentBrake = (isStopped ? 1f : 0f);
			_currentIndependentBrake = _commandedIndependentBrake;
			if (_controlsOverrider != null)
			{
				if (_controlsOverrider.Throttle != null)
				{
					_controlsOverrider.Throttle.Set(0f);
				}
				if (_controlsOverrider.Brake != null)
				{
					_controlsOverrider.Brake.Set(1f);
				}
				if (_controlsOverrider.IndependentBrake != null)
				{
					_controlsOverrider.IndependentBrake.Set(_commandedIndependentBrake);
				}
				if (isStopped && _controlsOverrider.Handbrake != null)
				{
					_controlsOverrider.Handbrake.Set(1f);
				}
			}
			if (isStopped && _trainCar != null && _trainCar.brakeSystem != null)
			{
				_trainCar.brakeSystem.SetHandbrakePosition(1f, true);
			}
			// CRITICAL INVARIANT [WRK-14] (D3/D5): ONLY a genuine Emergency Stop may exceed one handbrake. When secureAllCars,
			// every car is mechanically braked; Resume() must release them all (via ReleaseAllConsistHandbrakes).
			if (secureAllCars && isStopped && _trainCar != null && _trainCar.trainset != null && _trainCar.trainset.cars != null)
			{
				for (int i = 0; i < _trainCar.trainset.cars.Count; i++)
				{
					TrainCar ec = _trainCar.trainset.cars[i];
					if (ec != null && ec.brakeSystem != null)
					{
						ec.brakeSystem.SetHandbrakePosition(1f, true);
					}
				}
			}
		}

		public void EmergencyBrake()
		{
			EmergencyStop();
		}

		public void RequestHoldAtNextLoop()
		{
			_holdAtNextLoopRequested = true;
		}

		public void Resume()
		{
			if (State == EngineState.CoPilotStandby)
			{
				ResumeAIDriving(false);
				return;
			}
			// CRITICAL INVARIANT [WRK-10]: re-arm the staging audit state on resume and force an immediate congestion re-check
			if (_isWorkerApproachStaging)
			{
				_approachStagingPollTimer = 0f;
				_workerApproachAuditTimer = 0f;
				_workerAltSearchExhausted = false;
				_workerAltCandidatesReady = false;
			}
			AuditWorkerApproachCongestion(0f);
			// CRITICAL INVARIANT [WRK-14] (D7): an E-stop braked every car — release them all exactly once before clearing the latch.
			if (_isEmergencyStop)
			{
				ReleaseAllConsistHandbrakes();
			}
			_isEmergencyStop = false;
			_holdAtNextLoopRequested = false;
			_isHoldingAtLoop = false;
			if (!IsSetOutActive)
			{
				HasArrivedAtDestination = false;
			}
			// CRITICAL INVARIANT [AIE-22]: Resume() must clear the ENTIRE hill/stall/parked lifecycle, otherwise
			// IsPermanentlyStalled + HillStage + the parked latch keep the locomotive inert forever and every radio
			// resume is a silent no-op (this was the "resume does nothing" half of Issue 3).
			HillStage = HillLaunchStage.None;
			IsPermanentlyStalled = false;
			_hasAttemptedMomentumRunUp = false;
			_momentumRunUpAttempts = 0;
			_hasMadeProgressSinceStageEntry = false;
			_hillStagnationTimer = 0f;
			_stage2ContinuousSandingTimer = 0f;
			_hillGroundProgressWindowTimer = 0f;
			_stalledNotificationCooldown = 0f;
			_parkedStateLatched = false;
			if (!IsTurnaroundActive && !IsSetOutActive)
			{
				_ambientLockedReverser = ((_desiredReverser != 0f) ? _desiredReverser : TargetDirection);
			}
			if (_dm3Controller != null && _dm3Controller.IsDM3)
			{
				_dm3Controller.SetParked(false);
			}
			// CRITICAL INVARIANT [WRK-13]: Clear any pending turnaround blocked alert so switch protection and Comms Radio recover on Resume,
			// preserve parked-wagon handbrakes during Run-Around, and jump straight to ConsistRecommission if already coupled to the target rear coupler.
			if (IsTurnaroundActive || IsSetOutActive)
			{
				ResetWorkerBlockedAlertState(0f);
				_setOutClearanceBlockedNotified = false;
			}
			if (_runAroundStage != RunAroundStage.None)
			{
				ReleaseLocoSetHandbrakes();
				if (_runAroundUncoupled && IsLocoSetCoupledToTargetWagon())
				{
					_runAroundStage = RunAroundStage.ConsistRecommission;
					_runAroundStageTimer = 0f;
					_runAroundRecommissionTimer = 0f;
				}
			}
			else if (IsSetOutActive)
			{
				// CRITICAL INVARIANT [WRK-14]: Keep retained/dropped consist brakes governed by UpdateConsistSetOutProtocol; stay stationary Idle.
				State = EngineState.Idle;
			}
			else
			{
				ReleaseAllConsistHandbrakes();
				if (_controlsOverrider != null && _controlsOverrider.Handbrake != null)
				{
					_controlsOverrider.Handbrake.Set(0f);
				}
				if (_trainCar != null && _trainCar.brakeSystem != null)
				{
					_trainCar.brakeSystem.SetHandbrakePosition(0f, true);
				}
			}
			if (!IsSetOutActive && (State == EngineState.TerminusStop || State == EngineState.Idle || State == EngineState.Braking))
			{
				State = EngineState.Starting;
			}
			SyncLeverObserversFromCab();
			EnsureEngineRunning();
		}

		// CRITICAL INVARIANT [WRK-09]: Smooth Co-Pilot Resumption & Touch-to-Yield Handover
		public void ResumeAIDriving(bool showToast = false)
		{
			SyncCurrentControlsFromCabLevers();
			_playerWasInCab = (_trainCar != null && PlayerManager.Car == _trainCar);
			_copilotStartThrottle = _currentThrottle;
			_copilotStartTrainBrake = _currentTrainBrake;
			_copilotStartIndBrake = _currentIndependentBrake;
			_copilotStartDynBrake = _currentDynamicBrake;
			_copilotBlendTimer = CoPilotBlendDuration;
			// CRITICAL INVARIANT [AIE-23]: 3.0 s of grace on resume as well as on hire — one constant, one value.
			_playerTakeoverGraceTimer = PlayerTakeoverGraceDuration;
			_isEmergencyStop = false;
			_holdAtNextLoopRequested = false;
			_isHoldingAtLoop = false;
			if (!IsSetOutActive)
			{
				HasArrivedAtDestination = false;
			}
			if (ThrottlePID != null)
			{
				ThrottlePID.Reset();
			}
			if (BrakePID != null)
			{
				BrakePID.Reset();
			}
			// CRITICAL INVARIANT [WRK-13]: On Co-Pilot resume during Run-Around, clear blocked alerts, never release handbrakes on
			// parked wagons, and jump straight to ConsistRecommission if the player already coupled onto the target rear coupler.
			if (IsTurnaroundActive || IsSetOutActive)
			{
				ResetWorkerBlockedAlertState(0f);
				_setOutClearanceBlockedNotified = false;
			}
			if (_runAroundStage != RunAroundStage.None)
			{
				ReleaseLocoSetHandbrakes();
				if (_runAroundUncoupled && IsLocoSetCoupledToTargetWagon())
				{
					_runAroundStage = RunAroundStage.ConsistRecommission;
					_runAroundStageTimer = 0f;
					_runAroundRecommissionTimer = 0f;
				}
			}
			else if (IsSetOutActive)
			{
				// CRITICAL INVARIANT [WRK-14]: After Co-Pilot nudge-forward during set-out, re-enter Idle so UpdateConsistSetOutProtocol re-checks switch clearance and completes the drop.
				_setOutStageTimer = 0f;
			}
			else
			{
				ReleaseAllConsistHandbrakes();
				if (_controlsOverrider != null && _controlsOverrider.Handbrake != null)
				{
					_controlsOverrider.Handbrake.Set(0f);
				}
				if (_trainCar != null && _trainCar.brakeSystem != null)
				{
					_trainCar.brakeSystem.SetHandbrakePosition(0f, true);
				}
			}
			State = IsSetOutActive ? EngineState.Idle : ((CurrentSpeedKmh > 1.0f) ? EngineState.Cruising : EngineState.Starting);
			EnsureEngineRunning();
			if (showToast && WorkerManager.Instance != null)
			{
				string dest = !string.IsNullOrEmpty(DestinationStationName) ? DestinationStationName : "Destination";
				WorkerManager.Instance.ShowToast(
					string.Format("AI Co-Pilot re-engaged on {0}. Smoothly resuming route to {1}.", LocoId, dest),
					"[AI Co-Pilot Active]",
					8f);
			}
		}

		// ==== Worker lifecycle state (v0.2.9 · D1/D2/D3/D4) — see GRAVEYARD [AIE-21] [AIE-22] [AIE-23] ====
		private const float PlayerTakeoverGraceDuration = 3.0f;
		private const float CoPilotTakeoverThreshold = 0.18f;
		private const float CoPilotLeverPauseDuration = 0.50f;
		private const float CoPilotLeverMoveEpsilon = 0.0005f;
		private const float StageProgressResetDistance = 1.0f;
		private const float StageProgressSpeedKmh = 1.0f;
		private const int MaxMomentumRunUpAttempts = 3;
		private Vector3 _stageEntryPosition = Vector3.zero;
		private bool _hasMadeProgressSinceStageEntry = false;
		private int _momentumRunUpAttempts = 0;
		private struct CoPilotLeverState
		{
			public float LastPreWriteValue;
			public float LastPostWriteValue;
			public float LastAiCmd;
			public float BaselineValue;
			public float LastObserved;
			public float PauseTimer;
			public bool HasLastPostWrite;

			public void ResetToValue(float val)
			{
				LastPreWriteValue = val;
				LastPostWriteValue = val;
				LastAiCmd = val;
				BaselineValue = val;
				LastObserved = val;
				PauseTimer = 0f;
				HasLastPostWrite = true;
			}

			public void ClearPause(float currentVal)
			{
				if (PauseTimer > 0f)
				{
					ResetToValue(currentVal);
				}
			}

			public void RecordPostWrite(float postWriteVal, float aiCmd)
			{
				LastPostWriteValue = postWriteVal;
				LastAiCmd = aiCmd;
				HasLastPostWrite = true;
			}
		}

		private bool _parkedStateLatched = false;
		private bool _playerWasInCab = false;
		private CoPilotLeverState _copilotThrottleState;
		private CoPilotLeverState _copilotBrakeState;
		private CoPilotLeverState _copilotIndBrakeState;
		private CoPilotLeverState _copilotDynBrakeState;
		private CoPilotLeverState _copilotReverserState;
		// ==== end worker lifecycle state ====

		private void SyncCurrentControlsFromCabLevers()
		{
			if (_controlsOverrider == null)
			{
				return;
			}
			if (_controlsOverrider.Throttle != null)
			{
				_currentThrottle = _controlsOverrider.Throttle.Value;
				_rampThrottle = _currentThrottle;
			}
			if (_controlsOverrider.Brake != null)
			{
				_currentTrainBrake = _controlsOverrider.Brake.Value;
			}
			if (_controlsOverrider.IndependentBrake != null)
			{
				_currentIndependentBrake = _controlsOverrider.IndependentBrake.Value;
			}
			if (_hasDynamicBrake && _controlsOverrider.DynamicBrake != null)
			{
				_currentDynamicBrake = _controlsOverrider.DynamicBrake.Value;
			}
			// CRITICAL INVARIANT [AIE-23]: the reverser baseline must be seeded from the physical notch, using the
			// exact inverse of MapDirectionToReverserControl (0.5f = neutral, >0.1f forward, <-0.1f reverse).
			// Without this, a parked train with an off-centre reverser trips the 0.18f takeover deadzone on frame 1.
			if (_controlsOverrider.Reverser != null)
			{
				float reverserDir = (_controlsOverrider.Reverser.Value - 0.5f) * 2f;
				_currentReverser = ((reverserDir > 0.1f) ? 1f : ((reverserDir < -0.1f) ? (-1f) : 0f));
			}
			SyncLeverObserversFromCab();
		}

		private void SyncLeverObserversFromCab()
		{
			if (_controlsOverrider == null)
			{
				return;
			}
			_copilotThrottleState.ResetToValue((_controlsOverrider.Throttle != null) ? _controlsOverrider.Throttle.Value : _currentThrottle);
			_copilotBrakeState.ResetToValue((_controlsOverrider.Brake != null) ? _controlsOverrider.Brake.Value : _currentTrainBrake);
			_copilotIndBrakeState.ResetToValue((_controlsOverrider.IndependentBrake != null) ? _controlsOverrider.IndependentBrake.Value : _currentIndependentBrake);
			_copilotDynBrakeState.ResetToValue((_hasDynamicBrake && _controlsOverrider.DynamicBrake != null) ? _controlsOverrider.DynamicBrake.Value : _currentDynamicBrake);
			_copilotReverserState.ResetToValue((_controlsOverrider.Reverser != null) ? _controlsOverrider.Reverser.Value : MapDirectionToReverserControl(_currentReverser));
		}

		private void ClearCoPilotLeverPauseStates()
		{
			if (_controlsOverrider == null)
			{
				_copilotThrottleState.PauseTimer = 0f;
				_copilotBrakeState.PauseTimer = 0f;
				_copilotIndBrakeState.PauseTimer = 0f;
				_copilotDynBrakeState.PauseTimer = 0f;
				_copilotReverserState.PauseTimer = 0f;
				return;
			}
			_copilotThrottleState.ClearPause((_controlsOverrider.Throttle != null) ? _controlsOverrider.Throttle.Value : _currentThrottle);
			_copilotBrakeState.ClearPause((_controlsOverrider.Brake != null) ? _controlsOverrider.Brake.Value : _currentTrainBrake);
			_copilotIndBrakeState.ClearPause((_controlsOverrider.IndependentBrake != null) ? _controlsOverrider.IndependentBrake.Value : _currentIndependentBrake);
			_copilotDynBrakeState.ClearPause((_hasDynamicBrake && _controlsOverrider.DynamicBrake != null) ? _controlsOverrider.DynamicBrake.Value : _currentDynamicBrake);
			_copilotReverserState.ClearPause((_controlsOverrider.Reverser != null) ? _controlsOverrider.Reverser.Value : MapDirectionToReverserControl(_currentReverser));
		}

		private bool CanActuateCoPilotLever(ref CoPilotLeverState state)
		{
			return !IsWorkerDriven || state.PauseTimer <= 0f;
		}

		private void RecordCoPilotPostWrite(ref CoPilotLeverState state, float postWriteVal, float aiCmd)
		{
			if (IsWorkerDriven)
			{
				state.RecordPostWrite(postWriteVal, aiCmd);
			}
		}

		// CRITICAL INVARIANT [AIE-23]: the ONLY legal way for a worker session to start. WorkerManager calls this once
		// per attach, in the same frame as AddComponent, and AssignNextItineraryLeg() calls it on every multi-leg
		// departure, so the control baselines, lever observers and 3.0 s takeover grace window are all armed BEFORE
		// the next UpdatePlayerTakeover tick.
		public void BeginWorkerCoPilotSession()
		{
			if (_controlsOverrider == null && _trainCar != null && _trainCar.SimController != null)
			{
				_controlsOverrider = _trainCar.SimController.controlsOverrider;
			}
			if (_controlsOverrider == null || _trainCar == null)
			{
				return;
			}
			SyncCurrentControlsFromCabLevers();
			_playerWasInCab = (PlayerManager.Car == _trainCar);
			_copilotBlendTimer = 0f;
			_playerTakeoverGraceTimer = PlayerTakeoverGraceDuration;
			_parkedStateLatched = false;
			if (Main.ModEntry != null)
			{
				Main.ModEntry.Logger.Log(string.Format("[AITraffic] [CoPilot] Worker session armed on '{0}': grace {1:0.0}s, baseline throttle {2:0.00} / brake {3:0.00} / ind {4:0.00} / rev {5:0.00}.", LocoId, PlayerTakeoverGraceDuration, _currentThrottle, _currentTrainBrake, _currentIndependentBrake, _currentReverser));
			}
		}

		private bool IsPlayerInConsistOrCab()
		{
			if (_trainCar == null || PlayerManager.Car == null)
			{
				return false;
			}
			if (PlayerManager.Car == _trainCar)
			{
				return true;
			}
			return _trainCar.trainset != null && PlayerManager.Car.trainset == _trainCar.trainset;
		}

		// CRITICAL INVARIANT [AIE-23]: never accuse a lever the simulation notched/damped/clamped itself.
		// Only genuine player handle movement off LastPostWriteValue pauses AI writes on that lever (0.50 s
		// accumulation window) and triggers takeover immediately once displacement from BaselineValue exceeds 0.18f.
		private static bool EvaluateLeverMovementAndTakeover(ref CoPilotLeverState state, float actual, float dt, out float expectedBaseline)
		{
			if (!state.HasLastPostWrite)
			{
				state.ResetToValue(actual);
				expectedBaseline = actual;
				return false;
			}

			if (state.PauseTimer > 0f)
			{
				if (Mathf.Abs(actual - state.LastObserved) > CoPilotLeverMoveEpsilon)
				{
					state.PauseTimer = CoPilotLeverPauseDuration;
					state.LastObserved = actual;
				}
				else
				{
					state.PauseTimer = Mathf.Max(0f, state.PauseTimer - dt);
				}

				if (state.PauseTimer > 0f && Mathf.Abs(actual - state.BaselineValue) > CoPilotTakeoverThreshold)
				{
					expectedBaseline = state.BaselineValue;
					return true;
				}

				if (state.PauseTimer <= 0f)
				{
					state.ResetToValue(actual);
				}
				expectedBaseline = state.BaselineValue;
				return false;
			}

			float deltaFromPost = actual - state.LastPostWriteValue;
			if (Mathf.Abs(deltaFromPost) > CoPilotLeverMoveEpsilon)
			{
				float remainingToCmd = state.LastAiCmd - state.LastPostWriteValue;
				bool movedTowardAiCmd = Mathf.Abs(remainingToCmd) > CoPilotLeverMoveEpsilon
					&& (deltaFromPost * remainingToCmd > 0f)
					&& (Mathf.Abs(deltaFromPost) <= Mathf.Abs(remainingToCmd) + CoPilotLeverMoveEpsilon);
				bool snappedBackToPreWrite = Mathf.Abs(state.LastPostWriteValue - state.LastPreWriteValue) > CoPilotLeverMoveEpsilon
					&& Mathf.Abs(actual - state.LastPreWriteValue) <= CoPilotLeverMoveEpsilon;

				if (!movedTowardAiCmd && !snappedBackToPreWrite)
				{
					state.BaselineValue = state.LastPostWriteValue;
					state.LastObserved = actual;
					state.PauseTimer = CoPilotLeverPauseDuration;
					if (Mathf.Abs(actual - state.BaselineValue) > CoPilotTakeoverThreshold)
					{
						expectedBaseline = state.BaselineValue;
						return true;
					}
					expectedBaseline = state.BaselineValue;
					return false;
				}
			}

			state.LastPreWriteValue = actual;
			state.BaselineValue = actual;
			state.LastObserved = actual;
			expectedBaseline = actual;
			return false;
		}

		private void UpdatePlayerTakeover(float dt)
		{
			if (!IsWorkerDriven || _trainCar == null || _controlsOverrider == null || State == EngineState.TerminusStop || _parkedStateLatched)
			{
				return;
			}
			if (State == EngineState.CoPilotStandby)
			{
				if (IsPlayerInConsistOrCab() && IniConfigManager.Instance != null && IniConfigManager.Instance.IsCoPilotResumeHotkeyDown())
				{
					ResumeAIDriving(true);
				}
				return;
			}
			bool inCab = PlayerManager.Car == _trainCar;
			if (!inCab)
			{
				_playerWasInCab = false;
				ClearCoPilotLeverPauseStates();
				return;
			}
			if (!_playerWasInCab)
			{
				_playerWasInCab = true;
				if (_copilotBlendTimer <= 0f)
				{
					SyncCurrentControlsFromCabLevers();
				}
				else
				{
					SyncLeverObserversFromCab();
				}
				_playerTakeoverGraceTimer = Mathf.Max(_playerTakeoverGraceTimer, PlayerTakeoverGraceDuration);
				return;
			}
			// CRITICAL INVARIANT [AIE-23]: these masks are evaluated before any lever test, so a hire, resume,
			// or cab-entry transition can never produce a takeover. The grace countdown itself is ticked exactly
			// once per frame in Update().
			if (_isStartingEngine || _copilotBlendTimer > 0f || _playerTakeoverGraceTimer > 0f)
			{
				SyncLeverObserversFromCab();
				return;
			}
			// CRITICAL INVARIANT [WRK-10]: staging hold masks train/ind brake baseline context (0.18f deadzone)
			bool flag2 = (_isEmergencyStop || _isHoldingAtLoop || (_isWorkerApproachStaging && _isApproachStaging)) && CurrentSpeedKmh < 0.2f;
			float num = (flag2 ? 1f : _currentTrainBrake);
			float num2 = (flag2 ? 1f : _currentIndependentBrake);
			float throttleValue = ((_controlsOverrider.Throttle != null) ? _controlsOverrider.Throttle.Value : _currentThrottle);
			float brakeValue = ((_controlsOverrider.Brake != null) ? _controlsOverrider.Brake.Value : num);
			float indBrakeValue = ((_controlsOverrider.IndependentBrake != null) ? _controlsOverrider.IndependentBrake.Value : num2);
			float dynBrakeValue = ((_hasDynamicBrake && _controlsOverrider.DynamicBrake != null) ? _controlsOverrider.DynamicBrake.Value : _currentDynamicBrake);
			float reverserValue = ((_controlsOverrider.Reverser != null) ? _controlsOverrider.Reverser.Value : MapDirectionToReverserControl(_currentReverser));
			float throttleExpected = throttleValue;
			float brakeExpected = brakeValue;
			float indBrakeExpected = indBrakeValue;
			float dynBrakeExpected = dynBrakeValue;
			float reverserExpected = reverserValue;
			bool throttleTakeover = (_controlsOverrider.Throttle != null) && EvaluateLeverMovementAndTakeover(ref _copilotThrottleState, throttleValue, dt, out throttleExpected);
			bool brakeTakeover = (_controlsOverrider.Brake != null) && EvaluateLeverMovementAndTakeover(ref _copilotBrakeState, brakeValue, dt, out brakeExpected);
			bool indBrakeTakeover = (_controlsOverrider.IndependentBrake != null) && EvaluateLeverMovementAndTakeover(ref _copilotIndBrakeState, indBrakeValue, dt, out indBrakeExpected);
			bool dynBrakeTakeover = (_hasDynamicBrake && _controlsOverrider.DynamicBrake != null) && EvaluateLeverMovementAndTakeover(ref _copilotDynBrakeState, dynBrakeValue, dt, out dynBrakeExpected);
			bool reverserTakeover = false;
			if (CurrentSpeedMs < 0.15f && _controlsOverrider.Reverser != null)
			{
				reverserTakeover = EvaluateLeverMovementAndTakeover(ref _copilotReverserState, reverserValue, dt, out reverserExpected);
			}
			else
			{
				_copilotReverserState.ResetToValue(reverserValue);
			}
			string touchedLever = null;
			float touchedActual = 0f;
			float touchedExpected = 0f;
			if (throttleTakeover)
			{
				touchedLever = "throttle";
				touchedActual = throttleValue;
				touchedExpected = throttleExpected;
			}
			else if (brakeTakeover)
			{
				touchedLever = "train brake";
				touchedActual = brakeValue;
				touchedExpected = brakeExpected;
			}
			else if (indBrakeTakeover)
			{
				touchedLever = "independent brake";
				touchedActual = indBrakeValue;
				touchedExpected = indBrakeExpected;
			}
			else if (dynBrakeTakeover)
			{
				touchedLever = "dynamic brake";
				touchedActual = dynBrakeValue;
				touchedExpected = dynBrakeExpected;
			}
			else if (reverserTakeover)
			{
				touchedLever = "reverser";
				touchedActual = reverserValue;
				touchedExpected = reverserExpected;
			}
			if (touchedLever != null)
			{
				LogCoPilotTakeover(touchedLever, touchedActual, touchedExpected);
				EnterCoPilotStandby();
			}
		}

		// CRITICAL INVARIANT [AIE-23]: every takeover leaves exactly one Player.log line naming the lever and both
		// values, so the next playtest can be diagnosed without a debug build (R1.6).
		private void LogCoPilotTakeover(string lever, float actual, float expected)
		{
			if (Main.ModEntry != null)
			{
				Main.ModEntry.Logger.Warning(string.Format("[AITraffic] [CoPilot] Takeover on '{0}': {1} lever {2:0.00} vs expected {3:0.00} (grace inactive).", LocoId, lever, actual, expected));
			}
		}

		public void EnterCoPilotStandby(bool suppressDefaultToast = false)
		{
			if (State == EngineState.CoPilotStandby || State == EngineState.TerminusStop)
			{
				return;
			}
			SyncCurrentControlsFromCabLevers();
			_copilotBlendTimer = 0f;
			_isEmergencyStop = false;
			_isHoldingAtLoop = false;
			_holdAtNextLoopRequested = false;
			_sanderRequested = false;
			if (_isHornPatternActive)
			{
				_isHornPatternActive = false;
				if (_controlsOverrider != null && _controlsOverrider.Horn != null)
				{
					_controlsOverrider.Horn.Set(0f);
				}
			}
			if (ThrottlePID != null)
			{
				ThrottlePID.Reset();
			}
			if (BrakePID != null)
			{
				BrakePID.Reset();
			}
			State = EngineState.CoPilotStandby;
			if (IsTurnaroundActive)
			{
				ReleaseYieldableTurnaroundLocks();
			}
			// CRITICAL INVARIANT [AIE-23]: standby entry is a state transition, not a rendering event — log it once,
			// with the loco id, so the takeover is visible in Player.log (it was toast-only and therefore invisible).
			if (Main.ModEntry != null)
			{
				Main.ModEntry.Logger.Warning(string.Format("[AITraffic] [CoPilot] '{0}' handed over to the player at {1:0.0} km/h (state CoPilotStandby).", LocoId, CurrentSpeedKmh));
			}
			if (!suppressDefaultToast && WorkerManager.Instance != null)
			{
				string hotkey = (IniConfigManager.Instance != null && IniConfigManager.Instance.Economy != null && !string.IsNullOrEmpty(IniConfigManager.Instance.Economy.CoPilotResumeHotkey))
					? IniConfigManager.Instance.Economy.CoPilotResumeHotkey
					: "Ctrl+A";
				WorkerManager.Instance.ShowToast(
					string.Format("You have taken over manual control of {0}. Press [{1}] or use Comms Radio [AI WORKER] to re-engage AI driver.", LocoId, hotkey),
					"[AI Co-Pilot Standby]",
					10f);
			}
		}

		// CRITICAL INVARIANT [WRK-09]: Physical Resource Consumption Stall & Slip Capping
		private void UpdateResourceConsumptionStallCapping(float dt)
		{
			int count = _resourcePorts.Count;
			if (count == 0 || _lastResourcePortValues.Count != count || _resourcePortIsSand.Count != count)
			{
				return;
			}
			if (State == EngineState.CoPilotStandby)
			{
				for (int i = 0; i < count; i++)
				{
					Port p = _resourcePorts[i];
				if (p != null)
				{
					_lastResourcePortValues[i] = p.Value;
				}
				}
				return;
			}
			bool isZeroDrainHold = State == EngineState.Idle
				|| State == EngineState.StationHold
				|| State == EngineState.TerminusStop
				|| _isHoldingForCorridor
				|| _isHoldingInMultiTrack
				|| _isApproachStaging
				|| _isHoldingAtLoop
				|| _isEmergencyStop
				|| _stoppedAtRedTimer > 0.5f
				|| _hillStagnationTimer > 5.0f
				|| HillStage == HillLaunchStage.PermanentStall
				|| _runAroundStage == RunAroundStage.SecureConsist
				|| _runAroundStage == RunAroundStage.UncoupleLocomotive
				|| _runAroundStage == RunAroundStage.ConsistRecommission
				|| _reverseShoveStage == ReverseShoveStage.HaltingForShove
				|| IsSetOutActive;

			bool isSlipOrHillCap = _isWheelSlipping
				|| _isWheelSliding
				|| IsHillLaunching
				|| HillStage != HillLaunchStage.None
				|| _hillStagnationTimer > 0f;

			for (int i = 0; i < count; i++)
			{
				Port port = _resourcePorts[i];
				if (port == null)
				{
					continue;
				}
				float prevVal = _lastResourcePortValues[i];
				float curVal = port.Value;
				float consumed = prevVal - curVal;
				if (consumed > 0f && consumed < 50f)
				{
					if (isZeroDrainHold)
					{
						curVal = prevVal;
						port.Value = curVal;
					}
					else if (isSlipOrHillCap)
					{
						float keepFraction = _resourcePortIsSand[i] ? 0.25f : 0.20f;
						curVal = prevVal - (consumed * keepFraction);
						port.Value = curVal;
					}
				}
				_lastResourcePortValues[i] = curVal;
			}
		}

		public void ResetWorkerBlockedAlertState(float cooldownSeconds)
		{
			_workerObstructionHoldTimer = 0f;
			_runAroundBlockedTimer = 0f;
			_reverseShoveBlockedTimer = 0f;
			_runAroundStallTimer = 0f;
			_reverseShoveStallTimer = 0f;
			_workerBlockedAlertCooldown = Mathf.Max(0f, cooldownSeconds);
			_workerBlockedEvalInProgress = false;
			_workerBlockedEvalStep = 0;
			_hasPendingWorkerBlockedAlert = false;
			_setOutClearanceBlockedNotified = false;
			_workerBlockedReason = string.Empty;
			_precalculatedWorkerBypassPath = null;
			_precalculatedWorkerBypassIsShunting = false;
			_precalculatedWorkerBypassSignal = null;
			_precalculatedWorkerBypassTargetSignal = null;
			_hasPrecalculatedWorkerPassingLoop = false;
			_precalculatedWorkerLoopSwitch = null;
			_precalculatedWorkerLoopBranch = 0;
			_precalculatedWorkerLoopTrack = null;
		}

		public void AcknowledgeWorkerBlockedWait(float waitSeconds)
		{
			ResetWorkerBlockedAlertState(Mathf.Max(15f, waitSeconds));
		}

		public bool ExecutePrecalculatedWorkerBypass()
		{
			if (IsTurnaroundActive || IsSetOutActive || !HasPrecalculatedWorkerBypass)
			{
				return false;
			}
			RailTrack curTrack = CurrentTrack;
			CurrentPath = _precalculatedWorkerBypassPath;
			int idx = ((curTrack != null) ? CurrentPath.Tracks.IndexOf(curTrack) : 0);
			CurrentPathTrackIndex = Mathf.Max(0, idx);
			_upcomingTracks.Clear();
			for (int i = CurrentPathTrackIndex; i < CurrentPath.Tracks.Count; i++)
			{
				_upcomingTracks.Add(CurrentPath.Tracks[i]);
			}
			if (_precalculatedWorkerBypassIsShunting)
			{
				_isOnSightShuntingMode = true;
				_isSelfBlockedShunting = false;
				_shuntingBypassedSignal = _precalculatedWorkerBypassSignal;
				SetShuntingTarget(_precalculatedWorkerBypassTargetSignal);
			}
			_obstacleTrack = null;
			DistanceToObstacle = float.PositiveInfinity;
			_obstacleWaitTimer = 0f;
			_stoppedAtRedTimer = 0f;
			_hasPendingDivergingSwitchHold = false;
			_pendingDivergingSwitchDistance = float.PositiveInfinity;
			_isHoldingForCorridor = false;
			_isHoldingInMultiTrack = false;
			_corridorHoldDistance = float.PositiveInfinity;
			_switchHoldDistance = float.PositiveInfinity;
			ResetWorkerBlockedAlertState(30f);
			Resume();
			return true;
		}

		public bool ExecuteWorkerYieldReverse()
		{
			if (IsTurnaroundActive || IsSetOutActive)
			{
				return false;
			}
			ClearYieldReversePlanState();
			if (!HasPrecalculatedWorkerPassingLoop || _yieldReversePathTracks.Count == 0)
			{
				if (!FindNearestTrailingPassingLoop(out _precalculatedWorkerLoopSwitch, out _precalculatedWorkerLoopBranch, out _precalculatedWorkerLoopTrack))
				{
					if (!HasPrecalculatedWorkerPassingLoop)
					{
						return false;
					}
				}
			}
			_trailingLoopSwitch = _precalculatedWorkerLoopSwitch;
			_trailingLoopBranch = _precalculatedWorkerLoopBranch;
			_trailingLoopTrack = _precalculatedWorkerLoopTrack;
			_yieldReverseStage = YieldReverseStage.HaltAndYield;
			_yieldReverseTimer = 0f;
			ReleaseForwardLocksAndSignalReservationsForYieldReverse();
			_isHoldingForCorridor = true;
			_corridorHoldReason = "Yield Reverse into Passing Loop (Radio Order)";
			ResetWorkerBlockedAlertState(60f);
			_isEmergencyStop = false;
			_holdAtNextLoopRequested = false;
			_isHoldingAtLoop = false;
			ReleaseAllConsistHandbrakes();
			EnsureEngineRunning();
			return true;
		}

		// CRITICAL INVARIANT [WRK-10]: approach-staging congestion audit; never latch unless the receiving track is blocked and a stop line is computable
		private void AuditWorkerApproachCongestion(float dt)
		{
			if (!IsWorkerDriven || !IsTerminusDestination || HasArrivedAtDestination || State == EngineState.TerminusStop || State == EngineState.CoPilotStandby)
			{
				ClearWorkerApproachStaging();
			}
			else
			{
				if (IsTurnaroundActive || _yieldReverseStage != YieldReverseStage.None || _offRouteRecoveryStage != OffRouteRecoveryStage.None || _isEmergencyStop || _isHoldingAtLoop || CurrentPath == null || CurrentPath.Tracks == null || CurrentPath.Tracks.Count == 0)
				{
					return;
				}
				bool hasDestShove = (_destinationShovePlan != null && _destinationShoveStage == DestinationShoveStage.None && _destinationShovePlan.DestTrack != null);
				RailTrack railTrack = hasDestShove ? _destinationShovePlan.DestTrack : CurrentPath.Tracks[CurrentPath.Tracks.Count - 1];
				int commitIdx = hasDestShove && _destinationShovePlan.PullPastStemTrack != null
					? CurrentPath.Tracks.LastIndexOf(_destinationShovePlan.PullPastStemTrack)
					: (CurrentPath.Tracks.Count - 1);
				if (commitIdx < 0) commitIdx = CurrentPath.Tracks.Count - 1;
				if (railTrack == null || CurrentPathTrackIndex >= commitIdx)
				{
					ClearWorkerApproachStaging();
					return;
				}
				bool isReceivingBlocked = hasDestShove ? IsDestinationShoveReceivingBlocked() : IsWorkerStagingTrackBlocked(railTrack);
				if (!_isWorkerApproachStaging)
				{
					_workerApproachAuditTimer -= dt;
					if (_workerApproachAuditTimer > 0f)
					{
						return;
					}
					_workerApproachAuditTimer = 1f;
					if (!isReceivingBlocked || !WorkerManager.TryGetWorkerApproachContext(this, out var station, out var isAutoSelectedTrack))
					{
						return;
					}
					float num = ComputeWorkerStagingStopDistance(station);
					_isWorkerApproachStaging = true;
					_workerStagingStation = station;
					_workerStagingIsAutoTrack = isAutoSelectedTrack;
					_workerAltSearchExhausted = !isAutoSelectedTrack;
					_workerAltCandidatesReady = false;
					_workerStagingHasStopLine = !float.IsInfinity(num);
					_workerStagingStopDistToDest = (_workerStagingHasStopLine ? (DistanceToDestination - num) : 0f);
					_approachStagingPollTimer = 15f;
					WorkerManager.SetWorkerTaskStatusMessage(this, $"Approach staging: arrival track '{railTrack.name}' occupied");
					if (Main.IsDebugLoggingEnabled)
					{
						Main.LogDebug($"[AITraffic] Worker '{LocoId}' approach staging latched: dest='{railTrack.name}', stopDist={num:F0}m, auto={isAutoSelectedTrack}.");
					}
				}
				if (_workerStagingIsAutoTrack && !_workerAltSearchExhausted && TryAdoptWorkerAlternateArrivalTrack(railTrack))
				{
					return;
				}
				string text = ((_workerStagingStation != null && _workerStagingStation.stationInfo != null) ? _workerStagingStation.stationInfo.Name : (DestinationStationName ?? "Destination"));
				if (!_isApproachStaging)
				{
					_workerApproachAuditTimer -= dt;
					if (_workerApproachAuditTimer <= 0f)
					{
						_workerApproachAuditTimer = 1f;
						if (!(hasDestShove ? IsDestinationShoveReceivingBlocked() : IsWorkerStagingTrackBlocked(railTrack)))
						{
							ClearWorkerApproachStaging();
							return;
						}
					}
					if (CurrentSpeedKmh < 0.2f && (!_workerStagingHasStopLine || GetWorkerStagingLiveStopDistance() <= 30f))
					{
						_isApproachStaging = true;
						TargetSpeedKmh = 0f;
						TargetSpeedMs = 0f;
						_commandedThrottle = 0f;
						_rampThrottle = 0f;
						_commandedTrainBrake = 1f;
						if (SwitchController.Instance != null)
						{
							SwitchController.Instance.ReleaseAllLocksFor(this);
						}
						_approachStagingPollTimer = 15f;
						WorkerManager.SetWorkerTaskStatusMessage(this, $"STAGING at {text} approach: receiving track occupied");
						if (WorkerManager.Instance != null)
						{
							WorkerManager.Instance.ShowToast($"[AI Worker] Train {LocoId} holding at {text} Approach - Receiving track occupied. Waiting for clearance.", "[AI Worker Dispatcher]", 10f, null, null, playWarningSound: true);
						}
					}
					return;
				}
				_approachStagingPollTimer -= dt;
				if (_approachStagingPollTimer > 0f)
				{
					return;
				}
				_approachStagingPollTimer = 15f;
				if (!(hasDestShove ? IsDestinationShoveReceivingBlocked() : IsWorkerStagingTrackBlocked(railTrack)))
				{
					WorkerManager.SetWorkerTaskStatusMessage(this, $"En route to {text}");
					if (WorkerManager.Instance != null)
					{
						WorkerManager.Instance.ShowToast($"[AI Worker] Train {LocoId}: receiving track at {text} clear - proceeding.", "[AI Worker Dispatcher]", 6f);
					}
					ClearWorkerApproachStaging();
				}
				else if (_workerStagingIsAutoTrack)
				{
					_workerAltSearchExhausted = false;
					_workerAltCandidatesReady = false;
				}
			}
		}


		// CRITICAL INVARIANT [WRK-10]: frame-atomic staging reset; caller clears _isApproachStaging in the same frame. Do NOT reset _workerStagingStopDistToDest here.
		private void ClearWorkerApproachStaging()
		{
			_isWorkerApproachStaging = false;
			_isApproachStaging = false;
			_workerStagingHasStopLine = false;
			_workerStagingIsAutoTrack = false;
			_workerStagingStation = null;
			_workerAltSearchExhausted = false;
			_workerAltCandidatesReady = false;
			_workerApproachAuditTimer = 1f;
		}

		// CRITICAL INVARIANT [WRK-10]/[RGR-06]: occupancy test for the receiving track; null track is blocked (fail-closed)
		private bool IsWorkerStagingTrackBlocked(RailTrack track)
		{
			if (track == null)
			{
				return true;
			}
			return TrafficScheduler.IsTrackOccupied(track) || (RailGraph.Instance != null && RailGraph.Instance.IsTrackOccupied(track, (_trainCar != null) ? _trainCar.trainset : null)) || SignalRegistry.IsTrackOccupiedByPlayer(track, (_trainCar != null) ? _trainCar.trainset : null);
		}

		// CRITICAL INVARIANT [WRK-10]: live stop distance vs the latched stop line
		private float GetWorkerStagingLiveStopDistance()
		{
			if (!_workerStagingHasStopLine)
			{
				return float.PositiveInfinity;
			}
			float num = Mathf.Max(0f, DistanceToDestination - _workerStagingStopDistToDest);
			return (CurrentSpeedKmh < 1.5f && num <= 30f) ? 0f : num;
		}

		// CRITICAL INVARIANT [WRK-GATE-1]: re-evaluate the D1 window each reservation-gate pass; latch true once the consist leaves the origin yard (or the lookup fails → treat as cleared)
		private void UpdateOriginYardClearedLatch()
		{
			if (_hasClearedOriginYard)
			{
				return;
			}
			RailTrack currentTrack = (CurrentPath != null && CurrentPath.Tracks != null && CurrentPathTrackIndex >= 0 && CurrentPathTrackIndex < CurrentPath.Tracks.Count)
				? CurrentPath.Tracks[CurrentPathTrackIndex]
				: null;
			if (currentTrack == null)
			{
				_hasClearedOriginYard = true;
				return;
			}
			string yardId = null;
			var logicTrack = AITraffic.Compat.ModCompatManager.GetLogicTrack(currentTrack);
			if (logicTrack?.ID != null)
			{
				yardId = s_trackYardIdGetter(logicTrack.ID);
			}
			if (yardId == null || yardId != _originYardId)
			{
				_hasClearedOriginYard = true;
			}
		}

		// CRITICAL INVARIANT [WRK-10]/[AIE-16]: stop-line computation must return PositiveInfinity (no line) rather than an unsafe small distance
		private float ComputeWorkerStagingStopDistance(StationController station)
		{
			if (CurrentPath == null || CurrentPath.Tracks == null || CurrentPath.Tracks.Count == 0 || float.IsInfinity(DistanceToDestination))
			{
				return float.PositiveInfinity;
			}
			List<RailTrack> tracks = CurrentPath.Tracks;
			int num = Mathf.Clamp(CurrentPathTrackIndex, 0, tracks.Count - 1);
			float num2 = 0f;
			for (int i = num + 1; i < tracks.Count; i++)
			{
				RailTrack railTrack = tracks[i];
				if (railTrack != null && railTrack.curve != null)
				{
					num2 += railTrack.curve.length;
				}
			}
			if (num < tracks.Count - 1)
			{
				Signals.Game.Signal unusedDestStopSig;
				bool unusedTwoOpenSides;
				num2 = Mathf.Max(0f, num2 - GetDestinationStopSetback(out unusedDestStopSig, out unusedTwoOpenSides));
			}
			float num3 = Mathf.Max(0f, DistanceToDestination - num2);
			RailTrack railTrack2 = tracks[num];
			List<RailTrack> list = ((station != null) ? station.AllStationTracks : null);
			TrainCar trainCar = GetConsistTailCar() ?? _trainCar;
			if (railTrack2 != null && _trainCar != null && trainCar != null && _trainCar.FrontBogie != null && _trainCar.RearBogie != null && trainCar.FrontBogie != null && trainCar.RearBogie != null && _trainCar.FrontBogie.track == railTrack2 && _trainCar.RearBogie.track == railTrack2 && trainCar.FrontBogie.track == railTrack2 && trainCar.RearBogie.track == railTrack2 && railTrack2.curve != null && railTrack2.curve.length >= ConsistLengthMeters + 25f && IsPassingLoopOrYardTrack(railTrack2) && (list == null || !list.Contains(railTrack2)))
			{
				float num4 = num3 - 35f;
				if (num4 >= CalculateStoppingDistance())
				{
					return num4;
				}
			}
			float num5 = float.PositiveInfinity;
			for (int j = 0; j < _upcomingSignals.Count; j++)
			{
				SignalRegistry.UpcomingSignal upcomingSignal = _upcomingSignals[j];
				if (upcomingSignal.Signal != null && !(upcomingSignal.Distance < 0f) && !(upcomingSignal.Distance >= DistanceToDestination) && SignalRegistry.IsEntrySignal(upcomingSignal.Signal) && upcomingSignal.Distance < num5)
				{
					num5 = upcomingSignal.Distance;
				}
			}
			if (!float.IsPositiveInfinity(num5))
			{
				return Mathf.Max(0f, num5 - 20f);
			}
			int num6 = tracks.Count - 1;
			if (list != null)
			{
				for (int k = num + 1; k < tracks.Count; k++)
				{
					if (tracks[k] != null && list.Contains(tracks[k]))
					{
						num6 = k;
						break;
					}
				}
			}
			float num7 = num3;
			for (int l = num + 1; l < num6; l++)
			{
				RailTrack railTrack3 = tracks[l];
				if (railTrack3 != null && railTrack3.curve != null)
				{
					num7 += railTrack3.curve.length;
				}
			}
			float num8 = num3;
			for (int m = num + 1; m <= num6; m++)
			{
				RailTrack railTrack4 = tracks[m - 1];
				RailTrack railTrack5 = tracks[m];
				if (railTrack4 == null || railTrack5 == null)
				{
					break;
				}
				if (((railTrack5.inJunction != null && DoesJunctionConnectTrack(railTrack5.inJunction, railTrack4)) || (railTrack5.outJunction != null && DoesJunctionConnectTrack(railTrack5.outJunction, railTrack4))) && num7 - num8 <= 600f)
				{
					return Mathf.Max(0f, num8 - 35f);
				}
				if (railTrack5.curve != null)
				{
					num8 += railTrack5.curve.length;
				}
			}
			return float.PositiveInfinity;
		}

		// CRITICAL INVARIANT [WRK-10]/[AIE-12]/[AIE-16]: alternate-arrival adoption; path swap must keep the staging latch consistent and re-adopt a reachable, unoccupied track only
		private bool TryAdoptWorkerAlternateArrivalTrack(RailTrack blockedDestTrack)
		{
			RailTrack railTrack = CurrentTrack;
			if (railTrack == null && _trainCar != null)
			{
				if (_trainCar.FrontBogie != null && _trainCar.FrontBogie.track != null)
				{
					railTrack = _trainCar.FrontBogie.track;
				}
				else if (_trainCar.RearBogie != null && _trainCar.RearBogie.track != null)
				{
					railTrack = _trainCar.RearBogie.track;
				}
			}
			if (railTrack == null || _workerStagingStation == null)
			{
				_workerAltSearchExhausted = true;
				return false;
			}
			if (!_workerAltCandidatesReady)
			{
				bool requireDoubleEnded = WorkerManager.DoesCurrentLegRequireDoubleEndedTrack(this);
				WorkerManager.CollectWorkerArrivalCandidates(_workerStagingStation, ConsistLengthMeters, blockedDestTrack, _workerCandidateTracksScratch, requireDoubleEnded);
				_workerAltCandidatesReady = true;
			}
			List<RailTrack> workerCandidateTracksScratch = _workerCandidateTracksScratch;
			PathfinderOptions pathfinderOptions = new PathfinderOptions();
			pathfinderOptions.Requester = this;
			pathfinderOptions.RequesterTrainset = ((_trainCar != null) ? _trainCar.trainset : null);
			pathfinderOptions.PreferSpeedOverDistance = true;
			pathfinderOptions.AvoidOccupiedTracks = true;
			pathfinderOptions.StrictlyAvoidOccupied = true;
			pathfinderOptions.AvoidReservedTracks = true;
			pathfinderOptions.StrictlyAvoidReserved = false;
			pathfinderOptions.PreventPlayerOvertake = false;
			pathfinderOptions.MaxSearchDistance = 5000000f;
			bool flag = TargetDirection >= 0f;
			if (_trainCar != null && _trainCar.FrontBogie != null && _trainCar.RearBogie != null && _trainCar.FrontBogie.traveller != null && _trainCar.RearBogie.traveller != null && _trainCar.FrontBogie.track == _trainCar.RearBogie.track)
			{
				flag = _trainCar.FrontBogie.traveller.Span >= _trainCar.RearBogie.traveller.Span;
			}
			int num = Mathf.Min(workerCandidateTracksScratch.Count, 6);
			for (int i = 0; i < num; i++)
			{
				RailTrack railTrack2 = workerCandidateTracksScratch[i];
				if (railTrack2 == null || railTrack2 == blockedDestTrack || IsWorkerStagingTrackBlocked(railTrack2))
				{
					continue;
				}
				string requestKey = BuildRerouteKey("WRKDEST", railTrack, blockedDestTrack, railTrack2, flag);
				if (!TryGetAsyncReroute(requestKey, railTrack, railTrack2, flag, pathfinderOptions, out var path))
				{
					_reroutePending = true;
					return false;
				}
				if (path != null && path.Tracks != null && path.Tracks.Count > 1 && path.Tracks[path.Tracks.Count - 1] == railTrack2)
				{
					CurrentPath = path;
					_upcomingTracks.Clear();
					int num2 = CurrentPath.Tracks.IndexOf(railTrack);
					CurrentPathTrackIndex = ((num2 >= 0) ? num2 : 0);
					for (int j = CurrentPathTrackIndex; j < CurrentPath.Tracks.Count; j++)
					{
						_upcomingTracks.Add(CurrentPath.Tracks[j]);
					}
					ClearDestinationShoveState();
					DestinationTrackName = railTrack2.name;
					DistanceToDestination = path.TotalDistance;
					ClearWorkerApproachStaging();
					WorkerManager.NotifyWorkerArrivalTrackAdopted(this, railTrack2);
					if (Main.IsDebugLoggingEnabled)
					{
						Main.LogDebug($"[AITraffic] Worker '{LocoId}' adopted auto-selected arrival track '{railTrack2.name}' (was '{blockedDestTrack.name}').");
					}
					return true;
				}
			}
			_workerAltSearchExhausted = true;
			return false;
		}

		public bool IsAnyReverseProtocolActive
		{
			get
			{
				return _yieldReverseStage != YieldReverseStage.None
					|| _offRouteRecoveryStage != OffRouteRecoveryStage.None;
			}
		}

		// CRITICAL INVARIANT [WRK-15]: Resolve live spline travel polarity on CurrentTrack (including reversed cabs and straddled bogies)
		// for async Goal 4 Comms Radio in-flight destination track changes without blocking the main thread.
		public bool GetCurrentTravelForwardOnTrack()
		{
			bool forward = TargetDirection >= 0f;
			if (_trainCar != null && _trainCar.FrontBogie != null && _trainCar.RearBogie != null
				&& _trainCar.FrontBogie.traveller != null && _trainCar.RearBogie.traveller != null
				&& _trainCar.FrontBogie.track == _trainCar.RearBogie.track)
			{
				forward = _trainCar.FrontBogie.traveller.Span >= _trainCar.RearBogie.traveller.Span;
				if (_ambientLockedReverser < 0f)
				{
					forward = !forward;
				}
				return forward;
			}

			if (CurrentPath != null && CurrentPath.Tracks != null && RailGraph.Instance != null)
			{
				int idx = (CurrentTrack != null)
					? CurrentPath.Tracks.IndexOf(CurrentTrack, Mathf.Max(0, CurrentPathTrackIndex - 1))
					: -1;
				if (idx < 0) idx = CurrentPathTrackIndex;
				if (idx >= 0 && idx + 1 < CurrentPath.Tracks.Count)
				{
					RailEdge curEdge = RailGraph.Instance.GetEdge(CurrentPath.Tracks[idx]);
					RailEdge nextEdge = RailGraph.Instance.GetEdge(CurrentPath.Tracks[idx + 1]);
					if (curEdge != null && nextEdge != null)
					{
						if (curEdge.ToNode != null && (curEdge.ToNode == nextEdge.FromNode || curEdge.ToNode == nextEdge.ToNode))
						{
							return true;
						}
						if (curEdge.FromNode != null && (curEdge.FromNode == nextEdge.FromNode || curEdge.FromNode == nextEdge.ToNode))
						{
							return false;
						}
					}
				}
			}
			return forward;
		}

		// CRITICAL INVARIANT [WRK-15]: Atomic mid-flight destination track adoption (Goal 4). Requires liveTrack in newPath before final track,
		// preserves Co-Pilot/E-Stop/Hold-Loop states, and clears staging/alert/realign state per [WRK-10] without calling Resume().
		public bool AdoptPlayerSelectedDestinationTrack(RailPath newPath, RailTrack newDestTrack)
		{
			if (newPath == null || !newPath.IsValid || newPath.Tracks == null || newPath.Tracks.Count < 2
				|| newDestTrack == null || newPath.Tracks[newPath.Tracks.Count - 1] != newDestTrack)
			{
				return false;
			}
			if (IsTurnaroundActive || IsSetOutActive || HasArrivedAtDestination || IsAnyReverseProtocolActive)
			{
				return false;
			}

			RailTrack liveTrack = CurrentTrack;
			if (liveTrack == null && _trainCar != null)
			{
				if (_trainCar.FrontBogie != null && _trainCar.FrontBogie.track != null)
				{
					liveTrack = _trainCar.FrontBogie.track;
				}
				else if (_trainCar.RearBogie != null && _trainCar.RearBogie.track != null)
				{
					liveTrack = _trainCar.RearBogie.track;
				}
			}
			if (liveTrack == null)
			{
				return false;
			}

			int liveIdx = newPath.Tracks.IndexOf(liveTrack);
			if (liveIdx < 0 || liveIdx >= newPath.Tracks.Count - 1)
			{
				return false;
			}

			CurrentPath = newPath;
			CurrentPathTrackIndex = liveIdx;
			_upcomingTracks.Clear();
			float remainingDist = 0f;
			for (int i = liveIdx; i < newPath.Tracks.Count; i++)
			{
				RailTrack trk = newPath.Tracks[i];
				_upcomingTracks.Add(trk);
				if (trk != null && trk.curve != null)
				{
					remainingDist += trk.curve.length;
				}
			}

			ClearDestinationShoveState();
			DestinationTrackName = newDestTrack.name;
			DistanceToDestination = (remainingDist > 0f) ? remainingDist : newPath.TotalDistance;
			ClearWorkerApproachStaging();
			ClearRightHandRealignState();
			ResetWorkerBlockedAlertState(0f);
			_pathUpdateCooldown = 0f;
			_speedProfileUpdateCooldown = 0f;
			_hasPendingDivergingSwitchHold = false;
			_pendingDivergingSwitchDistance = float.PositiveInfinity;
			_switchHoldDistance = float.PositiveInfinity;
			_obstacleTrack = null;
			DistanceToObstacle = float.PositiveInfinity;
			_reroutePending = false;

			return true;
		}

		private static bool IsPassingLoopOrYardTrack(RailTrack track)
		{
			if (track == null)
			{
				return false;
			}
			if (Pathfinder.IsStorageOrShuntingTrack(track))
			{
				return true;
			}
			string name = track.name ?? string.Empty;
			return name.IndexOf("-L]", StringComparison.OrdinalIgnoreCase) >= 0
				|| name.IndexOf("-S]", StringComparison.OrdinalIgnoreCase) >= 0
				|| name.StartsWith("[L]", StringComparison.OrdinalIgnoreCase)
				|| name.StartsWith("[Y]", StringComparison.OrdinalIgnoreCase);
		}

		// CRITICAL INVARIANT [WRK-08]: Async Pre-Evaluation of Blocked-Track Options Before Raising Player Alert
		private void UpdateWorkerLoopHoldAndBlockedEscalation(RailTrack curTrack, Signals.Game.Signal signal, bool isRedSignalStop, float dt)
		{
			if (_holdAtNextLoopRequested && !_isHoldingAtLoop && curTrack != null)
			{
				TrainCar rearCar = GetConsistTailCar() ?? _trainCar;
				Bogie rearBogie = GetConsistTailBogie(rearCar);
				RailTrack rearTrack = ((rearBogie != null && rearBogie.track != null) ? rearBogie.track : curTrack);
				if (IsPassingLoopOrYardTrack(curTrack) && IsPassingLoopOrYardTrack(rearTrack))
				{
					_isHoldingAtLoop = true;
					_holdAtNextLoopRequested = false;
					TargetSpeedKmh = 0f;
					TargetSpeedMs = 0f;
					State = ((CurrentSpeedKmh < 0.2f) ? EngineState.Idle : EngineState.Braking);
					if (WorkerManager.Instance != null)
					{
						WorkerManager.Instance.ShowToast(string.Format("Worker {0} holding inside loop '{1}'. Use Comms Radio to Resume.", LocoId, curTrack.name));
					}
				}
			}

			// CRITICAL INVARIANT [WRK-10]: suppress the 30s escalation timeout while already holding for an occupied receiving track
			if (_isWorkerApproachStaging && _isApproachStaging)
			{
				return;
			}
			if (_isEmergencyStop || _isHoldingAtLoop || State == EngineState.TerminusStop || State == EngineState.StationHold || State == EngineState.CoPilotStandby || HasArrivedAtDestination || IsIntentionalReverseActive || _yieldReverseStage != YieldReverseStage.None)
			{
				_workerObstructionHoldTimer = 0f;
				_workerBlockedEvalInProgress = false;
				return;
			}

			if (_workerBlockedAlertCooldown > 0f)
			{
				_workerBlockedAlertCooldown = Mathf.Max(0f, _workerBlockedAlertCooldown - dt);
			}

			bool hasObstacleHold = DistanceToObstacle < 2500f && (_obstacleTrack != null || DistanceToObstacle < 150f);
			bool hasCorridorHold = _isHoldingForCorridor || _isHoldingInMultiTrack;
			bool hasSwitchHold = _switchHoldDistance < 100f;
			float activeSigDist = ((signal == GoverningSignal) ? DistanceToGoverningSignal : DistanceToSignal);
			bool isDestStopSig = signal != null && IsDestinationTerminalSignal(signal, activeSigDist) && DistanceToDestination <= 25f;
			bool hasRedHold = !isDestStopSig && (isRedSignalStop || _stoppedAtRedTimer >= 5f);
			bool hasThroatHold = _isApproachStaging;
			bool isBlockedHold = CurrentSpeedKmh < 0.5f && (hasObstacleHold || hasCorridorHold || hasSwitchHold || hasRedHold || hasThroatHold);

			if (!isBlockedHold)
			{
				if (CurrentSpeedKmh > 2.5f)
				{
					ResetWorkerBlockedAlertState(0f);
				}
				return;
			}

			if (_hasPendingWorkerBlockedAlert || _workerBlockedAlertCooldown > 0f)
			{
				return;
			}

			_workerObstructionHoldTimer += dt;
			if (_workerObstructionHoldTimer < 30f)
			{
				return;
			}

			if (!_workerBlockedEvalInProgress)
			{
				_workerBlockedEvalInProgress = true;
				_workerBlockedEvalStep = 0;
				_precalculatedWorkerBypassPath = null;
				_precalculatedWorkerBypassIsShunting = false;
				_hasPrecalculatedWorkerPassingLoop = FindNearestTrailingPassingLoop(out _precalculatedWorkerLoopSwitch, out _precalculatedWorkerLoopBranch, out _precalculatedWorkerLoopTrack);
				if (hasThroatHold)
				{
					_workerBlockedReason = "Arrival tracks occupied";
				}
				else if (hasCorridorHold)
				{
					_workerBlockedReason = (!string.IsNullOrEmpty(_corridorHoldReason) ? _corridorHoldReason : "Single-track corridor occupied");
				}
				else if (hasObstacleHold)
				{
					_workerBlockedReason = ((_obstacleTrack != null) ? ("Track ahead occupied (" + _obstacleTrack.name + ")") : "Obstacle ahead");
				}
				else if (hasRedHold && signal != null)
				{
					_workerBlockedReason = "Red signal " + SignalRegistry.GetSignalName(signal);
				}
				else
				{
					_workerBlockedReason = "Contended switch / route blocked";
				}
			}

			if (TryStepWorkerBlockedPrecalculation(curTrack, signal))
			{
				_workerBlockedEvalInProgress = false;
				_hasPendingWorkerBlockedAlert = true;
			}
		}

		private bool TryStepWorkerBlockedPrecalculation(RailTrack curTrack, Signals.Game.Signal signal)
		{
			if (curTrack == null || CurrentPath == null || CurrentPath.Tracks == null || CurrentPath.Tracks.Count <= 1 || _trainCar == null)
			{
				return true;
			}
			RailTrack destTrack = CurrentPath.Tracks[CurrentPath.Tracks.Count - 1];
			if (destTrack == null || destTrack == curTrack)
			{
				return true;
			}
			RailTrack excludedTrack = _obstacleTrack;
			if (excludedTrack == null || excludedTrack == curTrack)
			{
				int idx = Mathf.Clamp(CurrentPathTrackIndex, 0, CurrentPath.Tracks.Count - 1);
				for (int i = idx; i < CurrentPath.Tracks.Count - 1 && i < idx + 6; i++)
				{
					RailTrack tA = CurrentPath.Tracks[i];
					RailTrack tB = CurrentPath.Tracks[i + 1];
					Junction junc;
					byte branch;
					if (tA != null && tB != null && SignalRegistry.TryGetSwitchBetweenTracks(tA, tB, out junc, out branch) && junc != null && junc.outBranches != null && junc.outBranches.Count > 1)
					{
						excludedTrack = tB;
						break;
					}
				}
			}
			if (excludedTrack == null || excludedTrack == curTrack || excludedTrack == destTrack)
			{
				return true;
			}
			bool forward = TargetDirection >= 0f;
			if (_trainCar.FrontBogie != null && _trainCar.RearBogie != null && _trainCar.FrontBogie.traveller != null && _trainCar.RearBogie.traveller != null && _trainCar.FrontBogie.track == _trainCar.RearBogie.track)
			{
				forward = _trainCar.FrontBogie.traveller.Span >= _trainCar.RearBogie.traveller.Span;
				if (_ambientLockedReverser < 0f)
				{
					forward = !forward;
				}
			}

			if (_workerBlockedEvalStep == 0)
			{
				PathfinderOptions opts = new PathfinderOptions
				{
					Requester = this,
					RequesterTrainset = _trainCar.trainset,
					PreferSpeedOverDistance = true,
					AvoidOccupiedTracks = true,
					StrictlyAvoidOccupied = true,
					AvoidReservedTracks = true,
					StrictlyAvoidReserved = false,
					PreventPlayerOvertake = false,
					MaxSearchDistance = 5000000f,
					ExcludedTracks = new HashSet<RailTrack> { excludedTrack }
				};
				RailPath candidatePath;
				string key = BuildRerouteKey("WRK_OBS", curTrack, excludedTrack, destTrack, forward);
				if (!TryGetAsyncReroute(key, curTrack, destTrack, forward, opts, out candidatePath))
				{
					_reroutePending = true;
					return false;
				}
				if (IsValidForwardBypassCandidate(curTrack, excludedTrack, candidatePath))
				{
					_precalculatedWorkerBypassPath = candidatePath;
					_precalculatedWorkerBypassIsShunting = false;
					return true;
				}
				_workerBlockedEvalStep = 1;
			}

			if (_workerBlockedEvalStep == 1)
			{
				PathfinderOptions shuntingOpts = new PathfinderOptions
				{
					Requester = this,
					RequesterTrainset = _trainCar.trainset,
					PreferSpeedOverDistance = true,
					AvoidOccupiedTracks = true,
					StrictlyAvoidOccupied = true,
					AvoidReservedTracks = true,
					StrictlyAvoidReserved = false,
					PreventPlayerOvertake = false,
					AllowShuntingDetour = true,
					MaxSearchDistance = 5000000f,
					ExcludedTracks = new HashSet<RailTrack> { excludedTrack }
				};
				RailPath shuntingPath;
				string shuntingKey = BuildRerouteKey("WRK_SHU", curTrack, excludedTrack, destTrack, forward);
				if (!TryGetAsyncReroute(shuntingKey, curTrack, destTrack, forward, shuntingOpts, out shuntingPath))
				{
					_reroutePending = true;
					return false;
				}
				if (IsValidForwardBypassCandidate(curTrack, excludedTrack, shuntingPath))
				{
					_precalculatedWorkerBypassPath = shuntingPath;
					_precalculatedWorkerBypassIsShunting = true;
					_precalculatedWorkerBypassSignal = signal ?? ApproachingSignal;
					_precalculatedWorkerBypassTargetSignal = ((_precalculatedWorkerBypassSignal != null) ? FindNextGoverningMainSignal(_precalculatedWorkerBypassSignal) : null);
				}
				_workerBlockedEvalStep = 2;
			}

			return true;
		}

		private bool IsValidForwardBypassCandidate(RailTrack curTrack, RailTrack excludedTrack, RailPath path)
		{
			if (path == null || !path.IsValid || path.Tracks == null || path.Tracks.Count < 2 || path.Tracks.Contains(excludedTrack))
			{
				return false;
			}
			for (int i = 0; i < path.Tracks.Count - 1; i++)
			{
				RailTrack tA = path.Tracks[i];
				RailTrack tB = path.Tracks[i + 1];
				if (tA == null || tB == null || RailGraph.Instance == null)
				{
					continue;
				}
				RailEdge eA = RailGraph.Instance.GetEdge(tA);
				RailEdge eB = RailGraph.Instance.GetEdge(tB);
				if (eA == null || eB == null)
				{
					continue;
				}
				RailNode node = RailGraph.Instance.GetConnectingNode(eA, eB);
				if (node != null)
				{
					Vector3 inVec = RailGraph.GetIncomingVector(node, eA);
					Vector3 outVec = RailGraph.GetDepartingVector(node, eB);
					if (Vector3.Dot(inVec, outVec) < -0.3f)
					{
						return false;
					}
				}
			}
			return true;
		}

		// =========================================================================
		// Package 5 [WRK-13]: Autonomous Locomotive Run-Around & On-Sight Shunting Reverse Shove
		// =========================================================================

		/// <summary>
		/// Identifies head-end traction units that move together as a contiguous MU lashup during Run-Around.
		/// Includes DE6 Slug (CarTypes.IsSlug) when MU-capable while keeping non-MU towed locomotives (DM3/BE2/S282/Tender) with the wagon cut.
		/// </summary>
		public static bool IsHeadEndTractionUnit(TrainCar car, TrainCar referenceLead = null)
		{
			if (car == null) return false;
			if (referenceLead != null && car == referenceLead) return true;
			if (referenceLead != null && !referenceLead.IsMultipleUnit) return false;
			if (car.IsLoco && car.IsMultipleUnit) return true;
			if (car.carLivery != null && CarTypes.IsSlug(car.carLivery)) return true;
			return false;
		}

		private static void TryDisconnectMUCableAtCoupler(Coupler c)
		{
			if (c == null || c.train == null || c.train.muModule == null) return;
			try
			{
				var cable = c.isFrontCoupler ? c.train.muModule.FrontCable : c.train.muModule.RearCable;
				if (cable != null && cable.IsConnected)
				{
					MethodInfo discMi = cable.GetType().GetMethod("Disconnect", BindingFlags.Instance | BindingFlags.Public);
					if (discMi != null)
					{
						ParameterInfo[] parms = discMi.GetParameters();
						if (parms.Length == 0)
						{
							discMi.Invoke(cable, null);
						}
						else
						{
							object[] args = new object[parms.Length];
							for (int i = 0; i < parms.Length; i++)
							{
								args[i] = parms[i].HasDefaultValue ? parms[i].DefaultValue : (parms[i].ParameterType == typeof(bool) ? (object)false : null);
							}
							discMi.Invoke(cable, args);
						}
					}
				}
			}
			catch { }
		}

		private static void DisconnectCouplerAndHose(Coupler cA, Coupler cB)
		{
			TryDisconnectMUCableAtCoupler(cA);
			TryDisconnectMUCableAtCoupler(cB);
			if (cA != null) cA.IsCockOpen = false;
			if (cB != null) cB.IsCockOpen = false;
			try
			{
				if (cA != null && cA.GetAirHoseConnectedTo() != null)
				{
					cA.DisconnectAirHose(false);
				}
			}
			catch { }
			try
			{
				if (cA != null && cA.IsCoupled())
				{
					cA.Uncouple(false, false, false, false);
				}
				if (cA != null && cA.IsCoupled() && cB != null)
				{
					cB.Uncouple(false, false, false, false);
				}
			}
			catch { }
			if (cA != null) cA.IsCockOpen = false;
			if (cB != null) cB.IsCockOpen = false;
		}

		/// <summary>
		/// Extracts the contiguous head-end MU traction set starting from leadLoco and the remaining wagons.
		/// Returns false if wagons are coupled on BOTH ends of the traction set (mid-train loco) or if zero wagons exist.
		/// </summary>
		public static bool TryExtractHeadEndTractionSet(TrainCar leadLoco, List<TrainCar> outLocoSet, List<TrainCar> outWagons, out Coupler locoUncoupleCoupler, out Coupler firstWagonCoupler, out TrainCar tailWagon, out Coupler tailFreeCoupler)
		{
			outLocoSet.Clear();
			outWagons.Clear();
			locoUncoupleCoupler = null;
			firstWagonCoupler = null;
			tailWagon = null;
			tailFreeCoupler = null;
			if (leadLoco == null || !leadLoco.IsLoco) return false;

			var locoVisited = new HashSet<TrainCar>();
			var queue = new Queue<TrainCar>();
			locoVisited.Add(leadLoco);
			queue.Enqueue(leadLoco);
			outLocoSet.Add(leadLoco);

			var wagonBoundaryLinks = new List<KeyValuePair<Coupler, Coupler>>();

			while (queue.Count > 0)
			{
				var cur = queue.Dequeue();
				for (int end = 0; end < 2; end++)
				{
					Coupler c = (end == 0) ? cur.frontCoupler : cur.rearCoupler;
					if (c == null || !c.IsCoupled()) continue;
					Coupler other = c.GetCoupled();
					if (other == null || other.train == null) continue;
					TrainCar next = other.train;
					if (IsHeadEndTractionUnit(next, leadLoco))
					{
						if (locoVisited.Add(next))
						{
							outLocoSet.Add(next);
							queue.Enqueue(next);
						}
					}
					else
					{
						wagonBoundaryLinks.Add(new KeyValuePair<Coupler, Coupler>(c, other));
					}
				}
			}

			// Must have exactly 1 boundary link between the contiguous head-end traction set and the wagons (mid-train loco = 2 links -> fallback to Reverse Shove)
			if (wagonBoundaryLinks.Count != 1)
			{
				return false;
			}

			locoUncoupleCoupler = wagonBoundaryLinks[0].Key;
			firstWagonCoupler = wagonBoundaryLinks[0].Value;
			TrainCar firstWagon = firstWagonCoupler.train;
			if (firstWagon == null) return false;

			var wagonVisited = new HashSet<TrainCar>();
			TrainCar curCar = firstWagon;
			Coupler incomingCoupler = firstWagonCoupler;
			while (curCar != null && wagonVisited.Add(curCar))
			{
				outWagons.Add(curCar);
				Coupler exitCoupler = (incomingCoupler == curCar.frontCoupler) ? curCar.rearCoupler : curCar.frontCoupler;
				if (exitCoupler == null || !exitCoupler.IsCoupled())
				{
					tailWagon = curCar;
					tailFreeCoupler = exitCoupler;
					break;
				}
				Coupler nextCoupler = exitCoupler.GetCoupled();
				if (nextCoupler == null || nextCoupler.train == null || locoVisited.Contains(nextCoupler.train))
				{
					return false;
				}
				curCar = nextCoupler.train;
				incomingCoupler = nextCoupler;
			}

			return outWagons.Count > 0 && tailWagon != null && tailFreeCoupler != null;
		}

		private bool IsJunctionOnActiveTurnaroundPath(Junction junction)
		{
			if (junction == null) return false;
			RailPath activeSub = null;
			int startIdx = 0;

			if (_runAroundStage != RunAroundStage.None && _runAroundPlan != null)
			{
				switch (_runAroundStage)
				{
					case RunAroundStage.SecureConsist:
					case RunAroundStage.UncoupleLocomotive:
					case RunAroundStage.ConsistRecommission:
					case RunAroundStage.ReadyForDeparture:
						return false;
					case RunAroundStage.AdvancePastThroat:
						if (junction == _runAroundPlan.FrontSwitch) return true;
						activeSub = _runAroundPlan.AdvancePath;
						startIdx = _runAroundSubPathIndex;
						break;
					case RunAroundStage.TraverseLoop:
						if (junction == _runAroundPlan.RearSwitch) return true;
						activeSub = _runAroundPlan.LoopPath;
						startIdx = _runAroundSubPathIndex;
						break;
					case RunAroundStage.SwitchBack:
					case RunAroundStage.CouplingApproach:
						activeSub = _runAroundPlan.SwitchBackPath;
						startIdx = _runAroundSubPathIndex;
						break;
				}
			}
			else if (_reverseShoveStage != ReverseShoveStage.None && _reverseShovePlan != null)
			{
				if (_reverseShoveStage == ReverseShoveStage.HaltingForShove)
					return false;
				if (junction == _reverseShovePlan.TurnaroundSwitch)
					return true;
				activeSub = _reverseShovePlan.ShovePath;
				startIdx = _reverseShovePathIndex;
			}
			else if (_destinationShoveStage != DestinationShoveStage.None && _destinationShovePlan != null)
			{
				if (_destinationShoveStage == DestinationShoveStage.HaltingForShove)
					return false;
				if (junction == _destinationShovePlan.PullPastSwitch || junction == _destinationShovePlan.DestEntrySwitch)
					return true;
				activeSub = _destinationShovePlan.ShovePath;
				startIdx = _destinationShovePathIndex;
			}

			if (activeSub != null && activeSub.Tracks != null && activeSub.Tracks.Count >= 2)
			{
				int leadIdx = startIdx;
				TrainCar leadingCar, trailingCar;
				Bogie leadingBogie, trailingBogie;
				ResolveTurnaroundLeadingAndTrailingCars((_desiredReverser != 0f) ? _desiredReverser : 1f, out leadingCar, out leadingBogie, out trailingCar, out trailingBogie);
				RailTrack leadTrack = (leadingBogie != null && leadingBogie.track != null) ? leadingBogie.track : null;
				if (leadTrack != null)
				{
					int foundLead = activeSub.Tracks.IndexOf(leadTrack, Mathf.Max(0, startIdx));
					if (foundLead < 0) foundLead = activeSub.Tracks.IndexOf(leadTrack);
					if (foundLead >= 0) leadIdx = foundLead;
				}
				int minIdx = Mathf.Max(0, Mathf.Min(startIdx, leadIdx));
				int maxAhead = Mathf.Min(activeSub.Tracks.Count - 1, Mathf.Max(startIdx, leadIdx) + 4);
				for (int i = minIdx; i < maxAhead; i++)
				{
					Junction junc;
					byte br;
					if (SignalRegistry.TryGetSwitchBetweenTracks(activeSub.Tracks[i], activeSub.Tracks[i + 1], out junc, out br) && junc == junction)
						return true;
				}
			}
			return false;
		}

		private void ReleaseYieldableTurnaroundLocks()
		{
			if (SwitchController.Instance == null) return;
			var locked = SwitchController.Instance.GetLockedSwitchesFor(this);
			for (int i = 0; i < locked.Count; i++)
			{
				Junction junc = locked[i];
				if (junc != null && !ShouldProtectSwitchLock(junc))
				{
					SwitchController.Instance.CancelTrainPassing(this, junc);
					SwitchController.Instance.ReleaseSwitch(junc, this);
				}
			}
		}

		public bool InitiateRunAround(RunAroundPlan plan, float initialPullingReverser)
		{
			ClearTurnaroundState();
			if (plan == null || _trainCar == null) return false;

			Coupler locoC, wagonC, tailFree;
			TrainCar tailW;
			if (!TryExtractHeadEndTractionSet(_trainCar, _runAroundLocoSet, _runAroundParkedCars, out locoC, out wagonC, out tailW, out tailFree))
			{
				if (Main.ModEntry != null && Main.ModEntry.Logger != null)
				{
					Main.ModEntry.Logger.Warning(string.Format("[AIEngineer] InitiateRunAround aborted on '{0}': unable to isolate head-end traction set.", LocoId));
				}
				return false;
			}

			ResetStaleTurnaroundSensorHolds();
			_parkedStateLatched = false;
			IsPermanentlyStalled = false;
			HillStage = HillLaunchStage.None;
			IsHillLaunching = false;
			_isRollbackDetected = false;

			_runAroundPlan = plan;
			_runAroundInitialPullingReverser = (initialPullingReverser >= 0f) ? 1f : -1f;
			_runAroundTargetWagon = tailW;
			_runAroundTargetCoupler = tailFree;
			_runAroundStage = RunAroundStage.SecureConsist;
			_runAroundStageTimer = 0f;
			_runAroundBlockedTimer = 0f;
			_runAroundStallTimer = 0f;
			_runAroundLastProgressPos = _trainCar.transform.position;
			_runAroundUncoupled = false;
			_runAroundPassedFrontThroat = false;
			_runAroundPassedRearThroat = false;
			_runAroundSubPathIndex = 0;
			_desiredReverser = _runAroundInitialPullingReverser;
			_commandedReverser = _runAroundInitialPullingReverser;
			_ambientLockedReverser = 0f;
			CurrentPath = plan.DeparturePath ?? CurrentPath;
			if (plan.DeparturePath != null)
			{
				DistanceToDestination = plan.DeparturePath.TotalDistance;
			}
			if (Main.ModEntry != null && Main.ModEntry.Logger != null)
			{
				Main.ModEntry.Logger.Log(string.Format("[AIEngineer] Starting Locomotive Run-Around on '{0}' ({1} traction unit(s) around {2} wagon(s), loop={3:F0}m).",
					LocoId, _runAroundLocoSet.Count, _runAroundParkedCars.Count, plan.LoopPath != null ? plan.LoopPath.TotalDistance : 0f));
			}
			return true;
		}

		// CRITICAL INVARIANT [WRK-16]: Standalone Run-Around Order entry point. Reuses InitiateRunAround verbatim (all 8 stages,
		// [WRK-13] interlocking exemptions, [AIE-03] brake rules); ReadyForDeparture parks the consist instead of departing.
		public bool InitiateStandaloneRunAround(RunAroundPlan plan, float initialPullingReverser)
		{
			if (!InitiateRunAround(plan, initialPullingReverser))
			{
				return false;
			}
			_standaloneRunAround = true;
			return true;
		}

		public void InitiateReverseShove(ReverseShovePlan plan, float initialPullingReverser)
		{
			ClearTurnaroundState();
			if (plan == null || plan.ShovePath == null || _trainCar == null) return;

			ResetStaleTurnaroundSensorHolds();
			_parkedStateLatched = false;
			IsPermanentlyStalled = false;
			HillStage = HillLaunchStage.None;
			IsHillLaunching = false;
			_isRollbackDetected = false;

			_reverseShovePlan = plan;
			_reverseShoveInitialPullingReverser = (initialPullingReverser >= 0f) ? 1f : -1f;
			_reverseShoveStage = ReverseShoveStage.HaltingForShove;
			_reverseShoveTimer = 0f;
			_reverseShoveBlockedTimer = 0f;
			_reverseShoveStallTimer = 0f;
			_reverseShoveLastProgressPos = _trainCar.transform.position;
			_reverseShoveReachedStem = false;
			_reverseShovePathIndex = 0;
			_desiredReverser = -_reverseShoveInitialPullingReverser;
			_commandedReverser = _desiredReverser;
			_ambientLockedReverser = _reverseShoveInitialPullingReverser;
			_isOnSightShuntingMode = true;
			_isSelfBlockedShunting = false;
			CurrentPath = plan.ForwardDeparturePath ?? CurrentPath;
			if (plan.ForwardDeparturePath != null)
			{
				DistanceToDestination = plan.ForwardDeparturePath.TotalDistance;
			}
			if (Main.ModEntry != null && Main.ModEntry.Logger != null)
			{
				Main.ModEntry.Logger.Log(string.Format("[AIEngineer] Starting On-Sight Shunting Reverse Shove on '{0}' (dist={1:F0}m, endsInRunAround={2}).",
					LocoId, plan.ShoveDistance, plan.EndsInRunAround));
			}
		}

		public bool AbortTurnaroundForCancel()
		{
			bool hadUncoupledParkedCut = (_runAroundStage != RunAroundStage.None && _runAroundUncoupled && _runAroundParkedCars.Count > 0);
			if (hadUncoupledParkedCut)
			{
				// CRITICAL INVARIANT [WRK-14]: the already-separated cut carries exactly ONE handbrake — front wagon (index [0]).
				if (_runAroundParkedCars.Count > 0)
				{
					var c = _runAroundParkedCars[0];
					if (c != null && c.brakeSystem != null)
					{
						c.brakeSystem.SetHandbrakePosition(1f, true);
					}
				}
			}
			else if (_runAroundStage == RunAroundStage.SecureConsist || _runAroundStage == RunAroundStage.UncoupleLocomotive)
			{
				// Still coupled: release wagon handbrakes so CancelTask's lead-loco handbrake doesn't leave all wagons silently handbraked
				for (int i = 0; i < _runAroundParkedCars.Count; i++)
				{
					var c = _runAroundParkedCars[i];
					if (c != null && c.brakeSystem != null)
					{
						c.brakeSystem.SetHandbrakePosition(0f, true);
					}
				}
			}
			ClearTurnaroundState();
			ClearDestinationShoveState();
			if (SwitchController.Instance != null)
			{
				SwitchController.Instance.ReleaseAllLocksFor(this);
			}
			return hadUncoupledParkedCut;
		}

		private void ClearTurnaroundState()
		{
			_runAroundStage = RunAroundStage.None;
			_runAroundPlan = null;
			_runAroundStageTimer = 0f;
			_runAroundBlockedTimer = 0f;
			_runAroundStallTimer = 0f;
			_runAroundLocoSet.Clear();
			_runAroundParkedCars.Clear();
			_runAroundTargetWagon = null;
			_runAroundTargetCoupler = null;
			_runAroundUncoupled = false;
			_runAroundPassedFrontThroat = false;
			_runAroundPassedRearThroat = false;
			_runAroundRecommissionTimer = 0f;
			_runAroundSubPathIndex = 0;
			_standaloneRunAround = false;
			_runAroundAbortCheckingForward = false;
			_runAroundAbortPullRev = 1f;

			_reverseShoveStage = ReverseShoveStage.None;
			_reverseShovePlan = null;
			_reverseShoveTimer = 0f;
			_reverseShoveBlockedTimer = 0f;
			_reverseShoveStallTimer = 0f;
			_reverseShoveReachedStem = false;
			_reverseShovePathIndex = 0;
			_turnaroundSwitchCooldowns.Clear();
		}

		private void ClearDestinationShoveState()
		{
			_destinationShoveStage = DestinationShoveStage.None;
			_destinationShovePlan = null;
			_destinationShoveTimer = 0f;
			_destinationShoveBlockedTimer = 0f;
			_destinationShoveStallTimer = 0f;
			_destinationShovePathIndex = 0;
			_turnaroundSwitchCooldowns.Clear();
		}

		public void SetDestinationReverseShovePlan(DestinationReverseShovePlan plan)
		{
			ClearDestinationShoveState();
			_destinationShovePlan = plan;
		}

		private void ResetStaleTurnaroundSensorHolds()
		{
			DistanceToObstacle = float.PositiveInfinity;
			DistanceToSignal = float.PositiveInfinity;
			DistanceToGoverningSignal = float.PositiveInfinity;
			ApproachingSignal = null;
			GoverningSignal = null;
			_obstacleTrack = null;
			if (_upcomingSignals != null) _upcomingSignals.Clear();
			if (_upcomingSignalBlocks != null) _upcomingSignalBlocks.Clear();
			if (_upcomingTracks != null) _upcomingTracks.Clear();
			_switchHoldDistance = float.PositiveInfinity;
			_corridorHoldDistance = float.PositiveInfinity;
			_isHoldingForCorridor = false;
			_isHoldingInMultiTrack = false;
			_corridorHoldReason = null;
			ClearYieldReversePlanState();
			_hasPendingDivergingSwitchHold = false;
			_pendingDivergingSwitchDistance = float.PositiveInfinity;
			_stoppedAtRedTimer = 0f;
			_obstacleWaitTimer = 0f;
			_stoppedSwitchAlignCooldown = 0f;
			_playerYieldWaitTimer = 0f;
			StationaryTimer = 0f;
			ClearShuntingState();
			_heavySensorUpdateCooldown = 0f;
			_pathUpdateCooldown = 0f;
			_speedProfileUpdateCooldown = 0f;
		}

		// CRITICAL INVARIANT [WRK-09, WRK-13]: Never suppress manual destination arrival detection during CoPilotStandby
		private void CheckCoPilotTurnaroundDestinationArrival()
		{
			if (!IsTerminusDestination || HasArrivedAtDestination || (_runAroundUncoupled && !IsLocoSetCoupledToTargetWagon())) return;
			if (CurrentSpeedKmh >= 0.5f || StationaryTimer < 2.0f) return;
			if (CurrentPath == null || CurrentPath.Tracks == null || CurrentPath.Tracks.Count == 0) return;

			RailTrack destTrack = (_destinationShovePlan != null && _destinationShovePlan.DestTrack != null)
				? _destinationShovePlan.DestTrack
				: CurrentPath.Tracks[CurrentPath.Tracks.Count - 1];
			if (_destinationShovePlan != null && _destinationShovePlan.DestTrack != null)
			{
				if (!IsDestinationShoveConsistParkedCleanly(_destinationShovePlan.DestTrack, _destinationShovePlan.DestEntrySwitch))
					return;
				ClearTurnaroundState();
				ClearDestinationShoveState();
				HasArrivedAtDestination = true;
				EnterTerminusStop();
				return;
			}
			RailTrack leadTrack = CurrentTrack;
			if (destTrack == null || leadTrack == null) return;
			bool leadOnDest = (leadTrack == destTrack || (!string.IsNullOrEmpty(DestinationTrackName) && leadTrack.name == DestinationTrackName));
			if (!leadOnDest) return;

			TrainCar tailCar = GetConsistTailCar();
			Bogie tailBogie = GetConsistTailBogie(tailCar);
			RailTrack tailTrack = (tailBogie != null) ? tailBogie.track : leadTrack;
			if (tailTrack != destTrack) return;

			ClearTurnaroundState();
			HasArrivedAtDestination = true;
			EnterTerminusStop();
		}

		private RailPath ResolveTurnaroundDeparturePath(RailPath departPath, out int startPathIdx)
		{
			startPathIdx = 0;
			RailTrack curTrk = CurrentTrack;
			if (departPath == null || departPath.Tracks == null || departPath.Tracks.Count == 0 || curTrk == null)
			{
				return departPath;
			}
			int idx = departPath.Tracks.IndexOf(curTrk);
			if (idx >= 0)
			{
				startPathIdx = idx;
				return departPath;
			}
			if (RailGraph.Instance != null && departPath.Tracks.Count >= 2)
			{
				RailEdge curEdge = RailGraph.Instance.GetEdge(curTrk);
				RailEdge firstEdge = RailGraph.Instance.GetEdge(departPath.Tracks[0]);
				RailEdge secondEdge = RailGraph.Instance.GetEdge(departPath.Tracks[1]);
				if (curEdge != null && firstEdge != null && secondEdge != null)
				{
					RailNode curToFirst = RailGraph.Instance.GetConnectingNode(curEdge, firstEdge);
					RailNode firstToSecond = RailGraph.Instance.GetConnectingNode(firstEdge, secondEdge);
					// Only prepend curTrk when it connects to the REAR end of departPath[0] (never creating a hairpin U-turn through firstToSecond!)
					if (curToFirst != null && curToFirst != firstToSecond)
					{
						var prepended = new List<RailTrack>(departPath.Tracks.Count + 1);
						prepended.Add(curTrk);
						prepended.AddRange(departPath.Tracks);
						var rebuilt = new Pathfinder(RailGraph.Instance).BuildPathFromTracks(prepended);
						if (rebuilt != null && rebuilt.IsValid && rebuilt.Edges != null && rebuilt.Nodes != null && rebuilt.Nodes.Count == rebuilt.Edges.Count + 1)
						{
							startPathIdx = 0;
							return rebuilt;
						}
					}
				}
			}
			return departPath;
		}

		/// <summary>
		/// Resolves the physical leading car/bogie and physical trailing car/bogie for the current movement direction
		/// (supports single locos, multi-loco MU lashups, standard reverse shoves, and mid-train loco shoves).
		/// </summary>
		private void ResolveTurnaroundLeadingAndTrailingCars(
			float travelReverser,
			out TrainCar leadingCar,
			out Bogie leadingBogie,
			out TrainCar trailingCar,
			out Bogie trailingBogie)
		{
			leadingCar = _trainCar;
			trailingCar = _trainCar;
			leadingBogie = null;
			trailingBogie = null;
			if (_trainCar == null) return;

			Vector3 travelDir = _trainCar.transform.forward * ((travelReverser >= 0f) ? 1f : -1f);
			List<TrainCar> cars = (_trainCar.trainset != null && _trainCar.trainset.cars != null && _trainCar.trainset.cars.Count > 0)
				? _trainCar.trainset.cars
				: null;

			if (cars == null || cars.Count <= 1)
			{
				leadingBogie = GetDirectionalBogie(_trainCar, null, travelDir, true);
				trailingBogie = GetDirectionalBogie(_trainCar, null, travelDir, false);
				return;
			}

			int leadIdx = cars.IndexOf(_trainCar);
			bool increasingIndexIsForward = true;
			if (leadIdx >= 0)
			{
				if (leadIdx + 1 < cars.Count && cars[leadIdx + 1] != null)
				{
					increasingIndexIsForward = Vector3.Dot(cars[leadIdx + 1].transform.position - _trainCar.transform.position, travelDir) >= 0f;
				}
				else if (leadIdx - 1 >= 0 && cars[leadIdx - 1] != null)
				{
					increasingIndexIsForward = Vector3.Dot(cars[leadIdx - 1].transform.position - _trainCar.transform.position, travelDir) < 0f;
				}
			}

			TrainCar leadNeighbor;
			TrainCar trailNeighbor;
			if (increasingIndexIsForward)
			{
				leadingCar = cars[cars.Count - 1] ?? _trainCar;
				leadNeighbor = (cars.Count >= 2) ? cars[cars.Count - 2] : null;
				trailingCar = cars[0] ?? _trainCar;
				trailNeighbor = (cars.Count >= 2) ? cars[1] : null;
			}
			else
			{
				leadingCar = cars[0] ?? _trainCar;
				leadNeighbor = (cars.Count >= 2) ? cars[1] : null;
				trailingCar = cars[cars.Count - 1] ?? _trainCar;
				trailNeighbor = (cars.Count >= 2) ? cars[cars.Count - 2] : null;
			}

			leadingBogie = GetDirectionalBogie(leadingCar, leadNeighbor, travelDir, true);
			trailingBogie = GetDirectionalBogie(trailingCar, trailNeighbor, travelDir, false);
		}

		private static Bogie GetDirectionalBogie(TrainCar car, TrainCar interiorNeighbor, Vector3 fallbackTravelDir, bool wantLeading)
		{
			if (car == null) return null;
			if (car.FrontBogie != null && car.RearBogie != null)
			{
				if (interiorNeighbor != null && interiorNeighbor != car)
				{
					float dFront = Vector3.Distance(car.FrontBogie.transform.position, interiorNeighbor.transform.position);
					float dRear = Vector3.Distance(car.RearBogie.transform.position, interiorNeighbor.transform.position);
					return (dFront >= dRear) ? car.FrontBogie : car.RearBogie;
				}
				float dotFront = Vector3.Dot(fallbackTravelDir, car.FrontBogie.transform.position - car.transform.position);
				float dotRear = Vector3.Dot(fallbackTravelDir, car.RearBogie.transform.position - car.transform.position);
				return wantLeading
					? ((dotFront >= dotRear) ? car.FrontBogie : car.RearBogie)
					: ((dotFront <= dotRear) ? car.FrontBogie : car.RearBogie);
			}
			return wantLeading ? (car.FrontBogie ?? car.RearBogie) : (car.RearBogie ?? car.FrontBogie);
		}

		private static RailTrack FindTrackBeforeJunctionInPath(RailPath path, Junction junc, RailTrack fallback)
		{
			if (path != null && path.Tracks != null && junc != null)
			{
				for (int i = 0; i < path.Tracks.Count - 1; i++)
				{
					Junction j;
					byte br;
					if (SignalRegistry.TryGetSwitchBetweenTracks(path.Tracks[i], path.Tracks[i + 1], out j, out br) && j == junc)
					{
						return path.Tracks[i];
					}
				}
			}
			return fallback;
		}

		private bool IsAnyLocoSetCarPastJunctionInPath(RailPath path, Junction junc, RailTrack fallbackTrack)
		{
			if (path != null && path.Tracks != null && junc != null)
			{
				for (int i = 0; i < path.Tracks.Count - 1; i++)
				{
					Junction j;
					byte br;
					if (SignalRegistry.TryGetSwitchBetweenTracks(path.Tracks[i], path.Tracks[i + 1], out j, out br) && j == junc)
					{
						for (int k = i + 1; k < path.Tracks.Count; k++)
						{
							if (IsAnyLocoSetCarOnTrack(path.Tracks[k])) return true;
						}
						return false;
					}
				}
			}
			return IsAnyLocoSetCarOnTrack(fallbackTrack);
		}

		private void ReleaseLocoSetHandbrakes()
		{
			for (int i = 0; i < _runAroundLocoSet.Count; i++)
			{
				var c = _runAroundLocoSet[i];
				if (c == null) continue;
				if (c.brakeSystem != null) c.brakeSystem.SetHandbrakePosition(0f, true);
				var ctrl = (c.SimController != null) ? c.SimController.controlsOverrider : c.GetComponent<BaseControlsOverrider>();
				if (ctrl != null && ctrl.Handbrake != null) ctrl.Handbrake.Set(0f);
			}
		}

		private bool IsLocoSetCoupledToTargetWagon()
		{
			if (_trainCar == null || _runAroundTargetCoupler == null || !_runAroundTargetCoupler.IsCoupled()) return false;
			Coupler coupled = _runAroundTargetCoupler.GetCoupled();
			if (coupled == null || coupled.train == null) return false;
			return _runAroundLocoSet.Contains(coupled.train);
		}

		private bool IsAnyLocoSetCarOnTrack(RailTrack targetTrack)
		{
			if (targetTrack == null) return false;
			for (int i = 0; i < _runAroundLocoSet.Count; i++)
			{
				var c = _runAroundLocoSet[i];
				if (c == null) continue;
				if (c.FrontBogie != null && c.FrontBogie.track == targetTrack) return true;
				if (c.RearBogie != null && c.RearBogie.track == targetTrack) return true;
			}
			return false;
		}

		private bool IsAnyLocoSetCarNearPosition(Vector3 targetPos, float maxDist)
		{
			for (int i = 0; i < _runAroundLocoSet.Count; i++)
			{
				var c = _runAroundLocoSet[i];
				if (c == null) continue;
				if (Vector3.Distance(c.transform.position, targetPos) <= maxDist) return true;
				if (c.frontCoupler != null && Vector3.Distance(c.frontCoupler.transform.position, targetPos) <= maxDist) return true;
				if (c.rearCoupler != null && Vector3.Distance(c.rearCoupler.transform.position, targetPos) <= maxDist) return true;
			}
			return false;
		}

		private bool IsCarInParkedRunAroundCut(TrainCar car)
		{
			if (car == null || _runAroundParkedCars.Count == 0) return false;
			if (_runAroundParkedCars.Contains(car)) return true;
			Trainset parkedTs = RunAroundParkedTrainset;
			return parkedTs != null && car.trainset == parkedTs;
		}

		private float ComputeTangentReverserForEdge(RailEdge e, RailNode fromN, RailNode toN)
		{
			if (_trainCar == null || e == null || fromN == null || toN == null)
				return (_desiredReverser != 0f) ? _desiredReverser : 1f;

			if (e.Track != null && e.Track.curve != null && e.Track.curve.length > 0.1f)
			{
				double span = e.Track.curve.length * 0.5;
				if (_trainCar.FrontBogie != null && _trainCar.FrontBogie.track == e.Track && _trainCar.FrontBogie.traveller != null)
				{
					span = _trainCar.FrontBogie.traveller.Span;
				}
				else if (_trainCar.RearBogie != null && _trainCar.RearBogie.track == e.Track && _trainCar.RearBogie.traveller != null)
				{
					span = _trainCar.RearBogie.traveller.Span;
				}
				float t = Mathf.Clamp01((float)(span / (double)e.Track.curve.length));
				float dirSign = (fromN == e.FromNode) ? 1f : -1f;
				Vector3 tangent = e.Track.curve.GetTangentAt(t) * dirSign;
				if (tangent.sqrMagnitude > 0.001f)
				{
					return Vector3.Dot(_trainCar.transform.forward, tangent) >= 0f ? 1f : -1f;
				}
			}

			Vector3 edgeDir = (toN.Position - fromN.Position).normalized;
			if (edgeDir.sqrMagnitude > 0.001f)
			{
				return Vector3.Dot(_trainCar.transform.forward, edgeDir) >= 0f ? 1f : -1f;
			}
			return (_desiredReverser != 0f) ? _desiredReverser : 1f;
		}

		private float ComputeReverserAlongSubPath(RailPath subPath, ref int subIdx)
		{
			if (_trainCar == null || subPath == null || subPath.Tracks == null || subPath.Tracks.Count == 0)
				return (_desiredReverser != 0f) ? _desiredReverser : 1f;

			RailTrack curTrack = CurrentTrack;
			if (curTrack != null)
			{
				int found = subPath.Tracks.IndexOf(curTrack, Mathf.Max(0, subIdx - 1));
				if (found < 0) found = subPath.Tracks.IndexOf(curTrack);
				if (found >= 0) subIdx = found;
			}
			subIdx = Mathf.Clamp(subIdx, 0, subPath.Tracks.Count - 1);

			if (subPath.Edges != null && subIdx < subPath.Edges.Count && subPath.Nodes != null && subIdx + 1 < subPath.Nodes.Count)
			{
				return ComputeTangentReverserForEdge(subPath.Edges[subIdx], subPath.Nodes[subIdx], subPath.Nodes[subIdx + 1]);
			}
			return (_desiredReverser != 0f) ? _desiredReverser : 1f;
		}

		private float ComputeCouplingApproachReverser(Vector3 targetPos, float couplerDist)
		{
			if (_trainCar == null) return (_desiredReverser != 0f) ? _desiredReverser : 1f;

			// On curved Yard Tracks beyond 12m, align using local spline tangent toward target wagon span (prevents 180-deg chord flip)
			if (couplerDist > 12f && _runAroundPlan != null && _runAroundPlan.ConsistRearTrack != null)
			{
				RailTrack rearTrk = _runAroundPlan.ConsistRearTrack;
				Bogie locoBogie = (_trainCar.FrontBogie != null && _trainCar.FrontBogie.track == rearTrk)
					? _trainCar.FrontBogie
					: ((_trainCar.RearBogie != null && _trainCar.RearBogie.track == rearTrk) ? _trainCar.RearBogie : null);
				if (locoBogie != null && locoBogie.traveller != null && rearTrk.curve != null && rearTrk.curve.length > 0.1f && _runAroundTargetWagon != null)
				{
					Bogie targetBogie = (_runAroundTargetCoupler == _runAroundTargetWagon.frontCoupler)
						? (_runAroundTargetWagon.FrontBogie ?? _runAroundTargetWagon.RearBogie)
						: (_runAroundTargetWagon.RearBogie ?? _runAroundTargetWagon.FrontBogie);
					if (targetBogie != null && targetBogie.track == rearTrk && targetBogie.traveller != null)
					{
						float t = Mathf.Clamp01((float)(locoBogie.traveller.Span / (double)rearTrk.curve.length));
						float dirSign = (targetBogie.traveller.Span >= locoBogie.traveller.Span) ? 1f : -1f;
						Vector3 tangent = rearTrk.curve.GetTangentAt(t) * dirSign;
						if (tangent.sqrMagnitude > 0.001f)
						{
							return Vector3.Dot(_trainCar.transform.forward, tangent) >= 0f ? 1f : -1f;
						}
					}
				}
				else if (_runAroundPlan.SwitchBackPath != null)
				{
					return ComputeReverserAlongSubPath(_runAroundPlan.SwitchBackPath, ref _runAroundSubPathIndex);
				}
			}

			return (Vector3.Dot(_trainCar.transform.forward, (targetPos - _trainCar.transform.position).normalized) >= 0f) ? 1f : -1f;
		}

		private float GetDistanceToSubPathEndAhead(RailPath subPath, int subIdx, float travelReverser, out bool endsInDeadEnd)
		{
			endsInDeadEnd = false;
			if (_trainCar == null || subPath == null || subPath.Tracks == null || subPath.Nodes == null || subPath.Tracks.Count == 0)
				return float.PositiveInfinity;

			TrainCar leadingCar, trailingCar;
			Bogie leadingBogie, trailingBogie;
			ResolveTurnaroundLeadingAndTrailingCars(travelReverser, out leadingCar, out leadingBogie, out trailingCar, out trailingBogie);
			RailTrack leadTrack = (leadingBogie != null && leadingBogie.track != null) ? leadingBogie.track : CurrentTrack;

			int leadSubIdx = subIdx;
			if (leadTrack != null)
			{
				int found = subPath.Tracks.IndexOf(leadTrack, Mathf.Max(0, subIdx));
				if (found < 0) found = subPath.Tracks.IndexOf(leadTrack);
				if (found >= 0) leadSubIdx = found;
				else return 0f; // Leading car has already passed end of sub-path
			}
			leadSubIdx = Mathf.Clamp(leadSubIdx, 0, subPath.Tracks.Count - 1);

			RailNode endNode = subPath.Nodes[subPath.Nodes.Count - 1];
			endsInDeadEnd = (endNode != null && endNode.IsDeadEnd);

			float dist = 0f;
			RailTrack curTrk = subPath.Tracks[leadSubIdx];
			if (curTrk != null && curTrk.curve != null && leadSubIdx + 1 < subPath.Nodes.Count)
			{
				RailEdge e = subPath.Edges[leadSubIdx];
				RailNode toN = subPath.Nodes[leadSubIdx + 1];
				bool towardTo = (e != null && toN == e.ToNode);
				double span = (leadingBogie != null && leadingBogie.track == curTrk && leadingBogie.traveller != null)
					? leadingBogie.traveller.Span
					: (curTrk.curve.length * 0.5);
				dist = towardTo ? Mathf.Max(0f, curTrk.curve.length - (float)span) : Mathf.Max(0f, (float)span);
			}

			for (int i = leadSubIdx + 1; i < subPath.Tracks.Count; i++)
			{
				if (subPath.Edges != null && i < subPath.Edges.Count && subPath.Edges[i] != null)
					dist += subPath.Edges[i].Length;
			}
			return dist;
		}

		private float GetDistanceToDeadEndAhead(RailPath subPath, int subIdx, float travelReverser)
		{
			bool endsInDeadEnd;
			float dist = GetDistanceToSubPathEndAhead(subPath, subIdx, travelReverser, out endsInDeadEnd);
			return endsInDeadEnd ? dist : float.PositiveInfinity;
		}

		private void AlignUpcomingTurnaroundSwitches(RailPath subPath, int subIdx, float travelReverser, float dt, out bool switchDenied, out float nearestUnalignedDist)
		{
			switchDenied = false;
			nearestUnalignedDist = float.PositiveInfinity;
			if (subPath == null || subPath.Tracks == null || subPath.Tracks.Count < 2 || _trainCar == null || SwitchController.Instance == null)
				return;

			TrainCar leadingCar, trailingCar;
			Bogie leadingBogie, trailingBogie;
			ResolveTurnaroundLeadingAndTrailingCars(travelReverser, out leadingCar, out leadingBogie, out trailingCar, out trailingBogie);
			Vector3 leadingRefPos = (leadingBogie != null) ? leadingBogie.transform.position : leadingCar.transform.position;

			int leadSubIdx = subIdx;
			RailTrack leadTrack = (leadingBogie != null && leadingBogie.track != null) ? leadingBogie.track : null;
			if (leadTrack != null)
			{
				int foundLead = subPath.Tracks.IndexOf(leadTrack, Mathf.Max(0, subIdx));
				if (foundLead < 0) foundLead = subPath.Tracks.IndexOf(leadTrack);
				if (foundLead >= 0)
				{
					leadSubIdx = foundLead;
				}
				else
				{
					// Leading car left subPath: treat as denied/stop rather than scanning behind the consist
					switchDenied = true;
					nearestUnalignedDist = 0f;
					return;
				}
			}

			float now = Time.time;
			int maxIdx = Mathf.Min(subPath.Tracks.Count - 1, leadSubIdx + 4);
			for (int i = Mathf.Max(0, leadSubIdx); i < maxIdx; i++)
			{
				Junction junc;
				byte reqBr;
				if (!SignalRegistry.TryGetSwitchBetweenTracks(subPath.Tracks[i], subPath.Tracks[i + 1], out junc, out reqBr) || junc == null)
					continue;

				float dist = Vector3.Distance(leadingRefPos, junc.position);
				if (dist > 250f) continue;

				// Never re-lock switches while a blocked alert is pending (preserve player switch agency)
				if (_hasPendingWorkerBlockedAlert)
				{
					if (junc.selectedBranch != reqBr)
					{
						switchDenied = true;
						nearestUnalignedDist = Mathf.Min(nearestUnalignedDist, Mathf.Max(0f, dist - 35f));
					}
					continue;
				}

				if (junc.selectedBranch == reqBr)
				{
					bool locked = SwitchController.Instance.TryLockSwitch(junc, this, 45f);
					if (!locked)
					{
						switchDenied = true;
						nearestUnalignedDist = Mathf.Min(nearestUnalignedDist, Mathf.Max(0f, dist - 35f));
					}
					else if (dist < 45f && trailingBogie != null)
					{
						// CRITICAL INVARIANT [AIE-04, JNC-01, WRK-13]: Monitor physical trailing bogie with 20m turnaround margin
						// (strictly > 7m blade zone, prevents 45-60m monitor lock trap on 22m turnaround stops).
						SwitchController.Instance.RegisterTrainPassing(this, junc, trailingBogie, subPath.Tracks[i + 1], 45f, 20f);
					}
					continue;
				}

				float cooldownUntil;
				if (_turnaroundSwitchCooldowns.TryGetValue(junc, out cooldownUntil) && now < cooldownUntil)
				{
					switchDenied = true;
					nearestUnalignedDist = Mathf.Min(nearestUnalignedDist, Mathf.Max(0f, dist - 35f));
					continue;
				}

				if (SwitchController.Instance.RequestSwitchAlignment(junc, reqBr, this, true)
					&& SwitchController.Instance.TryLockSwitch(junc, this, 45f))
				{
					if (dist < 45f && trailingBogie != null)
					{
						SwitchController.Instance.RegisterTrainPassing(this, junc, trailingBogie, subPath.Tracks[i + 1], 45f, 20f);
					}
				}
				else
				{
					_turnaroundSwitchCooldowns[junc] = now + 1.0f;
					switchDenied = true;
					nearestUnalignedDist = Mathf.Min(nearestUnalignedDist, Mathf.Max(0f, dist - 35f));
				}
			}
		}

		private bool ScanTurnaroundObstacle(RailPath subPath, int subIdx, float travelReverser, bool ignoreParkedRunAroundCut, out float obstacleDist)
		{
			obstacleDist = float.PositiveInfinity;
			if (_trainCar == null || subPath == null || subPath.Tracks == null || subPath.Tracks.Count == 0)
				return false;

			TrainCar leadingCar, trailingCar;
			Bogie leadingBogie, trailingBogie;
			ResolveTurnaroundLeadingAndTrailingCars(travelReverser, out leadingCar, out leadingBogie, out trailingCar, out trailingBogie);
			if (leadingCar == null || leadingBogie == null || leadingBogie.track == null)
				return false;

			int probeIdx = subPath.Tracks.IndexOf(leadingBogie.track, Mathf.Max(0, subIdx));
			if (probeIdx < 0) probeIdx = subPath.Tracks.IndexOf(leadingBogie.track);

			var upcoming = new List<RailTrack>();
			Vector3 probeDir = _trainCar.transform.forward * ((travelReverser >= 0f) ? 1f : -1f);
			if (probeIdx >= 0)
			{
				for (int i = probeIdx; i < subPath.Tracks.Count && upcoming.Count < 8; i++)
				{
					upcoming.Add(subPath.Tracks[i]);
				}
				if (subPath.Edges != null && probeIdx < subPath.Edges.Count && subPath.Nodes != null && probeIdx + 1 < subPath.Nodes.Count)
				{
					RailEdge pe = subPath.Edges[probeIdx];
					if (pe != null && pe.Track != null && pe.Track.curve != null && pe.Track.curve.length > 0.1f && leadingBogie.traveller != null)
					{
						float t = Mathf.Clamp01((float)(leadingBogie.traveller.Span / (double)pe.Track.curve.length));
						float dirSign = (subPath.Nodes[probeIdx] == pe.FromNode) ? 1f : -1f;
						Vector3 tan = pe.Track.curve.GetTangentAt(t) * dirSign;
						if (tan.sqrMagnitude > 0.001f) probeDir = tan.normalized;
					}
					else
					{
						Vector3 d = (subPath.Nodes[probeIdx + 1].Position - subPath.Nodes[probeIdx].Position).normalized;
						if (d.sqrMagnitude > 0.001f) probeDir = d;
					}
				}
			}
			else
			{
				// Leading car left subPath: still scan its current live track so shoved cars are never blind
				upcoming.Add(leadingBogie.track);
			}

			double span = (leadingBogie.traveller != null) ? leadingBogie.traveller.Span : 0.0;
			float scanDir = 1f;
			if (leadingBogie.track.curve != null && leadingBogie.track.curve.length > 0.1f)
			{
				float tBogie = Mathf.Clamp01((float)(span / (double)leadingBogie.track.curve.length));
				Vector3 trackTan = leadingBogie.track.curve.GetTangentAt(tBogie);
				if (trackTan.sqrMagnitude > 0.001f)
				{
					scanDir = (Vector3.Dot(probeDir, trackTan) >= 0f) ? 1f : -1f;
				}
			}
			Trainset myTrainset = (leadingCar.trainset != null) ? leadingCar.trainset : ((_trainCar != null) ? _trainCar.trainset : null);
			float dist;
			RailTrack obsTrack;
			TrainCar obsCar;
			Vector3 obsDir;
			if (SignalRegistry.TryFindUpcomingObstacle(
				leadingBogie.track,
				span,
				scanDir,
				upcoming,
				myTrainset,
				out dist,
				leadingCar,
				out obsTrack,
				out obsCar,
				out obsDir))
			{
				if (dist > 150f)
				{
					return false;
				}
				if (ignoreParkedRunAroundCut && obsCar != null && IsCarInParkedRunAroundCut(obsCar))
				{
					return false;
				}
				obstacleDist = dist;
				return true;
			}
			return false;
		}

		private float ComputeTurnaroundRampSpeed(float stopMarginMeters, float maxSpeedKmh)
		{
			if (float.IsInfinity(stopMarginMeters)) return maxSpeedKmh;
			if (stopMarginMeters <= 1.0f) return 0f;
			float curveSpd = Mathf.Sqrt(2f * 0.30f * stopMarginMeters) * 3.6f;
			return Mathf.Clamp(curveSpd, 2.5f, maxSpeedKmh);
		}

		private bool UpdateTurnaroundStallCheck(float dt, bool attemptingMotion, ref float stallTimer, ref Vector3 lastProgressPos)
		{
			if (_trainCar == null || !attemptingMotion)
			{
				stallTimer = 0f;
				if (_trainCar != null) lastProgressPos = _trainCar.transform.position;
				return false;
			}
			if (CurrentSpeedKmh >= 0.8f || Vector3.Distance(_trainCar.transform.position, lastProgressPos) >= 1.0f)
			{
				stallTimer = 0f;
				lastProgressPos = _trainCar.transform.position;
				return false;
			}
			stallTimer += dt;
			return stallTimer >= 6.0f;
		}

		private void ApplyTurnaroundDriveControl(float desiredReverser, float targetSpeedKmh, float dt, bool allowGradeBoost)
		{
			_desiredReverser = (desiredReverser >= 0f) ? 1f : -1f;
			_commandedReverser = _desiredReverser;
			TargetSpeedKmh = Mathf.Max(0f, targetSpeedKmh);
			TargetSpeedMs = SpeedProfileGenerator.KmHToMs(TargetSpeedKmh);
			_commandedDynamicBrake = 0f;

			// Dead engine or overheat ([AIE-24]): hold brakes immediately
			if (!IsEngineRunning() || _isOverheated)
			{
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_commandedTrainBrake = 1f;
				_commandedIndependentBrake = (CurrentSpeedKmh < 0.2f) ? 1f : 0f;
				State = (CurrentSpeedKmh < 0.2f) ? EngineState.Idle : EngineState.Braking;
				return;
			}

			// Wait for cab reverser to match commanded direction while stopped
			if (Mathf.Abs(_currentReverser - _commandedReverser) > 0.1f)
			{
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_commandedTrainBrake = 1f;
				_commandedIndependentBrake = (CurrentSpeedKmh < 0.2f) ? 1f : 0f;
				State = EngineState.Idle;
				return;
			}

			if (targetSpeedKmh <= 0.1f)
			{
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_commandedTrainBrake = 1f;
				_commandedIndependentBrake = (CurrentSpeedKmh < 0.2f) ? 1f : 0f; // [AIE-03]
				State = (CurrentSpeedKmh < 0.2f) ? EngineState.Idle : EngineState.Braking;
				return;
			}

			// CRITICAL INVARIANT [WRK-13]: Always use SIGNED directional speed along desiredReverser so rollback increases speedErr
			float signedSpeedMs = (_trainCar != null ? _trainCar.GetForwardSpeed() : 0f) * _desiredReverser;
			float signedSpeedKmh = signedSpeedMs * 3.6f;

			// Check overspeed BEFORE DM3 shift early return so shifting never suppresses downhill service braking ([AIE-21])
			float speedErr = targetSpeedKmh - signedSpeedKmh;
			if (speedErr < -1.0f)
			{
				State = EngineState.Braking;
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				// CRITICAL INVARIANT [AIE-25]: a small overspeed gets a small, slewed brake. The pipe may never step
				// 0 -> 0.40 in one frame (ExecuteControlOutputs applies at 3.5/s and releases at only 0.45/s, while
				// the throttle builds at 0.08/s). A real overspeed still reaches a full application in well under a
				// second, so [WRK-13]'s <= 15 km/h shunting cap / coupling <= 5 km/h behaviour is unchanged.
				float rawBrk = Mathf.Clamp01((-speedErr - 1f) * 0.10f + 0.12f);
				float brkSlew = Mathf.Max(0.35f, (-speedErr) * 0.60f);
				_commandedTrainBrake = Mathf.MoveTowards(_commandedTrainBrake, rawBrk * Mathf.Clamp(_wspBrakeAuthority, 0.55f, 1.0f), brkSlew * dt); // [AIE-02]
				_commandedIndependentBrake = 0f; // [AIE-03]
				return;
			}

			// DM3 mechanical transmission shift protection ([AIE-21]: cut throttle only, hold brake)
			if (_dm3Controller != null && _dm3Controller.IsDM3 && _dm3Controller.IsShifting)
			{
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_commandedIndependentBrake = 0f;
				return;
			}

			// Genuine runaway rollback arrest in wrong direction ([AIE-03]: train brake 1.0, independent brake 0.0)
			if (signedSpeedMs < -0.35f)
			{
				State = EngineState.Braking;
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_commandedTrainBrake = 1f;
				_commandedIndependentBrake = 0f;
				_sandHoldTimer = Mathf.Max(_sandHoldTimer, 2.5f);
				return;
			}

			State = (signedSpeedKmh < 1.0f) ? EngineState.Starting : EngineState.Accelerating;
			_commandedIndependentBrake = 0f; // [AIE-03]

			float gradeSin = (_trainCar != null) ? Vector3.Dot(_trainCar.transform.forward * _desiredReverser, Vector3.up) : 0f;
			// CRITICAL INVARIANT [AIE-25]: one equilibrium model per method. The graded throttle ceiling and the
			// grade equilibrium throttle are derived ONCE here and reused by the near-target branch and by the
			// grade-aware brake bleed below, so the two branches can no longer disagree about "enough power"
			// (the old code recomputed maxThrot after an early return had already bypassed it).
			float maxThrot = allowGradeBoost ? 0.80f : 0.48f;
			if (targetSpeedKmh <= 5.5f) maxThrot = Mathf.Min(maxThrot, (gradeSin > 0.005f) ? 0.42f : 0.25f);
			float eqThrottleHold = Mathf.Clamp(0.18f + gradeSin * 20f * (allowGradeBoost ? 1.4f : 1.0f), 0.18f, maxThrot);
			// CRITICAL INVARIANT [AIE-25]: grade or damp rail ALONE never buys sand. A hold is armed only while the
			// locomotive is not measurably moving (signedSpeedMs < 0.15 m/s). A steady 3-5 km/h creep has ~0
			// acceleration, so an acceleration test would keep the sander armed in exactly the case to be silenced.
			if ((gradeSin > 0.008f || GetTrackWetness() > 0.1f) && signedSpeedMs < 0.15f)
			{
				_sandHoldTimer = Mathf.Max(_sandHoldTimer, 1.5f);
			}

			if (speedErr <= 0.4f)
			{
				_commandedTrainBrake = Mathf.MoveTowards(_commandedTrainBrake, 0f, 0.8f * dt);
				// CRITICAL INVARIANT [AIE-25]: 0.08 throttle cannot hold even a 0.5 % grade under a DE2, which is
				// why this branch used to decay into the anti-drift brake arrest. Hold the same equilibrium the
				// grade-aware branch below uses instead of starving the launch.
				_commandedThrottle = Mathf.MoveTowards(_commandedThrottle, Mathf.Max(0.08f, eqThrottleHold), 0.6f * dt);
				_rampThrottle = _commandedThrottle;
				return;
			}

			float desiredThrot = Mathf.Clamp(speedErr * 0.08f + 0.16f + Mathf.Max(0f, gradeSin * 18f), 0.14f, maxThrot) * GetTractionAuthorityMultiplier();
			_commandedThrottle = Mathf.MoveTowards(_commandedThrottle, desiredThrot, 0.35f * dt);
			_rampThrottle = _commandedThrottle;

			// Grade-aware balanced air bleed & micro-drift anti-rollback arrest ([AIE-03])
			if (signedSpeedMs < -0.04f)
			{
				float antiDrift = Mathf.Clamp01((-signedSpeedMs - 0.04f) * 4.5f);
				_commandedTrainBrake = Mathf.Max(_commandedTrainBrake, antiDrift);
			}
			// CRITICAL INVARIANT [AIE-25]: never test a brake release against the read-back _currentThrottle (it is
			// zeroed by ExecuteControlOutputs whenever a brake of >= 0.5 is applied, and during every DM3 shift), and
			// never write a full 1.0 pipe application for a sub-1 km/h standstill. The commanded throttle plus a
			// slewed 0.55 hold is the whole fix; 0.55 also stays below ExecuteControlOutputs' 0.85 instant-snap gate,
			// so the hold reaches the lever through the normal slew. Genuine rollback/runaway is still a hard 1.0
			// from the branches above ([AIE-03] Tiers 2-3).
			else if (gradeSin > 0.002f && signedSpeedKmh < 1.0f)
			{
				if (Mathf.Max(_currentThrottle, _commandedThrottle) >= eqThrottleHold * 0.80f)
				{
					_commandedTrainBrake = Mathf.MoveTowards(_commandedTrainBrake, 0f, 0.40f * dt);
				}
				else
				{
					_commandedTrainBrake = Mathf.MoveTowards(_commandedTrainBrake, 0.55f, 0.60f * dt);
				}
			}
			else
			{
				_commandedTrainBrake = Mathf.MoveTowards(_commandedTrainBrake, 0f, 0.8f * dt);
			}
		}

		private void RaiseTurnaroundBlockedAlertIfNeeded(float dt, bool isBlocked, string reason)
		{
			if (!IsWorkerDriven) return;
			if (!isBlocked)
			{
				_runAroundBlockedTimer = 0f;
				_reverseShoveBlockedTimer = 0f;
				_destinationShoveBlockedTimer = 0f;
				return;
			}
			if (_runAroundStage != RunAroundStage.None)
			{
				_runAroundBlockedTimer += dt;
				if (_runAroundBlockedTimer >= 30f && _workerBlockedAlertCooldown <= 0f && !_hasPendingWorkerBlockedAlert)
				{
					LatchWorkerTurnaroundBlockedAlert(reason);
				}
			}
			else if (_reverseShoveStage != ReverseShoveStage.None)
			{
				_reverseShoveBlockedTimer += dt;
				if (_reverseShoveBlockedTimer >= 30f && _workerBlockedAlertCooldown <= 0f && !_hasPendingWorkerBlockedAlert)
				{
					LatchWorkerTurnaroundBlockedAlert(reason);
				}
			}
			else if (_destinationShoveStage != DestinationShoveStage.None)
			{
				_destinationShoveBlockedTimer += dt;
				if (_destinationShoveBlockedTimer >= 30f && _workerBlockedAlertCooldown <= 0f && !_hasPendingWorkerBlockedAlert)
				{
					LatchWorkerTurnaroundBlockedAlert(reason);
				}
			}
		}

		private void LatchWorkerTurnaroundBlockedAlert(string reason)
		{
			_precalculatedWorkerBypassPath = null;
			_hasPrecalculatedWorkerPassingLoop = false;
			_precalculatedWorkerLoopSwitch = null;
			_precalculatedWorkerLoopTrack = null;
			_hasPendingWorkerBlockedAlert = true;
			_workerBlockedReason = reason;
			ReleaseYieldableTurnaroundLocks();
		}

		private const float RunAroundDeadEndBufferStandoffMeters = 5.0f;
		private const float RunAroundDeadEndClearanceMeters = 9.5f;

		private bool HasLocoSetClearedJunction(Junction junc, float minMeters, RailTrack mustBeOffTrack)
		{
			if (junc == null) return true;
			TrainCar occCar;
			if (SwitchController.IsSwitchPhysicallyOccupied(junc, out occCar, _trainCar.trainset, RunAroundParkedTrainset))
			{
				return false;
			}
			// CRITICAL INVARIANT [JNC-02]: bogie clearance floor remains strictly > 7.0 m SwitchBladeZoneMeters.
			float minBogieMeters = Mathf.Max(8.0f, minMeters - 4f);
			for (int i = 0; i < _runAroundLocoSet.Count; i++)
			{
				var c = _runAroundLocoSet[i];
				if (c == null) continue;
				if (mustBeOffTrack != null)
				{
					if (c.FrontBogie != null && c.FrontBogie.track == mustBeOffTrack) return false;
					if (c.RearBogie != null && c.RearBogie.track == mustBeOffTrack) return false;
				}
				if (Vector3.Distance(c.transform.position, junc.position) < minMeters)
					return false;
				if (c.FrontBogie != null && Vector3.Distance(c.FrontBogie.transform.position, junc.position) < minBogieMeters)
					return false;
				if (c.RearBogie != null && Vector3.Distance(c.RearBogie.transform.position, junc.position) < minBogieMeters)
					return false;
			}
			return true;
		}

		private void UpdateRunAroundProtocol(float dt)
		{
			if (_runAroundPlan == null || _trainCar == null)
			{
				ClearTurnaroundState();
				return;
			}

			_runAroundStageTimer += dt;

			if (_runAroundAbortCheckingForward)
			{
				StepRunAroundFouledAbort(dt);
				return;
			}

			switch (_runAroundStage)
			{
				case RunAroundStage.SecureConsist:
				{
					ApplyTurnaroundDriveControl(_runAroundInitialPullingReverser, 0f, dt, false);
					// Only apply parked-wagon handbrakes once completely stationary (< 0.2 km/h)
					if (CurrentSpeedKmh < 0.2f)
					{
						List<TrainCar> liveConsist = (_trainCar.trainset != null && _trainCar.trainset.cars != null && _trainCar.trainset.cars.Count > 0)
							? _trainCar.trainset.cars
							: _registeredConsistCars;
						if (!AreConsistBogiesClearOfRunAroundSwitches(liveConsist, _runAroundPlan, _runAroundParkedCars)
							|| !IsConsistOnRunAroundPlanTracks(liveConsist, _runAroundPlan))
						{
							BeginRunAroundFouledAbort(dt);
							break;
						}
						// CRITICAL INVARIANT [WRK-14]: exactly ONE handbrake per cut — the front wagon (index [0]) only.
						if (_runAroundParkedCars.Count > 0)
						{
							var w = _runAroundParkedCars[0];
							if (w != null && w.brakeSystem != null)
							{
								w.brakeSystem.SetHandbrakePosition(1f, true);
							}
						}
						if (_runAroundStageTimer >= 1.0f)
						{
							_runAroundStage = RunAroundStage.UncoupleLocomotive;
							_runAroundStageTimer = 0f;
							_runAroundBlockedTimer = 0f;
							break;
						}
					}
					RaiseTurnaroundBlockedAlertIfNeeded(dt, _runAroundStageTimer >= 15f && CurrentSpeedKmh >= 0.2f, "Run-around failed to halt consist");
					break;
				}

				case RunAroundStage.UncoupleLocomotive:
				{
					ApplyTurnaroundDriveControl(_runAroundInitialPullingReverser, 0f, dt, false);
					if (CurrentSpeedKmh >= 0.2f) break;

					List<TrainCar> liveConsist = (_trainCar.trainset != null && _trainCar.trainset.cars != null && _trainCar.trainset.cars.Count > 0)
						? _trainCar.trainset.cars
						: _registeredConsistCars;
					if (!AreConsistBogiesClearOfRunAroundSwitches(liveConsist, _runAroundPlan, _runAroundParkedCars)
						|| !IsConsistOnRunAroundPlanTracks(liveConsist, _runAroundPlan))
					{
						BeginRunAroundFouledAbort(dt);
						break;
					}

					// CRITICAL INVARIANT [WRK-14]: re-assert exactly ONE handbrake — front wagon (index [0]).
					if (_runAroundParkedCars.Count > 0)
					{
						var w = _runAroundParkedCars[0];
						if (w != null && w.brakeSystem != null) w.brakeSystem.SetHandbrakePosition(1f, true);
					}

					Coupler locoC = null;
					Coupler wagonC = null;
					for (int i = 0; i < _runAroundLocoSet.Count && locoC == null; i++)
					{
						var l = _runAroundLocoSet[i];
						if (l == null) continue;
						for (int e = 0; e < 2; e++)
						{
							Coupler c = (e == 0) ? l.frontCoupler : l.rearCoupler;
							if (c != null && c.IsCoupled())
							{
								Coupler other = c.GetCoupled();
								if (other != null && other.train != null && _runAroundParkedCars.Contains(other.train))
								{
									locoC = c;
									wagonC = other;
									break;
								}
							}
						}
					}

					if (locoC != null && wagonC != null)
					{
						DisconnectCouplerAndHose(locoC, wagonC);
					}

					// Verify physical separation before advancing (never drag handbraked wagons into AdvancePastThroat!)
					TrainCar firstParked = (_runAroundParkedCars.Count > 0) ? _runAroundParkedCars[0] : null;
					bool separated = (locoC == null || !locoC.IsCoupled())
						&& (firstParked == null || _trainCar.trainset == null || firstParked.trainset != _trainCar.trainset);
					if (!separated)
					{
						RaiseTurnaroundBlockedAlertIfNeeded(dt, true, "Run-around uncoupling failed");
						break;
					}

					_runAroundUncoupled = true;
					_runAroundPassedFrontThroat = false;
					_runAroundPassedRearThroat = false;
					RegisterConsistCars(_runAroundLocoSet);
					var lighting = _trainCar.GetComponent<AILocomotiveLighting>();
					if (lighting != null) lighting.UpdateLightingInstant();

					ReleaseLocoSetHandbrakes();

					_runAroundSubPathIndex = 0;
					_runAroundStage = RunAroundStage.AdvancePastThroat;
					_runAroundStageTimer = 0f;
					_runAroundBlockedTimer = 0f;
					_runAroundStallTimer = 0f;
					_runAroundLastProgressPos = _trainCar.transform.position;
					if (Main.ModEntry != null && Main.ModEntry.Logger != null)
					{
						Main.ModEntry.Logger.Log(string.Format("[AIEngineer] Run-Around '{0}': Uncoupled from {1} secured wagon(s); advancing past throat switch.", LocoId, _runAroundParkedCars.Count));
					}
					break;
				}

				case RunAroundStage.AdvancePastThroat:
				{
					float rev = ComputeReverserAlongSubPath(_runAroundPlan.AdvancePath, ref _runAroundSubPathIndex);
					bool switchDenied;
					float unalignedDist;
					AlignUpcomingTurnaroundSwitches(_runAroundPlan.AdvancePath, _runAroundSubPathIndex, rev, dt, out switchDenied, out unalignedDist);

					float obsDist;
					bool hasObs = ScanTurnaroundObstacle(_runAroundPlan.AdvancePath, _runAroundSubPathIndex, rev, false, out obsDist);
					bool endsInDeadEnd;
					float pocketEndDist = GetDistanceToSubPathEndAhead(_runAroundPlan.AdvancePath, _runAroundSubPathIndex, rev, out endsInDeadEnd);
					float deadEndDist = endsInDeadEnd ? pocketEndDist : float.PositiveInfinity;
					bool blocked = (switchDenied && unalignedDist <= 20f) || (hasObs && obsDist <= 25f);

					if (IsAnyLocoSetCarPastJunctionInPath(_runAroundPlan.AdvancePath, _runAroundPlan.FrontSwitch, _runAroundPlan.FrontPocketTrack))
					{
						_runAroundPassedFrontThroat = true;
					}
					RailTrack trackBeforeFrontJunc = FindTrackBeforeJunctionInPath(_runAroundPlan.AdvancePath, _runAroundPlan.FrontSwitch, _runAroundPlan.ConsistFrontTrack);
					float frontClearanceMin = endsInDeadEnd ? RunAroundDeadEndClearanceMeters : 22f;
					bool clearedThroat = _runAroundPassedFrontThroat && HasLocoSetClearedJunction(_runAroundPlan.FrontSwitch, frontClearanceMin, trackBeforeFrontJunc);
					bool atFrontPocketLimit = endsInDeadEnd
						? (deadEndDist <= RunAroundDeadEndBufferStandoffMeters)
						: (pocketEndDist <= 8f);

					bool alertBlocked = false;
					string alertReason = null;

					if (clearedThroat || atFrontPocketLimit)
					{
						ApplyTurnaroundDriveControl(rev, 0f, dt, false);
						UpdateTurnaroundStallCheck(dt, false, ref _runAroundStallTimer, ref _runAroundLastProgressPos);
						if (CurrentSpeedKmh < 0.2f)
						{
							if (!clearedThroat)
							{
								alertBlocked = true;
								alertReason = "Run-around front pocket too short to clear throat";
							}
							else if (_runAroundPlan.FrontSwitch != null && SwitchController.Instance != null
								&& (!SwitchController.Instance.RequestSwitchAlignment(_runAroundPlan.FrontSwitch, _runAroundPlan.FrontLoopBranch, this, true)
									|| !SwitchController.Instance.TryLockSwitch(_runAroundPlan.FrontSwitch, this, 45f)))
							{
								alertBlocked = true;
								alertReason = "Run-around front throat switch locked/occupied";
							}
							else
							{
								_runAroundSubPathIndex = 0;
								_runAroundStage = RunAroundStage.TraverseLoop;
								_runAroundStageTimer = 0f;
								_runAroundBlockedTimer = 0f;
								_runAroundStallTimer = 0f;
								_runAroundLastProgressPos = _trainCar.transform.position;
								break;
							}
						}
					}
					else if (blocked)
					{
						ApplyTurnaroundDriveControl(rev, 0f, dt, false);
						UpdateTurnaroundStallCheck(dt, false, ref _runAroundStallTimer, ref _runAroundLastProgressPos);
						alertBlocked = (CurrentSpeedKmh < 0.5f);
						alertReason = "Run-around front throat obstructed";
					}
					else
					{
						float targetSpd = _runAroundPassedFrontThroat ? 7f : 15f;
						float stopMargin = Mathf.Min(
							switchDenied ? Mathf.Max(0f, unalignedDist - 15f) : float.PositiveInfinity,
							Mathf.Min(hasObs ? Mathf.Max(0f, obsDist - 22f) : float.PositiveInfinity,
							Mathf.Min(endsInDeadEnd ? Mathf.Max(0f, deadEndDist - RunAroundDeadEndBufferStandoffMeters) : Mathf.Max(0f, pocketEndDist - 8f), float.PositiveInfinity)));
						targetSpd = Mathf.Min(targetSpd, ComputeTurnaroundRampSpeed(stopMargin, targetSpd));
						ApplyTurnaroundDriveControl(rev, targetSpd, dt, false);
						if (UpdateTurnaroundStallCheck(dt, targetSpd > 0.5f, ref _runAroundStallTimer, ref _runAroundLastProgressPos))
						{
							alertBlocked = true;
							alertReason = "Run-around locomotive stalled in front headshunt";
						}
					}
					RaiseTurnaroundBlockedAlertIfNeeded(dt, alertBlocked, alertReason);
					break;
				}

				case RunAroundStage.TraverseLoop:
				{
					float rev = ComputeReverserAlongSubPath(_runAroundPlan.LoopPath, ref _runAroundSubPathIndex);
					bool switchDenied;
					float unalignedDist;
					AlignUpcomingTurnaroundSwitches(_runAroundPlan.LoopPath, _runAroundSubPathIndex, rev, dt, out switchDenied, out unalignedDist);

					float obsDist;
					bool hasObs = ScanTurnaroundObstacle(_runAroundPlan.LoopPath, _runAroundSubPathIndex, rev, false, out obsDist);
					bool endsInDeadEnd;
					float pocketEndDist = GetDistanceToSubPathEndAhead(_runAroundPlan.LoopPath, _runAroundSubPathIndex, rev, out endsInDeadEnd);
					float deadEndDist = endsInDeadEnd ? pocketEndDist : float.PositiveInfinity;
					bool blocked = (switchDenied && unalignedDist <= 20f) || (hasObs && obsDist <= 25f);

					if (IsAnyLocoSetCarPastJunctionInPath(_runAroundPlan.LoopPath, _runAroundPlan.RearSwitch, _runAroundPlan.RearPocketTrack))
					{
						_runAroundPassedRearThroat = true;
					}
					RailTrack fallbackPrevLoop = (_runAroundPlan.LoopPath != null && _runAroundPlan.LoopPath.Tracks != null && _runAroundPlan.LoopPath.Tracks.Count >= 2)
						? _runAroundPlan.LoopPath.Tracks[_runAroundPlan.LoopPath.Tracks.Count - 2]
						: null;
					RailTrack trackBeforeRearJunc = FindTrackBeforeJunctionInPath(_runAroundPlan.LoopPath, _runAroundPlan.RearSwitch, fallbackPrevLoop);
					float rearClearanceMin = endsInDeadEnd ? RunAroundDeadEndClearanceMeters : 22f;
					bool clearedRearSwitch = _runAroundPassedRearThroat && HasLocoSetClearedJunction(_runAroundPlan.RearSwitch, rearClearanceMin, trackBeforeRearJunc);
					bool atRearPocketLimit = endsInDeadEnd
						? (deadEndDist <= RunAroundDeadEndBufferStandoffMeters)
						: (pocketEndDist <= 8f);

					bool alertBlocked = false;
					string alertReason = null;

					if (clearedRearSwitch || atRearPocketLimit)
					{
						ApplyTurnaroundDriveControl(rev, 0f, dt, false);
						UpdateTurnaroundStallCheck(dt, false, ref _runAroundStallTimer, ref _runAroundLastProgressPos);
						if (CurrentSpeedKmh < 0.2f)
						{
							if (!clearedRearSwitch)
							{
								alertBlocked = true;
								alertReason = "Run-around rear pocket too short to clear switch";
							}
							else if (_runAroundPlan.RearSwitch != null && SwitchController.Instance != null
								&& (!SwitchController.Instance.RequestSwitchAlignment(_runAroundPlan.RearSwitch, _runAroundPlan.RearConsistBranch, this, true)
									|| !SwitchController.Instance.TryLockSwitch(_runAroundPlan.RearSwitch, this, 45f)))
							{
								alertBlocked = true;
								alertReason = "Run-around rear throat switch locked/occupied";
							}
							else
							{
								_runAroundSubPathIndex = 0;
								_runAroundStage = RunAroundStage.SwitchBack;
								_runAroundStageTimer = 0f;
								_runAroundBlockedTimer = 0f;
								_runAroundStallTimer = 0f;
								_runAroundLastProgressPos = _trainCar.transform.position;
								break;
							}
						}
					}
					else if (blocked)
					{
						ApplyTurnaroundDriveControl(rev, 0f, dt, false);
						UpdateTurnaroundStallCheck(dt, false, ref _runAroundStallTimer, ref _runAroundLastProgressPos);
						alertBlocked = (CurrentSpeedKmh < 0.5f);
						alertReason = "Run-around passing loop obstructed";
					}
					else
					{
						float targetSpd = _runAroundPassedRearThroat ? 7f : 15f;
						float stopMargin = Mathf.Min(
							switchDenied ? Mathf.Max(0f, unalignedDist - 15f) : float.PositiveInfinity,
							Mathf.Min(hasObs ? Mathf.Max(0f, obsDist - 22f) : float.PositiveInfinity,
							endsInDeadEnd ? Mathf.Max(0f, deadEndDist - RunAroundDeadEndBufferStandoffMeters) : Mathf.Max(0f, pocketEndDist - 8f)));
						targetSpd = Mathf.Min(targetSpd, ComputeTurnaroundRampSpeed(stopMargin, targetSpd));
						ApplyTurnaroundDriveControl(rev, targetSpd, dt, false);
						if (UpdateTurnaroundStallCheck(dt, targetSpd > 0.5f, ref _runAroundStallTimer, ref _runAroundLastProgressPos))
						{
							alertBlocked = true;
							alertReason = "Run-around locomotive stalled in passing loop";
						}
					}
					RaiseTurnaroundBlockedAlertIfNeeded(dt, alertBlocked, alertReason);
					break;
				}

				case RunAroundStage.SwitchBack:
				{
					if (IsLocoSetCoupledToTargetWagon())
					{
						_runAroundStage = RunAroundStage.CouplingApproach;
						_runAroundStageTimer = 0f;
						_runAroundBlockedTimer = 0f;
						break;
					}

					float rev = ComputeReverserAlongSubPath(_runAroundPlan.SwitchBackPath, ref _runAroundSubPathIndex);
					bool switchDenied;
					float unalignedDist;
					AlignUpcomingTurnaroundSwitches(_runAroundPlan.SwitchBackPath, _runAroundSubPathIndex, rev, dt, out switchDenied, out unalignedDist);

					float obsDist;
					bool hasForeignObs = ScanTurnaroundObstacle(_runAroundPlan.SwitchBackPath, _runAroundSubPathIndex, rev, true, out obsDist);
					bool blocked = (switchDenied && unalignedDist <= 20f) || (hasForeignObs && obsDist <= 20f);

					Vector3 targetPos = (_runAroundTargetCoupler != null)
						? _runAroundTargetCoupler.transform.position
						: (_runAroundTargetWagon != null ? _runAroundTargetWagon.transform.position : _trainCar.transform.position);

					// CRITICAL INVARIANT [AIE-10, JNC-01, WRK-13]: Gate SwitchBack -> CouplingApproach on !switchDenied so no
					// unaligned or contended switch on SwitchBackPath is ever bypassed; require ConsistRearTrack within 60m or final-hop proximity.
					bool onConsistRearTrack = IsAnyLocoSetCarOnTrack(_runAroundPlan.ConsistRearTrack);
					bool onFinalHop = (_runAroundPlan.SwitchBackPath != null && _runAroundPlan.SwitchBackPath.Tracks != null
						&& _runAroundSubPathIndex >= Mathf.Max(0, _runAroundPlan.SwitchBackPath.Tracks.Count - 2));
					if (!switchDenied && (onConsistRearTrack && IsAnyLocoSetCarNearPosition(targetPos, 60f) || (onFinalHop && IsAnyLocoSetCarNearPosition(targetPos, 35f))))
					{
						_runAroundStage = RunAroundStage.CouplingApproach;
						_runAroundStageTimer = 0f;
						_runAroundBlockedTimer = 0f;
						_runAroundStallTimer = 0f;
						_runAroundLastProgressPos = _trainCar.transform.position;
						break;
					}

					float targetSpd = blocked ? 0f : 10f;
					if (!blocked)
					{
						float stopMargin = Mathf.Min(
							switchDenied ? Mathf.Max(0f, unalignedDist - 15f) : float.PositiveInfinity,
							hasForeignObs ? Mathf.Max(0f, obsDist - 18f) : float.PositiveInfinity);
						targetSpd = Mathf.Min(targetSpd, ComputeTurnaroundRampSpeed(stopMargin, 10f));
					}
					ApplyTurnaroundDriveControl(rev, targetSpd, dt, false);
					bool stalled = !blocked && UpdateTurnaroundStallCheck(dt, targetSpd > 0.5f, ref _runAroundStallTimer, ref _runAroundLastProgressPos);
					RaiseTurnaroundBlockedAlertIfNeeded(dt, (blocked && CurrentSpeedKmh < 0.5f) || stalled,
						stalled ? "Run-around locomotive stalled during switchback" : "Run-around switchback obstructed");
					break;
				}

				case RunAroundStage.CouplingApproach:
				{
					if (IsLocoSetCoupledToTargetWagon())
					{
						ApplyTurnaroundDriveControl(_desiredReverser, 0f, dt, false);
						_runAroundStage = RunAroundStage.ConsistRecommission;
						_runAroundStageTimer = 0f;
						_runAroundRecommissionTimer = 0f;
						_runAroundBlockedTimer = 0f;
						_runAroundStallTimer = 0f;
						break;
					}

					Coupler bestLocoCoupler = null;
					float bestCouplerDist = float.MaxValue;
					Vector3 targetPos = (_runAroundTargetCoupler != null)
						? _runAroundTargetCoupler.transform.position
						: (_runAroundTargetWagon != null ? _runAroundTargetWagon.transform.position : _trainCar.transform.position);

					for (int i = 0; i < _runAroundLocoSet.Count; i++)
					{
						var l = _runAroundLocoSet[i];
						if (l == null) continue;
						if (l.frontCoupler != null && !l.frontCoupler.IsCoupled())
						{
							float d = Vector3.Distance(l.frontCoupler.transform.position, targetPos);
							if (d < bestCouplerDist) { bestCouplerDist = d; bestLocoCoupler = l.frontCoupler; }
						}
						if (l.rearCoupler != null && !l.rearCoupler.IsCoupled())
						{
							float d = Vector3.Distance(l.rearCoupler.transform.position, targetPos);
							if (d < bestCouplerDist) { bestCouplerDist = d; bestLocoCoupler = l.rearCoupler; }
						}
					}

					float rev = ComputeCouplingApproachReverser(targetPos, bestCouplerDist);

					// CRITICAL INVARIANT [AIE-10, JNC-01, WRK-13]: Continue aligning/locking switches along SwitchBackPath
					// during CouplingApproach whenever any loco unit has not yet reached ConsistRearTrack or switches remain ahead.
					if (_runAroundPlan.SwitchBackPath != null && !IsAnyLocoSetCarOnTrack(_runAroundPlan.ConsistRearTrack))
					{
						ComputeReverserAlongSubPath(_runAroundPlan.SwitchBackPath, ref _runAroundSubPathIndex);
						bool switchDenied;
						float unalignedDist;
						AlignUpcomingTurnaroundSwitches(_runAroundPlan.SwitchBackPath, _runAroundSubPathIndex, rev, dt, out switchDenied, out unalignedDist);
						if (switchDenied && unalignedDist <= 20f)
						{
							ApplyTurnaroundDriveControl(rev, 0f, dt, false);
							RaiseTurnaroundBlockedAlertIfNeeded(dt, CurrentSpeedKmh < 0.5f, "Switchback switch unaligned/locked during coupling approach");
							break;
						}
					}

					float obsDist;
					bool hasForeignObs = ScanTurnaroundObstacle(_runAroundPlan.SwitchBackPath, _runAroundSubPathIndex, rev, true, out obsDist);
					if (hasForeignObs && obsDist < bestCouplerDist - 2f && obsDist < 20f)
					{
						ApplyTurnaroundDriveControl(rev, 0f, dt, false);
						RaiseTurnaroundBlockedAlertIfNeeded(dt, CurrentSpeedKmh < 0.5f, "Foreign obstruction during coupling approach");
						break;
					}

					if (bestLocoCoupler != null && _runAroundTargetCoupler != null && bestCouplerDist <= 1.55f)
					{
						try
						{
							bestLocoCoupler.CoupleTo(_runAroundTargetCoupler, playAudio: true, viaChainInteraction: false);
						}
						catch { }
						if (IsLocoSetCoupledToTargetWagon())
						{
							ApplyTurnaroundDriveControl(rev, 0f, dt, false);
							_runAroundStage = RunAroundStage.ConsistRecommission;
							_runAroundStageTimer = 0f;
							_runAroundRecommissionTimer = 0f;
							_runAroundBlockedTimer = 0f;
							_runAroundStallTimer = 0f;
							break;
						}
					}

					// Strict <= 5.0 km/h coupling approach speed cap (<= 2.5 km/h within 15m)
					float approachSpd = (bestCouplerDist <= 15f) ? 2.5f : 5.0f;
					ApplyTurnaroundDriveControl(rev, approachSpd, dt, false);
					bool stalled = UpdateTurnaroundStallCheck(dt, true, ref _runAroundStallTimer, ref _runAroundLastProgressPos);
					RaiseTurnaroundBlockedAlertIfNeeded(dt, stalled, "Run-around locomotive stalled during coupling approach");
					break;
				}

				case RunAroundStage.ConsistRecommission:
				{
					TargetSpeedKmh = 0f;
					TargetSpeedMs = 0f;
					State = (CurrentSpeedKmh < 0.2f) ? EngineState.Idle : EngineState.Braking;
					_commandedThrottle = 0f;
					_rampThrottle = 0f;
					_commandedDynamicBrake = 0f;
					if (CurrentSpeedKmh >= 0.2f)
					{
						_commandedTrainBrake = 1f;
						_commandedIndependentBrake = 0f; // [AIE-03]
						break;
					}
					_commandedIndependentBrake = 1f;

					if (_runAroundRecommissionTimer <= 0.001f)
					{
						List<TrainCar> fullConsist = (_trainCar.trainset != null && _trainCar.trainset.cars != null && _trainCar.trainset.cars.Count > 0)
							? new List<TrainCar>(_trainCar.trainset.cars)
							: new List<TrainCar>(_runAroundLocoSet);

						// CRITICAL INVARIANT [FLT-01, FLT-14]: Pre-configure any trailing/DPU locomotives BEFORE ConfigureConsistCouplers connects MU cables
						for (int i = 0; i < fullConsist.Count; i++)
						{
							var c = fullConsist[i];
							if (c != null && c.IsLoco && c != _trainCar)
							{
								var ctrl = (c.SimController != null) ? c.SimController.controlsOverrider : c.GetComponent<BaseControlsOverrider>();
								if (ctrl != null)
								{
									if (ctrl.BrakeCutout != null) ctrl.BrakeCutout.Set(0f);
									if (ctrl.IndependentBrake != null) ctrl.IndependentBrake.Set(0f);
									if (ctrl.Handbrake != null) ctrl.Handbrake.Set(0f);
								}
							}
						}

						TrainSpawner.ConfigureConsistCouplers(fullConsist);

						if (_runAroundTargetWagon != null)
						{
							ConsistEOTMarker.RemoveFromCar(_runAroundTargetWagon);
						}

						_runAroundUncoupled = false;
						RegisterConsistCars(fullConsist);
						if (WorkerManager.Instance != null)
						{
							WorkerManager.Instance.SyncConsistAfterRunAround(this, fullConsist);
						}

						for (int i = 0; i < fullConsist.Count; i++)
						{
							var c = fullConsist[i];
							if (c == null) continue;
							if (c.frontCoupler != null && !c.frontCoupler.IsCoupled()) c.frontCoupler.IsCockOpen = false;
							if (c.rearCoupler != null && !c.rearCoupler.IsCoupled()) c.rearCoupler.IsCockOpen = false;
						}
					}

					_commandedTrainBrake = 0f;
					_runAroundRecommissionTimer += dt;

					// DV BrakeSystem.brakePipePressure is ABSOLUTE bar (1.0 atm .. 6.0 max release; 4.5 full service).
					// Bypass pipe wait on BE2 (!hasTrainBrake); otherwise require _currentTrainBrake <= 0.05f and >= 5.80 bar absolute (~4.80 bar gauge).
					bool hasTrainBrake = (_trainCar.brakeSystem != null && _trainCar.brakeSystem.hasTrainBrake);
					float leadPipe = (_trainCar.brakeSystem != null) ? _trainCar.brakeSystem.brakePipePressure : 6.0f;
					TrainCar newTail = GetConsistTailCar();
					float tailPipe = (newTail != null && newTail.brakeSystem != null) ? newTail.brakeSystem.brakePipePressure : leadPipe;

					bool pipeCharged = !hasTrainBrake
						? (_runAroundRecommissionTimer >= 1.0f)
						: (_currentTrainBrake <= 0.05f && leadPipe >= 5.80f && tailPipe >= 5.80f && _runAroundRecommissionTimer >= 2.0f);
					bool chargeTimeout = (_runAroundRecommissionTimer >= 25.0f);

					if (pipeCharged || chargeTimeout)
					{
						ReleaseAllConsistHandbrakes();
						var lighting = _trainCar.GetComponent<AILocomotiveLighting>();
						if (lighting != null) lighting.UpdateLightingInstant();

						_runAroundStage = RunAroundStage.ReadyForDeparture;
						_runAroundStageTimer = 0f;
						if (Main.ModEntry != null && Main.ModEntry.Logger != null)
						{
							Main.ModEntry.Logger.Log(string.Format("[AIEngineer] Run-Around '{0}': Consist recommissioned (leadPipe={1:F2} abs bar, tailPipe={2:F2} abs bar, elapsed={3:F1}s); handbrakes released.",
								LocoId, leadPipe, tailPipe, _runAroundRecommissionTimer));
						}
					}
					break;
				}

				case RunAroundStage.ReadyForDeparture:
				{
					// CRITICAL INVARIANT [WRK-16]: a Standalone Run-Around Order has no destination route. Park the consist
					// exactly once through the [AIE-22] latch (EnterTerminusStop also releases [WRK-04] switch locks, signal
					// reservations and corridor tokens) and then tell WorkerManager that manual control can be returned.
					// Never fall through: the departure block would assign CurrentPath = null and start driving.
					if (_standaloneRunAround)
					{
						string standaloneLocoId = LocoId;
						ClearTurnaroundState();
						EnterTerminusStop(fireArrivalEvent: false);
						if (Main.ModEntry != null && Main.ModEntry.Logger != null)
						{
							Main.ModEntry.Logger.Log(string.Format("[AIEngineer] Standalone Run-Around on '{0}' complete: consist parked, switch locks released.", standaloneLocoId));
						}
						try
						{
							if (this.OnStandaloneRunAroundCompleted != null)
							{
								this.OnStandaloneRunAroundCompleted(this);
							}
						}
						catch (Exception standaloneEx)
						{
							Debug.LogError(string.Format("[AITraffic] Error in OnStandaloneRunAroundCompleted callback: {0}", standaloneEx));
						}
						break;
					}

					int startPathIdx;
					RailPath departPath = ResolveTurnaroundDeparturePath(_runAroundPlan.DeparturePath, out startPathIdx);

					float newPullingReverser;
					if (departPath != null && departPath.Edges != null && startPathIdx < departPath.Edges.Count && departPath.Nodes != null && startPathIdx + 1 < departPath.Nodes.Count)
					{
						newPullingReverser = ComputeTangentReverserForEdge(departPath.Edges[startPathIdx], departPath.Nodes[startPathIdx], departPath.Nodes[startPathIdx + 1]);
					}
					else
					{
						newPullingReverser = (WorkerManager.Instance != null)
							? (WorkerManager.Instance.IsPullingAlongLocoForward(_trainCar) ? 1f : -1f)
							: -_runAroundInitialPullingReverser;
					}

					ClearTurnaroundState();
					ResetStaleTurnaroundSensorHolds();

					CurrentPath = departPath;
					CurrentPathTrackIndex = startPathIdx;
					if (departPath != null)
					{
						DistanceToDestination = departPath.TotalDistance;
					}

					SetLockedPullingReverser(newPullingReverser);
					// CRITICAL INVARIANT [AIE-03, WRK-13]: Hold train air brakes into EngineState.Idle so normal hill-start
					// equilibrium launch engages cleanly without rolling backwards on graded tracks.
					_commandedThrottle = 0f;
					_rampThrottle = 0f;
					_commandedTrainBrake = 1f;
					_currentTrainBrake = 1f;
					_commandedIndependentBrake = (ConsistCarCount <= 1 && CurrentSpeedKmh < 0.2f) ? 1f : 0f;
					_isOnSightShuntingMode = true;
					_isSelfBlockedShunting = false;
					State = EngineState.Idle;

					var lighting = _trainCar.GetComponent<AILocomotiveLighting>();
					if (lighting != null) lighting.UpdateLightingInstant();

					if (Main.ModEntry != null && Main.ModEntry.Logger != null)
					{
						Main.ModEntry.Logger.Log(string.Format("[AIEngineer] Run-Around '{0}' complete! Departing forward in On-Sight Shunting Mode toward '{1}'.",
							LocoId, DestinationStationName));
					}
					break;
				}
			}
		}

		private bool IsWholeConsistClearOfSwitch(Junction junc, float minMeters, IList<RailTrack> forbiddenTracks)
		{
			if (_trainCar == null) return true;
			if (junc != null)
			{
				TrainCar occCar;
				// CRITICAL INVARIANT [JNC-03, AIE-12]: Pass _trainCar.trainset so approaching/departing self in 7..35m frog zone doesn't false-block
				if (SwitchController.IsSwitchPhysicallyOccupied(junc, out occCar, _trainCar.trainset))
				{
					return false;
				}
			}

			List<TrainCar> cars = (_trainCar.trainset != null && _trainCar.trainset.cars != null && _trainCar.trainset.cars.Count > 0)
				? _trainCar.trainset.cars
				: _registeredConsistCars;

			for (int i = 0; i < cars.Count; i++)
			{
				var c = cars[i];
				if (c == null) continue;
				if (forbiddenTracks != null)
				{
					for (int f = 0; f < forbiddenTracks.Count; f++)
					{
						RailTrack ft = forbiddenTracks[f];
						if (ft == null) continue;
						if (c.FrontBogie != null && c.FrontBogie.track == ft) return false;
						if (c.RearBogie != null && c.RearBogie.track == ft) return false;
					}
				}
				if (junc != null)
				{
					if (Vector3.Distance(c.transform.position, junc.position) < minMeters)
						return false;
					if (c.FrontBogie != null && Vector3.Distance(c.FrontBogie.transform.position, junc.position) < minMeters - 4f)
						return false;
					if (c.RearBogie != null && Vector3.Distance(c.RearBogie.transform.position, junc.position) < minMeters - 4f)
						return false;
				}
			}
			return true;
		}

		/// <summary>
		/// Returns true if any car in <paramref name="cars"/> has a bogie within 10.0 m of <paramref name="junc"/>,
		/// straddles it with a single car, or spans across its inBranch/outBranches via multiple cars.
		/// </summary>
		public static bool IsConsistFoulingSwitch(List<TrainCar> cars, Junction junc)
		{
			if (cars == null || cars.Count == 0 || junc == null) return false;

			bool hasInTrack = false;
			RailTrack inTrack = (junc.inBranch != null) ? junc.inBranch.track : null;
			var hitOutTracks = new HashSet<RailTrack>();

			for (int i = 0; i < cars.Count; i++)
			{
				var c = cars[i];
				if (c == null) continue;

				if (c.FrontBogie != null && Vector3.Distance(c.FrontBogie.transform.position, junc.position) < 10.0f)
					return true;
				if (c.RearBogie != null && Vector3.Distance(c.RearBogie.transform.position, junc.position) < 10.0f)
					return true;

				RailTrack ft = (c.FrontBogie != null) ? c.FrontBogie.track : null;
				RailTrack rt = (c.RearBogie != null) ? c.RearBogie.track : null;
				if (ft != null && rt != null && ft != rt
					&& SwitchController.IsTrackPartOfSwitch(junc, ft)
					&& SwitchController.IsTrackPartOfSwitch(junc, rt))
				{
					return true;
				}

				if (inTrack != null && (ft == inTrack || rt == inTrack))
				{
					hasInTrack = true;
				}
				if (junc.outBranches != null)
				{
					for (int b = 0; b < junc.outBranches.Count; b++)
					{
						var outBr = junc.outBranches[b];
						if (outBr == null || outBr.track == null) continue;
						if (ft == outBr.track || rt == outBr.track)
						{
							hitOutTracks.Add(outBr.track);
						}
					}
				}
			}

			if (hasInTrack && hitOutTracks.Count > 0) return true;
			if (hitOutTracks.Count > 1) return true;
			return false;
		}

		private static void CollectPathSwitches(RailPath path, HashSet<Junction> target)
		{
			if (path == null || path.Tracks == null || target == null) return;
			for (int i = 0; i < path.Tracks.Count - 1; i++)
			{
				RailTrack a = path.Tracks[i];
				RailTrack b = path.Tracks[i + 1];
				if (a == null || b == null || a == b) continue;
				if (a.inJunction != null && SwitchController.IsTrackPartOfSwitch(a.inJunction, b))
					target.Add(a.inJunction);
				if (a.outJunction != null && SwitchController.IsTrackPartOfSwitch(a.outJunction, b))
					target.Add(a.outJunction);
			}
		}

		/// <summary>
		/// Verifies no car in the consist (and specifically no trailing car) is fouling FrontSwitch/RearSwitch,
		/// any switch along the run-around paths, or any switch on tracks occupied by the trailing cars.
		/// </summary>
		public static bool AreConsistBogiesClearOfRunAroundSwitches(List<TrainCar> consist, RunAroundPlan plan)
		{
			return AreConsistBogiesClearOfRunAroundSwitches(consist, plan, null);
		}

		public static bool AreConsistBogiesClearOfRunAroundSwitches(List<TrainCar> consist, RunAroundPlan plan, List<TrainCar> trailingCarsOverride)
		{
			if (consist == null || plan == null) return true;

			var planSwitches = new HashSet<Junction>();
			if (plan.FrontSwitch != null) planSwitches.Add(plan.FrontSwitch);
			if (plan.RearSwitch != null) planSwitches.Add(plan.RearSwitch);
			CollectPathSwitches(plan.AdvancePath, planSwitches);
			CollectPathSwitches(plan.LoopPath, planSwitches);
			CollectPathSwitches(plan.SwitchBackPath, planSwitches);

			foreach (var junc in planSwitches)
			{
				if (IsConsistFoulingSwitch(consist, junc)) return false;
			}

			List<TrainCar> trailingCars = trailingCarsOverride;
			if (trailingCars == null || trailingCars.Count == 0)
			{
				var locoSet = new List<TrainCar>();
				var parked = new List<TrainCar>();
				for (int i = 0; i < consist.Count; i++)
				{
					if (consist[i] == null || !consist[i].IsLoco) continue;
					Coupler lc, wc, tf;
					TrainCar tw;
					if (TryExtractHeadEndTractionSet(consist[i], locoSet, parked, out lc, out wc, out tw, out tf) && parked.Count > 0)
					{
						trailingCars = parked;
						break;
					}
				}
			}

			if (trailingCars != null && trailingCars.Count > 0)
			{
				var trailingSwitches = new HashSet<Junction>();
				for (int i = 0; i < trailingCars.Count; i++)
				{
					var c = trailingCars[i];
					if (c == null) continue;
					if (c.FrontBogie != null && c.FrontBogie.track != null)
					{
						if (c.FrontBogie.track.inJunction != null) trailingSwitches.Add(c.FrontBogie.track.inJunction);
						if (c.FrontBogie.track.outJunction != null) trailingSwitches.Add(c.FrontBogie.track.outJunction);
					}
					if (c.RearBogie != null && c.RearBogie.track != null)
					{
						if (c.RearBogie.track.inJunction != null) trailingSwitches.Add(c.RearBogie.track.inJunction);
						if (c.RearBogie.track.outJunction != null) trailingSwitches.Add(c.RearBogie.track.outJunction);
					}
				}

				foreach (var junc in trailingSwitches)
				{
					if (IsConsistFoulingSwitch(trailingCars, junc)) return false;
				}
			}

			return true;
		}

		private static bool IsConsistOnRunAroundPlanTracks(List<TrainCar> consist, RunAroundPlan plan)
		{
			if (consist == null || plan == null) return true;
			if (plan.ConsistFrontTrack == null && plan.ConsistRearTrack == null) return true;
			for (int i = 0; i < consist.Count; i++)
			{
				var c = consist[i];
				if (c == null) continue;
				RailTrack ft = (c.FrontBogie != null) ? c.FrontBogie.track : null;
				RailTrack rt = (c.RearBogie != null) ? c.RearBogie.track : null;
				if ((plan.ConsistFrontTrack != null && (ft == plan.ConsistFrontTrack || rt == plan.ConsistFrontTrack))
					|| (plan.ConsistRearTrack != null && (ft == plan.ConsistRearTrack || rt == plan.ConsistRearTrack)))
				{
					return true;
				}
			}
			return false;
		}

		private void BeginRunAroundFouledAbort(float dt)
		{
			for (int i = 0; i < _runAroundParkedCars.Count; i++)
			{
				var c = _runAroundParkedCars[i];
				if (c != null && c.brakeSystem != null)
				{
					c.brakeSystem.SetHandbrakePosition(0f, true);
				}
			}

			if (_standaloneRunAround)
			{
				if (Main.ModEntry != null && Main.ModEntry.Logger != null)
				{
					Main.ModEntry.Logger.Warning(string.Format("[AIEngineer] Standalone Run-Around aborted on '{0}': trailing cars fouling switch.", LocoId));
				}
				ClearTurnaroundState();
				if (SwitchController.Instance != null)
				{
					SwitchController.Instance.ReleaseAllLocksFor(this);
				}
				return;
			}

			_runAroundAbortPullRev = (WorkerManager.Instance != null)
				? (WorkerManager.Instance.IsPullingAlongLocoForward(_trainCar) ? 1f : -1f)
				: _runAroundInitialPullingReverser;
			_runAroundAbortCheckingForward = true;
			StepRunAroundFouledAbort(dt);
		}

		private void StepRunAroundFouledAbort(float dt)
		{
			ApplyTurnaroundDriveControl(_runAroundAbortPullRev, 0f, dt, false);

			RailTrack curTrack = null;
			if (_trainCar != null)
			{
				Bogie leadBogie = (_runAroundAbortPullRev >= 0f)
					? (_trainCar.FrontBogie ?? _trainCar.RearBogie)
					: (_trainCar.RearBogie ?? _trainCar.FrontBogie);
				if (leadBogie != null) curTrack = leadBogie.track;
				if (curTrack == null && _trainCar.FrontBogie != null) curTrack = _trainCar.FrontBogie.track;
				if (curTrack == null && _trainCar.RearBogie != null) curTrack = _trainCar.RearBogie.track;
			}

			RailPath refPath = (_runAroundPlan != null && _runAroundPlan.DeparturePath != null)
				? _runAroundPlan.DeparturePath
				: CurrentPath;
			RailTrack destTrack = (_destinationShovePlan != null && _destinationShovePlan.DestTrack != null)
				? _destinationShovePlan.DestTrack
				: ((refPath != null && refPath.Tracks != null && refPath.Tracks.Count > 0)
					? refPath.Tracks[refPath.Tracks.Count - 1]
					: null);

			RailPath forwardPath = null;
			string rerouteKey = null;
			if (curTrack != null && destTrack != null && curTrack != destTrack)
			{
				bool pullingForwardOnTrack = (_runAroundAbortPullRev >= 0f);
				if (WorkerManager.Instance != null && _trainCar != null)
				{
					pullingForwardOnTrack = WorkerManager.Instance.GetPullingForwardOnTrack(_trainCar, curTrack);
				}
				else if (_trainCar != null && _trainCar.FrontBogie != null && _trainCar.RearBogie != null
					&& _trainCar.FrontBogie.traveller != null && _trainCar.RearBogie.traveller != null
					&& _trainCar.FrontBogie.track == _trainCar.RearBogie.track)
				{
					pullingForwardOnTrack = (_trainCar.FrontBogie.traveller.Span >= _trainCar.RearBogie.traveller.Span);
					if (_runAroundAbortPullRev < 0f) pullingForwardOnTrack = !pullingForwardOnTrack;
				}
				else if (curTrack.curve != null && _trainCar != null)
				{
					float span = 0.5f;
					if (_trainCar.FrontBogie != null && _trainCar.FrontBogie.track == curTrack && _trainCar.FrontBogie.traveller != null)
					{
						span = Mathf.Clamp01((float)_trainCar.FrontBogie.traveller.Span / Mathf.Max(1f, curTrack.curve.length));
					}
					Vector3 trackTangent = curTrack.curve.GetTangentAt(span).normalized;
					Vector3 pullDir = (_trainCar.transform.forward * _runAroundAbortPullRev).normalized;
					pullingForwardOnTrack = Vector3.Dot(pullDir, trackTangent) >= 0f;
				}

				var forwardOpts = new PathfinderOptions
				{
					Requester = this,
					RequesterTrainset = _trainCar != null ? _trainCar.trainset : null,
					PreferSpeedOverDistance = true,
					AvoidOccupiedTracks = true,
					StrictlyAvoidOccupied = true,
					AvoidReservedTracks = false,
					StrictlyAvoidReserved = false,
					MaxSearchDistance = 25000000f
				};
				rerouteKey = BuildRerouteKey("RA_ABORT_FWD", curTrack, null, destTrack, pullingForwardOnTrack);
				if (!TryGetAsyncReroute(rerouteKey, curTrack, destTrack, pullingForwardOnTrack, forwardOpts, out forwardPath))
				{
					return;
				}
			}

			float pullRev = _runAroundAbortPullRev;
			if (forwardPath != null && forwardPath.Tracks != null && forwardPath.Tracks.Count > 0)
			{
				ReleaseAllConsistHandbrakes();
				ClearTurnaroundState();
				ClearDestinationShoveState();
				ResetStaleTurnaroundSensorHolds();
				if (SwitchController.Instance != null)
				{
					SwitchController.Instance.ReleaseAllLocksFor(this);
				}

				CurrentPath = forwardPath;
				CurrentPathTrackIndex = 0;
				DistanceToDestination = forwardPath.TotalDistance;
				SetLockedPullingReverser(pullRev);
				_commandedThrottle = 0f;
				_rampThrottle = 0f;
				_commandedTrainBrake = 1f;
				_currentTrainBrake = 1f;
				_commandedIndependentBrake = (ConsistCarCount <= 1 && CurrentSpeedKmh < 0.2f) ? 1f : 0f;
				_isOnSightShuntingMode = true;
				_isSelfBlockedShunting = false;
				State = EngineState.Idle;

				var lighting = _trainCar != null ? _trainCar.GetComponent<AILocomotiveLighting>() : null;
				if (lighting != null) lighting.UpdateLightingInstant();

				if (Main.ModEntry != null && Main.ModEntry.Logger != null)
				{
					Main.ModEntry.Logger.Warning(string.Format("[AIEngineer] Run-Around aborted on '{0}' (trailing cars fouling switch); adopting forward route ({1:F0}m).",
						LocoId, forwardPath.TotalDistance));
				}
				if (WorkerManager.Instance != null)
				{
					WorkerManager.Instance.ShowToast(
						string.Format("Run-Around aborted on {0} (trailing cars fouling switch). Taking forward route ({1:F0}m) instead.", LocoId, forwardPath.TotalDistance),
						"[AI Worker Alert]",
						10f,
						playWarningSound: true);
				}
				return;
			}

			_runAroundAbortCheckingForward = false;
			if (!string.IsNullOrEmpty(rerouteKey))
			{
				_consumedRerouteKeys.Remove(rerouteKey);
			}
			ReleaseAllConsistHandbrakes();
			if (_runAroundStage != RunAroundStage.None)
			{
				_runAroundStage = RunAroundStage.SecureConsist;
				_runAroundStageTimer = 0f;
				_runAroundBlockedTimer = 0f;
			}
			else if (_reverseShoveStage != ReverseShoveStage.None)
			{
				_runAroundPlan = null;
				_reverseShoveTimer = 0f;
				_reverseShoveBlockedTimer = 0f;
			}
			if (CurrentPath == null && refPath != null)
			{
				CurrentPath = refPath;
				CurrentPathTrackIndex = 0;
				DistanceToDestination = refPath.TotalDistance;
			}
			if (SwitchController.Instance != null)
			{
				SwitchController.Instance.ReleaseAllLocksFor(this);
			}
			SetLockedPullingReverser(pullRev);
			EnterCoPilotStandby(suppressDefaultToast: true);

			if (Main.ModEntry != null && Main.ModEntry.Logger != null)
			{
				Main.ModEntry.Logger.Warning(string.Format("[AIEngineer] Run-Around aborted on '{0}': trailing cars fouling switch and no forward route available. Entered CoPilotStandby.", LocoId));
			}
			if (WorkerManager.Instance != null)
			{
				string hotkey = (IniConfigManager.Instance != null && IniConfigManager.Instance.Economy != null && !string.IsNullOrEmpty(IniConfigManager.Instance.Economy.CoPilotResumeHotkey))
					? IniConfigManager.Instance.Economy.CoPilotResumeHotkey
					: "Ctrl+A";
				WorkerManager.Instance.ShowToast(
					string.Format("Run-Around aborted on {0}: trailing cars fouling switch and no forward route available. Move clear of switches and press [{1}] or use Comms Radio to resume.", LocoId, hotkey),
					"[AI Worker Alert]",
					12f,
					playWarningSound: true);
			}
		}

		private void UpdateReverseShoveProtocol(float dt)
		{
			if (_reverseShovePlan == null || _trainCar == null)
			{
				ClearTurnaroundState();
				return;
			}

			_reverseShoveTimer += dt;
			float shoveRev = ComputeReverserAlongSubPath(_reverseShovePlan.ShovePath, ref _reverseShovePathIndex);

			switch (_reverseShoveStage)
			{
				case ReverseShoveStage.HaltingForShove:
				{
					ApplyTurnaroundDriveControl(shoveRev, 0f, dt, true);
					if (CurrentSpeedKmh < 0.2f && _reverseShoveTimer >= 0.5f)
					{
						_reverseShoveStage = ReverseShoveStage.ShovingToTurnaround;
						_reverseShoveTimer = 0f;
						_reverseShoveBlockedTimer = 0f;
						_reverseShoveStallTimer = 0f;
						_reverseShoveLastProgressPos = _trainCar.transform.position;
						break;
					}
					RaiseTurnaroundBlockedAlertIfNeeded(dt, _reverseShoveTimer >= 15f && CurrentSpeedKmh >= 0.2f, "Reverse shove failed to halt before start");
					break;
				}

				case ReverseShoveStage.ShovingToTurnaround:
				{
					bool switchDenied;
					float unalignedDist;
					AlignUpcomingTurnaroundSwitches(_reverseShovePlan.ShovePath, _reverseShovePathIndex, shoveRev, dt, out switchDenied, out unalignedDist);

					float obsDist;
					bool hasObs = ScanTurnaroundObstacle(_reverseShovePlan.ShovePath, _reverseShovePathIndex, shoveRev, false, out obsDist);
					bool endsInDeadEnd;
					float pathEndDist = GetDistanceToSubPathEndAhead(_reverseShovePlan.ShovePath, _reverseShovePathIndex, shoveRev, out endsInDeadEnd);
					float deadEndDist = endsInDeadEnd ? pathEndDist : float.PositiveInfinity;
					bool blocked = (switchDenied && unalignedDist <= 25f) || (hasObs && obsDist <= 25f);

					// Option B (ReverseShoveToLoop): enforce stop margin before far PostShoveRunAround.RearSwitch so consist doesn't foul < 10m
					float farRearJuncMargin = float.PositiveInfinity;
					if (_reverseShovePlan.EndsInRunAround && _reverseShovePlan.PostShoveRunAround != null && _reverseShovePlan.PostShoveRunAround.RearSwitch != null)
					{
						TrainCar leadC, trailC;
						Bogie leadB, trailB;
						ResolveTurnaroundLeadingAndTrailingCars(shoveRev, out leadC, out leadB, out trailC, out trailB);
						Vector3 leadPos = (leadB != null) ? leadB.transform.position : leadC.transform.position;
						float distToFarJunc = Vector3.Distance(leadPos, _reverseShovePlan.PostShoveRunAround.RearSwitch.position);
						farRearJuncMargin = Mathf.Max(0f, distToFarJunc - 14f);
					}

					if (IsAnyCarOnTrack(_reverseShovePlan.TurnaroundStemTrack))
					{
						_reverseShoveReachedStem = true;
					}

					int stemIdx = (_reverseShovePlan.ShovePath != null && _reverseShovePlan.ShovePath.Tracks != null)
						? _reverseShovePlan.ShovePath.Tracks.IndexOf(_reverseShovePlan.TurnaroundStemTrack)
						: -1;
					List<RailTrack> priorTracks = null;
					if (stemIdx > 0)
					{
						priorTracks = new List<RailTrack>(stemIdx);
						for (int p = 0; p < stemIdx; p++)
						{
							priorTracks.Add(_reverseShovePlan.ShovePath.Tracks[p]);
						}
					}

					bool clearedTurnaround = _reverseShoveReachedStem
						&& IsWholeConsistClearOfSwitch(_reverseShovePlan.TurnaroundSwitch, 22f, priorTracks);

					bool alertBlocked = false;
					string alertReason = null;

					if (clearedTurnaround)
					{
						ApplyTurnaroundDriveControl(shoveRev, 0f, dt, true);
						UpdateTurnaroundStallCheck(dt, false, ref _reverseShoveStallTimer, ref _reverseShoveLastProgressPos);
						if (CurrentSpeedKmh < 0.2f)
						{
							_reverseShoveStage = ReverseShoveStage.AligningAndResuming;
							_reverseShoveTimer = 0f;
							_reverseShoveBlockedTimer = 0f;
							break;
						}
					}
					else if (deadEndDist <= 12f || farRearJuncMargin <= 2f)
					{
						// Reached dead-end buffer or Option B far throat BEFORE clearing TurnaroundSwitch -> halt & alert (never deadlock AligningAndResuming)
						ApplyTurnaroundDriveControl(shoveRev, 0f, dt, true);
						UpdateTurnaroundStallCheck(dt, false, ref _reverseShoveStallTimer, ref _reverseShoveLastProgressPos);
						alertBlocked = (CurrentSpeedKmh < 0.5f);
						alertReason = (farRearJuncMargin <= 2f)
							? "Reverse shove track too short to clear both run-around switches"
							: "Reverse shove reached buffer before clearing turnaround switch";
					}
					else if (blocked)
					{
						ApplyTurnaroundDriveControl(shoveRev, 0f, dt, true);
						UpdateTurnaroundStallCheck(dt, false, ref _reverseShoveStallTimer, ref _reverseShoveLastProgressPos);
						alertBlocked = (CurrentSpeedKmh < 0.5f);
						alertReason = "Reverse shove route obstructed";
					}
					else
					{
						// Strict <= 15 km/h On-Sight Shunting Reverse Shove cap with smooth deceleration ramps
						float targetSpd = _reverseShoveReachedStem ? 7f : 15f;
						float stopMargin = Mathf.Min(
							switchDenied ? Mathf.Max(0f, unalignedDist - 15f) : float.PositiveInfinity,
							Mathf.Min(hasObs ? Mathf.Max(0f, obsDist - 22f) : float.PositiveInfinity,
							Mathf.Min(endsInDeadEnd ? Mathf.Max(0f, deadEndDist - 12f) : Mathf.Max(0f, pathEndDist - 8f), farRearJuncMargin)));
						targetSpd = Mathf.Min(targetSpd, ComputeTurnaroundRampSpeed(stopMargin, targetSpd));
						ApplyTurnaroundDriveControl(shoveRev, targetSpd, dt, true);
						if (UpdateTurnaroundStallCheck(dt, targetSpd > 0.5f, ref _reverseShoveStallTimer, ref _reverseShoveLastProgressPos))
						{
							alertBlocked = true;
							alertReason = "Reverse shove stalled on grade";
						}
					}
					RaiseTurnaroundBlockedAlertIfNeeded(dt, alertBlocked, alertReason);
					break;
				}

				case ReverseShoveStage.AligningAndResuming:
				{
					if (_runAroundAbortCheckingForward)
					{
						StepRunAroundFouledAbort(dt);
						break;
					}
					ApplyTurnaroundDriveControl(_reverseShoveInitialPullingReverser, 0f, dt, true);
					if (CurrentSpeedKmh >= 0.2f) break;

					if (_reverseShovePlan.EndsInRunAround && _reverseShovePlan.PostShoveRunAround != null)
					{
						var postPlan = _reverseShovePlan.PostShoveRunAround;
						List<TrainCar> liveConsist = (_trainCar.trainset != null && _trainCar.trainset.cars != null && _trainCar.trainset.cars.Count > 0)
							? _trainCar.trainset.cars
							: _registeredConsistCars;

						float pullRev = (WorkerManager.Instance != null)
							? (WorkerManager.Instance.IsPullingAlongLocoForward(_trainCar) ? 1f : -1f)
							: _reverseShoveInitialPullingReverser;

						if (!AreConsistBogiesClearOfRunAroundSwitches(liveConsist, postPlan))
						{
							_runAroundPlan = postPlan;
							_runAroundAbortPullRev = pullRev;
							_runAroundAbortCheckingForward = true;
							StepRunAroundFouledAbort(dt);
							break;
						}

						if (!InitiateRunAround(postPlan, pullRev))
						{
							RaiseTurnaroundBlockedAlertIfNeeded(dt, true, "Post-shove run-around could not isolate head-end traction set");
						}
						break;
					}

					if (_reverseShovePlan.TurnaroundSwitch != null && SwitchController.Instance != null)
					{
						if (!SwitchController.Instance.RequestSwitchAlignment(_reverseShovePlan.TurnaroundSwitch, _reverseShovePlan.ForwardBranch, this, true)
							|| !SwitchController.Instance.TryLockSwitch(_reverseShovePlan.TurnaroundSwitch, this, 45f))
						{
							RaiseTurnaroundBlockedAlertIfNeeded(dt, true, "Turnaround switch locked or occupied");
							break;
						}
					}

					int startPathIdx;
					RailPath forwardPath = ResolveTurnaroundDeparturePath(_reverseShovePlan.ForwardDeparturePath, out startPathIdx);
					float pullReverser = _reverseShoveInitialPullingReverser;
					if (forwardPath != null && forwardPath.Edges != null && startPathIdx < forwardPath.Edges.Count && forwardPath.Nodes != null && startPathIdx + 1 < forwardPath.Nodes.Count)
					{
						pullReverser = ComputeTangentReverserForEdge(forwardPath.Edges[startPathIdx], forwardPath.Nodes[startPathIdx], forwardPath.Nodes[startPathIdx + 1]);
					}

					ClearTurnaroundState();
					ResetStaleTurnaroundSensorHolds();

					CurrentPath = forwardPath;
					CurrentPathTrackIndex = startPathIdx;
					if (forwardPath != null)
					{
						DistanceToDestination = forwardPath.TotalDistance;
					}
					SetLockedPullingReverser(pullReverser);
					// CRITICAL INVARIANT [AIE-03, WRK-13]: Hold train air brakes into EngineState.Idle for grade-safe departure
					_commandedThrottle = 0f;
					_rampThrottle = 0f;
					_commandedTrainBrake = 1f;
					_currentTrainBrake = 1f;
					_commandedIndependentBrake = (ConsistCarCount <= 1 && CurrentSpeedKmh < 0.2f) ? 1f : 0f;
					_isOnSightShuntingMode = true;
					_isSelfBlockedShunting = false;
					State = EngineState.Idle;

					var lighting = _trainCar.GetComponent<AILocomotiveLighting>();
					if (lighting != null) lighting.UpdateLightingInstant();

					if (Main.ModEntry != null && Main.ModEntry.Logger != null)
					{
						Main.ModEntry.Logger.Log(string.Format("[AIEngineer] Reverse Shove '{0}' complete! Pulling forward in On-Sight Shunting Mode toward '{1}'.",
							LocoId, DestinationStationName));
					}
					break;
				}
			}
		}

		private bool IsDestinationShoveReceivingBlocked()
		{
			if (_destinationShovePlan == null) return false;
			if (_destinationShovePlan.DestTrack != null && IsWorkerStagingTrackBlocked(_destinationShovePlan.DestTrack))
				return true;
			if (_destinationShovePlan.PullPastStemTrack != null && IsWorkerStagingTrackBlocked(_destinationShovePlan.PullPastStemTrack))
				return true;
			if (_destinationShovePlan.ShovePath != null && _destinationShovePlan.ShovePath.Tracks != null)
			{
				for (int i = 0; i < _destinationShovePlan.ShovePath.Tracks.Count; i++)
				{
					RailTrack trk = _destinationShovePlan.ShovePath.Tracks[i];
					if (trk != null && IsWorkerStagingTrackBlocked(trk))
						return true;
				}
			}
			return false;
		}

		private List<RailTrack> BuildPrePullPastForbiddenTracks()
		{
			if (_destinationShovePlan == null || CurrentPath == null || CurrentPath.Tracks == null || _destinationShovePlan.PullPastStemTrack == null)
				return null;
			int stemIdx = CurrentPath.Tracks.LastIndexOf(_destinationShovePlan.PullPastStemTrack);
			if (stemIdx <= 0) return null;
			var list = new List<RailTrack>(Mathf.Min(stemIdx, 4));
			int start = Mathf.Max(0, stemIdx - 4);
			for (int i = start; i < stemIdx; i++)
			{
				if (CurrentPath.Tracks[i] != null) list.Add(CurrentPath.Tracks[i]);
			}
			return list;
		}

		private List<RailTrack> BuildPreDestEntryForbiddenTracks()
		{
			if (_destinationShovePlan == null || _destinationShovePlan.ShovePath == null || _destinationShovePlan.ShovePath.Tracks == null || _destinationShovePlan.DestTrack == null)
				return null;
			var shoveTracks = _destinationShovePlan.ShovePath.Tracks;
			int destIdx = shoveTracks.Count - 1;
			if (destIdx <= 0) return null;
			var list = new List<RailTrack>(destIdx);
			for (int i = 0; i < destIdx; i++)
			{
				if (shoveTracks[i] != null && shoveTracks[i] != _destinationShovePlan.DestTrack)
					list.Add(shoveTracks[i]);
			}
			return list;
		}

		private bool IsDestinationShovePullPastClear()
		{
			if (_destinationShovePlan == null || _destinationShovePlan.PullPastSwitch == null) return false;
			var prePullPast = BuildPrePullPastForbiddenTracks();
			return IsWholeConsistClearOfSwitch(_destinationShovePlan.PullPastSwitch, 12f, prePullPast);
		}

		private bool AreAllConsistCarsOnTrack(RailTrack targetTrack)
		{
			if (targetTrack == null || _trainCar == null) return false;
			List<TrainCar> cars = (_trainCar.trainset != null && _trainCar.trainset.cars != null && _trainCar.trainset.cars.Count > 0)
				? _trainCar.trainset.cars
				: _registeredConsistCars;
			if (cars == null || cars.Count == 0) return false;
			for (int i = 0; i < cars.Count; i++)
			{
				var c = cars[i];
				if (c == null) continue;
				if (c.FrontBogie == null || c.FrontBogie.track != targetTrack) return false;
				if (c.RearBogie == null || c.RearBogie.track != targetTrack) return false;
			}
			return true;
		}

		private bool IsDestinationShoveConsistParkedCleanly(RailTrack destTrack, Junction destEntrySwitch)
		{
			if (!AreAllConsistCarsOnTrack(destTrack)) return false;
			if (destEntrySwitch != null && !IsWholeConsistClearOfSwitch(destEntrySwitch, 12f, BuildPreDestEntryForbiddenTracks()))
				return false;
			return true;
		}

		private void InitiateDestinationReverseShove()
		{
			if (_destinationShovePlan == null || _destinationShovePlan.ShovePath == null || _trainCar == null)
			{
				ClearDestinationShoveState();
				HasArrivedAtDestination = true;
				EnterTerminusStop();
				return;
			}

			ResetStaleTurnaroundSensorHolds();
			_parkedStateLatched = false;
			IsPermanentlyStalled = false;
			HillStage = HillLaunchStage.None;
			IsHillLaunching = false;
			_isRollbackDetected = false;

			_destinationShovePullingReverser = (_ambientLockedReverser != 0f)
				? _ambientLockedReverser
				: ((_desiredReverser != 0f) ? _desiredReverser : 1f);
			_destinationShoveStage = DestinationShoveStage.HaltingForShove;
			_destinationShoveTimer = 0f;
			_destinationShoveBlockedTimer = 0f;
			_destinationShoveStallTimer = 0f;
			_destinationShoveLastProgressPos = _trainCar.transform.position;
			_destinationShovePathIndex = 0;
			_isOnSightShuntingMode = true;
			_isSelfBlockedShunting = false;
			ClearWorkerApproachStaging();

			if (Main.ModEntry != null && Main.ModEntry.Logger != null)
			{
				Main.ModEntry.Logger.Log(string.Format("[AIEngineer] Starting Destination Reverse Shove on '{0}' -> '{1}' (shove={2:F0}m).",
					LocoId, DestinationTrackName ?? "Destination", _destinationShovePlan.ShoveDistance));
			}
		}

		// CRITICAL INVARIANT [WRK-18]: Bounded <=15 km/h On-Sight Shunting Destination Reverse Shove protocol.
		private void UpdateDestinationReverseShoveProtocol(float dt)
		{
			if (_destinationShovePlan == null || _destinationShovePlan.ShovePath == null || _trainCar == null)
			{
				ClearDestinationShoveState();
				return;
			}

			_destinationShoveTimer += dt;
			float shoveRev = ComputeReverserAlongSubPath(_destinationShovePlan.ShovePath, ref _destinationShovePathIndex);

			switch (_destinationShoveStage)
			{
				case DestinationShoveStage.HaltingForShove:
				{
					ApplyTurnaroundDriveControl(shoveRev, 0f, dt, true);
					if (CurrentSpeedKmh < 0.2f && _destinationShoveTimer >= 0.5f)
					{
						_destinationShoveStage = DestinationShoveStage.ShovingToDestination;
						_destinationShoveTimer = 0f;
						_destinationShoveBlockedTimer = 0f;
						_destinationShoveStallTimer = 0f;
						_destinationShoveLastProgressPos = _trainCar.transform.position;
						break;
					}
					RaiseTurnaroundBlockedAlertIfNeeded(dt, _destinationShoveTimer >= 15f && CurrentSpeedKmh >= 0.2f, "Destination reverse shove failed to halt before shove");
					break;
				}

				case DestinationShoveStage.ShovingToDestination:
				{
					bool switchDenied;
					float unalignedDist;
					AlignUpcomingTurnaroundSwitches(_destinationShovePlan.ShovePath, _destinationShovePathIndex, shoveRev, dt, out switchDenied, out unalignedDist);

					float obsDist;
					bool hasObs = ScanTurnaroundObstacle(_destinationShovePlan.ShovePath, _destinationShovePathIndex, shoveRev, false, out obsDist);
					bool endsInDeadEnd;
					float pathEndDist = GetDistanceToSubPathEndAhead(_destinationShovePlan.ShovePath, _destinationShovePathIndex, shoveRev, out endsInDeadEnd);
					float bufferRem = endsInDeadEnd ? Mathf.Max(0f, pathEndDist - 8.5f) : Mathf.Max(0f, pathEndDist - 6f);
					bool blocked = (switchDenied && unalignedDist <= 25f) || (hasObs && obsDist <= 25f);

					bool allOnDest = AreAllConsistCarsOnTrack(_destinationShovePlan.DestTrack);
					Junction entrySw = _destinationShovePlan.DestEntrySwitch ?? _destinationShovePlan.PullPastSwitch;
					bool clearedDestEntry = allOnDest && IsWholeConsistClearOfSwitch(entrySw, 12f, BuildPreDestEntryForbiddenTracks());

					bool alertBlocked = false;
					string alertReason = null;

					if (clearedDestEntry)
					{
						ApplyTurnaroundDriveControl(shoveRev, 0f, dt, true);
						UpdateTurnaroundStallCheck(dt, false, ref _destinationShoveStallTimer, ref _destinationShoveLastProgressPos);
						if (CurrentSpeedKmh < 0.2f)
						{
							ClearDestinationShoveState();
							HasArrivedAtDestination = true;
							EnterTerminusStop();
							return;
						}
					}
					else if (bufferRem <= 0.5f)
					{
						ApplyTurnaroundDriveControl(shoveRev, 0f, dt, true);
						UpdateTurnaroundStallCheck(dt, false, ref _destinationShoveStallTimer, ref _destinationShoveLastProgressPos);
						alertBlocked = (CurrentSpeedKmh < 0.5f);
						alertReason = "Destination track headroom exhausted before clearing entry switch";
					}
					else if (blocked)
					{
						ApplyTurnaroundDriveControl(shoveRev, 0f, dt, true);
						UpdateTurnaroundStallCheck(dt, false, ref _destinationShoveStallTimer, ref _destinationShoveLastProgressPos);
						alertBlocked = (CurrentSpeedKmh < 0.5f);
						alertReason = "Destination reverse shove route obstructed";
					}
					else
					{
						float targetSpd = allOnDest ? 6f : 15f;
						float distToClearEntry = float.PositiveInfinity;
						if (entrySw != null)
						{
							TrainCar leadC, trailC;
							Bogie leadB, trailB;
							ResolveTurnaroundLeadingAndTrailingCars(shoveRev, out leadC, out leadB, out trailC, out trailB);
							Vector3 trailPos = (trailB != null) ? trailB.transform.position : ((trailC != null) ? trailC.transform.position : _trainCar.transform.position);
							float rawSwDist = Vector3.Distance(trailPos, entrySw.position);
							distToClearEntry = allOnDest ? Mathf.Max(0f, 14f - rawSwDist) : (rawSwDist + 14f);
						}
						float stopMargin = Mathf.Min(
							switchDenied ? Mathf.Max(0f, unalignedDist - 15f) : float.PositiveInfinity,
							Mathf.Min(hasObs ? Mathf.Max(0f, obsDist - 22f) : float.PositiveInfinity,
							Mathf.Min(bufferRem, distToClearEntry)));
						targetSpd = Mathf.Min(targetSpd, ComputeTurnaroundRampSpeed(stopMargin, targetSpd));
						ApplyTurnaroundDriveControl(shoveRev, targetSpd, dt, true);
						if (UpdateTurnaroundStallCheck(dt, targetSpd > 0.5f, ref _destinationShoveStallTimer, ref _destinationShoveLastProgressPos))
						{
							alertBlocked = true;
							alertReason = "Destination reverse shove stalled on grade";
						}
					}
					RaiseTurnaroundBlockedAlertIfNeeded(dt, alertBlocked, alertReason);
					break;
				}
			}
		}

		// =========================================================================
		// Package 6 [WRK-14]: Intermediate Consist Set-Outs (Rear Cut Drop-Offs)
		// =========================================================================

		/// <summary>
		/// Initiates an autonomous rear-cut consist set-out of <paramref name="cutCount"/> trailing cars
		/// on the arrived intermediate Yard Track. Validates head-end traction topology via coupler-chain walk.
		/// </summary>
		public bool InitiateConsistSetOut(int cutCount, RailTrack destTrack)
		{
			if (cutCount <= 0 || _trainCar == null)
			{
				return false;
			}

			RailTrack resolvedTrack;
			bool destFwd;
			bool twoOpen;
			GetDestinationTrackOrientation(out resolvedTrack, out destFwd, out twoOpen);
			RailTrack targetTrack = destTrack ?? resolvedTrack;

			var locoSet = new List<TrainCar>();
			var orderedWagons = new List<TrainCar>();
			Coupler locoUncoupleCoupler;
			Coupler firstWagonCoupler;
			TrainCar tailWagon;
			Coupler tailFreeCoupler;
			if (!TryExtractHeadEndTractionSet(_trainCar, locoSet, orderedWagons, out locoUncoupleCoupler, out firstWagonCoupler, out tailWagon, out tailFreeCoupler))
			{
				if (Main.ModEntry != null && Main.ModEntry.Logger != null)
				{
					Main.ModEntry.Logger.Warning(string.Format("[AIEngineer] Set-out aborted on '{0}': could not isolate contiguous head-end traction set and trailing wagons.", LocoId));
				}
				return false;
			}

			if (orderedWagons.Count < cutCount)
			{
				if (Main.ModEntry != null && Main.ModEntry.Logger != null)
				{
					Main.ModEntry.Logger.Warning(string.Format("[AIEngineer] Set-out aborted on '{0}': requested {1} cars, only {2} trailing wagons available.",
						LocoId, cutCount, orderedWagons.Count));
				}
				return false;
			}

			int keptWagonCount = orderedWagons.Count - cutCount;
			var keptCars = new List<TrainCar>(locoSet.Count + keptWagonCount);
			keptCars.AddRange(locoSet);
			for (int i = 0; i < keptWagonCount; i++)
			{
				keptCars.Add(orderedWagons[i]);
			}

			var droppedCars = new List<TrainCar>(cutCount);
			for (int i = keptWagonCount; i < orderedWagons.Count; i++)
			{
				droppedCars.Add(orderedWagons[i]);
			}

			Coupler keepCoupler = null;
			Coupler dropCoupler = null;
			if (keptWagonCount == 0)
			{
				keepCoupler = locoUncoupleCoupler;
				dropCoupler = firstWagonCoupler;
			}
			else
			{
				TrainCar lastKeptCar = orderedWagons[keptWagonCount - 1];
				TrainCar firstDropCar = orderedWagons[keptWagonCount];
				if (lastKeptCar != null && firstDropCar != null)
				{
					if (lastKeptCar.frontCoupler != null && lastKeptCar.frontCoupler.IsCoupled()
						&& lastKeptCar.frontCoupler.GetCoupled() != null && lastKeptCar.frontCoupler.GetCoupled().train == firstDropCar)
					{
						keepCoupler = lastKeptCar.frontCoupler;
						dropCoupler = lastKeptCar.frontCoupler.GetCoupled();
					}
					else if (lastKeptCar.rearCoupler != null && lastKeptCar.rearCoupler.IsCoupled()
						&& lastKeptCar.rearCoupler.GetCoupled() != null && lastKeptCar.rearCoupler.GetCoupled().train == firstDropCar)
					{
						keepCoupler = lastKeptCar.rearCoupler;
						dropCoupler = lastKeptCar.rearCoupler.GetCoupled();
					}
				}
			}

			if (keepCoupler == null || dropCoupler == null)
			{
				if (Main.ModEntry != null && Main.ModEntry.Logger != null)
				{
					Main.ModEntry.Logger.Warning(string.Format("[AIEngineer] Set-out aborted on '{0}': could not resolve coupler boundary for {1}-car cut.", LocoId, cutCount));
				}
				return false;
			}

			ClearSetOutState();
			_setOutStage = SetOutStage.SecuringCut;
			_setOutRequestedCount = cutCount;
			_setOutStageTimer = 0f;
			_setOutPipeVerifyTimer = 0f;
			_setOutUncoupled = false;
			_setOutClearanceBlockedNotified = false;
			_setOutDestTrack = targetTrack;
			_setOutDestForward = destFwd;
			_setOutKeptCars.AddRange(keptCars);
			_setOutDroppedCars.AddRange(droppedCars);
			_setOutKeepCoupler = keepCoupler;
			_setOutDropCoupler = dropCoupler;

			// CRITICAL INVARIANT [AIE-22, AIE-23, WRK-14]: Unlatch terminal park so UpdatePlayerTakeover & ExecuteControlOutputs run,
			// hold service+independent brakes (never clamping independent brake while moving per [AIE-03]), and arm the 3.0s Co-Pilot grace window.
			_parkedStateLatched = false;
			if (_dm3Controller != null && _dm3Controller.IsDM3)
			{
				_dm3Controller.SetParked(false);
			}
			State = EngineState.Idle;
			TargetSpeedKmh = 0f;
			TargetSpeedMs = 0f;
			_commandedThrottle = 0f;
			_rampThrottle = 0f;
			_currentThrottle = 0f;
			_commandedDynamicBrake = 0f;
			_commandedTrainBrake = 1f;
			_currentTrainBrake = 1f;
			bool stopped = CurrentSpeedKmh < 0.2f;
			_commandedIndependentBrake = stopped ? 1f : 0f;
			_currentIndependentBrake = _commandedIndependentBrake;
			if (_controlsOverrider != null && _controlsOverrider.Handbrake != null)
			{
				_controlsOverrider.Handbrake.Set(0f);
			}
			if (_trainCar.brakeSystem != null)
			{
				_trainCar.brakeSystem.SetHandbrakePosition(0f, true);
			}
			BeginWorkerCoPilotSession();

			if (SwitchController.Instance != null)
			{
				SwitchController.Instance.ReleaseAllLocksFor(this);
			}

			if (Main.ModEntry != null && Main.ModEntry.Logger != null)
			{
				Main.ModEntry.Logger.Log(string.Format("[AIEngineer] Initiated intermediate set-out on '{0}': dropping {1} rear car(s), retaining {2} car(s) on track '{3}'.",
					LocoId, cutCount, keptCars.Count, targetTrack != null ? targetTrack.name : "unknown"));
			}
			return true;
		}

		/// <summary>
		/// Precision Yard Track clearance check: verifies every dropped car bogie rests on the set-out track
		/// and clears both the Yard Track entry switch (7m blade + 35m frog zone) and exit switch blades.
		/// </summary>
		// CRITICAL INVARIANT [WRK-14]: Never uncouple a trailing cut while any dropped car overhangs the approach track or fouls the Yard Track entry/exit switch.
		private bool AreSetOutCarsClearOfTrackSwitches(out string blockReason)
		{
			blockReason = string.Empty;
			if (_setOutDroppedCars.Count == 0)
			{
				return true;
			}

			if (_setOutDestTrack != null)
			{
				for (int i = 0; i < _setOutDroppedCars.Count; i++)
				{
					TrainCar car = _setOutDroppedCars[i];
					if (car == null) continue;
					RailTrack frontTrack = (car.FrontBogie != null) ? car.FrontBogie.track : null;
					RailTrack rearTrack = (car.RearBogie != null) ? car.RearBogie.track : null;
					if (frontTrack != _setOutDestTrack || rearTrack != _setOutDestTrack)
					{
						blockReason = "Set-out cut overhangs entry track — pull forward clear of switch";
						return false;
					}
				}

				Junction entryJunction = _setOutDestForward ? _setOutDestTrack.inJunction : _setOutDestTrack.outJunction;
				Junction exitJunction = _setOutDestForward ? _setOutDestTrack.outJunction : _setOutDestTrack.inJunction;

				if (entryJunction != null)
				{
					TrainCar occCar;
					if (SwitchController.IsSwitchPhysicallyOccupied(entryJunction, out occCar, null)
						&& occCar != null
						&& (_setOutDroppedCars.Contains(occCar) || (_trainCar != null && _trainCar.trainset != null && occCar.trainset == _trainCar.trainset)))
					{
						blockReason = "Set-out cut fouls Yard Track entry switch — nudge forward in Co-Pilot";
						return false;
					}
					Vector3 entryPos = entryJunction.position;
					for (int i = 0; i < _setOutDroppedCars.Count; i++)
					{
						TrainCar car = _setOutDroppedCars[i];
						if (car == null) continue;
						if ((car.FrontBogie != null && Vector3.Distance(car.FrontBogie.transform.position, entryPos) < 10.0f)
							|| (car.RearBogie != null && Vector3.Distance(car.RearBogie.transform.position, entryPos) < 10.0f))
						{
							blockReason = "Set-out cut fouls Yard Track entry switch — nudge forward in Co-Pilot";
							return false;
						}
					}
				}

				if (exitJunction != null)
				{
					Vector3 exitPos = exitJunction.position;
					for (int i = 0; i < _setOutDroppedCars.Count; i++)
					{
						TrainCar car = _setOutDroppedCars[i];
						if (car == null) continue;
						if ((car.FrontBogie != null && Vector3.Distance(car.FrontBogie.transform.position, exitPos) < 10.0f)
							|| (car.RearBogie != null && Vector3.Distance(car.RearBogie.transform.position, exitPos) < 10.0f))
						{
							blockReason = "Set-out cut fouls Yard Track exit switch";
							return false;
						}
					}
				}
			}

			return true;
		}

		private static void ApplyHandbrakesToCars(IList<TrainCar> cars, float position)
		{
			// CRITICAL INVARIANT [WRK-14]: exactly ONE handbrake per cut — the front car (index [0]) only, never a per-car sweep.
			if (cars == null || cars.Count == 0) return;
			TrainCar c = cars[0];
			if (c == null) return;
			if (c.brakeSystem != null)
			{
				c.brakeSystem.SetHandbrakePosition(position, true);
			}
			BaseControlsOverrider ctrl = (c.SimController != null) ? c.SimController.controlsOverrider : c.GetComponent<BaseControlsOverrider>();
			if (ctrl != null && ctrl.Handbrake != null)
			{
				ctrl.Handbrake.Set(position);
			}
		}

		// CRITICAL INVARIANT [WRK-14, AIE-03]: Multi-frame intermediate set-out execution:
		// SecuringCut (verify stopped < 0.2 km/h & clear of switches, apply 100% handbrakes to dropped cut BEFORE uncoupling) ->
		// UncouplingCut (close cocks, disconnect hose/MU, uncouple, verify separation, immediate [WRK-03]/[WRK-04] teardown & lighting refresh) ->
		// VerifyingRetainedPipe (charge retained brake pipe >= 5.80 bar absolute [BE2-safe], then re-secure for intermediate dwell).
		private void UpdateConsistSetOutProtocol(float dt)
		{
			if (_trainCar == null || _setOutStage == SetOutStage.None)
			{
				return;
			}

			TargetSpeedKmh = 0f;
			TargetSpeedMs = 0f;
			_commandedThrottle = 0f;
			_rampThrottle = 0f;
			_commandedDynamicBrake = 0f;

			switch (_setOutStage)
			{
				case SetOutStage.SecuringCut:
				{
					State = (CurrentSpeedKmh < 0.2f) ? EngineState.Idle : EngineState.Braking;
					_commandedTrainBrake = 1f;
					_commandedIndependentBrake = (CurrentSpeedKmh < 0.2f) ? 1f : 0f;

					if (CurrentSpeedKmh >= 0.2f)
					{
						_setOutStageTimer = 0f;
						break;
					}

					// Precision Yard Track clearance check: refuse to uncouple while dropped cut fouls Yard Track switch
					string clearanceReason;
					if (!AreSetOutCarsClearOfTrackSwitches(out clearanceReason))
					{
						_setOutStageTimer = 0f;
						if (!_setOutClearanceBlockedNotified && _workerBlockedAlertCooldown <= 0f)
						{
							_setOutClearanceBlockedNotified = true;
							_hasPendingWorkerBlockedAlert = true;
							_workerBlockedReason = clearanceReason;
							_precalculatedWorkerBypassPath = null;
							_hasPrecalculatedWorkerPassingLoop = false;
							if (WorkerManager.Instance != null)
							{
								WorkerManager.Instance.NotifyWorkerSetOutClearanceBlocked(this, clearanceReason);
							}
						}
						break;
					}

					if (_setOutClearanceBlockedNotified || _hasPendingWorkerBlockedAlert)
					{
						_setOutClearanceBlockedNotified = false;
						ResetWorkerBlockedAlertState(0f);
					}

					// Runaway prevention: one mechanical handbrake (front dropped car) BEFORE releasing coupler
					ApplyHandbrakesToCars(_setOutDroppedCars, 1f);
					_setOutStageTimer += dt;
					if (_setOutStageTimer >= 1.0f)
					{
						_setOutStage = SetOutStage.UncouplingCut;
						_setOutStageTimer = 0f;
					}
					break;
				}

				case SetOutStage.UncouplingCut:
				{
					State = (CurrentSpeedKmh < 0.2f) ? EngineState.Idle : EngineState.Braking;
					_commandedTrainBrake = 1f;
					_commandedIndependentBrake = (CurrentSpeedKmh < 0.2f) ? 1f : 0f;
					if (CurrentSpeedKmh >= 0.2f)
					{
						break;
					}

					ApplyHandbrakesToCars(_setOutDroppedCars, 1f);
					DisconnectCouplerAndHose(_setOutKeepCoupler, _setOutDropCoupler);

					TrainCar firstDropped = (_setOutDroppedCars.Count > 0) ? _setOutDroppedCars[0] : null;
					bool separated = (_setOutKeepCoupler == null || !_setOutKeepCoupler.IsCoupled())
						&& (firstDropped == null || _trainCar.trainset == null || firstDropped.trainset != _trainCar.trainset);
					if (!separated)
					{
						_setOutStageTimer += dt;
						if (_setOutStageTimer >= 5.0f && !_hasPendingWorkerBlockedAlert && _workerBlockedAlertCooldown <= 0f)
						{
							_hasPendingWorkerBlockedAlert = true;
							_workerBlockedReason = "Set-out uncoupling failed";
							_precalculatedWorkerBypassPath = null;
							_hasPrecalculatedWorkerPassingLoop = false;
							if (WorkerManager.Instance != null)
							{
								WorkerManager.Instance.NotifyWorkerSetOutClearanceBlocked(this, _workerBlockedReason);
							}
						}
						break;
					}

					_setOutUncoupled = true;

					// Seal all uncoupled outer angle cocks on the retained consist before verifying pipe pressure
					List<TrainCar> keptList = (_trainCar.trainset != null && _trainCar.trainset.cars != null && _trainCar.trainset.cars.Count > 0)
						? new List<TrainCar>(_trainCar.trainset.cars)
						: new List<TrainCar>(_setOutKeptCars);
					for (int i = 0; i < keptList.Count; i++)
					{
						TrainCar kc = keptList[i];
						if (kc == null) continue;
						if (kc.frontCoupler != null && !kc.frontCoupler.IsCoupled()) kc.frontCoupler.IsCockOpen = false;
						if (kc.rearCoupler != null && !kc.rearCoupler.IsCoupled()) kc.rearCoupler.IsCockOpen = false;
					}

					var droppedCopy = new List<TrainCar>(_setOutDroppedCars);
					RegisterConsistCars(keptList);

					if (WorkerManager.Instance != null)
					{
						WorkerManager.Instance.CompleteConsistSetOutTeardown(this, keptList, droppedCopy);
					}
					else
					{
						for (int i = 0; i < droppedCopy.Count; i++)
						{
							AILocomotiveLighting.CleanupDetachedCarLighting(droppedCopy[i]);
						}
					}

					// Immediately move EOT marker / rear red markers to the new retained tail car
					var lighting = _trainCar.GetComponent<AILocomotiveLighting>();
					if (lighting != null)
					{
						lighting.UpdateLightingInstant();
					}

					_setOutStage = SetOutStage.VerifyingRetainedPipe;
					_setOutStageTimer = 0f;
					_setOutPipeVerifyTimer = 0f;
					break;
				}

				case SetOutStage.VerifyingRetainedPipe:
				{
					_setOutPipeVerifyTimer += dt;
					if (CurrentSpeedKmh >= 0.2f)
					{
						State = EngineState.Braking;
						_commandedTrainBrake = 1f;
						_commandedIndependentBrake = 0f;
						if (_setOutPipeVerifyTimer < 20.0f)
						{
							break;
						}
					}
					else
					{
						State = EngineState.Idle;
						_commandedTrainBrake = 0f;
						_commandedIndependentBrake = 1f;
					}

					// DV BrakeSystem.brakePipePressure is ABSOLUTE bar (1.0..6.0; >= 5.80 absolute ~= 4.80 bar gauge; BE2 has !hasTrainBrake).
					bool hasTrainBrake = (_trainCar.brakeSystem != null && _trainCar.brakeSystem.hasTrainBrake);
					float leadPipe = (_trainCar.brakeSystem != null) ? _trainCar.brakeSystem.brakePipePressure : 6.0f;
					TrainCar newTail = GetConsistTailCar();
					float tailPipe = (newTail != null && newTail.brakeSystem != null) ? newTail.brakeSystem.brakePipePressure : leadPipe;

					bool pipeCharged = !hasTrainBrake
						? (_setOutPipeVerifyTimer >= 1.0f)
						: (_currentTrainBrake <= 0.05f && leadPipe >= 5.80f && tailPipe >= 5.80f && _setOutPipeVerifyTimer >= 2.0f);
					bool chargeTimeout = (_setOutPipeVerifyTimer >= 20.0f);

					if (pipeCharged || chargeTimeout)
					{
						int droppedCount = _setOutDroppedCars.Count;
						int keptCount = (_trainCar.trainset != null && _trainCar.trainset.cars != null)
							? _trainCar.trainset.cars.Count
							: _registeredConsistCars.Count;
						ClearSetOutState();

						State = EngineState.TerminusStop;
						if (!WorkerManager.ShouldKeepEngineRunningOnArrival(this))
						{
							ShutdownEngine();
						}
						if (_controlsOverrider != null)
						{
							if (_controlsOverrider.Brake != null)
							{
								_controlsOverrider.Brake.Set(1f);
							}
							if (_controlsOverrider.IndependentBrake != null && CurrentSpeedKmh < 0.2f)
							{
								_controlsOverrider.IndependentBrake.Set(1f);
							}
						}
						SecureTrainForTerminalStop();

						if (WorkerManager.Instance != null)
						{
							WorkerManager.Instance.OnConsistSetOutFinished(this, droppedCount, keptCount);
						}
					}
					break;
				}
			}
		}

		// CRITICAL INVARIANT [WRK-14]: Cleanly abort an in-progress set-out on CancelTask — secure dropped cars if already separated,
		// or release dropped-cut handbrakes if still coupled so CancelTask does not leave silent wagon handbrakes on a coupled consist.
		public bool AbortSetOutForCancel()
		{
			bool hadUncoupledCut = (_setOutStage != SetOutStage.None && _setOutUncoupled && _setOutDroppedCars.Count > 0);
			if (hadUncoupledCut)
			{
				ApplyHandbrakesToCars(_setOutDroppedCars, 1f);
			}
			else if (_setOutStage == SetOutStage.SecuringCut || _setOutStage == SetOutStage.UncouplingCut)
			{
				ApplyHandbrakesToCars(_setOutDroppedCars, 0f);
			}
			ClearSetOutState();
			if (SwitchController.Instance != null)
			{
				SwitchController.Instance.ReleaseAllLocksFor(this);
			}
			return hadUncoupledCut;
		}

		private void ClearSetOutState()
		{
			_setOutStage = SetOutStage.None;
			_setOutRequestedCount = 0;
			_setOutStageTimer = 0f;
			_setOutPipeVerifyTimer = 0f;
			_setOutUncoupled = false;
			_setOutClearanceBlockedNotified = false;
			_setOutDestTrack = null;
			_setOutDestForward = true;
			_setOutKeptCars.Clear();
			_setOutDroppedCars.Clear();
			_setOutKeepCoupler = null;
			_setOutDropCoupler = null;
		}

		public static bool TryGetSwitchBetweenTracks(RailTrack trackA, RailTrack trackB, out Junction junction, out byte requiredBranch)
		{
			return SignalRegistry.TryGetSwitchBetweenTracks(trackA, trackB, out junction, out requiredBranch);
		}
	}
}
