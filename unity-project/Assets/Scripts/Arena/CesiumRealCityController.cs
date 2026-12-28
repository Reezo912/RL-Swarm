using System;
using System.Reflection;
using UnityEngine;

namespace RLSwarm.Arena
{
    /// <summary>
    /// Synchronizes a CesiumGeoreference + Cesium3DTileset (Google Photorealistic 3D Tiles, Asset ID 2275207)
    /// to the exact real-world GPS coordinates (longitude, latitude, WGS84 ellipsoid street height)
    /// of whichever real city is active in PursuitArenaManager, and holds the simulation paused until
    /// Google 3D Tiles finish streaming so the action starts only once the real city is loaded.
    /// Uses reflection against CesiumForUnity so the project compiles cleanly even in headless/offline setups.
    /// </summary>
    public class CesiumRealCityController : MonoBehaviour
    {
        [Serializable]
        public struct RealCityGpsAnchor
        {
            public string districtId;
            public string displayName;
            public double latitude;
            public double longitude;
            [Tooltip("Street-level height in meters above the WGS84 ellipsoid (orthometric elevation + geoid undulation).")]
            public double ellipsoidHeightMeters;
        }

        [Header("Scene Links")]
        public PursuitArenaManager targetArena;
        public Component cesiumGeoreference;
        public Component cesiumTileset;

        [Header("Google Photorealistic 3D Tiles (Cesium ion)")]
        [Tooltip("Official Cesium ion asset ID for Google Photorealistic 3D Tiles is 2275207.")]
        public long google3DTilesIonAssetId = 2275207;
        [Tooltip("Optional override token. Leave empty to use the default token configured via Cesium -> Cesium panel in Unity Editor.")]
        public string cesiumIonAccessTokenOverride = "";
        [Tooltip("Vertical fine-tuning offset (m) adjustable live with [PageUp]/[PageDown].")]
        public float verticalOffsetMeters = 0f;

        [Header("Tile-Streaming Readiness Gate")]
        [Tooltip("Hold the action paused on Play / city switch until Cesium finishes streaming the surrounding 3D Tiles.")]
        public bool waitForTilesBeforeStarting = true;
        [Tooltip("Minimum wait (s) after switching city so Cesium queues tile requests before reading 100% progress.")]
        public float minLoadWaitSeconds = 2.0f;
        [Tooltip("Seconds that ComputeLoadProgress() must stay >= 99% with geometry present before starting action.")]
        public float stableFullLoadSeconds = 0.8f;
        [Tooltip("Maximum wait timeout (s) so offline/slow connections never deadlock.")]
        public float maxLoadWaitSeconds = 25.0f;

        private static readonly RealCityGpsAnchor[] DefaultCityAnchors =
        {
            new RealCityGpsAnchor { districtId = "madrid_atocha_delicias", displayName = "Madrid - Atocha, Vias & Delicias", latitude = 40.4024, longitude = -3.6888, ellipsoidHeightMeters = 660.0 },
            new RealCityGpsAnchor { districtId = "madrid_nuevos_ministerios", displayName = "Madrid - Nuevos Ministerios & AZCA", latitude = 40.4464, longitude = -3.6948, ellipsoidHeightMeters = 755.0 },
            new RealCityGpsAnchor { districtId = "bilbao_abando_ria", displayName = "Bilbao - Ria, Puentes & Abando", latitude = 43.2616, longitude = -2.9278, ellipsoidHeightMeters = 62.0 },
            new RealCityGpsAnchor { districtId = "paris_bastille", displayName = "Paris - Place de la Bastille & Canal", latitude = 48.8532, longitude = 2.3692, ellipsoidHeightMeters = 80.0 },
            new RealCityGpsAnchor { districtId = "london_borough_viaducts", displayName = "London - Borough Rail Viaducts & Shard", latitude = 51.5042, longitude = -0.0888, ellipsoidHeightMeters = 54.0 },
            new RealCityGpsAnchor { districtId = "tokyo_shibuya", displayName = "Tokyo - Shibuya Scramble & Overpass", latitude = 35.6596, longitude = 139.6998, ellipsoidHeightMeters = 55.0 },
            new RealCityGpsAnchor { districtId = "barcelona_clot_diagonal", displayName = "Barcelona - Clot, Diagonal & Tranvia", latitude = 41.4068, longitude = 2.1892, ellipsoidHeightMeters = 67.0 },
            new RealCityGpsAnchor { districtId = "zurich_limmat_rail", displayName = "Zurich - Limmat Bridges, Trams & Old Town", latitude = 47.3765, longitude = 8.5418, ellipsoidHeightMeters = 455.0 },
            new RealCityGpsAnchor { districtId = "lisbon_baixa_chiado", displayName = "Lisbon - Baixa, Rossio & Chiado Hills", latitude = 38.7117, longitude = -9.1394, ellipsoidHeightMeters = 87.0 },
            new RealCityGpsAnchor { districtId = "san_francisco_nob_hill", displayName = "San Francisco - Nob Hill & Financial", latitude = 37.7918, longitude = -122.4112, ellipsoidHeightMeters = 56.0 },
            new RealCityGpsAnchor { districtId = "granada_centro_albaicin", displayName = "Granada - Darro Valley & Albaicin", latitude = 37.1778, longitude = -3.5955, ellipsoidHeightMeters = 756.0 },
            new RealCityGpsAnchor { districtId = "rome_trastevere_tiber", displayName = "Rome - Tiber Bridges & Trastevere", latitude = 41.8902, longitude = 12.4730, ellipsoidHeightMeters = 74.0 },
            new RealCityGpsAnchor { districtId = "seoul_gangnam_teheran", displayName = "Seoul - Gangnam & Teheran-ro", latitude = 37.5008, longitude = 127.0366, ellipsoidHeightMeters = 95.0 },
            new RealCityGpsAnchor { districtId = "new_york_midtown_east", displayName = "New York - Midtown & Grand Central", latitude = 40.7527, longitude = -73.9772, ellipsoidHeightMeters = -15.0 },
            new RealCityGpsAnchor { districtId = "edinburgh_old_town", displayName = "Edinburgh - Old Town Ridge & Bridges", latitude = 55.9501, longitude = -3.1883, ellipsoidHeightMeters = 139.0 },
            new RealCityGpsAnchor { districtId = "prague_malastrana_vltava", displayName = "Prague - Vltava Bridges & Mala Strana", latitude = 50.0875, longitude = 14.4095, ellipsoidHeightMeters = 236.0 },
            new RealCityGpsAnchor { districtId = "hong_kong_central_midlevels", displayName = "Hong Kong - Central & Mid-Levels Slope (Eval)", latitude = 22.2800, longitude = 114.1558, ellipsoidHeightMeters = 53.0 },
            new RealCityGpsAnchor { districtId = "amsterdam_jordaan_canals", displayName = "Amsterdam - Jordaan Canals & Bridges (Eval)", latitude = 52.3745, longitude = 4.8838, ellipsoidHeightMeters = 51.7 },
            new RealCityGpsAnchor { districtId = "istanbul_galata_karakoy", displayName = "Istanbul - Galata Ridge & Golden Horn (Eval)", latitude = 41.0256, longitude = 28.9741, ellipsoidHeightMeters = 89.1 },
            new RealCityGpsAnchor { districtId = "chicago_loop_river", displayName = "Chicago - Loop L-Viaducts & River Canyon (Eval)", latitude = 41.8868, longitude = -87.6308, ellipsoidHeightMeters = 147.0 },
        };

        [Header("Exact GPS Coordinates of the 16 Real OSM Cities")]
        public RealCityGpsAnchor[] cityAnchors =
        {
            new RealCityGpsAnchor { districtId = "madrid_atocha_delicias", displayName = "Madrid - Atocha, Vias & Delicias", latitude = 40.4024, longitude = -3.6888, ellipsoidHeightMeters = 660.0 },
            new RealCityGpsAnchor { districtId = "madrid_nuevos_ministerios", displayName = "Madrid - Nuevos Ministerios & AZCA", latitude = 40.4464, longitude = -3.6948, ellipsoidHeightMeters = 755.0 },
            new RealCityGpsAnchor { districtId = "bilbao_abando_ria", displayName = "Bilbao - Ria, Puentes & Abando", latitude = 43.2616, longitude = -2.9278, ellipsoidHeightMeters = 62.0 },
            new RealCityGpsAnchor { districtId = "paris_bastille", displayName = "Paris - Place de la Bastille & Canal", latitude = 48.8532, longitude = 2.3692, ellipsoidHeightMeters = 80.0 },
            new RealCityGpsAnchor { districtId = "london_borough_viaducts", displayName = "London - Borough Rail Viaducts & Shard", latitude = 51.5042, longitude = -0.0888, ellipsoidHeightMeters = 54.0 },
            new RealCityGpsAnchor { districtId = "tokyo_shibuya", displayName = "Tokyo - Shibuya Scramble & Overpass", latitude = 35.6596, longitude = 139.6998, ellipsoidHeightMeters = 55.0 },
            new RealCityGpsAnchor { districtId = "barcelona_clot_diagonal", displayName = "Barcelona - Clot, Diagonal & Tranvia", latitude = 41.4068, longitude = 2.1892, ellipsoidHeightMeters = 67.0 },
            new RealCityGpsAnchor { districtId = "zurich_limmat_rail", displayName = "Zurich - Limmat Bridges, Trams & Old Town", latitude = 47.3765, longitude = 8.5418, ellipsoidHeightMeters = 455.0 },
            new RealCityGpsAnchor { districtId = "lisbon_baixa_chiado", displayName = "Lisbon - Baixa, Rossio & Chiado Hills", latitude = 38.7117, longitude = -9.1394, ellipsoidHeightMeters = 87.0 },
            new RealCityGpsAnchor { districtId = "san_francisco_nob_hill", displayName = "San Francisco - Nob Hill & Financial", latitude = 37.7918, longitude = -122.4112, ellipsoidHeightMeters = 56.0 },
            new RealCityGpsAnchor { districtId = "granada_centro_albaicin", displayName = "Granada - Darro Valley & Albaicin", latitude = 37.1778, longitude = -3.5955, ellipsoidHeightMeters = 756.0 },
            new RealCityGpsAnchor { districtId = "rome_trastevere_tiber", displayName = "Rome - Tiber Bridges & Trastevere", latitude = 41.8902, longitude = 12.4730, ellipsoidHeightMeters = 74.0 },
            new RealCityGpsAnchor { districtId = "seoul_gangnam_teheran", displayName = "Seoul - Gangnam & Teheran-ro", latitude = 37.5008, longitude = 127.0366, ellipsoidHeightMeters = 95.0 },
            new RealCityGpsAnchor { districtId = "new_york_midtown_east", displayName = "New York - Midtown & Grand Central", latitude = 40.7527, longitude = -73.9772, ellipsoidHeightMeters = -15.0 },
            new RealCityGpsAnchor { districtId = "edinburgh_old_town", displayName = "Edinburgh - Old Town Ridge & Bridges", latitude = 55.9501, longitude = -3.1883, ellipsoidHeightMeters = 139.0 },
            new RealCityGpsAnchor { districtId = "prague_malastrana_vltava", displayName = "Prague - Vltava Bridges & Mala Strana", latitude = 50.0875, longitude = 14.4095, ellipsoidHeightMeters = 236.0 },
            new RealCityGpsAnchor { districtId = "hong_kong_central_midlevels", displayName = "Hong Kong - Central & Mid-Levels Slope (Eval)", latitude = 22.2800, longitude = 114.1558, ellipsoidHeightMeters = 53.0 },
            new RealCityGpsAnchor { districtId = "amsterdam_jordaan_canals", displayName = "Amsterdam - Jordaan Canals & Bridges (Eval)", latitude = 52.3745, longitude = 4.8838, ellipsoidHeightMeters = 51.7 },
            new RealCityGpsAnchor { districtId = "istanbul_galata_karakoy", displayName = "Istanbul - Galata Ridge & Golden Horn (Eval)", latitude = 41.0256, longitude = 28.9741, ellipsoidHeightMeters = 89.1 },
            new RealCityGpsAnchor { districtId = "chicago_loop_river", displayName = "Chicago - Loop L-Viaducts & River Canyon (Eval)", latitude = 41.8868, longitude = -87.6308, ellipsoidHeightMeters = 147.0 },
        };

        private string _activeDistrictId = "madrid_atocha_delicias";
        private int _obstacleLayer = -1;
        private float _nextLayerSyncTime;

        private MethodInfo _computeLoadProgressMethod;
        private EventInfo _tileCreatedEvent;
        private Action<GameObject> _tileCreatedHandler;
        private bool _waitingForTiles;
        private float _waitStartRealtime;
        private float _stableFullTimer;
        private bool _hasInitialSync;

        private void OnEnable()
        {
            _obstacleLayer = LayerMask.NameToLayer("Obstacle");
            if (targetArena != null)
            {
                targetArena.OnCityChanged += HandleCityChanged;
            }
            SubscribeTileCreatedEvent();
        }

        private void OnDisable()
        {
            UnsubscribeTileCreatedEvent();
            if (targetArena != null)
            {
                targetArena.OnCityChanged -= HandleCityChanged;
                if (_waitingForTiles)
                {
                    targetArena.SetSimulationPaused(false);
                    _waitingForTiles = false;
                }
            }
        }

        private void Start()
        {
            DiscoverCesiumComponentsIfNeeded();
            SubscribeTileCreatedEvent();
            ApplyTilesetConfig();

            if (!_hasInitialSync)
            {
                string initialId = targetArena != null && targetArena.ActiveOsmDistrict != null
                    ? targetArena.ActiveOsmDistrict.districtId
                    : _activeDistrictId;
                HandleCityChanged(initialId);
            }
        }

        private void Update()
        {
            if (Application.isBatchMode) return;

            bool offsetChanged = false;
            if (Input.GetKeyDown(KeyCode.PageUp))
            {
                verticalOffsetMeters += 2.0f;
                offsetChanged = true;
            }
            else if (Input.GetKeyDown(KeyCode.PageDown))
            {
                verticalOffsetMeters -= 2.0f;
                offsetChanged = true;
            }
            if (offsetChanged)
            {
                ApplyActiveCityOrigin(triggerWaitGate: false);
            }

            if (_waitingForTiles && targetArena != null)
            {
                UpdateTileReadinessGate();
            }

            // Periodically tag newly streamed Cesium 3D Tile meshes onto the Obstacle layer so drone sensors & physics detect them
            if (cesiumTileset != null && _obstacleLayer >= 0 && Time.time >= _nextLayerSyncTime)
            {
                _nextLayerSyncTime = Time.time + 1.5f;
                AssignLayerRecursively(cesiumTileset.transform, _obstacleLayer);
            }
        }

        public void HandleCityChanged(string districtId)
        {
            if (string.IsNullOrEmpty(districtId)) return;
            _activeDistrictId = districtId;
            _hasInitialSync = true;
            ApplyActiveCityOrigin(triggerWaitGate: waitForTilesBeforeStarting && !Application.isBatchMode);
        }

        private bool TryFindCityAnchor(string districtId, out RealCityGpsAnchor anchor)
        {
            if (cityAnchors != null)
            {
                for (int i = 0; i < cityAnchors.Length; i++)
                {
                    if (string.Equals(cityAnchors[i].districtId, districtId, StringComparison.OrdinalIgnoreCase))
                    {
                        anchor = cityAnchors[i];
                        return true;
                    }
                }
            }
            // Fallback for scenes serialized before new districts were added to cityAnchors
            for (int i = 0; i < DefaultCityAnchors.Length; i++)
            {
                if (string.Equals(DefaultCityAnchors[i].districtId, districtId, StringComparison.OrdinalIgnoreCase))
                {
                    anchor = DefaultCityAnchors[i];
                    return true;
                }
            }
            anchor = default;
            return false;
        }

        private void ApplyActiveCityOrigin(bool triggerWaitGate)
        {
            DiscoverCesiumComponentsIfNeeded();
            if (cesiumGeoreference == null) return;

            if (TryFindCityAnchor(_activeDistrictId, out RealCityGpsAnchor anchor))
            {
                SetGeoreferenceOrigin(
                    anchor.longitude,
                    anchor.latitude,
                    anchor.ellipsoidHeightMeters + verticalOffsetMeters);
                Debug.Log($"[RL-Swarm Cesium] Synced Google Photorealistic 3D Tiles -> {anchor.displayName} ({anchor.latitude:F4}, {anchor.longitude:F4}, H={anchor.ellipsoidHeightMeters + verticalOffsetMeters:F1}m)");
            }
            else
            {
                Debug.LogWarning($"[RL-Swarm Cesium] No GPS anchor found for district '{_activeDistrictId}'.");
            }

            if (triggerWaitGate && targetArena != null && cesiumTileset != null)
            {
                _waitingForTiles = true;
                _waitStartRealtime = Time.realtimeSinceStartup;
                _stableFullTimer = 0f;
                targetArena.SetSimulationPaused(true, "STREAMING GOOGLE 3D TILES — 0% ([ENTER] START)");
            }
        }

        private void UpdateTileReadinessGate()
        {
            float elapsed = Time.realtimeSinceStartup - _waitStartRealtime;
            float progress = ReadLoadProgress();
            bool hasGeometry = cesiumTileset != null && cesiumTileset.transform.childCount > 0;

            bool manualSkip = Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter);
            bool timedOut = elapsed >= Mathf.Max(5f, maxLoadWaitSeconds);

            if (elapsed >= minLoadWaitSeconds && hasGeometry && progress >= 99.0f)
            {
                _stableFullTimer += Time.unscaledDeltaTime;
            }
            else
            {
                _stableFullTimer = 0f;
            }

            bool ready = _stableFullTimer >= stableFullLoadSeconds;
            if (ready || manualSkip || timedOut)
            {
                if (cesiumTileset != null && _obstacleLayer >= 0)
                {
                    AssignLayerRecursively(cesiumTileset.transform, _obstacleLayer);
                    Physics.SyncTransforms();
                }

                _waitingForTiles = false;
                targetArena.SetSimulationPaused(false);
                targetArena.RestartEpisodeKeepCurrentCity();

                if (timedOut)
                {
                    Debug.LogWarning($"[RL-Swarm Cesium] Tile load timeout ({elapsed:F1}s, progress={progress:F0}%). Starting action now.");
                }
                else
                {
                    Debug.Log($"[RL-Swarm Cesium] Google 3D Tiles ready ({progress:F0}% in {elapsed:F1}s) -> Starting sortie!");
                }
                return;
            }

            int shownPct = hasGeometry ? Mathf.Clamp(Mathf.RoundToInt(progress), 0, 99) : Mathf.Clamp(Mathf.RoundToInt(progress * 0.5f), 0, 49);
            targetArena.SetSimulationPaused(true, $"STREAMING GOOGLE 3D TILES — {shownPct}% ({elapsed:0.0}s)  [ENTER] START");
        }

        private float ReadLoadProgress()
        {
            if (cesiumTileset == null) return 100f;
            if (_computeLoadProgressMethod == null)
            {
                _computeLoadProgressMethod = cesiumTileset.GetType().GetMethod(
                    "ComputeLoadProgress",
                    BindingFlags.Public | BindingFlags.Instance,
                    null,
                    Type.EmptyTypes,
                    null);
            }
            if (_computeLoadProgressMethod == null) return 100f;
            try
            {
                object res = _computeLoadProgressMethod.Invoke(cesiumTileset, null);
                if (res is float f) return Mathf.Clamp(f, 0f, 100f);
            }
            catch
            {
                // Ignore transient reflection errors during domain reload
            }
            return 0f;
        }

        private void DiscoverCesiumComponentsIfNeeded()
        {
            if (cesiumGeoreference == null)
            {
                Type geoType = FindType("CesiumForUnity.CesiumGeoreference");
                if (geoType != null)
                {
                    cesiumGeoreference = GetComponent(geoType) ?? (Component)FindFirstObjectByType(geoType);
                }
            }
            if (cesiumTileset == null)
            {
                Type tileType = FindType("CesiumForUnity.Cesium3DTileset");
                if (tileType != null)
                {
                    cesiumTileset = GetComponentInChildren(tileType, true) ?? (Component)FindFirstObjectByType(tileType);
                }
            }
        }

        private void ApplyTilesetConfig()
        {
            if (cesiumTileset == null) return;
            Type t = cesiumTileset.GetType();
            SetProperty(t, cesiumTileset, "ionAssetID", google3DTilesIonAssetId);
            if (!string.IsNullOrWhiteSpace(cesiumIonAccessTokenOverride))
            {
                SetProperty(t, cesiumTileset, "ionAccessToken", cesiumIonAccessTokenOverride.Trim());
            }
            SetProperty(t, cesiumTileset, "createPhysicsMeshes", true);
            SetProperty(t, cesiumTileset, "showCreditsOnScreen", true);
            SetProperty(t, cesiumTileset, "maximumScreenSpaceError", 16.0f);
            if (Camera.main != null && Camera.main.farClipPlane > 2500f)
            {
                Camera.main.farClipPlane = 2200f;
            }
        }

        private void SetGeoreferenceOrigin(double longitude, double latitude, double height)
        {
            if (cesiumGeoreference == null) return;
            Type geoType = cesiumGeoreference.GetType();
            MethodInfo method = geoType.GetMethod(
                "SetOriginLongitudeLatitudeHeight",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new[] { typeof(double), typeof(double), typeof(double) },
                null);

            if (method != null)
            {
                method.Invoke(cesiumGeoreference, new object[] { longitude, latitude, height });
            }
        }

        private void SubscribeTileCreatedEvent()
        {
            if (cesiumTileset == null || _tileCreatedHandler != null) return;
            _tileCreatedEvent = cesiumTileset.GetType().GetEvent("OnTileGameObjectCreated", BindingFlags.Public | BindingFlags.Instance);
            if (_tileCreatedEvent == null) return;
            _tileCreatedHandler = HandleTileGameObjectCreated;
            _tileCreatedEvent.AddEventHandler(cesiumTileset, _tileCreatedHandler);
        }

        private void UnsubscribeTileCreatedEvent()
        {
            if (_tileCreatedEvent != null && _tileCreatedHandler != null && cesiumTileset != null)
            {
                _tileCreatedEvent.RemoveEventHandler(cesiumTileset, _tileCreatedHandler);
            }
            _tileCreatedEvent = null;
            _tileCreatedHandler = null;
        }

        private void HandleTileGameObjectCreated(GameObject tileGo)
        {
            if (tileGo != null && _obstacleLayer >= 0)
            {
                AssignLayerRecursively(tileGo.transform, _obstacleLayer);
            }
        }

        private static void AssignLayerRecursively(Transform root, int layer)
        {
            if (root == null) return;
            if (root.gameObject.layer != layer)
            {
                root.gameObject.layer = layer;
            }
            if (root.GetComponent<Collider>() != null && !root.CompareTag("Building"))
            {
                root.gameObject.tag = "Building";
            }
            for (int i = 0; i < root.childCount; i++)
            {
                AssignLayerRecursively(root.GetChild(i), layer);
            }
        }

        public static Type FindType(string fullName)
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                Type t = assemblies[i].GetType(fullName, throwOnError: false);
                if (t != null) return t;
            }
            return null;
        }

        public static void SetProperty(Type type, object instance, string propName, object value)
        {
            PropertyInfo p = type.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
            if (p != null && p.CanWrite)
            {
                p.SetValue(instance, value);
            }
        }
    }
}
