#if UNITY_EDITOR
using System.IO;
using UnityEditor;
using UnityEngine;

namespace RLSwarm.Editor
{
    /// <summary>
    /// Generates crisp, tileable PBR procedural PNG texture sets under Assets/Textures/
    /// calibrated to true 1:1 real-world architectural meters:
    /// - UrbanGround (1024px): 1 tile = 52m x 52m city grid module (16m 4-lane avenue + 2.5m sidewalk + 31m block plaza)
    /// - 4 Facade PBR sets (512px): 1 tile = 18m wide (6 bays) x 14m tall (4 floors @ 3.5m/floor)
    ///   with Albedo, tangent-space Normal Map, linear Metallic/Smoothness Map, and Golden-Hour Emission Map
    /// - RoofGravel (512px): Albedo + Normal Map for realistic flat roofs (zero windows on rooftops)
    /// - Helipad (512px): Grounded tactical landing pad texture
    /// </summary>
    public static class ProceduralUrbanTextures
    {
        public const string TexturesDir = "Assets/Textures";

        public const float FacadeTileWidthMeters = 18.0f;  // 6 bays x 3.0m
        public const float FacadeTileHeightMeters = 14.0f; // 4 floors x 3.5m
        public const float RoofTileMeters = 12.0f;

        public struct FacadeTextureSet
        {
            public Texture2D albedo;
            public Texture2D normal;
            public Texture2D metallicSmoothness;
            public Texture2D emission;
        }

        public struct UrbanTextureSet
        {
            public Texture2D groundGrid;
            public Texture2D baseUrbanGround;
            public Texture2D roadRibbon;
            public Texture2D railBallast;
            public Texture2D parkGrass;
            public Texture2D roofAlbedo;
            public Texture2D roofNormal;
            public Texture2D helipad;
            public FacadeTextureSet facadeGlass;
            public FacadeTextureSet facadeConcrete;
            public FacadeTextureSet facadeDark;
            public FacadeTextureSet facadeBrick;
        }

        public static UrbanTextureSet EnsureAll()
        {
            Directory.CreateDirectory(TexturesDir);

            string groundPath = $"{TexturesDir}/UrbanGround.png";
            string baseGroundPath = $"{TexturesDir}/BaseUrbanGround.png";
            string roadRibbonPath = $"{TexturesDir}/RoadAsphaltRibbon.png";
            string railBallastPath = $"{TexturesDir}/RailBallast.png";
            string parkGrassPath = $"{TexturesDir}/ParkGrass.png";
            string roofPath = $"{TexturesDir}/RoofGravel.png";
            string roofNormPath = $"{TexturesDir}/RoofGravel_Normal.png";
            string heliPath = $"{TexturesDir}/Helipad.png";

            SavePng(groundPath, GenerateUrbanGroundTile(1024));
            SavePng(baseGroundPath, GenerateBaseUrbanGroundTile(512));
            SavePng(roadRibbonPath, GenerateRoadRibbonTile(512));
            SavePng(railBallastPath, GenerateRailBallastTile(256));
            SavePng(parkGrassPath, GenerateParkGrassTile(512));
            GenerateRoofTextures(512, roofPath, roofNormPath);
            SavePng(heliPath, GenerateHelipadTexture(512));

            var glassPaths = GenerateFacadePbrSet(
                "FacadeGlass", 512,
                wallBase: new Color(0.15f, 0.20f, 0.26f),
                wallAccent: new Color(0.10f, 0.13f, 0.18f),
                glassDark: new Color(0.14f, 0.22f, 0.30f),
                glassReflect: new Color(0.26f, 0.36f, 0.45f),
                litWarm: new Color(1.00f, 0.84f, 0.56f),
                litCool: new Color(0.84f, 0.92f, 1.00f),
                cols: 6, rows: 4,
                wallSmooth: 0.28f, wallMetal: 0.25f,
                glassSmooth: 0.92f, glassMetal: 0.48f,
                frameX: 0.08f, sillBottom: 0.24f, lintelTop: 0.93f,
                litChance: 0.30f, isBrick: false, seed: 17);

            var concretePaths = GenerateFacadePbrSet(
                "FacadeConcrete", 512,
                wallBase: new Color(0.64f, 0.60f, 0.55f),
                wallAccent: new Color(0.48f, 0.45f, 0.41f),
                glassDark: new Color(0.15f, 0.20f, 0.25f),
                glassReflect: new Color(0.26f, 0.31f, 0.36f),
                litWarm: new Color(1.00f, 0.82f, 0.50f),
                litCool: new Color(0.92f, 0.90f, 0.84f),
                cols: 6, rows: 4,
                wallSmooth: 0.15f, wallMetal: 0.02f,
                glassSmooth: 0.86f, glassMetal: 0.32f,
                frameX: 0.16f, sillBottom: 0.30f, lintelTop: 0.88f,
                litChance: 0.26f, isBrick: false, seed: 37);

            var darkPaths = GenerateFacadePbrSet(
                "FacadeDarkTower", 512,
                wallBase: new Color(0.17f, 0.18f, 0.21f),
                wallAccent: new Color(0.10f, 0.11f, 0.13f),
                glassDark: new Color(0.16f, 0.19f, 0.24f),
                glassReflect: new Color(0.32f, 0.30f, 0.32f),
                litWarm: new Color(1.00f, 0.78f, 0.42f),
                litCool: new Color(0.94f, 0.88f, 0.74f),
                cols: 6, rows: 4,
                wallSmooth: 0.34f, wallMetal: 0.42f,
                glassSmooth: 0.94f, glassMetal: 0.52f,
                frameX: 0.10f, sillBottom: 0.22f, lintelTop: 0.92f,
                litChance: 0.34f, isBrick: false, seed: 61);

            var brickPaths = GenerateFacadePbrSet(
                "FacadeBrick", 512,
                wallBase: new Color(0.52f, 0.30f, 0.22f),
                wallAccent: new Color(0.36f, 0.21f, 0.16f),
                glassDark: new Color(0.13f, 0.17f, 0.22f),
                glassReflect: new Color(0.24f, 0.28f, 0.33f),
                litWarm: new Color(1.00f, 0.76f, 0.40f),
                litCool: new Color(0.96f, 0.86f, 0.68f),
                cols: 6, rows: 4,
                wallSmooth: 0.12f, wallMetal: 0.0f,
                glassSmooth: 0.82f, glassMetal: 0.25f,
                frameX: 0.20f, sillBottom: 0.30f, lintelTop: 0.86f,
                litChance: 0.28f, isBrick: true, seed: 89);

            AssetDatabase.Refresh();

            ConfigureTextureImport(groundPath, TextureImporterType.Default, repeat: true, srgb: true, aniso: 12, maxSize: 1024);
            ConfigureTextureImport(baseGroundPath, TextureImporterType.Default, repeat: true, srgb: true, aniso: 8, maxSize: 512);
            ConfigureTextureImport(roadRibbonPath, TextureImporterType.Default, repeat: true, srgb: true, aniso: 12, maxSize: 512);
            ConfigureTextureImport(railBallastPath, TextureImporterType.Default, repeat: true, srgb: true, aniso: 8, maxSize: 256);
            ConfigureTextureImport(parkGrassPath, TextureImporterType.Default, repeat: true, srgb: true, aniso: 8, maxSize: 512);
            ConfigureTextureImport(roofPath, TextureImporterType.Default, repeat: true, srgb: true, aniso: 8, maxSize: 512);
            ConfigureTextureImport(roofNormPath, TextureImporterType.NormalMap, repeat: true, srgb: false, aniso: 8, maxSize: 512);
            ConfigureTextureImport(heliPath, TextureImporterType.Default, repeat: false, srgb: true, aniso: 6, maxSize: 512);

            return new UrbanTextureSet
            {
                groundGrid = AssetDatabase.LoadAssetAtPath<Texture2D>(groundPath),
                baseUrbanGround = AssetDatabase.LoadAssetAtPath<Texture2D>(baseGroundPath),
                roadRibbon = AssetDatabase.LoadAssetAtPath<Texture2D>(roadRibbonPath),
                railBallast = AssetDatabase.LoadAssetAtPath<Texture2D>(railBallastPath),
                parkGrass = AssetDatabase.LoadAssetAtPath<Texture2D>(parkGrassPath),
                roofAlbedo = AssetDatabase.LoadAssetAtPath<Texture2D>(roofPath),
                roofNormal = AssetDatabase.LoadAssetAtPath<Texture2D>(roofNormPath),
                helipad = AssetDatabase.LoadAssetAtPath<Texture2D>(heliPath),
                facadeGlass = ImportAndLoadFacadeSet(glassPaths),
                facadeConcrete = ImportAndLoadFacadeSet(concretePaths),
                facadeDark = ImportAndLoadFacadeSet(darkPaths),
                facadeBrick = ImportAndLoadFacadeSet(brickPaths),
            };
        }

        private struct FacadePathSet
        {
            public string albedo;
            public string normal;
            public string metallic;
            public string emission;
        }

        private static FacadeTextureSet ImportAndLoadFacadeSet(FacadePathSet paths)
        {
            ConfigureTextureImport(paths.albedo, TextureImporterType.Default, repeat: true, srgb: true, aniso: 10, maxSize: 512);
            ConfigureTextureImport(paths.normal, TextureImporterType.NormalMap, repeat: true, srgb: false, aniso: 10, maxSize: 512);
            ConfigureTextureImport(paths.metallic, TextureImporterType.Default, repeat: true, srgb: false, aniso: 8, maxSize: 512);
            ConfigureTextureImport(paths.emission, TextureImporterType.Default, repeat: true, srgb: true, aniso: 8, maxSize: 512);

            return new FacadeTextureSet
            {
                albedo = AssetDatabase.LoadAssetAtPath<Texture2D>(paths.albedo),
                normal = AssetDatabase.LoadAssetAtPath<Texture2D>(paths.normal),
                metallicSmoothness = AssetDatabase.LoadAssetAtPath<Texture2D>(paths.metallic),
                emission = AssetDatabase.LoadAssetAtPath<Texture2D>(paths.emission),
            };
        }

        /// <summary>
        /// One tile represents a 52m x 52m city grid module:
        /// - 8m road half-width on each border -> 16m total 4-lane asphalt avenue between adjacent blocks
        /// - 2.5m sidewalk border (visually reinforced by 3D raised sidewalk blocks in Demo)
        /// - 31m x 31m interior city block paved plaza with subtle drainage/slab variation
        /// </summary>
        private static Texture2D GenerateUrbanGroundTile(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: true);
            Color asphaltDark = new Color(0.11f, 0.115f, 0.13f, 1f);
            Color asphaltLight = new Color(0.155f, 0.16f, 0.175f, 1f);
            Color tireWear = new Color(0.085f, 0.09f, 0.10f, 1f);
            Color sidewalk = new Color(0.42f, 0.41f, 0.39f, 1f);
            Color curb = new Color(0.56f, 0.55f, 0.52f, 1f);
            Color plazaBase = new Color(0.32f, 0.32f, 0.33f, 1f);
            Color plazaJoint = new Color(0.24f, 0.24f, 0.26f, 1f);
            Color laneWhite = new Color(0.86f, 0.87f, 0.88f, 1f);
            Color laneYellow = new Color(0.92f, 0.72f, 0.18f, 1f);

            // 8m / 52m = 0.1538 road edge; 10.5m / 52m = 0.2019 sidewalk inner edge
            float roadEdge = 8.0f / 52.0f;
            float sidewalkEdge = 10.5f / 52.0f;
            float crosswalkStart = roadEdge + 0.008f;
            float crosswalkEnd = roadEdge + 0.048f;
            float stopBarStart = crosswalkEnd + 0.010f;
            float stopBarEnd = stopBarStart + 0.010f;

            var pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                float v = (float)y / size;
                float dv = Mathf.Min(v, 1f - v);

                for (int x = 0; x < size; x++)
                {
                    float u = (float)x / size;
                    float du = Mathf.Min(u, 1f - u);
                    float dEdge = Mathf.Min(du, dv);

                    float coarse = Mathf.PerlinNoise(u * 20f + 4.2f, v * 20f + 9.7f);
                    float fine = Mathf.PerlinNoise(u * 96f + 1.3f, v * 96f + 5.1f);
                    float grain = coarse * 0.6f + fine * 0.4f;

                    Color c;
                    if (dEdge < roadEdge)
                    {
                        c = Color.Lerp(asphaltDark, asphaltLight, grain);

                        // Subtle tire tracks along the two traffic lanes
                        bool inHStreet = dv < roadEdge && du > roadEdge;
                        bool inVStreet = du < roadEdge && dv > roadEdge;
                        if (inHStreet)
                        {
                            float lanePos = dv / roadEdge; // 0..1 across half-avenue
                            float wear = Mathf.Exp(-Mathf.Pow((lanePos - 0.28f) * 10f, 2f)) +
                                         Mathf.Exp(-Mathf.Pow((lanePos - 0.72f) * 10f, 2f));
                            c = Color.Lerp(c, tireWear, Mathf.Clamp01(wear * 0.35f));
                        }
                        else if (inVStreet)
                        {
                            float lanePos = du / roadEdge;
                            float wear = Mathf.Exp(-Mathf.Pow((lanePos - 0.28f) * 10f, 2f)) +
                                         Mathf.Exp(-Mathf.Pow((lanePos - 0.72f) * 10f, 2f));
                            c = Color.Lerp(c, tireWear, Mathf.Clamp01(wear * 0.35f));
                        }

                        // Double yellow avenue centerline (avenue center lies directly on tile seam)
                        bool onHCenter = dv >= 0.003f && dv <= 0.011f && du > stopBarEnd;
                        bool onVCenter = du >= 0.003f && du <= 0.011f && dv > stopBarEnd;
                        if (onHCenter || onVCenter)
                        {
                            c = Color.Lerp(laneYellow, c, 0.12f * fine);
                        }

                        // White dashed lane divider between inner & outer lane
                        float midLane = roadEdge * 0.50f;
                        bool onHDash = Mathf.Abs(dv - midLane) < 0.0038f && du > stopBarEnd && ((x / 32) % 2 == 0);
                        bool onVDash = Mathf.Abs(du - midLane) < 0.0038f && dv > stopBarEnd && ((y / 32) % 2 == 0);
                        if (onHDash || onVDash)
                        {
                            c = Color.Lerp(laneWhite, c, 0.12f * fine);
                        }

                        // White curb gutter edge line
                        bool onHGutter = Mathf.Abs(dv - (roadEdge - 0.007f)) < 0.003f && du > crosswalkEnd;
                        bool onVGutter = Mathf.Abs(du - (roadEdge - 0.007f)) < 0.003f && dv > crosswalkEnd;
                        if (onHGutter || onVGutter)
                        {
                            c = Color.Lerp(laneWhite, c, 0.35f);
                        }

                        // Crisp zebra crosswalks right outside intersections
                        bool hCrosswalk = dv < roadEdge - 0.014f && dv > 0.014f && du >= crosswalkStart && du <= crosswalkEnd && ((y / 14) % 2 == 0);
                        bool vCrosswalk = du < roadEdge - 0.014f && du > 0.014f && dv >= crosswalkStart && dv <= crosswalkEnd && ((x / 14) % 2 == 0);
                        if (hCrosswalk || vCrosswalk)
                        {
                            c = Color.Lerp(laneWhite, c, 0.15f * fine);
                        }

                        // Stop bars just behind crosswalks
                        bool hStop = dv > 0.014f && dv < roadEdge - 0.012f && du >= stopBarStart && du <= stopBarEnd;
                        bool vStop = du > 0.014f && du < roadEdge - 0.012f && dv >= stopBarStart && dv <= stopBarEnd;
                        if (hStop || vStop)
                        {
                            c = Color.Lerp(laneWhite, c, 0.18f * fine);
                        }
                    }
                    else if (dEdge < sidewalkEdge)
                    {
                        bool isCurb = (dEdge - roadEdge) < 0.0075f;
                        bool slabJoint = (x % 32 == 0) || (y % 32 == 0);
                        c = isCurb
                            ? curb
                            : (slabJoint ? plazaJoint : Color.Lerp(sidewalk, plazaBase, grain * 0.25f));
                    }
                    else
                    {
                        bool majorGrid = (x % 64 == 0) || (y % 64 == 0);
                        bool minorGrid = (x % 32 == 0) || (y % 32 == 0);
                        c = Color.Lerp(plazaBase, sidewalk, grain * 0.20f);
                        if (majorGrid) c = Color.Lerp(c, plazaJoint, 0.65f);
                        else if (minorGrid) c = Color.Lerp(c, plazaJoint, 0.28f);
                    }

                    pixels[y * size + x] = c;
                }
            }

            tex.SetPixels(pixels);
            tex.Apply();
            return tex;
        }

        private static FacadePathSet GenerateFacadePbrSet(
            string prefix,
            int size,
            Color wallBase,
            Color wallAccent,
            Color glassDark,
            Color glassReflect,
            Color litWarm,
            Color litCool,
            int cols,
            int rows,
            float wallSmooth,
            float wallMetal,
            float glassSmooth,
            float glassMetal,
            float frameX,
            float sillBottom,
            float lintelTop,
            float litChance,
            bool isBrick,
            int seed)
        {
            var albedo = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: true);
            var metallic = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: true);
            var emission = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: true);

            var albedoPx = new Color[size * size];
            var metalPx = new Color[size * size];
            var emitPx = new Color[size * size];
            var height = new float[size, size];

            float cellW = (float)size / cols;
            float cellH = (float)size / rows;

            for (int y = 0; y < size; y++)
            {
                int row = Mathf.Min(rows - 1, Mathf.FloorToInt(y / cellH));
                float fy = (y - row * cellH) / cellH; // 0 = floor bottom, 1 = ceiling

                for (int x = 0; x < size; x++)
                {
                    int col = Mathf.Min(cols - 1, Mathf.FloorToInt(x / cellW));
                    float fx = (x - col * cellW) / cellW;

                    float u = (float)x / size;
                    float v = (float)y / size;
                    float macroNoise = Mathf.PerlinNoise(u * 14f + seed, v * 14f + seed * 0.7f);
                    float microNoise = Mathf.PerlinNoise(u * 72f + seed * 1.9f, v * 72f + seed * 2.3f);

                    bool inWinX = fx > frameX && fx < (1f - frameX);
                    bool inWinY = fy > sillBottom && fy < lintelTop;
                    bool isWindow = inWinX && inWinY;

                    // Vertical & horizontal thin window mullions inside large glass panes
                    bool isInnerMullion = isWindow && (
                        Mathf.Abs(fx - 0.5f) < 0.022f ||
                        Mathf.Abs(fy - (sillBottom + (lintelTop - sillBottom) * 0.68f)) < 0.018f
                    );

                    Color colAlbedo;
                    Color colEmit = Color.black;
                    float mVal;
                    float sVal;
                    float hVal;

                    if (isWindow && !isInnerMullion)
                    {
                        float winU = (fx - frameX) / Mathf.Max(0.01f, 1f - 2f * frameX);
                        float winV = (fy - sillBottom) / Mathf.Max(0.01f, lintelTop - sillBottom);

                        int winHash = ((col * 73856093) ^ (row * 19349663) ^ (seed * 83492791)) & 0x7fffffff;
                        float r = (winHash % 1000) / 1000f;
                        float r2 = ((winHash / 1000) % 1000) / 1000f;

                        // Subtle blinds lowered in upper portion of some windows
                        bool hasBlind = r2 > 0.58f && winV > (0.55f + (r2 - 0.58f) * 0.7f);
                        bool isLit = r > (1f - litChance);

                        // Sky/horizon reflection gradient across glass pane
                        Color pane = Color.Lerp(glassDark, glassReflect, Mathf.Clamp01(winV * 0.85f + winU * 0.15f));
                        if (hasBlind)
                        {
                            float slat = Mathf.Sin(winV * 55f) * 0.04f;
                            pane = Color.Lerp(pane, new Color(0.55f, 0.53f, 0.50f), 0.35f + slat);
                        }

                        if (isLit)
                        {
                            Color roomLight = (r2 > 0.30f) ? litWarm : litCool;
                            float roomFalloff = Mathf.Lerp(0.75f, 1.05f, 1f - Mathf.Abs(winU - 0.5f) * 1.1f);
                            float blindMask = hasBlind ? 0.42f : 1.0f;
                            colAlbedo = Color.Lerp(pane, roomLight, 0.60f * blindMask);
                            colEmit = roomLight * (0.48f * roomFalloff * blindMask);
                            colEmit.a = 1f;
                        }
                        else
                        {
                            colAlbedo = pane * Mathf.Lerp(0.92f, 1.08f, macroNoise);
                        }

                        colAlbedo.a = 1f;
                        mVal = glassMetal;
                        sVal = hasBlind ? glassSmooth * 0.75f : glassSmooth;
                        hVal = 0.22f; // Window pane recessed behind facade wall!
                    }
                    else if (isInnerMullion)
                    {
                        colAlbedo = wallAccent * 0.85f;
                        colAlbedo.a = 1f;
                        mVal = Mathf.Max(wallMetal, 0.35f);
                        sVal = 0.45f;
                        hVal = 0.55f;
                    }
                    else
                    {
                        // Facade wall / structural spandrel / sill / brick courses
                        colAlbedo = Color.Lerp(wallBase, wallAccent, macroNoise * 0.32f + microNoise * 0.16f);
                        mVal = wallMetal;
                        sVal = wallSmooth;
                        hVal = 0.85f + microNoise * 0.08f;

                        // Recessed horizontal floor-slab seam at bottom of each floor
                        if (fy < 0.045f || fy > 0.965f)
                        {
                            colAlbedo = Color.Lerp(colAlbedo, wallAccent, 0.55f);
                            hVal = 0.58f;
                        }
                        // Protruding stone/metal window sill right beneath each window
                        else if (inWinX && fy >= sillBottom - 0.065f && fy <= sillBottom)
                        {
                            colAlbedo = Color.Lerp(wallBase, Color.white, 0.14f);
                            hVal = 1.0f;
                        }
                        // Vertical panel joint along bay edges
                        else if (fx < 0.025f || fx > 0.975f)
                        {
                            colAlbedo = Color.Lerp(colAlbedo, wallAccent, 0.42f);
                            hVal = 0.65f;
                        }

                        if (isBrick)
                        {
                            int brickRow = y / 6;
                            int brickX = (x + (brickRow % 2) * 8) % 16;
                            int brickY = y % 6;
                            bool mortar = brickX == 0 || brickY == 0;
                            if (mortar)
                            {
                                colAlbedo = new Color(0.56f, 0.53f, 0.49f, 1f);
                                hVal = 0.68f;
                            }
                            else
                            {
                                int bHash = ((brickRow * 2971) ^ ((x / 16) * 7919) ^ seed) & 255;
                                float bVar = (bHash / 255f - 0.5f) * 0.14f;
                                colAlbedo = new Color(
                                    Mathf.Clamp01(colAlbedo.r + bVar),
                                    Mathf.Clamp01(colAlbedo.g + bVar * 0.7f),
                                    Mathf.Clamp01(colAlbedo.b + bVar * 0.5f),
                                    1f);
                            }
                        }

                        colAlbedo.a = 1f;
                    }

                    int idx = y * size + x;
                    albedoPx[idx] = colAlbedo;
                    metalPx[idx] = new Color(mVal, mVal, mVal, sVal);
                    emitPx[idx] = colEmit;
                    height[x, y] = hVal;
                }
            }

            albedo.SetPixels(albedoPx);
            albedo.Apply();

            metallic.SetPixels(metalPx);
            metallic.Apply();

            emission.SetPixels(emitPx);
            emission.Apply();

            Texture2D normalTex = GenerateNormalMapFromHeight(height, size, size, strength: 3.4f);

            var paths = new FacadePathSet
            {
                albedo = $"{TexturesDir}/{prefix}_Albedo.png",
                normal = $"{TexturesDir}/{prefix}_Normal.png",
                metallic = $"{TexturesDir}/{prefix}_Metallic.png",
                emission = $"{TexturesDir}/{prefix}_Emission.png",
            };

            SavePng(paths.albedo, albedo);
            SavePng(paths.normal, normalTex);
            SavePng(paths.metallic, metallic);
            SavePng(paths.emission, emission);
            return paths;
        }

        private static void GenerateRoofTextures(int size, string albedoPath, string normalPath)
        {
            var albedo = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: true);
            var px = new Color[size * size];
            var height = new float[size, size];

            Color tarDark = new Color(0.18f, 0.185f, 0.195f, 1f);
            Color gravelMid = new Color(0.27f, 0.275f, 0.285f, 1f);
            Color seamDark = new Color(0.12f, 0.125f, 0.135f, 1f);

            for (int y = 0; y < size; y++)
            {
                float v = (float)y / size;
                for (int x = 0; x < size; x++)
                {
                    float u = (float)x / size;
                    float blotch = Mathf.PerlinNoise(u * 8f + 2.1f, v * 8f + 6.3f);
                    float gravel = Mathf.PerlinNoise(u * 64f + 11.4f, v * 64f + 3.9f);
                    float fine = Mathf.PerlinNoise(u * 140f + 5.0f, v * 140f + 8.0f);

                    bool seam = (x % 128 < 2) || (y % 128 < 2);
                    Color c = Color.Lerp(tarDark, gravelMid, blotch * 0.55f + gravel * 0.35f + fine * 0.10f);
                    float h = 0.5f + gravel * 0.28f + fine * 0.12f;
                    if (seam)
                    {
                        c = Color.Lerp(c, seamDark, 0.65f);
                        h = 0.32f;
                    }
                    c.a = 1f;
                    px[y * size + x] = c;
                    height[x, y] = h;
                }
            }

            albedo.SetPixels(px);
            albedo.Apply();

            SavePng(albedoPath, albedo);
            SavePng(normalPath, GenerateNormalMapFromHeight(height, size, size, strength: 2.2f));
        }

        private static Texture2D GenerateNormalMapFromHeight(float[,] height, int w, int h, float strength)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: true);
            var px = new Color[w * h];

            for (int y = 0; y < h; y++)
            {
                int ym = (y - 1 + h) % h;
                int yp = (y + 1) % h;
                for (int x = 0; x < w; x++)
                {
                    int xm = (x - 1 + w) % w;
                    int xp = (x + 1) % w;

                    float dx = (height[xp, y] - height[xm, y]) * strength;
                    float dy = (height[x, yp] - height[x, ym]) * strength;
                    Vector3 n = new Vector3(-dx, -dy, 1.0f).normalized;

                    px[y * w + x] = new Color(
                        n.x * 0.5f + 0.5f,
                        n.y * 0.5f + 0.5f,
                        n.z * 0.5f + 0.5f,
                        1f);
                }
            }

            tex.SetPixels(px);
            tex.Apply();
            return tex;
        }

        private static Texture2D GenerateHelipadTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: true);
            var pixels = new Color[size * size];
            Color pad = new Color(0.15f, 0.17f, 0.20f, 1f);
            Color padOuter = new Color(0.24f, 0.26f, 0.28f, 1f);
            Color yellow = new Color(0.95f, 0.78f, 0.14f, 1f);
            Color white = new Color(0.94f, 0.96f, 0.98f, 1f);
            Color emerald = new Color(0.12f, 0.86f, 0.48f, 1f);

            for (int y = 0; y < size; y++)
            {
                float ny = ((float)y / size - 0.5f) * 2f;
                for (int x = 0; x < size; x++)
                {
                    float nx = ((float)x / size - 0.5f) * 2f;
                    float r = Mathf.Sqrt(nx * nx + ny * ny);
                    float grain = Mathf.PerlinNoise(nx * 24f + 5f, ny * 24f + 9f);
                    Color c = Color.Lerp(r < 0.88f ? pad : padOuter, padOuter, grain * 0.18f);

                    if (r >= 0.88f && r <= 0.95f) c = emerald;
                    else if (r >= 0.68f && r <= 0.75f) c = yellow;

                    bool leftBar = Mathf.Abs(nx + 0.22f) < 0.075f && Mathf.Abs(ny) < 0.36f;
                    bool rightBar = Mathf.Abs(nx - 0.22f) < 0.075f && Mathf.Abs(ny) < 0.36f;
                    bool midBar = Mathf.Abs(ny) < 0.075f && Mathf.Abs(nx) < 0.24f;
                    if (leftBar || rightBar || midBar) c = white;

                    c.a = 1f;
                    pixels[y * size + x] = c;
                }
            }

            tex.SetPixels(pixels);
            tex.Apply();
            return tex;
        }

        private static Texture2D GenerateBaseUrbanGroundTile(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: true);
            var px = new Color[size * size];
            Color stoneA = new Color(0.36f, 0.35f, 0.33f, 1f);
            Color stoneB = new Color(0.43f, 0.41f, 0.39f, 1f);
            Color joint = new Color(0.28f, 0.27f, 0.26f, 1f);

            for (int y = 0; y < size; y++)
            {
                float v = (float)y / size;
                for (int x = 0; x < size; x++)
                {
                    float u = (float)x / size;
                    float n1 = Mathf.PerlinNoise(u * 12f + 1.7f, v * 12f + 4.3f);
                    float n2 = Mathf.PerlinNoise(u * 64f + 8.1f, v * 64f + 2.9f);
                    Color c = Color.Lerp(stoneA, stoneB, n1 * 0.65f + n2 * 0.35f);
                    if ((x % 64 == 0) || (y % 64 == 0)) c = Color.Lerp(c, joint, 0.32f);
                    c.a = 1f;
                    px[y * size + x] = c;
                }
            }
            tex.SetPixels(px);
            tex.Apply();
            return tex;
        }

        /// <summary>
        /// Continuous curved-road ribbon texture: u in [0..1] spans curb -> asphalt lanes -> dashed center -> curb.
        /// </summary>
        private static Texture2D GenerateRoadRibbonTile(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: true);
            var px = new Color[size * size];
            Color curb = new Color(0.55f, 0.53f, 0.50f, 1f);
            Color asphaltDark = new Color(0.11f, 0.115f, 0.13f, 1f);
            Color asphaltLight = new Color(0.165f, 0.17f, 0.185f, 1f);
            Color tire = new Color(0.08f, 0.085f, 0.095f, 1f);
            Color whiteLine = new Color(0.86f, 0.87f, 0.88f, 1f);

            for (int y = 0; y < size; y++)
            {
                float v = (float)y / size;
                for (int x = 0; x < size; x++)
                {
                    float u = (float)x / size;
                    float edgeDist = Mathf.Min(u, 1f - u);
                    float grain = Mathf.PerlinNoise(u * 36f + 3.3f, v * 36f + 7.1f) * 0.6f +
                                  Mathf.PerlinNoise(u * 110f + 1.1f, v * 110f + 4.9f) * 0.4f;

                    Color c;
                    if (edgeDist < 0.055f)
                    {
                        c = Color.Lerp(curb, asphaltLight, grain * 0.15f);
                    }
                    else
                    {
                        c = Color.Lerp(asphaltDark, asphaltLight, grain);
                        float wear = Mathf.Exp(-Mathf.Pow((u - 0.28f) * 9f, 2f)) +
                                     Mathf.Exp(-Mathf.Pow((u - 0.72f) * 9f, 2f));
                        c = Color.Lerp(c, tire, Mathf.Clamp01(wear * 0.35f));

                        // Crisp white edge lines
                        if (Mathf.Abs(edgeDist - 0.078f) < 0.010f)
                        {
                            c = Color.Lerp(whiteLine, c, 0.22f);
                        }
                        // Dashed centerline along u = 0.50
                        if (Mathf.Abs(u - 0.50f) < 0.012f && ((y / 64) % 2 == 0))
                        {
                            c = Color.Lerp(whiteLine, c, 0.14f);
                        }
                    }
                    c.a = 1f;
                    px[y * size + x] = c;
                }
            }
            tex.SetPixels(px);
            tex.Apply();
            return tex;
        }

        private static Texture2D GenerateRailBallastTile(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: true);
            var px = new Color[size * size];
            Color gravelA = new Color(0.24f, 0.23f, 0.22f, 1f);
            Color gravelB = new Color(0.36f, 0.35f, 0.33f, 1f);
            Color sleeper = new Color(0.22f, 0.17f, 0.13f, 1f);

            for (int y = 0; y < size; y++)
            {
                float v = (float)y / size;
                bool onSleeper = (y % 28) < 9;
                for (int x = 0; x < size; x++)
                {
                    float u = (float)x / size;
                    float g = Mathf.PerlinNoise(u * 60f + 2f, v * 60f + 5f);
                    Color c = Color.Lerp(gravelA, gravelB, g);
                    if (onSleeper && u > 0.16f && u < 0.84f)
                    {
                        c = Color.Lerp(sleeper, gravelA, g * 0.25f);
                    }
                    c.a = 1f;
                    px[y * size + x] = c;
                }
            }
            tex.SetPixels(px);
            tex.Apply();
            return tex;
        }

        private static Texture2D GenerateParkGrassTile(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: true);
            var px = new Color[size * size];
            Color grassDeep = new Color(0.20f, 0.33f, 0.15f, 1f);
            Color grassWarm = new Color(0.32f, 0.42f, 0.19f, 1f);
            Color dryPatch = new Color(0.38f, 0.39f, 0.21f, 1f);

            for (int y = 0; y < size; y++)
            {
                float v = (float)y / size;
                for (int x = 0; x < size; x++)
                {
                    float u = (float)x / size;
                    float macro = Mathf.PerlinNoise(u * 8f + 3f, v * 8f + 7f);
                    float fine = Mathf.PerlinNoise(u * 75f + 1f, v * 75f + 9f);
                    Color c = Color.Lerp(grassDeep, grassWarm, macro * 0.7f + fine * 0.3f);
                    if (macro > 0.72f) c = Color.Lerp(c, dryPatch, (macro - 0.72f) * 1.4f);
                    c.a = 1f;
                    px[y * size + x] = c;
                }
            }
            tex.SetPixels(px);
            tex.Apply();
            return tex;
        }

        private static void SavePng(string assetPath, Texture2D tex)
        {
            byte[] png = tex.EncodeToPNG();
            File.WriteAllBytes(assetPath, png);
            Object.DestroyImmediate(tex);
        }

        private static void ConfigureTextureImport(
            string assetPath,
            TextureImporterType type,
            bool repeat,
            bool srgb,
            int aniso,
            int maxSize)
        {
            var importer = AssetImporter.GetAtPath(assetPath) as TextureImporter;
            if (importer == null) return;
            importer.textureType = type;
            importer.sRGBTexture = srgb;
            importer.wrapMode = repeat ? TextureWrapMode.Repeat : TextureWrapMode.Clamp;
            importer.filterMode = FilterMode.Trilinear;
            importer.anisoLevel = aniso;
            importer.mipmapEnabled = true;
            importer.maxTextureSize = maxSize;
            importer.SaveAndReimport();
        }
    }
}
#endif
