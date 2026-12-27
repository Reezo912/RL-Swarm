using System.Collections.Generic;
using UnityEngine;

namespace RLSwarm.Arena
{
    /// <summary>
    /// Manages per-episode 3D wind/turbulence fields and pooled No-Fly / Electronic Warfare Jamming zones
    /// (translucent interference cylinders paired with visual EW antenna masts).
    /// </summary>
    public class ArenaEnvironmentEffects : MonoBehaviour
    {
        [Header("Wind & Turbulence (260x90x260m 1:1 default)")]
        public float turbulenceFrequency = 0.022f;
        public float turbulenceTimeScale = 0.40f;
        public float gustFraction = 0.45f;

        [Header("Hazard / Jamming Zones")]
        public int maxHazardZones = 6;
        public Vector2 hazardRadiusRange = new Vector2(10.0f, 16.0f);
        public float hazardHeight = 46.0f;
        public float hazardWallMargin = 20.0f;
        public float hazardZoneClearanceFromTargets = 22.0f;
        public Material hazardMaterial;
        public Material towerMetalMaterial;
        public Material towerBeaconMaterial;
        public string hazardTag = "HazardZone";

        public struct HazardInfo
        {
            public Vector3 worldPos;
            public float radius;
            public float halfHeight;
        }

        private readonly List<GameObject> _hazardPool = new List<GameObject>();
        private readonly List<GameObject> _towerPool = new List<GameObject>();
        private readonly List<HazardInfo> _activeHazards = new List<HazardInfo>();
        private Transform _hazardContainer;

        private Vector3 _baseWind;
        private float _windStrength;
        private float _noiseSeedX;
        private float _noiseSeedZ;

        public Vector3 BaseWind => _baseWind;
        public float CurrentWindStrength => _windStrength;
        public IReadOnlyList<HazardInfo> ActiveHazards => _activeHazards;

        private void Awake()
        {
            EnsurePool();
        }

        public void EnsurePool()
        {
            if (_hazardContainer == null)
            {
                Transform existing = transform.Find("HazardZonesContainer");
                if (existing != null)
                {
                    _hazardContainer = existing;
                }
                else
                {
                    var go = new GameObject("HazardZonesContainer");
                    go.transform.SetParent(transform, false);
                    _hazardContainer = go.transform;
                }
            }

            while (_hazardPool.Count < maxHazardZones)
            {
                int idx = _hazardPool.Count;
                GameObject cyl = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                cyl.name = $"HazardZone_{idx:D2}";
                cyl.transform.SetParent(_hazardContainer, false);
                TrySetTag(cyl, hazardTag);
                var col = cyl.GetComponent<Collider>();
                if (col != null) col.isTrigger = true;
                // Keep trigger volume invisible (no neon arcade cylinder obscuring the real city)
                var cylRend = cyl.GetComponent<Renderer>();
                if (cylRend != null) cylRend.enabled = false;
                cyl.SetActive(false);
                _hazardPool.Add(cyl);

                // Realistic ground-mounted C-UAS EW Mast + matte composite radome + discreet tactical RF exclusion ring
                GameObject towerRoot = new GameObject($"JammerTower_{idx:D2}");
                towerRoot.transform.SetParent(_hazardContainer, false);

                GameObject baseUnit = GameObject.CreatePrimitive(PrimitiveType.Cube);
                baseUnit.name = "EwShelter";
                Destroy(baseUnit.GetComponent<Collider>());
                baseUnit.transform.SetParent(towerRoot.transform, false);
                baseUnit.transform.localPosition = new Vector3(0f, 1.15f, 0f);
                baseUnit.transform.localScale = new Vector3(2.4f, 2.3f, 2.4f);
                if (towerMetalMaterial != null) baseUnit.GetComponent<Renderer>().sharedMaterial = towerMetalMaterial;

                GameObject mast = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                mast.name = "Mast";
                Destroy(mast.GetComponent<Collider>());
                mast.transform.SetParent(towerRoot.transform, false);
                mast.transform.localPosition = new Vector3(0f, 6.2f, 0f);
                mast.transform.localScale = new Vector3(0.32f, 4.2f, 0.32f);
                if (towerMetalMaterial != null) mast.GetComponent<Renderer>().sharedMaterial = towerMetalMaterial;

                GameObject radome = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                radome.name = "Radome";
                Destroy(radome.GetComponent<Collider>());
                radome.transform.SetParent(towerRoot.transform, false);
                radome.transform.localPosition = new Vector3(0f, 10.6f, 0f);
                radome.transform.localScale = Vector3.one * 1.35f;
                if (towerBeaconMaterial != null) radome.GetComponent<Renderer>().sharedMaterial = towerBeaconMaterial;
                else if (towerMetalMaterial != null) radome.GetComponent<Renderer>().sharedMaterial = towerMetalMaterial;

                // Discreet tactical ground RF perimeter ring
                GameObject ringGo = new GameObject("RfPerimeterRing");
                ringGo.transform.SetParent(towerRoot.transform, false);
                var lr = ringGo.AddComponent<LineRenderer>();
                lr.useWorldSpace = false;
                lr.loop = true;
                lr.startWidth = 0.24f;
                lr.endWidth = 0.24f;
                lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                lr.receiveShadows = false;
                if (hazardMaterial != null) lr.sharedMaterial = hazardMaterial;

                towerRoot.SetActive(false);
                _towerPool.Add(towerRoot);
            }
        }

        public void ResetEffects(
            float windStrength,
            int requestedHazards,
            Vector3 arenaSize,
            IReadOnlyList<Vector3> activeTargetPositions,
            ProceduralCityGenerator cityGenerator,
            OsmDistrictInstance activeOsmDistrict = null)
        {
            EnsurePool();

            _windStrength = Mathf.Max(0f, windStrength);
            float windAngle = Random.Range(0f, Mathf.PI * 2f);
            _baseWind = new Vector3(Mathf.Cos(windAngle), 0f, Mathf.Sin(windAngle)) * _windStrength;
            _noiseSeedX = Random.Range(0f, 500f);
            _noiseSeedZ = Random.Range(0f, 500f);

            _activeHazards.Clear();
            for (int i = 0; i < _hazardPool.Count; i++)
            {
                _hazardPool[i].SetActive(false);
                if (i < _towerPool.Count) _towerPool[i].SetActive(false);
            }

            int count = Mathf.Clamp(requestedHazards, 0, _hazardPool.Count);
            if (count == 0)
            {
                Physics.SyncTransforms();
                return;
            }

            float halfX = arenaSize.x * 0.5f - hazardWallMargin;
            float halfZ = arenaSize.z * 0.5f - hazardWallMargin;
            float h = Mathf.Min(hazardHeight, arenaSize.y - 4f);
            int placed = 0;

            for (int attempt = 0; attempt < count * 30 && placed < count; attempt++)
            {
                float radius = Random.Range(hazardRadiusRange.x, hazardRadiusRange.y);
                float lx = Random.Range(-halfX, halfX);
                float lz = Random.Range(-halfZ, halfZ);
                Vector3 groundSamplePos = new Vector3(transform.position.x + lx, transform.position.y, transform.position.z + lz);
                float groundY = activeOsmDistrict != null
                    ? activeOsmDistrict.SampleGroundHeightWorld(groundSamplePos)
                    : transform.position.y;
                float effH = Mathf.Min(h, Mathf.Max(18f, (transform.position.y + arenaSize.y - 2f) - groundY));
                Vector3 worldPos = new Vector3(groundSamplePos.x, groundY + effH * 0.5f, groundSamplePos.z);

                bool blocked = false;
                if (activeTargetPositions != null)
                {
                    for (int t = 0; t < activeTargetPositions.Count; t++)
                    {
                        Vector2 p1 = new Vector2(worldPos.x, worldPos.z);
                        Vector2 p2 = new Vector2(activeTargetPositions[t].x, activeTargetPositions[t].z);
                        if (Vector2.Distance(p1, p2) < hazardZoneClearanceFromTargets + radius)
                        {
                            blocked = true;
                            break;
                        }
                    }
                }
                if (blocked) continue;

                for (int j = 0; j < _activeHazards.Count; j++)
                {
                    float minDist = _activeHazards[j].radius + radius + 8.0f;
                    if (Vector2.Distance(
                            new Vector2(worldPos.x, worldPos.z),
                            new Vector2(_activeHazards[j].worldPos.x, _activeHazards[j].worldPos.z)) < minDist)
                    {
                        blocked = true;
                        break;
                    }
                }
                if (blocked) continue;

                float mastClearance = Mathf.Max(4.0f, radius * 0.45f);
                Vector3 groundProbe = new Vector3(worldPos.x, groundY + 4f, worldPos.z);
                if (activeOsmDistrict != null)
                {
                    if (!activeOsmDistrict.IsGroundFootprintClear(groundProbe, mastClearance)) continue;
                }
                else if (cityGenerator != null && !cityGenerator.IsPositionClear(groundProbe, mastClearance))
                {
                    continue;
                }

                GameObject cyl = _hazardPool[placed];
                cyl.transform.position = worldPos;
                cyl.transform.localScale = new Vector3(radius * 2f, effH * 0.5f, radius * 2f);
                cyl.SetActive(true);

                if (placed < _towerPool.Count && !Application.isBatchMode)
                {
                    GameObject tower = _towerPool[placed];
                    float towerBaseY = groundY - 0.15f;
                    tower.transform.position = new Vector3(worldPos.x, towerBaseY, worldPos.z);
                    var ring = tower.GetComponentInChildren<LineRenderer>();
                    if (ring != null)
                    {
                        const int segs = 48;
                        ring.positionCount = segs;
                        for (int s = 0; s < segs; s++)
                        {
                            float a = (s / (float)segs) * Mathf.PI * 2f;
                            float rx = Mathf.Cos(a) * radius;
                            float rz = Mathf.Sin(a) * radius;
                            float ringGroundY = activeOsmDistrict != null
                                ? activeOsmDistrict.SampleGroundHeightWorld(new Vector3(worldPos.x + rx, groundY, worldPos.z + rz))
                                : groundY;
                            ring.SetPosition(s, new Vector3(rx, (ringGroundY - towerBaseY) + 0.35f, rz));
                        }
                    }
                    tower.SetActive(true);
                }

                _activeHazards.Add(new HazardInfo
                {
                    worldPos = worldPos,
                    radius = radius,
                    halfHeight = effH * 0.5f
                });
                placed++;
            }

            Physics.SyncTransforms();
        }

        public Vector3 GetWindAt(Vector3 worldPos)
        {
            return GetWindAt(worldPos, obstacleLayerMask: 0, simToRealScale: 0f);
        }

        /// <summary>
        /// Computes 3D urban wind with atmospheric boundary-layer altitude shear and building wake turbulence.
        /// </summary>
        public Vector3 GetWindAt(Vector3 worldPos, int obstacleLayerMask, float simToRealScale)
        {
            if (_windStrength <= 0.001f) return Vector3.zero;

            float s = Mathf.Clamp01(simToRealScale);
            float localAlt = Mathf.Max(0f, worldPos.y - transform.position.y);

            // Atmospheric boundary layer: calmer near street level, stronger above rooflines
            float logProfile = Mathf.Clamp(0.62f + 0.16f * Mathf.Log(1f + localAlt * 0.25f), 0.60f, 1.30f);
            float altScale = Mathf.Lerp(1.0f, logProfile, s);

            float t = Time.time * turbulenceTimeScale;
            float nx = (Mathf.PerlinNoise(worldPos.x * turbulenceFrequency + _noiseSeedX, worldPos.z * turbulenceFrequency + t) - 0.5f) * 2f;
            float nz = (Mathf.PerlinNoise(worldPos.z * turbulenceFrequency + _noiseSeedZ, worldPos.x * turbulenceFrequency + t) - 0.5f) * 2f;
            float ny = (Mathf.PerlinNoise((worldPos.x + worldPos.z) * turbulenceFrequency, worldPos.y * turbulenceFrequency + t) - 0.5f) * 2f;

            Vector3 meanWind = _baseWind * altScale;
            Vector3 gust = new Vector3(nx, ny * 0.35f, nz) * (_windStrength * gustFraction * altScale);

            // Leeward urban building wake / vortex shedding when a building sits directly upwind
            if (s > 0.01f && obstacleLayerMask != 0 && _baseWind.sqrMagnitude > 0.04f)
            {
                Vector3 upwindDir = -_baseWind.normalized;
                if (Physics.Raycast(worldPos, upwindDir, out RaycastHit wakeHit, 16.0f, obstacleLayerMask, QueryTriggerInteraction.Ignore))
                {
                    float wakeProximity = 1f - Mathf.Clamp01(wakeHit.distance / 16.0f);
                    // Shelter reduces steady mean flow behind a building, while injecting swirling 3D vortices
                    meanWind *= Mathf.Lerp(1f, 0.62f, wakeProximity * s);
                    float tf = Time.time * 1.45f;
                    float wx = (Mathf.PerlinNoise(worldPos.x * 0.11f + _noiseSeedX, worldPos.y * 0.11f + tf) - 0.5f) * 2f;
                    float wy = (Mathf.PerlinNoise(worldPos.y * 0.12f + _noiseSeedZ, worldPos.z * 0.11f + tf) - 0.5f) * 2f;
                    float wz = (Mathf.PerlinNoise(worldPos.z * 0.11f + _noiseSeedX, worldPos.x * 0.11f - tf) - 0.5f) * 2f;
                    gust += new Vector3(wx, wy * 0.65f, wz) * (_windStrength * 0.62f * wakeProximity * s);
                }
            }

            return meanWind + gust;
        }

        /// <summary>
        /// Continuous passive RF interference warning [0, 1] measurable by an onboard SDR/RF receiver
        /// as a drone approaches or enters an active EW Jamming zone (rises smoothly over 18m outside radius).
        /// </summary>
        public float GetRfInterferenceWarning(Vector3 worldPos, float warningMarginMeters = 18.0f)
        {
            float peak = 0f;
            for (int i = 0; i < _activeHazards.Count; i++)
            {
                HazardInfo h = _activeHazards[i];
                float vDist = Mathf.Max(0f, Mathf.Abs(worldPos.y - h.worldPos.y) - h.halfHeight);
                if (vDist > warningMarginMeters) continue;
                float dx = worldPos.x - h.worldPos.x;
                float dz = worldPos.z - h.worldPos.z;
                float horizDist = Mathf.Sqrt(dx * dx + dz * dz);
                float edgeDist = Mathf.Max(0f, horizDist - h.radius);
                float totalEdgeDist = Mathf.Sqrt(edgeDist * edgeDist + vDist * vDist);
                if (totalEdgeDist < warningMarginMeters)
                {
                    float rssi = 1f - (totalEdgeDist / warningMarginMeters);
                    if (rssi > peak) peak = rssi;
                }
            }
            return Mathf.Clamp01(peak);
        }

        public bool IsInsideHazard(Vector3 worldPos)
        {
            for (int i = 0; i < _activeHazards.Count; i++)
            {
                HazardInfo h = _activeHazards[i];
                if (Mathf.Abs(worldPos.y - h.worldPos.y) > h.halfHeight) continue;
                float dx = worldPos.x - h.worldPos.x;
                float dz = worldPos.z - h.worldPos.z;
                if (dx * dx + dz * dz <= h.radius * h.radius)
                {
                    return true;
                }
            }
            return false;
        }

        public bool IsClearOfHazards(Vector3 worldPos, float margin)
        {
            for (int i = 0; i < _activeHazards.Count; i++)
            {
                HazardInfo h = _activeHazards[i];
                float r = h.radius + margin;
                float dx = worldPos.x - h.worldPos.x;
                float dz = worldPos.z - h.worldPos.z;
                if (dx * dx + dz * dz <= r * r && Mathf.Abs(worldPos.y - h.worldPos.y) <= h.halfHeight + margin)
                {
                    return false;
                }
            }
            return true;
        }

        private static void TrySetTag(GameObject go, string tagName)
        {
            try
            {
                go.tag = tagName;
            }
            catch (UnityException)
            {
            }
        }
    }
}
