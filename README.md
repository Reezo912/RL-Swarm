# RL-Swarm: Enjambre Counter-UAS 4v1 en Ciudades Reales OSM + DEM (Unity 6 + ML-Agents 4.0)

Simulador y pipeline de aprendizaje por refuerzo multiagente (**MARL**) en **Unity 6 + ML-Agents 4.0** para un escenario asimétrico **Counter-UAS (anti-dron) 4v1** con física realista de cuadricópteros, sensores realistas (LiDAR 3D ToF + FPV/RF), escudo de seguridad CBF 3D de corto alcance y **16 distritos urbanos reales de OpenStreetMap con terreno DEM real**.

## Arquitectura V2

- **Team 0 — `InterceptorDrone` (4 agentes, `MA-POCA` + `LSTM 256`)**:
  - Dinámica ágil de interceptor cinético (`23.0 m/s`, `TWR 3.65`, inclinación máx. `52°`, `11 m/s` subida / `15 m/s` picado).
  - Detección híbrida C-UAS: cono óptico/IR frontal (`120°`, `175 m` con LOS) + alerta RF/acústica cercana `360°` (`45 m` LOS / `24 m` tras edificios) + radar perimetral en helipuertos (`145 m` LOS), enlace táctico compartido y extrapolación cinemática bajo oclusión.
  - Crédito cooperativo (`MA-POCA`) con asignación individual de captura y apoyo en pinza para evitar *free-riding*.
- **Team 1 — `IntruderDrone` (1 agente, `PPO` + `LSTM 128`)**:
  - Dinámica realista con carga útil (`17.5 m/s`, `TWR 2.40`, inclinación máx. `39°`).
  - Sensores realistas: cámara FPV frontal (`120°`, `80 m` LOS) + alerta RF pasiva `360°` de corto alcance (`18 m`, solo marcación y distancia, sin velocidad).
  - Objetivo: infiltrarse desde el perímetro (`230–315 m`) aprovechando cañones urbanos, tráfico bajo (clutter micro-Doppler) y oclusión para impactar cualquiera de los helipuertos protegidos (2–3 simultáneos).
- **Percepción y seguridad física**:
  - **LiDAR 3D ToF de estado sólido (37 rayos, `111` floats)** con compresión hiperbólica `d / (d + 8 m)` para alta resolución cerca de obstáculos y estabilización IMU (`0.90`).
  - **Escudo de seguridad CBF 3D de último recurso** (`ObstacleSafetyShield.cs`, halo `< 3.5 m`, sonda de frenado dinámico `<= 7.5 m`, margen duro `1.45 m`) con penalización RL por intervención y activación/desactivación en vivo con **`[B]`**.
  - **Sim-to-Real**: retardo de actuadores/offboard PX4, aleatorización de dinámica, efecto suelo (*Cheeseman-Bennett*), *downwash* entre drones, turbulencia y estela de viento tras edificios, zonas de jamming EW y tráfico urbano móvil en carriles OSM.
- **16 ciudades reales de OpenStreetMap + terreno real DEM (`700×120×700 m`)**:
  - Descargadas con `ml/scripts/fetch_osm_districts.py` combinando geometría real de **OpenStreetMap** y elevación real **AWS Mapzen Terrarium DEM** filtrada a terreno desnudo (*bare-earth*, malla `65×65`, `0–26 m` de desnivel suave).
  - **Catálogo de 16 distritos**: Madrid Atocha, Madrid Nuevos Ministerios/AZCA, Bilbao Abando/Ría, París Bastilla, Londres Borough Viaducts, Tokio Shibuya, Barcelona Clot/Diagonal, Zúrich Limmat, Lisboa Baixa/Chiado, San Francisco Nob Hill, Granada Centro/Albaicín, Roma Trastevere/Tíber, Seúl Gangnam, Nueva York Midtown East, Edimburgo Old Town y Praga Malá Strana/Vltava.
  - Todos los edificios (cimientos enterrados en ladera), calles, bordillos, marcas viales, vías férreas, viaductos, árboles, semáforos, farolas, catenarias, tráfico en pendiente, helipuertos, torres EW y spawns se adaptan automáticamente al relieve 3D.
  - Cada episodio rota entre las 16 ciudades y 4 orientaciones (`0°/90°/180°/270°` → **64 trazados urbanos reales**).

## Estructura del repositorio

```text
RL-swarm/
├── ml/
│   ├── environment.yml                         # Entorno Conda reproducible
│   ├── requirements.txt                        # PyTorch 2.2.2+cu121, mlagents 1.1.0
│   ├── config/
│   │   ├── pursuit_evasion.yaml                # Curriculum completo 4 etapas (60M / 15M)
│   │   ├── pursuit_evasion_pilot.yaml          # Piloto rápido 4 etapas (8M / 2M)
│   │   ├── pursuit_evasion_stage4_2h.yaml      # Fine-tune Stage 4 DEM (16M / 4M)
│   │   └── pursuit_open_fast.yaml              # Smoke test rápido
│   └── scripts/
│       ├── fetch_osm_districts.py              # Descarga los 16 distritos OSM + DEM Terrarium
│       ├── fetch_realistic_assets.py           # Descarga texturas PBR / HDRI
│       ├── train.sh                            # Lanza entrenamiento (Editor o Build headless)
│       ├── tensorboard.sh                      # Abre TensorBoard sobre ml/results
│       ├── validate_config.py                  # Valida configs YAML con el parser de mlagents
│       └── inspect_run.py                      # Resume métricas de entrenamiento
└── unity-project/
    ├── Packages/manifest.json                  # com.unity.ml-agents 4.0.0 + URP
    └── Assets/
        ├── Models/                             # Modelos ONNX preentrenados listos para Demo
        ├── Resources/OsmDistricts/             # 16 JSON reales OSM+DEM + manifest.json
        ├── Textures/                           # Texturas PBR urbanas + cielo HDRI
        └── Scripts/
            ├── Drones/                         # DroneDynamicsConfig, DroneController, ObstacleSafetyShield
            ├── Agents/                         # DroneAgentBase, InterceptorAgent, IntruderAgent, RealisticLidar3D
            ├── Arena/                          # PursuitArenaManager, OsmDistrict*, UrbanTrafficManager, ArenaEnvironmentEffects
            ├── Utils/                          # TrainingStatsLogger, SpectatorCamera, DemoHudOverlay
            └── Editor/                         # PursuitSceneBuilder, OsmDistrictAssetBuilder, UrpGraphicsConfigurator
```

## 1. Configuración rápida en Unity 6

Las mallas generadas de los 16 distritos (`Assets/Meshes/OsmDistricts/` y `Assets/Prefabs/OsmDistricts/`) no se versionan para mantener el repositorio ligero; se reconstruyen en 1 clic desde los 16 JSON incluidos en `Assets/Resources/OsmDistricts/`.

1. Instala **Unity 6 (`6000.0 LTS`)** con **Linux Build Support**.
2. Abre la carpeta `unity-project` en Unity Hub.
3. En el menú superior, ejecuta:
   - **`RL-Swarm → 7. Rebuild All V2 Scenes & Linux Binary`**
   Esto genera los 16 prefabs OSM+DEM, `PursuitTraining.unity` (16 arenas en paralelo), `PursuitDemo.unity` y el binario headless `builds/linux/pursuit_env.x86_64`.

### Controles en `PursuitDemo.unity`

- **`[1–5]`**: cambiar modo de cámara (Action Director, Sector Orbit, Follow Hostile, Follow Interceptor, FPV).
- **`[N]`**: cambiar a la siguiente ciudad real OSM+DEM en vivo.
- **`[B]`**: alternar el escudo de seguridad CBF 3D (**ON / OFF — Pure RL**).
- **`[T]`**: mostrar/ocultar líneas tácticas de tracking y datalink.
- **`[H]`**: alternar control manual del intruso (`WASD` + `E/Q` + flechas).
- **`[U]`**: modo grabación limpia (oculta HUD).

## 2. Entorno Python y entrenamiento

```bash
conda env create -f ml/environment.yml
conda activate mlagents
python ml/scripts/validate_config.py
```

### Entrenamiento *headless* paralelo en GPU (64 arenas = 4 procesos × 16 arenas)

Desde cero con el curriculum completo de 4 etapas:

```bash
./ml/scripts/train.sh --build --num-envs 4 --config ml/config/pursuit_evasion.yaml --run-id cuas_v2_full
```

Fine-tune Stage 4 sobre las 16 ciudades OSM+DEM inicializando desde un checkpoint previo:

```bash
./ml/scripts/train.sh --build --num-envs 4 \
  --config ml/config/pursuit_evasion_stage4_2h.yaml \
  --run-id cuas_v2_dem_stage4 \
  --initialize-from=cuas_v2_stage4_2h
```

*(Opcional)* Regenerar o ampliar los 16 JSON de ciudades OSM + DEM real:

```bash
python ml/scripts/fetch_osm_districts.py
```

## 3. Monitorización

```bash
./ml/scripts/tensorboard.sh
```

Métricas principales registradas en TensorBoard:
- `Self-play/ELO`, `Pursuit/CaptureRate`, `Pursuit/BreachRate`, `Pursuit/TimeoutRate`
- `Pursuit/InterceptorCrashes`, `Pursuit/IntruderCrashRate`
- `Safety/InterceptorShieldActiveRate`, `Safety/IntruderShieldActiveRate`
- `Tactics/CloseFlankAngleDeg`, `Tactics/FlankAngleDeg`, `Tactics/InterceptorSpreadMeters`, `Tactics/TimeToFirstDetectionSec`
