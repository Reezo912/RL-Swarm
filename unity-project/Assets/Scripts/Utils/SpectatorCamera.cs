using UnityEngine;
using RLSwarm.Arena;
using RLSwarm.Agents;

namespace RLSwarm.Utils
{
    /// <summary>
    /// Broadcast-style C-UAS Action Director & Chase camera controller:
    /// [1] Smart Action Director (default): dynamically frames the live engagement (patrol -> Swarm Alert -> dogfight -> dive),
    ///     auto-zooms on close intercepts, and avoids skyscraper line-of-sight occlusion.
    /// [2] Close chase Hostile Rogue (1:1 scale)
    /// [3] Close chase closest active Interceptor
    /// [4] Tactical wide 3v1 chase
    /// [5] Classic sector overview orbit
    /// [Mouse Wheel] Zoom  |  [Right-Drag] Adjust azimuth  |  [Space] Pause camera motion
    /// </summary>
    public class SpectatorCamera : MonoBehaviour
    {
        public PursuitArenaManager targetArena;
        public float orbitRadius = 355f;
        public float orbitHeight = 165f;
        public float orbitSpeedDeg = 9f;
        public float followSmooth = 6.5f;

        private int _mode = 1;
        private float _orbitAngle = 35f;
        private float _directorAzimuthDeg = 40f;
        private bool _cameraPaused = false;
        private float _zoomScale = 1.0f;

        private Vector3 _smoothedFocus;
        private bool _hasSmoothedFocus;

        public int ActiveMode => _mode;

        public string ActiveModeLabel
        {
            get
            {
                switch (_mode)
                {
                    case 1: return "ACTION DIRECTOR";
                    case 2: return "CHASE HOSTILE";
                    case 3: return "CHASE INTERCEPTOR";
                    case 4: return "TACTICAL WIDE";
                    case 5: return "SECTOR ORBIT";
                    default: return "ACTION DIRECTOR";
                }
            }
        }

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.Alpha1)) _mode = 1;
            if (Input.GetKeyDown(KeyCode.Alpha2)) _mode = 2;
            if (Input.GetKeyDown(KeyCode.Alpha3)) _mode = 3;
            if (Input.GetKeyDown(KeyCode.Alpha4)) _mode = 4;
            if (Input.GetKeyDown(KeyCode.Alpha5)) _mode = 5;
            if (Input.GetKeyDown(KeyCode.Space)) _cameraPaused = !_cameraPaused;

            // Optional manual azimuth nudge with Right Mouse drag in Action Director / Orbit modes
            if (Input.GetMouseButton(1))
            {
                float dx = Input.GetAxis("Mouse X");
                _directorAzimuthDeg += dx * 4.5f;
                _orbitAngle += dx * 4.5f;
            }

            float scroll = Input.mouseScrollDelta.y;
            if (Mathf.Abs(scroll) > 0.01f)
            {
                _zoomScale = Mathf.Clamp(_zoomScale * (1f - scroll * 0.10f), 0.35f, 2.50f);
            }
        }

        private void LateUpdate()
        {
            if (targetArena == null || _cameraPaused) return;

            switch (_mode)
            {
                case 1:
                    UpdateActionDirector();
                    break;
                case 2:
                    if (targetArena.intruderAgent != null)
                    {
                        FollowTransform(targetArena.intruderAgent.transform, new Vector3(0f, 1.55f, -4.0f) * _zoomScale, lookAhead: 5.0f);
                    }
                    break;
                case 3:
                    Transform bestInter = FindClosestActiveInterceptor();
                    if (bestInter != null)
                    {
                        FollowTransform(bestInter, new Vector3(0f, 1.55f, -4.0f) * _zoomScale, lookAhead: 5.0f);
                    }
                    break;
                case 4:
                    if (targetArena.intruderAgent != null)
                    {
                        FollowTransform(targetArena.intruderAgent.transform, new Vector3(0f, 10.5f, -22.0f) * _zoomScale, lookAhead: 6.5f);
                    }
                    break;
                case 5:
                    UpdateSectorOrbit();
                    break;
            }
        }

        private void UpdateActionDirector()
        {
            float dt = Time.deltaTime;
            if (dt <= 0f) return;

            bool hasIntruder = targetArena.intruderAgent != null && targetArena.intruderAgent.gameObject.activeInHierarchy;
            Vector3 intrPos = hasIntruder ? targetArena.intruderAgent.transform.position : targetArena.ProtectedZoneWorldPos;
            Vector3 targetZone = targetArena.GetNearestActiveTargetZoneWorldPos(intrPos);

            // Gather closest active interceptors to frame the live engagement accurately
            InterceptorAgent closestInter = null;
            float closestDist = float.MaxValue;
            Vector3 interCentroid = Vector3.zero;
            int activeInterCount = 0;

            if (targetArena.interceptorAgents != null)
            {
                for (int i = 0; i < targetArena.interceptorAgents.Count; i++)
                {
                    InterceptorAgent a = targetArena.interceptorAgents[i];
                    if (a == null || !a.gameObject.activeInHierarchy) continue;
                    Vector3 p = a.transform.position;
                    interCentroid += p;
                    activeInterCount++;
                    float d = Vector3.Distance(p, intrPos);
                    if (d < closestDist)
                    {
                        closestDist = d;
                        closestInter = a;
                    }
                }
            }
            if (activeInterCount > 0) interCentroid /= activeInterCount;

            // Compute focus point & engagement span based on C-UAS phase (Patrol vs Live Intercept vs Terminal Dive)
            Vector3 desiredFocus;
            float engagementRadius;
            float zoneDist = Vector3.Distance(intrPos, targetZone);

            if (targetArena.TeamTrackActive && closestInter != null)
            {
                // Live Swarm Alert / Dogfight: tighten framing around Rogue + closest hunter (+ Helipad if diving in)
                if (zoneDist < 45f)
                {
                    desiredFocus = intrPos * 0.45f + targetZone * 0.30f + closestInter.transform.position * 0.25f;
                    engagementRadius = Mathf.Max(zoneDist, closestDist) * 0.65f;
                }
                else
                {
                    desiredFocus = intrPos * 0.55f + closestInter.transform.position * 0.30f + interCentroid * 0.15f;
                    engagementRadius = Mathf.Max(closestDist * 0.70f, Vector3.Distance(intrPos, interCentroid) * 0.42f);
                }
            }
            else
            {
                // NO CONTACT Stealth Approach / Patrol: frame Rogue approaching the perimeter & nearest defending sector
                desiredFocus = activeInterCount > 0
                    ? intrPos * 0.48f + targetZone * 0.27f + interCentroid * 0.25f
                    : intrPos * 0.65f + targetZone * 0.35f;
                float toZoneSpan = zoneDist * 0.48f;
                float toInterSpan = closestInter != null ? closestDist * 0.48f : 40f;
                engagementRadius = Mathf.Max(toZoneSpan, toInterSpan);
            }

            if (!_hasSmoothedFocus)
            {
                _smoothedFocus = desiredFocus;
                _hasSmoothedFocus = true;
            }
            else
            {
                // Snap cleanly on episode reset jump (>120m), otherwise glide smoothly
                if (Vector3.Distance(_smoothedFocus, desiredFocus) > 120f)
                {
                    _smoothedFocus = desiredFocus;
                }
                else
                {
                    _smoothedFocus = Vector3.Lerp(_smoothedFocus, desiredFocus, 1f - Mathf.Exp(-followSmooth * dt));
                }
            }

            // Broadcast framing distance & elevation: tight during close dogfights, wider during long stealth approaches
            float camDist = Mathf.Clamp((engagementRadius * 1.15f + 24f) * _zoomScale, 20f, 195f);
            float camHeightOffset = Mathf.Clamp(camDist * 0.48f + 12f, 14f, 125f);

            // Preferred perpendicular 3/4 angle to the primary action axis (Rogue -> Helipad / Closest Interceptor)
            Vector3 actionAxis = (targetZone - intrPos);
            actionAxis.y = 0f;
            if (actionAxis.sqrMagnitude < 4f && closestInter != null)
            {
                actionAxis = closestInter.transform.position - intrPos;
                actionAxis.y = 0f;
            }

            if (!Input.GetMouseButton(1) && actionAxis.sqrMagnitude > 4f)
            {
                // Pick the side (+90 or -90 deg) closest to current azimuth to avoid abrupt camera flips
                float axisDeg = Mathf.Atan2(actionAxis.z, actionAxis.x) * Mathf.Rad2Deg;
                float sideA = axisDeg + 65f;
                float sideB = axisDeg - 65f;
                float preferred = Mathf.Abs(Mathf.DeltaAngle(_directorAzimuthDeg, sideA)) <= Mathf.Abs(Mathf.DeltaAngle(_directorAzimuthDeg, sideB))
                    ? sideA
                    : sideB;

                // Check line-of-sight against buildings around preferred angle; pick first clear vantage if occluded
                float clearAngle = FindClearViewAzimuth(_smoothedFocus, preferred, camDist, camHeightOffset);
                _directorAzimuthDeg = Mathf.LerpAngle(_directorAzimuthDeg, clearAngle, 1f - Mathf.Exp(-2.2f * dt));
            }

            float rad = _directorAzimuthDeg * Mathf.Deg2Rad;
            Vector3 desiredPos = _smoothedFocus + new Vector3(
                Mathf.Cos(rad) * camDist,
                camHeightOffset,
                Mathf.Sin(rad) * camDist
            );

            // Lift camera slightly if a tall skyscraper still sits between camera and action
            float floorY = targetArena.SampleGroundHeightWorld(desiredPos) + 8f;
            desiredPos.y = Mathf.Max(desiredPos.y, floorY);
            if (Physics.Linecast(desiredPos, _smoothedFocus, targetArena.obstacleLayerMask, QueryTriggerInteraction.Ignore))
            {
                desiredPos.y = Mathf.Min(desiredPos.y + 38f, targetArena.transform.position.y + 210f);
            }

            transform.position = Vector3.Lerp(transform.position, desiredPos, 1f - Mathf.Exp(-(followSmooth * 0.75f) * dt));
            Vector3 lookDir = _smoothedFocus - transform.position;
            if (lookDir.sqrMagnitude > 0.01f)
            {
                Quaternion targetRot = Quaternion.LookRotation(lookDir.normalized, Vector3.up);
                transform.rotation = Quaternion.Slerp(transform.rotation, targetRot, 1f - Mathf.Exp(-(followSmooth * 1.3f) * dt));
            }
        }

        private float FindClearViewAzimuth(Vector3 focus, float preferredDeg, float dist, float heightOffset)
        {
            // Test preferred angle first, then fan left/right in 25deg steps to dodge blocking skyscrapers
            float[] offsets = { 0f, 25f, -25f, 50f, -50f, 80f, -80f, 115f, -115f };
            int mask = targetArena.obstacleLayerMask;

            for (int i = 0; i < offsets.Length; i++)
            {
                float candDeg = preferredDeg + offsets[i];
                float r = candDeg * Mathf.Deg2Rad;
                Vector3 candPos = focus + new Vector3(Mathf.Cos(r) * dist, heightOffset, Mathf.Sin(r) * dist);
                float minY = targetArena.SampleGroundHeightWorld(candPos) + 8f;
                candPos.y = Mathf.Max(candPos.y, minY);

                if (!Physics.Linecast(candPos, focus, mask, QueryTriggerInteraction.Ignore))
                {
                    return candDeg;
                }
            }

            return preferredDeg;
        }

        private void UpdateSectorOrbit()
        {
            _orbitAngle += orbitSpeedDeg * Time.deltaTime;
            Vector3 focus = targetArena.transform.position + new Vector3(0f, 28f, 0f);
            float rad = _orbitAngle * Mathf.Deg2Rad;
            float r = orbitRadius * _zoomScale;
            float h = Mathf.Clamp(orbitHeight * _zoomScale, 25f, 380f);
            Vector3 desiredPos = targetArena.transform.position + new Vector3(
                Mathf.Cos(rad) * r,
                h,
                Mathf.Sin(rad) * r
            );
            transform.position = Vector3.Lerp(transform.position, desiredPos, 1f - Mathf.Exp(-followSmooth * Time.deltaTime));
            transform.LookAt(focus);
        }

        private Transform FindClosestActiveInterceptor()
        {
            if (targetArena.interceptorAgents == null || targetArena.interceptorAgents.Count == 0) return null;
            Vector3 refPos = targetArena.intruderAgent != null
                ? targetArena.intruderAgent.transform.position
                : targetArena.ProtectedZoneWorldPos;

            Transform best = null;
            float bestSq = float.MaxValue;
            for (int i = 0; i < targetArena.interceptorAgents.Count; i++)
            {
                InterceptorAgent a = targetArena.interceptorAgents[i];
                if (a == null || !a.gameObject.activeInHierarchy) continue;
                float sq = (a.transform.position - refPos).sqrMagnitude;
                if (sq < bestSq)
                {
                    bestSq = sq;
                    best = a.transform;
                }
            }
            return best;
        }

        private void FollowTransform(Transform target, Vector3 localOffset, float lookAhead)
        {
            Vector3 desiredPos = target.position + target.rotation * localOffset;
            desiredPos.y = Mathf.Max(desiredPos.y, targetArena.SampleGroundHeightWorld(desiredPos) + 1.5f);
            transform.position = Vector3.Lerp(transform.position, desiredPos, 1f - Mathf.Exp(-followSmooth * Time.deltaTime));
            transform.LookAt(target.position + target.forward * lookAhead);
        }
    }
}
