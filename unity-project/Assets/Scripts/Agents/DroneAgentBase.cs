using Unity.MLAgents;
using Unity.MLAgents.Actuators;
using UnityEngine;
using RLSwarm.Arena;
using RLSwarm.Drones;

namespace RLSwarm.Agents
{
    [RequireComponent(typeof(DroneController))]
    public abstract class DroneAgentBase : Agent
    {
        public const int EntityObsSize = 10;

        [Header("References")]
        public PursuitArenaManager arena;
        public DroneController droneController;
        public RealisticLidar3DSensorComponent lidarSensor;
        public ObstacleSafetyShield safetyShield;

        [Header("Heuristic Preview")]
        [Tooltip("When playing without ML-Agents or an ONNX model, fly with a simple built-in autopilot unless WASD/EQ/Arrows are pressed.")]
        public bool enableAutopilotInHeuristic = true;

        /// <summary>
        /// Normalized exposure [0, 1] inside a No-Fly / Jamming hazard zone. At 1.0 the drone crashes.
        /// </summary>
        public float JammingExposure { get; set; }

        private float _prevActRight;
        private float _prevActUp;
        private float _prevActFwd;
        private float _prevActYaw;
        private bool _hasPrevAction;
        private float _lastShieldIntervention;
        private int _shieldSampleCount;
        private int _shieldActiveCount;
        private float _shieldInterventionSum;

        protected float LastShieldIntervention => _lastShieldIntervention;
        protected virtual bool IsExemptFromFloorClearancePenalty => false;

        /// <summary>Fraction of RL decision steps in this episode where the CBF safety shield intervened (&gt;0.05).</summary>
        public float EpisodeShieldActiveRate => _shieldSampleCount > 0 ? (float)_shieldActiveCount / _shieldSampleCount : 0f;

        /// <summary>Mean CBF safety shield intervention magnitude [0,1] across RL decision steps in this episode.</summary>
        public float EpisodeShieldMeanIntervention => _shieldSampleCount > 0 ? _shieldInterventionSum / _shieldSampleCount : 0f;

        public override void Initialize()
        {
            if (droneController == null)
            {
                droneController = GetComponent<DroneController>();
            }
            if (lidarSensor == null)
            {
                lidarSensor = GetComponent<RealisticLidar3DSensorComponent>();
            }
            if (safetyShield == null)
            {
                safetyShield = GetComponent<ObstacleSafetyShield>();
            }

            // Episode termination is synchronized centrally by PursuitArenaManager.
            MaxStep = 0;
        }

        public override void OnEpisodeBegin()
        {
            _hasPrevAction = false;
            _prevActRight = _prevActUp = _prevActFwd = _prevActYaw = 0f;
            _lastShieldIntervention = 0f;
            _shieldSampleCount = 0;
            _shieldActiveCount = 0;
            _shieldInterventionSum = 0f;
            if (safetyShield != null) safetyShield.ResetState();
        }

        public override void OnActionReceived(ActionBuffers actions)
        {
            if (droneController == null) return;
            if (arena != null && arena.SimulationPaused)
            {
                droneController.SetControlInputs(0f, 0f, 0f, 0f);
                return;
            }
            var continuous = actions.ContinuousActions;
            if (continuous.Length < 4) return;

            float r = Mathf.Clamp(continuous[0], -1f, 1f);
            float u = Mathf.Clamp(continuous[1], -1f, 1f);
            float f = Mathf.Clamp(continuous[2], -1f, 1f);
            float y = Mathf.Clamp(continuous[3], -1f, 1f);

            // Symmetric motor-energy smoothness cost: strong during curriculum to prevent spastic bang-bang control,
            // with a tiny physical rotor-acceleration floor (-0.0004) kept in Stage 4 so flight stays smooth forever.
            if (_hasPrevAction && arena != null)
            {
                float dr = r - _prevActRight;
                float du = u - _prevActUp;
                float df = f - _prevActFwd;
                float dy = y - _prevActYaw;
                float sqrJerk = dr * dr + du * du + df * df + 0.65f * dy * dy;
                float smoothnessWeight = 0.0004f + 0.0024f * arena.ActiveShapingWeight;
                AddReward(-smoothnessWeight * sqrJerk);
            }

            // Penalize triggering the short-range CBF safety shield & flying inside 3.0m wall clearance
            // so the RL policy learns to anticipate buildings early and fly clean, wide corridors on its own.
            _lastShieldIntervention = safetyShield != null ? safetyShield.ConsumePeakIntervention() : 0f;
            _shieldSampleCount++;
            _shieldInterventionSum += _lastShieldIntervention;
            if (_lastShieldIntervention > 0.05f)
            {
                _shieldActiveCount++;
                AddReward(-0.014f * _lastShieldIntervention * _lastShieldIntervention);
            }

            if (lidarSensor != null)
            {
                float minClear = IsExemptFromFloorClearancePenalty
                    ? lidarSensor.MinHorizontalObstacleDistance
                    : lidarSensor.MinStaticObstacleDistance;
                const float softMargin = 3.0f;
                if (minClear < softMargin)
                {
                    float danger = (softMargin - minClear) / softMargin;
                    AddReward(-0.006f * danger * danger);
                }
            }

            _prevActRight = r;
            _prevActUp = u;
            _prevActFwd = f;
            _prevActYaw = y;
            _hasPrevAction = true;

            droneController.SetControlInputs(r, u, f, y);
        }

        public override void Heuristic(in ActionBuffers actionsOut)
        {
            var continuous = actionsOut.ContinuousActions;
            if (continuous.Length < 4) return;

            float right = 0f;
            float forward = 0f;
            float up = 0f;
            float yaw = 0f;

            if (Input.GetKey(KeyCode.D)) right += 1f;
            if (Input.GetKey(KeyCode.A)) right -= 1f;
            if (Input.GetKey(KeyCode.W)) forward += 1f;
            if (Input.GetKey(KeyCode.S)) forward -= 1f;
            if (Input.GetKey(KeyCode.E)) up += 1f;
            if (Input.GetKey(KeyCode.Q)) up -= 1f;
            if (Input.GetKey(KeyCode.RightArrow)) yaw += 1f;
            if (Input.GetKey(KeyCode.LeftArrow)) yaw -= 1f;

            bool hasManualInput = right != 0f || forward != 0f || up != 0f || yaw != 0f;
            if (!hasManualInput && enableAutopilotInHeuristic && arena != null)
            {
                ComputeAutopilotHeuristic(out right, out up, out forward, out yaw);
            }

            continuous[0] = right;
            continuous[1] = up;
            continuous[2] = forward;
            continuous[3] = yaw;
        }

        protected virtual void ComputeAutopilotHeuristic(out float right, out float up, out float forward, out float yaw)
        {
            right = 0f;
            up = 0f;
            forward = 0f;
            yaw = 0f;
        }

        protected void SteerTowardWorldDirection(Vector3 worldDir, out float right, out float up, out float forward, out float yaw)
        {
            if (worldDir.sqrMagnitude < 0.0001f)
            {
                right = up = forward = yaw = 0f;
                return;
            }
            Vector3 localDir = WorldToYawLocal(worldDir.normalized);
            right = Mathf.Clamp(localDir.x, -1f, 1f);
            up = Mathf.Clamp(localDir.y, -1f, 1f);
            forward = Mathf.Clamp(localDir.z, -1f, 1f);
            float yawAngleRad = Mathf.Atan2(localDir.x, localDir.z);
            yaw = Mathf.Clamp(yawAngleRad / 0.8f, -1f, 1f);
        }

        protected Vector3 WorldToYawLocal(Vector3 worldVec)
        {
            return transform.InverseTransformDirection(worldVec);
        }

        /// <summary>
        /// Smooth radial compression v / (|v| + halfScale) in local yaw frame.
        /// Preserves exact 3D bearing across 550m while giving 14x-28x sharper precision at 3-30m
        /// for terminal capture, kamikaze ground dives, and close-range dogfight evasion.
        /// </summary>
        protected Vector3 SoftNormalizeRelPos(Vector3 worldOffset, float halfScale = 25.0f)
        {
            Vector3 local = WorldToYawLocal(worldOffset);
            float mag = local.magnitude;
            return mag > 0.0001f ? local / (mag + halfScale) : Vector3.zero;
        }

        protected static float SoftNormalizeDistance(float distMeters, float halfScale = 25.0f)
        {
            return distMeters > 0f ? distMeters / (distMeters + halfScale) : 0f;
        }

        protected Vector3 GetNormalizedLocalVelocity()
        {
            Vector3 worldVel = droneController.LinearVelocity;
            if (arena != null)
            {
                worldVel = arena.ApplyOnboardVelocityNoise(worldVel, droneController.IsJammed);
            }
            Vector3 localVel = WorldToYawLocal(worldVel);
            float maxH = Mathf.Max(1f, droneController.config.maxHorizontalSpeed);
            float maxV = Mathf.Max(1f, droneController.config.maxVerticalSpeed);
            return new Vector3(
                Mathf.Clamp(localVel.x / maxH, -2f, 2f),
                Mathf.Clamp(localVel.y / maxV, -2f, 2f),
                Mathf.Clamp(localVel.z / maxH, -2f, 2f)
            );
        }

        /// <summary>
        /// Map-size-agnostic onboard height & airspace margin observation (3 floats):
        /// [SoftNormalized AGL (laser/baro), horizontal geofence margin, ceiling margin].
        /// Replaces privileged absolute arena coordinates so policies transfer to any map or sloped Cesium terrain.
        /// </summary>
        protected Vector3 GetNormalizedAglAndGeofence()
        {
            float aglNorm = SoftNormalizeDistance(droneController.CurrentAglMeters, 20.0f);
            if (arena == null) return new Vector3(aglNorm, 1f, 1f);
            arena.GetGeofenceMargins(transform.position, out float horizMargin, out float ceilMargin);
            return new Vector3(
                aglNorm,
                Mathf.Clamp01(horizMargin / 60.0f),
                Mathf.Clamp01(ceilMargin / 30.0f)
            );
        }

        /// <summary>
        /// Real onboard IMU attitude tilt & ESC collective thrust observation (3 floats):
        /// [rollTiltSin, pitchTiltSin, normalizedThrustUsage].
        /// Replaces privileged direct 3D anemometer readings; policy infers wind & battery sag from tilt vs velocity.
        /// </summary>
        protected Vector3 GetNormalizedImuAttitudeAndThrust()
        {
            Vector2 tilt = droneController.LocalImuTiltXZ;
            return new Vector3(tilt.x, tilt.y, droneController.NormalizedThrustUsage);
        }

        /// <summary>
        /// Real onboard obstacle clearance & safety-shield feedback (2 floats):
        /// [SoftNormalized min static obstacle distance (halfScale=8m), last CBF shield intervention [0,1]].
        /// </summary>
        protected Vector2 GetObstacleClearanceAndShieldObs()
        {
            float minDist = lidarSensor != null ? lidarSensor.MinStaticObstacleDistance : 45.0f;
            return new Vector2(
                SoftNormalizeDistance(minDist, 8.0f),
                Mathf.Clamp01(_lastShieldIntervention)
            );
        }
    }
}
