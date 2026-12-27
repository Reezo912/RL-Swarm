#if UNITY_EDITOR
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace RLSwarm.Editor
{
    /// <summary>
    /// Configures Unity 6 URP 17.0.4 for serious photorealistic C-UAS / Defense simulation:
    /// - Linear Color Space + HDR + 4K 4-cascade soft shadows out to 420m
    /// - Screen Space Ambient Occlusion (SSAO) Renderer Feature for crisp architectural contact shadows
    /// - Global ACES Filmic Tonemapping + documentary neutral Color Adjustments + subtle Bloom & Vignette
    /// - Real Poly Haven 2K photographic Pure Sky HDRI Cubemap + scene ReflectionProbe
    /// - Proper sRGB / Linear / NormalMap / Aniso 8 import settings for all Assets/Textures/RealWorld/ assets
    /// </summary>
    public static class UrpGraphicsConfigurator
    {
        public const string SettingsDir = "Assets/Settings";
        public const string RealTexturesDir = "Assets/Textures/RealWorld";
        private const string RendererAssetPath = SettingsDir + "/RLSwarm_URP_Renderer.asset";
        private const string PipelineAssetPath = SettingsDir + "/RLSwarm_URP_Asset.asset";
        private const string PostProfilePath = SettingsDir + "/RLSwarm_DefensePostProcess.asset";
        private const string SkyboxMatPath = "Assets/Materials/Mat_Sky_DaylightHDRI.mat";

        public static void EnsureUrpAndRealWorldTexturesReady()
        {
            Directory.CreateDirectory(SettingsDir);
            Directory.CreateDirectory("Assets/Materials");

            if (PlayerSettings.colorSpace != ColorSpace.Linear)
            {
                PlayerSettings.colorSpace = ColorSpace.Linear;
            }

            AssetDatabase.Refresh();
            ConfigureRealWorldTextureImporters();

            UniversalRendererData rendererData = EnsureRendererDataWithSsao();
            UniversalRenderPipelineAsset urpAsset = EnsureUrpAsset(rendererData);

            GraphicsSettings.defaultRenderPipeline = urpAsset;
            int prevQuality = QualitySettings.GetQualityLevel();
            int qualityCount = QualitySettings.names != null ? QualitySettings.names.Length : 0;
            for (int i = 0; i < qualityCount; i++)
            {
                QualitySettings.SetQualityLevel(i, applyExpensiveChanges: false);
                QualitySettings.renderPipeline = urpAsset;
            }
            if (prevQuality >= 0 && prevQuality < qualityCount)
            {
                QualitySettings.SetQualityLevel(prevQuality, applyExpensiveChanges: false);
            }

            EnsureDefensePostProcessProfile();
            AssetDatabase.SaveAssets();
        }

        public static Material EnsureDaylightHdriSkyboxMaterial()
        {
            string hdrPath = RealTexturesDir + "/Sky_Daylight_PureSky.hdr";
            Cubemap skyCube = AssetDatabase.LoadAssetAtPath<Cubemap>(hdrPath);

            Shader skyShader = skyCube != null
                ? Shader.Find("Skybox/Cubemap")
                : Shader.Find("Skybox/Procedural");

            Material mat = AssetDatabase.LoadAssetAtPath<Material>(SkyboxMatPath);
            if (mat == null)
            {
                mat = new Material(skyShader);
                AssetDatabase.CreateAsset(mat, SkyboxMatPath);
            }
            else if (mat.shader != skyShader && skyShader != null)
            {
                mat.shader = skyShader;
            }

            if (skyCube != null)
            {
                mat.SetTexture("_Tex", skyCube);
                mat.SetColor("_Tint", new Color(0.54f, 0.56f, 0.58f, 1f));
                mat.SetFloat("_Exposure", 1.05f);
                mat.SetFloat("_Rotation", 125f);
            }
            else
            {
                mat.SetFloat("_SunSize", 0.025f);
                mat.SetFloat("_SunSizeConvergence", 8f);
                mat.SetFloat("_AtmosphereThickness", 0.95f);
                mat.SetColor("_SkyTint", new Color(0.46f, 0.54f, 0.64f));
                mat.SetColor("_GroundColor", new Color(0.24f, 0.25f, 0.27f));
                mat.SetFloat("_Exposure", 1.05f);
            }

            EditorUtility.SetDirty(mat);
            return mat;
        }

        public static void ConfigureDefenseDaylightScene(Camera mainCam, bool isDemoShowcase, Vector3 arenaCenter)
        {
            EnsureUrpAndRealWorldTexturesReady();
            Material skyMat = EnsureDaylightHdriSkyboxMaterial();

            RenderSettings.skybox = skyMat;
            RenderSettings.ambientMode = AmbientMode.Skybox;
            RenderSettings.ambientIntensity = 1.12f;
            RenderSettings.reflectionIntensity = 1.15f;
            RenderSettings.defaultReflectionMode = DefaultReflectionMode.Skybox;

            // Crisp realistic atmospheric distance haze (cool neutral-blue daylight, never orange cartoon fog)
            RenderSettings.fog = isDemoShowcase;
            if (isDemoShowcase)
            {
                RenderSettings.fogMode = FogMode.ExponentialSquared;
                RenderSettings.fogColor = new Color(0.75f, 0.81f, 0.88f, 1f);
                RenderSettings.fogDensity = 0.00042f;
            }

            // Crisp mid-morning / early-afternoon defense-sim sun (~38 deg elevation -> sharp architectural relief & legible shadow bounce)
            Light[] lights = Object.FindObjectsByType<Light>(FindObjectsSortMode.None);
            Light sun = null;
            for (int i = 0; i < lights.Length; i++)
            {
                if (lights[i].type == LightType.Directional)
                {
                    sun = lights[i];
                    break;
                }
            }
            if (sun == null)
            {
                var sunGo = new GameObject("Directional Sun");
                sun = sunGo.AddComponent<Light>();
                sun.type = LightType.Directional;
            }
            sun.transform.rotation = Quaternion.Euler(38f, -38f, 0f);
            sun.color = new Color(1.0f, 0.97f, 0.92f);
            sun.intensity = 2.85f;
            sun.shadows = LightShadows.Soft;
            sun.shadowStrength = 0.80f;
            sun.shadowBias = 0.04f;
            sun.shadowNormalBias = 0.35f;
            RenderSettings.sun = sun;

            // Global ACES Post-Processing Volume + real sky/building ReflectionProbe (Demo/Showcase)
            if (isDemoShowcase)
            {
                VolumeProfile profile = EnsureDefensePostProcessProfile();
                GameObject volGo = new GameObject("GlobalPostProcess_DefenseACES");
                var vol = volGo.AddComponent<Volume>();
                vol.isGlobal = true;
                vol.priority = 10f;
                vol.sharedProfile = profile;

                GameObject probeGo = new GameObject("UrbanReflectionProbe");
                probeGo.transform.position = arenaCenter + new Vector3(0f, 38f, 0f);
                var probe = probeGo.AddComponent<ReflectionProbe>();
                probe.mode = ReflectionProbeMode.Realtime;
                probe.refreshMode = ReflectionProbeRefreshMode.OnAwake;
                probe.timeSlicingMode = ReflectionProbeTimeSlicingMode.AllFacesAtOnce;
                probe.size = new Vector3(780f, 220f, 780f);
                probe.resolution = 256;
                probe.intensity = 1.0f;
                probe.hdr = true;
            }

            if (mainCam != null)
            {
                mainCam.allowHDR = true;
                mainCam.allowMSAA = true;
                mainCam.backgroundColor = new Color(0.62f, 0.69f, 0.77f, 1f);
                var camData = mainCam.GetComponent<UniversalAdditionalCameraData>();
                if (camData == null) camData = mainCam.gameObject.AddComponent<UniversalAdditionalCameraData>();
                camData.renderPostProcessing = isDemoShowcase;
                camData.antialiasing = isDemoShowcase ? AntialiasingMode.TemporalAntiAliasing : AntialiasingMode.None;
                camData.antialiasingQuality = AntialiasingQuality.High;
                camData.requiresDepthOption = isDemoShowcase ? CameraOverrideOption.On : CameraOverrideOption.UsePipelineSettings;
            }

            DynamicGI.UpdateEnvironment();
        }

        public static Shader GetLitShader()
        {
            Shader s = Shader.Find("Universal Render Pipeline/Lit");
            if (s != null) return s;
            return Shader.Find("Standard");
        }

        public static Shader GetUnlitShader()
        {
            Shader s = Shader.Find("Universal Render Pipeline/Unlit");
            if (s != null) return s;
            return Shader.Find("Unlit/Color");
        }

        /// <summary>
        /// Creates or updates a persistent URP/Lit material wired to Albedo, Normal, MetallicSmoothness, and AO maps.
        /// </summary>
        public static Material SaveUrpLitMaterial(
            string matPath,
            Color baseColor,
            float metallic,
            float smoothness,
            string albedoPath = null,
            string normalPath = null,
            string maskPath = null,
            string aoPath = null,
            float normalScale = 1.0f,
            float occlusionStrength = 0.85f,
            Color? emission = null,
            bool transparent = false,
            Vector2? tiling = null)
        {
            Shader shader = GetLitShader();
            Material mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            if (mat == null)
            {
                mat = new Material(shader);
                AssetDatabase.CreateAsset(mat, matPath);
            }
            else if (mat.shader != shader && shader != null)
            {
                mat.shader = shader;
            }

            mat.SetColor("_BaseColor", baseColor);
            mat.SetColor("_Color", baseColor);
            mat.SetFloat("_Metallic", metallic);
            mat.SetFloat("_Smoothness", smoothness);
            mat.SetFloat("_EnvironmentReflections", 1f);
            mat.SetFloat("_SpecularHighlights", 1f);

            Texture2D albedoTex = !string.IsNullOrEmpty(albedoPath) ? AssetDatabase.LoadAssetAtPath<Texture2D>(albedoPath) : null;
            Texture2D normalTex = !string.IsNullOrEmpty(normalPath) ? AssetDatabase.LoadAssetAtPath<Texture2D>(normalPath) : null;
            Texture2D maskTex = !string.IsNullOrEmpty(maskPath) ? AssetDatabase.LoadAssetAtPath<Texture2D>(maskPath) : null;
            Texture2D aoTex = !string.IsNullOrEmpty(aoPath) ? AssetDatabase.LoadAssetAtPath<Texture2D>(aoPath) : null;

            mat.SetTexture("_BaseMap", albedoTex);
            mat.SetTexture("_MainTex", albedoTex);

            if (tiling.HasValue)
            {
                mat.SetTextureScale("_BaseMap", tiling.Value);
                mat.SetTextureScale("_MainTex", tiling.Value);
            }

            if (normalTex != null)
            {
                mat.SetTexture("_BumpMap", normalTex);
                mat.SetFloat("_BumpScale", normalScale);
                mat.EnableKeyword("_NORMALMAP");
            }
            else
            {
                mat.SetTexture("_BumpMap", null);
                mat.DisableKeyword("_NORMALMAP");
            }

            if (maskTex != null)
            {
                mat.SetTexture("_MetallicGlossMap", maskTex);
                mat.SetFloat("_SmoothnessTextureChannel", 0f); // Metallic Alpha
                mat.EnableKeyword("_METALLICSPECGLOSSMAP");
            }
            else
            {
                mat.SetTexture("_MetallicGlossMap", null);
                mat.DisableKeyword("_METALLICSPECGLOSSMAP");
            }

            if (aoTex != null)
            {
                mat.SetTexture("_OcclusionMap", aoTex);
                mat.SetFloat("_OcclusionStrength", occlusionStrength);
                mat.EnableKeyword("_OCCLUSIONMAP");
            }
            else
            {
                mat.SetTexture("_OcclusionMap", null);
                mat.DisableKeyword("_OCCLUSIONMAP");
            }

            if (emission.HasValue)
            {
                mat.EnableKeyword("_EMISSION");
                mat.SetColor("_EmissionColor", emission.Value);
                mat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive;
            }
            else
            {
                mat.DisableKeyword("_EMISSION");
                mat.SetColor("_EmissionColor", Color.black);
            }

            if (transparent)
            {
                mat.SetFloat("_Surface", 1f); // Transparent in URP Lit
                mat.SetFloat("_Blend", 0f);   // Alpha
                mat.SetFloat("_ZWrite", 0f);
                mat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
                mat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
                mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                mat.renderQueue = (int)RenderQueue.Transparent;
            }
            else
            {
                mat.SetFloat("_Surface", 0f);
                mat.SetFloat("_ZWrite", 1f);
                mat.SetInt("_SrcBlend", (int)BlendMode.One);
                mat.SetInt("_DstBlend", (int)BlendMode.Zero);
                mat.DisableKeyword("_SURFACE_TYPE_TRANSPARENT");
                mat.renderQueue = -1;
            }

            EditorUtility.SetDirty(mat);
            return mat;
        }

        private static UniversalRendererData EnsureRendererDataWithSsao()
        {
            UniversalRendererData rendererData = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(RendererAssetPath);
            if (rendererData == null)
            {
                rendererData = ScriptableObject.CreateInstance<UniversalRendererData>();
                AssetDatabase.CreateAsset(rendererData, RendererAssetPath);
            }

            // Ensure ScreenSpaceAmbientOcclusion feature exists on the URP Renderer
            ScreenSpaceAmbientOcclusion ssao = null;
            if (rendererData.rendererFeatures != null)
            {
                for (int i = 0; i < rendererData.rendererFeatures.Count; i++)
                {
                    if (rendererData.rendererFeatures[i] is ScreenSpaceAmbientOcclusion existing)
                    {
                        ssao = existing;
                        break;
                    }
                }
            }

            if (ssao == null)
            {
                ssao = ScriptableObject.CreateInstance<ScreenSpaceAmbientOcclusion>();
                ssao.name = "ScreenSpaceAmbientOcclusion";
                AssetDatabase.AddObjectToAsset(ssao, rendererData);
                rendererData.rendererFeatures.Add(ssao);
            }

            // Tune SSAO for realistic architectural contact shadows (buildings meeting streets & rooftop parapets)
            var ssaoSo = new SerializedObject(ssao);
            SetFloatProp(ssaoSo, "m_Settings.Intensity", 0.78f);
            SetFloatProp(ssaoSo, "m_Settings.Radius", 0.90f);
            SetFloatProp(ssaoSo, "m_Settings.DirectLightingStrength", 0.16f);
            SetFloatProp(ssaoSo, "m_Settings.Falloff", 190f);
            SetBoolProp(ssaoSo, "m_Settings.Downsample", false);
            SetBoolProp(ssaoSo, "m_Settings.AfterOpaque", false);
            ssaoSo.ApplyModifiedPropertiesWithoutUndo();

            rendererData.SetDirty();
            EditorUtility.SetDirty(ssao);
            EditorUtility.SetDirty(rendererData);
            return rendererData;
        }

        private static UniversalRenderPipelineAsset EnsureUrpAsset(UniversalRendererData rendererData)
        {
            UniversalRenderPipelineAsset asset = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(PipelineAssetPath);
            if (asset == null)
            {
                asset = UniversalRenderPipelineAsset.Create(rendererData);
                AssetDatabase.CreateAsset(asset, PipelineAssetPath);
            }

            asset.supportsHDR = true;
            asset.msaaSampleCount = 4;
            asset.renderScale = 1.0f;
            asset.shadowDistance = 580f;
            asset.shadowCascadeCount = 4;
            asset.mainLightShadowmapResolution = 4096;
            asset.supportsCameraDepthTexture = true;
            asset.supportsCameraOpaqueTexture = true;

            var so = new SerializedObject(asset);
            SetBoolProp(so, "m_SoftShadowsSupported", true);
            SetIntProp(so, "m_MainLightRenderingMode", 1); // PerPixel
            SetIntProp(so, "m_AdditionalLightsRenderingMode", 1);
            var c4 = so.FindProperty("m_Cascade4Split");
            if (c4 != null) c4.vector3Value = new Vector3(0.06f, 0.18f, 0.45f);
            so.ApplyModifiedPropertiesWithoutUndo();

            EditorUtility.SetDirty(asset);
            return asset;
        }

        private static VolumeProfile EnsureDefensePostProcessProfile()
        {
            VolumeProfile profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(PostProfilePath);
            if (profile == null)
            {
                profile = ScriptableObject.CreateInstance<VolumeProfile>();
                AssetDatabase.CreateAsset(profile, PostProfilePath);
            }

            // 1. ACES Filmic Tonemapping (eliminates flat/toy plastic look instantly)
            Tonemapping tone = EnsureVolumeComponent<Tonemapping>(profile);
            tone.active = true;
            tone.mode.overrideState = true;
            tone.mode.value = TonemappingMode.ACES;

            // 2. Subtle documentary color grading (realistic C-UAS / Defense optical calibration)
            ColorAdjustments colorAdj = EnsureVolumeComponent<ColorAdjustments>(profile);
            colorAdj.active = true;
            colorAdj.postExposure.overrideState = true;
            colorAdj.postExposure.value = 0.14f;
            colorAdj.contrast.overrideState = true;
            colorAdj.contrast.value = 11.0f;
            colorAdj.saturation.overrideState = true;
            colorAdj.saturation.value = 3.0f;
            colorAdj.colorFilter.overrideState = true;
            colorAdj.colorFilter.value = new Color(0.985f, 0.992f, 1.0f, 1f);

            // 3. Subtle physically plausible Bloom (sky highlights & aviation beacons only, zero arcade glow)
            Bloom bloom = EnsureVolumeComponent<Bloom>(profile);
            bloom.active = true;
            bloom.threshold.overrideState = true;
            bloom.threshold.value = 1.25f;
            bloom.intensity.overrideState = true;
            bloom.intensity.value = 0.14f;
            bloom.scatter.overrideState = true;
            bloom.scatter.value = 0.62f;

            // 4. Very light optical lens vignette
            Vignette vig = EnsureVolumeComponent<Vignette>(profile);
            vig.active = true;
            vig.intensity.overrideState = true;
            vig.intensity.value = 0.14f;
            vig.smoothness.overrideState = true;
            vig.smoothness.value = 0.35f;

            EditorUtility.SetDirty(profile);
            return profile;
        }

        private static T EnsureVolumeComponent<T>(VolumeProfile profile) where T : VolumeComponent
        {
            if (!profile.TryGet(out T comp) || comp == null)
            {
                comp = profile.Add<T>(false);
            }
            if (!AssetDatabase.Contains(comp))
            {
                AssetDatabase.AddObjectToAsset(comp, profile);
            }
            EditorUtility.SetDirty(comp);
            return comp;
        }

        private static void ConfigureRealWorldTextureImporters()
        {
            if (!Directory.Exists(RealTexturesDir)) return;

            string[] files = Directory.GetFiles(RealTexturesDir);
            for (int i = 0; i < files.Length; i++)
            {
                string path = files[i].Replace('\\', '/');
                if (path.EndsWith(".meta")) continue;

                var imp = AssetImporter.GetAtPath(path) as TextureImporter;
                if (imp == null) continue;

                bool changed = false;
                if (path.EndsWith(".hdr") || path.EndsWith(".exr"))
                {
                    if (imp.textureShape != TextureImporterShape.TextureCube)
                    {
                        imp.textureShape = TextureImporterShape.TextureCube;
                        changed = true;
                    }
                    if (imp.generateCubemap != TextureImporterGenerateCubemap.AutoCubemap)
                    {
                        imp.generateCubemap = TextureImporterGenerateCubemap.AutoCubemap;
                        changed = true;
                    }
                    if (imp.sRGBTexture)
                    {
                        imp.sRGBTexture = false;
                        changed = true;
                    }
                    if (imp.maxTextureSize != 2048)
                    {
                        imp.maxTextureSize = 2048;
                        changed = true;
                    }
                }
                else if (path.Contains("Ortho_"))
                {
                    if (imp.maxTextureSize != 2048) { imp.maxTextureSize = 2048; changed = true; }
                    if (imp.wrapMode != TextureWrapMode.Clamp) { imp.wrapMode = TextureWrapMode.Clamp; changed = true; }
                    if (imp.anisoLevel != 8) { imp.anisoLevel = 8; changed = true; }
                    if (imp.filterMode != FilterMode.Trilinear) { imp.filterMode = FilterMode.Trilinear; changed = true; }
                    if (!imp.sRGBTexture) { imp.sRGBTexture = true; changed = true; }
                    if (imp.textureCompression != TextureImporterCompression.CompressedHQ)
                    {
                        imp.textureCompression = TextureImporterCompression.CompressedHQ;
                        changed = true;
                    }
                }
                else if (path.Contains("_Normal."))
                {
                    if (imp.textureType != TextureImporterType.NormalMap) { imp.textureType = TextureImporterType.NormalMap; changed = true; }
                    if (imp.maxTextureSize != 1024) { imp.maxTextureSize = 1024; changed = true; }
                    if (imp.anisoLevel != 8) { imp.anisoLevel = 8; changed = true; }
                    if (imp.wrapMode != TextureWrapMode.Repeat) { imp.wrapMode = TextureWrapMode.Repeat; changed = true; }
                }
                else if (path.Contains("_Mask.") || path.Contains("_AO."))
                {
                    if (imp.sRGBTexture) { imp.sRGBTexture = false; changed = true; }
                    if (imp.maxTextureSize != 1024) { imp.maxTextureSize = 1024; changed = true; }
                    if (imp.anisoLevel != 8) { imp.anisoLevel = 8; changed = true; }
                    if (imp.wrapMode != TextureWrapMode.Repeat) { imp.wrapMode = TextureWrapMode.Repeat; changed = true; }
                }
                else if (path.Contains("_Albedo."))
                {
                    if (!imp.sRGBTexture) { imp.sRGBTexture = true; changed = true; }
                    if (imp.maxTextureSize != 1024) { imp.maxTextureSize = 1024; changed = true; }
                    if (imp.anisoLevel != 8) { imp.anisoLevel = 8; changed = true; }
                    if (imp.wrapMode != TextureWrapMode.Repeat) { imp.wrapMode = TextureWrapMode.Repeat; changed = true; }
                }

                if (changed)
                {
                    imp.SaveAndReimport();
                }
            }
        }

        private static void SetFloatProp(SerializedObject so, string path, float val)
        {
            var p = so.FindProperty(path);
            if (p != null) p.floatValue = val;
        }

        private static void SetIntProp(SerializedObject so, string path, int val)
        {
            var p = so.FindProperty(path);
            if (p != null) p.intValue = val;
        }

        private static void SetBoolProp(SerializedObject so, string path, bool val)
        {
            var p = so.FindProperty(path);
            if (p != null) p.boolValue = val;
        }
    }
}
#endif
