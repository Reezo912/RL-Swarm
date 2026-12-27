using UnityEngine;

namespace RLSwarm.Drones
{
    /// <summary>
    /// Sim-to-Real quadrotor physics with an inner PX4-style Offboard Velocity controller:
    /// - Real Unity gravity (Rigidbody.useGravity = true)
    /// - Physical thrust vectoring: horizontal acceleration only comes from tilting the rotor thrust axis
    /// - Shared finite thrust budget (TWR) across vertical climb and lateral maneuvering
    /// - Per-episode Domain Randomization of TWR, drag, attitude/motor lag, max tilt & motor trim bias
    /// - Realistic battery voltage/TWR sag over the sortie
    /// - FIFO offboard control latency (40-140ms at full Sim-to-Real scale) + actuator jitter
    /// - Proximity aerodynamics: Cheeseman-Bennett ground effect (<2.2m AGL) & inter-drone downwash
    /// - Real downward raycast AGL altimeter (works on flat OSM, rooftops, viaducts, and sloped Cesium terrain)
    /// </summary>
    [RequireComponent(typeof(Rigidbody))]
    public class DroneController : MonoBehaviour
    {
        private const int MaxActionDelaySteps = 12; // Up to 240ms at 50Hz FixedUpdate

        [Header("Dynamics (Nominal Baseline)")]
        public DroneDynamicsConfig config = DroneDynamicsConfig.DefaultInterceptor;

        [Header("Environment Interactions")]
        [Tooltip("Commanded speed factor while inside a Jamming / No-Fly hazard zone.")]
        public float jammedSpeedFactor = 0.55f;

        [Tooltip("Maximum thrust-to-weight factor while jammed (degrades climb/agility while staying airborne).")]
        public float jammedThrustFactor = 0.65f;

        [Tooltip("Effective single-rotor radius (m) used for ground-effect calculation.")]
        public float effectiveRotorRadius = 0.24f;

        [Header("Safety Shield (Optional Short-Range CBF Collision Filter)")]
        public ObstacleSafetyShield safetyShield;

        [Header("Visuals (optional)")]
        public Transform visualRoot;
        public Transform[] rotors;
        public TrailRenderer trailRenderer;

        private Rigidbody _rb;
        private bool _allowLowGroundDive;

        // Per-episode domain-randomized physical parameters
        private DroneDynamicsConfig _activeConfig;
        private float _simToRealScale;
        private Vector3 _trimAccelBias;
        private float _batteryLevel = 1.0f;
        private float _batteryDrainPerSec = 0.0022f;

        // Pending offboard setpoints + FIFO action latency buffer
        private Vector3 _pendingLocalDir;
        private float _pendingYawRate;
        private readonly Vector3[] _delayDirBuf = new Vector3[MaxActionDelaySteps];
        private readonly float[] _delayYawBuf = new float[MaxActionDelaySteps];
        private int _delayHead;
        private int _actionDelaySteps;

        private float _speedMultiplier = 1.0f;
        private Vector3 _externalWindVelocity;
        private Vector3 _externalDownwashAccel;
        private bool _isJammed;
        private int _aglLayerMask = 1;
        private float _currentAglMeters = 10f;

        // Physical quadrotor inner state (includes PX4 setpoint smoother & yaw rotational inertia)
        private Vector3 _currentThrustAxis = Vector3.up;
        private float _currentThrustAccel = 9.81f;
        private Vector3 _smoothedCmdDir;
        private float _smoothedCmdYaw;
        private float _currentYawVelDeg;

        public Rigidbody Body
        {
            get
            {
                if (_rb == null) _rb = GetComponent<Rigidbody>();
                return _rb;
            }
        }

        public DroneDynamicsConfig ActiveConfig => _activeConfig.maxHorizontalSpeed > 0.1f ? _activeConfig : config;

        public float EffectiveMaxHorizontalSpeed =>
            ActiveConfig.maxHorizontalSpeed * _speedMultiplier * (_isJammed ? jammedSpeedFactor : 1.0f);

        public float EffectiveMaxVerticalSpeed =>
            ActiveConfig.maxVerticalSpeed * _speedMultiplier * (_isJammed ? jammedSpeedFactor : 1.0f);

        public float EffectiveMaxDescentSpeed
        {
            get
            {
                float baseDesc = ActiveConfig.maxDescentSpeed > 0.1f ? ActiveConfig.maxDescentSpeed : ActiveConfig.maxVerticalSpeed;
                return baseDesc * _speedMultiplier * (_isJammed ? jammedSpeedFactor : 1.0f);
            }
        }

        public Vector3 ExternalWindVelocity => _externalWindVelocity;
        public Vector3 ExternalDownwashAccel => _externalDownwashAccel;
        public bool IsJammed => _isJammed;
        public Vector3 CurrentThrustAxisWorld => _currentThrustAxis;
        public float CurrentThrustAccel => _currentThrustAccel;
        public float BatteryLevel => _batteryLevel;
        public float CurrentAglMeters => _currentAglMeters;
        public int ActiveActionDelaySteps => _actionDelaySteps;
        public float SimToRealScale => _simToRealScale;

        /// <summary>Normalized thrust usage in [0, 1] relative to nominal maximum TWR.</summary>
        public float NormalizedThrustUsage
        {
            get
            {
                float g = Mathf.Max(0.1f, -Physics.gravity.y);
                float maxT = Mathf.Max(g * 1.2f, ActiveConfig.maxThrustToWeight * g);
                return Mathf.Clamp01(_currentThrustAccel / maxT);
            }
        }

        /// <summary>Current physical tilt angle from vertical in degrees.</summary>
        public float CurrentTiltDegrees => Vector3.Angle(Vector3.up, _currentThrustAxis);

        /// <summary>
        /// Body-frame (yaw-aligned) IMU thrust tilt components (x = right/roll, y = forward/pitch) in [-1, 1].
        /// Directly measurable by an onboard IMU on a real quadrotor.
        /// </summary>
        public Vector2 LocalImuTiltXZ
        {
            get
            {
                Vector3 localAxis = Quaternion.Inverse(transform.rotation) * _currentThrustAxis;
                return new Vector2(Mathf.Clamp(localAxis.x, -1f, 1f), Mathf.Clamp(localAxis.z, -1f, 1f));
            }
        }

        public Vector3 LinearVelocity
        {
            get
            {
#if UNITY_6000_0_OR_NEWER
                return Body.linearVelocity;
#else
                return Body.velocity;
#endif
            }
            private set
            {
#if UNITY_6000_0_OR_NEWER
                Body.linearVelocity = value;
#else
                Body.velocity = value;
#endif
            }
        }

        private void Awake()
        {
            _rb = GetComponent<Rigidbody>();
            if (safetyShield == null) safetyShield = GetComponent<ObstacleSafetyShield>();
            _activeConfig = config;
            ConfigureRigidbody();
        }

        public void ConfigureRigidbody()
        {
            Rigidbody rb = Body;
            rb.useGravity = true;
            rb.interpolation = RigidbodyInterpolation.Interpolate;
            rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            // Physics collider stays yaw-aligned while actual thrust forces & realistic LiDAR follow _currentThrustAxis.
            rb.constraints = RigidbodyConstraints.FreezeRotationX | RigidbodyConstraints.FreezeRotationZ;
#if UNITY_6000_0_OR_NEWER
            // Aerodynamic drag & yaw inertia are integrated explicitly in FixedUpdate (zero damping avoids attenuating MoveRotation).
            rb.linearDamping = 0f;
            rb.angularDamping = 0f;
#else
            rb.drag = 0f;
            rb.angularDrag = 0f;
#endif
        }

        public void SetAglLayerMask(int layerMask)
        {
            _aglLayerMask = layerMask != 0 ? layerMask : 1;
            if (safetyShield != null)
            {
                safetyShield.staticObstacleMask = _aglLayerMask;
            }
        }

        public void SetAllowLowGroundDive(bool allow)
        {
            _allowLowGroundDive = allow;
        }

        public void SetSpeedMultiplier(float multiplier)
        {
            _speedMultiplier = Mathf.Clamp(multiplier, 0.3f, 2.0f);
        }

        public void SetEnvironmentState(Vector3 windVelocity, bool isJammed)
        {
            _externalWindVelocity = windVelocity;
            _isJammed = isJammed;
        }

        public void SetExternalDownwashAccel(Vector3 downwashAccel)
        {
            _externalDownwashAccel = downwashAccel;
        }

        /// <summary>
        /// Sets normalized offboard velocity commands in [-1, 1]:
        /// right (lateral), up (vertical), forward (longitudinal), yawRate.
        /// </summary>
        public void SetControlInputs(float right, float up, float forward, float yawRate)
        {
            Vector2 horiz = new Vector2(Mathf.Clamp(right, -1f, 1f), Mathf.Clamp(forward, -1f, 1f));
            if (horiz.sqrMagnitude > 1f)
            {
                horiz.Normalize();
            }

            _pendingLocalDir = new Vector3(horiz.x, Mathf.Clamp(up, -1f, 1f), horiz.y);
            _pendingYawRate = Mathf.Clamp(yawRate, -1f, 1f);
        }

        public void ResetState(Vector3 worldPosition, Quaternion worldRotation)
        {
            ResetState(worldPosition, worldRotation, simToRealScale: 0f);
        }

        public void ResetState(Vector3 worldPosition, Quaternion worldRotation, float simToRealScale)
        {
            ConfigureRigidbody();
            float g = Mathf.Max(0.1f, -Physics.gravity.y);
            _simToRealScale = Mathf.Clamp01(simToRealScale);
            ApplyDomainRandomization(_simToRealScale);

            _pendingLocalDir = Vector3.zero;
            _pendingYawRate = 0f;
            _delayHead = 0;
            for (int i = 0; i < MaxActionDelaySteps; i++)
            {
                _delayDirBuf[i] = Vector3.zero;
                _delayYawBuf[i] = 0f;
            }

            _externalWindVelocity = Vector3.zero;
            _externalDownwashAccel = Vector3.zero;
            _isJammed = false;
            _allowLowGroundDive = false;
            if (safetyShield != null) safetyShield.ResetState();
            _currentThrustAxis = Vector3.up;
            _currentThrustAccel = g;
            _smoothedCmdDir = Vector3.zero;
            _smoothedCmdYaw = 0f;
            _currentYawVelDeg = 0f;

            transform.SetPositionAndRotation(worldPosition, worldRotation);
            Body.position = worldPosition;
            Body.rotation = worldRotation;
            if (!Body.isKinematic)
            {
                LinearVelocity = Vector3.zero;
                Body.angularVelocity = Vector3.zero;
            }

            if (visualRoot != null)
            {
                visualRoot.localRotation = Quaternion.identity;
            }

            if (trailRenderer != null)
            {
                trailRenderer.Clear();
            }

            UpdateAglMeasurement(worldPosition);
        }

        private void ApplyDomainRandomization(float s)
        {
            _activeConfig = config;
            if (s <= 0.001f)
            {
                _actionDelaySteps = 0;
                _trimAccelBias = Vector3.zero;
                _batteryLevel = 1.0f;
                _batteryDrainPerSec = 0f;
                return;
            }

            float Jitter(float negFrac, float posFrac) => 1f + Random.Range(-negFrac, posFrac) * s;

            _activeConfig.maxHorizontalSpeed = config.maxHorizontalSpeed * Jitter(0.12f, 0.12f);
            _activeConfig.maxVerticalSpeed = config.maxVerticalSpeed * Jitter(0.12f, 0.12f);
            float nomDesc = config.maxDescentSpeed > 0.1f ? config.maxDescentSpeed : config.maxVerticalSpeed;
            _activeConfig.maxDescentSpeed = nomDesc * Jitter(0.10f, 0.12f);
            _activeConfig.velocityResponseTime = Mathf.Max(0.12f, config.velocityResponseTime * Jitter(0.20f, 0.24f));
            float nomSmooth = config.commandSmoothingTime > 0.005f ? config.commandSmoothingTime : 0.10f;
            _activeConfig.commandSmoothingTime = Mathf.Max(0.03f, nomSmooth * Jitter(0.18f, 0.22f));
            float nomYawTau = config.yawResponseTime > 0.005f ? config.yawResponseTime : 0.13f;
            _activeConfig.yawResponseTime = Mathf.Max(0.04f, nomYawTau * Jitter(0.20f, 0.24f));
            _activeConfig.maxYawRate = config.maxYawRate * Jitter(0.18f, 0.18f);
            _activeConfig.maxThrustToWeight = Mathf.Max(1.65f, config.maxThrustToWeight * Jitter(0.22f, 0.20f));
            _activeConfig.maxTiltAngleDegrees = Mathf.Clamp(config.maxTiltAngleDegrees * Jitter(0.14f, 0.14f), 20f, 58f);
            _activeConfig.maxTiltRateDegPerSec = config.maxTiltRateDegPerSec * Jitter(0.20f, 0.20f);
            _activeConfig.attitudeResponseTime = Mathf.Max(0.03f, config.attitudeResponseTime * Jitter(0.25f, 0.28f));
            _activeConfig.motorResponseTime = Mathf.Max(0.015f, config.motorResponseTime * Jitter(0.25f, 0.32f));
            _activeConfig.linearDragCoeff = Mathf.Max(0.04f, config.linearDragCoeff * Jitter(0.28f, 0.32f));
            _activeConfig.quadraticDragCoeff = Mathf.Max(0.004f, config.quadraticDragCoeff * Jitter(0.28f, 0.32f));
            float nomVertDrag = config.verticalDragMultiplier > 0.1f ? config.verticalDragMultiplier : 1.45f;
            _activeConfig.verticalDragMultiplier = Mathf.Clamp(nomVertDrag * Jitter(0.15f, 0.18f), 1.05f, 2.0f);

            // 40-140ms (2-7 ticks at 50Hz) realistic PX4 Offboard + radio control loop latency
            _actionDelaySteps = Mathf.Clamp(Mathf.RoundToInt(Random.Range(2.0f, 7.0f) * s), 1, MaxActionDelaySteps - 1);

            // Small constant motor/CG trim bias per episode
            float biasAng = Random.Range(0f, Mathf.PI * 2f);
            float biasMag = Random.Range(0f, 0.35f) * s;
            _trimAccelBias = new Vector3(Mathf.Cos(biasAng) * biasMag, 0f, Mathf.Sin(biasAng) * biasMag);

            // Randomized initial battery state (65-100%) + realistic sortie drain
            _batteryLevel = Mathf.Lerp(1.0f, Random.Range(0.65f, 1.0f), s);
            _batteryDrainPerSec = 0.0024f * s;
        }

        private void UpdateAglMeasurement(Vector3 pos)
        {
            // Probe strictly against non-drone static/ground/terrain layers (Default + Obstacle)
            if (Physics.Raycast(pos, Vector3.down, out RaycastHit hit, 140f, _aglLayerMask, QueryTriggerInteraction.Ignore))
            {
                _currentAglMeters = Mathf.Max(0f, hit.distance);
            }
            else
            {
                _currentAglMeters = Mathf.Max(0f, pos.y);
            }
        }

        private void FixedUpdate()
        {
            if (Body.isKinematic) return;
            float dt = Time.fixedDeltaTime;
            if (dt <= 0f) return;

            float g = Mathf.Max(0.1f, -Physics.gravity.y);
            DroneDynamicsConfig cfg = ActiveConfig;

            // Update downward laser/baro AGL measurement (works on OSM rooftops, viaducts, and sloped Cesium terrain)
            UpdateAglMeasurement(Body.position);

            // 0. Push latest command into FIFO latency ring buffer & pop delayed command
            _delayHead = (_delayHead + 1) % MaxActionDelaySteps;
            Vector3 cmdIn = _pendingLocalDir;
            float yawIn = _pendingYawRate;
            if (_simToRealScale > 0.001f)
            {
                float jitter = 0.008f * _simToRealScale;
                cmdIn = new Vector3(
                    Mathf.Clamp(cmdIn.x + Random.Range(-jitter, jitter), -1f, 1f),
                    Mathf.Clamp(cmdIn.y + Random.Range(-jitter, jitter), -1f, 1f),
                    Mathf.Clamp(cmdIn.z + Random.Range(-jitter, jitter), -1f, 1f));
                yawIn = Mathf.Clamp(yawIn + Random.Range(-jitter, jitter), -1f, 1f);
            }
            _delayDirBuf[_delayHead] = cmdIn;
            _delayYawBuf[_delayHead] = yawIn;

            int readIdx = (_delayHead - _actionDelaySteps + MaxActionDelaySteps) % MaxActionDelaySteps;
            Vector3 rawCmdDir = _delayDirBuf[readIdx];
            float rawCmdYaw = _delayYawBuf[readIdx];

            // 0b. PX4 Offboard Reference Shaper (first-order setpoint smoother eliminating 10Hz step-input jitter)
            float tauCmd = cfg.commandSmoothingTime > 0.005f ? cfg.commandSmoothingTime : 0.10f;
            float cmdAlpha = 1f - Mathf.Exp(-dt / tauCmd);
            _smoothedCmdDir = Vector3.Lerp(_smoothedCmdDir, rawCmdDir, cmdAlpha);
            _smoothedCmdYaw = Mathf.Lerp(_smoothedCmdYaw, rawCmdYaw, cmdAlpha);

            // 1. Yaw rate integration with rotational inertia (clear any collision torque before MoveRotation)
            float tauYaw = cfg.yawResponseTime > 0.005f ? cfg.yawResponseTime : 0.13f;
            float yawAlpha = 1f - Mathf.Exp(-dt / tauYaw);
            _currentYawVelDeg = Mathf.Lerp(_currentYawVelDeg, _smoothedCmdYaw * cfg.maxYawRate, yawAlpha);
            float deltaYaw = _currentYawVelDeg * dt;
            Body.angularVelocity = Vector3.zero;
            Quaternion nextRot = Quaternion.Normalize(Body.rotation * Quaternion.Euler(0f, deltaYaw, 0f));
            Body.MoveRotation(nextRot);

            Vector3 rightDir = nextRot * Vector3.right;
            Vector3 forwardDir = nextRot * Vector3.forward;

            // 2. Inner PX4-style velocity tracker with real mass inertia & faster gravity-assisted dives
            Vector3 vel = LinearVelocity;
            float vertMax = _smoothedCmdDir.y >= 0f ? EffectiveMaxVerticalSpeed : EffectiveMaxDescentSpeed;
            Vector3 targetVelocity =
                rightDir * (_smoothedCmdDir.x * EffectiveMaxHorizontalSpeed) +
                Vector3.up * (_smoothedCmdDir.y * vertMax) +
                forwardDir * (_smoothedCmdDir.z * EffectiveMaxHorizontalSpeed);

            if (safetyShield != null)
            {
                targetVelocity = safetyShield.FilterTargetVelocity(
                    Body.position,
                    nextRot,
                    vel,
                    targetVelocity,
                    EffectiveMaxHorizontalSpeed,
                    Mathf.Max(EffectiveMaxVerticalSpeed, EffectiveMaxDescentSpeed),
                    _allowLowGroundDive);
            }

            float tauV = Mathf.Max(0.06f, cfg.velocityResponseTime);
            // Nominal still-air anisotropic drag feedforward (randomized drag & wind remain real physical disturbances)
            float nomVertDragMult = config.verticalDragMultiplier > 0.1f ? config.verticalDragMultiplier : 1.45f;
            float nomDragK = config.linearDragCoeff + config.quadraticDragCoeff * vel.magnitude;
            Vector3 nominalDragFF = new Vector3(nomDragK * vel.x, nomDragK * nomVertDragMult * vel.y, nomDragK * vel.z);
            Vector3 desiredNetAccel = (targetVelocity - vel) / tauV + nominalDragFF;

            // 3. Required specific thrust vector to counter gravity and produce desiredNetAccel
            Vector3 desiredThrustVec = desiredNetAccel + new Vector3(0f, g, 0f);

            float minT = Mathf.Max(0.1f, cfg.minThrustToWeight) * g;
            float speedBoost = Mathf.Max(1f, _speedMultiplier);
            float batteryTwrScale = Mathf.Lerp(0.85f, 1.0f, _batteryLevel);
            float effectiveTwr = cfg.maxThrustToWeight * batteryTwrScale * Mathf.Lerp(1f, speedBoost, 0.5f)
                * (_isJammed ? jammedThrustFactor : 1.0f);
            float maxT = Mathf.Max(g * 1.32f, effectiveTwr * g);

            // Enforce physical maximum tilt angle & PX4-authentic horizontal authority during aggressive dives:
            // raising collective support up to 0.62g when lateral maneuvering is commanded prevents 90% steering collapse
            // while keeping pure vertical dives at minT and strictly honoring maxTiltDeg & TWR.
            float maxTiltDeg = Mathf.Clamp(cfg.maxTiltAngleDegrees * (_isJammed ? 0.80f : 1.0f), 10f, 65f);
            float tanMaxTilt = Mathf.Tan(maxTiltDeg * Mathf.Deg2Rad);
            float desY = Mathf.Max(minT, desiredThrustVec.y);
            Vector3 desHoriz = new Vector3(desiredThrustVec.x, 0f, desiredThrustVec.z);
            float desHorizMag = desHoriz.magnitude;

            if (desHorizMag > 0.0001f && tanMaxTilt > 0.01f)
            {
                float neededYForTilt = desHorizMag / tanMaxTilt;
                float descentHorizSupportCap = g * 0.62f;
                if (desY < descentHorizSupportCap)
                {
                    desY = Mathf.Max(desY, Mathf.Min(descentHorizSupportCap, neededYForTilt));
                }
            }

            float maxHorizForTilt = desY * tanMaxTilt;
            if (desHorizMag > maxHorizForTilt && desHorizMag > 0.0001f)
            {
                desHoriz *= (maxHorizForTilt / desHorizMag);
            }

            Vector3 clampedThrustVec = new Vector3(desHoriz.x, desY, desHoriz.z);
            float desiredThrustMag = Mathf.Clamp(clampedThrustVec.magnitude, minT, maxT);
            Vector3 desiredThrustAxis = clampedThrustVec.sqrMagnitude > 0.0001f
                ? clampedThrustVec.normalized
                : Vector3.up;

            // 4. First-order + rate-limited physical attitude dynamics (real tilt inertia when braking/turning)
            float tauAtt = Mathf.Max(0.02f, cfg.attitudeResponseTime);
            float attAlpha = 1f - Mathf.Exp(-dt / tauAtt);
            Vector3 smoothedAxis = Vector3.Slerp(_currentThrustAxis, desiredThrustAxis, attAlpha).normalized;
            float maxAngleStepRad = Mathf.Max(30f, cfg.maxTiltRateDegPerSec) * Mathf.Deg2Rad * dt;
            _currentThrustAxis = Vector3.RotateTowards(_currentThrustAxis, smoothedAxis, maxAngleStepRad, 0f).normalized;

            // 5. ESC/Motor collective thrust lag
            float tauMotor = Mathf.Max(0.01f, cfg.motorResponseTime);
            float motorAlpha = 1f - Mathf.Exp(-dt / tauMotor);
            _currentThrustAccel = Mathf.Clamp(Mathf.Lerp(_currentThrustAccel, desiredThrustMag, motorAlpha), minT, maxT);

            // 5b. Battery voltage/charge drain proportional to thrust power (~T^(3/2))
            if (_batteryDrainPerSec > 0f)
            {
                float hoverNorm = Mathf.Clamp(_currentThrustAccel / g, 0.3f, 3.0f);
                float powerFactor = hoverNorm * Mathf.Sqrt(hoverNorm);
                _batteryLevel = Mathf.Max(0.15f, _batteryLevel - _batteryDrainPerSec * powerFactor * dt);
            }

            // 6. Cheeseman-Bennett Ground Effect boost when flying close to ground/rooftops (<2.2m AGL)
            float groundEffectScale = 1.0f;
            if (_simToRealScale > 0.001f && _currentAglMeters < 2.2f)
            {
                float zRatio = Mathf.Clamp(effectiveRotorRadius / Mathf.Max(0.32f, 4.0f * _currentAglMeters), 0f, 0.39f);
                float z2 = zRatio * zRatio;
                float boost = Mathf.Min(0.18f, z2 / Mathf.Max(0.2f, 1.0f - z2));
                groundEffectScale = 1.0f + _simToRealScale * boost;
            }

            // 7. Anisotropic linear + quadratic aerodynamic drag against relative air velocity (higher vertical rotor-disk drag)
            Vector3 relAirVel = vel - _externalWindVelocity;
            float airSpeed = relAirVel.magnitude;
            float vertDragMult = cfg.verticalDragMultiplier > 0.1f ? cfg.verticalDragMultiplier : 1.45f;
            Vector3 aeroDragAccel = Vector3.zero;
            if (airSpeed > 0.0001f)
            {
                float dragK = cfg.linearDragCoeff + cfg.quadraticDragCoeff * airSpeed;
                aeroDragAccel = new Vector3(
                    -dragK * relAirVel.x,
                    -dragK * vertDragMult * relAirVel.y,
                    -dragK * relAirVel.z);
            }

            // 7b. Vortex Ring State (VRS): descending nearly straight down into own rotor wake (2-7 m/s, low horizontal airspeed)
            // degrades thrust efficiency (~20%) and induces unsteady buffeting, naturally favoring forward oblique dives.
            float vrsThrustScale = 1.0f;
            Vector3 vrsBuffetAccel = Vector3.zero;
            float descAir = -relAirVel.y;
            if (descAir > 1.8f && descAir < 7.8f)
            {
                float horizAir = Mathf.Sqrt(relAirVel.x * relAirVel.x + relAirVel.z * relAirVel.z);
                float lowHorizFactor = 1f - Mathf.Clamp01(horizAir / 3.8f);
                if (lowHorizFactor > 0.01f)
                {
                    float vrsBand = Mathf.Sin(Mathf.Clamp01((descAir - 1.8f) / 6.0f) * Mathf.PI);
                    float vrsIntensity = vrsBand * lowHorizFactor * Mathf.Lerp(0.30f, 1.0f, _simToRealScale);
                    vrsThrustScale = 1.0f - 0.20f * vrsIntensity;
                    float tVrs = Time.time * 9.5f + GetInstanceID() * 0.137f;
                    vrsBuffetAccel = new Vector3(
                        Mathf.Sin(tVrs) * 1.15f,
                        Mathf.Cos(tVrs * 1.37f) * 0.65f,
                        Mathf.Cos(tVrs * 0.89f) * 1.15f) * vrsIntensity;
                }
            }

            // 8. Apply physical thrust vector (+ ground effect & VRS) + anisotropic drag + VRS buffeting + downwash + trim bias
            Vector3 thrustAccel = _currentThrustAxis * (_currentThrustAccel * groundEffectScale * vrsThrustScale);
            Body.AddForce(thrustAccel + aeroDragAccel + vrsBuffetAccel + _externalDownwashAccel + _trimAccelBias, ForceMode.Acceleration);
        }

        private void LateUpdate()
        {
            float dt = Time.deltaTime;
            if (dt <= 0f) return;

            if (visualRoot != null)
            {
                // Visual chassis tilt tracks the physical thrust vector with light damping to remove FixedUpdate/Update micro-jitter.
                Vector3 localThrustAxis = Quaternion.Inverse(transform.rotation) * _currentThrustAxis;
                Quaternion targetTilt = Quaternion.FromToRotation(Vector3.up, localThrustAxis);
                float visAlpha = 1f - Mathf.Exp(-dt / 0.055f);
                visualRoot.localRotation = Quaternion.Slerp(visualRoot.localRotation, targetTilt, visAlpha);
            }

            if (rotors != null)
            {
                float g = Mathf.Max(0.1f, -Physics.gravity.y);
                float rpmScale = Mathf.Sqrt(Mathf.Clamp(_currentThrustAccel / g, 0.2f, 3.0f));
                float spin = ActiveConfig.rotorSpinSpeed * rpmScale * dt;
                for (int i = 0; i < rotors.Length; i++)
                {
                    if (rotors[i] != null)
                    {
                        float dir = (i % 2 == 0) ? 1f : -1f;
                        rotors[i].Rotate(0f, spin * dir, 0f, Space.Self);
                    }
                }
            }
        }
    }
}
