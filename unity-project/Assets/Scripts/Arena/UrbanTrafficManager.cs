using System.Collections.Generic;
using UnityEngine;

namespace RLSwarm.Arena
{
    /// <summary>
    /// Simulates dense, zero-GC urban vehicle traffic (sedans, taxis, SUVs, delivery trucks, city buses)
    /// along real pre-baked OpenStreetMap lanes (OsmDistrictInstance.trafficLanes) with same-lane headway spacing
    /// and sculpted single-mesh procedural vehicle silhouettes (1 MeshRenderer per vehicle for high FPS).
    ///
    /// Serves BOTH visual realism and Counter-UAS RL sensor challenges:
    /// 1. Physical / LiDAR dynamic obstacles (Obstacle layer, tag "Vehicle") that low-flying drones must avoid.
    /// 2. Moving ground-traffic returns injected into TacticalEntitiesBuffer (Self-Attention learns to ignore
    ///    cruising cars overhead and dodge buses/trucks crossing low-altitude dive trajectories).
    /// 3. Micro-Doppler / EO sensor clutter when the Intruder flies low (< 18m AGL) over moving traffic,
    ///    degrading defenders' radar/EO tracking range & SNR realistically.
    /// </summary>
    public class UrbanTrafficManager : MonoBehaviour
    {
        public enum VehicleClass
        {
            Sedan = 0,
            Taxi = 1,
            Suv = 2,
            Truck = 3,
            Bus = 4
        }

        public struct TrafficVehicleInfo
        {
            public Vector3 worldPos;
            public Vector3 worldVel;
            public float boundingRadius;
            public float clutterWeight;
        }

        private class PooledVehicle
        {
            public GameObject root;
            public Rigidbody body;
            public BoxCollider collider;
            public VehicleClass vClass;
            public Vector3 dims; // width, height, length
            public float boundingRadius;
            public float clutterWeight;

            public int laneIndex;
            public float distAlongLane;
            public float baseSpeed;
            public float currentSpeed;
            public float phaseSeed;
            public Vector3 currentWorldPos;
            public Vector3 currentWorldVel;
            public float smoothedCesiumGroundY;
            public float nextGroundProbeTime;
            public bool active;
        }

        [Header("Traffic Pool & Sensor Clutter")]
        public int maxVehiclePool = 112;
        [Tooltip("AGL altitude (m) below which nearby moving vehicles generate micro-Doppler radar/EO clutter.")]
        public float clutterMaxAltitude = 18.0f;
        [Tooltip("Horizontal radius (m) around a moving vehicle where low-flying drones receive Doppler clutter.")]
        public float clutterHorizontalRadius = 22.0f;

        [Header("Optional Visual Materials (Demo/Editor Only)")]
        public Material[] carBodyMaterials;
        public Material taxiBodyMaterial;
        public Material busBodyMaterial;
        public Material truckCargoMaterial;
        public Material vehicleGlassMaterial;
        public Material tireMaterial;
        public Material headlightMaterial;
        public Material taillightMaterial;

        private static readonly Mesh[] s_cachedClassMeshes = new Mesh[5];

        private readonly List<PooledVehicle> _pool = new List<PooledVehicle>();
        private readonly List<OsmTrafficLaneData> _activeLanes = new List<OsmTrafficLaneData>();
        private readonly List<OsmTrafficLaneData> _fallbackLanes = new List<OsmTrafficLaneData>();
        private readonly float[] _scratchBestDistSq = new float[8];
        private readonly int[] _scratchBestIndices = new int[8];

        private Transform _container;
        private Transform _districtTransform;
        private OsmDistrictInstance _activeDistrict;
        private bool _hugCesiumTerrain;
        private int _obstacleLayer = -1;
        private int _activeCount;
        private float _lastEvaluatedClutter;

        public int ActiveVehicleCount => _activeCount;
        public float LastEvaluatedClutter => _lastEvaluatedClutter;

        private void Awake()
        {
            _obstacleLayer = LayerMask.NameToLayer("Obstacle");
            EnsureMaterialsIfMissing();
            EnsurePool();
        }

        public void ResetTraffic(
            int requestedVehicles,
            OsmDistrictInstance activeDistrict,
            Vector3 arenaSize,
            bool hugCesiumTerrain)
        {
            _obstacleLayer = LayerMask.NameToLayer("Obstacle");
            EnsureMaterialsIfMissing();
            EnsurePool();

            _activeDistrict = activeDistrict;
            _hugCesiumTerrain = hugCesiumTerrain && !Application.isBatchMode;
            _activeLanes.Clear();
            _lastEvaluatedClutter = 0f;

            if (activeDistrict != null && activeDistrict.trafficLanes != null && activeDistrict.trafficLanes.Length > 0)
            {
                _districtTransform = activeDistrict.transform;
                for (int i = 0; i < activeDistrict.trafficLanes.Length; i++)
                {
                    OsmTrafficLaneData lane = activeDistrict.trafficLanes[i];
                    if (lane != null && lane.points != null && lane.points.Length >= 2 && lane.totalLength >= 18f)
                    {
                        _activeLanes.Add(lane);
                    }
                }
            }
            else
            {
                _districtTransform = transform;
                BuildFallbackAvenueLanes(arenaSize);
                _activeLanes.AddRange(_fallbackLanes);
            }

            int targetCount = _activeLanes.Count > 0
                ? Mathf.Clamp(requestedVehicles, 0, _pool.Count)
                : 0;
            _activeCount = targetCount;

            // Concentrate streams onto top busiest arterial boulevards & streets (2-4 vehicles per lane) so traffic feels genuinely alive
            int laneCap = _activeLanes.Count > 0
                ? Mathf.Min(_activeLanes.Count, Mathf.Clamp(targetCount / 2 + 6, 12, 64))
                : 1;

            for (int i = 0; i < _pool.Count; i++)
            {
                PooledVehicle v = _pool[i];
                if (i >= targetCount)
                {
                    v.active = false;
                    v.currentWorldVel = Vector3.zero;
                    if (v.root.activeSelf) v.root.SetActive(false);
                    continue;
                }

                v.laneIndex = i % laneCap;
                OsmTrafficLaneData lane = _activeLanes[v.laneIndex];
                int slotOnLane = i / laneCap;
                int totalOnLane = Mathf.Max(1, (targetCount - 1 - v.laneIndex) / laneCap + 1);

                float frac = ((slotOnLane + Random.Range(0.12f, 0.72f)) / totalOnLane) % 1.0f;
                v.distAlongLane = frac * lane.totalLength;
                v.phaseSeed = Random.Range(0f, 100f);

                float speedScale = v.vClass switch
                {
                    VehicleClass.Bus => 0.68f,
                    VehicleClass.Truck => 0.76f,
                    VehicleClass.Suv => 0.94f,
                    VehicleClass.Taxi => Random.Range(0.95f, 1.12f),
                    _ => Random.Range(0.88f, 1.08f)
                };
                v.baseSpeed = Mathf.Clamp(lane.speedLimit * speedScale, 6.0f, 16.8f);
                v.currentSpeed = v.baseSpeed;
                v.smoothedCesiumGroundY = transform.position.y;
                v.nextGroundProbeTime = 0f;
                v.active = true;

                if (!v.root.activeSelf) v.root.SetActive(true);
                EvaluateAndApplyPose(v, i, dt: 0f, initialSnap: true);
            }
        }

        public void StepTraffic(float dt)
        {
            if (_activeCount <= 0 || _activeLanes.Count == 0 || dt <= 0f) return;

            for (int i = 0; i < _activeCount; i++)
            {
                PooledVehicle v = _pool[i];
                if (!v.active) continue;
                EvaluateAndApplyPose(v, i, dt, initialSnap: false);
            }
        }

        /// <summary>
        /// Writes up to maxCount nearest moving vehicles within maxRange into outBuffer (zero-GC).
        /// </summary>
        public int GetNearestVehicles(Vector3 observerPos, float maxRange, int maxCount, TrafficVehicleInfo[] outBuffer)
        {
            if (_activeCount <= 0 || maxCount <= 0 || outBuffer == null || outBuffer.Length == 0) return 0;

            int cap = Mathf.Min(maxCount, outBuffer.Length);
            float maxRangeSq = maxRange * maxRange;
            int found = 0;

            float[] bestDistSq = _scratchBestDistSq;
            int[] bestIndices = _scratchBestIndices;

            for (int i = 0; i < _activeCount; i++)
            {
                PooledVehicle v = _pool[i];
                if (!v.active) continue;
                float dSq = (v.currentWorldPos - observerPos).sqrMagnitude;
                if (dSq > maxRangeSq) continue;

                int insertAt = found;
                if (found == cap)
                {
                    if (dSq >= bestDistSq[cap - 1]) continue;
                    insertAt = cap - 1;
                }
                else
                {
                    found++;
                }

                while (insertAt > 0 && dSq < bestDistSq[insertAt - 1])
                {
                    bestDistSq[insertAt] = bestDistSq[insertAt - 1];
                    bestIndices[insertAt] = bestIndices[insertAt - 1];
                    insertAt--;
                }
                bestDistSq[insertAt] = dSq;
                bestIndices[insertAt] = i;
            }

            for (int k = 0; k < found; k++)
            {
                PooledVehicle v = _pool[bestIndices[k]];
                outBuffer[k] = new TrafficVehicleInfo
                {
                    worldPos = v.currentWorldPos,
                    worldVel = v.currentWorldVel,
                    boundingRadius = v.boundingRadius,
                    clutterWeight = v.clutterWeight
                };
            }

            return found;
        }

        /// <summary>
        /// Computes normalized [0, 1] micro-Doppler & optical traffic clutter factor for a target drone
        /// flying low above busy moving vehicles (stronger near buses & delivery trucks).
        /// </summary>
        public float ComputeTrafficClutterFactor(Vector3 targetWorldPos, float arenaFloorY)
        {
            if (_activeCount <= 0)
            {
                _lastEvaluatedClutter = 0f;
                return 0f;
            }

            float agl = targetWorldPos.y - arenaFloorY;
            if (agl > clutterMaxAltitude || agl < -2f)
            {
                _lastEvaluatedClutter = 0f;
                return 0f;
            }

            float altWeight = Mathf.Clamp01(1f - Mathf.Max(0f, agl - 4f) / Mathf.Max(1f, clutterMaxAltitude - 4f));
            float rMax = Mathf.Max(4f, clutterHorizontalRadius);
            float rMaxSq = rMax * rMax;

            float clutterSum = 0f;
            for (int i = 0; i < _activeCount; i++)
            {
                PooledVehicle v = _pool[i];
                if (!v.active) continue;
                float dx = targetWorldPos.x - v.currentWorldPos.x;
                float dz = targetWorldPos.z - v.currentWorldPos.z;
                float hSq = dx * dx + dz * dz;
                if (hSq >= rMaxSq) continue;

                float speedFactor = Mathf.Clamp01(v.currentWorldVel.magnitude / 8.0f);
                float prox = 1f - Mathf.Sqrt(hSq) / rMax;
                clutterSum += prox * v.clutterWeight * (0.35f + 0.65f * speedFactor);
            }

            float result = Mathf.Clamp01(clutterSum * altWeight);
            _lastEvaluatedClutter = result;
            return result;
        }

        public bool IsClearOfTraffic(Vector3 worldPos, float clearance)
        {
            for (int i = 0; i < _activeCount; i++)
            {
                PooledVehicle v = _pool[i];
                if (!v.active) continue;
                float r = v.boundingRadius + clearance;
                if ((v.currentWorldPos - worldPos).sqrMagnitude < r * r)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Simple zero-GC same-lane car-following headway check so vehicles never clip through the car ahead.
        /// </summary>
        private float ComputeHeadwayFactor(PooledVehicle self, int selfIdx, float laneLength)
        {
            float minBumperGap = 100f;
            for (int j = 0; j < _activeCount; j++)
            {
                if (j == selfIdx) continue;
                PooledVehicle other = _pool[j];
                if (!other.active || other.laneIndex != self.laneIndex) continue;

                float delta = other.distAlongLane - self.distAlongLane;
                if (delta < 0f) delta += laneLength;
                float bumperGap = delta - (self.dims.z + other.dims.z) * 0.5f;
                if (bumperGap < minBumperGap) minBumperGap = bumperGap;
            }

            if (minBumperGap >= 11.5f) return 1.0f;
            if (minBumperGap <= 2.6f) return 0.08f;
            return Mathf.Clamp01((minBumperGap - 2.6f) / 8.9f);
        }

        private void EvaluateAndApplyPose(PooledVehicle v, int selfIdx, float dt, bool initialSnap)
        {
            OsmTrafficLaneData lane = _activeLanes[v.laneIndex];
            if (dt > 0f)
            {
                float laneNorm = lane.totalLength > 1f ? v.distAlongLane / lane.totalLength : 0.5f;
                float junctionFactor = (laneNorm < 0.07f || laneNorm > 0.93f) ? 0.72f : 1.0f;
                float wave = 0.92f + 0.12f * Mathf.Sin(Time.time * 0.45f + v.phaseSeed);
                float headway = ComputeHeadwayFactor(v, selfIdx, lane.totalLength);
                float targetSpeed = v.baseSpeed * junctionFactor * wave * headway;
                v.currentSpeed = Mathf.Lerp(v.currentSpeed, targetSpeed, Mathf.Clamp01(dt * 4.5f));

                v.distAlongLane += v.currentSpeed * dt;
                if (v.distAlongLane >= lane.totalLength)
                {
                    v.distAlongLane -= lane.totalLength;
                }
            }

            SampleLaneLocal(lane, v.distAlongLane, out Vector3 localPos, out Vector3 localForward);

            Vector3 worldGroundPos = _districtTransform != null
                ? _districtTransform.TransformPoint(localPos)
                : transform.position + localPos;
            Vector3 worldForward = _districtTransform != null
                ? _districtTransform.TransformDirection(localForward)
                : localForward;
            if (_hugCesiumTerrain || _activeDistrict == null || !_activeDistrict.HasTerrainElevation)
            {
                worldForward.y = 0f;
            }
            if (worldForward.sqrMagnitude < 1e-4f) worldForward = Vector3.forward;
            else
            {
                worldForward.Normalize();
                // Clamp pitch on steep DEM hills to realistic automotive grades (<= ~20 deg)
                if (Mathf.Abs(worldForward.y) > 0.35f)
                {
                    worldForward.y = Mathf.Clamp(worldForward.y, -0.35f, 0.35f);
                    worldForward.Normalize();
                }
            }

            // In Cesium photogrammetry mode, softly snap cars to real Google 3D Tiles street height without frame jitter
            if (_hugCesiumTerrain)
            {
                if (initialSnap) v.smoothedCesiumGroundY = worldGroundPos.y;
                if (_obstacleLayer >= 0 && (initialSnap || Time.time >= v.nextGroundProbeTime))
                {
                    v.nextGroundProbeTime = Time.time + 0.25f;
                    Vector3 probeOrigin = new Vector3(worldGroundPos.x, worldGroundPos.y + 32f, worldGroundPos.z);
                    if (Physics.Raycast(probeOrigin, Vector3.down, out RaycastHit hit, 64f, 1 << _obstacleLayer, QueryTriggerInteraction.Ignore))
                    {
                        if (!hit.collider.CompareTag("Vehicle"))
                        {
                            float hitY = hit.point.y;
                            if (Mathf.Abs(hitY - worldGroundPos.y) < 18f)
                            {
                                v.smoothedCesiumGroundY = initialSnap ? hitY : Mathf.Lerp(v.smoothedCesiumGroundY, hitY, 0.35f);
                            }
                        }
                    }
                }
                worldGroundPos.y = v.smoothedCesiumGroundY;
            }

            Vector3 upVec = (!_hugCesiumTerrain && _activeDistrict != null && _activeDistrict.HasTerrainElevation)
                ? Vector3.Slerp(Vector3.up, _activeDistrict.SampleGroundNormalWorld(worldGroundPos), 0.75f).normalized
                : Vector3.up;
            Vector3 centerPos = worldGroundPos + upVec * (v.dims.y * 0.5f);
            Quaternion rot = Quaternion.LookRotation(worldForward, upVec);

            if (dt > 0f && !initialSnap)
            {
                Vector3 delta = centerPos - v.currentWorldPos;
                v.currentWorldVel = delta.sqrMagnitude < 25f ? (delta / dt) : (worldForward * v.currentSpeed);
            }
            else
            {
                v.currentWorldVel = worldForward * v.baseSpeed;
            }

            v.currentWorldPos = centerPos;
            v.root.transform.SetPositionAndRotation(worldGroundPos, rot);
        }

        private static void SampleLaneLocal(OsmTrafficLaneData lane, float dist, out Vector3 pos, out Vector3 forward)
        {
            Vector3[] pts = lane.points;
            float accum = 0f;
            for (int i = 0; i < pts.Length - 1; i++)
            {
                Vector3 a = pts[i];
                Vector3 b = pts[i + 1];
                Vector3 d = b - a;
                float segLen = d.magnitude;
                if (segLen < 0.01f) continue;

                if (accum + segLen >= dist || i == pts.Length - 2)
                {
                    float t = Mathf.Clamp01((dist - accum) / segLen);
                    pos = Vector3.Lerp(a, b, t);
                    forward = d / segLen;
                    return;
                }
                accum += segLen;
            }

            pos = pts[0];
            forward = pts.Length > 1 ? (pts[1] - pts[0]).normalized : Vector3.forward;
        }

        private void BuildFallbackAvenueLanes(Vector3 arenaSize)
        {
            _fallbackLanes.Clear();
            float hx = Mathf.Max(40f, arenaSize.x * 0.5f - 28f);
            float hz = Mathf.Max(40f, arenaSize.z * 0.5f - 28f);
            float[] offsets = { -hx * 0.60f, -hx * 0.20f, hx * 0.20f, hx * 0.60f };

            for (int i = 0; i < offsets.Length; i++)
            {
                float x = offsets[i];
                _fallbackLanes.Add(new OsmTrafficLaneData
                {
                    points = new[] { new Vector3(x - 3f, 0.085f, -hz), new Vector3(x - 3f, 0.085f, hz) },
                    totalLength = hz * 2f,
                    speedLimit = 13f,
                    laneWidth = 3.5f,
                    isMajor = true
                });
                _fallbackLanes.Add(new OsmTrafficLaneData
                {
                    points = new[] { new Vector3(x + 3f, 0.085f, hz), new Vector3(x + 3f, 0.085f, -hz) },
                    totalLength = hz * 2f,
                    speedLimit = 13f,
                    laneWidth = 3.5f,
                    isMajor = true
                });
            }
            for (int i = 0; i < offsets.Length; i++)
            {
                float z = offsets[i];
                _fallbackLanes.Add(new OsmTrafficLaneData
                {
                    points = new[] { new Vector3(-hx, 0.085f, z - 3f), new Vector3(hx, 0.085f, z - 3f) },
                    totalLength = hx * 2f,
                    speedLimit = 12f,
                    laneWidth = 3.5f,
                    isMajor = true
                });
                _fallbackLanes.Add(new OsmTrafficLaneData
                {
                    points = new[] { new Vector3(hx, 0.085f, z + 3f), new Vector3(-hx, 0.085f, z + 3f) },
                    totalLength = hx * 2f,
                    speedLimit = 12f,
                    laneWidth = 3.5f,
                    isMajor = true
                });
            }
        }

        private void EnsurePool()
        {
            if (_container == null)
            {
                Transform existing = transform.Find("UrbanTrafficContainer");
                if (existing != null) _container = existing;
                else
                {
                    var go = new GameObject("UrbanTrafficContainer");
                    go.transform.SetParent(transform, false);
                    _container = go.transform;
                }
            }

            while (_pool.Count < maxVehiclePool)
            {
                int idx = _pool.Count;
                VehicleClass vClass = PickVehicleClass(idx);
                Vector3 dims = GetDimsForClass(vClass);

                GameObject root = new GameObject($"Traffic_{vClass}_{idx:D3}");
                root.transform.SetParent(_container, false);
                TrySetTag(root, "Vehicle");
                if (_obstacleLayer >= 0) root.layer = _obstacleLayer;

                var rb = root.AddComponent<Rigidbody>();
                rb.isKinematic = true;
                rb.useGravity = false;
                rb.interpolation = Application.isBatchMode ? RigidbodyInterpolation.None : RigidbodyInterpolation.Interpolate;

                var col = root.AddComponent<BoxCollider>();
                col.size = dims;
                col.center = new Vector3(0f, dims.y * 0.5f, 0f);

                if (!Application.isBatchMode)
                {
                    AttachSculptedVehicleRenderer(root, vClass, idx);
                }

                root.SetActive(false);
                _pool.Add(new PooledVehicle
                {
                    root = root,
                    body = rb,
                    collider = col,
                    vClass = vClass,
                    dims = dims,
                    boundingRadius = new Vector3(dims.x * 0.5f, dims.y * 0.5f, dims.z * 0.5f).magnitude,
                    clutterWeight = vClass switch
                    {
                        VehicleClass.Bus => 1.45f,
                        VehicleClass.Truck => 1.25f,
                        VehicleClass.Suv => 1.00f,
                        _ => 0.82f
                    }
                });
            }
        }

        private static VehicleClass PickVehicleClass(int idx)
        {
            int m = idx % 12;
            if (m == 0) return VehicleClass.Bus;            // ~8% city transit buses
            if (m == 4 || m == 9) return VehicleClass.Truck; // ~17% delivery trucks
            if (m == 2 || m == 7) return VehicleClass.Taxi;  // ~17% city taxis
            if (m == 1 || m == 5 || m == 10) return VehicleClass.Suv; // ~25% SUVs/crossovers
            return VehicleClass.Sedan;                      // ~33% passenger sedans
        }

        private static Vector3 GetDimsForClass(VehicleClass c)
        {
            return c switch
            {
                VehicleClass.Bus => new Vector3(2.55f, 3.20f, 11.2f),
                VehicleClass.Truck => new Vector3(2.35f, 2.95f, 7.2f),
                VehicleClass.Suv => new Vector3(1.98f, 1.78f, 4.75f),
                _ => new Vector3(1.86f, 1.44f, 4.50f)
            };
        }

        private void AttachSculptedVehicleRenderer(GameObject root, VehicleClass vClass, int idx)
        {
            Mesh mesh = GetOrBuildVehicleMesh(vClass);
            var mf = root.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;

            Material paint = vClass switch
            {
                VehicleClass.Bus => busBodyMaterial,
                VehicleClass.Truck => truckCargoMaterial,
                VehicleClass.Taxi => taxiBodyMaterial,
                _ => (carBodyMaterials != null && carBodyMaterials.Length > 0)
                    ? carBodyMaterials[idx % carBodyMaterials.Length]
                    : busBodyMaterial
            };

            var mr = root.AddComponent<MeshRenderer>();
            // Submeshes: 0=Body Paint, 1=Tinted Glass, 2=Tires & Dark Trim, 3=Headlights (+Taxi sign), 4=Taillights
            mr.sharedMaterials = new[]
            {
                paint,
                vehicleGlassMaterial,
                tireMaterial,
                headlightMaterial,
                taillightMaterial
            };
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
            mr.receiveShadows = true;
        }

        private static Mesh GetOrBuildVehicleMesh(VehicleClass vClass)
        {
            int key = (int)vClass;
            if (s_cachedClassMeshes[key] != null) return s_cachedClassMeshes[key];

            var verts = new List<Vector3>(256);
            var norms = new List<Vector3>(256);
            var subs = new List<int>[5];
            for (int i = 0; i < 5; i++) subs[i] = new List<int>(128);

            Vector3 dims = GetDimsForClass(vClass);
            float hw = dims.x * 0.5f;
            float hl = dims.z * 0.5f;

            if (vClass == VehicleClass.Bus)
            {
                // Sleek modern city transit bus with slightly raked nose, panoramic wrap windows & roof AC pods
                Vector2[] bodyProf =
                {
                    new Vector2(-hl, 0.34f), new Vector2(hl, 0.34f), new Vector2(hl, 1.35f),
                    new Vector2(hl - 0.15f, 3.05f), new Vector2(-hl + 0.10f, 3.08f), new Vector2(-hl, 1.35f)
                };
                AppendExtrudedProfile(verts, norms, subs[0], bodyProf, hw);
                // Panoramic dark glass wrap band (slightly proud of body)
                AppendBox(verts, norms, subs[1], new Vector3(0f, 2.08f, 0.08f), new Vector3(dims.x + 0.04f, 1.12f, dims.z - 0.22f));
                // Rooftop HVAC units + dark lower bumpers
                AppendBox(verts, norms, subs[0], new Vector3(0f, 3.18f, -0.4f), new Vector3(1.65f, 0.24f, 4.2f));
                AppendBox(verts, norms, subs[2], new Vector3(0f, 0.38f, hl - 0.05f), new Vector3(dims.x * 0.96f, 0.28f, 0.18f));
                AppendBox(verts, norms, subs[2], new Vector3(0f, 0.38f, -hl + 0.05f), new Vector3(dims.x * 0.96f, 0.28f, 0.18f));
                AddFourWheels(verts, norms, subs[2], hw * 0.94f, hl * 0.62f, 0.48f, 0.30f);
                AddLights(verts, norms, subs[3], subs[4], hw * 0.72f, 0.76f, hl + 0.02f, 0.34f, 0.18f);
                // Illuminated front destination board
                AppendBox(verts, norms, subs[3], new Vector3(0f, 2.86f, hl - 0.06f), new Vector3(1.45f, 0.20f, 0.08f));
            }
            else if (vClass == VehicleClass.Truck)
            {
                // Delivery box truck: tall white cargo box + chamfered forward cab + slanted windshield
                AppendBox(verts, norms, subs[0], new Vector3(0f, 1.80f, -1.00f), new Vector3(dims.x, 2.30f, dims.z * 0.68f));
                Vector2[] cabProf =
                {
                    new Vector2(1.45f, 0.42f), new Vector2(hl, 0.42f), new Vector2(hl, 1.28f),
                    new Vector2(hl - 0.38f, 2.38f), new Vector2(1.45f, 2.38f)
                };
                AppendExtrudedProfile(verts, norms, subs[0], cabProf, hw * 0.93f);
                // Cab windshield + side windows
                AppendBox(verts, norms, subs[1], new Vector3(0f, 1.82f, hl - 0.50f), new Vector3(dims.x * 0.90f, 0.76f, 0.88f));
                // Dark chassis rail & rear bumper
                AppendBox(verts, norms, subs[2], new Vector3(0f, 0.52f, -0.45f), new Vector3(dims.x * 0.76f, 0.34f, dims.z * 0.88f));
                AddFourWheels(verts, norms, subs[2], hw * 0.92f, hl * 0.64f, 0.46f, 0.28f);
                AddLights(verts, norms, subs[3], subs[4], hw * 0.74f, 0.72f, hl + 0.02f, 0.30f, 0.16f);
            }
            else if (vClass == VehicleClass.Suv)
            {
                // Modern contoured SUV / crossover silhouette (sloped hood, raked windshield, long roof, hatchback)
                Vector2[] bodyProf =
                {
                    new Vector2(-hl, 0.36f), new Vector2(hl, 0.34f), new Vector2(hl, 0.86f),
                    new Vector2(hl - 0.14f, 1.04f), new Vector2(0.95f, 1.12f), new Vector2(0.32f, 1.74f),
                    new Vector2(-1.68f, 1.74f), new Vector2(-hl + 0.08f, 1.14f), new Vector2(-hl, 0.84f)
                };
                AppendExtrudedProfile(verts, norms, subs[0], bodyProf, hw);
                // Greenhouse glass slightly proud on sides + windshield
                Vector2[] glassProf =
                {
                    new Vector2(-1.92f, 1.12f), new Vector2(0.92f, 1.12f),
                    new Vector2(0.36f, 1.66f), new Vector2(-1.60f, 1.66f)
                };
                AppendExtrudedProfile(verts, norms, subs[1], glassProf, hw * 0.90f);
                AppendBox(verts, norms, subs[1], new Vector3(0f, 1.38f, -0.45f), new Vector3(dims.x + 0.02f, 0.46f, 2.38f));
                // Lower dark bumper trim
                AppendBox(verts, norms, subs[2], new Vector3(0f, 0.36f, 0f), new Vector3(dims.x * 0.96f, 0.22f, dims.z + 0.04f));
                AddFourWheels(verts, norms, subs[2], hw * 0.95f, hl * 0.62f, 0.37f, 0.24f);
                AddLights(verts, norms, subs[3], subs[4], hw * 0.72f, 0.74f, hl + 0.02f, 0.30f, 0.14f);
            }
            else
            {
                // Sleek contoured sedan / city taxi (tapered hood, angled windshield, curved cabin roof, crisp trunk deck)
                Vector2[] bodyProf =
                {
                    new Vector2(-hl, 0.30f), new Vector2(hl, 0.28f), new Vector2(hl, 0.70f),
                    new Vector2(hl - 0.18f, 0.88f), new Vector2(0.90f, 0.94f), new Vector2(0.28f, 1.42f),
                    new Vector2(-0.98f, 1.42f), new Vector2(-1.62f, 0.96f), new Vector2(-hl + 0.06f, 0.90f),
                    new Vector2(-hl, 0.66f)
                };
                AppendExtrudedProfile(verts, norms, subs[0], bodyProf, hw);
                // Slanted cabin glass insert
                Vector2[] glassProf =
                {
                    new Vector2(-1.58f, 0.94f), new Vector2(0.88f, 0.94f),
                    new Vector2(0.32f, 1.36f), new Vector2(-0.94f, 1.36f)
                };
                AppendExtrudedProfile(verts, norms, subs[1], glassProf, hw * 0.88f);
                AppendBox(verts, norms, subs[1], new Vector3(0f, 1.15f, -0.32f), new Vector3(dims.x * 0.96f, 0.36f, 1.78f));
                // Dark bumper skirt
                AppendBox(verts, norms, subs[2], new Vector3(0f, 0.28f, 0f), new Vector3(dims.x * 0.96f, 0.18f, dims.z + 0.04f));
                AddFourWheels(verts, norms, subs[2], hw * 0.95f, hl * 0.62f, 0.33f, 0.22f);
                AddLights(verts, norms, subs[3], subs[4], hw * 0.70f, 0.62f, hl + 0.02f, 0.30f, 0.13f);

                if (vClass == VehicleClass.Taxi)
                {
                    // Iconic glowing roof TAXI light sign
                    AppendBox(verts, norms, subs[3], new Vector3(0f, 1.52f, -0.18f), new Vector3(0.56f, 0.16f, 0.24f));
                }
            }

            var mesh = new Mesh { name = $"VehicleMesh_{vClass}" };
            mesh.SetVertices(verts);
            mesh.SetNormals(norms);
            mesh.subMeshCount = 5;
            for (int s = 0; s < 5; s++) mesh.SetTriangles(subs[s], s);
            mesh.RecalculateBounds();
            s_cachedClassMeshes[key] = mesh;
            return mesh;
        }

        /// <summary>
        /// Extrudes a CCW 2D side-view silhouette polygon (z, y) cleanly along X in [-halfWidth, +halfWidth]
        /// with crisp flat-shaded normals for automotive bodywork.
        /// </summary>
        private static void AppendExtrudedProfile(List<Vector3> verts, List<Vector3> norms, List<int> tris, Vector2[] zyPoly, float halfWidth)
        {
            int n = zyPoly.Length;
            if (n < 3) return;

            // Left (-X) and Right (+X) side faces using triangle fan from centroid (all profiles are star-convex)
            Vector2 c = Vector2.zero;
            for (int i = 0; i < n; i++) c += zyPoly[i];
            c /= n;

            // Right side (+X normal)
            int cR = verts.Count;
            verts.Add(new Vector3(halfWidth, c.y, c.x));
            norms.Add(Vector3.right);
            for (int i = 0; i < n; i++)
            {
                verts.Add(new Vector3(halfWidth, zyPoly[i].y, zyPoly[i].x));
                norms.Add(Vector3.right);
            }
            for (int i = 0; i < n; i++)
            {
                int i0 = cR + 1 + i;
                int i1 = cR + 1 + ((i + 1) % n);
                tris.Add(cR); tris.Add(i1); tris.Add(i0);
            }

            // Left side (-X normal)
            int cL = verts.Count;
            verts.Add(new Vector3(-halfWidth, c.y, c.x));
            norms.Add(Vector3.left);
            for (int i = 0; i < n; i++)
            {
                verts.Add(new Vector3(-halfWidth, zyPoly[i].y, zyPoly[i].x));
                norms.Add(Vector3.left);
            }
            for (int i = 0; i < n; i++)
            {
                int i0 = cL + 1 + i;
                int i1 = cL + 1 + ((i + 1) % n);
                tris.Add(cL); tris.Add(i0); tris.Add(i1);
            }

            // Perimeter roof / hood / windshield / trunk / floor quads connecting -X to +X
            for (int i = 0; i < n; i++)
            {
                Vector2 p0 = zyPoly[i];
                Vector2 p1 = zyPoly[(i + 1) % n];
                Vector2 edge = p1 - p0;
                if (edge.sqrMagnitude < 1e-6f) continue;
                // Outward normal in (z, y) plane for CCW polygon: (dy, -dz) -> (0, -dz, dy)
                Vector3 nrm = new Vector3(0f, -edge.x, edge.y).normalized;

                int b = verts.Count;
                verts.Add(new Vector3(-halfWidth, p0.y, p0.x));
                verts.Add(new Vector3(+halfWidth, p0.y, p0.x));
                verts.Add(new Vector3(+halfWidth, p1.y, p1.x));
                verts.Add(new Vector3(-halfWidth, p1.y, p1.x));
                for (int k = 0; k < 4; k++) norms.Add(nrm);
                tris.Add(b); tris.Add(b + 1); tris.Add(b + 2);
                tris.Add(b); tris.Add(b + 2); tris.Add(b + 3);
            }
        }

        private static void AppendBox(List<Vector3> verts, List<Vector3> norms, List<int> tris, Vector3 center, Vector3 size)
        {
            Vector3 h = size * 0.5f;
            Vector3[] corners =
            {
                center + new Vector3(-h.x, -h.y, -h.z),
                center + new Vector3(+h.x, -h.y, -h.z),
                center + new Vector3(+h.x, +h.y, -h.z),
                center + new Vector3(-h.x, +h.y, -h.z),
                center + new Vector3(-h.x, -h.y, +h.z),
                center + new Vector3(+h.x, -h.y, +h.z),
                center + new Vector3(+h.x, +h.y, +h.z),
                center + new Vector3(-h.x, +h.y, +h.z),
            };
            int[,] faces =
            {
                { 0, 3, 2, 1 }, // -Z
                { 5, 6, 7, 4 }, // +Z
                { 4, 7, 3, 0 }, // -X
                { 1, 2, 6, 5 }, // +X
                { 3, 7, 6, 2 }, // +Y
                { 4, 0, 1, 5 }, // -Y
            };
            Vector3[] fNorms = { Vector3.back, Vector3.forward, Vector3.left, Vector3.right, Vector3.up, Vector3.down };

            for (int f = 0; f < 6; f++)
            {
                int b = verts.Count;
                for (int k = 0; k < 4; k++)
                {
                    verts.Add(corners[faces[f, k]]);
                    norms.Add(fNorms[f]);
                }
                tris.Add(b); tris.Add(b + 1); tris.Add(b + 2);
                tris.Add(b); tris.Add(b + 2); tris.Add(b + 3);
            }
        }

        private static void AddFourWheels(List<Vector3> verts, List<Vector3> norms, List<int> tris, float trackX, float axleZ, float radius, float width)
        {
            const int segs = 10;
            float step = Mathf.PI * 2f / segs;
            float hw = width * 0.5f;

            for (int side = -1; side <= 1; side += 2)
            {
                for (int axle = -1; axle <= 1; axle += 2)
                {
                    float cx = side * trackX;
                    float cy = radius;
                    float cz = axle * axleZ;

                    for (int i = 0; i < segs; i++)
                    {
                        float a0 = i * step;
                        float a1 = (i + 1) * step;
                        float c0 = Mathf.Cos(a0), s0 = Mathf.Sin(a0);
                        float c1 = Mathf.Cos(a1), s1 = Mathf.Sin(a1);

                        Vector3 n0 = new Vector3(0f, s0, c0);
                        Vector3 n1 = new Vector3(0f, s1, c1);
                        int b = verts.Count;
                        verts.Add(new Vector3(cx - hw, cy + s0 * radius, cz + c0 * radius));
                        verts.Add(new Vector3(cx + hw, cy + s0 * radius, cz + c0 * radius));
                        verts.Add(new Vector3(cx + hw, cy + s1 * radius, cz + c1 * radius));
                        verts.Add(new Vector3(cx - hw, cy + s1 * radius, cz + c1 * radius));
                        norms.Add(n0); norms.Add(n0); norms.Add(n1); norms.Add(n1);
                        tris.Add(b); tris.Add(b + 1); tris.Add(b + 2);
                        tris.Add(b); tris.Add(b + 2); tris.Add(b + 3);
                    }

                    // Outer wheel hubcap disc
                    float faceX = cx + side * hw;
                    Vector3 fN = side > 0 ? Vector3.right : Vector3.left;
                    int cIdx = verts.Count;
                    verts.Add(new Vector3(faceX, cy, cz));
                    norms.Add(fN);
                    for (int i = 0; i < segs; i++)
                    {
                        float a = i * step;
                        verts.Add(new Vector3(faceX, cy + Mathf.Sin(a) * radius, cz + Mathf.Cos(a) * radius));
                        norms.Add(fN);
                    }
                    for (int i = 0; i < segs; i++)
                    {
                        int i0 = cIdx + 1 + i;
                        int i1 = cIdx + 1 + ((i + 1) % segs);
                        if (side > 0) { tris.Add(cIdx); tris.Add(i1); tris.Add(i0); }
                        else { tris.Add(cIdx); tris.Add(i0); tris.Add(i1); }
                    }
                }
            }
        }

        private static void AddLights(List<Vector3> verts, List<Vector3> norms, List<int> headTris, List<int> tailTris, float lightX, float lightY, float zPos, float w, float h)
        {
            for (int side = -1; side <= 1; side += 2)
            {
                AppendBox(verts, norms, headTris, new Vector3(side * lightX, lightY, +zPos), new Vector3(w, h, 0.08f));
                AppendBox(verts, norms, tailTris, new Vector3(side * lightX, lightY, -zPos), new Vector3(w, h, 0.08f));
            }
        }

        private void EnsureMaterialsIfMissing()
        {
            if (Application.isBatchMode) return;
            Shader lit = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            if (lit == null) return;

            if (carBodyMaterials == null || carBodyMaterials.Length == 0)
            {
                carBodyMaterials = new[]
                {
                    MakeRuntimeMat(lit, new Color(0.90f, 0.91f, 0.93f), 0.12f, 0.84f), // Pearl white
                    MakeRuntimeMat(lit, new Color(0.62f, 0.65f, 0.70f), 0.48f, 0.86f), // Metallic silver
                    MakeRuntimeMat(lit, new Color(0.16f, 0.18f, 0.21f), 0.36f, 0.82f), // Graphite charcoal
                    MakeRuntimeMat(lit, new Color(0.14f, 0.26f, 0.44f), 0.38f, 0.84f), // Midnight blue
                    MakeRuntimeMat(lit, new Color(0.58f, 0.15f, 0.14f), 0.28f, 0.82f), // Crimson metallic
                    MakeRuntimeMat(lit, new Color(0.24f, 0.34f, 0.30f), 0.28f, 0.80f), // British racing sage
                    MakeRuntimeMat(lit, new Color(0.42f, 0.45f, 0.50f), 0.42f, 0.84f), // Gunmetal grey
                    MakeRuntimeMat(lit, new Color(0.76f, 0.66f, 0.50f), 0.30f, 0.82f), // Champagne bronze
                };
            }
            if (taxiBodyMaterial == null) taxiBodyMaterial = MakeRuntimeMat(lit, new Color(0.95f, 0.76f, 0.12f), 0.12f, 0.80f);
            if (busBodyMaterial == null) busBodyMaterial = MakeRuntimeMat(lit, new Color(0.14f, 0.44f, 0.72f), 0.12f, 0.68f);
            if (truckCargoMaterial == null) truckCargoMaterial = MakeRuntimeMat(lit, new Color(0.88f, 0.87f, 0.84f), 0.05f, 0.42f);
            if (vehicleGlassMaterial == null) vehicleGlassMaterial = MakeRuntimeMat(lit, new Color(0.06f, 0.10f, 0.15f), 0.48f, 0.95f);
            if (tireMaterial == null) tireMaterial = MakeRuntimeMat(lit, new Color(0.07f, 0.075f, 0.085f), 0.0f, 0.18f);
            if (headlightMaterial == null) headlightMaterial = MakeRuntimeMat(lit, new Color(1f, 0.96f, 0.84f), 0f, 0.85f, new Color(1.7f, 1.55f, 1.25f));
            if (taillightMaterial == null) taillightMaterial = MakeRuntimeMat(lit, new Color(0.95f, 0.12f, 0.10f), 0f, 0.85f, new Color(1.85f, 0.12f, 0.08f));
        }

        private static Material MakeRuntimeMat(Shader shader, Color color, float metallic, float smoothness, Color? emission = null)
        {
            var m = new Material(shader);
            m.SetColor("_BaseColor", color);
            m.SetColor("_Color", color);
            m.SetFloat("_Metallic", metallic);
            m.SetFloat("_Smoothness", smoothness);
            if (emission.HasValue)
            {
                m.EnableKeyword("_EMISSION");
                m.SetColor("_EmissionColor", emission.Value);
            }
            return m;
        }

        private static void TrySetTag(GameObject go, string tagName)
        {
            try { go.tag = tagName; } catch (UnityException) { }
        }
    }
}
