using UnityEngine;

namespace RLSwarm.Arena
{
    /// <summary>
    /// Attached to each pre-baked real OpenStreetMap district prefab.
    /// Stores exact analytical building polygons, elevated viaduct spans, urban obstacles
    /// (trees, poles, rooftop antennas, overhead cables), verified plaza helipad spots,
    /// and real OSM drivable traffic lanes for UrbanTrafficManager.
    /// </summary>
    public class OsmDistrictInstance : MonoBehaviour
    {
        public string districtId;
        public string displayName;
        public int difficulty = 2;
        public bool isHoldoutEval;
        public int innerBuildingCount;
        public int elevatedStructureCount;
        public int treeCount;
        public int streetPropCount;
        public int antennaCount;
        public int cableSpanCount;

        public Vector2[] helipadCandidatesLocal;
        public OsmFootprintColliderData[] buildingFootprints;
        public OsmViaductSpanData[] viaductSpans;
        public OsmObstacleCylinderData[] urbanObstacleCylinders;
        public OsmCableSpanData[] overheadCableSpans;
        public OsmTrafficLaneData[] trafficLanes;

        [Header("Real Bare-Earth DEM Terrain Grid")]
        public int elevationGridSize;
        public float elevationSpanMeters = 760f;
        public float maxElevation;
        public float[] elevationGrid;

        [Tooltip("Optional child holding visual-only props (outer skyline, beacons, decorative lenses). Auto-disabled in headless batchMode.")]
        public GameObject visualPropsRoot;

        public bool HasTerrainElevation =>
            elevationGrid != null &&
            elevationGridSize >= 2 &&
            elevationGrid.Length >= elevationGridSize * elevationGridSize;

        private void Awake()
        {
            if (Application.isBatchMode && visualPropsRoot != null)
            {
                visualPropsRoot.SetActive(false);
            }
        }

        public float SampleGroundHeightLocal(float lx, float lz)
        {
            if (!HasTerrainElevation) return 0f;
            int n = elevationGridSize;
            float span = elevationSpanMeters > 1f ? elevationSpanMeters : 760f;
            float half = span * 0.5f;
            float u = Mathf.Clamp01((lx + half) / span) * (n - 1);
            float v = Mathf.Clamp01((lz + half) / span) * (n - 1);
            int ix0 = Mathf.FloorToInt(u);
            int iz0 = Mathf.FloorToInt(v);
            int ix1 = Mathf.Min(n - 1, ix0 + 1);
            int iz1 = Mathf.Min(n - 1, iz0 + 1);
            float fx = u - ix0;
            float fz = v - iz0;

            float h00 = elevationGrid[iz0 * n + ix0];
            float h10 = elevationGrid[iz0 * n + ix1];
            float h01 = elevationGrid[iz1 * n + ix0];
            float h11 = elevationGrid[iz1 * n + ix1];

            float h0 = h00 + (h10 - h00) * fx;
            float h1 = h01 + (h11 - h01) * fx;
            return h0 + (h1 - h0) * fz;
        }

        public Vector3 SampleGroundNormalLocal(float lx, float lz)
        {
            if (!HasTerrainElevation) return Vector3.up;
            float step = Mathf.Max(2.0f, elevationSpanMeters / Mathf.Max(2, elevationGridSize - 1) * 0.5f);
            float hL = SampleGroundHeightLocal(lx - step, lz);
            float hR = SampleGroundHeightLocal(lx + step, lz);
            float hD = SampleGroundHeightLocal(lx, lz - step);
            float hU = SampleGroundHeightLocal(lx, lz + step);
            return new Vector3(-(hR - hL) / (2f * step), 1f, -(hU - hD) / (2f * step)).normalized;
        }

        public float SampleGroundHeightWorld(Vector3 worldPos)
        {
            if (!HasTerrainElevation) return transform.position.y;
            Vector3 local = transform.InverseTransformPoint(worldPos);
            return transform.position.y + SampleGroundHeightLocal(local.x, local.z);
        }

        public Vector3 SampleGroundNormalWorld(Vector3 worldPos)
        {
            if (!HasTerrainElevation) return Vector3.up;
            Vector3 local = transform.InverseTransformPoint(worldPos);
            Vector3 localNorm = SampleGroundNormalLocal(local.x, local.z);
            return transform.TransformDirection(localNorm).normalized;
        }

        public Vector3 LocalPointToWorld(Vector2 localXZ, float worldY)
        {
            Vector3 w = transform.TransformPoint(new Vector3(localXZ.x, 0f, localXZ.y));
            w.y = worldY;
            return w;
        }

        /// <summary>
        /// Checks 3D spawn clearance at worldPos against DEM terrain, all buildings, viaducts,
        /// trees/poles/antennas, and overhead cables.
        /// </summary>
        public bool IsPositionClear(Vector3 worldPos, float clearanceRadius)
        {
            Vector3 local = transform.InverseTransformPoint(worldPos);
            float lx = local.x;
            float ly = local.y;
            float lz = local.z;

            float terrainY = SampleGroundHeightLocal(lx, lz);
            if (ly < terrainY + clearanceRadius) return false;

            if (buildingFootprints != null)
            {
                for (int i = 0; i < buildingFootprints.Length; i++)
                {
                    OsmFootprintColliderData fp = buildingFootprints[i];
                    if (ly > fp.height + clearanceRadius) continue;
                    if (lx < fp.minX - clearanceRadius || lx > fp.maxX + clearanceRadius) continue;
                    if (lz < fp.minZ - clearanceRadius || lz > fp.maxZ + clearanceRadius) continue;

                    if (OsmPolygonUtils.IsPointInsideOrNearBuilding(lx, lz, fp.polygon, fp.holes, clearanceRadius))
                    {
                        return false;
                    }
                }
            }

            if (viaductSpans != null)
            {
                for (int i = 0; i < viaductSpans.Length; i++)
                {
                    OsmViaductSpanData span = viaductSpans[i];
                    if (ly > span.elevation + 1.6f + clearanceRadius) continue;

                    float dist = OsmPolygonUtils.DistancePointToSegment2D(lx, lz, span.a.x, span.a.y, span.b.x, span.b.y);
                    if (ly >= span.elevation - 1.8f - clearanceRadius)
                    {
                        if (dist < span.halfWidth + clearanceRadius) return false;
                    }
                    else
                    {
                        if (dist < 1.8f + clearanceRadius) return false;
                    }
                }
            }

            if (urbanObstacleCylinders != null)
            {
                for (int i = 0; i < urbanObstacleCylinders.Length; i++)
                {
                    OsmObstacleCylinderData c = urbanObstacleCylinders[i];
                    if (ly < c.baseY - clearanceRadius || ly > c.topY + clearanceRadius) continue;
                    float dx = lx - c.x;
                    float dz = lz - c.z;
                    float r = c.radius + clearanceRadius;
                    if (dx * dx + dz * dz < r * r) return false;
                }
            }

            if (overheadCableSpans != null)
            {
                float cableMargin = clearanceRadius + 1.0f;
                for (int i = 0; i < overheadCableSpans.Length; i++)
                {
                    OsmCableSpanData c = overheadCableSpans[i];
                    float minY = Mathf.Min(c.a.y, c.b.y) - c.sag - cableMargin;
                    float maxY = Mathf.Max(c.a.y, c.b.y) + cableMargin;
                    if (ly < minY || ly > maxY) continue;
                    float dist2D = OsmPolygonUtils.DistancePointToSegment2D(lx, lz, c.a.x, c.a.z, c.b.x, c.b.z);
                    if (dist2D < cableMargin) return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Checks 2D ground-footprint clearance for grounded structures (Helipads, EW Jammer masts)
        /// against all buildings, viaducts, and grounded urban obstacles.
        /// </summary>
        public bool IsGroundFootprintClear(Vector3 worldPos, float clearanceRadius)
        {
            Vector3 local = transform.InverseTransformPoint(worldPos);
            float lx = local.x;
            float lz = local.z;

            if (buildingFootprints != null)
            {
                for (int i = 0; i < buildingFootprints.Length; i++)
                {
                    OsmFootprintColliderData fp = buildingFootprints[i];
                    if (lx < fp.minX - clearanceRadius || lx > fp.maxX + clearanceRadius) continue;
                    if (lz < fp.minZ - clearanceRadius || lz > fp.maxZ + clearanceRadius) continue;

                    if (OsmPolygonUtils.IsPointInsideOrNearBuilding(lx, lz, fp.polygon, fp.holes, clearanceRadius))
                    {
                        return false;
                    }
                }
            }

            if (viaductSpans != null)
            {
                for (int i = 0; i < viaductSpans.Length; i++)
                {
                    OsmViaductSpanData span = viaductSpans[i];
                    float dist = OsmPolygonUtils.DistancePointToSegment2D(lx, lz, span.a.x, span.a.y, span.b.x, span.b.y);
                    if (dist < span.halfWidth + clearanceRadius) return false;
                }
            }

            if (urbanObstacleCylinders != null)
            {
                float groundY = SampleGroundHeightLocal(lx, lz);
                for (int i = 0; i < urbanObstacleCylinders.Length; i++)
                {
                    OsmObstacleCylinderData c = urbanObstacleCylinders[i];
                    if (c.baseY > groundY + 2.5f) continue; // Ignore rooftop antennas while keeping grounded props on hills
                    float dx = lx - c.x;
                    float dz = lz - c.z;
                    float r = c.radius + clearanceRadius;
                    if (dx * dx + dz * dz < r * r) return false;
                }
            }

            return true;
        }
    }
}
