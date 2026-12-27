using System.Collections.Generic;
using UnityEngine;

namespace RLSwarm.Arena
{
    /// <summary>
    /// Pooled procedural 1:1 scale 3D urban district generator (260x90x260m default, 5x5 city blocks):
    /// - 16m wide 4-lane North-South and East-West avenues kept clear as high-speed urban canyons
    /// - World-scale 2-submesh building meshes: exact 3.5m floor height & 3.0m window bays (zero UV stretching)
    ///   and dedicated gravel/tar rooftop submesh (zero windows painted on roofs)
    /// - Varied procedural silhouettes: stepped skyscrapers (up to 77m / 22 floors), L-shaped corner blocks,
    ///   wide mid-rises, avenue fly-through arches, and elevated skybridges
    /// - Visual-only architectural detailing (rooftop parapets, elevator penthouses, HVAC units, aviation
    ///   obstruction masts & red beacons) pooled and skipped completely in headless batchMode training
    /// - Pure BoxCollider physics + analytical Bounds for fast, collision-free spawning
    /// </summary>
    public class ProceduralCityGenerator : MonoBehaviour
    {
        public const float FloorHeightMeters = 3.5f;
        public const float FacadeTileWidthMeters = 18.0f;  // 6 bays x 3.0m
        public const float FacadeTileHeightMeters = 14.0f; // 4 floors x 3.5m
        public const float RoofTileMeters = 12.0f;

        [Header("Pool & Urban Grid (260x90x260m default)")]
        [Tooltip("Total physics box pool shared across towers, stepped crowns, L-wings, arches, and skybridges.")]
        public int maxBoxPool = 260;
        [Tooltip("Number of city blocks per axis matching the tiled asphalt road texture.")]
        public int blocksPerAxis = 5;
        [Tooltip("Width of open 4-lane street avenues between city blocks (m).")]
        public float avenueWidth = 16.0f;
        public Vector2 footprintWidthRange = new Vector2(12.0f, 22.0f);
        public Vector2 heightRange = new Vector2(21.0f, 77.0f);
        public float wallMargin = 9.0f;
        public float minGapBetweenStructures = 5.5f;
        public float targetZoneClearance = 16.0f;

        [Header("Materials")]
        public Material buildingMaterial;
        public Material[] facadeMaterials;
        public Material roofMaterial;
        public Material parapetMaterial;
        public Material bridgeMaterial;
        public Material rooftopMetalMaterial;
        public Material aviationBeaconMaterial;

        [Header("Layers & Tags")]
        public string buildingTag = "Building";
        public string obstacleLayerName = "Obstacle";

        private struct PooledBox
        {
            public GameObject go;
            public Mesh mesh;
            public MeshRenderer renderer;
            public BoxCollider collider;
        }

        private struct TowerAnchor
        {
            public Vector3 baseCenter;
            public float widthX;
            public float widthZ;
            public float height;
            public int blockX;
            public int blockZ;
        }

        private readonly List<PooledBox> _boxPool = new List<PooledBox>();
        private readonly List<GameObject> _detailPool = new List<GameObject>();
        private readonly List<GameObject> _beaconPool = new List<GameObject>();
        private readonly List<Bounds> _activeCollisionBounds = new List<Bounds>();
        private readonly List<Bounds> _occupiedFootprints = new List<Bounds>();
        private readonly List<TowerAnchor> _placedTowers = new List<TowerAnchor>();

        // Reusable scratch buffers for zero-GC world-UV mesh updates
        private readonly Vector3[] _vertsScratch = new Vector3[24];
        private readonly Vector2[] _uvsScratch = new Vector2[24];
        private readonly Material[] _submeshMatsScratch = new Material[2];

        private Transform _container;
        private Transform _detailsContainer;
        private int _obstacleLayer = -1;
        private int _usedBoxes;
        private int _usedDetails;
        private int _usedBeacons;

        public int ActiveBuildingCount { get; private set; }
        public int ActiveStructureCount { get; private set; }

        private static readonly int[] SideTriangles =
        {
            0, 1, 2, 0, 2, 3,       // Front (-Z)
            4, 5, 6, 4, 6, 7,       // Back (+Z)
            8, 9, 10, 8, 10, 11,    // Left (-X)
            12, 13, 14, 12, 14, 15  // Right (+X)
        };

        private static readonly int[] CapTriangles =
        {
            16, 17, 18, 16, 18, 19, // Top (+Y)
            20, 21, 22, 20, 22, 23  // Bottom (-Y)
        };

        private static readonly Vector3[] BoxNormals =
        {
            Vector3.back, Vector3.back, Vector3.back, Vector3.back,
            Vector3.forward, Vector3.forward, Vector3.forward, Vector3.forward,
            Vector3.left, Vector3.left, Vector3.left, Vector3.left,
            Vector3.right, Vector3.right, Vector3.right, Vector3.right,
            Vector3.up, Vector3.up, Vector3.up, Vector3.up,
            Vector3.down, Vector3.down, Vector3.down, Vector3.down
        };

        private void Awake()
        {
            EnsurePool();
        }

        private void OnDestroy()
        {
            for (int i = 0; i < _boxPool.Count; i++)
            {
                if (_boxPool[i].mesh != null)
                {
                    Destroy(_boxPool[i].mesh);
                }
            }
            _boxPool.Clear();
        }

        public void EnsurePool()
        {
            if (_container == null)
            {
                Transform existing = transform.Find("BuildingsContainer");
                if (existing != null)
                {
                    _container = existing;
                }
                else
                {
                    var go = new GameObject("BuildingsContainer");
                    go.transform.SetParent(transform, false);
                    _container = go.transform;
                }
            }

            if (_detailsContainer == null && !Application.isBatchMode)
            {
                Transform existingDet = transform.Find("RooftopDetailsContainer");
                if (existingDet != null)
                {
                    _detailsContainer = existingDet;
                }
                else
                {
                    var go = new GameObject("RooftopDetailsContainer");
                    go.transform.SetParent(transform, false);
                    _detailsContainer = go.transform;
                }
            }

            _obstacleLayer = LayerMask.NameToLayer(obstacleLayerName);

            while (_boxPool.Count < maxBoxPool)
            {
                int idx = _boxPool.Count;
                GameObject box = new GameObject($"CityBlock_{idx:D3}");
                box.transform.SetParent(_container, false);
                TrySetTag(box, buildingTag);
                if (_obstacleLayer >= 0) box.layer = _obstacleLayer;

                var col = box.AddComponent<BoxCollider>();
                col.center = Vector3.zero;
                col.size = Vector3.one;

                Mesh mesh = null;
                MeshRenderer rend = null;

                if (!Application.isBatchMode)
                {
                    var mf = box.AddComponent<MeshFilter>();
                    rend = box.AddComponent<MeshRenderer>();
                    mesh = CreateBuildingMeshTemplate();
                    mf.sharedMesh = mesh;
                    Material fMat = buildingMaterial != null ? buildingMaterial : null;
                    Material rMat = roofMaterial != null ? roofMaterial : fMat;
                    rend.sharedMaterials = new[] { fMat, rMat };
                }

                box.SetActive(false);
                _boxPool.Add(new PooledBox
                {
                    go = box,
                    mesh = mesh,
                    renderer = rend,
                    collider = col
                });
            }

            if (!Application.isBatchMode)
            {
                const int maxDetails = 360;
                while (_detailPool.Count < maxDetails)
                {
                    GameObject det = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    det.name = $"RoofDetail_{_detailPool.Count:D3}";
                    Destroy(det.GetComponent<Collider>());
                    det.transform.SetParent(_detailsContainer, false);
                    det.SetActive(false);
                    _detailPool.Add(det);
                }

                const int maxBeacons = 48;
                while (_beaconPool.Count < maxBeacons)
                {
                    GameObject b = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                    b.name = $"AviationBeacon_{_beaconPool.Count:D2}";
                    Destroy(b.GetComponent<Collider>());
                    b.transform.SetParent(_detailsContainer, false);
                    if (aviationBeaconMaterial != null)
                    {
                        b.GetComponent<Renderer>().sharedMaterial = aviationBeaconMaterial;
                    }
                    b.SetActive(false);
                    _beaconPool.Add(b);
                }
            }
        }

        public void Generate(
            int requestedBuildings,
            int requestedBridgesAndTunnels,
            Vector3 arenaSize,
            IReadOnlyList<Vector3> targetZoneWorldPositions)
        {
            EnsurePool();
            _activeCollisionBounds.Clear();
            _occupiedFootprints.Clear();
            _placedTowers.Clear();
            _usedBoxes = 0;
            _usedDetails = 0;
            _usedBeacons = 0;
            ActiveBuildingCount = 0;
            ActiveStructureCount = 0;

            for (int i = 0; i < _boxPool.Count; i++)
            {
                _boxPool[i].go.SetActive(false);
            }
            for (int i = 0; i < _detailPool.Count; i++)
            {
                _detailPool[i].SetActive(false);
            }
            for (int i = 0; i < _beaconPool.Count; i++)
            {
                _beaconPool[i].SetActive(false);
            }

            if (requestedBuildings <= 0 && requestedBridgesAndTunnels <= 0)
            {
                Physics.SyncTransforms();
                return;
            }

            // 1. Place fly-through urban arches / underpasses straddling the 16m avenues.
            int desiredTunnels = Mathf.Max(0, requestedBridgesAndTunnels / 2);
            int desiredBridges = Mathf.Max(0, requestedBridgesAndTunnels - desiredTunnels);

            int placedTunnels = PlaceAvenueArches(desiredTunnels, arenaSize, targetZoneWorldPositions);

            // 2. Place skyscrapers, stepped towers, and L-shaped corner buildings inside the 5x5 city blocks.
            int placedTowers = PlaceUrbanBlockTowers(requestedBuildings, arenaSize, targetZoneWorldPositions);

            // 3. Span elevated glass skybridges across avenues linking tall neighboring towers.
            int placedBridges = PlaceSkybridges(desiredBridges, arenaSize, targetZoneWorldPositions);

            ActiveBuildingCount = placedTowers;
            ActiveStructureCount = placedTunnels + placedBridges;
            Physics.SyncTransforms();
        }

        private Material PickTowerMaterial()
        {
            if (facadeMaterials != null && facadeMaterials.Length > 0)
            {
                Material m = facadeMaterials[Random.Range(0, facadeMaterials.Length)];
                if (m != null) return m;
            }
            return buildingMaterial;
        }

        private static float SnapToFloors(float rawHeight, float minHeight, float maxHeight)
        {
            float clamped = Mathf.Clamp(rawHeight, minHeight, maxHeight);
            int floors = Mathf.Max(2, Mathf.RoundToInt(clamped / FloorHeightMeters));
            float snapped = floors * FloorHeightMeters;
            if (snapped > maxHeight) snapped = Mathf.Max(FloorHeightMeters * 2f, (floors - 1) * FloorHeightMeters);
            return snapped;
        }

        private int PlaceAvenueArches(int desiredCount, Vector3 arenaSize, IReadOnlyList<Vector3> targets)
        {
            if (desiredCount <= 0) return 0;

            int grid = Mathf.Max(2, blocksPerAxis);
            float cellX = arenaSize.x / grid;
            float cellZ = arenaSize.z / grid;
            float halfX = arenaSize.x * 0.5f;
            float halfZ = arenaSize.z * 0.5f;
            int placed = 0;

            for (int attempt = 0; attempt < desiredCount * 30 && placed < desiredCount; attempt++)
            {
                if (_usedBoxes + 3 > _boxPool.Count) break;

                bool alignAlongX = Random.value > 0.5f;
                int streetIdx = Random.Range(1, grid);
                int blockAlong = Random.Range(0, grid);

                float lx, lz;
                if (alignAlongX)
                {
                    lz = -halfZ + streetIdx * cellZ;
                    lx = -halfX + (blockAlong + 0.5f) * cellX + Random.Range(-cellX * 0.14f, cellX * 0.14f);
                }
                else
                {
                    lx = -halfX + streetIdx * cellX;
                    lz = -halfZ + (blockAlong + 0.5f) * cellZ + Random.Range(-cellZ * 0.14f, cellZ * 0.14f);
                }

                float openingWidth = Mathf.Clamp(avenueWidth - 1.5f, 12.0f, 15.5f);
                float openingHeight = SnapToFloors(Random.Range(10.5f, 17.5f), 10.5f, 17.5f);
                float pillarThick = Random.Range(3.4f, 4.8f);
                float tunnelDepth = Random.Range(14.0f, 22.0f);
                float roofThick = FloorHeightMeters * Random.Range(1, 3); // 1 or 2 real stories above road

                float totalSpan = openingWidth + pillarThick * 2f;
                float totalHeight = Mathf.Min(openingHeight + roofThick, arenaSize.y - 12.0f);
                float sx = alignAlongX ? tunnelDepth : totalSpan;
                float sz = alignAlongX ? totalSpan : tunnelDepth;

                Vector3 baseCenter = transform.position + new Vector3(lx, 0f, lz);
                Bounds footprint = new Bounds(baseCenter + new Vector3(0f, totalHeight * 0.5f, 0f), new Vector3(sx, totalHeight, sz));

                if (!IsFootprintValid(footprint, targets)) continue;

                float offset = (openingWidth + pillarThick) * 0.5f;
                Material pillarMat = PickTowerMaterial();
                Material archMat = bridgeMaterial != null ? bridgeMaterial : pillarMat;

                if (alignAlongX)
                {
                    SpawnBox(baseCenter + new Vector3(0f, openingHeight * 0.5f, -offset), new Vector3(tunnelDepth, openingHeight, pillarThick), pillarMat);
                    SpawnBox(baseCenter + new Vector3(0f, openingHeight * 0.5f, offset), new Vector3(tunnelDepth, openingHeight, pillarThick), pillarMat);
                    SpawnBox(baseCenter + new Vector3(0f, openingHeight + roofThick * 0.5f, 0f), new Vector3(tunnelDepth, roofThick, totalSpan), archMat);
                }
                else
                {
                    SpawnBox(baseCenter + new Vector3(-offset, openingHeight * 0.5f, 0f), new Vector3(pillarThick, openingHeight, tunnelDepth), pillarMat);
                    SpawnBox(baseCenter + new Vector3(offset, openingHeight * 0.5f, 0f), new Vector3(pillarThick, openingHeight, tunnelDepth), pillarMat);
                    SpawnBox(baseCenter + new Vector3(0f, openingHeight + roofThick * 0.5f, 0f), new Vector3(totalSpan, roofThick, tunnelDepth), archMat);
                }

                AddRooftopDetailing(baseCenter + new Vector3(0f, openingHeight + roofThick, 0f), sx, sz, openingHeight + roofThick, includeSpire: false);
                _occupiedFootprints.Add(footprint);
                placed++;
            }

            return placed;
        }

        private int PlaceUrbanBlockTowers(int desiredCount, Vector3 arenaSize, IReadOnlyList<Vector3> targets)
        {
            if (desiredCount <= 0) return 0;

            int grid = Mathf.Max(2, blocksPerAxis);
            float cellX = arenaSize.x / grid;
            float cellZ = arenaSize.z / grid;
            float halfX = arenaSize.x * 0.5f;
            float halfZ = arenaSize.z * 0.5f;
            float roadMargin = avenueWidth * 0.5f + 2.4f; // Keeps 16m avenues + 2.4m sidewalks clear
            float maxHeight = Mathf.Min(heightRange.y, arenaSize.y - 11.0f);
            int placed = 0;

            for (int attempt = 0; attempt < desiredCount * 32 && placed < desiredCount; attempt++)
            {
                if (_usedBoxes >= _boxPool.Count) break;

                int bx = Random.Range(0, grid);
                int bz = Random.Range(0, grid);

                float blockMinX = -halfX + bx * cellX + roadMargin;
                float blockMaxX = -halfX + (bx + 1) * cellX - roadMargin;
                float blockMinZ = -halfZ + bz * cellZ + roadMargin;
                float blockMaxZ = -halfZ + (bz + 1) * cellZ - roadMargin;

                float availX = blockMaxX - blockMinX;
                float availZ = blockMaxZ - blockMinZ;
                if (availX < footprintWidthRange.x || availZ < footprintWidthRange.x) continue;

                float sx = Random.Range(footprintWidthRange.x, Mathf.Min(footprintWidthRange.y, availX));
                float sz = Random.Range(footprintWidthRange.x, Mathf.Min(footprintWidthRange.y, availZ));

                // Taller financial downtown core near center, varied mid-rises toward outer blocks
                float distToCenterNorm = new Vector2((bx + 0.5f) / grid - 0.5f, (bz + 0.5f) / grid - 0.5f).magnitude * 2f;
                float heightBias = Mathf.Lerp(1.0f, 0.62f, Mathf.Clamp01(distToCenterNorm));
                float totalH = SnapToFloors(
                    Random.Range(heightRange.x, Mathf.Max(heightRange.x + FloorHeightMeters, maxHeight * heightBias)),
                    heightRange.x,
                    maxHeight);

                float lx = Random.Range(blockMinX + sx * 0.5f, blockMaxX - sx * 0.5f);
                float lz = Random.Range(blockMinZ + sz * 0.5f, blockMaxZ - sz * 0.5f);

                Vector3 baseCenter = transform.position + new Vector3(lx, 0f, lz);
                Bounds footprint = new Bounds(baseCenter + new Vector3(0f, totalH * 0.5f, 0f), new Vector3(sx, totalH, sz));

                if (!IsFootprintValid(footprint, targets)) continue;

                Material towerMat = PickTowerMaterial();
                float styleRoll = Random.value;

                if (totalH >= 49.0f && _usedBoxes + 3 <= _boxPool.Count && styleRoll < 0.48f)
                {
                    // 3-tier stepped skyscraper: wide podium + main shaft + recessed upper crown
                    float podiumH = SnapToFloors(totalH * Random.Range(0.24f, 0.34f), FloorHeightMeters * 3f, totalH * 0.42f);
                    float shaftH = SnapToFloors((totalH - podiumH) * Random.Range(0.62f, 0.76f), FloorHeightMeters * 4f, totalH - podiumH - FloorHeightMeters * 2f);
                    float crownH = Mathf.Max(FloorHeightMeters * 2f, totalH - podiumH - shaftH);

                    float shaftScale = Random.Range(0.68f, 0.80f);
                    float crownScale = shaftScale * Random.Range(0.66f, 0.78f);

                    SpawnBox(baseCenter + new Vector3(0f, podiumH * 0.5f, 0f), new Vector3(sx, podiumH, sz), towerMat);
                    SpawnBox(baseCenter + new Vector3(0f, podiumH + shaftH * 0.5f, 0f), new Vector3(sx * shaftScale, shaftH, sz * shaftScale), towerMat);
                    SpawnBox(baseCenter + new Vector3(0f, podiumH + shaftH + crownH * 0.5f, 0f), new Vector3(sx * crownScale, crownH, sz * crownScale), towerMat);

                    AddRooftopDetailing(baseCenter + new Vector3(0f, podiumH, 0f), sx, sz, podiumH, includeSpire: false, parapetOnly: true);
                    AddRooftopDetailing(baseCenter + new Vector3(0f, podiumH + shaftH + crownH, 0f), sx * crownScale, sz * crownScale, totalH, includeSpire: true);
                }
                else if (totalH >= 31.5f && _usedBoxes + 2 <= _boxPool.Count && styleRoll < 0.78f)
                {
                    // 2-tier stepped tower: podium + shaft
                    float podiumH = SnapToFloors(totalH * Random.Range(0.36f, 0.52f), FloorHeightMeters * 3f, totalH - FloorHeightMeters * 3f);
                    float shaftH = Mathf.Max(FloorHeightMeters * 3f, totalH - podiumH);
                    float shaftScale = Random.Range(0.60f, 0.76f);

                    SpawnBox(baseCenter + new Vector3(0f, podiumH * 0.5f, 0f), new Vector3(sx, podiumH, sz), towerMat);
                    SpawnBox(baseCenter + new Vector3(0f, podiumH + shaftH * 0.5f, 0f), new Vector3(sx * shaftScale, shaftH, sz * shaftScale), towerMat);

                    AddRooftopDetailing(baseCenter + new Vector3(0f, podiumH, 0f), sx, sz, podiumH, includeSpire: false, parapetOnly: true);
                    AddRooftopDetailing(baseCenter + new Vector3(0f, podiumH + shaftH, 0f), sx * shaftScale, sz * shaftScale, totalH, includeSpire: totalH >= 46f);
                }
                else if (sx >= 15.0f && sz >= 15.0f && _usedBoxes + 2 <= _boxPool.Count && styleRoll < 0.92f)
                {
                    // L-shaped architectural urban corner block (2 clean BoxColliders forming a courtyard!)
                    float wingThickX = sx * Random.Range(0.42f, 0.52f);
                    float wingThickZ = sz * Random.Range(0.42f, 0.52f);
                    float sideX = Random.value > 0.5f ? 1f : -1f;
                    float sideZ = Random.value > 0.5f ? 1f : -1f;
                    float wing2H = SnapToFloors(totalH * Random.Range(0.70f, 1.0f), heightRange.x, totalH);

                    Vector3 wing1Pos = baseCenter + new Vector3(sideX * (sx - wingThickX) * 0.5f, totalH * 0.5f, 0f);
                    Vector3 wing1Scale = new Vector3(wingThickX, totalH, sz);
                    float wing2LenX = sx - wingThickX;
                    Vector3 wing2Pos = baseCenter + new Vector3(-sideX * (wingThickX * 0.5f), wing2H * 0.5f, sideZ * (sz - wingThickZ) * 0.5f);
                    Vector3 wing2Scale = new Vector3(wing2LenX, wing2H, wingThickZ);

                    SpawnBox(wing1Pos, wing1Scale, towerMat);
                    SpawnBox(wing2Pos, wing2Scale, towerMat);

                    AddRooftopDetailing(new Vector3(wing1Pos.x, baseCenter.y + totalH, wing1Pos.z), wing1Scale.x, wing1Scale.z, totalH, includeSpire: totalH >= 46f);
                    AddRooftopDetailing(new Vector3(wing2Pos.x, baseCenter.y + wing2H, wing2Pos.z), wing2Scale.x, wing2Scale.z, wing2H, includeSpire: false, parapetOnly: true);
                }
                else
                {
                    // Clean monolithic mid-rise / office slab
                    SpawnBox(baseCenter + new Vector3(0f, totalH * 0.5f, 0f), new Vector3(sx, totalH, sz), towerMat);
                    AddRooftopDetailing(baseCenter + new Vector3(0f, totalH, 0f), sx, sz, totalH, includeSpire: totalH >= 46f);
                }

                _occupiedFootprints.Add(footprint);
                _placedTowers.Add(new TowerAnchor
                {
                    baseCenter = baseCenter,
                    widthX = sx,
                    widthZ = sz,
                    height = totalH,
                    blockX = bx,
                    blockZ = bz
                });
                placed++;
            }

            return placed;
        }

        private int PlaceSkybridges(int desiredCount, Vector3 arenaSize, IReadOnlyList<Vector3> targets)
        {
            if (desiredCount <= 0 || _placedTowers.Count < 2) return 0;

            int placed = 0;
            Material mat = bridgeMaterial != null ? bridgeMaterial : buildingMaterial;

            for (int i = 0; i < _placedTowers.Count && placed < desiredCount; i++)
            {
                if (_usedBoxes >= _boxPool.Count) break;
                TowerAnchor a = _placedTowers[i];
                if (a.height < 28.0f) continue;

                int bestJ = -1;
                float bestScore = float.MaxValue;

                for (int j = i + 1; j < _placedTowers.Count; j++)
                {
                    TowerAnchor b = _placedTowers[j];
                    if (b.height < 28.0f) continue;
                    float dist = Vector3.Distance(a.baseCenter, b.baseCenter);
                    if (dist < 24.0f || dist > 64.0f) continue;

                    bool acrossAvenue = (Mathf.Abs(a.blockX - b.blockX) + Mathf.Abs(a.blockZ - b.blockZ)) == 1;
                    float score = dist * (acrossAvenue ? 0.62f : 1.0f);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestJ = j;
                    }
                }

                if (bestJ < 0) continue;

                TowerAnchor bBest = _placedTowers[bestJ];
                float rawBridgeY = Mathf.Min(a.height, bBest.height) * Random.Range(0.50f, 0.72f);
                float bridgeY = SnapToFloors(rawBridgeY, 17.5f, arenaSize.y - 14.0f);

                Vector3 pA = new Vector3(a.baseCenter.x, a.baseCenter.y + bridgeY, a.baseCenter.z);
                Vector3 pB = new Vector3(bBest.baseCenter.x, bBest.baseCenter.y + bridgeY, bBest.baseCenter.z);
                Vector3 mid = (pA + pB) * 0.5f;

                bool nearTarget = false;
                if (targets != null)
                {
                    for (int t = 0; t < targets.Count; t++)
                    {
                        if (Vector3.Distance(mid, targets[t]) < targetZoneClearance)
                        {
                            nearTarget = true;
                            break;
                        }
                    }
                }
                if (nearTarget) continue;

                Vector3 delta = pB - pA;
                float length = delta.magnitude;
                Quaternion rot = Quaternion.LookRotation(delta.normalized, Vector3.up);
                Vector3 scale = new Vector3(4.8f, FloorHeightMeters, length);

                SpawnOrientedBox(mid, rot, scale, mat);
                placed++;
            }

            return placed;
        }

        private void AddRooftopDetailing(
            Vector3 roofCenterWorld,
            float sx,
            float sz,
            float totalHeight,
            bool includeSpire,
            bool parapetOnly = false)
        {
            if (Application.isBatchMode) return;

            Material rimMat = parapetMaterial != null ? parapetMaterial : (roofMaterial != null ? roofMaterial : buildingMaterial);
            Material metalMat = rooftopMetalMaterial != null ? rooftopMetalMaterial : rimMat;

            // 1. Crisp architectural parapet rim framing the rooftop edge (4 thin bars)
            if (sx >= 6f && sz >= 6f && _usedDetails + 4 <= _detailPool.Count)
            {
                float rimH = 0.85f;
                float rimT = 0.52f;
                float ry = roofCenterWorld.y + rimH * 0.5f;

                SpawnVisualDetail(new Vector3(roofCenterWorld.x, ry, roofCenterWorld.z + (sz - rimT) * 0.5f), new Vector3(sx, rimH, rimT), rimMat);
                SpawnVisualDetail(new Vector3(roofCenterWorld.x, ry, roofCenterWorld.z - (sz - rimT) * 0.5f), new Vector3(sx, rimH, rimT), rimMat);
                SpawnVisualDetail(new Vector3(roofCenterWorld.x + (sx - rimT) * 0.5f, ry, roofCenterWorld.z), new Vector3(rimT, rimH, Mathf.Max(0.5f, sz - rimT * 2f)), rimMat);
                SpawnVisualDetail(new Vector3(roofCenterWorld.x - (sx - rimT) * 0.5f, ry, roofCenterWorld.z), new Vector3(rimT, rimH, Mathf.Max(0.5f, sz - rimT * 2f)), rimMat);
            }

            if (parapetOnly) return;

            // 2. Mechanical elevator penthouse + HVAC chiller boxes on roofs large enough
            if (sx >= 9f && sz >= 9f && _usedDetails + 2 <= _detailPool.Count)
            {
                float coreW = Mathf.Clamp(sx * Random.Range(0.28f, 0.40f), 3.0f, 7.5f);
                float coreD = Mathf.Clamp(sz * Random.Range(0.28f, 0.40f), 3.0f, 7.5f);
                float coreH = Random.Range(2.6f, 3.8f);
                float offX = Random.Range(-(sx - coreW) * 0.22f, (sx - coreW) * 0.22f);
                float offZ = Random.Range(-(sz - coreD) * 0.22f, (sz - coreD) * 0.22f);

                SpawnVisualDetail(
                    new Vector3(roofCenterWorld.x + offX, roofCenterWorld.y + coreH * 0.5f, roofCenterWorld.z + offZ),
                    new Vector3(coreW, coreH, coreD),
                    rimMat);

                // HVAC unit beside penthouse
                float hvacW = Random.Range(1.8f, 2.8f);
                float hvacD = Random.Range(1.6f, 2.6f);
                float hvacH = Random.Range(1.2f, 1.8f);
                SpawnVisualDetail(
                    new Vector3(roofCenterWorld.x - offX * 0.8f, roofCenterWorld.y + hvacH * 0.5f, roofCenterWorld.z - offZ * 0.8f),
                    new Vector3(hvacW, hvacH, hvacD),
                    metalMat);
            }

            // 3. Communications spire + glowing red aviation obstruction beacon on skyscrapers >= 46m
            if (includeSpire && totalHeight >= 46f && _usedDetails + 1 <= _detailPool.Count && _usedBeacons + 1 <= _beaconPool.Count)
            {
                float spireH = Random.Range(6.0f, 10.5f);
                Vector3 spireBase = roofCenterWorld + new Vector3(Random.Range(-sx * 0.12f, sx * 0.12f), 0f, Random.Range(-sz * 0.12f, sz * 0.12f));
                SpawnVisualDetail(
                    spireBase + new Vector3(0f, spireH * 0.5f, 0f),
                    new Vector3(0.28f, spireH, 0.28f),
                    metalMat);

                GameObject beacon = _beaconPool[_usedBeacons++];
                beacon.transform.position = spireBase + new Vector3(0f, spireH + 0.25f, 0f);
                beacon.transform.localScale = Vector3.one * 0.55f;
                if (aviationBeaconMaterial != null)
                {
                    beacon.GetComponent<Renderer>().sharedMaterial = aviationBeaconMaterial;
                }
                beacon.SetActive(true);
            }
        }

        private void SpawnVisualDetail(Vector3 worldCenter, Vector3 scale, Material mat)
        {
            if (_usedDetails >= _detailPool.Count) return;
            GameObject det = _detailPool[_usedDetails++];
            det.transform.SetPositionAndRotation(worldCenter, Quaternion.identity);
            det.transform.localScale = scale;
            if (mat != null)
            {
                var r = det.GetComponent<Renderer>();
                if (r != null) r.sharedMaterial = mat;
            }
            det.SetActive(true);
        }

        private bool IsFootprintValid(Bounds candidate, IReadOnlyList<Vector3> targets)
        {
            if (targets != null)
            {
                Vector2 flatCand = new Vector2(candidate.center.x, candidate.center.z);
                float candRadius = Mathf.Sqrt(candidate.size.x * candidate.size.x + candidate.size.z * candidate.size.z) * 0.5f;
                for (int t = 0; t < targets.Count; t++)
                {
                    Vector2 flatTarget = new Vector2(targets[t].x, targets[t].z);
                    if (Vector2.Distance(flatCand, flatTarget) < targetZoneClearance + candRadius)
                    {
                        return false;
                    }
                }
            }

            Bounds padded = candidate;
            padded.Expand(new Vector3(minGapBetweenStructures * 2f, 0f, minGapBetweenStructures * 2f));
            for (int i = 0; i < _occupiedFootprints.Count; i++)
            {
                if (padded.Intersects(_occupiedFootprints[i])) return false;
            }
            return true;
        }

        private void SpawnBox(Vector3 worldCenter, Vector3 scale, Material mat)
        {
            PooledBox pb = _boxPool[_usedBoxes++];
            pb.go.transform.SetPositionAndRotation(worldCenter, Quaternion.identity);
            pb.go.transform.localScale = Vector3.one;
            pb.collider.size = scale;

            if (!Application.isBatchMode)
            {
                UpdateBuildingMesh(pb.mesh, scale);
                ApplyBuildingMaterials(pb.renderer, mat);
            }

            pb.go.SetActive(true);
            _activeCollisionBounds.Add(new Bounds(worldCenter, scale));
        }

        private void SpawnOrientedBox(Vector3 worldCenter, Quaternion rot, Vector3 scale, Material mat)
        {
            PooledBox pb = _boxPool[_usedBoxes++];
            pb.go.transform.SetPositionAndRotation(worldCenter, rot);
            pb.go.transform.localScale = Vector3.one;
            pb.collider.size = scale;

            if (!Application.isBatchMode)
            {
                UpdateBuildingMesh(pb.mesh, scale);
                ApplyBuildingMaterials(pb.renderer, mat);
            }

            pb.go.SetActive(true);

            Vector3 right = rot * Vector3.right * (scale.x * 0.5f);
            Vector3 up = rot * Vector3.up * (scale.y * 0.5f);
            Vector3 fwd = rot * Vector3.forward * (scale.z * 0.5f);
            Vector3 extents = new Vector3(
                Mathf.Abs(right.x) + Mathf.Abs(up.x) + Mathf.Abs(fwd.x),
                Mathf.Abs(right.y) + Mathf.Abs(up.y) + Mathf.Abs(fwd.y),
                Mathf.Abs(right.z) + Mathf.Abs(up.z) + Mathf.Abs(fwd.z)
            );
            _activeCollisionBounds.Add(new Bounds(worldCenter, extents * 2f));
        }

        private void ApplyBuildingMaterials(MeshRenderer renderer, Material facadeMat)
        {
            if (renderer == null) return;
            Material fMat = facadeMat != null ? facadeMat : buildingMaterial;
            Material rMat = roofMaterial != null ? roofMaterial : fMat;
            _submeshMatsScratch[0] = fMat;
            _submeshMatsScratch[1] = rMat;
            renderer.sharedMaterials = _submeshMatsScratch;
        }

        private Mesh CreateBuildingMeshTemplate()
        {
            var mesh = new Mesh { name = "ProceduralBuildingBox" };
            mesh.MarkDynamic();
            FillBoxGeometry(Vector3.one, _vertsScratch, _uvsScratch);
            mesh.vertices = _vertsScratch;
            mesh.normals = BoxNormals;
            mesh.uv = _uvsScratch;
            mesh.subMeshCount = 2;
            mesh.SetTriangles(SideTriangles, 0);
            mesh.SetTriangles(CapTriangles, 1);
            mesh.RecalculateTangents();
            mesh.RecalculateBounds();
            return mesh;
        }

        private void UpdateBuildingMesh(Mesh mesh, Vector3 size)
        {
            if (mesh == null) return;
            FillBoxGeometry(size, _vertsScratch, _uvsScratch);
            mesh.vertices = _vertsScratch;
            mesh.uv = _uvsScratch;
            mesh.RecalculateBounds();
        }

        /// <summary>
        /// Builds a 24-vertex box mesh with exact world-meter UVs:
        /// - Submesh 0 (4 side walls): u = wallWidth / 18m (6 bays), v = wallHeight / 14m (4 floors @ 3.5m)
        /// - Submesh 1 (top roof + bottom): u = width / 12m, v = depth / 12m
        /// </summary>
        public static void FillBoxGeometry(Vector3 size, Vector3[] verts, Vector2[] uvs)
        {
            float hx = size.x * 0.5f;
            float hy = size.y * 0.5f;
            float hz = size.z * 0.5f;

            float uX = size.x / FacadeTileWidthMeters;
            float uZ = size.z / FacadeTileWidthMeters;
            float vH = size.y / FacadeTileHeightMeters;
            float rX = size.x / RoofTileMeters;
            float rZ = size.z / RoofTileMeters;

            // Front (-Z)
            verts[0] = new Vector3(-hx, -hy, -hz); uvs[0] = new Vector2(0f, 0f);
            verts[1] = new Vector3(-hx, +hy, -hz); uvs[1] = new Vector2(0f, vH);
            verts[2] = new Vector3(+hx, +hy, -hz); uvs[2] = new Vector2(uX, vH);
            verts[3] = new Vector3(+hx, -hy, -hz); uvs[3] = new Vector2(uX, 0f);

            // Back (+Z)
            verts[4] = new Vector3(+hx, -hy, +hz); uvs[4] = new Vector2(0f, 0f);
            verts[5] = new Vector3(+hx, +hy, +hz); uvs[5] = new Vector2(0f, vH);
            verts[6] = new Vector3(-hx, +hy, +hz); uvs[6] = new Vector2(uX, vH);
            verts[7] = new Vector3(-hx, -hy, +hz); uvs[7] = new Vector2(uX, 0f);

            // Left (-X)
            verts[8] = new Vector3(-hx, -hy, +hz); uvs[8] = new Vector2(0f, 0f);
            verts[9] = new Vector3(-hx, +hy, +hz); uvs[9] = new Vector2(0f, vH);
            verts[10] = new Vector3(-hx, +hy, -hz); uvs[10] = new Vector2(uZ, vH);
            verts[11] = new Vector3(-hx, -hy, -hz); uvs[11] = new Vector2(uZ, 0f);

            // Right (+X)
            verts[12] = new Vector3(+hx, -hy, -hz); uvs[12] = new Vector2(0f, 0f);
            verts[13] = new Vector3(+hx, +hy, -hz); uvs[13] = new Vector2(0f, vH);
            verts[14] = new Vector3(+hx, +hy, +hz); uvs[14] = new Vector2(uZ, vH);
            verts[15] = new Vector3(+hx, -hy, +hz); uvs[15] = new Vector2(uZ, 0f);

            // Top roof (+Y)
            verts[16] = new Vector3(-hx, +hy, -hz); uvs[16] = new Vector2(0f, 0f);
            verts[17] = new Vector3(-hx, +hy, +hz); uvs[17] = new Vector2(0f, rZ);
            verts[18] = new Vector3(+hx, +hy, +hz); uvs[18] = new Vector2(rX, rZ);
            verts[19] = new Vector3(+hx, +hy, -hz); uvs[19] = new Vector2(rX, 0f);

            // Bottom (-Y)
            verts[20] = new Vector3(-hx, -hy, +hz); uvs[20] = new Vector2(0f, 0f);
            verts[21] = new Vector3(-hx, -hy, -hz); uvs[21] = new Vector2(0f, rZ);
            verts[22] = new Vector3(+hx, -hy, -hz); uvs[22] = new Vector2(rX, rZ);
            verts[23] = new Vector3(+hx, -hy, +hz); uvs[23] = new Vector2(rX, 0f);
        }

        public static Mesh BuildStaticBuildingMesh(Vector3 size)
        {
            var mesh = new Mesh { name = $"StaticBuilding_{size.x:0}x{size.y:0}x{size.z:0}" };
            var verts = new Vector3[24];
            var uvs = new Vector2[24];
            FillBoxGeometry(size, verts, uvs);
            mesh.vertices = verts;
            mesh.normals = BoxNormals;
            mesh.uv = uvs;
            mesh.subMeshCount = 2;
            mesh.SetTriangles(SideTriangles, 0);
            mesh.SetTriangles(CapTriangles, 1);
            mesh.RecalculateTangents();
            mesh.RecalculateBounds();
            return mesh;
        }

        public bool IsPositionClear(Vector3 worldPos, float clearanceRadius)
        {
            for (int i = 0; i < _activeCollisionBounds.Count; i++)
            {
                Bounds expanded = _activeCollisionBounds[i];
                expanded.Expand(clearanceRadius * 2f);
                if (expanded.Contains(worldPos))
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
