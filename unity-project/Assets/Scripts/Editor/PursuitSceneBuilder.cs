#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Unity.InferenceEngine;
using Unity.MLAgents;
using Unity.MLAgents.Actuators;
using Unity.MLAgents.Policies;
using Unity.MLAgents.Sensors;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using RLSwarm.Agents;
using RLSwarm.Arena;
using RLSwarm.Drones;
using RLSwarm.Utils;

namespace RLSwarm.Editor
{
    /// <summary>
    /// One-click URP 17 (Linear + ACES + SSAO + TAA + 4K Shadows) real OpenStreetMap satellite-aligned city builder,
    /// matte carbon-fiber 1:1 (0.68m) C-UAS drone prefab builder, Training/Demo scene generator,
    /// and Cesium for Unity Google Photorealistic 3D Tiles showcase builder.
    /// Menu: RL-Swarm -> 0..5
    /// </summary>
    public static class PursuitSceneBuilder
    {
        private const string PrefabsDir = "Assets/Prefabs";
        private const string MaterialsDir = "Assets/Materials";
        private const string MeshesDir = "Assets/Meshes";
        private const string ModelsDir = "Assets/Models";
        private const string ScenesDir = "Assets/Scenes";
        private const string TrainingScenePath = ScenesDir + "/PursuitTraining.unity";
        private const string DemoScenePath = ScenesDir + "/PursuitDemo.unity";
        private const string CesiumShowcaseScenePath = ScenesDir + "/PursuitShowcase_Cesium.unity";

        private const string ObstacleLayerName = "Obstacle";
        private const string DroneLayerName = "Drone";

        private static readonly string[] RequiredTags =
        {
            "Building",
            "ArenaWall",
            "ProtectedZone",
            "HazardZone",
            "Interceptor",
            "Intruder",
            "Vehicle"
        };

        [MenuItem("RL-Swarm/0. Rebuild Real OSM Cities Only", priority = 0)]
        public static void RebuildOsmCitiesOnly()
        {
            EnsureProjectFolders();
            SetupTagsAndLayers();
            UrpGraphicsConfigurator.EnsureUrpAndRealWorldTexturesReady();
            var mats = CreateOrUpdateMaterials();
            var prefabs = OsmDistrictAssetBuilder.BuildAllDistrictPrefabs(BuildOsmPalette(mats), GetObstacleLayer());
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Debug.Log($"[RL-Swarm] Rebuilt {prefabs.Count} satellite-aligned photorealistic OSM city prefabs.");
        }

        [MenuItem("RL-Swarm/1. Setup URP, PBR Materials, Drones & OSM Cities", priority = 1)]
        public static void SetupTagsLayersAndPrefabs()
        {
            EnsureProjectFolders();
            SetupTagsAndLayers();
            UrpGraphicsConfigurator.EnsureUrpAndRealWorldTexturesReady();
            var mats = CreateOrUpdateMaterials();
            BuildDronePrefab(isIntruder: false, mats);
            BuildDronePrefab(isIntruder: true, mats);
            var prefabs = OsmDistrictAssetBuilder.BuildAllDistrictPrefabs(BuildOsmPalette(mats), GetObstacleLayer());
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Debug.Log($"[RL-Swarm] URP (Linear+ACES+SSAO), Poly Haven PBR Materials, 0.68m Carbon C-UAS Drones & {prefabs.Count} Real OSM+DEM Cities ready.");
        }

        [MenuItem("RL-Swarm/2. Build Training Scene (16 Arenas)", priority = 2)]
        public static void BuildTrainingScene()
        {
            BuildTrainingSceneInternal(null);
        }

        private static void BuildTrainingSceneInternal(List<GameObject> prebuiltOsmPrefabs)
        {
            EnsureProjectFolders();
            SetupTagsAndLayers();
            UrpGraphicsConfigurator.EnsureUrpAndRealWorldTexturesReady();
            var mats = CreateOrUpdateMaterials();
            GameObject interceptorPrefab = BuildDronePrefab(isIntruder: false, mats);
            GameObject intruderPrefab = BuildDronePrefab(isIntruder: true, mats);
            List<GameObject> osmPrefabs = prebuiltOsmPrefabs ?? OsmDistrictAssetBuilder.BuildAllDistrictPrefabs(BuildOsmPalette(mats), GetObstacleLayer());

            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            GameObject root = new GameObject("TrainingArenas");
            const int cols = 4;
            const int rows = 4;
            const float spacing = 940f; // > 760m city span + 180m LiDAR buffer so parallel training arenas never see each other

            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    int idx = r * cols + c;
                    Vector3 pos = new Vector3(
                        (c - (cols - 1) * 0.5f) * spacing,
                        0f,
                        (r - (rows - 1) * 0.5f) * spacing
                    );
                    BuildArenaInstance(
                        $"PursuitArena_{idx:D2}",
                        pos,
                        root.transform,
                        interceptorPrefab,
                        intruderPrefab,
                        osmPrefabs,
                        mats,
                        withVisualIntelLines: false,
                        withDemoEnvironment: false,
                        initialActiveCityIdx: idx % Mathf.Max(1, osmPrefabs.Count),
                        forCesiumPhotogrammetry: false
                    );
                }
            }

            Camera cam = Camera.main;
            if (cam != null)
            {
                cam.transform.position = new Vector3(0f, 1150f, -1650f);
                cam.transform.LookAt(new Vector3(0f, 30f, 0f));
                cam.farClipPlane = 7000f;
            }
            UrpGraphicsConfigurator.ConfigureDefenseDaylightScene(cam, isDemoShowcase: false, Vector3.zero);

            EditorSceneManager.SaveScene(scene, TrainingScenePath);
            AddSceneToBuildSettings(TrainingScenePath, makeFirst: true);
            AssetDatabase.SaveAssets();
            Debug.Log($"[RL-Swarm] Training scene (16 arenas x {osmPrefabs.Count} real OSM cities) saved to {TrainingScenePath}");
        }

        [MenuItem("RL-Swarm/3. Build Demo Scene (Offline Real Satellite + PBR)", priority = 3)]
        public static void BuildDemoScene()
        {
            BuildDemoSceneInternal(null);
        }

        private static void BuildDemoSceneInternal(List<GameObject> prebuiltOsmPrefabs)
        {
            EnsureProjectFolders();
            SetupTagsAndLayers();
            UrpGraphicsConfigurator.EnsureUrpAndRealWorldTexturesReady();
            var mats = CreateOrUpdateMaterials();
            GameObject interceptorPrefab = BuildDronePrefab(isIntruder: false, mats);
            GameObject intruderPrefab = BuildDronePrefab(isIntruder: true, mats);
            List<GameObject> osmPrefabs = prebuiltOsmPrefabs ?? OsmDistrictAssetBuilder.BuildAllDistrictPrefabs(BuildOsmPalette(mats), GetObstacleLayer());

            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            GameObject root = new GameObject("DemoRoot");
            PursuitArenaManager arena = BuildArenaInstance(
                "PursuitArena_Demo",
                Vector3.zero,
                root.transform,
                interceptorPrefab,
                intruderPrefab,
                osmPrefabs,
                mats,
                withVisualIntelLines: true,
                withDemoEnvironment: true,
                initialActiveCityIdx: 0,
                forCesiumPhotogrammetry: false
            );
            ApplyShowcaseArenaDefaults(arena);

            Camera cam = ConfigureShowcaseCamera(arena);
            UrpGraphicsConfigurator.ConfigureDefenseDaylightScene(cam, isDemoShowcase: true, Vector3.zero);

            EditorSceneManager.SaveScene(scene, DemoScenePath);
            AddSceneToBuildSettings(DemoScenePath, makeFirst: false);
            AssetDatabase.SaveAssets();
            Debug.Log($"[RL-Swarm] Photorealistic C-UAS Demo saved to {DemoScenePath}. Press [N] next city, [1-4] cameras, [T] tracks, [U] clean footage.");
        }

        [MenuItem("RL-Swarm/4. Build Linux Training Executable", priority = 4)]
        public static void BuildLinuxTrainingExecutable()
        {
            if (!File.Exists(TrainingScenePath))
            {
                BuildTrainingScene();
            }

            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, "..", ".."));
            string buildDir = Path.Combine(projectRoot, "builds", "linux");
            Directory.CreateDirectory(buildDir);
            string exePath = Path.Combine(buildDir, "pursuit_env.x86_64");

            var options = new BuildPlayerOptions
            {
                scenes = new[] { TrainingScenePath },
                locationPathName = exePath,
                target = BuildTarget.StandaloneLinux64,
                options = BuildOptions.None
            };

            var report = BuildPipeline.BuildPlayer(options);
            if (report.summary.result == UnityEditor.Build.Reporting.BuildResult.Succeeded)
            {
                Debug.Log($"[RL-Swarm] Linux training build ready at: {exePath}");
            }
            else
            {
                Debug.LogError($"[RL-Swarm] Linux build failed: {report.summary.result}");
            }
        }

        [MenuItem("RL-Swarm/5. Build Cesium Real-World Photogrammetry Showcase (Google 3D Tiles)", priority = 5)]
        public static void BuildCesiumPhotogrammetryShowcaseScene()
        {
            BuildCesiumPhotogrammetryShowcaseSceneInternal(null);
        }

        private static void BuildCesiumPhotogrammetryShowcaseSceneInternal(List<GameObject> prebuiltOsmPrefabs)
        {
            EnsureProjectFolders();
            SetupTagsAndLayers();
            UrpGraphicsConfigurator.EnsureUrpAndRealWorldTexturesReady();
            var mats = CreateOrUpdateMaterials();
            GameObject interceptorPrefab = BuildDronePrefab(isIntruder: false, mats);
            GameObject intruderPrefab = BuildDronePrefab(isIntruder: true, mats);
            List<GameObject> osmPrefabs = prebuiltOsmPrefabs ?? OsmDistrictAssetBuilder.BuildAllDistrictPrefabs(BuildOsmPalette(mats), GetObstacleLayer());

            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            // 1. Create CesiumGeoreference root + Google Photorealistic 3D Tileset (Ion Asset ID 2275207)
            GameObject cesiumRoot = new GameObject("CesiumGeoreference");
            var cityCtrl = cesiumRoot.AddComponent<CesiumRealCityController>();

            Type geoType = CesiumRealCityController.FindType("CesiumForUnity.CesiumGeoreference");
            Type tilesetType = CesiumRealCityController.FindType("CesiumForUnity.Cesium3DTileset");

            if (geoType != null && tilesetType != null)
            {
                Component geoComp = cesiumRoot.AddComponent(geoType);
                cityCtrl.cesiumGeoreference = geoComp;

                // Default origin: Madrid Atocha (40.4024, -3.6888, WGS84 ellipsoid height 660m)
                MethodInfo setOrigin = geoType.GetMethod(
                    "SetOriginLongitudeLatitudeHeight",
                    BindingFlags.Public | BindingFlags.Instance,
                    null,
                    new[] { typeof(double), typeof(double), typeof(double) },
                    null);
                setOrigin?.Invoke(geoComp, new object[] { -3.6888, 40.4024, 660.0 });

                GameObject tilesetGo = new GameObject("GooglePhotorealistic3DTiles");
                tilesetGo.transform.SetParent(cesiumRoot.transform, false);
                int obstacleLayer = GetObstacleLayer();
                if (obstacleLayer >= 0) tilesetGo.layer = obstacleLayer;

                Component tilesetComp = tilesetGo.AddComponent(tilesetType);
                CesiumRealCityController.SetProperty(tilesetType, tilesetComp, "ionAssetID", 2275207L);
                CesiumRealCityController.SetProperty(tilesetType, tilesetComp, "createPhysicsMeshes", true);
                CesiumRealCityController.SetProperty(tilesetType, tilesetComp, "showCreditsOnScreen", true);
                CesiumRealCityController.SetProperty(tilesetType, tilesetComp, "maximumScreenSpaceError", 16.0f);
                cityCtrl.cesiumTileset = tilesetComp;
            }
            else
            {
                Debug.LogWarning("[RL-Swarm] Cesium for Unity package not yet loaded. Wait for Unity Package Manager to finish resolving com.cesium.unity, then re-run Menu 5.");
            }

            // 2. Attach PursuitArenaManager using hidden OSM analytical footprints (for 100% collision-free spawns)
            //    while Google Photorealistic 3D Tiles render the real photographed world!
            PursuitArenaManager arena = BuildArenaInstance(
                "PursuitArena_CesiumShowcase",
                Vector3.zero,
                cesiumRoot.transform,
                interceptorPrefab,
                intruderPrefab,
                osmPrefabs,
                mats,
                withVisualIntelLines: true,
                withDemoEnvironment: false,
                initialActiveCityIdx: 0,
                forCesiumPhotogrammetry: true
            );
            ApplyShowcaseArenaDefaults(arena);
            arena.hideOsmVisualMeshes = true;
            arena.defaultNumVehicles = 0;
            cityCtrl.targetArena = arena;

            Camera cam = ConfigureShowcaseCamera(arena);
            if (cam != null) cam.farClipPlane = 2200f;
            UrpGraphicsConfigurator.ConfigureDefenseDaylightScene(cam, isDemoShowcase: true, Vector3.zero);

            EditorSceneManager.SaveScene(scene, CesiumShowcaseScenePath);
            AddSceneToBuildSettings(CesiumShowcaseScenePath, makeFirst: false);
            AssetDatabase.SaveAssets();
            Debug.Log($"[RL-Swarm] Cesium Real-World Photogrammetry Showcase saved to {CesiumShowcaseScenePath}. Connect Cesium ion via menu Cesium -> Cesium, then press Play!");
        }

        private static void ApplyShowcaseArenaDefaults(PursuitArenaManager arena)
        {
            arena.defaultNumBuildings = 44;
            arena.defaultNumBridgesAndTunnels = 10;
            arena.defaultNumHazardZones = 4;
            arena.defaultNumTargetZones = 2;
            arena.defaultWindStrength = 3.5f;
            arena.defaultSpawnDistanceScale = 1.0f;
            arena.defaultCaptureRadius = 3.8f;
            arena.defaultIntruderSpeedRatio = 0.76f;
            arena.defaultShapingWeight = 0.0f;
            arena.defaultOcclusionEnabled = 1f;
            arena.defaultBlindStart = 1f;
            arena.defaultSensorNoiseScale = 1.0f;
            arena.defaultNumVehicles = 88;
            arena.defaultSimToRealScale = 1.0f;
        }

        private static Camera ConfigureShowcaseCamera(PursuitArenaManager arena)
        {
            Camera cam = Camera.main;
            if (cam != null)
            {
                cam.transform.position = new Vector3(310f, 175f, -300f);
                cam.transform.LookAt(new Vector3(0f, 26f, 0f));
                cam.farClipPlane = 3800f;
                cam.fieldOfView = 52f;
                var spectator = cam.gameObject.AddComponent<SpectatorCamera>();
                spectator.targetArena = arena;
                spectator.orbitRadius = 355f;
                spectator.orbitHeight = 165f;

                var hud = cam.gameObject.AddComponent<DemoHudOverlay>();
                hud.targetArena = arena;
            }
            return cam;
        }

        private static PursuitArenaManager BuildArenaInstance(
            string name,
            Vector3 position,
            Transform parent,
            GameObject interceptorPrefab,
            GameObject intruderPrefab,
            List<GameObject> osmPrefabs,
            ArenaMaterials mats,
            bool withVisualIntelLines,
            bool withDemoEnvironment,
            int initialActiveCityIdx,
            bool forCesiumPhotogrammetry)
        {
            GameObject arenaGo = new GameObject(name);
            arenaGo.transform.SetParent(parent, false);
            arenaGo.transform.position = position;

            var manager = arenaGo.AddComponent<PursuitArenaManager>();
            var city = arenaGo.AddComponent<ProceduralCityGenerator>();
            city.buildingMaterial = mats.facadeGlass;
            city.facadeMaterials = new[] { mats.facadeGlass, mats.facadeConcrete, mats.facadeDark, mats.facadeBrick };
            city.roofMaterial = mats.roofFallback;
            city.parapetMaterial = mats.concreteStructure;
            city.bridgeMaterial = mats.facadeGlass;
            city.rooftopMetalMaterial = mats.darkMetal;
            city.aviationBeaconMaterial = mats.aviationBeacon;
            manager.cityGenerator = city;

            var effects = arenaGo.AddComponent<ArenaEnvironmentEffects>();
            effects.hazardMaterial = mats.hazardRing;
            effects.towerMetalMaterial = mats.darkMetal;
            effects.towerBeaconMaterial = mats.ewRadome;
            manager.environmentEffects = effects;

            var traffic = arenaGo.AddComponent<UrbanTrafficManager>();
            manager.trafficManager = traffic;
            manager.defaultNumVehicles = withDemoEnvironment ? 88 : 48;

            Vector3 size = manager.arenaSize;
            int obstacleLayer = GetObstacleLayer();

            // Attach library of 8 real OpenStreetMap cities
            manager.osmDistricts = new List<OsmDistrictInstance>();
            if (osmPrefabs != null && osmPrefabs.Count > 0)
            {
                GameObject osmRoot = new GameObject("OsmDistrictsLibrary");
                osmRoot.transform.SetParent(arenaGo.transform, false);

                for (int i = 0; i < osmPrefabs.Count; i++)
                {
                    GameObject distGo = (GameObject)PrefabUtility.InstantiatePrefab(osmPrefabs[i], osmRoot.transform);
                    distGo.transform.localPosition = Vector3.zero;
                    distGo.transform.localRotation = Quaternion.identity;

                    var inst = distGo.GetComponent<OsmDistrictInstance>();
                    if (inst != null)
                    {
                        if (!withDemoEnvironment && inst.visualPropsRoot != null)
                        {
                            inst.visualPropsRoot.SetActive(false);
                        }
                        if (forCesiumPhotogrammetry)
                        {
                            var rends = distGo.GetComponentsInChildren<Renderer>(includeInactive: true);
                            for (int r = 0; r < rends.Length; r++) rends[r].enabled = false;
                        }
                        manager.osmDistricts.Add(inst);
                    }
                    else
                    {
                        Debug.LogError($"[RL-Swarm] Prefab '{osmPrefabs[i].name}' missing OsmDistrictInstance component!");
                    }

                    distGo.SetActive(i == initialActiveCityIdx);
                }
            }

            // Open-sky architecture: NO invisible side walls, NO solid ceiling, and NO ground sector bounding box!
            // LiDAR sees true open sky/horizon; airspace limits are enforced purely by software geofence.
            // Keep only the ground safety floor (at y=-0.5m for OSM, or deep y=-25m below sloped Cesium terrain).
            float floorY = forCesiumPhotogrammetry ? -25.0f : -0.5f;
            float floorSpan = Mathf.Max(size.x, OsmPolygonUtils.OrthoSpanMeters);
            CreateBoundaryPlane("Floor", arenaGo.transform, new Vector3(0f, floorY, 0f), new Vector3(floorSpan, 1f, floorSpan), mats.outskirtsFloor, obstacleLayer, visible: false);

            if (withDemoEnvironment && !forCesiumPhotogrammetry)
            {
                // Subtle distant metropolitan horizon apron outside the 760m satellite tile
                GameObject apron = GameObject.CreatePrimitive(PrimitiveType.Cube);
                apron.name = "CityHorizonApron";
                UnityEngine.Object.DestroyImmediate(apron.GetComponent<Collider>());
                apron.transform.SetParent(arenaGo.transform, false);
                apron.transform.localPosition = new Vector3(0f, -0.35f, 0f);
                apron.transform.localScale = new Vector3(3600f, 0.2f, 3600f);
                apron.GetComponent<Renderer>().sharedMaterial = mats.outskirtsFloor;
            }

            // Pool of 3 grounded Helipad Protected Target Zones (clean concrete pad + discreet ground C2 perimeter ring; invisible SphereCollider trigger)
            manager.targetZoneTransforms = new List<Transform>();
            for (int z = 0; z < 3; z++)
            {
                GameObject zoneRoot = new GameObject($"ProtectedZone_{z}");
                zoneRoot.transform.SetParent(arenaGo.transform, false);
                zoneRoot.transform.localPosition = new Vector3((z - 1) * 52f, 0f, 0f);

                GameObject pad = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                pad.name = "HelipadDeck";
                UnityEngine.Object.DestroyImmediate(pad.GetComponent<Collider>());
                pad.transform.SetParent(zoneRoot.transform, false);
                pad.transform.localPosition = new Vector3(0f, -0.25f, 0f);
                pad.transform.localScale = new Vector3(manager.protectedZoneRadius * 1.90f, 0.35f, manager.protectedZoneRadius * 1.90f);
                pad.GetComponent<Renderer>().sharedMaterial = mats.helipad;

                CreateGroundCircleRing("ProtectedPerimeterRing", zoneRoot.transform, manager.protectedZoneRadius, y: 0.22f, width: 0.26f, mats.protectedRing);

                GameObject dome = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                dome.name = "ZoneDome";
                dome.tag = "ProtectedZone";
                dome.transform.SetParent(zoneRoot.transform, false);
                dome.transform.localPosition = new Vector3(0f, manager.protectedZoneCenterHeight, 0f);
                dome.transform.localScale = Vector3.one * (manager.protectedZoneRadius * 2f);
                dome.GetComponent<Collider>().isTrigger = true;
                // Disable glowing neon bubble renderer (keep trigger collider & tag intact for physics/sensors)
                dome.GetComponent<Renderer>().enabled = false;

                manager.targetZoneTransforms.Add(zoneRoot.transform);
            }

            if (withVisualIntelLines)
            {
                GameObject ghost = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                ghost.name = "LastKnownIntruderGhost";
                UnityEngine.Object.DestroyImmediate(ghost.GetComponent<Collider>());
                ghost.transform.SetParent(arenaGo.transform, false);
                ghost.transform.localScale = Vector3.one * 1.15f;
                ghost.GetComponent<Renderer>().sharedMaterial = mats.ghost;
                ghost.SetActive(false);
                manager.lastKnownGhostMarker = ghost.transform;

                manager.radioLinkLine = CreateIntelLine("RadioLinkLine", arenaGo.transform, mats.radioLine, width: 0.07f);
                manager.targetLockLine = CreateIntelLine("TargetLockLine", arenaGo.transform, mats.lockLine, width: 0.09f);
            }

            // Instantiate 1 Intruder + 3 Interceptors (0.68m real-scale matte carbon C-UAS quadrotors)
            GameObject intruderGo = (GameObject)PrefabUtility.InstantiatePrefab(intruderPrefab, arenaGo.transform);
            intruderGo.name = "IntruderDrone";
            intruderGo.transform.localPosition = new Vector3(225f, 24f, 0f);
            var intruderAgent = intruderGo.GetComponent<IntruderAgent>();
            intruderAgent.arena = manager;
            manager.intruderAgent = intruderAgent;

            manager.interceptorAgents = new List<InterceptorAgent>();
            for (int i = 0; i < 4; i++)
            {
                GameObject interGo = (GameObject)PrefabUtility.InstantiatePrefab(interceptorPrefab, arenaGo.transform);
                interGo.name = $"InterceptorDrone_{i + 1}";
                float ang = i * 90f * Mathf.Deg2Rad;
                interGo.transform.localPosition = new Vector3(Mathf.Cos(ang) * 42f, 24f, Mathf.Sin(ang) * 42f);
                var interAgent = interGo.GetComponent<InterceptorAgent>();
                interAgent.arena = manager;
                manager.interceptorAgents.Add(interAgent);
            }

            return manager;
        }

        private static OsmDistrictAssetBuilder.OsmMaterialPalette BuildOsmPalette(ArenaMaterials mats)
        {
            return new OsmDistrictAssetBuilder.OsmMaterialPalette
            {
                facades = new[]
                {
                    mats.facadeGlass,
                    mats.facadeConcrete,
                    mats.facadeDark,
                    mats.facadeBrick,
                    mats.facadeWarmPlaster,
                    mats.facadeLightPrecast,
                },
                roofFallback = mats.roofFallback,
                roofTerracotta = mats.roofTerracotta,
                groundPavement = mats.groundPavement,
                parkGrass = mats.parkGrass,
                roadAsphalt = mats.roadAsphalt,
                roadCurb = mats.roadCurb,
                roadMarkings = mats.roadMarkings,
                concreteStructure = mats.concreteStructure,
                railBallast = mats.railBallast,
                railSteel = mats.railSteel,
                water = mats.water,
                darkMetal = mats.darkMetal,
                lightMetal = mats.lightMetal,
                antennaWhite = mats.antennaWhite,
                cableMat = mats.cableMat,
                treeBark = mats.treeBark,
                treeFoliage = mats.treeFoliage,
                streetLampGlow = mats.streetLampGlow,
                trafficRed = mats.trafficRed,
                trafficAmber = mats.trafficAmber,
                trafficGreen = mats.trafficGreen,
                aviationBeacon = mats.aviationBeacon,
            };
        }

        private static int GetObstacleLayer()
        {
            int obstacleLayer = LayerMask.NameToLayer(ObstacleLayerName);
            return obstacleLayer < 0 ? 0 : obstacleLayer;
        }


        private static void CreateGroundCircleRing(string name, Transform parent, float radius, float y, float width, Material mat)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var lr = go.AddComponent<LineRenderer>();
            lr.useWorldSpace = false;
            lr.loop = true;
            lr.startWidth = width;
            lr.endWidth = width;
            lr.shadowCastingMode = ShadowCastingMode.Off;
            lr.receiveShadows = false;
            lr.sharedMaterial = mat;

            const int segs = 48;
            lr.positionCount = segs;
            for (int i = 0; i < segs; i++)
            {
                float a = (i / (float)segs) * Mathf.PI * 2f;
                lr.SetPosition(i, new Vector3(Mathf.Cos(a) * radius, y, Mathf.Sin(a) * radius));
            }
        }

        private static GameObject CreateVisualPrimitive(
            PrimitiveType type,
            string name,
            Transform parent,
            Vector3 localPos,
            Vector3 scale,
            Material mat)
        {
            GameObject go = GameObject.CreatePrimitive(type);
            go.name = name;
            UnityEngine.Object.DestroyImmediate(go.GetComponent<Collider>());
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = scale;
            if (mat != null) go.GetComponent<Renderer>().sharedMaterial = mat;
            return go;
        }

        private static LineRenderer CreateIntelLine(string name, Transform parent, Material mat, float width)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var lr = go.AddComponent<LineRenderer>();
            lr.useWorldSpace = true;
            lr.startWidth = width;
            lr.endWidth = width;
            lr.shadowCastingMode = ShadowCastingMode.Off;
            lr.receiveShadows = false;
            lr.sharedMaterial = mat;
            lr.enabled = false;
            return lr;
        }

        /// <summary>
        /// Matte carbon-fiber 1:1 tactical C-UAS quadrotor prefab (~0.68m tip-to-tip span, 0.34m collider radius).
        /// Designed with restrained military NATO-style markings (no toy plastic colors).
        /// </summary>
        private static GameObject BuildDronePrefab(bool isIntruder, ArenaMaterials mats)
        {
            string prefabName = isIntruder ? "IntruderDrone" : "InterceptorDrone";
            string prefabPath = $"{PrefabsDir}/{prefabName}.prefab";

            GameObject root = new GameObject(prefabName);
            root.tag = isIntruder ? "Intruder" : "Interceptor";
            int droneLayer = LayerMask.NameToLayer(DroneLayerName);
            if (droneLayer >= 0) root.layer = droneLayer;

            var sphere = root.AddComponent<SphereCollider>();
            sphere.radius = 0.34f;

            var rb = root.AddComponent<Rigidbody>();
            rb.mass = 1.2f;
            rb.useGravity = true;
            rb.constraints = RigidbodyConstraints.FreezeRotationX | RigidbodyConstraints.FreezeRotationZ;

            var controller = root.AddComponent<DroneController>();
            controller.config = isIntruder ? DroneDynamicsConfig.DefaultIntruder : DroneDynamicsConfig.DefaultInterceptor;

            GameObject visualRoot = new GameObject("VisualRoot");
            visualRoot.transform.SetParent(root.transform, false);
            controller.visualRoot = visualRoot.transform;

            Material bodyMat = isIntruder ? mats.intruder : mats.interceptor;
            Material strobeMat = isIntruder ? mats.intruderStrobe : mats.interceptorStrobe;

            // Sleek matte carbon-fiber composite central fuselage + avionics cowling + EO/IR front turret + GPS mast
            CreateVisualPrimitive(PrimitiveType.Cube, "CarbonLowerPlate", visualRoot.transform, new Vector3(0f, -0.015f, 0f), new Vector3(0.18f, 0.025f, 0.28f), mats.carbonChassis);
            CreateVisualPrimitive(PrimitiveType.Cube, "AvionicsCore", visualRoot.transform, new Vector3(0f, 0.018f, -0.01f), new Vector3(0.15f, 0.048f, 0.24f), mats.darkMetal);
            CreateVisualPrimitive(PrimitiveType.Cube, "TacticalIdCowling", visualRoot.transform, new Vector3(0f, 0.046f, 0.005f), new Vector3(0.135f, 0.020f, 0.19f), bodyMat);
            CreateVisualPrimitive(PrimitiveType.Cylinder, "GpsMast", visualRoot.transform, new Vector3(0f, 0.078f, -0.04f), new Vector3(0.012f, 0.028f, 0.012f), mats.carbonChassis);
            CreateVisualPrimitive(PrimitiveType.Cylinder, "GpsPuck", visualRoot.transform, new Vector3(0f, 0.106f, -0.04f), new Vector3(0.046f, 0.008f, 0.046f), mats.darkMetal);

            // Front EO/IR stabilized optical turret + dark glass lens
            CreateVisualPrimitive(PrimitiveType.Sphere, "EoTurretHousing", visualRoot.transform, new Vector3(0f, -0.026f, 0.145f), new Vector3(0.068f, 0.058f, 0.068f), mats.carbonChassis);
            CreateVisualPrimitive(PrimitiveType.Sphere, "EoOpticLens", visualRoot.transform, new Vector3(0f, -0.026f, 0.175f), Vector3.one * 0.032f, mats.opticGlass);

            // Carbon landing skids + vertical struts
            for (int side = -1; side <= 1; side += 2)
            {
                float sx = side * 0.105f;
                CreateVisualPrimitive(PrimitiveType.Cylinder, side < 0 ? "Skid_L" : "Skid_R", visualRoot.transform, new Vector3(sx, -0.072f, 0f), new Vector3(0.012f, 0.13f, 0.012f), mats.carbonChassis).transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
                CreateVisualPrimitive(PrimitiveType.Cube, $"StrutF_{side}", visualRoot.transform, new Vector3(sx * 0.85f, -0.045f, 0.065f), new Vector3(0.010f, 0.055f, 0.012f), mats.carbonChassis);
                CreateVisualPrimitive(PrimitiveType.Cube, $"StrutR_{side}", visualRoot.transform, new Vector3(sx * 0.85f, -0.045f, -0.065f), new Vector3(0.010f, 0.055f, 0.012f), mats.carbonChassis);
            }

            // Subtle aviation nav strobes (realistic small LED scale)
            CreateVisualPrimitive(PrimitiveType.Sphere, "TacticalStrobe", visualRoot.transform, new Vector3(0f, 0.068f, 0.08f), Vector3.one * 0.028f, strobeMat);
            CreateVisualPrimitive(PrimitiveType.Sphere, "NavLed_Port", visualRoot.transform, new Vector3(-0.095f, 0.01f, 0.09f), Vector3.one * 0.018f, mats.navRed);
            CreateVisualPrimitive(PrimitiveType.Sphere, "NavLed_Starboard", visualRoot.transform, new Vector3(0.095f, 0.01f, 0.09f), Vector3.one * 0.018f, mats.navGreen);

            // 4 tubular carbon arms + brushless motor bells + dark rotor blur discs
            Vector3[] armDirs =
            {
                new Vector3(1f, 0f, 1f).normalized,
                new Vector3(-1f, 0f, 1f).normalized,
                new Vector3(1f, 0f, -1f).normalized,
                new Vector3(-1f, 0f, -1f).normalized
            };

            Transform[] rotorTransforms = new Transform[4];
            for (int i = 0; i < 4; i++)
            {
                Vector3 dir = armDirs[i];
                GameObject arm = CreateVisualPrimitive(PrimitiveType.Cube, $"CarbonArm_{i}", visualRoot.transform, dir * 0.145f, new Vector3(0.022f, 0.018f, 0.25f), mats.carbonChassis);
                arm.transform.localRotation = Quaternion.LookRotation(dir, Vector3.up);

                CreateVisualPrimitive(PrimitiveType.Cylinder, $"MotorBell_{i}", visualRoot.transform, dir * 0.245f + new Vector3(0f, 0.014f, 0f), new Vector3(0.044f, 0.020f, 0.044f), mats.darkMetal);
                CreateVisualPrimitive(PrimitiveType.Cylinder, $"RotorBlurDisc_{i}", visualRoot.transform, dir * 0.245f + new Vector3(0f, 0.032f, 0f), new Vector3(0.22f, 0.003f, 0.22f), mats.rotorDisc);

                GameObject rotor = CreateVisualPrimitive(PrimitiveType.Cube, $"RotorBlade_{i}", visualRoot.transform, dir * 0.245f + new Vector3(0f, 0.035f, 0f), new Vector3(0.21f, 0.004f, 0.018f), mats.carbonChassis);
                rotorTransforms[i] = rotor.transform;
            }
            controller.rotors = rotorTransforms;

            // Clean restrained tactical flight-path trail (thin telemetry ribbon, not arcade neon)
            var trail = root.AddComponent<TrailRenderer>();
            trail.time = 1.6f;
            trail.startWidth = 0.045f;
            trail.endWidth = 0.005f;
            trail.shadowCastingMode = ShadowCastingMode.Off;
            trail.receiveShadows = false;
            trail.sharedMaterial = isIntruder ? mats.intruderTrail : mats.interceptorTrail;
            controller.trailRenderer = trail;

            var bp = root.AddComponent<BehaviorParameters>();
            bp.BehaviorName = prefabName;
            bp.TeamId = isIntruder ? 1 : 0;
            bp.BehaviorType = BehaviorType.Default;
            bp.DeterministicInference = true;
            ModelAsset onnxModel = AssetDatabase.LoadAssetAtPath<ModelAsset>($"{ModelsDir}/{prefabName}.onnx");
            if (onnxModel != null)
            {
                bp.Model = onnxModel;
            }
            bp.BrainParameters.VectorObservationSize = isIntruder
                ? IntruderAgent.ExpectedVectorObsSize
                : InterceptorAgent.ExpectedVectorObsSize;
            bp.BrainParameters.NumStackedVectorObservations = 1;
            bp.BrainParameters.ActionSpec = ActionSpec.MakeContinuous(4);

            var buffer = root.AddComponent<BufferSensorComponent>();
            buffer.SensorName = "TacticalEntitiesBuffer";
            buffer.MaxNumObservables = 16;
            buffer.ObservableSize = DroneAgentBase.EntityObsSize;

            int obstacleLayer = GetObstacleLayer();
            int staticMask = (1 << 0);
            if (obstacleLayer >= 0) staticMask |= (1 << obstacleLayer);
            int rayMask = staticMask;
            if (droneLayer >= 0) rayMask |= (1 << droneLayer);

            // Short-range last-resort 3D CBF safety shield (<3.5m static/vehicle halo, excludes Drone layer so kinetic capture stays unimpeded)
            var shield = root.AddComponent<ObstacleSafetyShield>();
            shield.enableSafetyShield = true;
            shield.staticObstacleMask = staticMask;
            shield.probeRadius = 0.42f;
            shield.haloRangeMeters = 3.5f;
            shield.hardMarginMeters = 1.45f;
            shield.maxStoppingProbeMeters = isIntruder ? 6.5f : 7.5f;
            shield.assumedBrakeDecel = isIntruder ? 6.5f : 9.5f;
            controller.safetyShield = shield;

            DroneAgentBase createdAgent;
            if (isIntruder)
            {
                var agent = root.AddComponent<IntruderAgent>();
                agent.droneController = controller;
                agent.entitiesBuffer = buffer;
                createdAgent = agent;
            }
            else
            {
                var agent = root.AddComponent<InterceptorAgent>();
                agent.droneController = controller;
                agent.entitiesBuffer = buffer;
                createdAgent = agent;
            }

            // Sim-to-Real 37-ray solid-state 3D ToF/Depth LiDAR (hyperbolic close-range resolution, IMU-levelled 0.90, 0 dropouts <10m)
            var lidar = root.AddComponent<RealisticLidar3DSensorComponent>();
            lidar.sensorName = "RealisticLidar3D";
            lidar.rayLayerMask = rayMask;
            lidar.sphereCastRadius = 0.26f;
            lidar.horizontalRange = 45f;
            lidar.verticalTierRange = 40f;
            lidar.verticalTierElevationDeg = 22.0f;
            lidar.imuTiltStabilization = 0.90f;
            lidar.ownerAgent = createdAgent;
            lidar.droneController = controller;
            createdAgent.lidarSensor = lidar;
            createdAgent.safetyShield = shield;

            var requester = root.AddComponent<DecisionRequester>();
            requester.DecisionPeriod = 5;
            requester.TakeActionsBetweenDecisions = true;

            GameObject savedPrefab = PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
            UnityEngine.Object.DestroyImmediate(root);
            return savedPrefab;
        }

        private static void CreateBoundaryPlane(string name, Transform parent, Vector3 localPos, Vector3 scale, Material mat, int layer, bool visible)
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.tag = "ArenaWall";
            go.layer = layer;
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = scale;

            var renderer = go.GetComponent<Renderer>();
            if (renderer != null)
            {
                if (visible) renderer.sharedMaterial = mat;
                else renderer.enabled = false;
            }
        }

        private static void EnsureProjectFolders()
        {
            Directory.CreateDirectory(MaterialsDir);
            Directory.CreateDirectory(MeshesDir);
            Directory.CreateDirectory(PrefabsDir);
            Directory.CreateDirectory(ScenesDir);
            Directory.CreateDirectory(UrpGraphicsConfigurator.SettingsDir);
            AssetDatabase.Refresh();
        }

        [MenuItem("RL-Swarm/6. Assign Trained ONNX Models to Prefabs", priority = 6)]
        public static void AssignTrainedModelsToPrefabs()
        {
            AssignModelToPrefab($"{PrefabsDir}/InterceptorDrone.prefab", $"{ModelsDir}/InterceptorDrone.onnx");
            AssignModelToPrefab($"{PrefabsDir}/IntruderDrone.prefab", $"{ModelsDir}/IntruderDrone.onnx");
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Debug.Log("[RL-Swarm] Assigned trained ONNX models to InterceptorDrone and IntruderDrone prefabs.");
        }

        [MenuItem("RL-Swarm/7. Rebuild All V2 Scenes & Linux Binary", priority = 7)]
        public static void RebuildAllScenesAndLinuxBuild()
        {
            EnsureProjectFolders();
            SetupTagsAndLayers();
            UrpGraphicsConfigurator.EnsureUrpAndRealWorldTexturesReady();
            var mats = CreateOrUpdateMaterials();
            List<GameObject> osmPrefabs = OsmDistrictAssetBuilder.BuildAllDistrictPrefabs(BuildOsmPalette(mats), GetObstacleLayer());
            AssetDatabase.SaveAssets();

            BuildTrainingSceneInternal(osmPrefabs);
            BuildDemoSceneInternal(osmPrefabs);
            BuildCesiumPhotogrammetryShowcaseSceneInternal(osmPrefabs);
            BuildLinuxTrainingExecutable();
            EditorSceneManager.OpenScene($"{ScenesDir}/PursuitDemo.unity", OpenSceneMode.Single);
            Debug.Log($"[RL-Swarm] All V2 prefabs ({osmPrefabs.Count} real OSM+DEM cities), Training/Demo/Cesium scenes, and Linux binary rebuilt cleanly. Opened PursuitDemo.unity.");
        }

        private static void AssignModelToPrefab(string prefabPath, string modelPath)
        {
            ModelAsset model = AssetDatabase.LoadAssetAtPath<ModelAsset>(modelPath);
            if (model == null)
            {
                Debug.LogWarning($"[RL-Swarm] ModelAsset not found at {modelPath}");
                return;
            }
            GameObject prefabRoot = PrefabUtility.LoadPrefabContents(prefabPath);
            try
            {
                var bp = prefabRoot.GetComponent<BehaviorParameters>();
                if (bp != null)
                {
                    bp.Model = model;
                    bp.BehaviorType = BehaviorType.Default;
                    bp.DeterministicInference = true;
                    PrefabUtility.SaveAsPrefabAsset(prefabRoot, prefabPath);
                }
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(prefabRoot);
            }
        }

        private static void SetupTagsAndLayers()
        {
            SerializedObject tagManager = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/TagManager.asset")[0]);
            SerializedProperty tagsProp = tagManager.FindProperty("tags");
            for (int i = 0; i < RequiredTags.Length; i++)
            {
                if (!TagExists(tagsProp, RequiredTags[i]))
                {
                    int idx = tagsProp.arraySize;
                    tagsProp.InsertArrayElementAtIndex(idx);
                    tagsProp.GetArrayElementAtIndex(idx).stringValue = RequiredTags[i];
                }
            }

            SerializedProperty layersProp = tagManager.FindProperty("layers");
            EnsureLayer(layersProp, ObstacleLayerName, preferredIndex: 8);
            EnsureLayer(layersProp, DroneLayerName, preferredIndex: 9);

            tagManager.ApplyModifiedProperties();
        }

        private static void AddSceneToBuildSettings(string scenePath, bool makeFirst)
        {
            var scenes = new List<EditorBuildSettingsScene>(EditorBuildSettings.scenes);
            scenes.RemoveAll(s => s.path == scenePath);
            var entry = new EditorBuildSettingsScene(scenePath, true);
            if (makeFirst) scenes.Insert(0, entry);
            else scenes.Add(entry);
            EditorBuildSettings.scenes = scenes.ToArray();
        }

        private static bool TagExists(SerializedProperty tagsProp, string tag)
        {
            for (int i = 0; i < tagsProp.arraySize; i++)
            {
                if (tagsProp.GetArrayElementAtIndex(i).stringValue == tag) return true;
            }
            return false;
        }

        private static void EnsureLayer(SerializedProperty layersProp, string layerName, int preferredIndex)
        {
            for (int i = 0; i < layersProp.arraySize; i++)
            {
                if (layersProp.GetArrayElementAtIndex(i).stringValue == layerName) return;
            }

            if (preferredIndex < layersProp.arraySize &&
                string.IsNullOrEmpty(layersProp.GetArrayElementAtIndex(preferredIndex).stringValue))
            {
                layersProp.GetArrayElementAtIndex(preferredIndex).stringValue = layerName;
                return;
            }

            for (int i = 8; i < layersProp.arraySize; i++)
            {
                if (string.IsNullOrEmpty(layersProp.GetArrayElementAtIndex(i).stringValue))
                {
                    layersProp.GetArrayElementAtIndex(i).stringValue = layerName;
                    return;
                }
            }
        }

        private struct ArenaMaterials
        {
            public Material outskirtsFloor;
            public Material geofenceLine;
            public Material facadeGlass;
            public Material facadeConcrete;
            public Material facadeDark;
            public Material facadeBrick;
            public Material facadeWarmPlaster;
            public Material facadeLightPrecast;
            public Material treeBark;
            public Material treeFoliage;
            public Material lightMetal;
            public Material antennaWhite;
            public Material cableMat;
            public Material streetLampGlow;
            public Material trafficRed;
            public Material trafficAmber;
            public Material trafficGreen;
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
            public Material aviationBeacon;
            public Material helipad;
            public Material protectedRing;
            public Material hazardRing;
            public Material ewRadome;
            public Material ghost;
            public Material radioLine;
            public Material lockLine;
            public Material interceptor;
            public Material intruder;
            public Material interceptorStrobe;
            public Material intruderStrobe;
            public Material interceptorTrail;
            public Material intruderTrail;
            public Material carbonChassis;
            public Material darkMetal;
            public Material rotorDisc;
            public Material opticGlass;
            public Material navRed;
            public Material navGreen;
        }

        private static Material CreateRealPbrPackMaterial(string matName, string realPrefix, float normalScale, Color? tint = null, Vector2? tiling = null)
        {
            string rw = UrpGraphicsConfigurator.RealTexturesDir;
            return UrpGraphicsConfigurator.SaveUrpLitMaterial(
                $"{MaterialsDir}/{matName}.mat",
                baseColor: tint ?? Color.white,
                metallic: 1.0f, // Driven by MetallicSmoothness mask texture (R=Metallic, A=Smoothness)
                smoothness: 1.0f,
                albedoPath: $"{rw}/{realPrefix}_Albedo.jpg",
                normalPath: $"{rw}/{realPrefix}_Normal.png",
                maskPath: $"{rw}/{realPrefix}_Mask.png",
                aoPath: $"{rw}/{realPrefix}_AO.jpg",
                normalScale: normalScale,
                occlusionStrength: 0.85f,
                tiling: tiling);
        }

        private static Material CreateUnlitLineMat(string matName, Color color)
        {
            string path = $"{MaterialsDir}/{matName}.mat";
            Shader s = UrpGraphicsConfigurator.GetUnlitShader();
            Material mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null)
            {
                mat = new Material(s);
                AssetDatabase.CreateAsset(mat, path);
            }
            else if (mat.shader != s && s != null)
            {
                mat.shader = s;
            }
            mat.SetColor("_BaseColor", color);
            mat.SetColor("_Color", color);
            if (color.a < 0.99f)
            {
                mat.SetFloat("_Surface", 1f);
                mat.SetFloat("_Blend", 0f);
                mat.SetFloat("_ZWrite", 0f);
                mat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
                mat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
                mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                mat.renderQueue = (int)RenderQueue.Transparent;
            }
            EditorUtility.SetDirty(mat);
            return mat;
        }

        private static ArenaMaterials CreateOrUpdateMaterials()
        {
            var procTex = ProceduralUrbanTextures.EnsureAll();
            string helipadTexPath = AssetDatabase.GetAssetPath(procTex.helipad);
            string ballastTexPath = AssetDatabase.GetAssetPath(procTex.railBallast);

            return new ArenaMaterials
            {
                // Distant horizon neutral matte urban ground
                outskirtsFloor = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/OutskirtsFloor.mat", new Color(0.36f, 0.37f, 0.38f, 1f), metallic: 0f, smoothness: 0.08f),

                // 6 Photorealistic daytime architectural PBR materials + organic trees & street obstacles
                facadeGlass = CreateRealPbrPackMaterial("FacadeGlassMat", "RealFacade_Glass", normalScale: 1.0f),
                facadeConcrete = CreateRealPbrPackMaterial("FacadeConcreteMat", "RealFacade_Concrete", normalScale: 1.1f),
                facadeDark = CreateRealPbrPackMaterial("FacadeDarkMat", "RealFacade_DarkSteel", normalScale: 1.05f),
                facadeBrick = CreateRealPbrPackMaterial("FacadeBrickMat", "RealFacade_Brick", normalScale: 1.2f),
                facadeWarmPlaster = CreateRealPbrPackMaterial("FacadeWarmPlasterMat", "RealFacade_WarmPlaster", normalScale: 1.05f),
                facadeLightPrecast = CreateRealPbrPackMaterial("FacadeLightPrecastMat", "RealFacade_LightPrecast", normalScale: 1.0f),

                treeBark = CreateRealPbrPackMaterial("TreeBarkMat", "Real_TreeBark", normalScale: 1.25f),
                treeFoliage = CreateRealPbrPackMaterial("TreeFoliageMat", "Real_TreeFoliage", normalScale: 1.35f),
                lightMetal = CreateRealPbrPackMaterial("StreetMetalMat", "Real_Metal", normalScale: 0.45f, tint: new Color(0.68f, 0.71f, 0.74f, 1f)),
                antennaWhite = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/AntennaWhiteMat.mat", new Color(0.90f, 0.91f, 0.92f, 1f), metallic: 0.08f, smoothness: 0.42f),
                cableMat = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/OverheadCableMat.mat", new Color(0.11f, 0.12f, 0.13f, 1f), metallic: 0.45f, smoothness: 0.35f),
                streetLampGlow = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/StreetLampGlowMat.mat", new Color(0.98f, 0.95f, 0.86f, 1f), metallic: 0f, smoothness: 0.6f, emission: new Color(0.65f, 0.60f, 0.48f)),
                trafficRed = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/TrafficRedMat.mat", new Color(0.95f, 0.14f, 0.10f, 1f), metallic: 0f, smoothness: 0.8f, emission: new Color(2.2f, 0.16f, 0.10f)),
                trafficAmber = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/TrafficAmberMat.mat", new Color(0.96f, 0.68f, 0.12f, 1f), metallic: 0f, smoothness: 0.8f, emission: new Color(2.0f, 1.25f, 0.12f)),
                trafficGreen = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/TrafficGreenMat.mat", new Color(0.14f, 0.92f, 0.34f, 1f), metallic: 0f, smoothness: 0.8f, emission: new Color(0.18f, 1.9f, 0.42f)),

                roofFallback = CreateRealPbrPackMaterial("RoofFallbackMat", "Real_Concrete", normalScale: 0.95f, tint: new Color(0.56f, 0.56f, 0.58f, 1f)),
                roofTerracotta = CreateRealPbrPackMaterial("RoofTerracottaMat", "Real_Concrete", normalScale: 1.05f, tint: new Color(0.68f, 0.44f, 0.34f, 1f)),
                groundPavement = CreateRealPbrPackMaterial("GroundPavementMat", "Real_Concrete", normalScale: 0.55f, tint: new Color(0.78f, 0.77f, 0.74f, 1f)),
                parkGrass = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/ParkGrassMat.mat", new Color(0.88f, 0.94f, 0.84f, 1f), metallic: 0f, smoothness: 0.08f, albedoPath: AssetDatabase.GetAssetPath(procTex.parkGrass)),
                roadAsphalt = CreateRealPbrPackMaterial("OsmRoadAsphaltMat", "Real_Asphalt", normalScale: 0.80f, tint: new Color(0.66f, 0.68f, 0.72f, 1f)),
                roadCurb = CreateRealPbrPackMaterial("OsmRoadCurbMat", "Real_Concrete", normalScale: 0.65f, tint: new Color(0.88f, 0.87f, 0.84f, 1f)),
                roadMarkings = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/OsmRoadMarkingsMat.mat", new Color(0.93f, 0.93f, 0.90f, 1f), metallic: 0f, smoothness: 0.14f),
                concreteStructure = CreateRealPbrPackMaterial("ConcreteStructureMat", "Real_Concrete", normalScale: 0.85f, tint: new Color(0.86f, 0.85f, 0.83f, 1f)),
                railBallast = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/OsmRailBallastMat.mat", new Color(0.62f, 0.60f, 0.57f, 1f), metallic: 0f, smoothness: 0.08f, albedoPath: ballastTexPath),
                railSteel = CreateRealPbrPackMaterial("OsmRailSteelMat", "Real_Metal", normalScale: 0.5f, tint: new Color(0.80f, 0.82f, 0.85f, 1f)),
                water = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/OsmWaterMat.mat", new Color(0.08f, 0.16f, 0.21f, 0.44f), metallic: 0.35f, smoothness: 0.94f, transparent: true),
                aviationBeacon = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/AviationBeaconMat.mat", new Color(0.95f, 0.14f, 0.10f, 1f), metallic: 0f, smoothness: 0.7f, emission: new Color(2.4f, 0.18f, 0.10f)),

                // Discreet C-UAS / Defense tactical overlays (zero arcade neon!)
                helipad = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/HelipadMat.mat", new Color(0.78f, 0.80f, 0.81f, 1f), metallic: 0f, smoothness: 0.18f, albedoPath: helipadTexPath),
                geofenceLine = CreateUnlitLineMat("GeofenceLineMat", new Color(0.76f, 0.82f, 0.88f, 0.42f)),
                protectedRing = CreateUnlitLineMat("ProtectedRingMat", new Color(0.28f, 0.68f, 0.46f, 0.78f)),
                hazardRing = CreateUnlitLineMat("HazardRingMat", new Color(0.80f, 0.28f, 0.20f, 0.76f)),
                ewRadome = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/EwRadomeMat.mat", new Color(0.84f, 0.84f, 0.82f, 1f), metallic: 0.05f, smoothness: 0.42f),

                ghost = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/GhostIntelMat.mat", new Color(0.85f, 0.64f, 0.20f, 0.36f), metallic: 0f, smoothness: 0.3f, emission: new Color(0.35f, 0.24f, 0.04f), transparent: true),
                radioLine = CreateUnlitLineMat("RadioLinkMat", new Color(0.34f, 0.72f, 0.90f, 0.65f)),
                lockLine = CreateUnlitLineMat("TargetLockMat", new Color(0.88f, 0.32f, 0.24f, 0.72f)),

                // Serious matte carbon-fiber & NATO-restrained C-UAS drone materials
                carbonChassis = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/CarbonChassisMat.mat", new Color(0.08f, 0.085f, 0.095f, 1f), metallic: 0.25f, smoothness: 0.38f),
                darkMetal = CreateRealPbrPackMaterial("DarkMetalMat", "Real_Metal", normalScale: 0.4f, tint: new Color(0.32f, 0.34f, 0.37f, 1f)),
                interceptor = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/InterceptorMat.mat", new Color(0.18f, 0.38f, 0.56f, 1f), metallic: 0.22f, smoothness: 0.42f),
                intruder = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/IntruderMat.mat", new Color(0.58f, 0.16f, 0.14f, 1f), metallic: 0.20f, smoothness: 0.42f),
                interceptorStrobe = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/InterceptorStrobeMat.mat", new Color(0.32f, 0.74f, 0.96f, 1f), metallic: 0f, smoothness: 0.8f, emission: new Color(0.35f, 1.35f, 1.90f)),
                intruderStrobe = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/IntruderStrobeMat.mat", new Color(0.95f, 0.24f, 0.16f, 1f), metallic: 0f, smoothness: 0.8f, emission: new Color(1.90f, 0.32f, 0.14f)),
                interceptorTrail = CreateUnlitLineMat("InterceptorTrailMat", new Color(0.34f, 0.68f, 0.90f, 0.48f)),
                intruderTrail = CreateUnlitLineMat("IntruderTrailMat", new Color(0.86f, 0.26f, 0.20f, 0.55f)),
                rotorDisc = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/RotorMat.mat", new Color(0.08f, 0.09f, 0.10f, 0.22f), metallic: 0.1f, smoothness: 0.5f, transparent: true),
                opticGlass = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/OpticGlassMat.mat", new Color(0.04f, 0.06f, 0.10f, 1f), metallic: 0.65f, smoothness: 0.96f),
                navRed = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/NavRedMat.mat", new Color(0.95f, 0.12f, 0.10f, 1f), metallic: 0f, smoothness: 0.8f, emission: new Color(1.8f, 0.14f, 0.08f)),
                navGreen = UrpGraphicsConfigurator.SaveUrpLitMaterial($"{MaterialsDir}/NavGreenMat.mat", new Color(0.14f, 0.90f, 0.28f, 1f), metallic: 0f, smoothness: 0.8f, emission: new Color(0.16f, 1.6f, 0.26f)),
            };
        }
    }
}
#endif
