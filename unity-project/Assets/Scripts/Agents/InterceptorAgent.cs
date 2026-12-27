using RLSwarm.Arena;
using Unity.MLAgents.Sensors;
using UnityEngine;

namespace RLSwarm.Agents
{
    /// <summary>
    /// Team 0 (MA-POCA) cooperative C-UAS interceptor drone (100% deployable non-privileged onboard sensors).
    /// Vector observation size: 34 floats:
    ///   ownVel(3) + aglAndGeofence(3) + imuTiltAndThrust(3) + datalinkTrack(9) + nearestTarget(3)
    ///   + jammingExposure(1) + rfWarningRssi(1) + remainingTime(1) + batteryLevel(1) + activeMates(1)
    ///   + tacticalPincerAimRel(3) + tacticalRoleFlags(3) + obstacleClearanceAndShield(2).
    /// BufferSensor (TacticalEntitiesBuffer): up to 16 entities x 10 floats
    ///   [relPos(3), relVel(3), scalar(1), isTeammate, isTargetZone, isDiscoveredHazard].
    /// </summary>
    public class InterceptorAgent : DroneAgentBase
    {
        public const int ExpectedVectorObsSize = 34;

        [Header("Sensors")]
        public BufferSensorComponent entitiesBuffer;

        [Header("Collision Tuning")]
        public float teammateBumpPenalty = -0.05f;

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

            float refSpeed = Mathf.Max(1f, arena.ReferenceMaxSpeed);

            // 1. Own local velocity via onboard EKF2 (3)
            sensor.AddObservation(GetNormalizedLocalVelocity());

            // 2. Real laser/baro AGL + horizontal & ceiling geofence margins (3)
            sensor.AddObservation(GetNormalizedAglAndGeofence());

            // 3. Onboard IMU tilt (roll/pitch) + ESC collective thrust usage (3)
            sensor.AddObservation(GetNormalizedImuAttitudeAndThrust());

            // 4. Target Intruder intel via delayed/lossy Swarm Data-Link (zeroed during NO CONTACT patrol) (3 + 3 + 1 + 1 + 1 = 9)
            arena.GetIntruderIntelForInterceptor(
                this,
                out Vector3 targetPos,
                out Vector3 targetVel,
                out bool hasLos,
                out float staleness,
                out bool trackValid
            );

            bool jammed = droneController.IsJammed;
            Vector3 obsTargetPos = transform.position;
            Vector3 obsTargetVel = Vector3.zero;
            if (trackValid)
            {
                float clutter = arena.CurrentTrafficClutter;
                obsTargetPos = arena.ApplyRadarPositionNoise(targetPos, transform.position, jammed, clutter);
                float targetDist = Vector3.Distance(targetPos, transform.position);
                obsTargetVel = arena.ApplyRadarVelocityNoise(targetVel, targetDist, jammed, clutter);

                Vector3 relIntruderPos = SoftNormalizeRelPos(obsTargetPos - transform.position, 25.0f);
                Vector3 relIntruderVel = WorldToYawLocal(obsTargetVel - droneController.LinearVelocity) / refSpeed;
                sensor.AddObservation(relIntruderPos);
                sensor.AddObservation(Vector3.ClampMagnitude(relIntruderVel, 2f));
                sensor.AddObservation(hasLos ? 1f : 0f);
                sensor.AddObservation(Mathf.Clamp01(staleness));
                sensor.AddObservation(1f);
            }
            else
            {
                // Strict zero-leakage patrol state until any defender or base radar acquires contact
                sensor.AddObservation(Vector3.zero);
                sensor.AddObservation(Vector3.zero);
                sensor.AddObservation(0f);
                sensor.AddObservation(1f);
                sensor.AddObservation(0f);
            }

            // 5. Relative vector to the threatened Protected Helipad during SWARM ALERT (or nearest own Helipad during NO CONTACT patrol) (3)
            Vector3 focusZone = trackValid
                ? arena.GetNearestActiveTargetZoneWorldPos(obsTargetPos)
                : arena.GetNearestActiveTargetZoneWorldPos(transform.position);
            sensor.AddObservation(SoftNormalizeRelPos(focusZone - transform.position, 30.0f));

            // 6. Own jamming hazard exposure (1)
            sensor.AddObservation(Mathf.Clamp01(JammingExposure));

            // 7. Onboard passive RF interference warning RSSI [0, 1] (1)
            sensor.AddObservation(arena.GetRfInterferenceWarning(transform.position));

            // 8. Normalized remaining episode time (1)
            sensor.AddObservation(arena.NormalizedRemainingTime);

            // 9. Onboard battery state-of-charge [0, 1] (1)
            sensor.AddObservation(Mathf.Clamp01(droneController.BatteryLevel));

            // 10. Active teammates fraction (1)
            int activeTeammates = 0;
            if (arena.interceptorAgents != null)
            {
                for (int i = 0; i < arena.interceptorAgents.Count; i++)
                {
                    InterceptorAgent mate = arena.interceptorAgents[i];
                    if (mate == null || mate == this) continue;

                    arena.GetTeammateIntelForInterceptor(this, i, out Vector3 dlMatePos, out Vector3 dlMateVel, out bool active);
                    if (active) activeTeammates++;

                    if (entitiesBuffer != null)
                    {
                        Vector3 matePos = active
                            ? arena.ApplyRadarPositionNoise(dlMatePos, transform.position, jammed)
                            : dlMatePos;
                        float mateDist = Vector3.Distance(dlMatePos, transform.position);
                        Vector3 mateVel = active
                            ? arena.ApplyRadarVelocityNoise(dlMateVel, mateDist, jammed)
                            : Vector3.zero;
                        Vector3 relPos = SoftNormalizeRelPos(matePos - transform.position, 30.0f);
                        Vector3 relVel = active
                            ? WorldToYawLocal(mateVel - droneController.LinearVelocity) / refSpeed
                            : Vector3.zero;
                        AppendEntity(relPos, relVel, active ? 1f : 0f, isDrone: 1f, isTarget: 0f, isHazard: 0f);
                    }
                }
            }
            sensor.AddObservation(activeTeammates / 3f);

            // 11. Deployable 4v1 tactical pincer aim point & role flags computed strictly from noisy onboard Data-Link (3 + 3 = 6)
            arena.ComputeTacticalAimForInterceptor(
                this,
                obsTargetPos,
                obsTargetVel,
                trackValid,
                out Vector3 tacticalAimWorld,
                out float isClosestRole,
                out float flankSideSign,
                out float isGoalkeeperRole);
            sensor.AddObservation(SoftNormalizeRelPos(tacticalAimWorld - transform.position, 25.0f));
            sensor.AddObservation(isClosestRole);
            sensor.AddObservation(flankSideSign);
            sensor.AddObservation(isGoalkeeperRole);

            // 12. Real onboard obstacle clearance & safety-shield feedback (2) -> total = 34
            sensor.AddObservation(GetObstacleClearanceAndShieldObs());

            if (entitiesBuffer != null)
            {
                // Append all active mission Protected Helipad zones
                var targets = arena.ActiveTargetZonePositions;
                float targetNormRadius = SoftNormalizeDistance(arena.protectedZoneRadius, 30.0f);
                for (int i = 0; i < targets.Count; i++)
                {
                    Vector3 relPos = SoftNormalizeRelPos(targets[i] - transform.position, 30.0f);
                    AppendEntity(relPos, Vector3.zero, targetNormRadius, isDrone: 0f, isTarget: 1f, isHazard: 0f);
                }

                // Append ONLY EW Jamming zones discovered by the team via RF sensing (no omniscient hidden emitters!)
                arena.GetKnownHazardsForAgent(isIntruder: false, _knownHazardsScratch);
                for (int i = 0; i < _knownHazardsScratch.Count; i++)
                {
                    Vector3 relPos = SoftNormalizeRelPos(_knownHazardsScratch[i].worldPos - transform.position, 30.0f);
                    AppendEntity(relPos, Vector3.zero, SoftNormalizeDistance(_knownHazardsScratch[i].radius, 30.0f), isDrone: 0f, isTarget: 0f, isHazard: 1f);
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
            arena.GetIntruderIntelForInterceptor(
                this,
                out Vector3 targetPos,
                out Vector3 targetVel,
                out _,
                out _,
                out bool trackValid
            );

            int slot = arena.GetInterceptorSlotIndex(this);
            Vector3 desired;

            if (!trackValid)
            {
                // State 1: N-sector compact perimeter surveillance formation around the protected Helipads
                Vector3 center = arena.ProtectedCentroidWorld;
                int squadCount = arena.interceptorAgents != null ? Mathf.Max(1, arena.interceptorAgents.Count) : 4;
                float patrolRadius = 38f;
                float patrolAlt = arena.transform.position.y + 24f + slot * 4f;
                float orbitAng = Time.time * 0.22f + slot * (Mathf.PI * 2f / squadCount);

                Vector3 patrolPoint = new Vector3(
                    center.x + Mathf.Cos(orbitAng) * patrolRadius,
                    patrolAlt,
                    center.z + Mathf.Sin(orbitAng) * patrolRadius
                );

                Vector3 toWaypoint = patrolPoint - transform.position;
                if (toWaypoint.magnitude > 16f)
                {
                    desired = toWaypoint.normalized;
                }
                else
                {
                    // Sweep tangentially + slightly outward so the 120deg EO/IR cone scans incoming corridors
                    Vector3 tangent = new Vector3(-Mathf.Sin(orbitAng), 0f, Mathf.Cos(orbitAng));
                    Vector3 outward = new Vector3(Mathf.Cos(orbitAng), 0f, Mathf.Sin(orbitAng));
                    float altErr = Mathf.Clamp((patrolAlt - transform.position.y) * 0.12f, -0.35f, 0.35f);
                    desired = (tangent * 0.78f + outward * 0.35f + Vector3.up * altErr).normalized;
                }
            }
            else
            {
                // State 2: Swarm Alert received -> lead-pursuit for closest drone, +/-35deg flanking cutoff for teammates
                float dist = Vector3.Distance(transform.position, targetPos);
                float leadTime = Mathf.Clamp(dist / 20f, 0f, 1.8f);
                Vector3 aimPoint = targetPos + targetVel * leadTime;

                bool isClosest = true;
                if (arena.interceptorAgents != null)
                {
                    for (int i = 0; i < arena.interceptorAgents.Count; i++)
                    {
                        var mate = arena.interceptorAgents[i];
                        if (mate == null || mate == this || !mate.gameObject.activeInHierarchy) continue;
                        if (Vector3.Distance(mate.transform.position, targetPos) + 2f < dist)
                        {
                            isClosest = false;
                            break;
                        }
                    }
                }

                if (!isClosest && dist > 18f)
                {
                    Vector3 zonePos = arena.GetNearestActiveTargetZoneWorldPos(targetPos);
                    Vector3 corridor = zonePos - targetPos;
                    Vector3 side = Vector3.Cross(Vector3.up, corridor.normalized);
                    float flankSign = (slot % 2 == 0) ? 1f : -1f;
                    aimPoint = Vector3.Lerp(aimPoint, zonePos, 0.25f) + side * (flankSign * Mathf.Min(26f, dist * 0.35f));
                }

                desired = (aimPoint - transform.position).normalized;
            }

            // Obstacle avoidance probe for Demo preview mode
            if (Physics.SphereCast(transform.position, 1.1f, desired, out RaycastHit hit, 12.0f, arena.obstacleLayerMask))
            {
                desired = (desired + hit.normal * 1.6f + Vector3.up * 0.5f).normalized;
            }
            SteerTowardWorldDirection(desired, out right, out up, out forward, out yaw);
        }

        private void OnCollisionEnter(Collision collision)
        {
            if (arena == null || arena.SimulationPaused || !gameObject.activeInHierarchy) return;

            GameObject other = collision.gameObject;
            if (other.CompareTag("Intruder"))
            {
                arena.ReportCapture(this);
            }
            else if (other.CompareTag("Building") || other.CompareTag("ArenaWall") || other.CompareTag("Vehicle"))
            {
                arena.ReportInterceptorCrash(this);
            }
            else if (other.CompareTag("Interceptor"))
            {
                AddReward(teammateBumpPenalty);
            }
        }
    }
}
