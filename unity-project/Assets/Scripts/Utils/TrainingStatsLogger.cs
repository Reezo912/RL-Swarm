using Unity.MLAgents;

namespace RLSwarm.Utils
{
    public enum EpisodeOutcome
    {
        Captured,
        BreachedProtectedZone,
        IntruderCrashed,
        IntruderJammedOut,
        AllInterceptorsCrashed,
        TimeoutDraw
    }

    /// <summary>
    /// Records domain-specific pursuit-evasion, swarm cooperation, and flight telemetry
    /// metrics to TensorBoard via ML-Agents StatsRecorder.
    /// </summary>
    public static class TrainingStatsLogger
    {
        public static void RecordEpisode(
            EpisodeOutcome outcome,
            int episodeSteps,
            float episodeDurationSec,
            int interceptorCrashes,
            int activeBuildings,
            int activeStructures,
            int activeHazards,
            int activeTargetZones,
            float windStrength,
            float sensorNoiseScale,
            float losRatio,
            float meanFlankAngleDeg,
            float meanInterceptorSpread,
            float meanThrustUsage,
            bool intruderEverDetected = true,
            float firstDetectionTimeSec = -1f,
            float simToRealScale = 0f,
            float closeFlankAngleDeg = -1f,
            float interceptorShieldActiveRate = 0f,
            float interceptorShieldMeanStrength = 0f,
            float intruderShieldActiveRate = 0f,
            float intruderShieldMeanStrength = 0f)
        {
            if (!Academy.IsInitialized) return;
            StatsRecorder stats = Academy.Instance.StatsRecorder;

            stats.Add("Pursuit/CaptureRate", outcome == EpisodeOutcome.Captured ? 1f : 0f);
            stats.Add("Pursuit/BreachRate", outcome == EpisodeOutcome.BreachedProtectedZone ? 1f : 0f);
            stats.Add("Pursuit/IntruderCrashRate", outcome == EpisodeOutcome.IntruderCrashed ? 1f : 0f);
            stats.Add("Pursuit/IntruderHazardCrashRate", outcome == EpisodeOutcome.IntruderJammedOut ? 1f : 0f);
            stats.Add("Pursuit/AllInterceptorsCrashRate", outcome == EpisodeOutcome.AllInterceptorsCrashed ? 1f : 0f);
            stats.Add("Pursuit/TimeoutRate", outcome == EpisodeOutcome.TimeoutDraw ? 1f : 0f);
            stats.Add("Pursuit/EpisodeSteps", episodeSteps);
            stats.Add("Pursuit/InterceptorCrashes", interceptorCrashes);
            stats.Add("Pursuit/ActiveBuildings", activeBuildings);
            stats.Add("Pursuit/ActiveBridgesAndTunnels", activeStructures);
            stats.Add("Pursuit/ActiveHazards", activeHazards);
            stats.Add("Pursuit/ActiveTargetZones", activeTargetZones);
            stats.Add("Pursuit/WindStrength", windStrength);
            stats.Add("Pursuit/TeamLosRatio", losRatio);

            // Cooperative swarm tactics & quadrotor dynamics telemetry
            stats.Add("Tactics/EpisodeDurationSec", episodeDurationSec);
            stats.Add("Tactics/FlankAngleDeg", meanFlankAngleDeg);
            if (closeFlankAngleDeg >= 0f)
            {
                stats.Add("Tactics/CloseFlankAngleDeg", closeFlankAngleDeg);
            }
            stats.Add("Tactics/InterceptorSpreadMeters", meanInterceptorSpread);
            stats.Add("Tactics/MeanThrustUsage", meanThrustUsage);
            stats.Add("Tactics/SensorNoiseScale", sensorNoiseScale);
            stats.Add("Tactics/SimToRealScale", simToRealScale);
            stats.Add("Tactics/DetectedEpisodeRate", intruderEverDetected ? 1f : 0f);
            if (intruderEverDetected && firstDetectionTimeSec >= 0f)
            {
                stats.Add("Tactics/TimeToFirstDetectionSec", firstDetectionTimeSec);
            }

            // Short-range CBF safety shield audit (proves RL anticipation vs shield reliance)
            stats.Add("Safety/InterceptorShieldActiveRate", interceptorShieldActiveRate);
            stats.Add("Safety/InterceptorShieldMeanStrength", interceptorShieldMeanStrength);
            stats.Add("Safety/IntruderShieldActiveRate", intruderShieldActiveRate);
            stats.Add("Safety/IntruderShieldMeanStrength", intruderShieldMeanStrength);
        }
    }
}
