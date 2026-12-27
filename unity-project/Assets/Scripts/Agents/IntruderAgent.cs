using RLSwarm.Arena;
using Unity.MLAgents.Sensors;
using UnityEngine;

namespace RLSwarm.Agents
{
    /// <summary>
    /// Team 1 (PPO) stealth kamikaze intruder drone (100% deployable non-privileged onboard sensors:
    /// frontal 120deg FPV optical camera + short-range 18m passive RF/acoustic warning without velocity).
    /// Vector observation size: 21 floats:
    ///   ownVel(3) + aglAndGeofence(3) + imuTiltAndThrust(3) + nearestTargetVecAndDist(4)
    ///   + nearestPursuerDist(1) + jammingExposure(1) + rfWarningRssi(1) + remainingTime(1) + batteryLevel(1) + targetCount(1)
    ///   + obstacleClearanceAndShield(2).
    /// BufferSensor (TacticalEntitiesBuffer): up to 16 entities x 10 floats
    ///   [relPos(3), relVel(3), scalar(1), isPursuer, isTargetZone, isDiscoveredHazard].
    /// </summary>
    public class IntruderAgent : DroneAgentBase
    {
        public const int ExpectedVectorObsSize = 21;

        protected override bool IsExemptFromFloorClearancePenalty =>
            arena != null && arena.IsNearAnyBreachZoneHoriz(transform.position, extraRadiusMeters: 10.0f);

        [Header("Sensors")]
        public BufferSensorComponent entitiesBuffer;

        private readonly float[] _entityScratch = new float[EntityObsSize];
        private readonly System.Collections.Generic.List<ArenaEnvironmentEffects.HazardInfo> _knownHazardsScratch =
            new System.Collections.Generic.List<ArenaEnvironmentEffects.HazardInfo>(8);

        public override void Initialize()
        {
            base.Initialize();
            if (entitiesBuffer == null)
            {
                entitiesBuffer = GetComponent<BufferSensorComponent>();
            }
        }

        public override void CollectObservations(VectorSensor sensor)
        {
            if (arena == null || droneController == null)
            {
                for (int i = 0; i < ExpectedVectorObsSize; i++) sensor.AddObservation(0f);
                return;
            }

            float diag = Mathf.Max(1f, arena.ArenaDiagonal);
            float refSpeed = Mathf.Max(1f, arena.ReferenceMaxSpeed);

            // 1. Own local velocity via onboard EKF2 (3)
            sensor.AddObservation(GetNormalizedLocalVelocity());

            // 2. Real laser/baro AGL + horizontal & ceiling geofence margins (3)
            sensor.AddObservation(GetNormalizedAglAndGeofence());

            // 3. Onboard IMU tilt (roll/pitch) + ESC collective thrust usage (3)
            sensor.AddObservation(GetNormalizedImuAttitudeAndThrust());

            // 4. Sharp relative vector & compressed distance to nearest ground Helipad target (3 + 1 = 4)
            Vector3 nearestZone = arena.GetNearestActiveTargetZoneWorldPos(transform.position);
            Vector3 toZoneWorld = nearestZone - transform.position;
            sensor.AddObservation(SoftNormalizeRelPos(toZoneWorld, 25.0f));
            sensor.AddObservation(SoftNormalizeDistance(toZoneWorld.magnitude, 25.0f));

            // 5. Nearest detected Interceptor distance (1) + pursuers in BufferSensor
            bool jammed = droneController.IsJammed;
            float nearestDist = diag;
            if (arena.interceptorAgents != null)
            {
                for (int i = 0; i < arena.interceptorAgents.Count; i++)
                {
                    InterceptorAgent pursuer = arena.interceptorAgents[i];
                    if (pursuer == null || !pursuer.gameObject.activeInHierarchy) continue;
                    if (!arena.TryIntruderDetectInterceptor(pursuer, out bool hasVelocityInfo)) continue;

                    Vector3 noisyPos = arena.ApplyRadarPositionNoise(pursuer.transform.position, transform.position, jammed);
                    float d = Vector3.Distance(transform.position, noisyPos);
                    if (d < nearestDist) nearestDist = d;

                    if (entitiesBuffer != null)
                    {
                        Vector3 relPos = SoftNormalizeRelPos(noisyPos - transform.position, 25.0f);
                        Vector3 relVel = Vector3.zero;
                        if (hasVelocityInfo)
                        {
                            Vector3 noisyVel = arena.ApplyRadarVelocityNoise(pursuer.droneController.LinearVelocity, d, jammed);
                            relVel = WorldToYawLocal(noisyVel - droneController.LinearVelocity) / refSpeed;
                        }
                        AppendEntity(relPos, relVel, SoftNormalizeDistance(d, 25.0f), isDrone: 1f, isTarget: 0f, isHazard: 0f);
                    }
                }
            }
            sensor.AddObservation(SoftNormalizeDistance(nearestDist, 25.0f));

            // 6. Own jamming hazard exposure (1)
            sensor.AddObservation(Mathf.Clamp01(JammingExposure));

            // 7. Onboard passive RF interference warning RSSI [0, 1] (1)
            sensor.AddObservation(arena.GetRfInterferenceWarning(transform.position));

            // 8. Normalized remaining episode time (1)
            sensor.AddObservation(arena.NormalizedRemainingTime);

            // 9. Onboard battery state-of-charge [0, 1] (1)
            sensor.AddObservation(Mathf.Clamp01(droneController.BatteryLevel));

            // 10. Active target zones count normalized (1)
            var targets = arena.ActiveTargetZonePositions;
            sensor.AddObservation(targets.Count / 3f);

            // 11. Real onboard obstacle clearance & safety-shield feedback (2) -> total = 21
            sensor.AddObservation(GetObstacleClearanceAndShieldObs());

            if (entitiesBuffer != null)
            {
                float targetNormRadius = SoftNormalizeDistance(arena.protectedZoneRadius, 25.0f);
                for (int i = 0; i < targets.Count; i++)
                {
                    Vector3 relPos = SoftNormalizeRelPos(targets[i] - transform.position, 25.0f);
                    AppendEntity(relPos, Vector3.zero, targetNormRadius, isDrone: 0f, isTarget: 1f, isHazard: 0f);
                }

                // Append ONLY EW Jamming zones discovered via passive RF warning / jamming exposure
                arena.GetKnownHazardsForAgent(isIntruder: true, _knownHazardsScratch);
                for (int i = 0; i < _knownHazardsScratch.Count; i++)
                {
                    Vector3 relPos = SoftNormalizeRelPos(_knownHazardsScratch[i].worldPos - transform.position, 25.0f);
                    AppendEntity(relPos, Vector3.zero, SoftNormalizeDistance(_knownHazardsScratch[i].radius, 25.0f), isDrone: 0f, isTarget: 0f, isHazard: 1f);
                }
            }
        }

        private void AppendEntity(Vector3 relPos, Vector3 relVel, float scalar, float isDrone, float isTarget, float isHazard)
        {
            _entityScratch[0] = relPos.x;
            _entityScratch[1] = relPos.y;
            _entityScratch[2] = relPos.z;
            _entityScratch[3] = Mathf.Clamp(relVel.x, -2f, 2f);
            _entityScratch[4] = Mathf.Clamp(relVel.y, -2f, 2f);
            _entityScratch[5] = Mathf.Clamp(relVel.z, -2f, 2f);
            _entityScratch[6] = scalar;
            _entityScratch[7] = isDrone;
            _entityScratch[8] = isTarget;
            _entityScratch[9] = isHazard;
            entitiesBuffer.AppendObservation(_entityScratch);
        }

        protected override void ComputeAutopilotHeuristic(out float right, out float up, out float forward, out float yaw)
        {
            Vector3 zonePos = arena.GetNearestActiveTargetZoneWorldPos(transform.position);
            Vector3 toZone = zonePos - transform.position;
            float zoneDist = toZone.magnitude;
            Vector3 desired = toZone.normalized;

            // Stealth canyon approach: stay low between buildings while far from the helipad, then dive into target
            if (zoneDist > 38f)
            {
                float stealthAlt = arena.transform.position.y + 16f;
                float altBias = Mathf.Clamp((stealthAlt - transform.position.y) * 0.08f, -0.35f, 0.35f);
                desired = new Vector3(desired.x, altBias, desired.z).normalized;
            }

            // Evade any detected defending interceptor (prefer breaking LOS laterally outside their frontal cones)
            if (arena.interceptorAgents != null)
            {
                for (int i = 0; i < arena.interceptorAgents.Count; i++)
                {
                    var p = arena.interceptorAgents[i];
                    if (p == null || !p.gameObject.activeInHierarchy) continue;
                    if (!arena.CanIntruderDetectInterceptor(p)) continue;

                    Vector3 away = transform.position - p.transform.position;
                    float dist = away.magnitude;
                    if (dist > 0.1f && dist < 85f)
                    {
                        float urgency = Mathf.Clamp01((85f - dist) / 85f);
                        Vector3 lateral = Vector3.Cross(Vector3.up, away.normalized);
                        float sideSign = (i % 2 == 0) ? 1f : -1f;
                        desired += (away.normalized * 0.85f + lateral * (0.65f * sideSign)) * (urgency * 1.45f);
                    }
                }
            }

            desired.Normalize();
            if (Physics.SphereCast(transform.position, 1.1f, desired, out RaycastHit hit, 12.0f, arena.obstacleLayerMask))
            {
                desired = (desired + hit.normal * 1.6f + Vector3.up * 0.45f).normalized;
            }
            SteerTowardWorldDirection(desired, out right, out up, out forward, out yaw);
        }

        private void OnCollisionEnter(Collision collision)
        {
            if (arena == null || arena.SimulationPaused || !gameObject.activeInHierarchy) return;

            GameObject other = collision.gameObject;
            if (other.CompareTag("Interceptor"))
            {
                arena.ReportCapture(other.GetComponent<InterceptorAgent>());
            }
            else if ((other.CompareTag("ArenaWall") || other.CompareTag("Building")) && arena.IsInsideAnyBreachZone(transform.position))
            {
                // Kamikaze strike impacting directly onto the ground Helipad (flat floor or Cesium 3D plaza) counts as a successful breach
                arena.ReportBreach();
            }
            else if (other.CompareTag("Building") || other.CompareTag("ArenaWall") || other.CompareTag("Vehicle"))
            {
                arena.ReportIntruderCrash();
            }
        }
    }
}
