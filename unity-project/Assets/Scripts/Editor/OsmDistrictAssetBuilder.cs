#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using RLSwarm.Arena;

namespace RLSwarm.Editor
{
    /// <summary>
    /// Converts real OpenStreetMap JSON districts (Assets/Resources/OsmDistricts/*.json) into rich,
    /// high-realism digital-twin Unity prefabs (Assets/Prefabs/OsmDistricts/) + batched meshes:
    /// - 760m x 760m sub-meter aligned Esri World Imagery aerial orthophoto ground & exact 1:1 roofs
    /// - 6 distinct daytime architectural PBR facade styles with 3D parapets, ground plinths, penthouses & HVAC
    /// - Multi-tier organic 3D urban trees (OSM tree nodes + park groves + boulevard avenues) with real colliders
    /// - Cantilever 3-aspect traffic-light gantries at real OSM intersections + boulevard streetlights (collidable)
    /// - Rooftop 5G/cellular telecom lattice masts with sector-panel arrays & aviation beacons (collidable)
    /// - Railway catenary portals & cross-street sagged overhead cables (visual + LiDAR-detectable colliders)
    /// - Pre-baked real OSM drivable traffic lanes (inst.trafficLanes) for moving UrbanTrafficManager vehicles
    /// </summary>
    public static class OsmDistrictAssetBuilder
    {
        public const string ResourcesRelDir = "OsmDistricts";
        public const string OsmPrefabsDir = "Assets/Prefabs/OsmDistricts";
        public const string OsmMeshesDir = "Assets/Meshes/OsmDistricts";

        public struct OsmMaterialPalette
        {
            public Material[] facades; // 6 styles: Glass, Limestone, DarkSteel, Brick, WarmPlaster, LightPrecast
            public Material roofFallback;
            public Material roofTerracotta;
            public Material groundPavement;
            public Material parkGrass;
            public Material roadAsphalt;
            public Material roadCurb;
            public Material roadMarkings;
            public Material concreteStructure;
            public Material railBallast;
            public Material railSteel;
            public Material water;
            public Material darkMetal;
            public Material lightMetal;
            public Material antennaWhite;
            public Material cableMat;
            public Material treeBark;
            public Material treeFoliage;
            public Material streetLampGlow;
            public Material trafficRed;
            public Material trafficAmber;
            public Material trafficGreen;
            public Material aviationBeacon;
        }

        private class ResolvedBuilding
        {
            public OsmBuildingData raw;
            public Vector2[] poly;
            public List<Vector2[]> holes;
            public Vector2 center;
            public float minX, maxX, minZ, maxZ;
            public float area;
            public float baseY;
            public float height;
            public float ownHeight;
            public bool touchesPlayableArena;
            public bool skip;
            public int origIndex;
        }

        private struct BuildingAnchor
        {
            public Vector2 center;
            public Vector2[] poly;
            public List<Vector2[]> holes;
            public float roofY;
            public float ownHeight;
            public float area;
        }

        public static List<GameObject> BuildAllDistrictPrefabs(OsmMaterialPalette palette, int obstacleLayer)
        {
            Directory.CreateDirectory(OsmPrefabsDir);
            Directory.CreateDirectory(OsmMeshesDir);

            TextAsset manifestAsset = Resources.Load<TextAsset>($"{ResourcesRelDir}/manifest");
            if (manifestAsset == null)
            {
                Debug.LogWarning("[RL-Swarm] No OSM manifest found at Assets/Resources/OsmDistricts/manifest.json. Run ml/scripts/fetch_osm_districts.py first.");
                return new List<GameObject>();
            }

            OsmManifestJson manifest = JsonUtility.FromJson<OsmManifestJson>(manifestAsset.text);
            var prefabs = new List<GameObject>();
            if (manifest == null || manifest.districts == null) return prefabs;

            for (int i = 0; i < manifest.districts.Count; i++)
            {
                OsmManifestEntry entry = manifest.districts[i];
                TextAsset jsonAsset = Resources.Load<TextAsset>($"{ResourcesRelDir}/{entry.id}");
                if (jsonAsset == null)
                {
                    Debug.LogWarning($"[RL-Swarm] Missing OSM district JSON: {entry.id}");
                    continue;
                }

                OsmDistrictJson data = JsonUtility.FromJson<OsmDistrictJson>(jsonAsset.text);
                if (data == null) continue;

                GameObject prefab = BuildSingleDistrictPrefab(data, palette, obstacleLayer);
                if (prefab != null) prefabs.Add(prefab);
            }

            AssetDatabase.SaveAssets();
            Debug.Log($"[RL-Swarm] Built {prefabs.Count} detailed urban OSM district prefabs (buildings, trees, traffic lights, antennas, cables & traffic lanes) under {OsmPrefabsDir}");
            return prefabs;
        }

        private static Material CreateOrLoadOrthoMaterial(string districtId, Material fallbackMat)
        {
            string texPath = $"{UrpGraphicsConfigurator.RealTexturesDir}/Ortho_{districtId}.jpg";
            Texture2D orthoTex = AssetDatabase.LoadAssetAtPath<Texture2D>(texPath);
            if (orthoTex == null) return fallbackMat;

            string matPath = $"Assets/Materials/Mat_Ortho_{districtId}.mat";
            return UrpGraphicsConfigurator.SaveUrpLitMaterial(
                matPath,
                baseColor: new Color(0.96f, 0.96f, 0.96f, 1f),
                metallic: 0.0f,
                smoothness: 0.14f,
                albedoPath: texPath);
        }

        private static int PickArchitecturalStyle(OsmBuildingData b, int index, float polyArea)
        {
            int h = Mathf.Abs(index * 73856093 ^ b.style * 19349663);
            if (b.height >= 40f)
            {
                // Tall towers: Glass Curtain, Dark Steel, Light Precast
                int[] tallPool = { 0, 0, 2, 5 };
                return tallPool[h % tallPool.Length];
            }
            if (b.height >= 24f)
            {
                // Urban mid-high rise: Limestone, Light Precast, Warm Plaster, Glass, Brick, Dark Steel
                int[] midPool = { 1, 5, 4, 0, 3, 2 };
                return midPool[h % midPool.Length];
            }
            // Classic European/Asian residential & commercial blocks
            int[] lowPool = { 1, 4, 3, 5, 1, 4 };
            return lowPool[h % lowPool.Length];
        }

        private static GameObject BuildSingleDistrictPrefab(
            OsmDistrictJson data,
            OsmMaterialPalette pal,
            int obstacleLayer)
        {
            string id = data.id;
            float arenaHalf = data.arenaSize * 0.5f;
            int facadeCount = pal.facades != null && pal.facades.Length > 0 ? pal.facades.Length : 4;

            GameObject root = new GameObject($"OsmDistrict_{id}");
            var inst = root.AddComponent<OsmDistrictInstance>();
            inst.districtId = id;
            inst.displayName = data.displayName;
            inst.difficulty = data.difficulty;
            inst.isHoldoutEval = string.Equals(data.split, "eval", System.StringComparison.OrdinalIgnoreCase);
            inst.elevationGridSize = data.elevationGridSize;
            inst.elevationSpanMeters = data.elevationSpanMeters > 1f ? data.elevationSpanMeters : OsmPolygonUtils.OrthoSpanMeters;
            inst.maxElevation = data.maxElevation;
            inst.elevationGrid = (data.elevationGrid != null && data.elevationGrid.Count > 0)
                ? data.elevationGrid.ToArray()
                : null;

            System.Func<float, float, float> sampleGroundY = inst.HasTerrainElevation
                ? (System.Func<float, float, float>)((x, z) => inst.SampleGroundHeightLocal(x, z))
                : null;

            GameObject visualProps = new GameObject("VisualProps_DemoOnly");
            visualProps.transform.SetParent(root.transform, false);
            inst.visualPropsRoot = visualProps;

            var innerBldgs = new OsmPolygonUtils.MeshBuilder[facadeCount];
            var outerBldgs = new OsmPolygonUtils.MeshBuilder[facadeCount];
            for (int s = 0; s < facadeCount; s++)
            {
                innerBldgs[s] = new OsmPolygonUtils.MeshBuilder();
                outerBldgs[s] = new OsmPolygonUtils.MeshBuilder();
            }

            var colliderBuilder = new OsmPolygonUtils.MeshBuilder();
            var innerParapetBuilder = new OsmPolygonUtils.MeshBuilder();
            var outerParapetBuilder = new OsmPolygonUtils.MeshBuilder();
            var roofConcreteBuilder = new OsmPolygonUtils.MeshBuilder();
            var roofMetalBuilder = new OsmPolygonUtils.MeshBuilder();
            var groundPavementBuilder = new OsmPolygonUtils.MeshBuilder();
            var parksGrassBuilder = new OsmPolygonUtils.MeshBuilder();
            var roadAsphaltBuilder = new OsmPolygonUtils.MeshBuilder();
            var roadCurbBuilder = new OsmPolygonUtils.MeshBuilder();
            var roadMarkingsBuilder = new OsmPolygonUtils.MeshBuilder();
            var viaductDeckBuilder = new OsmPolygonUtils.MeshBuilder();
            var viaductConcreteBuilder = new OsmPolygonUtils.MeshBuilder();
            var railBallastBuilder = new OsmPolygonUtils.MeshBuilder();
            var railSteelBuilder = new OsmPolygonUtils.MeshBuilder();
            var waterBuilder = new OsmPolygonUtils.MeshBuilder();

            // Urban detail & obstacle mesh builders (batched for minimal draw calls!)
            var treeTrunkBuilder = new OsmPolygonUtils.MeshBuilder();
            var treeCanopyBuilder = new OsmPolygonUtils.MeshBuilder();
            var streetMetalBuilder = new OsmPolygonUtils.MeshBuilder();
            var streetHousingBuilder = new OsmPolygonUtils.MeshBuilder();
            var streetLampBuilder = new OsmPolygonUtils.MeshBuilder();
            var trafficRedBuilder = new OsmPolygonUtils.MeshBuilder();
            var trafficAmberBuilder = new OsmPolygonUtils.MeshBuilder();
            var trafficGreenBuilder = new OsmPolygonUtils.MeshBuilder();
            var antennaPanelBuilder = new OsmPolygonUtils.MeshBuilder();
            var beaconBuilder = new OsmPolygonUtils.MeshBuilder();
            var cableBuilder = new OsmPolygonUtils.MeshBuilder();

            var footprints = new List<OsmFootprintColliderData>();
            var viaductSpans = new List<OsmViaductSpanData>();
            var obstacleCylinders = new List<OsmObstacleCylinderData>();
            var cableSpans = new List<OsmCableSpanData>();
            var playableBuildings = new List<BuildingAnchor>();
            var rng = new System.Random(id.GetHashCode());

            // 0. Real 3D bare-earth DEM terrain surface + matching physics collider (falls back to flat plane if no DEM)
            if (sampleGroundY != null)
            {
                OsmPolygonUtils.AppendTerrainGridMesh(
                    groundPavementBuilder,
                    colliderBuilder,
                    OsmPolygonUtils.OrthoSpanMeters,
                    gridRes: 64,
                    sampleGroundY: sampleGroundY,
                    uvTileMeters: 16f);
            }
            else
            {
                Vector2[] groundQuad =
                {
                    new Vector2(-OsmPolygonUtils.OrthoSpanMeters * 0.5f, -OsmPolygonUtils.OrthoSpanMeters * 0.5f),
                    new Vector2(+OsmPolygonUtils.OrthoSpanMeters * 0.5f, -OsmPolygonUtils.OrthoSpanMeters * 0.5f),
                    new Vector2(+OsmPolygonUtils.OrthoSpanMeters * 0.5f, +OsmPolygonUtils.OrthoSpanMeters * 0.5f),
                    new Vector2(-OsmPolygonUtils.OrthoSpanMeters * 0.5f, +OsmPolygonUtils.OrthoSpanMeters * 0.5f),
                };
                OsmPolygonUtils.AppendFlatPolygon(groundPavementBuilder, groundQuad, y: 0.0f, uvTileMeters: 16f);
            }

            // 1. Resolve OSM building overlaps & building:part nesting across the full 720m operational city span
            //    so outer-perimeter Rogue spawns (230-315m) have real building colliders, LiDAR hits & zero-collision footprints!
            float operationalColliderHalf = Mathf.Max(arenaHalf, 360f);
            List<ResolvedBuilding> resolvedBuildings = ResolveAndCleanBuildings(data.buildings, operationalColliderHalf, sampleGroundY);
            int innerCount = 0;
            for (int i = 0; i < resolvedBuildings.Count; i++)
            {
                ResolvedBuilding rb = resolvedBuildings[i];
                if (rb.skip) continue;

                int style = PickArchitecturalStyle(rb.raw, rb.origIndex, rb.area) % facadeCount;

                if (rb.raw.isOuterSkyline && !rb.touchesPlayableArena)
                {
                    OsmPolygonUtils.AppendExtrudedBuilding(
                        outerBldgs[style], rb.poly, rb.height, baseY: rb.baseY - 0.15f,
                        optionalColliderBuilder: null,
                        optionalParapetBuilder: outerParapetBuilder,
                        useOrthoRoofUVs: false,
                        holesCCW: rb.holes);
                }
                else
                {
                    innerCount++;
                    OsmPolygonUtils.AppendExtrudedBuilding(
                        innerBldgs[style], rb.poly, rb.height, baseY: rb.baseY,
                        optionalColliderBuilder: colliderBuilder,
                        optionalParapetBuilder: innerParapetBuilder,
                        useOrthoRoofUVs: false,
                        holesCCW: rb.holes);

                    float topY = rb.baseY + rb.height;
                    OsmHolePolygonData[] serializedHoles = null;
                    if (rb.holes != null && rb.holes.Count > 0)
                    {
                        serializedHoles = new OsmHolePolygonData[rb.holes.Count];
                        for (int h = 0; h < rb.holes.Count; h++)
                        {
                            serializedHoles[h] = new OsmHolePolygonData { polygon = rb.holes[h] };
                        }
                    }

                    footprints.Add(new OsmFootprintColliderData
                    {
                        polygon = rb.poly,
                        holes = serializedHoles,
                        minX = rb.minX,
                        maxX = rb.maxX,
                        minZ = rb.minZ,
                        maxZ = rb.maxZ,
                        baseY = rb.baseY,
                        height = topY
                    });

                    bool hasSolidRoofPt = OsmPolygonUtils.TryFindSolidRoofPoint(rb.poly, rb.holes, rb.center, edgeMargin: 2.2f, out Vector2 roofAnchor);
                    if (hasSolidRoofPt &&
                        Mathf.Abs(roofAnchor.x) < arenaHalf - 8f && Mathf.Abs(roofAnchor.y) < arenaHalf - 8f)
                    {
                        playableBuildings.Add(new BuildingAnchor
                        {
                            center = roofAnchor,
                            poly = rb.poly,
                            holes = rb.holes,
                            roofY = topY,
                            ownHeight = rb.ownHeight,
                            area = rb.area
                        });
                    }

                    // Rooftop mechanical penthouses & HVAC chiller units strictly on verified solid roof decks (never floating over courtyards!)
                    if (rb.ownHeight >= 13f && rb.area >= 160f)
                    {
                        float w = Mathf.Clamp(Mathf.Sqrt(rb.area) * 0.18f, 2.6f, 6.2f);
                        float d = Mathf.Clamp(w * (0.65f + (float)rng.NextDouble() * 0.35f), 2.2f, 5.4f);
                        float needMargin = Mathf.Max(w, d) * 0.55f + 0.6f;
                        if (OsmPolygonUtils.TryFindSolidRoofPoint(rb.poly, rb.holes, rb.center, needMargin, out Vector2 pentPos))
                        {
                            float hPent = 2.4f + (float)rng.NextDouble() * 1.9f;
                            OsmPolygonUtils.AppendAxisAlignedBox(roofConcreteBuilder, new Vector3(pentPos.x, topY, pentPos.y), w, d, hPent);

                            float hx = pentPos.x + w * 0.68f;
                            if (OsmPolygonUtils.IsPointOnSolidRoofWithMargin(hx, pentPos.y, rb.poly, rb.holes, 1.5f))
                            {
                                OsmPolygonUtils.AppendAxisAlignedBox(roofMetalBuilder, new Vector3(hx, topY, pentPos.y), 2.2f, 1.5f, 1.25f);
                            }
                            float hz = pentPos.y + d * 0.68f;
                            if (OsmPolygonUtils.IsPointOnSolidRoofWithMargin(pentPos.x, hz, rb.poly, rb.holes, 1.5f))
                            {
                                OsmPolygonUtils.AppendAxisAlignedBox(roofMetalBuilder, new Vector3(pentPos.x, topY, hz), 1.6f, 1.3f, 1.05f);
                            }
                        }
                    }
                }
            }

            // 2. Real 3D Parks & Green Plazas draped cleanly onto DEM terrain
            float parkY = sampleGroundY != null ? 0.055f : 0.022f;
            if (data.parks != null)
            {
                for (int i = 0; i < data.parks.Count; i++)
                {
                    Vector2[] poly = OsmPolygonUtils.EnsureCCW(data.parks[i].points);
                    if (poly == null) continue;
                    OsmPolygonUtils.AppendFlatPolygon(parksGrassBuilder, poly, y: parkY, uvTileMeters: 14f, sampleGroundY: sampleGroundY);
                }
            }

            // 3. Complete 3D Surface Road Network draped onto DEM + Elevated Viaducts
            int elevatedCount = BuildSurfaceRoadsAndViaducts(
                data, arenaHalf, sampleGroundY,
                roadAsphaltBuilder, roadCurbBuilder, roadMarkingsBuilder,
                viaductDeckBuilder, viaductConcreteBuilder, colliderBuilder,
                viaductSpans);

            // 4. Surface & Elevated Railways (ballast bed + twin steel rails) draped onto DEM
            float ballastY = sampleGroundY != null ? 0.095f : 0.052f;
            float railY = sampleGroundY != null ? 0.148f : 0.105f;
            if (data.railways != null)
            {
                for (int i = 0; i < data.railways.Count; i++)
                {
                    OsmRailData rl = data.railways[i];
                    if (rl.points == null || rl.points.Count < 2) continue;
                    if (rl.isBridge && rl.elevation >= 5.0f)
                    {
                        elevatedCount++;
                        OsmPolygonUtils.AppendElevatedViaduct(
                            railBallastBuilder, viaductConcreteBuilder, colliderBuilder,
                            rl.points, rl.width, rl.elevation, viaductSpans, arenaHalf, sampleGroundY);
                        OsmPolygonUtils.AppendPolylineRibbon(railSteelBuilder, rl.points, 0.16f, rl.elevation + 0.12f, 6f, lateralOffset: -0.72f, worldSpaceUV: false, sampleGroundY: sampleGroundY);
                        OsmPolygonUtils.AppendPolylineRibbon(railSteelBuilder, rl.points, 0.16f, rl.elevation + 0.12f, 6f, lateralOffset: +0.72f, worldSpaceUV: false, sampleGroundY: sampleGroundY);
                    }
                    else
                    {
                        OsmPolygonUtils.AppendPolylineRibbon(railBallastBuilder, rl.points, Mathf.Max(3.6f, rl.width), ballastY, 8f, lateralOffset: 0f, worldSpaceUV: false, sampleGroundY: sampleGroundY);
                        OsmPolygonUtils.AppendPolylineRibbon(railSteelBuilder, rl.points, 0.16f, railY, 6f, lateralOffset: -0.72f, worldSpaceUV: false, sampleGroundY: sampleGroundY);
                        OsmPolygonUtils.AppendPolylineRibbon(railSteelBuilder, rl.points, 0.16f, railY, 6f, lateralOffset: +0.72f, worldSpaceUV: false, sampleGroundY: sampleGroundY);
                    }
                }
            }

            // 5. Real Rivers & Canals draped onto DEM terrain
            float waterY = sampleGroundY != null ? 0.048f : 0.032f;
            if (data.waters != null)
            {
                for (int i = 0; i < data.waters.Count; i++)
                {
                    Vector2[] poly = OsmPolygonUtils.EnsureCCW(data.waters[i].points);
                    if (poly != null) OsmPolygonUtils.AppendFlatPolygon(waterBuilder, poly, waterY, uvTileMeters: 24f, sampleGroundY: sampleGroundY);
                }
            }

            // Populate building + viaduct footprints first so helipads & urban props verify strict clearance
            inst.buildingFootprints = footprints.ToArray();
            inst.viaductSpans = viaductSpans.ToArray();

            // 4. Compute verified clear Helipad plazas FIRST (so trees, poles & overhead cables stay >= 15m clear!)
            List<Vector2> pads = ComputeClearHelipadPlazas(data, inst, arenaHalf);
            inst.helipadCandidatesLocal = pads.ToArray();

            // 5. Real 3D Rooftop 5G / Cellular Telecom Antennas (collidable obstacles!)
            int antennaCount = BuildRooftopAntennas(
                playableBuildings, streetMetalBuilder, antennaPanelBuilder, beaconBuilder, colliderBuilder,
                obstacleCylinders, rng);

            // 6. Real 3D Urban Trees (OSM tree nodes + park groves + boulevard tree-lined avenues — collidable!)
            int treeCount = BuildUrbanTrees(
                data, inst, pads, arenaHalf,
                treeTrunkBuilder, treeCanopyBuilder, colliderBuilder, obstacleCylinders, rng);

            // 7. Real 3D Traffic-Light Cantilever Gantries at real OSM intersections + Boulevard Streetlights (collidable!)
            int streetPropCount = BuildTrafficLightsAndStreetlights(
                data, inst, pads, arenaHalf,
                streetMetalBuilder, streetHousingBuilder, streetLampBuilder,
                trafficRedBuilder, trafficAmberBuilder, trafficGreenBuilder,
                colliderBuilder, obstacleCylinders, rng);

            // 8. Real 3D Overhead Cables: railway/tram catenary portals + cross-street sagged utility spans (collidable!)
            int cableSpanCount = BuildOverheadCables(
                data, playableBuildings, inst, pads, arenaHalf,
                streetMetalBuilder, cableBuilder, colliderBuilder, obstacleCylinders, cableSpans, rng);

            // 9. Extract Pre-Baked Real OSM Drivable Traffic Lanes for moving UrbanTrafficManager vehicles
            List<OsmTrafficLaneData> trafficLanes = ExtractDrivableTrafficLanes(data, inst, pads, arenaHalf);

            // 10. Save persistent batched meshes & attach renderers/colliders
            if (colliderBuilder.HasGeometry)
            {
                Mesh colMesh = SaveMeshAsset($"{OsmMeshesDir}/{id}_PhysicsCollider.asset", colliderBuilder.ToMesh($"{id}_PhysicsCollider", twoSubmeshes: false, calculateTangents: false));
                GameObject colGo = new GameObject("DistrictPhysicsCollider");
                colGo.transform.SetParent(root.transform, false);
                colGo.tag = "Building";
                if (obstacleLayer >= 0) colGo.layer = obstacleLayer;
                var mc = colGo.AddComponent<MeshCollider>();
                mc.sharedMesh = colMesh;
                mc.convex = false;
            }

            AttachSingleMeshIfNonEmpty(id, "Ground_CityPavement", root.transform, groundPavementBuilder, pal.groundPavement ?? pal.concreteStructure, tangents: true);
            AttachSingleMeshIfNonEmpty(id, "Parks_Grass", root.transform, parksGrassBuilder, pal.parkGrass ?? pal.treeFoliage, tangents: false);
            AttachSingleMeshIfNonEmpty(id, "Roads_Asphalt", root.transform, roadAsphaltBuilder, pal.roadAsphalt, tangents: true);
            AttachSingleMeshIfNonEmpty(id, "Roads_Curbs", visualProps.transform, roadCurbBuilder, pal.roadCurb ?? pal.concreteStructure, tangents: true);
            AttachSingleMeshIfNonEmpty(id, "Roads_Markings", visualProps.transform, roadMarkingsBuilder, pal.roadMarkings ?? pal.antennaWhite, tangents: false);

            string[] styleNames = { "Glass", "Concrete", "DarkSteel", "Brick", "WarmPlaster", "LightPrecast" };
            Material modernRoof = pal.roofFallback;
            Material classicRoof = pal.roofTerracotta ?? pal.roofFallback;
            for (int s = 0; s < facadeCount; s++)
            {
                string sName = s < styleNames.Length ? styleNames[s] : $"Style{s}";
                // Brick (3) & WarmPlaster (4) get classic warm European slate/terracotta roofs; others get crisp gravel/bitumen flat roofs
                Material roofMat = (s == 3 || s == 4) ? classicRoof : modernRoof;
                if (innerBldgs[s].HasGeometry)
                {
                    Mesh m = SaveMeshAsset($"{OsmMeshesDir}/{id}_Inner_{sName}.asset", innerBldgs[s].ToMesh($"{id}_Inner_{sName}", twoSubmeshes: true, calculateTangents: true));
                    AttachMeshRenderer($"Buildings_{sName}", root.transform, m, new[] { pal.facades[s], roofMat });
                }
                if (outerBldgs[s].HasGeometry)
                {
                    Mesh m = SaveMeshAsset($"{OsmMeshesDir}/{id}_Outer_{sName}.asset", outerBldgs[s].ToMesh($"{id}_Outer_{sName}", twoSubmeshes: true, calculateTangents: true));
                    AttachMeshRenderer($"OuterSkyline_{sName}", visualProps.transform, m, new[] { pal.facades[s], roofMat });
                }
            }

            AttachSingleMeshIfNonEmpty(id, "Buildings_Parapets", root.transform, innerParapetBuilder, pal.concreteStructure, tangents: true);
            AttachSingleMeshIfNonEmpty(id, "Outer_Parapets", visualProps.transform, outerParapetBuilder, pal.concreteStructure, tangents: true);
            AttachSingleMeshIfNonEmpty(id, "Rooftop_Penthouses", visualProps.transform, roofConcreteBuilder, pal.concreteStructure, tangents: true);
            AttachSingleMeshIfNonEmpty(id, "Rooftop_HVAC", visualProps.transform, roofMetalBuilder, pal.darkMetal, tangents: true);
            AttachSingleMeshIfNonEmpty(id, "Viaducts_Deck", root.transform, viaductDeckBuilder, pal.roadAsphalt, tangents: true);
            AttachSingleMeshIfNonEmpty(id, "Viaducts_Concrete", root.transform, viaductConcreteBuilder, pal.concreteStructure, tangents: true);
            AttachSingleMeshIfNonEmpty(id, "Railways_Ballast", root.transform, railBallastBuilder, pal.railBallast, tangents: false);
            AttachSingleMeshIfNonEmpty(id, "Railways_Steel", root.transform, railSteelBuilder, pal.railSteel, tangents: true);
            AttachSingleMeshIfNonEmpty(id, "Water_Sheen", visualProps.transform, waterBuilder, pal.water, tangents: false);

            // Attach batched trees, street furniture, traffic lights, 5G antennas & overhead cables
            AttachSingleMeshIfNonEmpty(id, "Trees_Trunks", visualProps.transform, treeTrunkBuilder, pal.treeBark ?? pal.darkMetal, tangents: true);
            AttachSingleMeshIfNonEmpty(id, "Trees_Canopy", visualProps.transform, treeCanopyBuilder, pal.treeFoliage ?? pal.concreteStructure, tangents: true);
            AttachSingleMeshIfNonEmpty(id, "StreetFurniture_Metal", visualProps.transform, streetMetalBuilder, pal.lightMetal ?? pal.darkMetal, tangents: true);
            AttachSingleMeshIfNonEmpty(id, "StreetFurniture_Housing", visualProps.transform, streetHousingBuilder, pal.darkMetal, tangents: false);
            AttachSingleMeshIfNonEmpty(id, "StreetLights_Glow", visualProps.transform, streetLampBuilder, pal.streetLampGlow ?? pal.antennaWhite, tangents: false);
            AttachSingleMeshIfNonEmpty(id, "TrafficLight_Red", visualProps.transform, trafficRedBuilder, pal.trafficRed ?? pal.aviationBeacon, tangents: false);
            AttachSingleMeshIfNonEmpty(id, "TrafficLight_Amber", visualProps.transform, trafficAmberBuilder, pal.trafficAmber ?? pal.streetLampGlow, tangents: false);
            AttachSingleMeshIfNonEmpty(id, "TrafficLight_Green", visualProps.transform, trafficGreenBuilder, pal.trafficGreen ?? pal.treeFoliage, tangents: false);
            AttachSingleMeshIfNonEmpty(id, "Antennas_Panels", visualProps.transform, antennaPanelBuilder, pal.antennaWhite ?? pal.concreteStructure, tangents: false);
            AttachSingleMeshIfNonEmpty(id, "Aviation_Beacons", visualProps.transform, beaconBuilder, pal.aviationBeacon, tangents: false);
            AttachSingleMeshIfNonEmpty(id, "Overhead_Cables", visualProps.transform, cableBuilder, pal.cableMat ?? pal.darkMetal, tangents: false);

            // 11. Serialize full analytical metadata onto OsmDistrictInstance
            inst.innerBuildingCount = innerCount;
            inst.elevatedStructureCount = elevatedCount;
            inst.treeCount = treeCount;
            inst.streetPropCount = streetPropCount;
            inst.antennaCount = antennaCount;
            inst.cableSpanCount = cableSpanCount;
            inst.urbanObstacleCylinders = obstacleCylinders.ToArray();
            inst.overheadCableSpans = cableSpans.ToArray();
            inst.trafficLanes = trafficLanes.ToArray();

            string prefabPath = $"{OsmPrefabsDir}/District_{id}.prefab";
            GameObject saved = PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
            Object.DestroyImmediate(root);

            Debug.Log($"[RL-Swarm OSM] {id}: {innerCount} bldgs, {treeCount} trees, {streetPropCount} traffic/street poles, {antennaCount} 5G masts, {cableSpanCount} cables, {trafficLanes.Count} traffic lanes");
            return saved;
        }

        private static List<Vector2> ComputeClearHelipadPlazas(OsmDistrictJson data, OsmDistrictInstance inst, float arenaHalf)
        {
            const float padClearance = 10.5f;
            float padBound = Mathf.Min(arenaHalf - 16f, 125f);
            var pads = new List<Vector2>();
            if (data.helipadCandidates != null)
            {
                for (int i = 0; i < data.helipadCandidates.Count; i++)
                {
                    Vector2 p = data.helipadCandidates[i].ToVector2();
                    if (Mathf.Abs(p.x) > padBound || Mathf.Abs(p.y) > padBound) continue;
                    if (inst.IsGroundFootprintClear(new Vector3(p.x, 0f, p.y), padClearance))
                    {
                        pads.Add(p);
                    }
                }
            }

            if (pads.Count < 8)
            {
                for (float gx = -padBound; gx <= padBound && pads.Count < 14; gx += 12f)
                {
                    for (float gz = -padBound; gz <= padBound && pads.Count < 14; gz += 12f)
                    {
                        Vector2 cand = new Vector2(gx, gz);
                        if (!inst.IsGroundFootprintClear(new Vector3(cand.x, 0f, cand.y), padClearance)) continue;

                        bool tooClose = false;
                        for (int k = 0; k < pads.Count; k++)
                        {
                            if (Vector2.Distance(pads[k], cand) < 28f) { tooClose = true; break; }
                        }
                        if (!tooClose) pads.Add(cand);
                    }
                }
            }
            if (pads.Count == 0) pads.Add(Vector2.zero);
            return pads;
        }

        private static bool IsNearAnyPad(Vector2 p, List<Vector2> pads, float minDist)
        {
            float r2 = minDist * minDist;
            for (int i = 0; i < pads.Count; i++)
            {
                if ((pads[i] - p).sqrMagnitude < r2) return true;
            }
            return false;
        }

        private static bool IsOnAnyRoadCarriageway(Vector2 p, List<OsmRoadData> roads, float extraMargin)
        {
            if (roads == null) return false;
            for (int i = 0; i < roads.Count; i++)
            {
                OsmRoadData rd = roads[i];
                if (rd.isBridge || rd.points == null || rd.points.Count < 2) continue;
                float halfW = rd.width * 0.5f + extraMargin;
                for (int k = 0; k < rd.points.Count - 1; k++)
                {
                    Vector2 a = rd.points[k].ToVector2();
                    Vector2 b = rd.points[k + 1].ToVector2();
                    if (OsmPolygonUtils.DistancePointToSegment2D(p.x, p.y, a.x, a.y, b.x, b.y) < halfW)
                        return true;
                }
            }
            return false;
        }

        private static int BuildRooftopAntennas(
            List<BuildingAnchor> buildings,
            OsmPolygonUtils.MeshBuilder metalBuilder,
            OsmPolygonUtils.MeshBuilder panelBuilder,
            OsmPolygonUtils.MeshBuilder beaconBuilder,
            OsmPolygonUtils.MeshBuilder colliderBuilder,
            List<OsmObstacleCylinderData> outCylinders,
            System.Random rng)
        {
            var placed = new List<Vector2>();
            int count = 0;
            // Sort tallest buildings first so skyscrapers always get iconic telecom masts + aviation strobes
            var sorted = new List<BuildingAnchor>(buildings);
            sorted.Sort((a, b) => b.ownHeight.CompareTo(a.ownHeight));

            for (int i = 0; i < sorted.Count && count < 44; i++)
            {
                BuildingAnchor b = sorted[i];
                if (b.ownHeight < 15f || b.area < 120f) continue;

                // Pick an offset point on the solid roof deck away from penthouse center (never over a courtyard hole)
                Vector2 mastXZ = b.center;
                Vector2 alt = b.center + new Vector2(3.2f, -2.6f);
                if (OsmPolygonUtils.IsPointOnSolidRoofWithMargin(alt.x, alt.y, b.poly, b.holes, 1.4f))
                {
                    mastXZ = alt;
                }

                bool tooClose = false;
                float minSep = b.ownHeight >= 40f ? 22f : 38f;
                for (int k = 0; k < placed.Count; k++)
                {
                    if ((placed[k] - mastXZ).sqrMagnitude < minSep * minSep) { tooClose = true; break; }
                }
                if (tooClose) continue;

                float mastH = b.ownHeight >= 40f
                    ? 9.5f + (float)rng.NextDouble() * 5.5f
                    : 6.5f + (float)rng.NextDouble() * 4.5f;

                OsmPolygonUtils.AppendRooftopTelecomMast(
                    metalBuilder, panelBuilder, beaconBuilder, colliderBuilder,
                    new Vector3(mastXZ.x, b.roofY, mastXZ.y), mastH, rng);

                outCylinders.Add(new OsmObstacleCylinderData
                {
                    x = mastXZ.x,
                    z = mastXZ.y,
                    radius = 0.75f,
                    baseY = b.roofY,
                    topY = b.roofY + mastH + 0.5f
                });
                placed.Add(mastXZ);
                count++;
            }
            return count;
        }

        private static int BuildUrbanTrees(
            OsmDistrictJson data,
            OsmDistrictInstance inst,
            List<Vector2> pads,
            float arenaHalf,
            OsmPolygonUtils.MeshBuilder trunkBuilder,
            OsmPolygonUtils.MeshBuilder canopyBuilder,
            OsmPolygonUtils.MeshBuilder colliderBuilder,
            List<OsmObstacleCylinderData> outCylinders,
            System.Random rng)
        {
            var placedTrees = new List<Vector2>();
            int placed = 0;
            const int maxTrees = 280;

            void TryPlaceTree(Vector2 p, bool allowParkCluster)
            {
                if (placed >= maxTrees) return;
                if (Mathf.Abs(p.x) > arenaHalf + 55f || Mathf.Abs(p.y) > arenaHalf + 55f) return;
                if (IsNearAnyPad(p, pads, 15.5f)) return;

                float minTreeSep = allowParkCluster ? 7.2f : 9.5f;
                for (int k = 0; k < placedTrees.Count; k++)
                {
                    if ((placedTrees[k] - p).sqrMagnitude < minTreeSep * minTreeSep) return;
                }

                bool insidePlayable = Mathf.Abs(p.x) <= arenaHalf - 2f && Mathf.Abs(p.y) <= arenaHalf - 2f;
                if (!inst.IsGroundFootprintClear(new Vector3(p.x, 0f, p.y), 2.4f)) return;
                if (IsOnAnyRoadCarriageway(p, data.roads, 1.1f)) return;

                int species = rng.NextDouble() < 0.14 ? 2 : (rng.NextDouble() < 0.55 ? 0 : 1);
                float h = species == 2
                    ? 9.0f + (float)rng.NextDouble() * 4.5f
                    : 6.8f + (float)rng.NextDouble() * 5.2f;
                float crownR = species == 2
                    ? 1.9f + (float)rng.NextDouble() * 0.7f
                    : 2.7f + (float)rng.NextDouble() * 1.6f;

                float gY = inst.SampleGroundHeightLocal(p.x, p.y);
                OsmPolygonUtils.AppendOrganicTree(
                    trunkBuilder, canopyBuilder,
                    insidePlayable ? colliderBuilder : null,
                    new Vector3(p.x, gY - 0.15f, p.y), h, crownR, species, rng);

                if (insidePlayable)
                {
                    outCylinders.Add(new OsmObstacleCylinderData
                    {
                        x = p.x,
                        z = p.y,
                        radius = species == 2 ? crownR * 0.6f : crownR * 0.9f,
                        baseY = gY,
                        topY = gY + h
                    });
                }

                placedTrees.Add(p);
                placed++;
            }

            // A. Real OSM tree coordinates first
            if (data.trees != null)
            {
                for (int i = 0; i < data.trees.Count && placed < 150; i++)
                {
                    TryPlaceTree(data.trees[i].ToVector2(), allowParkCluster: true);
                }
            }

            // B. Organic park groves inside real OSM park polygons
            if (data.parks != null)
            {
                for (int i = 0; i < data.parks.Count && placed < 215; i++)
                {
                    Vector2[] poly = OsmPolygonUtils.EnsureCCW(data.parks[i].points);
                    if (poly == null || poly.Length < 3) continue;
                    float area = Mathf.Abs(OsmPolygonUtils.SignedArea2D(poly));
                    if (area < 140f) continue;

                    float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                    for (int k = 0; k < poly.Length; k++)
                    {
                        if (poly[k].x < minX) minX = poly[k].x;
                        if (poly[k].x > maxX) maxX = poly[k].x;
                        if (poly[k].y < minZ) minZ = poly[k].y;
                        if (poly[k].y > maxZ) maxZ = poly[k].y;
                    }

                    int quota = Mathf.Clamp((int)(area / 280f), 2, 16);
                    int tries = quota * 6;
                    for (int t = 0; t < tries && placed < 215; t++)
                    {
                        Vector2 cand = new Vector2(
                            minX + (float)rng.NextDouble() * (maxX - minX),
                            minZ + (float)rng.NextDouble() * (maxZ - minZ));
                        if (OsmPolygonUtils.PointInPolygon2D(cand.x, cand.y, poly))
                        {
                            TryPlaceTree(cand, allowParkCluster: true);
                        }
                    }
                }
            }

            // C. Boulevard tree-lined sidewalks along major & secondary avenues
            if (data.roads != null)
            {
                for (int i = 0; i < data.roads.Count && placed < maxTrees; i++)
                {
                    OsmRoadData rd = data.roads[i];
                    if (rd.isBridge || rd.points == null || rd.points.Count < 2 || rd.width < 7.0f) continue;

                    float accum = 10f;
                    for (int k = 0; k < rd.points.Count - 1 && placed < maxTrees; k++)
                    {
                        Vector2 a = rd.points[k].ToVector2();
                        Vector2 b = rd.points[k + 1].ToVector2();
                        Vector2 d = b - a;
                        float len = d.magnitude;
                        if (len < 3f) continue;
                        Vector2 dir = d / len;
                        Vector2 right = new Vector2(dir.y, -dir.x);

                        float pos = 0f;
                        while (pos < len && placed < maxTrees)
                        {
                            float step = Mathf.Min(22f - accum, len - pos);
                            pos += step;
                            accum += step;
                            if (accum >= 21.9f)
                            {
                                accum = 0f;
                                Vector2 c = a + dir * pos;
                                float off = rd.width * 0.5f + 2.3f;
                                TryPlaceTree(c + right * off, allowParkCluster: false);
                                TryPlaceTree(c - right * off, allowParkCluster: false);
                            }
                        }
                    }
                }
            }

            return placed;
        }

        private static int BuildTrafficLightsAndStreetlights(
            OsmDistrictJson data,
            OsmDistrictInstance inst,
            List<Vector2> pads,
            float arenaHalf,
            OsmPolygonUtils.MeshBuilder metalBuilder,
            OsmPolygonUtils.MeshBuilder housingBuilder,
            OsmPolygonUtils.MeshBuilder lampBuilder,
            OsmPolygonUtils.MeshBuilder redBuilder,
            OsmPolygonUtils.MeshBuilder amberBuilder,
            OsmPolygonUtils.MeshBuilder greenBuilder,
            OsmPolygonUtils.MeshBuilder colliderBuilder,
            List<OsmObstacleCylinderData> outCylinders,
            System.Random rng)
        {
            if (data.roads == null || data.roads.Count == 0) return 0;

            var placedPoles = new List<Vector2>();
            int count = 0;

            // Collect major/secondary surface road segments inside playable arena for genuine intersection detection
            var segA = new List<Vector2>();
            var segB = new List<Vector2>();
            var segRoadIdx = new List<int>();
            var segWidth = new List<float>();

            for (int r = 0; r < data.roads.Count; r++)
            {
                OsmRoadData rd = data.roads[r];
                if (rd.isBridge || rd.width < 6.5f || rd.points == null || rd.points.Count < 2) continue;
                for (int k = 0; k < rd.points.Count - 1; k++)
                {
                    Vector2 a = rd.points[k].ToVector2();
                    Vector2 b = rd.points[k + 1].ToVector2();
                    if ((Mathf.Abs(a.x) > arenaHalf - 10f && Mathf.Abs(b.x) > arenaHalf - 10f) ||
                        (Mathf.Abs(a.y) > arenaHalf - 10f && Mathf.Abs(b.y) > arenaHalf - 10f))
                        continue;
                    if ((b - a).sqrMagnitude < 16f) continue;
                    segA.Add(a); segB.Add(b); segRoadIdx.Add(r); segWidth.Add(rd.width);
                }
            }

            // A. Cantilever 3-Aspect Traffic Lights at real OSM intersections (up to 34 intersections)
            var intersections = new List<Vector2>();
            int trafficLightsPlaced = 0;
            for (int i = 0; i < segA.Count && trafficLightsPlaced < 34; i++)
            {
                for (int j = i + 1; j < segA.Count && trafficLightsPlaced < 34; j++)
                {
                    if (segRoadIdx[i] == segRoadIdx[j]) continue;
                    if (!OsmPolygonUtils.TrySegmentIntersect2D(segA[i], segB[i], segA[j], segB[j], out Vector2 hit))
                        continue;
                    if (Mathf.Abs(hit.x) > arenaHalf - 14f || Mathf.Abs(hit.y) > arenaHalf - 14f) continue;
                    if (IsNearAnyPad(hit, pads, 16f)) continue;

                    bool nearExisting = false;
                    for (int m = 0; m < intersections.Count; m++)
                    {
                        if ((intersections[m] - hit).sqrMagnitude < 32f * 32f) { nearExisting = true; break; }
                    }
                    if (nearExisting) continue;

                    Vector2 dirA = (segB[i] - segA[i]).normalized;
                    Vector2 rightA = new Vector2(dirA.y, -dirA.x);
                    float cornerDist = Mathf.Max(segWidth[i], segWidth[j]) * 0.5f + 1.4f;
                    Vector2 polePos = hit + rightA * cornerDist - dirA * (cornerDist * 0.65f);

                    if (!inst.IsGroundFootprintClear(new Vector3(polePos.x, 0f, polePos.y), 1.4f)) continue;
                    if (IsNearAnyPad(polePos, pads, 15f)) continue;

                    Vector2 armDir = (hit - polePos).normalized;
                    int phase = (trafficLightsPlaced % 3 == 0) ? 0 : (trafficLightsPlaced % 3 == 1 ? 2 : 1);

                    float poleGroundY = inst.SampleGroundHeightLocal(polePos.x, polePos.y);
                    OsmPolygonUtils.AppendTrafficLightGantry(
                        metalBuilder, housingBuilder, redBuilder, amberBuilder, greenBuilder, colliderBuilder,
                        new Vector3(polePos.x, poleGroundY - 0.12f, polePos.y), armDir, phase);

                    outCylinders.Add(new OsmObstacleCylinderData
                    {
                        x = polePos.x, z = polePos.y, radius = 0.65f, baseY = poleGroundY, topY = poleGroundY + 6.7f
                    });
                    intersections.Add(hit);
                    placedPoles.Add(polePos);
                    trafficLightsPlaced++;
                    count++;
                }
            }

            // B. Boulevard Streetlight Poles along major/secondary roads (up to 92 poles)
            int streetlightsPlaced = 0;
            for (int r = 0; r < data.roads.Count && streetlightsPlaced < 92; r++)
            {
                OsmRoadData rd = data.roads[r];
                if (rd.isBridge || rd.width < 7.0f || rd.points == null || rd.points.Count < 2) continue;

                float accum = 16f;
                int sideToggle = r % 2 == 0 ? 1 : -1;
                for (int k = 0; k < rd.points.Count - 1 && streetlightsPlaced < 92; k++)
                {
                    Vector2 a = rd.points[k].ToVector2();
                    Vector2 b = rd.points[k + 1].ToVector2();
                    Vector2 d = b - a;
                    float len = d.magnitude;
                    if (len < 4f) continue;
                    Vector2 dir = d / len;
                    Vector2 right = new Vector2(dir.y, -dir.x);

                    float pos = 0f;
                    while (pos < len && streetlightsPlaced < 92)
                    {
                        float step = Mathf.Min(36f - accum, len - pos);
                        pos += step;
                        accum += step;
                        if (accum >= 35.9f)
                        {
                            accum = 0f;
                            sideToggle = -sideToggle;
                            Vector2 c = a + dir * pos;
                            Vector2 polePos = c + right * (sideToggle * (rd.width * 0.5f + 1.15f));
                            if (Mathf.Abs(polePos.x) > arenaHalf - 8f || Mathf.Abs(polePos.y) > arenaHalf - 8f) continue;
                            if (IsNearAnyPad(polePos, pads, 15f)) continue;
                            if (!inst.IsGroundFootprintClear(new Vector3(polePos.x, 0f, polePos.y), 1.2f)) continue;

                            bool dup = false;
                            for (int m = 0; m < placedPoles.Count; m++)
                            {
                                if ((placedPoles[m] - polePos).sqrMagnitude < 16f * 16f) { dup = true; break; }
                            }
                            if (dup) continue;

                            float poleGroundY = inst.SampleGroundHeightLocal(polePos.x, polePos.y);
                            OsmPolygonUtils.AppendStreetlightPole(
                                metalBuilder, lampBuilder, colliderBuilder,
                                new Vector3(polePos.x, poleGroundY - 0.12f, polePos.y), -right * sideToggle, poleH: 7.6f);

                            outCylinders.Add(new OsmObstacleCylinderData
                            {
                                x = polePos.x, z = polePos.y, radius = 0.55f, baseY = poleGroundY, topY = poleGroundY + 8.0f
                            });
                            placedPoles.Add(polePos);
                            streetlightsPlaced++;
                            count++;
                        }
                    }
                }
            }

            return count;
        }

        private static int BuildOverheadCables(
            OsmDistrictJson data,
            List<BuildingAnchor> buildings,
            OsmDistrictInstance inst,
            List<Vector2> pads,
            float arenaHalf,
            OsmPolygonUtils.MeshBuilder metalBuilder,
            OsmPolygonUtils.MeshBuilder cableBuilder,
            OsmPolygonUtils.MeshBuilder colliderBuilder,
            List<OsmObstacleCylinderData> outCylinders,
            List<OsmCableSpanData> outCables,
            System.Random rng)
        {
            int spans = 0;

            // A. Railway & Tram Overhead Catenary Wires + Portal Gantries (surface tracks inside playable arena)
            if (data.railways != null)
            {
                for (int r = 0; r < data.railways.Count && spans < 20; r++)
                {
                    OsmRailData rl = data.railways[r];
                    if (rl.isBridge || rl.points == null || rl.points.Count < 2) continue;

                    Vector3? prevPortalCenter = null;
                    float accum = 44f;
                    for (int k = 0; k < rl.points.Count - 1 && spans < 20; k++)
                    {
                        Vector2 a = rl.points[k].ToVector2();
                        Vector2 b = rl.points[k + 1].ToVector2();
                        Vector2 d = b - a;
                        float len = d.magnitude;
                        if (len < 3f) continue;
                        Vector2 dir = d / len;
                        Vector2 right = new Vector2(dir.y, -dir.x);

                        float pos = 0f;
                        while (pos < len && spans < 20)
                        {
                            float step = Mathf.Min(48f - accum, len - pos);
                            pos += step;
                            accum += step;
                            if (accum >= 47.9f)
                            {
                                accum = 0f;
                                Vector2 c = a + dir * pos;
                                if (Mathf.Abs(c.x) > arenaHalf - 12f || Mathf.Abs(c.y) > arenaHalf - 12f)
                                {
                                    prevPortalCenter = null;
                                    continue;
                                }
                                if (IsNearAnyPad(c, pads, 18f))
                                {
                                    prevPortalCenter = null;
                                    continue;
                                }

                                float halfSpan = Mathf.Clamp(rl.width * 0.5f + 1.4f, 3.2f, 5.2f);
                                Vector3 footL = new Vector3(c.x - right.x * halfSpan, 0f, c.y - right.y * halfSpan);
                                Vector3 footR = new Vector3(c.x + right.x * halfSpan, 0f, c.y + right.y * halfSpan);
                                if (!inst.IsGroundFootprintClear(footL, 1.0f) || !inst.IsGroundFootprintClear(footR, 1.0f))
                                {
                                    prevPortalCenter = null;
                                    continue;
                                }

                                float gY = inst.SampleGroundHeightLocal(c.x, c.y);
                                float gL = inst.SampleGroundHeightLocal(footL.x, footL.z);
                                float gR = inst.SampleGroundHeightLocal(footR.x, footR.z);
                                float portalBaseY = Mathf.Min(gY, Mathf.Min(gL, gR)) - 0.25f;
                                float portalH = (gY + 8.2f) - portalBaseY;

                                OsmPolygonUtils.AppendRailCatenaryPortal(metalBuilder, colliderBuilder, new Vector3(c.x, portalBaseY, c.y), right, halfSpan, portalH);
                                outCylinders.Add(new OsmObstacleCylinderData { x = footL.x, z = footL.z, radius = 0.5f, baseY = portalBaseY, topY = gY + 8.4f });
                                outCylinders.Add(new OsmObstacleCylinderData { x = footR.x, z = footR.z, radius = 0.5f, baseY = portalBaseY, topY = gY + 8.4f });

                                Vector3 curWire = new Vector3(c.x, gY + 7.6f, c.y);
                                if (prevPortalCenter.HasValue && Vector3.Distance(prevPortalCenter.Value, curWire) <= 58f)
                                {
                                    // Upper catenary messenger + lower contact wire
                                    OsmPolygonUtils.AppendCatenaryCable(cableBuilder, colliderBuilder, prevPortalCenter.Value, curWire, sag: 0.75f, segments: 6, visualRadius: 0.055f, colliderRadius: 0.24f);
                                    OsmPolygonUtils.AppendCatenaryCable(cableBuilder, null, prevPortalCenter.Value - Vector3.up * 0.95f, curWire - Vector3.up * 0.95f, sag: 0.12f, segments: 5, visualRadius: 0.045f, colliderRadius: 0f);
                                    outCables.Add(new OsmCableSpanData { a = prevPortalCenter.Value, b = curWire, sag = 0.95f });
                                    spans++;
                                }
                                prevPortalCenter = curWire;
                            }
                        }
                    }
                }
            }

            // B. Cross-Street Rooftop Utility / Power Span Cables between opposing buildings (11m-32m tall!)
            var cableMidpoints = new List<Vector2>();
            int crossStreetAdded = 0;
            for (int i = 0; i < buildings.Count && crossStreetAdded < 24; i += 2)
            {
                BuildingAnchor b1 = buildings[i];
                if (b1.ownHeight < 11f || b1.ownHeight > 32f) continue;

                int bestJ = -1;
                float bestDist = 42f;
                for (int j = i + 1; j < buildings.Count; j++)
                {
                    BuildingAnchor b2 = buildings[j];
                    if (b2.ownHeight < 11f || b2.ownHeight > 32f) continue;
                    if (Mathf.Abs(b1.roofY - b2.roofY) > 8.0f) continue;

                    float d = Vector2.Distance(b1.center, b2.center);
                    if (d < 16f || d > bestDist) continue;

                    Vector2 mid = (b1.center + b2.center) * 0.5f;
                    if (IsNearAnyPad(mid, pads, 22f)) continue;
                    // Midpoint must be in open street air (not inside a building!)
                    if (!inst.IsGroundFootprintClear(new Vector3(mid.x, 0f, mid.y), 2.5f)) continue;

                    bool nearOther = false;
                    for (int m = 0; m < cableMidpoints.Count; m++)
                    {
                        if ((cableMidpoints[m] - mid).sqrMagnitude < 40f * 40f) { nearOther = true; break; }
                    }
                    if (nearOther) continue;

                    bestDist = d;
                    bestJ = j;
                }

                if (bestJ < 0) continue;
                BuildingAnchor target = buildings[bestJ];
                float wireY = Mathf.Min(b1.roofY, target.roofY) - 1.2f;
                Vector2 spanMid = (b1.center + target.center) * 0.5f;
                if (wireY - inst.SampleGroundHeightLocal(spanMid.x, spanMid.y) < 9.5f) continue;

                // Anchor near facing edges of both buildings
                Vector2 dir12 = (target.center - b1.center).normalized;
                Vector2 pA2 = FindEdgeAnchor(b1.poly, b1.center, dir12);
                Vector2 pB2 = FindEdgeAnchor(target.poly, target.center, -dir12);
                float spanLen = Vector2.Distance(pA2, pB2);
                if (spanLen < 10f || spanLen > 42f) continue;

                Vector3 pA = new Vector3(pA2.x, wireY, pA2.y);
                Vector3 pB = new Vector3(pB2.x, wireY, pB2.y);
                float sag = Mathf.Clamp(spanLen * 0.055f, 0.7f, 2.2f);

                // Twin parallel overhead utility wires (1.1m vertical separation)
                OsmPolygonUtils.AppendCatenaryCable(cableBuilder, colliderBuilder, pA, pB, sag, segments: 7, visualRadius: 0.065f, colliderRadius: 0.25f);
                OsmPolygonUtils.AppendCatenaryCable(cableBuilder, null, pA - Vector3.up * 0.9f, pB - Vector3.up * 0.9f, sag * 1.05f, segments: 7, visualRadius: 0.050f, colliderRadius: 0f);
                outCables.Add(new OsmCableSpanData { a = pA, b = pB, sag = sag + 0.9f });

                cableMidpoints.Add((pA2 + pB2) * 0.5f);
                crossStreetAdded++;
                spans++;
            }

            return spans;
        }

        private static Vector2 FindEdgeAnchor(Vector2[] poly, Vector2 center, Vector2 dir)
        {
            Vector2 best = center;
            float bestProj = -1e9f;
            for (int i = 0; i < poly.Length; i++)
            {
                float proj = Vector2.Dot(poly[i] - center, dir);
                if (proj > bestProj)
                {
                    bestProj = proj;
                    best = poly[i];
                }
            }
            return Vector2.Lerp(center, best, 0.92f);
        }

        /// <summary>
        /// Cleans OSM building footprints and resolves building vs building:part nesting:
        /// - Drops giant dummy outer envelope slabs that enclose >= 2 real sub-buildings (restoring true courtyards & articulation!)
        /// - Drops redundant buried/same-height child parts (eliminates wall & roof Z-fighting!)
        /// - Converts taller inner towers into clean setback towers starting at parent.height with a small inset
        /// - Snaps building heights to whole 3.5m floors + tiny deterministic jitter so adjacent row-houses never z-fight
        /// </summary>
        private static List<ResolvedBuilding> ResolveAndCleanBuildings(
            List<OsmBuildingData> rawBuildings,
            float arenaHalf,
            System.Func<float, float, float> sampleGroundY)
        {
            var list = new List<ResolvedBuilding>();
            if (rawBuildings == null) return list;

            for (int i = 0; i < rawBuildings.Count; i++)
            {
                OsmBuildingData b = rawBuildings[i];
                Vector2[] poly = OsmPolygonUtils.EnsureCCW(b.points);
                if (poly == null || poly.Length < 3) continue;

                float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                float cx = 0f, cz = 0f;
                float minGroundY = float.MaxValue;
                for (int k = 0; k < poly.Length; k++)
                {
                    float px = poly[k].x, pz = poly[k].y;
                    if (px < minX) minX = px;
                    if (px > maxX) maxX = px;
                    if (pz < minZ) minZ = pz;
                    if (pz > maxZ) maxZ = pz;
                    cx += px;
                    cz += pz;
                    if (sampleGroundY != null)
                    {
                        float gy = sampleGroundY(px, pz);
                        if (gy < minGroundY) minGroundY = gy;
                    }
                }
                cx /= poly.Length;
                cz /= poly.Length;
                float polyArea = Mathf.Abs(OsmPolygonUtils.SignedArea2D(poly));
                if (polyArea < 14f) continue;

                float centerGroundY = sampleGroundY != null ? sampleGroundY(cx, cz) : 0f;
                if (sampleGroundY == null || minGroundY == float.MaxValue) minGroundY = 0f;
                else if (centerGroundY < minGroundY) minGroundY = centerGroundY;

                // Parse and validate real OSM courtyard holes (role="inner" multipolygon rings)
                List<Vector2[]> cleanHoles = null;
                float holeAreaSum = 0f;
                if (b.holes != null && b.holes.Count > 0)
                {
                    for (int h = 0; h < b.holes.Count; h++)
                    {
                        Vector2[] hPoly = OsmPolygonUtils.EnsureCCW(b.holes[h].points);
                        if (hPoly == null || hPoly.Length < 3) continue;
                        float hArea = Mathf.Abs(OsmPolygonUtils.SignedArea2D(hPoly));
                        if (hArea < 4.5f || hArea >= polyArea * 0.90f) continue;

                        Vector2 hc = Vector2.zero;
                        for (int k = 0; k < hPoly.Length; k++) hc += hPoly[k];
                        hc /= hPoly.Length;
                        if (!OsmPolygonUtils.PointInPolygon2D(hc.x, hc.y, poly)) continue;

                        if (cleanHoles == null) cleanHoles = new List<Vector2[]>();
                        cleanHoles.Add(hPoly);
                        holeAreaSum += hArea;
                    }
                }
                float netArea = Mathf.Max(14f, polyArea - holeAreaSum);

                // Snap to architectural 3.5m floor modules + subtle per-building jitter to prevent coplanar z-fighting.
                // On sloped DEM terrain, bury foundation 1.5m below lowest corner so buildings never float on hillsides.
                int floors = Mathf.Max(2, Mathf.RoundToInt(b.height / 3.5f));
                float cleanHeight = floors * 3.5f + ((i % 9) - 4) * 0.025f;
                float bldgBaseY = sampleGroundY != null ? (minGroundY - 1.5f) : 0f;
                float bldgTopY = centerGroundY + cleanHeight;
                float totalExtHeight = Mathf.Max(3.5f, bldgTopY - bldgBaseY);

                list.Add(new ResolvedBuilding
                {
                    raw = b,
                    poly = poly,
                    holes = cleanHoles,
                    center = new Vector2(cx, cz),
                    minX = minX,
                    maxX = maxX,
                    minZ = minZ,
                    maxZ = maxZ,
                    area = netArea,
                    baseY = bldgBaseY,
                    height = totalExtHeight,
                    ownHeight = cleanHeight,
                    touchesPlayableArena = maxX > -arenaHalf && minX < arenaHalf && maxZ > -arenaHalf && minZ < arenaHalf,
                    skip = false,
                    origIndex = i
                });
            }

            // Sort largest footprint area first so parent blocks precede nested building:part children
            list.Sort((a, b) => b.area.CompareTo(a.area));

            // Pass 1: Detect giant dummy outer block envelopes enclosing >= 2 articulated inner building parts
            for (int p = 0; p < list.Count; p++)
            {
                ResolvedBuilding parent = list[p];
                if (parent.area < 850f) break; // Sorted descending -> done checking giant envelopes
                if (parent.holes != null && parent.holes.Count > 0) continue; // Real courtyard multipolygon blocks are never dummy envelopes

                int childCount = 0;
                float childAreaSum = 0f;
                for (int c = p + 1; c < list.Count; c++)
                {
                    ResolvedBuilding child = list[c];
                    if (child.area > parent.area * 0.85f) continue;
                    if (child.center.x < parent.minX || child.center.x > parent.maxX ||
                        child.center.y < parent.minZ || child.center.y > parent.maxZ) continue;
                    if (OsmPolygonUtils.PointInBuilding2D(child.center.x, child.center.y, parent.poly, parent.holes))
                    {
                        childCount++;
                        childAreaSum += child.area;
                    }
                }

                if (childCount >= 2 && childAreaSum >= parent.area * 0.36f)
                {
                    parent.skip = true;
                }
            }

            // Pass 2: Resolve remaining child parts inside valid kept podium parents
            for (int c = 1; c < list.Count; c++)
            {
                ResolvedBuilding child = list[c];
                if (child.skip) continue;

                for (int p = 0; p < c; p++)
                {
                    ResolvedBuilding parent = list[p];
                    if (parent.skip) continue;
                    if (parent.area < child.area * 1.15f) continue;
                    if (child.center.x < parent.minX || child.center.x > parent.maxX ||
                        child.center.y < parent.minZ || child.center.y > parent.maxZ) continue;
                    if (!OsmPolygonUtils.PointInBuilding2D(child.center.x, child.center.y, parent.poly, parent.holes)) continue;

                    float parentTop = parent.baseY + parent.height;
                    float childTop = child.baseY + child.height;
                    if (childTop <= parentTop + 1.8f)
                    {
                        // Buried or identical-height duplicate inside parent -> skip to eliminate coplanar z-fighting!
                        child.skip = true;
                    }
                    else
                    {
                        // Clean architectural setback tower rising cleanly above podium roof
                        float newBase = parentTop - 0.12f;
                        child.height = Mathf.Max(3.5f, childTop - newBase);
                        child.baseY = newBase;
                        Vector2[] inset = OsmPolygonUtils.TryInsetPolygonCCW(child.poly, 0.08f);
                        if (inset != null) child.poly = inset;
                    }
                    break;
                }
            }

            return list;
        }

        /// <summary>
        /// Builds the complete 3D road network: smooth corner-beveled asphalt decks (height-layered to eliminate
        /// intersection z-fighting), round junction discs, raised granite curbs, lane dividers, zebra crosswalks,
        /// and smooth continuous mitered elevated viaducts.
        /// </summary>
        private static int BuildSurfaceRoadsAndViaducts(
            OsmDistrictJson data,
            float arenaHalf,
            System.Func<float, float, float> sampleGroundY,
            OsmPolygonUtils.MeshBuilder roadAsphaltBuilder,
            OsmPolygonUtils.MeshBuilder roadCurbBuilder,
            OsmPolygonUtils.MeshBuilder roadMarkingsBuilder,
            OsmPolygonUtils.MeshBuilder viaductDeckBuilder,
            OsmPolygonUtils.MeshBuilder viaductConcreteBuilder,
            OsmPolygonUtils.MeshBuilder colliderBuilder,
            List<OsmViaductSpanData> viaductSpans)
        {
            int elevatedCount = 0;
            if (data.roads == null || data.roads.Count == 0) return 0;

            bool hasDem = sampleGroundY != null;
            float demLift = hasDem ? 0.045f : 0.0f;

            var surfacePolylines = new List<List<Vector2>>();
            var surfaceWidths = new List<float>();
            var surfaceMajor = new List<bool>();

            for (int i = 0; i < data.roads.Count; i++)
            {
                OsmRoadData rd = data.roads[i];
                if (rd.points == null || rd.points.Count < 2) continue;

                if (rd.isBridge && rd.elevation >= 5.0f)
                {
                    elevatedCount++;
                    OsmPolygonUtils.AppendElevatedViaduct(
                        viaductDeckBuilder, viaductConcreteBuilder, colliderBuilder,
                        rd.points, rd.width, rd.elevation, viaductSpans, arenaHalf, sampleGroundY);
                    continue;
                }

                List<Vector2> clean = OsmPolygonUtils.SanitizePolyline2D(rd.points, minStep: 1.0f, bevelDist: 2.0f);
                if (clean.Count < 2) continue;

                float width = Mathf.Clamp(rd.width, 4.8f, 18.0f);
                // Deterministic non-z-fighting road hierarchy layering above DEM terrain
                float roadY = ((rd.isMajor || width >= 11.0f) ? 0.078f : (width >= 7.2f ? 0.060f : 0.044f)) + demLift;

                // Smooth mitered world-space asphalt surface + round endcaps draped onto DEM
                OsmPolygonUtils.AppendPolylineRibbon2D(roadAsphaltBuilder, clean, width, roadY, uvLengthMeters: 10f, lateralOffset: 0f, worldSpaceUV: true, sampleGroundY: sampleGroundY);
                OsmPolygonUtils.AppendFlatDisc(roadAsphaltBuilder, clean[0], width * 0.50f, roadY - 0.002f, uvTileMeters: 10f, sides: 12, sampleGroundY: sampleGroundY);
                OsmPolygonUtils.AppendFlatDisc(roadAsphaltBuilder, clean[clean.Count - 1], width * 0.50f, roadY - 0.002f, uvTileMeters: 10f, sides: 12, sampleGroundY: sampleGroundY);

                // Crisp painted lane dashes & edge lines
                OsmPolygonUtils.AppendRoadLaneMarkings2D(roadMarkingsBuilder, clean, width, roadY + 0.018f, rd.isMajor, sampleGroundY: sampleGroundY);

                surfacePolylines.Add(clean);
                surfaceWidths.Add(width);
                surfaceMajor.Add(rd.isMajor);
            }

            // Detect real street crossings -> lay seamless round asphalt junction discs + zebra crosswalks!
            var segA = new List<Vector2>();
            var segB = new List<Vector2>();
            var segRoadIdx = new List<int>();
            var segW = new List<float>();

            for (int r = 0; r < surfacePolylines.Count; r++)
            {
                if (surfaceWidths[r] < 6.0f) continue;
                var pl = surfacePolylines[r];
                for (int k = 0; k < pl.Count - 1; k++)
                {
                    if ((pl[k + 1] - pl[k]).sqrMagnitude < 9f) continue;
                    segA.Add(pl[k]);
                    segB.Add(pl[k + 1]);
                    segRoadIdx.Add(r);
                    segW.Add(surfaceWidths[r]);
                }
            }

            var junctions = new List<Vector2>();
            var junctionRadii = new List<float>();

            for (int i = 0; i < segA.Count && junctions.Count < 160; i++)
            {
                for (int j = i + 1; j < segA.Count && junctions.Count < 160; j++)
                {
                    if (segRoadIdx[i] == segRoadIdx[j]) continue;
                    if (!OsmPolygonUtils.TrySegmentIntersect2D(segA[i], segB[i], segA[j], segB[j], out Vector2 hit))
                        continue;

                    bool near = false;
                    for (int m = 0; m < junctions.Count; m++)
                    {
                        if ((junctions[m] - hit).sqrMagnitude < 12f * 12f) { near = true; break; }
                    }
                    if (near) continue;

                    float maxW = Mathf.Max(segW[i], segW[j]);
                    float jRad = maxW * 0.62f;
                    OsmPolygonUtils.AppendFlatDisc(roadAsphaltBuilder, hit, jRad, y: 0.082f + demLift, uvTileMeters: 10f, sides: 14, sampleGroundY: sampleGroundY);

                    // Paint zebra crosswalks set cleanly back from junction center on crossing arms
                    if (maxW >= 7.5f && Mathf.Abs(hit.x) < arenaHalf && Mathf.Abs(hit.y) < arenaHalf)
                    {
                        Vector2 dirA = (segB[i] - segA[i]).normalized;
                        float offset = jRad + 1.8f;
                        OsmPolygonUtils.AppendZebraCrosswalk(roadMarkingsBuilder, hit + dirA * offset, dirA, segW[i], y: 0.098f + demLift, sampleGroundY: sampleGroundY);
                        OsmPolygonUtils.AppendZebraCrosswalk(roadMarkingsBuilder, hit - dirA * offset, dirA, segW[i], y: 0.098f + demLift, sampleGroundY: sampleGroundY);
                    }

                    junctions.Add(hit);
                    junctionRadii.Add(jRad);
                }
            }

            // Raised 3D granite curbs along street segments well outside intersections (sunk slightly into DEM slopes)
            float curbBot = hasDem ? -0.15f : 0.0f;
            float curbTop = hasDem ? 0.18f : 0.14f;
            for (int r = 0; r < surfacePolylines.Count; r++)
            {
                float w = surfaceWidths[r];
                if (w < 7.2f) continue;
                var pl = surfacePolylines[r];
                float curbOffset = w * 0.5f + 0.19f;
                for (int k = 0; k < pl.Count - 1; k++)
                {
                    Vector2 a = pl[k];
                    Vector2 b = pl[k + 1];
                    Vector2 d = b - a;
                    float len = d.magnitude;
                    if (len < 12f) continue;
                    Vector2 dir = d / len;

                    // Trim ends cleanly back from street intersections
                    float trim = Mathf.Min(w * 0.68f, len * 0.25f);
                    Vector2 ca = a + dir * trim;
                    Vector2 cb = b - dir * trim;

                    bool hitsJunction = false;
                    for (int m = 0; m < junctions.Count; m++)
                    {
                        float clearR = junctionRadii[m] + 2.5f;
                        if (OsmPolygonUtils.DistancePointToSegment2D(junctions[m].x, junctions[m].y, ca.x, ca.y, cb.x, cb.y) < clearR)
                        {
                            hitsJunction = true;
                            break;
                        }
                    }
                    if (hitsJunction) continue;

                    var curbRun = new List<Vector2>(2) { ca, cb };
                    OsmPolygonUtils.AppendExtrudedRibbonBox2D(roadCurbBuilder, curbRun, 0.36f, curbBot, curbTop, lateralOffset: -curbOffset, includeBottom: false, uvScale: 4f, sampleGroundY: sampleGroundY);
                    OsmPolygonUtils.AppendExtrudedRibbonBox2D(roadCurbBuilder, curbRun, 0.36f, curbBot, curbTop, lateralOffset: +curbOffset, includeBottom: false, uvScale: 4f, sampleGroundY: sampleGroundY);
                }
            }

            return elevatedCount;
        }

        private static List<OsmTrafficLaneData> ExtractDrivableTrafficLanes(
            OsmDistrictJson data,
            OsmDistrictInstance inst,
            List<Vector2> pads,
            float arenaHalf)
        {
            var lanes = new List<OsmTrafficLaneData>();
            if (data.roads == null) return lanes;
            float bound = arenaHalf - 5f;
            const int maxLanes = 160;

            for (int r = 0; r < data.roads.Count && lanes.Count < maxLanes; r++)
            {
                OsmRoadData rd = data.roads[r];
                if (rd.points == null || rd.points.Count < 2) continue;
                if (rd.width < 5.2f) continue;

                List<Vector2> clean = OsmPolygonUtils.SanitizePolyline2D(rd.points, minStep: 1.0f, bevelDist: 2.0f);
                if (clean.Count < 2) continue;
                if (inst.HasTerrainElevation)
                {
                    clean = OsmPolygonUtils.SubdividePolyline2D(clean, 8.0f);
                }

                float demLift = inst.HasTerrainElevation ? 0.045f : 0.0f;
                float surfaceRoadY = ((rd.isMajor || rd.width >= 11.0f) ? 0.080f : (rd.width >= 7.2f ? 0.062f : 0.046f)) + demLift;
                float yElev = (rd.isBridge && rd.elevation >= 5.0f) ? rd.elevation + 0.06f : surfaceRoadY;
                float speedLimit = rd.isMajor ? 14.5f : (rd.width >= 8.0f ? 11.5f : 8.5f);

                // Multi-lane boulevards (width >= 13m -> 4 lanes: 2 per direction), normal streets (width >= 7.2m -> 2 lanes), one-way alleys (1 lane)
                bool fourLane = rd.width >= 13.0f && !rd.isRoundabout;
                bool twoWay = rd.width >= 7.2f && !rd.isRoundabout;
                float[] offsets;
                bool[] reverses;
                if (fourLane)
                {
                    offsets = new[] { rd.width * 0.14f, rd.width * 0.34f, -rd.width * 0.14f, -rd.width * 0.34f };
                    reverses = new[] { false, false, true, true };
                }
                else if (twoWay)
                {
                    offsets = new[] { rd.width * 0.23f, -rd.width * 0.23f };
                    reverses = new[] { false, true };
                }
                else
                {
                    offsets = new[] { 0f };
                    reverses = new[] { false };
                }

                for (int dIdx = 0; dIdx < offsets.Length && lanes.Count < maxLanes; dIdx++)
                {
                    bool reverse = reverses[dIdx];
                    float latOffset = offsets[dIdx];

                    var pts = new List<Vector3>(clean.Count);
                    int n = clean.Count;
                    for (int k = 0; k < n; k++)
                    {
                        int idx = reverse ? (n - 1 - k) : k;
                        int idxPrev = reverse ? Mathf.Min(n - 1, idx + 1) : Mathf.Max(0, idx - 1);
                        int idxNext = reverse ? Mathf.Max(0, idx - 1) : Mathf.Min(n - 1, idx + 1);

                        Vector2 cur = clean[idx];
                        Vector2 tangent = clean[idxNext] - clean[idxPrev];
                        if (tangent.sqrMagnitude < 1e-4f) tangent = Vector2.right;
                        else tangent.Normalize();
                        Vector2 right = new Vector2(tangent.y, -tangent.x);

                        // Right-hand driving: tangent already points along travel direction, so +right is always the driver's right side
                        Vector2 shifted = cur + right * Mathf.Abs(latOffset);

                        if (Mathf.Abs(shifted.x) > bound || Mathf.Abs(shifted.y) > bound)
                        {
                            FlushLaneRunIfLongEnough(pts, speedLimit, rd.width * 0.35f, rd.isMajor, lanes);
                            pts.Clear();
                            continue;
                        }

                        // Keep lanes strictly outside buildings & protected Helipad plazas
                        bool blocked = IsNearAnyPad(shifted, pads, 11.0f) ||
                                       (!rd.isBridge && !inst.IsGroundFootprintClear(new Vector3(shifted.x, 0f, shifted.y), 1.35f));
                        if (blocked)
                        {
                            FlushLaneRunIfLongEnough(pts, speedLimit, rd.width * 0.35f, rd.isMajor, lanes);
                            pts.Clear();
                            continue;
                        }

                        float groundY = inst.SampleGroundHeightLocal(shifted.x, shifted.y);
                        pts.Add(new Vector3(shifted.x, groundY + yElev, shifted.y));
                    }

                    FlushLaneRunIfLongEnough(pts, speedLimit, rd.width * 0.35f, rd.isMajor, lanes);
                }
            }

            // Sort longest major boulevards first so dense streams prioritize main arterial streets
            lanes.Sort((a, b) => (b.isMajor ? b.totalLength * 1.4f : b.totalLength).CompareTo(a.isMajor ? a.totalLength * 1.4f : a.totalLength));
            return lanes;
        }

        private static void FlushLaneRunIfLongEnough(
            List<Vector3> pts,
            float speedLimit,
            float laneWidth,
            bool isMajor,
            List<OsmTrafficLaneData> outLanes)
        {
            if (pts.Count < 2) return;
            float len = 0f;
            for (int i = 0; i < pts.Count - 1; i++)
            {
                len += Vector3.Distance(pts[i], pts[i + 1]);
            }
            if (len < 22f) return;

            outLanes.Add(new OsmTrafficLaneData
            {
                points = pts.ToArray(),
                totalLength = len,
                speedLimit = speedLimit,
                laneWidth = laneWidth,
                isMajor = isMajor
            });
        }

        private static void AttachSingleMeshIfNonEmpty(string districtId, string partName, Transform parent, OsmPolygonUtils.MeshBuilder builder, Material mat, bool tangents)
        {
            if (!builder.HasGeometry) return;
            Mesh mesh = SaveMeshAsset($"{OsmMeshesDir}/{districtId}_{partName}.asset", builder.ToMesh($"{districtId}_{partName}", twoSubmeshes: false, calculateTangents: tangents));
            AttachMeshRenderer(partName, parent, mesh, new[] { mat });
        }

        private static void AttachMeshRenderer(string name, Transform parent, Mesh mesh, Material[] mats)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterials = mats;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
            mr.receiveShadows = true;
        }

        private static Mesh SaveMeshAsset(string assetPath, Mesh mesh)
        {
            Mesh existing = AssetDatabase.LoadAssetAtPath<Mesh>(assetPath);
            if (existing != null) AssetDatabase.DeleteAsset(assetPath);
            AssetDatabase.CreateAsset(mesh, assetPath);
            return AssetDatabase.LoadAssetAtPath<Mesh>(assetPath);
        }
    }
}
#endif
