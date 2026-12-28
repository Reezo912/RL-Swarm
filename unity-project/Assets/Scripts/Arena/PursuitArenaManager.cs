using System.Collections.Generic;
using Unity.MLAgents;
using UnityEngine;
using RLSwarm.Agents;
using RLSwarm.Utils;

namespace RLSwarm.Arena
{
    public enum RadarTrackSource
    {
        NoContact,
        FullIntel,
        FrontalOptical,
        CloseRf,
        BaseRadar,
        PredictedTrack
    }

    /// <summary>
    /// Orchestrates one 3v1 Tactical 3D Urban Counter-UAS Surveillance & Interception district (550x100x550m):
    /// - Team 0 (MA-POCA Interceptors) vs Team 1 (PPO Stealth Intruder)
    /// - Grounded Helipad Protected Zones (1-3 inner-core objectives) with base perimeter radar
    /// - True C-UAS doctrine: Patrol/Surveillance (NO CONTACT) -> First Detection -> Swarm Data-Link Alert -> Coordinated Intercept
    /// - Hybrid C-UAS detection (120deg frontal EO/IR cone + 360deg close RF/acoustic + base radar)
    ///   with damped kinematic track extrapolation and track expiration after prolonged stealth evasion
    /// - Anti-single-file surveillance + lead-pursuit shaping (decayed to 0.0 in Stage 4 for pure zero-sum ELO)
    /// </summary>
    public class PursuitArenaManager : MonoBehaviour
    {
        [Header("Operational Airspace (700x120x700m Open-Sky Software Geofence, Real OSM Multi-District)")]
        public Vector3 arenaSize = new Vector3(700f, 120f, 700f);
        public List<Transform> targetZoneTransforms = new List<Transform>();
        public float protectedZoneRadius = 5.5f;
        public float protectedZoneCenterHeight = 3.5f;
        [Tooltip("Maximum ground-hugging altitude (m) over the Helipad for a kamikaze strike to count as a Breach.")]
        public float protectedZoneBreachHeight = 6.5f;
        public float minSpawnAltitude = 6.0f;
        public float maxSpawnAltitude = 74.0f;

        [Header("Episode & Curriculum Defaults")]
        [Tooltip("Maximum FixedUpdate steps per episode (3000 at 50Hz = 60s for 230-315m stealth approach + dogfight without timeout stalling).")]
        public int maxEpisodeSteps = 3000;
        public int defaultNumBuildings = 44;
        public int defaultNumBridgesAndTunnels = 10;
        public int defaultNumHazardZones = 4;
        public int defaultNumTargetZones = 2;
        public float defaultWindStrength = 3.5f;
        public float defaultSpawnDistanceScale = 1.0f;
        public float defaultCaptureRadius = 3.8f;
        public float defaultIntruderSpeedRatio = 0.76f;
        public float defaultShapingWeight = 0.0f;
        public float defaultOcclusionEnabled = 1f;
        public float defaultBlindStart = 1f;
        public float defaultSensorNoiseScale = 1.0f;
        public int defaultNumVehicles = 48;
        [Range(0f, 1f)]
        [Tooltip("Sim-to-Real realism scale (0=ideal physics/comms, 1=full PX4 latency, dynamics DR, LiDAR noise, downwash & datalink drops).")]
        public float defaultSimToRealScale = 1.0f;

        [Header("C-UAS Hybrid Detection, Surveillance & Data-Link Alert")]
        [Tooltip("Long-range frontal EO/IR optical cone range on each interceptor (m).")]
        public float frontalRadarRange = 175.0f;
        [Tooltip("Half-angle of the frontal EO/IR cone (60 deg = 120 deg full FOV).")]
        public float frontalRadarHalfAngleDeg = 60.0f;
        [Tooltip("360deg close-range RF/acoustic detection range with LOS (m).")]
        public float closeRfRange = 45.0f;
        [Tooltip("360deg near-field RF/acoustic alert even around building corners (m).")]
        public float closeRfThroughWallRange = 24.0f;
        [Tooltip("Perimeter radar range centered on each active Protected Zone with LOS (m).")]
        public float baseRadarRange = 145.0f;
        [Tooltip("Velocity decay time constant (s) for kinematic track prediction when occluded.")]
        public float trackVelocityDecayTau = 1.6f;
        [Tooltip("Seconds without LOS before the swarm loses track and returns to NO CONTACT search.")]
        public float trackLossTimeoutSeconds = 7.5f;
        [Tooltip("Realistic frontal FPV optical camera detection range for the Intruder in LOS (m).")]
        public float intruderVisualRange = 80.0f;
        [Tooltip("Half-angle of the Intruder frontal FPV camera FOV (60 deg = 120 deg full cone).")]
        public float intruderFpvHalfAngleDeg = 60.0f;
        [Tooltip("Short-range 360deg passive RF/acoustic proximity warning range for the Intruder (bearing/distance only, no velocity) (m).")]
        public float intruderCloseRfRange = 18.0f;

        [Header("Jamming & Penalties")]
        public float jammingKillTime = 2.5f;
        public float jammingCooldownTime = 1.8f;
        public float jammingStepPenalty = -0.004f;
        public float interceptorCrashPenalty = -0.80f;
        public float interceptorCrashGroupPenalty = -0.20f;
        [Tooltip("Radar noise multiplier while an agent is inside a Jamming zone.")]
        public float jammingNoiseMultiplier = 2.5f;

        [Header("Real OSM Multi-District Library")]
        public List<OsmDistrictInstance> osmDistricts = new List<OsmDistrictInstance>();
        [Tooltip("Enable in Cesium Photogrammetry Showcase: hides extruded OSM visual meshes while keeping exact footprints & helipad plazas for zero-collision spawns.")]
        public bool hideOsmVisualMeshes = false;

        public event System.Action<string> OnCityChanged;

        [Header("Scene References")]
        public ProceduralCityGenerator cityGenerator;
        public ArenaEnvironmentEffects environmentEffects;
        public UrbanTrafficManager trafficManager;
        public IntruderAgent intruderAgent;
        public List<InterceptorAgent> interceptorAgents = new List<InterceptorAgent>();
        public LayerMask obstacleLayerMask = ~0;

        [Header("Optional Visual Intel Feedback (Demo/Editor)")]
        public Transform lastKnownGhostMarker;
        public LineRenderer radioLinkLine;
        public LineRenderer targetLockLine;

        private SimpleMultiAgentGroup _interceptorGroup;
        private readonly List<Vector3> _activeTargetPositions = new List<Vector3>();
        private OsmDistrictInstance _activeOsmDistrict;
        private int _forcedOsmIndex = -1;

        private int _stepCount;
        private int _losStepsCount;
        private int _interceptorCrashesThisEpisode;
        private bool _episodeEnding;
        private bool _simulationPaused;
        private string _pauseReason = "";
        private bool _suppressCityChangedEvent;

        // Curriculum parameters resolved at episode start
        private int _activeNumBuildings;
        private int _activeNumBridgesAndTunnels;
        private int _activeNumHazards;
        private int _activeNumTargetZones;
        private float _activeWindStrength;
        private float _spawnDistanceScale;
        private float _captureRadius;
        private float _intruderSpeedRatio;
        private float _shapingWeight;
        private bool _occlusionEnabled;
        private bool _blindStart;
        private float _sensorNoiseScale;
        private int _activeNumVehicles;
        private float _currentTrafficClutter;
        private float _simToRealScale;
        // Evaluation-only EnvironmentParameters (defaults preserve exact training contract):
        //   district_split: 0 = train cities only (default), 1 = zero-shot hold-out eval cities only, 2 = all cities
        //   safety_shield_enabled: -1 = keep scene/[B] setting (default), 0 = force OFF (Pure RL), 1 = force ON
        //   active_interceptors: number of active defenders (default 4; set 3 for 3v1 degraded-swarm evaluation)
        private int _districtSplit;
        private int _safetyShieldOverride = -1;
        private int _activeInterceptors = MaxTrackedInterceptors;

        // Sim-to-Real Point 1: Swarm Data-Link ring-buffer (40-200ms latency + mesh packet drops, zero GC)
        private const int DatalinkHistoryLen = 16;
        private const int MaxTrackedInterceptors = 4;
        private const int MaxTrackedHazards = 16;

        private struct TeamTrackSnapshot
        {
            public Vector3 pos;
            public Vector3 vel;
            public bool hasLos;
            public bool trackValid;
            public float ageSteps;
        }

        private struct MateTelemetrySnapshot
        {
            public Vector3 pos;
            public Vector3 vel;
            public bool active;
        }

        private readonly TeamTrackSnapshot[] _trackHistory = new TeamTrackSnapshot[DatalinkHistoryLen];
        private readonly MateTelemetrySnapshot[,] _mateHistory = new MateTelemetrySnapshot[DatalinkHistoryLen, MaxTrackedInterceptors];
        private readonly int[] _dlDelaySteps = new int[MaxTrackedInterceptors];
        private readonly TeamTrackSnapshot[] _cachedTrack = new TeamTrackSnapshot[MaxTrackedInterceptors];
        private readonly float[] _cachedTrackDropSteps = new float[MaxTrackedInterceptors];
        private readonly MateTelemetrySnapshot[,] _cachedMate = new MateTelemetrySnapshot[MaxTrackedInterceptors, MaxTrackedInterceptors];
        private int _dlHead;

        // Sim-to-Real Point 4: Time-correlated Ornstein-Uhlenbeck radar drift + transient multipath/clutter glitches
        private Vector3 _ouPosDrift;
        private Vector3 _ouVelDrift;
        private Vector3 _trackerGlitchOffset;
        private int _trackerGlitchStepsRemaining;

        // Sim-to-Real Point 3: Discovered-only EW Jamming zones (no omniscient hidden-emitter knowledge)
        private readonly bool[] _hazardDiscoveredByInterceptors = new bool[MaxTrackedHazards];
        private readonly bool[] _hazardDiscoveredByIntruder = new bool[MaxTrackedHazards];
        private readonly DroneAgentBase[] _allDronesScratch = new DroneAgentBase[MaxTrackedInterceptors + 1];

        // Shaping trackers (meters & per-phase auxiliary caps so early patrol/approach never starves late intercept/juke/dive)
        private float _prevNearestInterceptorDist;
        private readonly float[] _prevInterceptorDist = new float[MaxTrackedInterceptors];
        private float _prevIntruderNearestTargetDist;
        private float _episodeInterPatrolAux;
        private float _episodeInterInterceptAux;
        private float _episodeIntrApproachAux;
        private float _episodeIntrJukeAux;
        private float _episodeIntrDiveAux;
        private bool _trackBreakRewarded;
        private int _effectiveMaxEpisodeSteps = 3000;

        // Shared team C-UAS track (NO CONTACT patrol -> Swarm Data-Link Alert -> live / coasting track)
        private Vector3 _sharedIntruderPos;
        private Vector3 _sharedIntruderVel;
        private float _sharedIntelAgeSteps;
        private bool _teamTrackActive;
        private bool _everDetectedThisEpisode;
        private int _firstDetectionStep = -1;
        private int _detectingInterceptorIndex = -1;
        private bool _anyInterceptorHasLos;
        private RadarTrackSource _activeTrackSource = RadarTrackSource.NoContact;
        private Vector3 _lockOriginWorld;
        private bool _hasLockOrigin;

        // Cooperative tactical metrics accumulators (sampled at 5 Hz)
        private float _flankAngleSum;
        private float _closeFlankAngleSum;
        private int _closeFlankSamples;
        private float _spreadSum;
        private float _thrustUsageSum;
        private int _tacticalSamples;
        private float _latestFlankAngleDeg;
        private float _latestInterceptorSpread;
        private float _latestMeanThrust;

        // Session outcome counters (for Demo HUD / live inspection)
        public int SessionCaptures { get; private set; }
        public int SessionBreaches { get; private set; }
        public int SessionIntruderCrashes { get; private set; }
        public int SessionIntruderJammed { get; private set; }
        public int SessionAllInterceptorsCrashed { get; private set; }
        public int SessionTimeouts { get; private set; }

        public Vector3 ArenaCenterWorld => transform.position + new Vector3(0f, arenaSize.y * 0.5f, 0f);
        public float ArenaDiagonal => arenaSize.magnitude;
        public IReadOnlyList<Vector3> ActiveTargetZonePositions => _activeTargetPositions;
        public Vector3 ProtectedZoneWorldPos => _activeTargetPositions.Count > 0
            ? _activeTargetPositions[0]
            : transform.position + new Vector3(0f, protectedZoneCenterHeight, 0f);

        public float ReferenceMaxSpeed
        {
            get
            {
                float interMax = (interceptorAgents != null && interceptorAgents.Count > 0 && interceptorAgents[0] != null && interceptorAgents[0].droneController != null)
                    ? interceptorAgents[0].droneController.config.maxHorizontalSpeed
                    : 17.5f;
                float intrMax = intruderAgent != null && intruderAgent.droneController != null
                    ? Mathf.Max(interMax * Mathf.Max(0.5f, _intruderSpeedRatio), intruderAgent.droneController.config.maxHorizontalSpeed)
                    : 17.5f;
                return Mathf.Max(18f, interMax, intrMax);
            }
        }

        public float NormalizedRemainingTime => Mathf.Clamp01(1f - (float)_stepCount / Mathf.Max(1, _effectiveMaxEpisodeSteps));
        public float ActiveSensorNoiseScale => _sensorNoiseScale;
        public float ActiveShapingWeight => _shapingWeight;
        public float ActiveSimToRealScale => _simToRealScale;
        public bool OcclusionEnabled => _occlusionEnabled;
        public bool BlindStartEnabled => _blindStart;
        public bool TeamTrackActive => _teamTrackActive;
        public bool EverDetectedThisEpisode => _everDetectedThisEpisode;
        public int DetectingInterceptorIndex => _detectingInterceptorIndex;
        public bool AnyInterceptorHasLos => _anyInterceptorHasLos;
        public RadarTrackSource ActiveTrackSource => _activeTrackSource;
        public Vector3 ProtectedCentroidWorld => ComputeTargetCentroid();

        public int GetInterceptorSlotIndex(InterceptorAgent agent)
        {
            if (agent == null || interceptorAgents == null) return 0;
            for (int i = 0; i < interceptorAgents.Count; i++)
            {
                if (interceptorAgents[i] == agent) return i;
            }
            return 0;
        }
        public int EpisodeStepCount => _stepCount;
        public int ActiveTrafficVehicleCount => trafficManager != null ? trafficManager.ActiveVehicleCount : 0;
        public float CurrentTrafficClutter => _currentTrafficClutter;
        public bool SimulationPaused => _simulationPaused;
        public string PauseReason => _pauseReason;

        /// <summary>
        /// Freezes drone physics and the episode clock without altering Time.timeScale
        /// (so Cesium 3D Tiles and SpectatorCamera continue updating at full speed while streaming).
        /// </summary>
        public void SetSimulationPaused(bool paused, string reason = "")
        {
            _simulationPaused = paused;
            _pauseReason = paused ? (reason ?? "") : "";
            ApplySimulationPauseToDrones(paused);
        }

        /// <summary>
        /// Restarts the episode from T+00.0s on the currently loaded city without firing OnCityChanged.
        /// </summary>
        public void RestartEpisodeKeepCurrentCity()
        {
            if (_activeOsmDistrict != null && osmDistricts != null)
            {
                int idx = osmDistricts.IndexOf(_activeOsmDistrict);
                if (idx >= 0) _forcedOsmIndex = idx;
            }
            _suppressCityChangedEvent = true;
            try
            {
                ResetArena();
            }
            finally
            {
                _suppressCityChangedEvent = false;
            }
        }

        private void ApplySimulationPauseToDrones(bool paused)
        {
            if (intruderAgent != null && intruderAgent.droneController != null)
            {
                Rigidbody rb = intruderAgent.droneController.Body;
                if (!paused) rb.isKinematic = false;
                else
                {
#if UNITY_6000_0_OR_NEWER
                    if (!rb.isKinematic) rb.linearVelocity = Vector3.zero;
#else
                    if (!rb.isKinematic) rb.velocity = Vector3.zero;
#endif
                    if (!rb.isKinematic) rb.angularVelocity = Vector3.zero;
                    rb.isKinematic = true;
                }
            }

            if (interceptorAgents != null)
            {
                for (int i = 0; i < interceptorAgents.Count; i++)
                {
                    InterceptorAgent a = interceptorAgents[i];
                    if (a == null || a.droneController == null) continue;
                    Rigidbody rb = a.droneController.Body;
                    if (!paused) rb.isKinematic = false;
                    else
                    {
#if UNITY_6000_0_OR_NEWER
                        if (!rb.isKinematic) rb.linearVelocity = Vector3.zero;
#else
                        if (!rb.isKinematic) rb.velocity = Vector3.zero;
#endif
                        if (!rb.isKinematic) rb.angularVelocity = Vector3.zero;
                        rb.isKinematic = true;
                    }
                }
            }
        }
        public float ActiveWindStrength => _activeWindStrength;
        public float LatestFlankAngleDeg => _latestFlankAngleDeg;
        public float LatestInterceptorSpread => _latestInterceptorSpread;
        public float LatestMeanThrust => _latestMeanThrust;
        public OsmDistrictInstance ActiveOsmDistrict => _activeOsmDistrict;
        public bool UsingRealOsmCities => osmDistricts != null && osmDistricts.Count > 0;
        public string ActiveCityDisplayName => _activeOsmDistrict != null
            ? _activeOsmDistrict.displayName
            : "Procedural District";

        /// <summary>
        /// Cycles live to the next real OpenStreetMap city (bound to [N] in PursuitDemo.unity).
        /// </summary>
        public void CycleNextDemoCity()
        {
            if (osmDistricts == null || osmDistricts.Count == 0) return;
            int current = _activeOsmDistrict != null ? osmDistricts.IndexOf(_activeOsmDistrict) : -1;
            _forcedOsmIndex = (current + 1) % osmDistricts.Count;
            ResetArena();
        }

        private void Start()
        {
            _interceptorGroup = new SimpleMultiAgentGroup();

            int obstacleLayer = LayerMask.NameToLayer("Obstacle");
            if (obstacleLayer >= 0)
            {
                obstacleLayerMask = 1 << obstacleLayer;
            }

            EnsureOsmDistrictListPopulated();

            if (intruderAgent != null) intruderAgent.arena = this;
            for (int i = 0; i < interceptorAgents.Count; i++)
            {
                if (interceptorAgents[i] != null) interceptorAgents[i].arena = this;
            }

            ResetArena();
        }

        private void EnsureOsmDistrictListPopulated()
        {
            if (osmDistricts == null) osmDistricts = new List<OsmDistrictInstance>();
            for (int i = osmDistricts.Count - 1; i >= 0; i--)
            {
                if (osmDistricts[i] == null) osmDistricts.RemoveAt(i);
            }

            if (osmDistricts.Count == 0)
            {
                var found = GetComponentsInChildren<OsmDistrictInstance>(includeInactive: true);
                if (found != null && found.Length > 0)
                {
                    osmDistricts.AddRange(found);
                }
            }
        }

        private void OnDestroy()
        {
            _interceptorGroup?.Dispose();
        }

        public void ResetArena()
        {
            _episodeEnding = false;
            _stepCount = 0;
            _losStepsCount = 0;
            _interceptorCrashesThisEpisode = 0;
            _episodeInterPatrolAux = 0f;
            _episodeInterInterceptAux = 0f;
            _episodeIntrApproachAux = 0f;
            _episodeIntrJukeAux = 0f;
            _episodeIntrDiveAux = 0f;
            _trackBreakRewarded = false;
            _flankAngleSum = 0f;
            _closeFlankAngleSum = 0f;
            _closeFlankSamples = 0;
            _spreadSum = 0f;
            _thrustUsageSum = 0f;
            _tacticalSamples = 0;
            _latestFlankAngleDeg = 0f;
            _latestInterceptorSpread = 0f;
            _latestMeanThrust = 0.4f;

            ReadCurriculumParameters();

            // 1. Activate a real OpenStreetMap district (random city + random 0/90/180/270 deg rotation to prevent route memorization),
            //    or fall back to the procedural generator if no OSM districts are attached.
            if (UsingRealOsmCities)
            {
                SelectActiveOsmDistrict();
                if (cityGenerator != null)
                {
                    cityGenerator.Generate(0, 0, arenaSize, _activeTargetPositions);
                }
                PlaceTargetZones(_activeNumTargetZones);
            }
            else
            {
                _activeOsmDistrict = null;
                PlaceTargetZones(_activeNumTargetZones);
                if (cityGenerator != null)
                {
                    cityGenerator.Generate(_activeNumBuildings, _activeNumBridgesAndTunnels, arenaSize, _activeTargetPositions);
                }
            }

            // 2. Configure wind/turbulence and grounded EW Jamming towers clear of real buildings.
            if (environmentEffects != null)
            {
                environmentEffects.ResetEffects(_activeWindStrength, _activeNumHazards, arenaSize, _activeTargetPositions, cityGenerator, _activeOsmDistrict);
            }

            // 2b. Reset moving urban vehicle traffic along real OSM avenues (visual + LiDAR obstacles + Doppler clutter).
            _currentTrafficClutter = 0f;
            if (trafficManager != null)
            {
                trafficManager.ResetTraffic(_activeNumVehicles, _activeOsmDistrict, arenaSize, hugCesiumTerrain: hideOsmVisualMeshes);
                Physics.SyncTransforms();
            }

            // 3. Spawn Intruder (Rogue) outside the defensive perimeter: 30-48m in Stage 1 warmup -> 230-315m deep outer approach.
            Vector3 anchorCenter = ComputeTargetCentroid();
            float scale = Mathf.Clamp01(_spawnDistanceScale);
            // Short, high-density episodes in Stage 1 (19s) scaling up to 60s for 315m stealth infiltration + dogfight.
            _effectiveMaxEpisodeSteps = Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(950f, maxEpisodeSteps, scale)), 850, maxEpisodeSteps);
            float minIntruderDist = Mathf.Lerp(30.0f, 230.0f, scale);
            float maxIntruderDist = Mathf.Lerp(48.0f, 315.0f, scale);
            Vector3 intruderPos = FindClearIntruderSpawn(anchorCenter, minIntruderDist, maxIntruderDist, preferLowStealth: scale >= 0.65f);
            Vector3 nearestTargetToIntruder = GetNearestActiveTargetZoneWorldPos(intruderPos);
            Quaternion intruderRot = Quaternion.LookRotation(HorizontalDir(nearestTargetToIntruder - intruderPos), Vector3.up);

            int aglMask = obstacleLayerMask | (1 << 0);

            if (intruderAgent != null)
            {
                intruderAgent.gameObject.SetActive(true);
                intruderAgent.JammingExposure = 0f;
                float baseInterceptorSpeed = interceptorAgents.Count > 0 && interceptorAgents[0] != null
                    ? interceptorAgents[0].droneController.config.maxHorizontalSpeed
                    : 13f;
                float targetIntruderSpeed = baseInterceptorSpeed * _intruderSpeedRatio;
                float multiplier = targetIntruderSpeed / Mathf.Max(1f, intruderAgent.droneController.config.maxHorizontalSpeed);
                intruderAgent.droneController.SetAglLayerMask(aglMask);
                intruderAgent.droneController.SetSpeedMultiplier(multiplier);
                intruderAgent.droneController.ResetState(intruderPos, intruderRot, _simToRealScale);
            }

            // 5. Spawn 3 Interceptors close to the protected Helipads (10-38m defensive ring) so they launch into active mobile patrol.
            int totalInterceptors = interceptorAgents.Count;
            int activeCount = Mathf.Clamp(_activeInterceptors, 1, Mathf.Max(1, totalInterceptors));
            float baseAngle = Random.Range(0f, 360f);
            float minInterDistFromIntruder = Mathf.Lerp(16.0f, 80.0f, scale);
            float guardMinR = Mathf.Lerp(10.0f, 15.0f, scale);
            float guardMaxR = Mathf.Lerp(18.0f, 28.0f, scale);
            bool startBlind = _occlusionEnabled && _blindStart;

            if (_safetyShieldOverride >= 0 && intruderAgent != null && intruderAgent.safetyShield != null)
            {
                intruderAgent.safetyShield.enableSafetyShield = _safetyShieldOverride > 0;
            }

            var spawnedPositions = new List<Vector3>(activeCount + 1) { intruderPos };

            for (int i = 0; i < totalInterceptors; i++)
            {
                InterceptorAgent agent = interceptorAgents[i];
                if (agent == null) continue;

                if (_safetyShieldOverride >= 0 && agent.safetyShield != null)
                {
                    agent.safetyShield.enableSafetyShield = _safetyShieldOverride > 0;
                }

                if (i >= activeCount)
                {
                    agent.gameObject.SetActive(false);
                    continue;
                }

                Vector3 guardAnchor = _activeTargetPositions.Count > 0
                    ? _activeTargetPositions[i % _activeTargetPositions.Count]
                    : anchorCenter;

                float angleDeg = baseAngle + (360f / Mathf.Max(1, activeCount)) * i + Random.Range(-18f, 18f);
                Vector3 spawnPos = FindClearGuardSpawn(guardAnchor, angleDeg, guardMinR, guardMaxR, intruderPos, minInterDistFromIntruder, spawnedPositions);
                spawnedPositions.Add(spawnPos);
                // In blind C-UAS surveillance mode, defenders face OUTWARD covering their 120deg sector (no spoiler orientation!)
                Vector3 facingDir = startBlind
                    ? HorizontalDir(spawnPos - guardAnchor)
                    : HorizontalDir(intruderPos - spawnPos);
                Quaternion spawnRot = Quaternion.LookRotation(facingDir, Vector3.up);

                agent.gameObject.SetActive(true);
                agent.JammingExposure = 0f;
                agent.droneController.SetAglLayerMask(aglMask);
                agent.droneController.SetSpeedMultiplier(1.0f);
                agent.droneController.ResetState(spawnPos, spawnRot, _simToRealScale);
                _interceptorGroup.RegisterAgent(agent);
            }

            if (startBlind)
            {
                // True C-UAS doctrine: patrol starts with NO CONTACT until a defender or base radar spots the Rogue!
                _teamTrackActive = false;
                _everDetectedThisEpisode = false;
                _firstDetectionStep = -1;
                _detectingInterceptorIndex = -1;
                _sharedIntruderPos = anchorCenter;
                _sharedIntruderVel = Vector3.zero;
                _sharedIntelAgeSteps = 999f;
                _anyInterceptorHasLos = false;
                _activeTrackSource = RadarTrackSource.NoContact;
                _hasLockOrigin = false;
            }
            else
            {
                _teamTrackActive = true;
                _everDetectedThisEpisode = true;
                _firstDetectionStep = 0;
                _detectingInterceptorIndex = 0;
                _sharedIntruderPos = intruderPos;
                _sharedIntruderVel = Vector3.zero;
                _sharedIntelAgeSteps = 0f;
                _anyInterceptorHasLos = true;
                _activeTrackSource = _occlusionEnabled ? RadarTrackSource.FrontalOptical : RadarTrackSource.FullIntel;
                _hasLockOrigin = false;
            }

            ResetSimToRealEpisodeState();

            _prevNearestInterceptorDist = ComputeNearestInterceptorDistance();
            SnapshotPerInterceptorDistances();
            _prevIntruderNearestTargetDist = ComputeIntruderNearestTargetDistance();
            UpdateVisualIntelFeedback();
            if (_simulationPaused)
            {
                ApplySimulationPauseToDrones(true);
            }
        }

        private void SelectActiveOsmDistrict()
        {
            OsmDistrictInstance prevDistrict = _activeOsmDistrict;
            for (int i = 0; i < osmDistricts.Count; i++)
            {
                if (osmDistricts[i] != null) osmDistricts[i].gameObject.SetActive(false);
            }

            int chosenIdx;
            bool wasForced = _forcedOsmIndex >= 0 && _forcedOsmIndex < osmDistricts.Count;
            if (wasForced)
            {
                chosenIdx = _forcedOsmIndex;
                _forcedOsmIndex = -1;
            }
            else if (hideOsmVisualMeshes && prevDistrict != null)
            {
                // Keep the currently streamed Cesium 3D Tiles city across episodes until the user presses [N]
                int curIdx = osmDistricts.IndexOf(prevDistrict);
                chosenIdx = curIdx >= 0 ? curIdx : 0;
            }
            else if (hideOsmVisualMeshes)
            {
                // Start Cesium showcase on index 0 (Madrid Atocha) matching the scene's initial CesiumGeoreference origin
                chosenIdx = 0;
            }
            else
            {
                // Stage 1 curriculum (low requested building count): favor difficulty 1-2 open cities first
                int maxDiff = _activeNumBuildings <= 22 ? 2 : 3;
                var candidates = new List<int>(osmDistricts.Count);
                for (int i = 0; i < osmDistricts.Count; i++)
                {
                    OsmDistrictInstance d = osmDistricts[i];
                    if (d == null) continue;
                    bool matchesSplit = _districtSplit == 2 ||
                                        (_districtSplit == 1 ? d.isHoldoutEval : !d.isHoldoutEval);
                    if (matchesSplit && d.difficulty <= maxDiff)
                    {
                        candidates.Add(i);
                    }
                }
                if (candidates.Count == 0)
                {
                    for (int i = 0; i < osmDistricts.Count; i++)
                    {
                        OsmDistrictInstance d = osmDistricts[i];
                        if (d == null) continue;
                        bool matchesSplit = _districtSplit == 2 ||
                                            (_districtSplit == 1 ? d.isHoldoutEval : !d.isHoldoutEval);
                        if (matchesSplit) candidates.Add(i);
                    }
                }
                if (candidates.Count == 0)
                {
                    for (int i = 0; i < osmDistricts.Count; i++)
                    {
                        if (osmDistricts[i] != null) candidates.Add(i);
                    }
                }
                chosenIdx = candidates.Count > 0 ? candidates[Random.Range(0, candidates.Count)] : 0;
            }

            _activeOsmDistrict = osmDistricts[chosenIdx];
            if (_activeOsmDistrict != null)
            {
                // Random 0/90/180/270 deg rotation yields 32 distinct real urban configurations (0 deg when user presses [N])
                float yaw = wasForced ? 0f : Random.Range(0, 4) * 90f;
                // Keep north-up (0 deg) when paired with Cesium real-world photogrammetry so buildings match Google 3D Tiles 1:1
                if (hideOsmVisualMeshes) yaw = 0f;

                _activeOsmDistrict.transform.localPosition = Vector3.zero;
                _activeOsmDistrict.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);
                _activeOsmDistrict.gameObject.SetActive(true);

                if (hideOsmVisualMeshes)
                {
                    var rends = _activeOsmDistrict.GetComponentsInChildren<Renderer>(includeInactive: true);
                    for (int r = 0; r < rends.Length; r++) rends[r].enabled = false;
                    // Disable OSM box colliders so drones collide strictly with real Cesium 3D Tiles (no ghost invisible walls)
                    var cols = _activeOsmDistrict.GetComponentsInChildren<Collider>(includeInactive: true);
                    for (int c = 0; c < cols.Length; c++) cols[c].enabled = false;
                    if (_activeOsmDistrict.visualPropsRoot != null) _activeOsmDistrict.visualPropsRoot.SetActive(false);
                }

                Physics.SyncTransforms();
                bool cityChanged = _activeOsmDistrict != prevDistrict;
                if (!_suppressCityChangedEvent && (!hideOsmVisualMeshes || cityChanged))
                {
                    OnCityChanged?.Invoke(_activeOsmDistrict.districtId);
                }
            }
        }

        private void ReadCurriculumParameters()
        {
            if (Academy.IsInitialized)
            {
                var p = Academy.Instance.EnvironmentParameters;
                _activeNumBuildings = Mathf.RoundToInt(p.GetWithDefault("num_buildings", defaultNumBuildings));
                _activeNumBridgesAndTunnels = Mathf.RoundToInt(p.GetWithDefault("num_bridges_tunnels", defaultNumBridgesAndTunnels));
                _activeNumHazards = Mathf.RoundToInt(p.GetWithDefault("num_hazard_zones", defaultNumHazardZones));
                _activeNumTargetZones = Mathf.Clamp(Mathf.RoundToInt(p.GetWithDefault("num_target_zones", defaultNumTargetZones)), 1, Mathf.Max(1, targetZoneTransforms.Count));
                _activeWindStrength = p.GetWithDefault("wind_strength", defaultWindStrength);
                _spawnDistanceScale = p.GetWithDefault("spawn_distance_scale", defaultSpawnDistanceScale);
                _captureRadius = p.GetWithDefault("capture_radius", defaultCaptureRadius);
                _intruderSpeedRatio = p.GetWithDefault("intruder_speed_ratio", defaultIntruderSpeedRatio);
                _shapingWeight = p.GetWithDefault("shaping_weight", defaultShapingWeight);
                _occlusionEnabled = p.GetWithDefault("occlusion_enabled", defaultOcclusionEnabled) >= 0.5f;
                _blindStart = p.GetWithDefault("blind_start", defaultBlindStart) >= 0.5f;
                _sensorNoiseScale = Mathf.Clamp(p.GetWithDefault("sensor_noise_scale", defaultSensorNoiseScale), 0f, 2f);
                _activeNumVehicles = Mathf.Clamp(Mathf.RoundToInt(p.GetWithDefault("num_vehicles", defaultNumVehicles)), 0, (trafficManager != null ? trafficManager.maxVehiclePool : 112));
                _simToRealScale = Mathf.Clamp01(p.GetWithDefault("sim_to_real_scale", defaultSimToRealScale));
                _districtSplit = Mathf.Clamp(Mathf.RoundToInt(p.GetWithDefault("district_split", 0f)), 0, 2);
                _safetyShieldOverride = Mathf.RoundToInt(p.GetWithDefault("safety_shield_enabled", -1f));
                int maxInter = interceptorAgents != null && interceptorAgents.Count > 0 ? interceptorAgents.Count : MaxTrackedInterceptors;
                _activeInterceptors = Mathf.Clamp(Mathf.RoundToInt(p.GetWithDefault("active_interceptors", maxInter)), 1, maxInter);
            }
            else
            {
                _activeNumBuildings = defaultNumBuildings;
                _activeNumBridgesAndTunnels = defaultNumBridgesAndTunnels;
                _activeNumHazards = defaultNumHazardZones;
                _activeNumTargetZones = Mathf.Clamp(defaultNumTargetZones, 1, Mathf.Max(1, targetZoneTransforms.Count));
                _activeWindStrength = defaultWindStrength;
                _spawnDistanceScale = defaultSpawnDistanceScale;
                _captureRadius = defaultCaptureRadius;
                _intruderSpeedRatio = defaultIntruderSpeedRatio;
                _shapingWeight = defaultShapingWeight;
                _occlusionEnabled = defaultOcclusionEnabled >= 0.5f;
                _blindStart = defaultBlindStart >= 0.5f;
                _sensorNoiseScale = Mathf.Clamp(defaultSensorNoiseScale, 0f, 2f);
                _activeNumVehicles = Mathf.Clamp(defaultNumVehicles, 0, (trafficManager != null ? trafficManager.maxVehiclePool : 112));
                _simToRealScale = Mathf.Clamp01(defaultSimToRealScale);
                _districtSplit = 0;
                _safetyShieldOverride = -1;
                _activeInterceptors = interceptorAgents != null && interceptorAgents.Count > 0 ? interceptorAgents.Count : MaxTrackedInterceptors;
            }

            // Google 3D Tiles photogrammetry already contains real street vehicles; synthetic flat-OSM cars
            // float over sloped terrain and tree canopies, creating airborne collision hazards.
            if (hideOsmVisualMeshes)
            {
                _activeNumVehicles = 0;
            }
        }

        public float SampleGroundHeightWorld(Vector3 worldPos)
        {
            if (_activeOsmDistrict != null && _activeOsmDistrict.HasTerrainElevation)
            {
                float h = _activeOsmDistrict.SampleGroundHeightWorld(worldPos);
                // CesiumGeoreference anchors scene y=0 to the district center's street elevation
                // rather than the tile's lowest corner, so offset DEM heights relative to center.
                if (hideOsmVisualMeshes)
                {
                    h -= _activeOsmDistrict.SampleGroundHeightLocal(0f, 0f);
                }
                return h;
            }
            return transform.position.y;
        }

        private void PlaceTargetZones(int count)
        {
            _activeTargetPositions.Clear();
            for (int i = 0; i < targetZoneTransforms.Count; i++)
            {
                if (targetZoneTransforms[i] != null)
                {
                    targetZoneTransforms[i].gameObject.SetActive(false);
                }
            }

            if (targetZoneTransforms.Count == 0)
            {
                _activeTargetPositions.Add(transform.position + new Vector3(0f, protectedZoneCenterHeight, 0f));
                return;
            }

            int activeCount = Mathf.Clamp(count, 1, targetZoneTransforms.Count);

            // Real OSM city mode: place Helipads on verified open plazas/courtyards of the active real city
            if (_activeOsmDistrict != null &&
                _activeOsmDistrict.helipadCandidatesLocal != null &&
                _activeOsmDistrict.helipadCandidatesLocal.Length > 0)
            {
                var pool = new List<Vector2>(_activeOsmDistrict.helipadCandidatesLocal);
                for (int i = pool.Count - 1; i > 0; i--)
                {
                    int j = Random.Range(0, i + 1);
                    Vector2 tmp = pool[i];
                    pool[i] = pool[j];
                    pool[j] = tmp;
                }

                int placed = 0;
                // Pass 0 prefers a defendable tactical compound (38-82m between Helipads) so all 4 defenders can mutually support;
                // Pass 1 relaxes max distance if a sparse city needs wider plazas.
                for (int pass = 0; pass < 2 && placed < activeCount; pass++)
                {
                    float maxCompoundDist = pass == 0 ? 82f : 999f;
                    for (int i = 0; i < pool.Count && placed < activeCount; i++)
                    {
                        Transform tz = targetZoneTransforms[placed];
                        if (tz == null) continue;
                        Vector3 worldGround = _activeOsmDistrict.LocalPointToWorld(pool[i], transform.position.y);
                        if (!_activeOsmDistrict.IsGroundFootprintClear(worldGround, protectedZoneRadius + 2.0f))
                        {
                            continue;
                        }

                        bool invalidSpacing = false;
                        for (int prev = 0; prev < _activeTargetPositions.Count; prev++)
                        {
                            float d = Vector2.Distance(
                                new Vector2(worldGround.x, worldGround.z),
                                new Vector2(_activeTargetPositions[prev].x, _activeTargetPositions[prev].z));
                            if (d < 36f || d > maxCompoundDist)
                            {
                                invalidSpacing = true;
                                break;
                            }
                        }
                        if (invalidSpacing) continue;

                        Quaternion padRot = Quaternion.identity;
                        if (hideOsmVisualMeshes)
                        {
                            // Snap Helipad onto the real sloped Google 3D Tiles street/plaza surface
                            Vector3 skyOrigin = new Vector3(worldGround.x, transform.position.y + arenaSize.y + 40f, worldGround.z);
                            if (Physics.Raycast(skyOrigin, Vector3.down, out RaycastHit groundHit, arenaSize.y + 100f, obstacleLayerMask, QueryTriggerInteraction.Ignore))
                            {
                                worldGround.y = groundHit.point.y + 0.15f;
                            }
                        }
                        else if (_activeOsmDistrict.HasTerrainElevation)
                        {
                            worldGround.y = _activeOsmDistrict.SampleGroundHeightWorld(worldGround) + 0.08f;
                            Vector3 groundNorm = _activeOsmDistrict.SampleGroundNormalWorld(worldGround);
                            padRot = Quaternion.FromToRotation(Vector3.up, groundNorm);
                        }
                        tz.SetPositionAndRotation(worldGround, padRot);
                        tz.gameObject.SetActive(true);
                        _activeTargetPositions.Add(worldGround + Vector3.up * protectedZoneCenterHeight);
                        placed++;
                    }
                }

                if (placed > 0) return;
            }

            int grid = cityGenerator != null ? Mathf.Max(3, cityGenerator.blocksPerAxis) : 5;
            float cellX = arenaSize.x / grid;
            float cellZ = arenaSize.z / grid;
            float halfX = arenaSize.x * 0.5f;
            float halfZ = arenaSize.z * 0.5f;

            // Pick distinct inner city block plazas so helipads always rest cleanly on concrete blocks (never on road lanes)
            var candidateBlocks = new List<Vector2Int>(9);
            int minIdx = grid >= 5 ? 1 : 0;
            int maxIdx = grid >= 5 ? grid - 2 : grid - 1;
            for (int bx = minIdx; bx <= maxIdx; bx++)
            {
                for (int bz = minIdx; bz <= maxIdx; bz++)
                {
                    candidateBlocks.Add(new Vector2Int(bx, bz));
                }
            }

            // Shuffle candidate blocks
            for (int i = candidateBlocks.Count - 1; i > 0; i--)
            {
                int j = Random.Range(0, i + 1);
                Vector2Int tmp = candidateBlocks[i];
                candidateBlocks[i] = candidateBlocks[j];
                candidateBlocks[j] = tmp;
            }

            int chosen = 0;
            for (int i = 0; i < candidateBlocks.Count && chosen < activeCount; i++)
            {
                Transform tz = targetZoneTransforms[chosen];
                if (tz == null) continue;

                Vector2Int blk = candidateBlocks[i];
                float wx = transform.position.x - halfX + (blk.x + 0.5f) * cellX + Random.Range(-5f, 5f);
                float wz = transform.position.z - halfZ + (blk.y + 0.5f) * cellZ + Random.Range(-5f, 5f);

                // Root sits cleanly on the ground (y = 0) so the Helipad disc rests flush on the plaza
                Vector3 groundPos = new Vector3(wx, transform.position.y, wz);
                tz.SetPositionAndRotation(groundPos, Quaternion.identity);
                tz.gameObject.SetActive(true);
                _activeTargetPositions.Add(groundPos + Vector3.up * protectedZoneCenterHeight);
                chosen++;
            }
        }

        private void FixedUpdate()
        {
            if (_simulationPaused || _episodeEnding || intruderAgent == null) return;

            _stepCount++;
            float dt = Time.fixedDeltaTime;

            if (trafficManager != null)
            {
                trafficManager.StepTraffic(dt);
                float intruderFloorY = SampleGroundHeightWorld(intruderAgent.transform.position);
                _currentTrafficClutter = trafficManager.ComputeTrafficClutterFactor(intruderAgent.transform.position, intruderFloorY);
            }
            else
            {
                _currentTrafficClutter = 0f;
            }

            // Allow kamikaze Intruder to dive cleanly into the Helipad ground breach zone while shielding walls
            if (intruderAgent.droneController != null)
            {
                intruderAgent.droneController.SetAllowLowGroundDive(
                    IsNearAnyBreachZoneHoriz(intruderAgent.transform.position, extraRadiusMeters: 10.0f));
            }

            if (!UpdateDroneEnvironment(intruderAgent, isIntruder: true, dt)) return;
            for (int i = 0; i < interceptorAgents.Count; i++)
            {
                InterceptorAgent agent = interceptorAgents[i];
                if (agent != null && agent.gameObject.activeInHierarchy)
                {
                    if (!UpdateDroneEnvironment(agent, isIntruder: false, dt)) return;
                }
            }

            ApplyInterDroneDownwash();
            UpdateTeamIntel(dt);
            UpdateTrackerNoiseProcess(dt);
            RecordDatalinkSnapshot();
            UpdateVisualIntelFeedback();

            if (_stepCount % 10 == 0)
            {
                SampleTacticalMetrics();
            }

            // 1. Capture check FIRST (interceptor ram / close kill beats kamikaze impact)
            float nearestInterceptorDist = ComputeNearestInterceptorDistance();
            if (nearestInterceptorDist <= _captureRadius)
            {
                AwardCaptureCredits(GetClosestActiveInterceptor());
                FinishEpisode(EpisodeOutcome.Captured, interceptorReward: 1.0f, intruderReward: -1.0f, interrupted: false);
                return;
            }

            // 2. Ground-hugging Kamikaze Breach check BEFORE floor-crash geofence so diving straight onto the Helipad scores a Strike!
            float intruderTargetDist = ComputeIntruderNearestTargetDistance();
            if (IsInsideAnyBreachZone(intruderAgent.transform.position))
            {
                ReportBreach();
                return;
            }

            // 3. Safety geofence bounds check (walls, ceiling, or ground outside the Helipad target)
            if (!IsInsideArena(intruderAgent.transform.position, margin: 0.6f))
            {
                ReportIntruderCrash();
                return;
            }

            for (int i = 0; i < interceptorAgents.Count; i++)
            {
                InterceptorAgent agent = interceptorAgents[i];
                if (agent != null && agent.gameObject.activeInHierarchy &&
                    !IsInsideArena(agent.transform.position, margin: 0.6f))
                {
                    ReportInterceptorCrash(agent);
                    if (_episodeEnding) return;
                }
            }

            // 4. Anti-stalemate Timeout: apply strong anti-hover penalties to PPO/MA-POCA trajectories,
            //    but end with interrupted:true so ML-Agents GhostTrainer ELO ONLY moves on true zero-sum outcomes
            //    (Capture / Breach / Crash) instead of logging simultaneous losses for both teams on timeouts.
            if (_stepCount >= _effectiveMaxEpisodeSteps)
            {
                // Strict reward invariant: Crash (-1.50) << Timeout (-0.25/-0.35) < 0 < Victory (+1.00).
                // Eliminates both hover-camping and intentional suicide reward-hacking.
                FinishEpisode(EpisodeOutcome.TimeoutDraw, interceptorReward: -0.25f, intruderReward: -0.35f, interrupted: true);
                return;
            }

            // 5. Anti-hover, Mobile Patrol, Symmetric Potential Pursuit & Dogfight Shaping: decays cleanly to 0.0 in Stage 4!
            if (_shapingWeight > 0.0001f)
            {
                float intruderDeltaMeters = _prevIntruderNearestTargetDist - intruderTargetDist;
                Vector3 nearestZone = GetNearestActiveTargetZoneWorldPos(intruderAgent.transform.position);
                float intrAlign = ComputeVelocityAlignment(intruderAgent, nearestZone);

                float interStepShape;
                if (_teamTrackActive)
                {
                    // Balanced group + symmetric midpoint-potential per-interceptor closing gradient (<35m kill zone, zero oscillation farming)
                    float interceptorDeltaMeters = _prevNearestInterceptorDist - nearestInterceptorDist;
                    float distStep = Mathf.Clamp(interceptorDeltaMeters * 0.005f, -0.025f, 0.025f);
                    Vector3 intrPos = intruderAgent.transform.position;
                    int tracked = Mathf.Min(interceptorAgents.Count, MaxTrackedInterceptors);
                    for (int i = 0; i < tracked; i++)
                    {
                        InterceptorAgent agent = interceptorAgents[i];
                        if (agent == null || !agent.gameObject.activeInHierarchy) continue;
                        float d = Vector3.Distance(agent.transform.position, intrPos);
                        float indivDelta = _prevInterceptorDist[i] - d;
                        float midD = 0.5f * (_prevInterceptorDist[i] + d);
                        float closeBoost = 1f + Mathf.Clamp01((35f - midD) / 35f);
                        float indivStep = Mathf.Clamp(indivDelta * 0.007f * closeBoost, -0.045f, 0.045f) * _shapingWeight;
                        agent.AddReward(indivStep);
                    }

                    // Dedicated intercept auxiliary budget (never starved by earlier NO CONTACT patrol)
                    float interceptBudget = 0.16f * _shapingWeight;
                    float leadAndCoverage = ComputeInterceptAndCoverageScore();
                    float rawIntercept = Mathf.Max(0f, leadAndCoverage * 0.00032f * _shapingWeight);
                    float grantedIntercept = Mathf.Min(rawIntercept, Mathf.Max(0f, interceptBudget - _episodeInterInterceptAux));
                    _episodeInterInterceptAux += grantedIntercept;

                    float pursuitUrgency = -0.00008f * _shapingWeight;
                    interStepShape = distStep * _shapingWeight + grantedIntercept + pursuitUrgency;
                }
                else
                {
                    // Dedicated patrol auxiliary budget (~10s of active 4-sector coverage)
                    float patrolBudget = 0.14f * _shapingWeight;
                    float patrolScore = ComputePatrolSurveillanceScore();
                    float rawPatrol = Mathf.Max(0f, patrolScore * 0.00028f * _shapingWeight);
                    float grantedPatrol = Mathf.Min(rawPatrol, Mathf.Max(0f, patrolBudget - _episodeInterPatrolAux));
                    _episodeInterPatrolAux += grantedPatrol;

                    float patrolUrgency = -0.00006f * _shapingWeight;
                    interStepShape = grantedPatrol + patrolUrgency;
                }

                // Close-range dogfight dodge gradient for Rogue + separate per-phase budgets so approach never starves juking or kamikaze diving
                ComputeIntruderDogfightDodge(out float dodgeDangerPenalty, out float rawJukeBonus);

                float intrDistCoeff = _blindStart ? 0.011f : 0.015f;
                float intrDistStep = Mathf.Clamp(intruderDeltaMeters * intrDistCoeff, -0.045f, 0.045f);

                float approachBudget = 0.12f * _shapingWeight;
                float stealthTick = (_blindStart && !_teamTrackActive) ? 0.00032f : 0f;
                float rawApproach = Mathf.Max(0f, (intrAlign * 0.00022f + stealthTick) * _shapingWeight);
                float grantedApproach = Mathf.Min(rawApproach, Mathf.Max(0f, approachBudget - _episodeIntrApproachAux));
                _episodeIntrApproachAux += grantedApproach;

                float jukeBudget = 0.10f * _shapingWeight;
                float rawJuke = Mathf.Max(0f, rawJukeBonus * _shapingWeight);
                float grantedJuke = Mathf.Min(rawJuke, Mathf.Max(0f, jukeBudget - _episodeIntrJukeAux));
                _episodeIntrJukeAux += grantedJuke;

                float diveBudget = 0.10f * _shapingWeight;
                float rawDive = (intruderTargetDist < 42f)
                    ? Mathf.Clamp01(-intruderAgent.droneController.LinearVelocity.y / 8.0f) * Mathf.Max(0f, intrAlign) * 0.0010f * _shapingWeight
                    : 0f;
                float grantedDive = Mathf.Min(rawDive, Mathf.Max(0f, diveBudget - _episodeIntrDiveAux));
                _episodeIntrDiveAux += grantedDive;

                float intrUrgency = -0.00010f * _shapingWeight;
                float intrStepShape = (intrDistStep + dodgeDangerPenalty) * _shapingWeight
                    + grantedApproach + grantedJuke + grantedDive + intrUrgency;

                _interceptorGroup.AddGroupReward(interStepShape);
                intruderAgent.AddReward(intrStepShape);
            }

            _prevNearestInterceptorDist = nearestInterceptorDist;
            SnapshotPerInterceptorDistances();
            _prevIntruderNearestTargetDist = intruderTargetDist;
        }

        private void SnapshotPerInterceptorDistances()
        {
            if (intruderAgent == null) return;
            Vector3 intrPos = intruderAgent.transform.position;
            int tracked = Mathf.Min(interceptorAgents.Count, MaxTrackedInterceptors);
            for (int i = 0; i < tracked; i++)
            {
                InterceptorAgent agent = interceptorAgents[i];
                _prevInterceptorDist[i] = (agent != null && agent.gameObject.activeInHierarchy)
                    ? Vector3.Distance(agent.transform.position, intrPos)
                    : 0f;
            }
        }

        /// <summary>
        /// Computes a deployable 4v1 tactical role & aim point strictly from the supplied track/teammate positions
        /// (no privileged truth when called with each interceptor's noisy Data-Link estimate):
        /// - Closest active defender: direct ballistic lead-pursuit hunter
        /// - Wingman rank 1 & 2: left/right flank pincer cutoffs ahead of the Intruder->Helipad corridor (collapsing onto lead <22m)
        /// - Wingman rank 3: Helipad goalkeeper/cutoff intercept line (collapsing onto lead <24m)
        /// - During NO CONTACT patrol: assigned 90deg sector perimeter patrol anchor around protected Helipads.
        /// </summary>
        public void ComputeTacticalAimForInterceptor(
            InterceptorAgent self,
            Vector3 trackPos,
            Vector3 trackVel,
            bool trackValid,
            out Vector3 aimPointWorld,
            out float isClosestRole,
            out float flankSideSign,
            out float isGoalkeeperRole)
        {
            isClosestRole = 0f;
            flankSideSign = 0f;
            isGoalkeeperRole = 0f;

            int selfSlot = Mathf.Clamp(GetInterceptorSlotIndex(self), 0, MaxTrackedInterceptors - 1);
            if (!trackValid)
            {
                Vector3 center = ComputeTargetCentroid();
                int squadCount = interceptorAgents != null ? Mathf.Max(1, interceptorAgents.Count) : 4;
                float patrolRadius = 36f;
                float orbitAng = _stepCount * Time.fixedDeltaTime * 0.18f + selfSlot * (Mathf.PI * 2f / squadCount);
                float px = center.x + Mathf.Cos(orbitAng) * patrolRadius;
                float pz = center.z + Mathf.Sin(orbitAng) * patrolRadius;
                float patrolAlt = SampleGroundHeightWorld(new Vector3(px, center.y, pz)) + 24f + selfSlot * 3.5f;
                aimPointWorld = ClampInsideArena(new Vector3(px, patrolAlt, pz), 4.0f);
                return;
            }

            Vector3 selfPos = self.transform.position;
            float selfDist = Vector3.Distance(selfPos, trackPos);

            // Rank self among active teammates by distance to track using onboard Data-Link teammate positions
            int closerCount = 0;
            if (interceptorAgents != null)
            {
                for (int i = 0; i < interceptorAgents.Count; i++)
                {
                    InterceptorAgent mate = interceptorAgents[i];
                    if (mate == null || mate == self) continue;
                    GetTeammateIntelForInterceptor(self, i, out Vector3 matePos, out _, out bool active);
                    if (!active) continue;
                    float mateDist = Vector3.Distance(matePos, trackPos);
                    if (mateDist < selfDist - 0.5f || (Mathf.Abs(mateDist - selfDist) <= 0.5f && i < selfSlot))
                    {
                        closerCount++;
                    }
                }
            }

            float interceptSpeed = self.droneController != null
                ? Mathf.Max(12.0f, self.droneController.EffectiveMaxHorizontalSpeed)
                : 23.0f;
            float leadTime = Mathf.Clamp(selfDist / interceptSpeed, 0f, 1.35f);
            Vector3 leadPoint = ClampInsideArena(trackPos + trackVel * leadTime, 3.0f);
            Vector3 threatenedZone = GetNearestActiveTargetZoneWorldPos(trackPos);

            if (closerCount == 0)
            {
                isClosestRole = 1f;
                aimPointWorld = leadPoint;
                return;
            }

            Vector3 corridor = threatenedZone - trackPos;
            corridor.y = 0f;
            Vector3 corridorDir = corridor.sqrMagnitude > 1.0f
                ? corridor.normalized
                : HorizontalDir(trackPos - selfPos);
            Vector3 rightPerp = Vector3.Cross(Vector3.up, corridorDir).normalized;

            if (closerCount == 1 || closerCount == 2)
            {
                // Left/Right pincer flank cutoff ahead of the target, collapsing smoothly onto direct lead inside 22m
                flankSideSign = (closerCount == 1) ? -1f : 1f;
                float flankBlend = Mathf.Clamp01((selfDist - 16.0f) / 28.0f);
                float lateralOffset = Mathf.Min(26.0f, selfDist * 0.36f) * flankBlend;
                Vector3 cutoffBase = Vector3.Lerp(leadPoint, threatenedZone, 0.22f * flankBlend);
                aimPointWorld = ClampInsideArena(cutoffBase + rightPerp * (flankSideSign * lateralOffset), 3.5f);
            }
            else
            {
                // Goalkeeper / high-cover cutoff between Intruder and threatened Helipad (collapsing onto lead inside 24m)
                isGoalkeeperRole = 1f;
                float guardBlend = Mathf.Clamp01((selfDist - 18.0f) / 30.0f);
                aimPointWorld = ClampInsideArena(Vector3.Lerp(leadPoint, threatenedZone, 0.38f * guardBlend), 3.5f);
            }
        }

        private float ComputeInterceptAndCoverageScore()
        {
            // Coordinated 4v1 pincer score: rewards hunter lead-pursuit, wingmen flanking cutoffs, and angular encirclement.
            InterceptorAgent closest = GetClosestActiveInterceptor();
            if (closest == null) return 0f;

            float scoreSum = 0f;
            int activeCount = 0;

            for (int i = 0; i < interceptorAgents.Count; i++)
            {
                InterceptorAgent agent = interceptorAgents[i];
                if (agent == null || !agent.gameObject.activeInHierarchy) continue;

                ComputeTacticalAimForInterceptor(
                    agent,
                    _sharedIntruderPos,
                    _sharedIntruderVel,
                    trackValid: true,
                    out Vector3 aimPoint,
                    out float isClosest,
                    out _,
                    out _);

                float attackAlign = Mathf.Max(0f, ComputeVelocityAlignment(agent, aimPoint));
                if (isClosest > 0.5f)
                {
                    scoreSum += attackAlign;
                }
                else
                {
                    float sep = Vector3.Distance(agent.transform.position, closest.transform.position);
                    float spreadScore = Mathf.Clamp01(sep / 16.0f);
                    scoreSum += attackAlign * 0.72f + spreadScore * 0.28f;
                }
                activeCount++;
            }

            return activeCount > 0 ? scoreSum / activeCount : 0f;
        }

        /// <summary>
        /// Zero-leakage compact mobile patrol score while the Rogue is still undetected (NO CONTACT):
        /// rewards actively cruising/orbiting a tight 18-48m defensive ring around protected Helipads,
        /// maintaining 4-quadrant 90deg angular coverage (full 360deg with overlapping 120deg EO/IR cones),
        /// and sweeping outward/tangentially so all 4 defenders can converge in 2-4s on SWARM ALERT.
        /// </summary>
        private float ComputePatrolSurveillanceScore()
        {
            Vector3 center = ComputeTargetCentroid();
            int activeCount = 0;
            Vector2[] radialDirs = new Vector2[MaxTrackedInterceptors];
            float ringSum = 0f;
            float scanSum = 0f;
            float motionSum = 0f;

            for (int i = 0; i < interceptorAgents.Count && activeCount < MaxTrackedInterceptors; i++)
            {
                InterceptorAgent a = interceptorAgents[i];
                if (a == null || !a.gameObject.activeInHierarchy) continue;

                Vector3 rel = a.transform.position - center;
                Vector2 relXZ = new Vector2(rel.x, rel.z);
                float r = relXZ.magnitude;
                Vector2 rDir = r > 0.5f ? relXZ / r : Vector2.right;
                Vector2 tangDir = new Vector2(-rDir.y, rDir.x);
                radialDirs[activeCount++] = rDir;

                // Compact high-readiness patrol belt: 18-48m around protected Helipads (ready to sprint on alert)
                float ringFit = 1f - Mathf.Clamp01(Mathf.Abs(r - 34f) / 26f);
                ringSum += ringFit;

                // Active mobile patrol speed (prefer cruising 4-11 m/s tangentially/around perimeter, 0 when hovering still)
                Vector3 vel = a.droneController.LinearVelocity;
                Vector2 velXZ = new Vector2(vel.x, vel.z);
                float horizSpeed = velXZ.magnitude;
                float tangSpeed = Mathf.Abs(Vector2.Dot(velXZ, tangDir));
                float cruiseFit = Mathf.Clamp01((horizSpeed - 1.5f) / 6.5f) * 0.55f
                                + Mathf.Clamp01((tangSpeed - 1.0f) / 6.0f) * 0.45f;
                motionSum += cruiseFit;

                // Reward scanning outward or tangentially along patrol heading (not staring inward at the helipad)
                Vector3 fwd = a.transform.forward;
                Vector2 fwdXZ = new Vector2(fwd.x, fwd.z);
                if (fwdXZ.sqrMagnitude > 0.01f) fwdXZ.Normalize();
                float outDot = Vector2.Dot(fwdXZ, rDir);
                scanSum += Mathf.Clamp01((outDot + 0.35f) / 1.15f);
            }

            if (activeCount == 0) return 0f;

            float sectorSpread = 1f;
            if (activeCount >= 2)
            {
                float angleSum = 0f;
                int pairs = 0;
                for (int i = 0; i < activeCount; i++)
                {
                    for (int j = i + 1; j < activeCount; j++)
                    {
                        float dot = Mathf.Clamp(Vector2.Dot(radialDirs[i], radialDirs[j]), -1f, 1f);
                        angleSum += Mathf.Acos(dot) * Mathf.Rad2Deg;
                        pairs++;
                    }
                }
                sectorSpread = Mathf.Clamp01((angleSum / pairs) / 95f); // 4-quadrant 90deg spread has 120deg mean pair angle
            }

            return (motionSum / activeCount) * 0.35f
                 + (ringSum / activeCount) * 0.30f
                 + sectorSpread * 0.20f
                 + (scanSum / activeCount) * 0.15f;
        }

        private void SampleTacticalMetrics()
        {
            Vector3 intruderPos = intruderAgent.transform.position;
            int activeCount = 0;
            Vector3[] positions = new Vector3[MaxTrackedInterceptors];
            Vector2[] dirsXZ = new Vector2[MaxTrackedInterceptors];
            float thrustSum = intruderAgent.droneController.NormalizedThrustUsage;
            int thrustCount = 1;

            for (int i = 0; i < interceptorAgents.Count && activeCount < MaxTrackedInterceptors; i++)
            {
                InterceptorAgent a = interceptorAgents[i];
                if (a == null || !a.gameObject.activeInHierarchy) continue;
                Vector3 p = a.transform.position;
                positions[activeCount] = p;
                Vector2 d = new Vector2(p.x - intruderPos.x, p.z - intruderPos.z);
                dirsXZ[activeCount] = d.sqrMagnitude > 0.01f ? d.normalized : Vector2.right;
                activeCount++;
                thrustSum += a.droneController.NormalizedThrustUsage;
                thrustCount++;
            }

            float spread = 0f;
            float flankAngle = 0f;
            if (activeCount >= 2)
            {
                int pairs = 0;
                for (int i = 0; i < activeCount; i++)
                {
                    for (int j = i + 1; j < activeCount; j++)
                    {
                        spread += Vector3.Distance(positions[i], positions[j]);
                        float dot = Mathf.Clamp(Vector2.Dot(dirsXZ[i], dirsXZ[j]), -1f, 1f);
                        flankAngle += Mathf.Acos(dot) * Mathf.Rad2Deg;
                        pairs++;
                    }
                }
                spread /= pairs;
                flankAngle /= pairs;
            }

            _latestFlankAngleDeg = flankAngle;
            _latestInterceptorSpread = spread;
            _latestMeanThrust = thrustSum / thrustCount;

            _flankAngleSum += flankAngle;
            _spreadSum += spread;
            _thrustUsageSum += _latestMeanThrust;
            _tacticalSamples++;

            // Also sample close-quarters encirclement angle (<60m) without 200m approach dilution
            int closeCount = 0;
            Vector2[] closeDirs = new Vector2[MaxTrackedInterceptors];
            for (int i = 0; i < activeCount; i++)
            {
                if (Vector3.Distance(positions[i], intruderPos) <= 60f)
                {
                    closeDirs[closeCount++] = dirsXZ[i];
                }
            }
            if (closeCount >= 2)
            {
                float closeAng = 0f;
                int closePairs = 0;
                for (int i = 0; i < closeCount; i++)
                {
                    for (int j = i + 1; j < closeCount; j++)
                    {
                        float dot = Mathf.Clamp(Vector2.Dot(closeDirs[i], closeDirs[j]), -1f, 1f);
                        closeAng += Mathf.Acos(dot) * Mathf.Rad2Deg;
                        closePairs++;
                    }
                }
                _closeFlankAngleSum += closeAng / closePairs;
                _closeFlankSamples++;
            }
        }

        /// <summary>
        /// Realistic Intruder threat sensing:
        /// - Stages 1-2 (occlusion disabled): full track warmup for fast evasive learning.
        /// - Stages 3-4 & Demo/Cesium:
        ///   * Frontal FPV camera (120deg FOV, 80m, strict LOS) -> detects pursuers ahead with noisy position & velocity.
        ///   * Short-range 360deg passive RF/acoustic buzzer (<18m) -> bearing/distance warning ONLY (hasVelocityInfo = false).
        ///   * Interceptors flanking from behind or outside the 120deg FPV cone beyond 18m remain unseen, enabling real C-UAS ambushes.
        /// </summary>
        public bool TryIntruderDetectInterceptor(InterceptorAgent pursuer, out bool hasVelocityInfo)
        {
            hasVelocityInfo = false;
            if (pursuer == null || !pursuer.gameObject.activeInHierarchy || intruderAgent == null) return false;
            if (!_occlusionEnabled)
            {
                hasVelocityInfo = true;
                return true;
            }

            Vector3 intrPos = intruderAgent.transform.position;
            Vector3 pursPos = pursuer.transform.position;
            Vector3 toPursuer = pursPos - intrPos;
            float dist = toPursuer.magnitude;

            // Channel 1: Frontal FPV optical camera (120deg cone, 80m, strict LOS)
            if (dist <= intruderVisualRange && dist > 0.05f)
            {
                float minCos = Mathf.Cos(intruderFpvHalfAngleDeg * Mathf.Deg2Rad);
                if (Vector3.Dot(intruderAgent.transform.forward, toPursuer / dist) >= minCos &&
                    !Physics.Linecast(intrPos, pursPos, obstacleLayerMask))
                {
                    hasVelocityInfo = true;
                    return true;
                }
            }

            // Channel 2: Short-range 360deg passive RF/acoustic proximity alert (no velocity vector!)
            if (dist <= intruderCloseRfRange)
            {
                hasVelocityInfo = false;
                return true;
            }

            return false;
        }

        public bool CanIntruderDetectInterceptor(InterceptorAgent pursuer)
        {
            return TryIntruderDetectInterceptor(pursuer, out _);
        }

        /// <summary>
        /// Adds range-dependent Gaussian radar noise PLUS time-correlated Ornstein-Uhlenbeck Kalman drift
        /// and rare multipath/clutter glitches (amplified inside Jamming zones & low-altitude traffic clutter).
        /// </summary>
        public Vector3 ApplyRadarPositionNoise(Vector3 trueWorldPos, Vector3 observerWorldPos, bool observerJammed, float trafficClutter = 0f)
        {
            float clampedClutter = Mathf.Clamp01(trafficClutter);
            if (_sensorNoiseScale <= 0.001f && clampedClutter <= 0.001f && _simToRealScale <= 0.001f) return trueWorldPos;
            float dist = Vector3.Distance(trueWorldPos, observerWorldPos);
            float baseMult = _sensorNoiseScale * (observerJammed ? jammingNoiseMultiplier : 1f);
            float sigma = (0.14f + 0.013f * dist) * baseMult * (1f + 0.85f * clampedClutter) + 0.95f * clampedClutter;
            float distScale = Mathf.Clamp(dist / 60f, 0.35f, 2.0f);
            Vector3 correlated = (_ouPosDrift * distScale + _trackerGlitchOffset) * (observerJammed ? 1.6f : 1.0f);
            return trueWorldPos + correlated + SampleGaussianVector3(sigma);
        }

        /// <summary>
        /// Adds range-dependent Gaussian radar velocity noise + time-correlated tracker velocity drift.
        /// </summary>
        public Vector3 ApplyRadarVelocityNoise(Vector3 trueWorldVel, float distance, bool observerJammed, float trafficClutter = 0f)
        {
            float clampedClutter = Mathf.Clamp01(trafficClutter);
            if (_sensorNoiseScale <= 0.001f && clampedClutter <= 0.001f && _simToRealScale <= 0.001f) return trueWorldVel;
            float baseMult = _sensorNoiseScale * (observerJammed ? jammingNoiseMultiplier : 1f);
            float sigma = (0.22f + 0.007f * distance) * baseMult * (1f + 0.90f * clampedClutter) + 1.10f * clampedClutter;
            Vector3 correlated = _ouVelDrift * (observerJammed ? 1.6f : 1.0f);
            return trueWorldVel + correlated + SampleGaussianVector3(sigma);
        }

        /// <summary>
        /// Adds realistic onboard PX4 EKF2 (GPS/VIO/IMU fusion) velocity estimation noise.
        /// </summary>
        public Vector3 ApplyOnboardVelocityNoise(Vector3 trueWorldVel, bool observerJammed)
        {
            if (_simToRealScale <= 0.001f) return trueWorldVel;
            float sigma = (0.10f + (observerJammed ? 0.32f : 0f)) * _simToRealScale;
            return trueWorldVel + SampleGaussianVector3(sigma);
        }

        /// <summary>
        /// Adds realistic IMU/airspeed wind estimation noise (kept for backward compatibility).
        /// </summary>
        public Vector3 ApplyWindSensorNoise(Vector3 trueWindWorld, bool observerJammed)
        {
            if (_sensorNoiseScale <= 0.001f) return trueWindWorld;
            float sigma = 0.30f * _sensorNoiseScale * (observerJammed ? 1.8f : 1f);
            return trueWindWorld + SampleGaussianVector3(sigma);
        }

        /// <summary>
        /// Computes map-size-agnostic horizontal & ceiling margins (meters) to the operational geofence.
        /// </summary>
        public void GetGeofenceMargins(Vector3 worldPos, out float horizMarginMeters, out float ceilingMarginMeters)
        {
            Vector3 local = worldPos - transform.position;
            float halfX = arenaSize.x * 0.5f;
            float halfZ = arenaSize.z * 0.5f;
            float mx = halfX - Mathf.Abs(local.x);
            float mz = halfZ - Mathf.Abs(local.z);
            horizMarginMeters = Mathf.Max(0f, Mathf.Min(mx, mz));
            ceilingMarginMeters = Mathf.Max(0f, arenaSize.y - local.y);
        }

        /// <summary>
        /// Passive onboard RF RSSI warning [0, 1] as a drone approaches or enters an EW Jamming zone.
        /// </summary>
        public float GetRfInterferenceWarning(Vector3 worldPos)
        {
            return environmentEffects != null ? environmentEffects.GetRfInterferenceWarning(worldPos) : 0f;
        }

        /// <summary>
        /// Populates only EW Jamming zones discovered by this team via RF warning/jamming exposure
        /// (below sim_to_real_scale 0.35, all zones are pre-mapped to bootstrap early curriculum stages).
        /// </summary>
        public void GetKnownHazardsForAgent(bool isIntruder, List<ArenaEnvironmentEffects.HazardInfo> outList)
        {
            outList.Clear();
            if (environmentEffects == null) return;
            var hazards = environmentEffects.ActiveHazards;
            bool[] flags = isIntruder ? _hazardDiscoveredByIntruder : _hazardDiscoveredByInterceptors;
            int count = Mathf.Min(hazards.Count, MaxTrackedHazards);
            for (int i = 0; i < count; i++)
            {
                if (flags[i]) outList.Add(hazards[i]);
            }
        }

        private static Vector3 SampleGaussianVector3(float sigma)
        {
            return new Vector3(
                SampleGaussian(sigma),
                SampleGaussian(sigma * 0.7f),
                SampleGaussian(sigma)
            );
        }

        private static float SampleGaussian(float sigma)
        {
            float u1 = Mathf.Max(1e-6f, Random.value);
            float u2 = Random.value;
            float z = Mathf.Sqrt(-2.0f * Mathf.Log(u1)) * Mathf.Cos(2.0f * Mathf.PI * u2);
            return Mathf.Clamp(z, -3f, 3f) * sigma;
        }

        private bool UpdateDroneEnvironment(DroneAgentBase agent, bool isIntruder, float dt)
        {
            if (environmentEffects == null)
            {
                agent.droneController.SetEnvironmentState(Vector3.zero, false);
                return true;
            }

            Vector3 pos = agent.transform.position;
            Vector3 wind = environmentEffects.GetWindAt(pos, obstacleLayerMask, _simToRealScale);
            bool inHazard = environmentEffects.IsInsideHazard(pos);
            agent.droneController.SetEnvironmentState(wind, inHazard);

            // Mark EW Jamming zones as discovered once a drone enters passive RF-warning proximity (radius + 16m)
            var hazards = environmentEffects.ActiveHazards;
            bool[] teamDisc = isIntruder ? _hazardDiscoveredByIntruder : _hazardDiscoveredByInterceptors;
            int hCount = Mathf.Min(hazards.Count, MaxTrackedHazards);
            for (int h = 0; h < hCount; h++)
            {
                if (teamDisc[h]) continue;
                var hz = hazards[h];
                float dx = pos.x - hz.worldPos.x;
                float dz = pos.z - hz.worldPos.z;
                float detR = hz.radius + 16.0f;
                if (dx * dx + dz * dz <= detR * detR && Mathf.Abs(pos.y - hz.worldPos.y) <= hz.halfHeight + 16.0f)
                {
                    teamDisc[h] = true;
                }
            }

            if (inHazard)
            {
                agent.JammingExposure = Mathf.Clamp01(agent.JammingExposure + dt / Mathf.Max(0.2f, jammingKillTime));
                agent.AddReward(jammingStepPenalty);
                if (agent.JammingExposure >= 1.0f)
                {
                    if (isIntruder)
                    {
                        FinishEpisode(EpisodeOutcome.IntruderJammedOut, interceptorReward: 0.25f, intruderReward: -1.50f, interrupted: false);
                        return false;
                    }
                    else
                    {
                        ReportInterceptorCrash((InterceptorAgent)agent);
                        return !_episodeEnding;
                    }
                }
            }
            else if (agent.JammingExposure > 0f)
            {
                agent.JammingExposure = Mathf.Max(0f, agent.JammingExposure - dt / Mathf.Max(0.2f, jammingCooldownTime));
            }

            return true;
        }

        private void UpdateTeamIntel(float dt)
        {
            if (intruderAgent == null) return;

            Vector3 targetPos = intruderAgent.transform.position;
            if (!_occlusionEnabled)
            {
                _teamTrackActive = true;
                _everDetectedThisEpisode = true;
                if (_firstDetectionStep < 0) _firstDetectionStep = _stepCount;
                _sharedIntruderPos = targetPos;
                _sharedIntruderVel = intruderAgent.droneController.LinearVelocity;
                _sharedIntelAgeSteps = 0f;
                _anyInterceptorHasLos = true;
                _activeTrackSource = RadarTrackSource.FullIntel;
                InterceptorAgent closest = GetClosestActiveInterceptor();
                _detectingInterceptorIndex = GetInterceptorSlotIndex(closest);
                _hasLockOrigin = closest != null;
                if (_hasLockOrigin) _lockOriginWorld = closest.transform.position;
                _losStepsCount++;
                return;
            }

            bool seen = false;
            RadarTrackSource bestSource = RadarTrackSource.NoContact;
            Vector3 bestOrigin = Vector3.zero;
            int bestDetectorIdx = -1;
            float bestDist = float.MaxValue;
            float minCosHalfFov = Mathf.Cos(frontalRadarHalfAngleDeg * Mathf.Deg2Rad);
            // Low-altitude moving traffic generates micro-Doppler & optical clutter masking detection range by up to 25%;
            // conversely, flying high in open sky above rooftops (>26m) exposes the Rogue to clean radar horizon (+50m EO/IR, +85m Base Radar),
            // creating a true physical stealth incentive for low-altitude street/canyon infiltration even in Stage 4!
            float clutterRangeScale = 1.0f - 0.25f * Mathf.Clamp01(_currentTrafficClutter);
            float intruderRelAlt = targetPos.y - SampleGroundHeightWorld(targetPos);
            float highAltExposure = Mathf.Clamp01((intruderRelAlt - 26f) / 28f);
            float effFrontalRange = (frontalRadarRange + 50f * highAltExposure) * clutterRangeScale;
            float effCloseRfRange = closeRfRange * clutterRangeScale;
            float effBaseRadarRange = (baseRadarRange + 85f * highAltExposure) * clutterRangeScale;

            // Channel 1 & 2: Interceptor Frontal EO/IR Cone (120deg, 115m, LOS) + Close 360deg RF/Acoustic (32m / 18m)
            for (int i = 0; i < interceptorAgents.Count; i++)
            {
                InterceptorAgent agent = interceptorAgents[i];
                if (agent == null || !agent.gameObject.activeInHierarchy) continue;

                Vector3 agentPos = agent.transform.position;
                Vector3 toTarget = targetPos - agentPos;
                float d = toTarget.magnitude;
                if (d > effFrontalRange) continue;

                bool detected = false;
                RadarTrackSource src = RadarTrackSource.NoContact;

                if (d <= closeRfThroughWallRange)
                {
                    detected = true;
                    src = RadarTrackSource.CloseRf;
                }
                else
                {
                    bool hasLineOfSight = !Physics.Linecast(agentPos, targetPos, obstacleLayerMask);
                    if (hasLineOfSight)
                    {
                        if (d <= effCloseRfRange)
                        {
                            detected = true;
                            src = RadarTrackSource.CloseRf;
                        }
                        else if (d > 0.01f && Vector3.Dot(agent.transform.forward, toTarget / d) >= minCosHalfFov)
                        {
                            detected = true;
                            src = RadarTrackSource.FrontalOptical;
                        }
                    }
                }

                if (detected && d < bestDist)
                {
                    seen = true;
                    bestDist = d;
                    bestSource = src;
                    bestOrigin = agentPos;
                    bestDetectorIdx = i;
                }
            }

            // Channel 3: Protected Zone Base Perimeter Radar (65m with LOS)
            if (!seen)
            {
                for (int t = 0; t < _activeTargetPositions.Count; t++)
                {
                    Vector3 baseOrigin = _activeTargetPositions[t] + Vector3.up * 2.0f;
                    float d = Vector3.Distance(baseOrigin, targetPos);
                    if (d <= effBaseRadarRange && !Physics.Linecast(baseOrigin, targetPos, obstacleLayerMask))
                    {
                        if (d < bestDist)
                        {
                            seen = true;
                            bestDist = d;
                            bestSource = RadarTrackSource.BaseRadar;
                            bestOrigin = baseOrigin;
                            bestDetectorIdx = -1;
                        }
                    }
                }
            }

            if (seen)
            {
                if (!_everDetectedThisEpisode)
                {
                    _everDetectedThisEpisode = true;
                    _firstDetectionStep = _stepCount;

                    // Early-detection bonus for defenders & deep stealth-penetration bonus for Rogue (decays to 0.0 in Stage 4)
                    if (_shapingWeight > 0.0001f && _blindStart)
                    {
                        float distFromTarget = ComputeIntruderNearestTargetDistance();
                        float earlyFactor = Mathf.Clamp01(distFromTarget / 190f);
                        _interceptorGroup.AddGroupReward((0.12f + 0.18f * earlyFactor) * _shapingWeight);

                        float stealthPenetration = Mathf.Clamp01((115f - distFromTarget) / 80f);
                        if (stealthPenetration > 0.01f)
                        {
                            intruderAgent.AddReward(0.18f * stealthPenetration * _shapingWeight);
                        }
                        else
                        {
                            intruderAgent.AddReward(-0.12f * earlyFactor * _shapingWeight);
                        }
                    }
                }

                _teamTrackActive = true;
                _anyInterceptorHasLos = true;
                _activeTrackSource = bestSource;
                _detectingInterceptorIndex = bestDetectorIdx;
                _hasLockOrigin = true;
                _lockOriginWorld = bestOrigin;
                _losStepsCount++;
                _sharedIntruderPos = targetPos;
                _sharedIntruderVel = intruderAgent.droneController.LinearVelocity;
                _sharedIntelAgeSteps = 0f;
            }
            else
            {
                _anyInterceptorHasLos = false;
                _hasLockOrigin = false;
                _detectingInterceptorIndex = -1;

                if (_teamTrackActive)
                {
                    _sharedIntelAgeSteps += 1f;
                    float maxCoastSteps = Mathf.Max(25f, trackLossTimeoutSeconds / Mathf.Max(0.005f, dt));
                    if (_sharedIntelAgeSteps >= maxCoastSteps)
                    {
                        // Prolonged stealth evasion breaks the swarm track -> return to NO CONTACT patrol!
                        _teamTrackActive = false;
                        _activeTrackSource = RadarTrackSource.NoContact;
                        _sharedIntruderVel = Vector3.zero;

                        if (!_trackBreakRewarded && _shapingWeight > 0.0001f && _blindStart)
                        {
                            _trackBreakRewarded = true;
                            intruderAgent.AddReward(0.08f * _shapingWeight);
                            _interceptorGroup.AddGroupReward(-0.05f * _shapingWeight);
                        }
                    }
                    else
                    {
                        // Damped kinematic track extrapolation during temporary building occlusion
                        _activeTrackSource = RadarTrackSource.PredictedTrack;
                        float decay = Mathf.Exp(-dt / Mathf.Max(0.2f, trackVelocityDecayTau));
                        _sharedIntruderVel *= decay;
                        _sharedIntruderPos = ClampInsideArena(_sharedIntruderPos + _sharedIntruderVel * dt, 2.0f);
                    }
                }
                else
                {
                    _activeTrackSource = RadarTrackSource.NoContact;
                }
            }
        }

        private void UpdateVisualIntelFeedback()
        {
            if (Application.isBatchMode) return;

            if (lastKnownGhostMarker != null)
            {
                bool showGhost = _occlusionEnabled && _teamTrackActive && !_anyInterceptorHasLos;
                lastKnownGhostMarker.gameObject.SetActive(showGhost);
                if (showGhost) lastKnownGhostMarker.position = _sharedIntruderPos;
            }

            if (targetLockLine != null)
            {
                bool showLock = _anyInterceptorHasLos && _hasLockOrigin && intruderAgent != null;
                targetLockLine.enabled = showLock;
                if (showLock)
                {
                    targetLockLine.positionCount = 2;
                    targetLockLine.SetPosition(0, _lockOriginWorld);
                    targetLockLine.SetPosition(1, intruderAgent.transform.position);
                }
            }

            if (radioLinkLine != null)
            {
                var active = new List<Vector3>(4);
                for (int i = 0; i < interceptorAgents.Count; i++)
                {
                    if (interceptorAgents[i] != null && interceptorAgents[i].gameObject.activeInHierarchy)
                    {
                        active.Add(interceptorAgents[i].transform.position);
                    }
                }
                // Swarm Data-Link mesh lights up once ANY sensor detects the Rogue & shares track across teammates
                bool showRadio = _teamTrackActive && active.Count >= 2;
                radioLinkLine.enabled = showRadio;
                if (showRadio)
                {
                    radioLinkLine.positionCount = active.Count;
                    for (int i = 0; i < active.Count; i++) radioLinkLine.SetPosition(i, active[i]);
                }
            }
        }

        private void ResetSimToRealEpisodeState()
        {
            _ouPosDrift = Vector3.zero;
            _ouVelDrift = Vector3.zero;
            _trackerGlitchOffset = Vector3.zero;
            _trackerGlitchStepsRemaining = 0;

            bool preMappedHazards = _simToRealScale < 0.35f;
            for (int i = 0; i < MaxTrackedHazards; i++)
            {
                _hazardDiscoveredByInterceptors[i] = preMappedHazards;
                _hazardDiscoveredByIntruder[i] = preMappedHazards;
            }

            _dlHead = 0;
            TeamTrackSnapshot initSnap = new TeamTrackSnapshot
            {
                pos = _sharedIntruderPos,
                vel = _sharedIntruderVel,
                hasLos = _anyInterceptorHasLos,
                trackValid = _teamTrackActive,
                ageSteps = _sharedIntelAgeSteps
            };

            for (int t = 0; t < DatalinkHistoryLen; t++)
            {
                _trackHistory[t] = initSnap;
                for (int m = 0; m < MaxTrackedInterceptors; m++)
                {
                    if (m < interceptorAgents.Count && interceptorAgents[m] != null && interceptorAgents[m].gameObject.activeInHierarchy)
                    {
                        _mateHistory[t, m] = new MateTelemetrySnapshot
                        {
                            pos = interceptorAgents[m].transform.position,
                            vel = Vector3.zero,
                            active = true
                        };
                    }
                    else
                    {
                        _mateHistory[t, m] = default;
                    }
                }
            }

            for (int s = 0; s < MaxTrackedInterceptors; s++)
            {
                // 40-200ms (2-10 ticks at 50Hz) realistic mesh-radio Swarm Data-Link latency
                _dlDelaySteps[s] = _simToRealScale > 0.01f
                    ? Mathf.Clamp(Mathf.RoundToInt(Random.Range(2.0f, 10.0f) * _simToRealScale), 1, DatalinkHistoryLen - 1)
                    : 0;
                _cachedTrack[s] = initSnap;
                _cachedTrackDropSteps[s] = 0f;
                for (int m = 0; m < MaxTrackedInterceptors; m++)
                {
                    _cachedMate[s, m] = _mateHistory[0, m];
                }
            }
        }

        private void UpdateTrackerNoiseProcess(float dt)
        {
            if (_simToRealScale <= 0.001f && _sensorNoiseScale <= 0.001f)
            {
                _ouPosDrift = Vector3.zero;
                _ouVelDrift = Vector3.zero;
                _trackerGlitchOffset = Vector3.zero;
                _trackerGlitchStepsRemaining = 0;
                return;
            }

            // Ornstein-Uhlenbeck mean-reverting correlated tracker error (models real Kalman/EO-IR/radar track drift)
            float s = _simToRealScale * Mathf.Max(0.25f, _sensorNoiseScale);
            float clutterBoost = 1f + 0.9f * Mathf.Clamp01(_currentTrafficClutter);
            const float tauPos = 1.40f;
            const float tauVel = 0.85f;
            float decayPos = Mathf.Exp(-dt / tauPos);
            float decayVel = Mathf.Exp(-dt / tauVel);
            float stdPos = 0.85f * s * clutterBoost;
            float stdVel = 0.70f * s * clutterBoost;

            _ouPosDrift = _ouPosDrift * decayPos + SampleGaussianVector3(stdPos * Mathf.Sqrt(1f - decayPos * decayPos));
            _ouVelDrift = _ouVelDrift * decayVel + SampleGaussianVector3(stdVel * Mathf.Sqrt(1f - decayVel * decayVel));

            // Rare transient multipath / moving-vehicle false-lock glitch lasting ~0.24-0.44s
            if (_trackerGlitchStepsRemaining > 0)
            {
                _trackerGlitchStepsRemaining--;
                if (_trackerGlitchStepsRemaining == 0) _trackerGlitchOffset = Vector3.zero;
            }
            else if (_simToRealScale > 0.1f)
            {
                float pGlitch = (0.004f + 0.014f * Mathf.Clamp01(_currentTrafficClutter)) * _simToRealScale;
                if (Random.value < pGlitch)
                {
                    _trackerGlitchStepsRemaining = Random.Range(12, 23);
                    float jump = Random.Range(3.0f, 8.5f) * _simToRealScale;
                    Vector3 dir = Random.onUnitSphere;
                    dir.y *= 0.45f;
                    _trackerGlitchOffset = dir.normalized * jump;
                }
            }
        }

        private void RecordDatalinkSnapshot()
        {
            _dlHead = (_dlHead + 1) % DatalinkHistoryLen;
            _trackHistory[_dlHead] = new TeamTrackSnapshot
            {
                pos = _sharedIntruderPos,
                vel = _sharedIntruderVel,
                hasLos = _anyInterceptorHasLos,
                trackValid = _teamTrackActive,
                ageSteps = _sharedIntelAgeSteps
            };

            int count = Mathf.Min(interceptorAgents.Count, MaxTrackedInterceptors);
            for (int m = 0; m < count; m++)
            {
                InterceptorAgent mate = interceptorAgents[m];
                bool act = mate != null && mate.gameObject.activeInHierarchy;
                _mateHistory[_dlHead, m] = new MateTelemetrySnapshot
                {
                    pos = act ? mate.transform.position : Vector3.zero,
                    vel = act && mate.droneController != null ? mate.droneController.LinearVelocity : Vector3.zero,
                    active = act
                };
            }
        }

        /// <summary>
        /// Computes realistic rotor downwash acceleration whenever any drone flies beneath another drone's slipstream.
        /// </summary>
        private void ApplyInterDroneDownwash()
        {
            int n = 0;
            if (intruderAgent != null && intruderAgent.gameObject.activeInHierarchy && intruderAgent.droneController != null)
            {
                _allDronesScratch[n++] = intruderAgent;
            }
            for (int i = 0; i < interceptorAgents.Count && n < _allDronesScratch.Length; i++)
            {
                InterceptorAgent a = interceptorAgents[i];
                if (a != null && a.gameObject.activeInHierarchy && a.droneController != null)
                {
                    _allDronesScratch[n++] = a;
                }
            }

            if (_simToRealScale <= 0.001f || n < 2)
            {
                for (int i = 0; i < n; i++) _allDronesScratch[i].droneController.SetExternalDownwashAccel(Vector3.zero);
                return;
            }

            for (int i = 0; i < n; i++)
            {
                Vector3 posB = _allDronesScratch[i].transform.position;
                Vector3 totalWash = Vector3.zero;

                for (int j = 0; j < n; j++)
                {
                    if (i == j) continue;
                    Vector3 posA = _allDronesScratch[j].transform.position;
                    Vector3 washAxis = -_allDronesScratch[j].droneController.CurrentThrustAxisWorld;
                    Vector3 rel = posB - posA;
                    float axial = Vector3.Dot(rel, washAxis); // Positive when B sits downstream in A's tilted rotor wash
                    if (axial < 0.35f || axial > 6.2f) continue;

                    Vector3 radVec = rel - washAxis * axial;
                    float rSq = radVec.sqrMagnitude;
                    if (rSq > 6.76f) continue; // > 2.6m radial cutoff

                    float thrustA = _allDronesScratch[j].droneController.CurrentThrustAccel;
                    float axialDecay = Mathf.Exp(-axial / 2.7f);
                    float radDecay = Mathf.Exp(-rSq / 1.35f);
                    float strength = Mathf.Min(6.2f, thrustA * 0.42f * axialDecay * radDecay * _simToRealScale);

                    // Tilted rotor slipstream + mild radial turbulent swirl perpendicular to wash axis
                    float r = Mathf.Sqrt(rSq);
                    Vector3 outDir = r > 0.05f ? (radVec / r) : Vector3.right;
                    totalWash += washAxis * strength + outDir * (strength * 0.35f);
                }

                _allDronesScratch[i].droneController.SetExternalDownwashAccel(Vector3.ClampMagnitude(totalWash, 6.8f));
            }
        }

        public void GetIntruderIntelForInterceptor(
            InterceptorAgent requester,
            out Vector3 pos,
            out Vector3 vel,
            out bool hasLos,
            out float staleness,
            out bool trackValid)
        {
            float maxCoastSteps = Mathf.Max(25f, trackLossTimeoutSeconds / Mathf.Max(0.005f, Time.fixedDeltaTime));

            if (_simToRealScale <= 0.01f || requester == null)
            {
                trackValid = _teamTrackActive;
                if (!_teamTrackActive)
                {
                    pos = requester != null ? requester.transform.position : transform.position;
                    vel = Vector3.zero;
                    hasLos = false;
                    staleness = 1f;
                    return;
                }
                pos = _sharedIntruderPos;
                vel = _sharedIntruderVel;
                hasLos = _anyInterceptorHasLos;
                staleness = Mathf.Clamp01(_sharedIntelAgeSteps / maxCoastSteps);
                return;
            }

            int slot = Mathf.Clamp(GetInterceptorSlotIndex(requester), 0, MaxTrackedInterceptors - 1);
            bool isLocalDetector = _detectingInterceptorIndex == slot && _anyInterceptorHasLos;
            // Local EO/IR tracker has only ~40ms processing latency; mesh-radio teammates receive full Data-Link delay + drops
            int delay = isLocalDetector ? Mathf.Min(_dlDelaySteps[slot], 2) : _dlDelaySteps[slot];
            int idx = (_dlHead - delay + DatalinkHistoryLen) % DatalinkHistoryLen;
            TeamTrackSnapshot delayed = _trackHistory[idx];

            bool jammed = requester.droneController != null && requester.droneController.IsJammed;
            float pDrop = isLocalDetector ? 0f : (0.10f + (jammed ? 0.35f : 0f)) * _simToRealScale;
            bool packetDropped = pDrop > 0.001f && Random.value < pDrop;

            TeamTrackSnapshot delivered;
            if (packetDropped && _cachedTrack[slot].trackValid)
            {
                delivered = _cachedTrack[slot];
                _cachedTrackDropSteps[slot] += 5f;
            }
            else
            {
                delivered = delayed;
                _cachedTrack[slot] = delayed;
                _cachedTrackDropSteps[slot] = 0f;
            }

            trackValid = delivered.trackValid;
            if (!trackValid)
            {
                pos = requester.transform.position;
                vel = Vector3.zero;
                hasLos = false;
                staleness = 1f;
                return;
            }

            pos = delivered.pos;
            vel = delivered.vel;
            hasLos = delivered.hasLos && !packetDropped;
            staleness = Mathf.Clamp01((delivered.ageSteps + delay + _cachedTrackDropSteps[slot]) / maxCoastSteps);
        }

        /// <summary>
        /// Retrieves teammate position/velocity over the delayed, lossy Swarm Data-Link mesh.
        /// </summary>
        public void GetTeammateIntelForInterceptor(
            InterceptorAgent requester,
            int mateSlot,
            out Vector3 pos,
            out Vector3 vel,
            out bool active)
        {
            if (mateSlot < 0 || mateSlot >= interceptorAgents.Count || interceptorAgents[mateSlot] == null)
            {
                pos = Vector3.zero;
                vel = Vector3.zero;
                active = false;
                return;
            }

            if (_simToRealScale <= 0.01f || requester == null || mateSlot >= MaxTrackedInterceptors)
            {
                InterceptorAgent m = interceptorAgents[mateSlot];
                active = m.gameObject.activeInHierarchy;
                pos = m.transform.position;
                vel = active && m.droneController != null ? m.droneController.LinearVelocity : Vector3.zero;
                return;
            }

            int reqSlot = Mathf.Clamp(GetInterceptorSlotIndex(requester), 0, MaxTrackedInterceptors - 1);
            int delay = _dlDelaySteps[reqSlot];
            int idx = (_dlHead - delay + DatalinkHistoryLen) % DatalinkHistoryLen;
            MateTelemetrySnapshot delayed = _mateHistory[idx, mateSlot];

            bool jammed = requester.droneController != null && requester.droneController.IsJammed;
            float pDrop = (0.10f + (jammed ? 0.35f : 0f)) * _simToRealScale;
            if (pDrop > 0.001f && Random.value < pDrop && _cachedMate[reqSlot, mateSlot].active)
            {
                var cached = _cachedMate[reqSlot, mateSlot];
                pos = cached.pos;
                vel = cached.vel;
                active = cached.active;
                return;
            }

            _cachedMate[reqSlot, mateSlot] = delayed;
            pos = delayed.pos;
            vel = delayed.vel;
            active = delayed.active;
        }

        public Vector3 GetNearestActiveTargetZoneWorldPos(Vector3 fromWorldPos)
        {
            if (_activeTargetPositions.Count == 0) return ProtectedZoneWorldPos;
            Vector3 best = _activeTargetPositions[0];
            float bestSq = (best - fromWorldPos).sqrMagnitude;
            for (int i = 1; i < _activeTargetPositions.Count; i++)
            {
                float sq = (_activeTargetPositions[i] - fromWorldPos).sqrMagnitude;
                if (sq < bestSq)
                {
                    bestSq = sq;
                    best = _activeTargetPositions[i];
                }
            }
            return best;
        }

        public bool IsInsideAnyBreachZone(Vector3 worldPos)
        {
            float maxRadSq = protectedZoneRadius * protectedZoneRadius;
            for (int i = 0; i < _activeTargetPositions.Count; i++)
            {
                Vector3 tz = _activeTargetPositions[i];
                float padGroundY = tz.y - protectedZoneCenterHeight;
                if (worldPos.y - padGroundY > protectedZoneBreachHeight) continue;
                float dx = worldPos.x - tz.x;
                float dz = worldPos.z - tz.z;
                if (dx * dx + dz * dz <= maxRadSq) return true;
            }
            return false;
        }

        public bool IsNearAnyBreachZoneHoriz(Vector3 worldPos, float extraRadiusMeters)
        {
            float r = protectedZoneRadius + Mathf.Max(0f, extraRadiusMeters);
            float rSq = r * r;
            for (int i = 0; i < _activeTargetPositions.Count; i++)
            {
                Vector3 tz = _activeTargetPositions[i];
                float dx = worldPos.x - tz.x;
                float dz = worldPos.z - tz.z;
                if (dx * dx + dz * dz <= rSq) return true;
            }
            return false;
        }

        private void ComputeIntruderDogfightDodge(out float dangerPenalty, out float jukeBonus)
        {
            dangerPenalty = 0f;
            jukeBonus = 0f;
            if (intruderAgent == null || interceptorAgents == null) return;

            const float ThreatRadius = 24.0f;
            Vector3 intrPos = intruderAgent.transform.position;
            Vector3 intrVel = intruderAgent.droneController.LinearVelocity;

            for (int i = 0; i < interceptorAgents.Count; i++)
            {
                InterceptorAgent p = interceptorAgents[i];
                if (p == null || !p.gameObject.activeInHierarchy) continue;
                if (!CanIntruderDetectInterceptor(p)) continue;

                Vector3 fromPursuer = intrPos - p.transform.position;
                float dist = fromPursuer.magnitude;
                if (dist >= ThreatRadius || dist < 0.1f) continue;

                float prox = 1f - dist / ThreatRadius;
                Vector3 dir = fromPursuer / dist;
                // Positive closingSpeed means pursuer is closing in on Rogue; negative means Rogue is juking/breaking away
                float closingSpeed = Vector3.Dot(p.droneController.LinearVelocity - intrVel, dir);
                if (closingSpeed > -0.5f)
                {
                    float closingFactor = Mathf.Clamp01(0.35f + Mathf.Max(0f, closingSpeed) / 14.0f);
                    dangerPenalty -= 0.0022f * prox * prox * closingFactor;
                }
                else
                {
                    float breakFactor = Mathf.Clamp01((-closingSpeed - 0.5f) / 10.0f);
                    jukeBonus += 0.0005f * prox * breakFactor;
                }
            }
        }

        public void ReportBreach()
        {
            if (_episodeEnding) return;
            float breachBonus = ComputeBreachShapingBonus();
            FinishEpisode(EpisodeOutcome.BreachedProtectedZone, interceptorReward: -1.0f, intruderReward: 1.0f + breachBonus, interrupted: false);
        }

        private float ComputeBreachShapingBonus()
        {
            if (_shapingWeight <= 0.0001f || intruderAgent == null || intruderAgent.droneController == null) return 0f;

            // Reward fast kamikaze dive-strikes over slow elevator descents during curriculum (decays cleanly to 0 in Stage 4)
            Vector3 impactVel = intruderAgent.droneController.LinearVelocity;
            float diveDown = Mathf.Clamp01((-impactVel.y - 2.0f) / 8.0f);
            float impactSpeed = Mathf.Clamp01((impactVel.magnitude - 8.0f) / 8.0f);
            float diveBonus = 0.22f * (0.65f * diveDown + 0.35f * impactSpeed) * _shapingWeight;

            // Also grant the deep stealth-penetration bonus if the Rogue achieved a 100% undetected ghost strike!
            float ghostStrikeBonus = (_blindStart && !_everDetectedThisEpisode) ? (0.18f * _shapingWeight) : 0f;
            return diveBonus + ghostStrikeBonus;
        }

        private void AwardCaptureCredits(InterceptorAgent capturer)
        {
            if (capturer == null || intruderAgent == null) return;

            // Break the MA-POCA 4v1 free-rider problem: reward the interceptor that closed the kill (+0.35)
            // plus any flanking wingmen boxing the Intruder in from >=45 deg away within 40m (+0.15).
            capturer.AddReward(0.35f);

            Vector3 intrPos = intruderAgent.transform.position;
            Vector2 capDir = new Vector2(capturer.transform.position.x - intrPos.x, capturer.transform.position.z - intrPos.z);
            if (capDir.sqrMagnitude < 0.001f) return;
            capDir.Normalize();

            for (int i = 0; i < interceptorAgents.Count; i++)
            {
                InterceptorAgent mate = interceptorAgents[i];
                if (mate == null || mate == capturer || !mate.gameObject.activeInHierarchy) continue;

                Vector3 delta = mate.transform.position - intrPos;
                if (delta.magnitude > 40.0f) continue;

                Vector2 mateDir = new Vector2(delta.x, delta.z);
                if (mateDir.sqrMagnitude < 0.01f) continue;
                mateDir.Normalize();

                float dot = Mathf.Clamp(Vector2.Dot(capDir, mateDir), -1f, 1f);
                if (dot <= 0.7071f) // >= 45 deg angular pincer separation
                {
                    mate.AddReward(0.15f);
                }
            }
        }

        public void ReportCapture(InterceptorAgent capturer)
        {
            if (_episodeEnding) return;
            AwardCaptureCredits(capturer != null ? capturer : GetClosestActiveInterceptor());
            FinishEpisode(EpisodeOutcome.Captured, interceptorReward: 1.0f, intruderReward: -1.0f, interrupted: false);
        }

        public void ReportIntruderCrash()
        {
            if (_episodeEnding) return;
            // Harsh suicide penalty (-1.50) guarantees crashing is always strictly worse than Timeout (-0.35),
            // while giving defenders only +0.25 so true active Capture (+1.00) remains 4x more valuable.
            FinishEpisode(EpisodeOutcome.IntruderCrashed, interceptorReward: 0.25f, intruderReward: -1.50f, interrupted: false);
        }

        public void ReportInterceptorCrash(InterceptorAgent crashedAgent)
        {
            if (_episodeEnding || crashedAgent == null || !crashedAgent.gameObject.activeInHierarchy) return;

            _interceptorCrashesThisEpisode++;
            crashedAgent.AddReward(interceptorCrashPenalty);
            _interceptorGroup.AddGroupReward(interceptorCrashGroupPenalty);

            int remainingActive = 0;
            for (int i = 0; i < interceptorAgents.Count; i++)
            {
                InterceptorAgent other = interceptorAgents[i];
                if (other != null && other != crashedAgent && other.gameObject.activeInHierarchy)
                {
                    remainingActive++;
                }
            }

            if (remainingActive == 0)
            {
                FinishEpisode(EpisodeOutcome.AllInterceptorsCrashed, interceptorReward: -1.50f, intruderReward: 0.25f, interrupted: false);
                return;
            }

            crashedAgent.gameObject.SetActive(false);
        }

        private void FinishEpisode(
            EpisodeOutcome outcome,
            float interceptorReward,
            float intruderReward,
            bool interrupted)
        {
            if (_episodeEnding) return;
            _episodeEnding = true;

            switch (outcome)
            {
                case EpisodeOutcome.Captured: SessionCaptures++; break;
                case EpisodeOutcome.BreachedProtectedZone: SessionBreaches++; break;
                case EpisodeOutcome.IntruderCrashed: SessionIntruderCrashes++; break;
                case EpisodeOutcome.IntruderJammedOut: SessionIntruderJammed++; break;
                case EpisodeOutcome.AllInterceptorsCrashed: SessionAllInterceptorsCrashed++; break;
                case EpisodeOutcome.TimeoutDraw: SessionTimeouts++; break;
            }

            int activeBuildings = _activeOsmDistrict != null
                ? _activeOsmDistrict.innerBuildingCount
                : (cityGenerator != null ? cityGenerator.ActiveBuildingCount : 0);
            int activeStructures = _activeOsmDistrict != null
                ? _activeOsmDistrict.elevatedStructureCount
                : (cityGenerator != null ? cityGenerator.ActiveStructureCount : 0);
            int activeHazards = environmentEffects != null ? environmentEffects.ActiveHazards.Count : 0;
            float losRatio = _stepCount > 0 ? (float)_losStepsCount / _stepCount : 1f;
            float invSamples = _tacticalSamples > 0 ? 1f / _tacticalSamples : 0f;

            float firstDetectSec = _firstDetectionStep >= 0 ? _firstDetectionStep * Time.fixedDeltaTime : -1f;
            float closeFlankDeg = _closeFlankSamples > 0 ? _closeFlankAngleSum / _closeFlankSamples : -1f;

            float interShieldRateSum = 0f;
            float interShieldMeanSum = 0f;
            int interShieldCount = 0;
            int shieldLimit = Mathf.Clamp(_activeInterceptors, 1, Mathf.Max(1, interceptorAgents.Count));
            for (int i = 0; i < interceptorAgents.Count && i < shieldLimit; i++)
            {
                InterceptorAgent a = interceptorAgents[i];
                if (a == null) continue;
                interShieldRateSum += a.EpisodeShieldActiveRate;
                interShieldMeanSum += a.EpisodeShieldMeanIntervention;
                interShieldCount++;
            }
            float interShieldRate = interShieldCount > 0 ? interShieldRateSum / interShieldCount : 0f;
            float interShieldMean = interShieldCount > 0 ? interShieldMeanSum / interShieldCount : 0f;
            float intrShieldRate = intruderAgent != null ? intruderAgent.EpisodeShieldActiveRate : 0f;
            float intrShieldMean = intruderAgent != null ? intruderAgent.EpisodeShieldMeanIntervention : 0f;

            TrainingStatsLogger.RecordEpisode(
                outcome,
                _stepCount,
                _stepCount * Time.fixedDeltaTime,
                _interceptorCrashesThisEpisode,
                activeBuildings,
                activeStructures,
                activeHazards,
                _activeTargetPositions.Count,
                _activeWindStrength,
                _sensorNoiseScale,
                losRatio,
                _flankAngleSum * invSamples,
                _spreadSum * invSamples,
                _tacticalSamples > 0 ? _thrustUsageSum * invSamples : _latestMeanThrust,
                _everDetectedThisEpisode,
                firstDetectSec,
                _simToRealScale,
                closeFlankDeg,
                interShieldRate,
                interShieldMean,
                intrShieldRate,
                intrShieldMean
            );

            if (interrupted)
            {
                // Preserve anti-hover timeout penalties inside PPO/MA-POCA trajectories without distorting Self-Play ELO
                if (Mathf.Abs(interceptorReward) > 0.0001f) _interceptorGroup.AddGroupReward(interceptorReward);
                if (Mathf.Abs(intruderReward) > 0.0001f) intruderAgent.AddReward(intruderReward);
                _interceptorGroup.GroupEpisodeInterrupted();
                intruderAgent.EpisodeInterrupted();
            }
            else
            {
                _interceptorGroup.AddGroupReward(interceptorReward);
                _interceptorGroup.EndGroupEpisode();

                intruderAgent.AddReward(intruderReward);
                intruderAgent.EndEpisode();
            }

            ResetArena();
        }

        private static float ComputeVelocityAlignment(DroneAgentBase agent, Vector3 targetWorldPos)
        {
            Vector3 vel = agent.droneController.LinearVelocity;
            float speed = vel.magnitude;
            if (speed < 0.25f) return 0f;
            Vector3 toTarget = (targetWorldPos - agent.transform.position);
            if (toTarget.sqrMagnitude < 0.01f) return 0f;
            float speedRatio = Mathf.Clamp01(speed / Mathf.Max(1f, agent.droneController.config.maxHorizontalSpeed));
            return Vector3.Dot(vel / speed, toTarget.normalized) * speedRatio;
        }

        private InterceptorAgent GetClosestActiveInterceptor()
        {
            if (intruderAgent == null) return null;
            InterceptorAgent best = null;
            float bestDist = float.MaxValue;
            Vector3 intruderPos = intruderAgent.transform.position;
            for (int i = 0; i < interceptorAgents.Count; i++)
            {
                InterceptorAgent a = interceptorAgents[i];
                if (a == null || !a.gameObject.activeInHierarchy) continue;
                float d = Vector3.Distance(a.transform.position, intruderPos);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = a;
                }
            }
            return best;
        }

        private float ComputeNearestInterceptorDistance()
        {
            if (intruderAgent == null) return ArenaDiagonal;
            float best = ArenaDiagonal;
            Vector3 intruderPos = intruderAgent.transform.position;

            for (int i = 0; i < interceptorAgents.Count; i++)
            {
                InterceptorAgent agent = interceptorAgents[i];
                if (agent == null || !agent.gameObject.activeInHierarchy) continue;
                float d = Vector3.Distance(agent.transform.position, intruderPos);
                if (d < best) best = d;
            }
            return best;
        }

        private float ComputeIntruderNearestTargetDistance()
        {
            if (intruderAgent == null) return ArenaDiagonal;
            Vector3 nearest = GetNearestActiveTargetZoneWorldPos(intruderAgent.transform.position);
            return Vector3.Distance(intruderAgent.transform.position, nearest);
        }

        private Vector3 ComputeTargetCentroid()
        {
            if (_activeTargetPositions.Count == 0) return ArenaCenterWorld;
            Vector3 sum = Vector3.zero;
            for (int i = 0; i < _activeTargetPositions.Count; i++) sum += _activeTargetPositions[i];
            return sum / _activeTargetPositions.Count;
        }

        private Vector3 ClampInsideArena(Vector3 worldPos, float margin)
        {
            Vector3 local = worldPos - transform.position;
            float halfX = arenaSize.x * 0.5f - margin;
            float halfZ = arenaSize.z * 0.5f - margin;
            local.x = Mathf.Clamp(local.x, -halfX, halfX);
            local.z = Mathf.Clamp(local.z, -halfZ, halfZ);
            local.y = Mathf.Clamp(local.y, margin, arenaSize.y - margin);
            return transform.position + local;
        }

        private bool IsInsideArena(Vector3 worldPos, float margin)
        {
            Vector3 local = worldPos - transform.position;
            float halfX = arenaSize.x * 0.5f - margin;
            float halfZ = arenaSize.z * 0.5f - margin;
            // In Cesium photogrammetry mode, sloped terrain can dip below local y=0 (real terrain collisions handle ground)
            float minY = hideOsmVisualMeshes ? -22.0f : margin;
            return local.x >= -halfX && local.x <= halfX &&
                   local.z >= -halfZ && local.z <= halfZ &&
                   local.y >= minY && local.y <= arenaSize.y - margin;
        }

        private bool IsSpawnClear(Vector3 candidate, float clearance)
        {
            if (!IsInsideArena(candidate, Mathf.Max(3.0f, clearance))) return false;

            if (_activeOsmDistrict != null)
            {
                if (!_activeOsmDistrict.IsPositionClear(candidate, clearance)) return false;
            }
            else if (cityGenerator != null && !cityGenerator.IsPositionClear(candidate, clearance))
            {
                return false;
            }

            if (environmentEffects != null && !environmentEffects.IsClearOfHazards(candidate, clearance)) return false;
            if (trafficManager != null && !trafficManager.IsClearOfTraffic(candidate, clearance)) return false;

            if (hideOsmVisualMeshes)
            {
                // Cesium 3D Tiles are hollow single-sided terrain shells: keep every spawn strictly above real roofs/hills
                Vector3 skyOrigin = new Vector3(candidate.x, transform.position.y + arenaSize.y + 40f, candidate.z);
                if (Physics.Raycast(skyOrigin, Vector3.down, out RaycastHit surfHit, arenaSize.y + 100f, obstacleLayerMask, QueryTriggerInteraction.Ignore))
                {
                    if (candidate.y < surfHit.point.y + Mathf.Max(4.0f, clearance))
                    {
                        return false;
                    }
                }
            }

            // PhysX safety net: verify against every active MeshCollider / BoxCollider on the Obstacle layer
            if (Physics.CheckSphere(candidate, clearance, obstacleLayerMask, QueryTriggerInteraction.Ignore))
            {
                return false;
            }

            return true;
        }

        private static bool IsWellSeparated(Vector3 candidate, IReadOnlyList<Vector3> existingSpawns, float minSpacing)
        {
            if (existingSpawns == null) return true;
            float sqrMin = minSpacing * minSpacing;
            for (int i = 0; i < existingSpawns.Count; i++)
            {
                if ((candidate - existingSpawns[i]).sqrMagnitude < sqrMin) return false;
            }
            return true;
        }

        private Vector3 FindClearIntruderSpawn(Vector3 anchorCenter, float minDistFromTargets, float maxDistFromTargets, bool preferLowStealth = false)
        {
            float halfX = arenaSize.x * 0.5f - 10.0f;
            float halfZ = arenaSize.z * 0.5f - 10.0f;
            float highAltMin = Mathf.Clamp(Mathf.Max(minSpawnAltitude, 36.0f), minSpawnAltitude, arenaSize.y - 8.0f);
            float highAltMax = Mathf.Max(highAltMin + 2.0f, arenaSize.y - 5.5f);

            // Pass 1: stealth urban canyon altitude (when infiltrating) or standard band; Pass 2: high open-air band
            for (int pass = 0; pass < 2; pass++)
            {
                int maxAttempts = pass == 0 ? 140 : 80;
                float minY = pass == 0 ? minSpawnAltitude : highAltMin;
                float maxY = pass == 0 ? (preferLowStealth ? Mathf.Min(36.0f, maxSpawnAltitude) : maxSpawnAltitude) : highAltMax;
                float minTargetFactor = pass == 0 ? 0.8f : 0.5f;

                for (int attempt = 0; attempt < maxAttempts; attempt++)
                {
                    float angle = Random.Range(0f, Mathf.PI * 2f);
                    float radius = Random.Range(minDistFromTargets, maxDistFromTargets);
                    float wx = Mathf.Clamp(anchorCenter.x + Mathf.Cos(angle) * radius, transform.position.x - halfX, transform.position.x + halfX);
                    float wz = Mathf.Clamp(anchorCenter.z + Mathf.Sin(angle) * radius, transform.position.z - halfZ, transform.position.z + halfZ);
                    float groundY = SampleGroundHeightWorld(new Vector3(wx, transform.position.y, wz));
                    float wy = Mathf.Min(groundY + Random.Range(minY, maxY), transform.position.y + arenaSize.y - 5.0f);

                    Vector3 candidate = new Vector3(wx, wy, wz);
                    float distNearestTarget = Vector3.Distance(candidate, GetNearestActiveTargetZoneWorldPos(candidate));
                    if (distNearestTarget < minDistFromTargets * minTargetFactor) continue;
                    if (IsSpawnClear(candidate, 3.5f)) return candidate;
                }
            }

            // Pass 3: deterministic high-sky sweep so Intruder can never spawn inside any building
            float safeY = transform.position.y + arenaSize.y - 5.5f;
            for (float r = maxDistFromTargets; r >= 20f; r -= 18f)
            {
                for (int k = 0; k < 24; k++)
                {
                    float ang = (k / 24f) * Mathf.PI * 2f;
                    float wx = Mathf.Clamp(anchorCenter.x + Mathf.Cos(ang) * r, transform.position.x - halfX, transform.position.x + halfX);
                    float wz = Mathf.Clamp(anchorCenter.z + Mathf.Sin(ang) * r, transform.position.z - halfZ, transform.position.z + halfZ);
                    Vector3 candidate = new Vector3(wx, safeY, wz);
                    if (IsSpawnClear(candidate, 3.0f)) return candidate;
                }
            }

            return transform.position + new Vector3(0f, arenaSize.y - 5.5f, 0f);
        }

        private Vector3 FindClearGuardSpawn(
            Vector3 guardAnchor,
            float preferredAngleDeg,
            float minRadius,
            float maxRadius,
            Vector3 intruderPos,
            float minDistFromIntruder,
            IReadOnlyList<Vector3> existingSpawns)
        {
            float halfX = arenaSize.x * 0.5f - 8.0f;
            float halfZ = arenaSize.z * 0.5f - 8.0f;
            float highAltMin = Mathf.Clamp(Mathf.Max(minSpawnAltitude, 34.0f), minSpawnAltitude, arenaSize.y - 8.0f);
            float highAltMax = Mathf.Max(highAltMin + 2.0f, arenaSize.y - 5.5f);

            // Pass 1: standard patrol altitude; Pass 2: high overwatch altitude above surrounding roofs
            for (int pass = 0; pass < 2; pass++)
            {
                int maxAttempts = pass == 0 ? 120 : 80;
                float minY = pass == 0 ? minSpawnAltitude : highAltMin;
                float maxY = pass == 0 ? maxSpawnAltitude : highAltMax;
                float rMin = pass == 0 ? minRadius : Mathf.Min(minRadius, 6.0f);
                float rMax = pass == 0 ? maxRadius : maxRadius + 16.0f;

                for (int attempt = 0; attempt < maxAttempts; attempt++)
                {
                    float angleRad = (preferredAngleDeg + attempt * 13f) * Mathf.Deg2Rad;
                    float radius = Random.Range(rMin, rMax);
                    float wx = Mathf.Clamp(guardAnchor.x + Mathf.Cos(angleRad) * radius, transform.position.x - halfX, transform.position.x + halfX);
                    float wz = Mathf.Clamp(guardAnchor.z + Mathf.Sin(angleRad) * radius, transform.position.z - halfZ, transform.position.z + halfZ);
                    float groundY = SampleGroundHeightWorld(new Vector3(wx, transform.position.y, wz));
                    float wy = Mathf.Min(groundY + Random.Range(minY, maxY), transform.position.y + arenaSize.y - 5.0f);

                    Vector3 candidate = new Vector3(wx, wy, wz);
                    if (Vector3.Distance(candidate, intruderPos) < minDistFromIntruder) continue;
                    if (!IsWellSeparated(candidate, existingSpawns, 4.5f)) continue;
                    if (IsSpawnClear(candidate, 3.5f)) return candidate;
                }
            }

            // Pass 3: deterministic open-air column directly above the verified open helipad plaza
            for (float yOff = 12f; yOff <= arenaSize.y - 6f; yOff += 6f)
            {
                for (int k = 0; k < 12; k++)
                {
                    float ang = (preferredAngleDeg + k * 30f) * Mathf.Deg2Rad;
                    float r = k == 0 ? 0f : 6.0f;
                    float wx = Mathf.Clamp(guardAnchor.x + Mathf.Cos(ang) * r, transform.position.x - halfX, transform.position.x + halfX);
                    float wz = Mathf.Clamp(guardAnchor.z + Mathf.Sin(ang) * r, transform.position.z - halfZ, transform.position.z + halfZ);
                    float groundY = SampleGroundHeightWorld(new Vector3(wx, transform.position.y, wz));
                    float wy = Mathf.Min(groundY + yOff, transform.position.y + arenaSize.y - 5.0f);
                    Vector3 candidate = new Vector3(wx, wy, wz);
                    if (!IsWellSeparated(candidate, existingSpawns, 4.0f)) continue;
                    if (IsSpawnClear(candidate, 3.0f)) return candidate;
                }
            }

            return new Vector3(guardAnchor.x, transform.position.y + arenaSize.y - 5.5f, guardAnchor.z);
        }

        private static Vector3 HorizontalDir(Vector3 delta)
        {
            delta.y = 0f;
            return delta.sqrMagnitude > 0.001f ? delta.normalized : Vector3.forward;
        }
    }
}
