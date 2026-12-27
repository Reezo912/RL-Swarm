using Unity.MLAgents;
using Unity.MLAgents.Policies;
using UnityEngine;
using RLSwarm.Agents;
using RLSwarm.Arena;

namespace RLSwarm.Utils
{
    /// <summary>
    /// Serious C-UAS / Defense C2-ISR tactical telemetry HUD & projected EO/track bracket overlay.
    /// Hotkeys: [1-4] Camera, [Wheel] Zoom, [N] Next Real City, [T] Tactical Brackets, [U] Hide HUD, [Space] Pause, [H] AI/Manual.
    /// </summary>
    public class DemoHudOverlay : MonoBehaviour
    {
        public PursuitArenaManager targetArena;
        public bool showHud = true;
        public bool showTacticalBrackets = true;

        private GUIStyle _panelStyle;
        private GUIStyle _titleStyle;
        private GUIStyle _labelStyle;
        private GUIStyle _mutedStyle;
        private GUIStyle _tagIntruderStyle;
        private GUIStyle _tagFriendlyStyle;
        private Texture2D _panelBgTex;
        private Texture2D _borderTex;
        private Texture2D _intruderTex;
        private Texture2D _friendlyTex;

        private void OnDestroy()
        {
            if (_panelBgTex != null) Destroy(_panelBgTex);
            if (_borderTex != null) Destroy(_borderTex);
            if (_intruderTex != null) Destroy(_intruderTex);
            if (_friendlyTex != null) Destroy(_friendlyTex);
        }

        private void Update()
        {
            if (targetArena == null || Application.isBatchMode) return;

            if (Input.GetKeyDown(KeyCode.H)) ToggleHeuristicAutopilot();
            if (Input.GetKeyDown(KeyCode.B)) ToggleSafetyShields();
            if (Input.GetKeyDown(KeyCode.N)) targetArena.CycleNextDemoCity();
            if (Input.GetKeyDown(KeyCode.T)) showTacticalBrackets = !showTacticalBrackets;
            if (Input.GetKeyDown(KeyCode.U)) showHud = !showHud;
        }

        private void ToggleSafetyShields()
        {
            bool nextState = true;
            if (targetArena.intruderAgent != null && targetArena.intruderAgent.safetyShield != null)
            {
                nextState = !targetArena.intruderAgent.safetyShield.enableSafetyShield;
                targetArena.intruderAgent.safetyShield.enableSafetyShield = nextState;
            }
            if (targetArena.interceptorAgents != null)
            {
                for (int i = 0; i < targetArena.interceptorAgents.Count; i++)
                {
                    var a = targetArena.interceptorAgents[i];
                    if (a != null && a.safetyShield != null)
                    {
                        a.safetyShield.enableSafetyShield = nextState;
                    }
                }
            }
        }

        private void ToggleHeuristicAutopilot()
        {
            bool nextState = true;
            if (targetArena.intruderAgent != null)
            {
                nextState = !targetArena.intruderAgent.enableAutopilotInHeuristic;
                targetArena.intruderAgent.enableAutopilotInHeuristic = nextState;
            }
            if (targetArena.interceptorAgents != null)
            {
                for (int i = 0; i < targetArena.interceptorAgents.Count; i++)
                {
                    if (targetArena.interceptorAgents[i] != null)
                    {
                        targetArena.interceptorAgents[i].enableAutopilotInHeuristic = nextState;
                    }
                }
            }
        }

        private static Texture2D MakeSolidTex(Color c)
        {
            var t = new Texture2D(1, 1);
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        private void EnsureStyles()
        {
            if (_panelStyle != null) return;

            _panelBgTex = MakeSolidTex(new Color(0.05f, 0.065f, 0.085f, 0.84f));
            _borderTex = MakeSolidTex(new Color(0.45f, 0.56f, 0.66f, 0.48f));
            _intruderTex = MakeSolidTex(new Color(0.86f, 0.25f, 0.20f, 0.90f));
            _friendlyTex = MakeSolidTex(new Color(0.28f, 0.64f, 0.88f, 0.88f));

            _panelStyle = new GUIStyle(GUI.skin.box)
            {
                normal = { background = _panelBgTex },
                padding = new RectOffset(14, 14, 10, 10)
            };

            _titleStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.88f, 0.93f, 0.97f) }
            };

            _labelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                richText = true,
                normal = { textColor = new Color(0.79f, 0.85f, 0.90f) }
            };

            _mutedStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 10,
                normal = { textColor = new Color(0.54f, 0.62f, 0.70f) }
            };

            _tagIntruderStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 10,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.95f, 0.42f, 0.36f) }
            };

            _tagFriendlyStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 10,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.52f, 0.80f, 0.96f) }
            };
        }

        private static string DescribeAgentMode(DroneAgentBase agent)
        {
            if (agent == null) return "<color=#808a94>OFFLINE</color>";

            var bp = agent.GetComponent<BehaviorParameters>();
            bool trainerConnected = Academy.IsInitialized && Academy.Instance.IsCommunicatorOn;

            if (bp != null && bp.BehaviorType == BehaviorType.HeuristicOnly)
            {
                return agent.enableAutopilotInHeuristic
                    ? "<color=#d9a650>AUTOPILOT (HEURISTIC)</color>"
                    : "<color=#d9c068>MANUAL CTRL</color>";
            }

            if (trainerConnected) return "<color=#6ec8e8>RL TRAINER (LIVE)</color>";
            if (bp != null && bp.Model != null) return $"<color=#64d490>ONNX // {bp.Model.name}</color>";

            return agent.enableAutopilotInHeuristic
                ? "<color=#d9a650>AUTOPILOT (HEURISTIC)</color>"
                : "<color=#d9c068>MANUAL CTRL</color>";
        }

        private void OnGUI()
        {
            if (targetArena == null || Application.isBatchMode) return;
            EnsureStyles();

            if (showTacticalBrackets)
            {
                DrawProjectedTrackBrackets();
            }

            if (!showHud) return;

            DroneAgentBase sampleInter = targetArena.interceptorAgents != null && targetArena.interceptorAgents.Count > 0
                ? targetArena.interceptorAgents[0]
                : null;

            string interMode = DescribeAgentMode(sampleInter);
            string intrMode = DescribeAgentMode(targetArena.intruderAgent);

            string trackCode;
            switch (targetArena.ActiveTrackSource)
            {
                case RadarTrackSource.NoContact:
                    trackCode = "<color=#d4b054>PATROL // NO CONTACT (SEARCHING)</color>";
                    break;
                case RadarTrackSource.FullIntel:
                    trackCode = "<color=#7dbbe0>C2 FULL INTEL</color>";
                    break;
                case RadarTrackSource.FrontalOptical:
                    int det = targetArena.DetectingInterceptorIndex;
                    string srcId = det >= 0 ? $"INT-0{det + 1}" : "SWARM";
                    trackCode = $"<color=#64d490>SWARM ALERT // {srcId} EO LOCK</color>";
                    break;
                case RadarTrackSource.CloseRf:
                    trackCode = "<color=#d9b85c>SWARM ALERT // RF PROX</color>";
                    break;
                case RadarTrackSource.BaseRadar:
                    trackCode = "<color=#6ec8e8>SWARM ALERT // BASE RADAR</color>";
                    break;
                default:
                    trackCode = "<color=#e07a5f>SWARM TRACK // COASTING</color>";
                    break;
            }

            float elapsedSec = targetArena.EpisodeStepCount * Time.fixedDeltaTime;
            float maxSec = targetArena.maxEpisodeSteps * Time.fixedDeltaTime;

            Rect panelRect = new Rect(16, 16, 540, 272);
            GUI.DrawTexture(new Rect(panelRect.x - 1, panelRect.y - 1, panelRect.width + 2, panelRect.height + 2), _borderTex);

            GUILayout.BeginArea(panelRect, _panelStyle);
            int squadCount = targetArena.interceptorAgents != null ? targetArena.interceptorAgents.Count : 4;
            bool shieldOn = sampleInter != null && sampleInter.safetyShield != null && sampleInter.safetyShield.enableSafetyShield;
            string shieldTag = shieldOn ? "<color=#64d490>CBF ON</color>" : "<color=#e07a5f>OFF (PURE RL)</color>";
            GUILayout.Label($"C-UAS SWARM C2  //  {squadCount}v1 URBAN INTERCEPTION SIM   [{shieldTag}]", _titleStyle);
            GUILayout.Label($"AO: <color=#d8e4ef><b>{targetArena.ActiveCityDisplayName}</b></color>", _labelStyle);
            GUILayout.Space(5);
            GUILayout.Label($"BLUEFOR [{squadCount}x MA-POCA]:  {interMode}", _labelStyle);
            GUILayout.Label($"HOSTILE [1x PPO]:      {intrMode}", _labelStyle);
            GUILayout.Space(5);
            if (targetArena.SimulationPaused)
            {
                GUILayout.Label($"<color=#f0b35e><b>HOLD // {targetArena.PauseReason}</b></color>", _labelStyle);
            }
            else
            {
                GUILayout.Label($"TRACK:  {trackCode}   |   T+{elapsedSec:00.0}s / {maxSec:0.0}s", _labelStyle);
            }
            GUILayout.Label($"ENVELOPE:  FLANK <b>{targetArena.LatestFlankAngleDeg:0.0}°</b>  |  SPREAD <b>{targetArena.LatestInterceptorSpread:0.0}m</b>  |  THR <b>{targetArena.LatestMeanThrust * 100f:0}%</b>", _labelStyle);
            string clutterTag = targetArena.CurrentTrafficClutter > 0.12f
                ? $"<color=#f0b35e><b>CLUTTER {targetArena.CurrentTrafficClutter * 100f:0}%</b></color>"
                : "<color=#8ca0b0>CLEAR</color>";
            GUILayout.Label($"METEO / EW:  WIND {targetArena.ActiveWindStrength:0.0} m/s  |  S2R x{targetArena.ActiveSimToRealScale:0.00}  |  NOISE x{targetArena.ActiveSensorNoiseScale:0.00}  |  TRAFFIC {targetArena.ActiveTrafficVehicleCount} ({clutterTag})", _labelStyle);
            GUILayout.Space(5);
            GUILayout.Label($"SORTIES:  INT <b>{targetArena.SessionCaptures}</b>  |  BREACH <b>{targetArena.SessionBreaches}</b>  |  LOSS/EW <b>{targetArena.SessionIntruderCrashes + targetArena.SessionIntruderJammed}</b>  |  TO <b>{targetArena.SessionTimeouts}</b>", _labelStyle);
            GUILayout.Space(6);
            var spec = Camera.main != null ? Camera.main.GetComponent<SpectatorCamera>() : null;
            string camLabel = spec != null ? spec.ActiveModeLabel : "ACTION DIRECTOR";
            GUILayout.Label($"CAM [{(spec != null ? spec.ActiveMode : 1)}]: {camLabel}  |  [1-5] CAM  [B] SHIELD  [N] AO  [T] TRACKS  [H] AI/MAN", _mutedStyle);
            GUILayout.EndArea();
        }

        private void DrawProjectedTrackBrackets()
        {
            Camera cam = Camera.main;
            if (cam == null) return;

            bool tracked = targetArena.TeamTrackActive;
            if (targetArena.intruderAgent != null && targetArena.intruderAgent.gameObject.activeInHierarchy)
            {
                Vector3 pos = targetArena.intruderAgent.transform.position;
                float agl = targetArena.intruderAgent.droneController != null
                    ? targetArena.intruderAgent.droneController.CurrentAglMeters
                    : (pos.y - targetArena.SampleGroundHeightWorld(pos));
                float spd = targetArena.intruderAgent.droneController != null
                    ? targetArena.intruderAgent.droneController.LinearVelocity.magnitude
                    : 0f;
                string stateTag = tracked ? "LOCKED" : "UNDETECTED";
                DrawBracket(cam, pos, $"HOSTILE-01 [{stateTag}]  {agl:0}m  {spd:0.0}m/s", _intruderTex, _tagIntruderStyle, boxSize: tracked ? 24f : 18f);
            }

            if (targetArena.interceptorAgents != null)
            {
                string roleTag = tracked ? "INTCPT" : "PATROL";
                for (int i = 0; i < targetArena.interceptorAgents.Count; i++)
                {
                    var agent = targetArena.interceptorAgents[i];
                    if (agent == null || !agent.gameObject.activeInHierarchy) continue;
                    Vector3 pos = agent.transform.position;
                    float agl = agent.droneController != null
                        ? agent.droneController.CurrentAglMeters
                        : (pos.y - targetArena.SampleGroundHeightWorld(pos));
                    DrawBracket(cam, pos, $"INT-0{i + 1} [{roleTag}]  {agl:0}m", _friendlyTex, _tagFriendlyStyle, boxSize: 18f);
                }
            }
        }

        private static void DrawBracket(Camera cam, Vector3 worldPos, string caption, Texture2D lineTex, GUIStyle textStyle, float boxSize)
        {
            Vector3 sp = cam.WorldToScreenPoint(worldPos);
            if (sp.z <= 0.5f) return;

            float sx = sp.x;
            float sy = Screen.height - sp.y;
            if (sx < -40f || sx > Screen.width + 40f || sy < -40f || sy > Screen.height + 40f) return;

            float h = boxSize * 0.5f;
            float c = Mathf.Max(5f, boxSize * 0.28f);
            float t = 1.5f;

            // 4 clean military corner reticle brackets
            GUI.DrawTexture(new Rect(sx - h, sy - h, c, t), lineTex);
            GUI.DrawTexture(new Rect(sx - h, sy - h, t, c), lineTex);

            GUI.DrawTexture(new Rect(sx + h - c, sy - h, c, t), lineTex);
            GUI.DrawTexture(new Rect(sx + h - t, sy - h, t, c), lineTex);

            GUI.DrawTexture(new Rect(sx - h, sy + h - t, c, t), lineTex);
            GUI.DrawTexture(new Rect(sx - h, sy + h - c, t, c), lineTex);

            GUI.DrawTexture(new Rect(sx + h - c, sy + h - t, c, t), lineTex);
            GUI.DrawTexture(new Rect(sx + h - t, sy + h - c, t, c), lineTex);

            GUI.Label(new Rect(sx + h + 5f, sy - 8f, 220f, 18f), caption, textStyle);
        }
    }
}
