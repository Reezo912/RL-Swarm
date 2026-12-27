using Unity.MLAgents.Sensors;
using UnityEngine;
using RLSwarm.Arena;
using RLSwarm.Drones;

namespace RLSwarm.Agents
{
    /// <summary>
    /// Sim-to-Real 37-ray solid-state 3D ToF / Stereo Depth LiDAR sensor (Livox Mid-360 / Skydio-class, zero GC):
    /// - 17 horizontal rays (dense 15 deg frontal avoidance fan across +/-75 deg + rear coverage, 45m)
    /// - 10 upper rays (+22 deg, 40m) and 10 lower rays (-22 deg, 40m)
    /// - Outputs 3 physically realistic channels per ray (111 floats total):
    ///     [softNormalizedDistance (1=clear, hyperbolic close-range resolution), hitStaticOrVehicle, hitAirborneDrone]
    /// - Hyperbolic compression (d / (d + 8m)) allocates >50% of the signal range to 0-6m so facades,
    ///   balconies, and trees stand out sharply even under range noise.
    /// - IMU-compensated mounting (0.90), zero close-range dropouts (<10m strong 1/d^2 return),
    ///   and zero-overhead MinStaticObstacleDistance / MinForwardObstacleDistance exposure.
    /// </summary>
    public class RealisticLidar3DSensorComponent : SensorComponent
    {
        public const int RayCount = 37;
        public const int ChannelsPerRay = 3;
        public const int TotalObsSize = RayCount * ChannelsPerRay;
        public const float RangeCompressionHalfScale = 8.0f;

        [Header("Sensor Configuration")]
        public string sensorName = "RealisticLidar3D";
        public LayerMask rayLayerMask = ~0;
        public float sphereCastRadius = 0.26f;
        public float horizontalRange = 45.0f;
        public float verticalTierRange = 40.0f;
        public float verticalTierElevationDeg = 22.0f;

        [Header("Sim-to-Real Imperfections (scaled by arena ActiveSimToRealScale)")]
        [Tooltip("0 = rigidly body-mounted (full pitch/roll tilt), 1 = perfectly IMU-levelled solid-state point cloud.")]
        [Range(0f, 1f)]
        public float imuTiltStabilization = 0.90f;

        [Tooltip("Angular jitter std-dev (degrees) at full Sim-to-Real scale.")]
        public float maxAngularJitterDeg = 1.2f;

        [Tooltip("Base miss-return / dropout rate beyond 10m at full Sim-to-Real scale.")]
        public float baseDropoutRate = 0.035f;

        [Tooltip("Spurious false-echo probability per ray (>12m) at full Sim-to-Real scale.")]
        public float baseFalseEchoRate = 0.006f;

        [Header("References (auto-resolved if null)")]
        public DroneAgentBase ownerAgent;
        public DroneController droneController;

        private RealisticLidar3DSensor _sensor;

        /// <summary>Minimum true distance (m) to any non-drone static/vehicle surface from the latest scan.</summary>
        public float MinStaticObstacleDistance => _sensor != null ? _sensor.MinStaticObstacleDistance : horizontalRange;

        /// <summary>Minimum true distance (m) to any horizontal/upper non-drone obstacle (excludes floor during dives).</summary>
        public float MinHorizontalObstacleDistance => _sensor != null ? _sensor.MinHorizontalObstacleDistance : horizontalRange;

        /// <summary>Minimum true distance (m) to any static/vehicle obstacle within the frontal +/-45 deg arc.</summary>
        public float MinForwardObstacleDistance => _sensor != null ? _sensor.MinForwardObstacleDistance : horizontalRange;

        public override ISensor[] CreateSensors()
        {
            if (ownerAgent == null) ownerAgent = GetComponent<DroneAgentBase>();
            if (droneController == null) droneController = GetComponent<DroneController>();
            _sensor = new RealisticLidar3DSensor(this);
            return new ISensor[] { _sensor };
        }

        public static float CompressRange(float distMeters, float maxRange)
        {
            float clamped = Mathf.Clamp(distMeters, 0f, maxRange);
            float scale = (maxRange + RangeCompressionHalfScale) / Mathf.Max(0.1f, maxRange);
            return Mathf.Clamp01((clamped / (clamped + RangeCompressionHalfScale)) * scale);
        }

        private sealed class RealisticLidar3DSensor : ISensor
        {
            private readonly RealisticLidar3DSensorComponent _comp;
            private readonly ObservationSpec _spec;
            private readonly Vector3[] _localDirs = new Vector3[RayCount];
            private readonly float[] _rayRanges = new float[RayCount];
            private readonly bool[] _rayIsLowerTier = new bool[RayCount];
            private readonly bool[] _rayIsForwardArc = new bool[RayCount];
            private readonly float[] _obsBuffer = new float[TotalObsSize];
            private readonly RaycastHit[] _hitScratch = new RaycastHit[4];

            public float MinStaticObstacleDistance { get; private set; }
            public float MinHorizontalObstacleDistance { get; private set; }
            public float MinForwardObstacleDistance { get; private set; }

            public RealisticLidar3DSensor(RealisticLidar3DSensorComponent comp)
            {
                _comp = comp;
                _spec = ObservationSpec.Vector(TotalObsSize);
                BuildRayPattern();
                Reset();
            }

            private void BuildRayPattern()
            {
                int idx = 0;

                // Tier 0: 17 horizontal rays (dense 15 deg frontal fan across +/-75 deg + side/rear coverage)
                float[] horizAzimuths =
                {
                    0f, 15f, -15f, 30f, -30f, 45f, -45f, 60f, -60f,
                    75f, -75f, 95f, -95f, 125f, -125f, 155f, -155f
                };
                float hRange = Mathf.Max(5f, _comp.horizontalRange);
                for (int k = 0; k < horizAzimuths.Length; k++)
                {
                    float deg = horizAzimuths[k];
                    float rad = deg * Mathf.Deg2Rad;
                    _localDirs[idx] = new Vector3(Mathf.Sin(rad), 0f, Mathf.Cos(rad)).normalized;
                    _rayRanges[idx] = hRange;
                    _rayIsLowerTier[idx] = false;
                    _rayIsForwardArc[idx] = Mathf.Abs(deg) <= 45.1f;
                    idx++;
                }

                // Tier 1 & Tier 2: 10 upper (+elev) and 10 lower (-elev) rays covering full 360 deg
                float[] vertAzimuths = { 0f, 22f, -22f, 45f, -45f, 75f, -75f, 115f, -115f, 180f };
                float elevRad = Mathf.Clamp(_comp.verticalTierElevationDeg, 8f, 45f) * Mathf.Deg2Rad;
                float cosE = Mathf.Cos(elevRad);
                float sinE = Mathf.Sin(elevRad);
                float tierRange = Mathf.Max(5f, _comp.verticalTierRange);

                for (int k = 0; k < vertAzimuths.Length; k++)
                {
                    float deg = vertAzimuths[k];
                    float az = deg * Mathf.Deg2Rad;
                    _localDirs[idx] = new Vector3(Mathf.Sin(az) * cosE, sinE, Mathf.Cos(az) * cosE).normalized;
                    _rayRanges[idx] = tierRange;
                    _rayIsLowerTier[idx] = false;
                    _rayIsForwardArc[idx] = Mathf.Abs(deg) <= 45.1f;
                    idx++;
                }

                for (int k = 0; k < vertAzimuths.Length; k++)
                {
                    float deg = vertAzimuths[k];
                    float az = deg * Mathf.Deg2Rad;
                    _localDirs[idx] = new Vector3(Mathf.Sin(az) * cosE, -sinE, Mathf.Cos(az) * cosE).normalized;
                    _rayRanges[idx] = tierRange;
                    _rayIsLowerTier[idx] = true;
                    _rayIsForwardArc[idx] = Mathf.Abs(deg) <= 45.1f;
                    idx++;
                }
            }

            public ObservationSpec GetObservationSpec() => _spec;
            public CompressionSpec GetCompressionSpec() => CompressionSpec.Default();
            public string GetName() => string.IsNullOrEmpty(_comp.sensorName) ? "RealisticLidar3D" : _comp.sensorName;
            public byte[] GetCompressedObservation() => null;

            public void Reset()
            {
                float maxR = Mathf.Max(5f, _comp.horizontalRange);
                MinStaticObstacleDistance = maxR;
                MinHorizontalObstacleDistance = maxR;
                MinForwardObstacleDistance = maxR;

                for (int i = 0; i < RayCount; i++)
                {
                    int o = i * ChannelsPerRay;
                    _obsBuffer[o] = 1f;
                    _obsBuffer[o + 1] = 0f;
                    _obsBuffer[o + 2] = 0f;
                }
            }

            public void Update()
            {
                if (_comp == null) return;

                Transform tr = _comp.transform;
                DroneController dc = _comp.droneController;
                PursuitArenaManager arena = _comp.ownerAgent != null ? _comp.ownerAgent.arena : null;

                float s2r = arena != null ? arena.ActiveSimToRealScale : (dc != null ? dc.SimToRealScale : 0f);
                float noiseScale = arena != null ? arena.ActiveSensorNoiseScale : s2r;
                bool jammed = dc != null && dc.IsJammed;

                // Sensor mounting orientation: IMU-compensated solid-state 3D depth/LiDAR
                Quaternion baseRot = tr.rotation;
                if (dc != null && s2r > 0.001f)
                {
                    float tiltWeight = (1f - Mathf.Clamp01(_comp.imuTiltStabilization)) * s2r;
                    if (tiltWeight > 0.001f)
                    {
                        Vector3 effectiveUp = Vector3.Slerp(Vector3.up, dc.CurrentThrustAxisWorld, tiltWeight).normalized;
                        Quaternion tiltDelta = Quaternion.FromToRotation(Vector3.up, effectiveUp);
                        baseRot = tiltDelta * baseRot;
                    }
                }

                Vector3 originBase = tr.position;
                int mask = _comp.rayLayerMask.value;
                float radius = Mathf.Clamp(_comp.sphereCastRadius, 0.05f, 0.45f);
                float noiseMult = Mathf.Max(0f, noiseScale) * (jammed ? 1.85f : 1.0f);
                float jitterRad = _comp.maxAngularJitterDeg * s2r * (jammed ? 1.5f : 1.0f) * Mathf.Deg2Rad;
                float dropoutBase = (_comp.baseDropoutRate + (jammed ? 0.05f : 0f)) * s2r;
                float falseEchoProb = (_comp.baseFalseEchoRate + (jammed ? 0.012f : 0f)) * s2r;

                float minStatic = _comp.horizontalRange;
                float minHoriz = _comp.horizontalRange;
                float minForward = _comp.horizontalRange;

                for (int i = 0; i < RayCount; i++)
                {
                    int o = i * ChannelsPerRay;
                    float maxRange = _rayRanges[i];

                    Vector3 worldDir = baseRot * _localDirs[i];
                    if (jitterRad > 1e-4f)
                    {
                        Vector3 j = new Vector3(
                            Random.Range(-jitterRad, jitterRad),
                            Random.Range(-jitterRad, jitterRad),
                            Random.Range(-jitterRad, jitterRad));
                        worldDir = (worldDir + j).normalized;
                    }

                    int hitCount = Physics.SphereCastNonAlloc(
                        originBase,
                        radius,
                        worldDir,
                        _hitScratch,
                        maxRange,
                        mask,
                        QueryTriggerInteraction.Ignore);

                    bool foundHit = false;
                    float bestDist = maxRange;
                    RaycastHit bestHit = default;

                    for (int h = 0; h < hitCount; h++)
                    {
                        Collider col = _hitScratch[h].collider;
                        if (col == null) continue;
                        Transform hitTr = col.transform;
                        if (hitTr == tr || hitTr.IsChildOf(tr)) continue;

                        float d = Mathf.Max(0.20f, _hitScratch[h].distance);
                        if (d < bestDist)
                        {
                            bestDist = d;
                            bestHit = _hitScratch[h];
                            foundHit = true;
                        }
                    }

                    bool isDroneHit = foundHit &&
                        (bestHit.collider.CompareTag("Interceptor") || bestHit.collider.CompareTag("Intruder"));

                    // Record exact physical clearance to non-drone static/vehicle obstacles before sensor dropouts
                    if (foundHit && !isDroneHit)
                    {
                        if (bestDist < minStatic) minStatic = bestDist;
                        if (!_rayIsLowerTier[i] && bestDist < minHoriz) minHoriz = bestDist;
                        if (_rayIsForwardArc[i] && bestDist < minForward) minForward = bestDist;
                    }

                    // Physical 1/d^2 return signal: never drop out close-range walls (<10m); only oblique misses at medium/long range
                    if (foundHit && dropoutBase > 0.0001f && bestDist > 10.0f)
                    {
                        float rangeFactor = Mathf.Clamp01((bestDist - 10.0f) / 14.0f);
                        float grazing = 1f - Mathf.Abs(Vector3.Dot(worldDir, bestHit.normal));
                        float pDrop = Mathf.Clamp01(dropoutBase * rangeFactor * (1f + 1.8f * grazing * grazing));
                        if (Random.value < pDrop)
                        {
                            foundHit = false;
                        }
                    }

                    if (foundHit)
                    {
                        float noisyDist = bestDist;
                        if (noiseMult > 0.001f)
                        {
                            float sigma = (0.04f + 0.012f * bestDist) * noiseMult;
                            noisyDist = Mathf.Clamp(bestDist + SampleGaussian(sigma), 0.20f, maxRange);
                        }

                        _obsBuffer[o] = CompressRange(noisyDist, maxRange);
                        _obsBuffer[o + 1] = isDroneHit ? 0f : 1f;
                        _obsBuffer[o + 2] = isDroneHit ? 1f : 0f;
                    }
                    else if (falseEchoProb > 0.0001f && Random.value < falseEchoProb)
                    {
                        // Spurious false echo only in mid/far range (>12m) so phantom hits don't cause panic braking
                        float spuriousMeters = Random.Range(12.0f, maxRange * 0.85f);
                        _obsBuffer[o] = CompressRange(spuriousMeters, maxRange);
                        _obsBuffer[o + 1] = 1f;
                        _obsBuffer[o + 2] = 0f;
                    }
                    else
                    {
                        _obsBuffer[o] = 1f;
                        _obsBuffer[o + 1] = 0f;
                        _obsBuffer[o + 2] = 0f;
                    }
                }

                MinStaticObstacleDistance = minStatic;
                MinHorizontalObstacleDistance = minHoriz;
                MinForwardObstacleDistance = minForward;
            }

            public int Write(ObservationWriter writer)
            {
                for (int i = 0; i < TotalObsSize; i++)
                {
                    writer[i] = _obsBuffer[i];
                }
                return TotalObsSize;
            }

            private static float SampleGaussian(float sigma)
            {
                float u1 = Mathf.Max(1e-6f, Random.value);
                float u2 = Random.value;
                float z = Mathf.Sqrt(-2f * Mathf.Log(u1)) * Mathf.Cos(2f * Mathf.PI * u2);
                return Mathf.Clamp(z, -3f, 3f) * sigma;
            }
        }
    }
}
