using System;
using UnityEngine;

namespace RLSwarm.Drones
{
    [Serializable]
    public struct DroneDynamicsConfig
    {
        [Header("Velocity Envelope (PX4 Offboard Velocity Setpoints)")]
        [Tooltip("Maximum commanded horizontal cruise speed (m/s).")]
        public float maxHorizontalSpeed;

        [Tooltip("Maximum commanded upward climb speed (m/s).")]
        public float maxVerticalSpeed;

        [Tooltip("Maximum commanded gravity-assisted dive/descent speed (m/s).")]
        public float maxDescentSpeed;

        [Tooltip("Velocity loop tracking time constant (s). Higher gives realistic mass inertia & sweeping turns.")]
        public float velocityResponseTime;

        [Tooltip("PX4 offboard setpoint smoothing / reference shaper time constant (s). Eliminates 10Hz step jitter.")]
        public float commandSmoothingTime;

        [Tooltip("Maximum yaw angular speed (deg/s).")]
        public float maxYawRate;

        [Tooltip("Yaw rotational inertia time constant (s).")]
        public float yawResponseTime;

        [Header("Quadrotor Thrust-Vectoring & Attitude Physics")]
        [Tooltip("Maximum physical thrust-to-weight ratio (TWR in g's). Shared across climb and lateral acceleration.")]
        public float maxThrustToWeight;

        [Tooltip("Minimum thrust-to-weight ratio (keeps rotors spinning during aggressive dives).")]
        public float minThrustToWeight;

        [Tooltip("Maximum physical pitch/roll tilt angle of the thrust vector (deg).")]
        public float maxTiltAngleDegrees;

        [Tooltip("Maximum attitude slew rate when tilting to accelerate or brake (deg/s).")]
        public float maxTiltRateDegPerSec;

        [Tooltip("Attitude inner-loop time constant (s).")]
        public float attitudeResponseTime;

        [Tooltip("Motor/ESC collective thrust time constant (s).")]
        public float motorResponseTime;

        [Header("Aerodynamic Drag (Relative to Air/Wind)")]
        [Tooltip("Linear rotor induced drag coefficient (1/s).")]
        public float linearDragCoeff;

        [Tooltip("Quadratic bluff-body parasitic drag coefficient (1/m).")]
        public float quadraticDragCoeff;

        [Tooltip("Anisotropic vertical/rotor-disk bluff-body drag multiplier (>1 since flat quad chassis & rotor disc resist vertical flow more than forward flight).")]
        public float verticalDragMultiplier;

        [Header("Visuals")]
        [Tooltip("Nominal hover rotor spin speed (deg/s); scales with sqrt(thrust).")]
        public float rotorSpinSpeed;

        public static DroneDynamicsConfig DefaultInterceptor => new DroneDynamicsConfig
        {
            maxHorizontalSpeed = 23.0f,
            maxVerticalSpeed = 11.0f,
            maxDescentSpeed = 15.0f,
            velocityResponseTime = 0.28f,
            commandSmoothingTime = 0.08f,
            maxYawRate = 220.0f,
            yawResponseTime = 0.11f,
            maxThrustToWeight = 3.65f,
            minThrustToWeight = 0.12f,
            maxTiltAngleDegrees = 52.0f,
            maxTiltRateDegPerSec = 285.0f,
            attitudeResponseTime = 0.10f,
            motorResponseTime = 0.036f,
            linearDragCoeff = 0.12f,
            quadraticDragCoeff = 0.011f,
            verticalDragMultiplier = 1.40f,
            rotorSpinSpeed = 1780.0f,
        };

        public static DroneDynamicsConfig DefaultIntruder => new DroneDynamicsConfig
        {
            maxHorizontalSpeed = 17.5f,
            maxVerticalSpeed = 8.0f,
            maxDescentSpeed = 13.5f,
            velocityResponseTime = 0.38f,
            commandSmoothingTime = 0.11f,
            maxYawRate = 175.0f,
            yawResponseTime = 0.14f,
            maxThrustToWeight = 2.40f,
            minThrustToWeight = 0.14f,
            maxTiltAngleDegrees = 39.0f,
            maxTiltRateDegPerSec = 200.0f,
            attitudeResponseTime = 0.13f,
            motorResponseTime = 0.046f,
            linearDragCoeff = 0.13f,
            quadraticDragCoeff = 0.013f,
            verticalDragMultiplier = 1.45f,
            rotorSpinSpeed = 1580.0f,
        };
    }
}
