using UnityEngine;

namespace RLSwarm.Drones
{
    /// <summary>
    /// Short-range, last-resort 3D Control Barrier Function (CBF) obstacle safety shield (50 Hz).
    /// Models real onboard APAS / safety filters on autonomous quadrotors:
    /// - Strictly myopic (<3.5m halo + short forward stopping probe along velocity/command direction):
    ///   never plans routes or steals tactical decisions from the RL policy.
    /// - Projects out ONLY the inward velocity component pointing into an imminent static/vehicle surface
    ///   (never filters against other drones so kinetic C-UAS capture stays unimpeded).
    /// - Exposes PeakIntervention [0, 1] so RL is explicitly penalized whenever the shield fires,
    ///   teaching the policy to anticipate buildings early and fly clean, wide corridors on its own.
    /// - Toggleable via enableSafetyShield (and hotkey [B] in Demo HUD) to compare Shielded vs Pure RL live.
    /// </summary>
    public class ObstacleSafetyShield : MonoBehaviour
    {
        [Header("Activation")]
        public bool enableSafetyShield = true;

        [Header("Short-Range Physical Probes (Static & Vehicle Obstacles Only)")]
        [Tooltip("Layer mask for static buildings, ground, terrain, and traffic (MUST exclude Drone layer).")]
        public LayerMask staticObstacleMask = 1;

        [Tooltip("Physical sphere-cast probe radius matching chassis clearance (m).")]
        public float probeRadius = 0.42f;

        [Tooltip("Omnidirectional short-range safety halo radius (m).")]
        public float haloRangeMeters = 3.5f;

        [Tooltip("Hard stand-off distance from static surfaces where inward speed is clamped to 0 (m).")]
        public float hardMarginMeters = 1.45f;

        [Tooltip("Maximum forward lookahead cap for high-speed braking (m).")]
        public float maxStoppingProbeMeters = 7.5f;

        [Tooltip("Conservative assumed braking deceleration for CBF velocity ceiling (m/s^2).")]
        public float assumedBrakeDecel = 8.5f;

        [Tooltip("Tangential slip assist fraction when grazing a wall so the drone glides cleanly instead of sticking.")]
        [Range(0f, 0.6f)]
        public float tangentialSlipAssist = 0.25f;

        private readonly RaycastHit[] _hitScratch = new RaycastHit[8];
        private float _lastIntervention;
        private float _peakInterventionSinceRead;
        private float _lastMinClearance = 10f;

        private const float InvSqrt2 = 0.7071067811865476f;

        // 10-ray compact 3D safety halo (exact unit local directions for PhysX IsNormalized)
        private static readonly Vector3[] HaloLocalDirs =
        {
            Vector3.forward,
            Vector3.back,
            Vector3.right,
            Vector3.left,
            new Vector3(InvSqrt2, 0f, InvSqrt2),
            new Vector3(-InvSqrt2, 0f, InvSqrt2),
            new Vector3(InvSqrt2, 0f, -InvSqrt2),
            new Vector3(-InvSqrt2, 0f, -InvSqrt2),
            Vector3.up,
            Vector3.down
        };

        public float LastIntervention => _lastIntervention;
        public float LastMinClearance => _lastMinClearance;

        public void ResetState()
        {
            _lastIntervention = 0f;
            _peakInterventionSinceRead = 0f;
            _lastMinClearance = haloRangeMeters;
        }

        /// <summary>
        /// Reads and clears the peak CBF intervention intensity [0, 1] since the previous RL decision step.
        /// </summary>
        public float ConsumePeakIntervention()
        {
            float v = _peakInterventionSinceRead;
            _peakInterventionSinceRead = 0f;
            return v;
        }

        /// <summary>
        /// Applies the short-range 3D CBF safety filter to the commanded target world velocity.
        /// Returns the filtered safe target world velocity.
        /// </summary>
        public Vector3 FilterTargetVelocity(
            Vector3 position,
            Quaternion yawRotation,
            Vector3 currentVelocity,
            Vector3 desiredTargetVelocity,
            float maxHorizSpeed,
            float maxVertSpeed,
            bool allowGroundDive)
        {
            if (!enableSafetyShield)
            {
                _lastIntervention = 0f;
                return desiredTargetVelocity;
            }

            float speed = currentVelocity.magnitude;
            float cmdSpeed = desiredTargetVelocity.magnitude;
            float refSpeed = Mathf.Max(4.0f, maxHorizSpeed);
            int mask = staticObstacleMask.value;
            float radius = Mathf.Clamp(probeRadius, 0.15f, 0.65f);
            float haloR = Mathf.Max(2.0f, haloRangeMeters);
            float stopProbeR = Mathf.Clamp(haloR + Mathf.Max(speed, cmdSpeed) * 0.22f, haloR, Mathf.Max(haloR, maxStoppingProbeMeters));

            Vector3 safeVel = desiredTargetVelocity;
            float minDist = stopProbeR;
            float totalDelta = 0f;

            // 1. Short-range omnidirectional 3.5m halo (catches lateral drift, roofs, bridges, sloped terrain)
            for (int i = 0; i < HaloLocalDirs.Length; i++)
            {
                Vector3 dir = yawRotation * HaloLocalDirs[i];
                if (ProbeNearestStatic(position, dir, haloR, radius, mask, allowGroundDive, out float dist, out Vector3 normal))
                {
                    if (dist < minDist) minDist = dist;
                    safeVel = ApplyBarrierConstraint(safeVel, normal, dist, maxHorizSpeed, ref totalDelta);
                }
            }

            // 2. Dynamic braking probe strictly along commanded direction & current velocity vector (max ~7.5m at full sprint)
            if (cmdSpeed > 0.5f)
            {
                Vector3 cmdDir = desiredTargetVelocity / cmdSpeed;
                if (ProbeNearestStatic(position, cmdDir, stopProbeR, radius, mask, allowGroundDive, out float dist, out Vector3 normal))
                {
                    if (dist < minDist) minDist = dist;
                    safeVel = ApplyBarrierConstraint(safeVel, normal, dist, maxHorizSpeed, ref totalDelta);
                }
            }

            if (speed > 1.5f)
            {
                Vector3 velDir = currentVelocity / speed;
                if (ProbeNearestStatic(position, velDir, stopProbeR, radius, mask, allowGroundDive, out float dist, out Vector3 normal))
                {
                    if (dist < minDist) minDist = dist;
                    safeVel = ApplyBarrierConstraint(safeVel, normal, dist, maxHorizSpeed, ref totalDelta);
                }
            }

            // Clamp filtered velocity back into the physical quadrotor velocity envelope
            Vector2 horiz = new Vector2(safeVel.x, safeVel.z);
            if (horiz.magnitude > maxHorizSpeed && maxHorizSpeed > 0.1f)
            {
                horiz = horiz.normalized * maxHorizSpeed;
                safeVel.x = horiz.x;
                safeVel.z = horiz.y;
            }
            safeVel.y = Mathf.Clamp(safeVel.y, -maxVertSpeed, maxVertSpeed);

            _lastMinClearance = minDist;
            float diffMag = (safeVel - desiredTargetVelocity).magnitude;
            _lastIntervention = Mathf.Clamp01(Mathf.Max(diffMag, totalDelta * 0.5f) / (refSpeed * 0.65f));
            if (_lastIntervention > _peakInterventionSinceRead)
            {
                _peakInterventionSinceRead = _lastIntervention;
            }

            return safeVel;
        }

        private Vector3 ApplyBarrierConstraint(Vector3 vel, Vector3 outwardNormal, float surfaceDist, float maxSpeed, ref float accumDelta)
        {
            float inwardSpeed = -Vector3.Dot(vel, outwardNormal);
            float clearance = surfaceDist - hardMarginMeters;

            // Maximum safe inward speed permitted by CBF: sqrt(2 * a_brake * max(0, d - d_hard))
            float maxInward = clearance > 0f
                ? Mathf.Sqrt(2.0f * Mathf.Max(2.0f, assumedBrakeDecel) * clearance)
                : -Mathf.Clamp((-clearance) * 3.8f, 0f, 5.0f);

            if (inwardSpeed <= maxInward)
            {
                return vel;
            }

            float excessInward = inwardSpeed - maxInward;
            accumDelta += excessInward;

            // Project out ONLY the unsafe inward component
            Vector3 corrected = vel + outwardNormal * excessInward;

            // Light tangential slip assist when pressing nearly head-on into a facade so the drone glides past corners
            if (tangentialSlipAssist > 0.001f && excessInward > 0.5f)
            {
                Vector3 tang = corrected - outwardNormal * Vector3.Dot(corrected, outwardNormal);
                float tangMag = tang.magnitude;
                if (tangMag > 0.35f)
                {
                    corrected += (tang / tangMag) * (excessInward * tangentialSlipAssist);
                }
                else
                {
                    // Nearly perpendicular hit: nudge gently upward/sideways to break dead-center symmetry
                    Vector3 escape = Vector3.Cross(Vector3.up, outwardNormal);
                    if (escape.sqrMagnitude < 0.01f) escape = Vector3.right;
                    corrected += (escape.normalized * 0.6f + Vector3.up * 0.4f).normalized * (excessInward * tangentialSlipAssist * 0.6f);
                }
            }

            return Vector3.ClampMagnitude(corrected, Mathf.Max(maxSpeed, vel.magnitude));
        }

        private bool ProbeNearestStatic(
            Vector3 origin,
            Vector3 dir,
            float range,
            float radius,
            int mask,
            bool allowGroundDive,
            out float bestDist,
            out Vector3 bestNormal)
        {
            float dirSqr = dir.sqrMagnitude;
            if (dirSqr < 1e-6f)
            {
                bestDist = range;
                bestNormal = Vector3.zero;
                return false;
            }
            dir /= Mathf.Sqrt(dirSqr);

            int count = Physics.SphereCastNonAlloc(
                origin,
                radius,
                dir,
                _hitScratch,
                range,
                mask,
                QueryTriggerInteraction.Ignore);

            bestDist = range;
            bestNormal = Vector3.zero;
            bool found = false;

            for (int i = 0; i < count; i++)
            {
                Collider col = _hitScratch[i].collider;
                if (col == null) continue;
                Transform tr = col.transform;
                if (tr == transform || tr.IsChildOf(transform)) continue;

                // Never repel against airborne drones (interception/ramming must remain 100% unobstructed)
                if (col.CompareTag("Interceptor") || col.CompareTag("Intruder")) continue;

                Vector3 n = _hitScratch[i].normal;
                if (n.sqrMagnitude < 0.001f) n = -dir;
                else n.Normalize();

                // Allow kamikaze Intruder to dive cleanly into the Helipad ground breach zone while still shielding walls
                if (allowGroundDive && n.y > 0.65f) continue;

                float d = Mathf.Max(0.05f, _hitScratch[i].distance);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestNormal = n;
                    found = true;
                }
            }

            return found;
        }
    }
}
