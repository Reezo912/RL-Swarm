#!/usr/bin/env python3
"""
Downloads and builds real photorealistic CC0 & aerial satellite assets for RL-Swarm:
1. 8 real 2048x2048 Esri World Imagery aerial orthophotos (760m x 760m, exact sub-meter
   projection matching fetch_osm_districts.py) -> Assets/Textures/RealWorld/Ortho_<id>.jpg
2. Poly Haven CC0 2K daylight photographic sky HDRI (drackenstein_quarry_puresky)
3. Poly Haven CC0 1K real photographic PBR sets (concrete_floor_02, brick_wall_003,
   asphalt_02, metal_plate_02, bark_brown_02) -> Albedo, Normal, MetallicSmoothness, AO
4. 6 photorealistic 1024x1024 daytime architectural facade PBR sets (sky-reflecting glazing,
   balcony railings, stone string-courses, curtain-wall louvers, recessed bevel normals)
   + organic PBR tree bark and sunlit multi-tone leaf canopy PBR pack.
"""
from __future__ import annotations

import json
import math
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import numpy as np
from PIL import Image, ImageEnhance, ImageFilter

ROOT = Path(__file__).resolve().parents[2]
OSM_DIR = ROOT / "unity-project" / "Assets" / "Resources" / "OsmDistricts"
OUT_DIR = ROOT / "unity-project" / "Assets" / "Textures" / "RealWorld"
RAW_CACHE = ROOT / "ml" / ".asset_cache"

ORTHO_SPAN_M = 760.0   # [-380m .. +380m] covering 550m playable + 740m skyline cleanly
ORTHO_PX = 2048        # ~0.37m/px crisp aerial imagery
ESRI_ZOOM = 18         # ~0.45-0.55m/px native Esri World Imagery

UA = {"User-Agent": "Mozilla/5.0 (X11; Linux x86_64) RLSwarm-Simulator/1.0"}


def download_bytes(url: str, timeout: int = 25) -> bytes:
    req = urllib.request.Request(url, headers=UA)
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return resp.read()


def download_cached(url: str, cache_path: Path) -> Path:
    cache_path.parent.mkdir(parents=True, exist_ok=True)
    if cache_path.exists() and cache_path.stat().st_size > 1000:
        return cache_path
    data = download_bytes(url)
    cache_path.write_bytes(data)
    return cache_path


def latlon_to_tile_xy(lat: float, lon: float, z: int) -> tuple[float, float]:
    n = 2.0 ** z
    tx = (lon + 180.0) / 360.0 * n
    lat_rad = math.radians(lat)
    ty = (1.0 - math.asinh(math.tan(lat_rad)) / math.pi) / 2.0 * n
    return tx, ty


def fetch_esri_tile(args: tuple[int, int, int]) -> tuple[int, int, Image.Image]:
    z, x, y = args
    cache_file = RAW_CACHE / "esri" / f"{z}_{x}_{y}.jpg"
    url = f"https://server.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}"
    try:
        path = download_cached(url, cache_file)
        img = Image.open(path).convert("RGB")
        return x, y, img
    except Exception:
        return x, y, Image.new("RGB", (256, 256), (92, 95, 98))


def build_satellite_orthophoto(district_id: str, lat0: float, lon0: float) -> Path:
    out_path = OUT_DIR / f"Ortho_{district_id}.jpg"
    half = ORTHO_SPAN_M * 0.5
    m_per_deg_lat = 111320.0
    m_per_deg_lon = 111320.0 * math.cos(math.radians(lat0))

    dlat = half / m_per_deg_lat
    dlon = half / m_per_deg_lon

    tx_min, ty_min = latlon_to_tile_xy(lat0 + dlat, lon0 - dlon, ESRI_ZOOM)
    tx_max, ty_max = latlon_to_tile_xy(lat0 - dlat, lon0 + dlon, ESRI_ZOOM)

    ix0, ix1 = int(math.floor(tx_min)), int(math.floor(tx_max))
    iy0, iy1 = int(math.floor(ty_min)), int(math.floor(ty_max))

    tile_coords = [(ESRI_ZOOM, ix, iy) for iy in range(iy0, iy1 + 1) for ix in range(ix0, ix1 + 1)]
    tiles: dict[tuple[int, int], Image.Image] = {}
    with ThreadPoolExecutor(max_workers=8) as pool:
        for ix, iy, img in pool.map(fetch_esri_tile, tile_coords):
            tiles[(ix, iy)] = img

    mosaic_w = (ix1 - ix0 + 1) * 256
    mosaic_h = (iy1 - iy0 + 1) * 256
    mosaic = Image.new("RGB", (mosaic_w, mosaic_h))
    for (ix, iy), img in tiles.items():
        mosaic.paste(img, ((ix - ix0) * 256, (iy - iy0) * 256))

    mosaic_arr = np.asarray(mosaic, dtype=np.float32)

    u = (np.arange(ORTHO_PX, dtype=np.float64) + 0.5) / ORTHO_PX
    v_north_top = 1.0 - (np.arange(ORTHO_PX, dtype=np.float64) + 0.5) / ORTHO_PX

    xs = (u - 0.5) * ORTHO_SPAN_M
    zs = (v_north_top - 0.5) * ORTHO_SPAN_M

    lons = lon0 + xs / m_per_deg_lon
    lats = lat0 + zs / m_per_deg_lat

    n_tiles = 2.0 ** ESRI_ZOOM
    px_x = ((lons + 180.0) / 360.0 * n_tiles - ix0) * 256.0
    lat_rads = np.radians(lats)
    px_y = ((1.0 - np.arcsinh(np.tan(lat_rads)) / math.pi) * 0.5 * n_tiles - iy0) * 256.0

    px_x = np.clip(px_x, 0.0, mosaic_w - 1.001)
    px_y = np.clip(px_y, 0.0, mosaic_h - 1.001)

    x0 = np.floor(px_x).astype(np.int32)
    y0 = np.floor(px_y).astype(np.int32)
    wx = (px_x - x0).astype(np.float32)[None, :, None]
    wy = (px_y - y0).astype(np.float32)[:, None, None]

    c00 = mosaic_arr[y0[:, None], x0[None, :]]
    c10 = mosaic_arr[y0[:, None], x0[None, :] + 1]
    c01 = mosaic_arr[y0[:, None] + 1, x0[None, :]]
    c11 = mosaic_arr[y0[:, None] + 1, x0[None, :] + 1]

    top = c00 * (1.0 - wx) + c10 * wx
    bot = c01 * (1.0 - wx) + c11 * wx
    out = np.clip(top * (1.0 - wy) + bot * wy, 0, 255).astype(np.uint8)

    img_out = Image.fromarray(out, mode="RGB")
    img_out = ImageEnhance.Color(img_out).enhance(0.86)
    img_out = ImageEnhance.Contrast(img_out).enhance(1.04)
    img_out = img_out.filter(ImageFilter.UnsharpMask(radius=1.0, percent=55, threshold=3))
    img_out.save(out_path, quality=92, optimize=True)
    return out_path


def fetch_polyhaven_assets() -> dict[str, dict[str, Path]]:
    hdri_dst = OUT_DIR / "Sky_Daylight_PureSky.hdr"
    if not hdri_dst.exists() or hdri_dst.stat().st_size < 100000:
        hdri_files = json.loads(download_bytes("https://api.polyhaven.com/files/drackenstein_quarry_puresky").decode())
        hdri_url = hdri_files["hdri"]["2k"]["hdr"]["url"]
        hdri_dst.write_bytes(download_bytes(hdri_url, timeout=60))
    print(f"[OK] HDRI Sky -> {hdri_dst.name} ({hdri_dst.stat().st_size // 1024} KB)")

    pbr_ids = ["concrete_floor_02", "brick_wall_003", "asphalt_02", "metal_plate_02", "bark_brown_02"]
    downloaded: dict[str, dict[str, Path]] = {}

    for aid in pbr_ids:
        downloaded[aid] = {}
        # Use local cache first to keep runs fast & resilient offline
        all_cached = True
        for map_key in ["Diffuse", "nor_gl", "Rough", "AO"]:
            c_jpg = RAW_CACHE / "polyhaven" / f"{aid}_{map_key}.jpg"
            c_png = RAW_CACHE / "polyhaven" / f"{aid}_{map_key}.png"
            if c_jpg.exists() and c_jpg.stat().st_size > 1000:
                downloaded[aid][map_key] = c_jpg
            elif c_png.exists() and c_png.stat().st_size > 1000:
                downloaded[aid][map_key] = c_png
            else:
                all_cached = False

        if not all_cached:
            try:
                meta = json.loads(download_bytes(f"https://api.polyhaven.com/files/{aid}", timeout=20).decode())
                for map_key in ["Diffuse", "nor_gl", "Rough", "AO"]:
                    if map_key in downloaded[aid]:
                        continue
                    if map_key not in meta or "1k" not in meta[map_key]:
                        continue
                    fmt = "jpg" if "jpg" in meta[map_key]["1k"] else list(meta[map_key]["1k"].keys())[0]
                    url = meta[map_key]["1k"][fmt]["url"]
                    cache_p = download_cached(url, RAW_CACHE / "polyhaven" / f"{aid}_{map_key}.{fmt}")
                    downloaded[aid][map_key] = cache_p
            except Exception as exc:
                print(f"[WARN] Could not fetch optional Poly Haven pack '{aid}': {exc}")

        print(f"[OK] Poly Haven PBR '{aid}': {list(downloaded[aid].keys())}")

    return downloaded


def save_unity_pbr_pack(
    prefix: str,
    albedo: np.ndarray,
    normal_rgb: np.ndarray,
    metallic: np.ndarray,
    smoothness: np.ndarray,
    ao: np.ndarray,
) -> None:
    """Writes URP Lit-ready Albedo (.jpg), Normal (.png), MetallicSmoothness RGBA (.png), and AO (.jpg)."""
    Image.fromarray(np.clip(albedo, 0, 255).astype(np.uint8), mode="RGB").save(
        OUT_DIR / f"{prefix}_Albedo.jpg", quality=92
    )
    Image.fromarray(np.clip(normal_rgb, 0, 255).astype(np.uint8), mode="RGB").save(
        OUT_DIR / f"{prefix}_Normal.png"
    )
    ms = np.zeros((*metallic.shape, 4), dtype=np.uint8)
    m_u8 = np.clip(metallic * 255.0, 0, 255).astype(np.uint8)
    s_u8 = np.clip(smoothness * 255.0, 0, 255).astype(np.uint8)
    ms[..., 0] = m_u8
    ms[..., 1] = m_u8
    ms[..., 2] = m_u8
    ms[..., 3] = s_u8
    Image.fromarray(ms, mode="RGBA").save(OUT_DIR / f"{prefix}_Mask.png")
    Image.fromarray(np.clip(ao * 255.0, 0, 255).astype(np.uint8), mode="L").save(
        OUT_DIR / f"{prefix}_AO.jpg", quality=88
    )


def load_img_arr(path: Path, size: int, grayscale: bool = False, tile_repeat: int = 1) -> np.ndarray:
    tile_sz = max(64, size // max(1, tile_repeat))
    img = Image.open(path).convert("L" if grayscale else "RGB").resize((tile_sz, tile_sz), Image.Resampling.LANCZOS)
    arr = np.asarray(img, dtype=np.float32)
    if tile_repeat > 1:
        if arr.ndim == 3:
            arr = np.tile(arr, (tile_repeat, tile_repeat, 1))
        else:
            arr = np.tile(arr, (tile_repeat, tile_repeat))
        arr = arr[:size, :size]
    return arr


def height_to_normal(height: np.ndarray, strength: float = 2.5) -> np.ndarray:
    dx = (np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)) * 0.5 * strength
    dy = (np.roll(height, -1, axis=0) - np.roll(height, 1, axis=0)) * 0.5 * strength
    nx = -dx
    ny = dy
    nz = np.ones_like(height)
    inv_len = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
    nor = np.stack([(nx * inv_len * 0.5 + 0.5) * 255.0, (ny * inv_len * 0.5 + 0.5) * 255.0, (nz * inv_len * 0.5 + 0.5) * 255.0], axis=-1)
    return nor


def export_raw_material(prefix: str, maps: dict[str, Path], tint: tuple[float, float, float], metal_val: float, smooth_scale: float, size: int = 1024) -> None:
    diff = load_img_arr(maps["Diffuse"], size, grayscale=False)
    diff[..., 0] *= tint[0]
    diff[..., 1] *= tint[1]
    diff[..., 2] *= tint[2]
    nor = load_img_arr(maps["nor_gl"], size, grayscale=False) if "nor_gl" in maps else np.full((size, size, 3), [128, 128, 255], dtype=np.float32)
    rough = load_img_arr(maps["Rough"], size, grayscale=True) / 255.0 if "Rough" in maps else np.full((size, size), 0.78, dtype=np.float32)
    ao = load_img_arr(maps["AO"], size, grayscale=True) / 255.0 if "AO" in maps else np.ones((size, size), dtype=np.float32)
    smooth = np.clip((1.0 - rough) * smooth_scale, 0.04, 0.92)
    metal = np.full((size, size), metal_val, dtype=np.float32)
    save_unity_pbr_pack(prefix, diff, nor, metal, smooth, ao)


def generate_organic_foliage_pbr(prefix: str, size: int = 512, seed: int = 77) -> None:
    """
    Generates a lush, multi-scale tileable daylight urban tree canopy PBR pack
    (overlapping sunlit olive/oak leaves, shaded inner foliage depth, crisp leaf normal map & AO)
    so multi-lobe 3D tree crowns read as real foliage rather than flat plastic polygons.
    """
    rng = np.random.default_rng(seed)
    albedo = np.zeros((size, size, 3), dtype=np.float32)
    # Deep shaded interior forest base
    albedo[..., 0] = 34.0
    albedo[..., 1] = 52.0
    albedo[..., 2] = 28.0
    height = np.full((size, size), 0.15, dtype=np.float32)
    ao = np.full((size, size), 0.42, dtype=np.float32)

    yy, xx = np.mgrid[0:size, 0:size].astype(np.float32)

    # Layer 4 tiers of organic tileable leaf clusters (dark interior -> mid foliage -> sunlit tips)
    tiers = [
        (520, (12.0, 22.0), (42, 68, 34), 0.35, 0.58),
        (780, (8.0, 15.0),  (58, 92, 44), 0.55, 0.76),
        (950, (5.5, 11.0),  (78, 114, 52), 0.75, 0.90),
        (540, (4.0, 8.0),   (104, 136, 66), 0.95, 1.00),
    ]
    for count, (rmin, rmax), base_col, h_val, ao_val in tiers:
        for _ in range(count):
            cx = rng.uniform(0, size)
            cy = rng.uniform(0, size)
            rx = rng.uniform(rmin, rmax)
            ry = rx * rng.uniform(0.55, 1.05)
            ang = rng.uniform(0, math.pi)
            ca, sa = math.cos(ang), math.sin(ang)

            # Wrapped toroidal distance for seamless tiling
            dx = (xx - cx + size * 0.5) % size - size * 0.5
            dy = (yy - cy + size * 0.5) % size - size * 0.5
            lx = dx * ca + dy * sa
            ly = -dx * sa + dy * ca
            d2 = (lx / rx) ** 2 + (ly / ry) ** 2
            mask = d2 <= 1.0
            if not np.any(mask):
                continue

            jitter = rng.uniform(0.86, 1.14)
            warm = rng.uniform(-6.0, 10.0)
            leaf_dome = np.clip(1.0 - d2[mask], 0.0, 1.0)
            albedo[mask, 0] = np.clip(base_col[0] * jitter + warm * 0.7, 15, 220)
            albedo[mask, 1] = np.clip(base_col[1] * jitter + warm * 0.4, 25, 230)
            albedo[mask, 2] = np.clip(base_col[2] * jitter - warm * 0.2, 12, 190)
            height[mask] = np.maximum(height[mask], h_val * (0.72 + 0.28 * leaf_dome))
            ao[mask] = np.maximum(ao[mask], ao_val * (0.78 + 0.22 * leaf_dome))

    nor = height_to_normal(height, strength=4.2)
    metallic = np.zeros((size, size), dtype=np.float32)
    smoothness = np.clip(0.14 + 0.16 * height, 0.08, 0.34)
    save_unity_pbr_pack(prefix, albedo, nor, metallic, smoothness, ao)
    print(f"[OK] Generated organic urban tree canopy PBR -> {prefix}_*")


def generate_fallback_bark_pbr(prefix: str, size: int = 512, seed: int = 55) -> None:
    rng = np.random.default_rng(seed)
    yy, xx = np.mgrid[0:size, 0:size].astype(np.float32)
    u = xx / size
    v = yy / size
    furrow = (
        0.50 * np.sin(u * 2 * math.pi * 22.0 + 1.4 * np.sin(v * 2 * math.pi * 4.0))
        + 0.30 * np.sin(u * 2 * math.pi * 47.0 + 2.2 * np.sin(v * 2 * math.pi * 9.0 + 1.1))
        + 0.20 * rng.normal(0.0, 0.55, size=(size, size))
    )
    h = np.clip(0.5 + 0.38 * furrow, 0.0, 1.0).astype(np.float32)
    albedo = np.zeros((size, size, 3), dtype=np.float32)
    albedo[..., 0] = 66.0 + 48.0 * h
    albedo[..., 1] = 56.0 + 40.0 * h
    albedo[..., 2] = 46.0 + 32.0 * h
    nor = height_to_normal(h, strength=3.6)
    ao = np.clip(0.45 + 0.55 * h, 0.35, 1.0)
    save_unity_pbr_pack(prefix, albedo, nor, np.zeros((size, size), dtype=np.float32), np.full((size, size), 0.14, dtype=np.float32), ao)
    print(f"[OK] Generated furrowed tree bark PBR -> {prefix}_*")


def composite_architectural_facade(
    prefix: str,
    wall_maps: dict[str, Path],
    wall_tint: tuple[float, float, float],
    wall_desat: float,
    wall_metal: float,
    wall_smooth_mul: float,
    sky_glass_top: tuple[float, float, float],
    sky_glass_bot: tuple[float, float, float],
    glass_metal: float,
    glass_smooth: float,
    bays_x: int,
    floors_y: int,
    win_x0: float,
    win_x1: float,
    win_y0: float,
    win_y1: float,
    mullion_div_x: int,
    mullion_div_y: int,
    mullion_color: tuple[float, float, float],
    spandrel_color: tuple[float, float, float],
    seed: int,
    tile_repeat: int = 2,
    clean_base_rgb: tuple[float, float, float] | None = None,
    clean_blend: float = 0.0,
    has_balconies: bool = False,
    has_louvers: bool = False,
    has_pilasters: bool = False,
) -> None:
    """
    Composites a rich 1024x1024 daytime photorealistic architectural facade sheet (4 floors x 6 bays = 14m x 18m):
    - Real Poly Haven photographic stone/brick/concrete/metal base + subtle warm weathering
    - Bright daytime sky-reflecting low-E glass with diagonal sunlit cloud streaks & sunlit interior drapes
    - Optional European wrought-iron Juliet balconies, horizontal sun louvers, and ashlar pilasters
    - Crisp recessed frame bevel normals & slab cornice AO so buildings pop cleanly under URP sun & SSAO.
    """
    S = 1024
    rng = np.random.default_rng(seed)

    wall_diff = load_img_arr(wall_maps["Diffuse"], S, grayscale=False, tile_repeat=tile_repeat)
    luma = (0.299 * wall_diff[..., 0] + 0.587 * wall_diff[..., 1] + 0.114 * wall_diff[..., 2])[..., None]
    wall_diff = wall_diff * (1.0 - wall_desat) + luma * wall_desat
    wall_diff[..., 0] *= wall_tint[0]
    wall_diff[..., 1] *= wall_tint[1]
    wall_diff[..., 2] *= wall_tint[2]
    if clean_base_rgb is not None and clean_blend > 0.0:
        for c in range(3):
            wall_diff[..., c] = wall_diff[..., c] * (1.0 - clean_blend) + clean_base_rgb[c] * clean_blend

    wall_nor = load_img_arr(wall_maps["nor_gl"], S, grayscale=False, tile_repeat=tile_repeat)
    wall_rough = load_img_arr(wall_maps["Rough"], S, grayscale=True, tile_repeat=tile_repeat) / 255.0
    wall_ao = load_img_arr(wall_maps["AO"], S, grayscale=True, tile_repeat=tile_repeat) / 255.0 if "AO" in wall_maps else np.ones((S, S), dtype=np.float32)

    albedo = wall_diff.copy()
    normal = wall_nor.copy()
    metallic = np.full((S, S), wall_metal, dtype=np.float32)
    smoothness = np.clip((1.0 - wall_rough) * wall_smooth_mul, 0.06, 0.65)
    ao = np.clip(0.45 + 0.55 * wall_ao, 0.48, 1.0)

    yy, xx = np.mgrid[0:S, 0:S].astype(np.float32)
    u = xx / S
    v = 1.0 - (yy / S)

    fx = u * bays_x
    fy = v * floors_y
    bay_i = np.clip(np.floor(fx).astype(np.int32), 0, bays_x - 1)
    flr_j = np.clip(np.floor(fy).astype(np.int32), 0, floors_y - 1)
    lx = fx - bay_i
    ly = fy - flr_j

    # Architectural floor slab string-course / cornice bands
    slab_band = (ly < 0.070) | (ly > 0.935)
    for c in range(3):
        albedo[..., c] = np.where(slab_band, albedo[..., c] * 0.55 + spandrel_color[c] * 0.45, albedo[..., c])
    normal[..., 1] = np.where((ly > 0.915) & (ly <= 0.935), 74.0, np.where((ly >= 0.070) & (ly < 0.090), 186.0, normal[..., 1]))
    under_cornice = (ly > 0.855) & (ly <= 0.935)
    ao = np.where(under_cornice, ao * (0.74 + 0.26 * ((0.935 - ly) / 0.080)), ao)

    # Vertical stone/precast pilasters between bays
    if has_pilasters:
        pil = (lx < 0.055) | (lx > 0.945)
        for c in range(3):
            albedo[..., c] = np.where(pil, albedo[..., c] * 0.72 + spandrel_color[c] * 0.28, albedo[..., c])
        normal[..., 0] = np.where((lx >= 0.055) & (lx < 0.075), 178.0, np.where((lx > 0.925) & (lx <= 0.945), 78.0, normal[..., 0]))

    # Window opening + frame recess masks
    frame_pad = 0.032
    in_outer_frame = (lx >= win_x0 - frame_pad) & (lx <= win_x1 + frame_pad) & (ly >= win_y0 - frame_pad) & (ly <= win_y1 + frame_pad)
    in_glass = (lx >= win_x0) & (lx <= win_x1) & (ly >= win_y0) & (ly <= win_y1)
    is_frame = in_outer_frame & (~in_glass)

    is_sill = (lx >= win_x0 - frame_pad * 1.6) & (lx <= win_x1 + frame_pad * 1.6) & (ly >= win_y0 - frame_pad * 1.9) & (ly < win_y0)
    is_lintel = (lx >= win_x0 - frame_pad * 1.4) & (lx <= win_x1 + frame_pad * 1.4) & (ly > win_y1) & (ly <= win_y1 + frame_pad * 1.6)

    for c in range(3):
        albedo[..., c] = np.where(is_frame, mullion_color[c], albedo[..., c])
        albedo[..., c] = np.where(is_sill, np.clip(spandrel_color[c] * 1.08, 0, 255), albedo[..., c])
        albedo[..., c] = np.where(is_lintel, np.clip(spandrel_color[c] * 0.86, 0, 255), albedo[..., c])
    metallic = np.where(is_frame, 0.48, metallic)
    smoothness = np.where(is_frame, 0.45, smoothness)
    ao = np.where(is_frame, ao * 0.68, ao)

    # Per-window sunlit daylight variation + curtains/blinds + diagonal sky-cloud reflection
    room_tone = rng.uniform(0.82, 1.18, size=(floors_y, bays_x)).astype(np.float32)
    curtain_drop = rng.uniform(0.22, 0.70, size=(floors_y, bays_x)).astype(np.float32)
    has_curtain = (rng.random(size=(floors_y, bays_x)) < 0.46)[flr_j, bay_i]
    warm_room = (rng.random(size=(floors_y, bays_x)) < 0.25)[flr_j, bay_i]

    rt = room_tone[flr_j, bay_i]
    cd = curtain_drop[flr_j, bay_i]

    gx = np.clip((lx - win_x0) / max(1e-5, win_x1 - win_x0), 0.0, 1.0)
    gy = np.clip((ly - win_y0) / max(1e-5, win_y1 - win_y0), 0.0, 1.0)

    # Diagonal sky/cloud specular reflection ribbon across whole facade sheet (makes glass read as real daylight glass!)
    diag_cloud = 0.5 + 0.5 * np.sin((u * 1.7 + v * 1.1) * 2.0 * math.pi + 0.6)
    diag_cloud2 = 0.5 + 0.5 * np.sin((u * 3.1 - v * 2.2) * 2.0 * math.pi)
    cloud_boost = (0.72 + 0.28 * diag_cloud * (0.65 + 0.35 * diag_cloud2))

    # Sky reflection gradient: bright blue-silver near upper half, cool urban bounce near lower half
    glass_r = (sky_glass_bot[0] * (1.0 - gy) + sky_glass_top[0] * gy) * rt * cloud_boost
    glass_g = (sky_glass_bot[1] * (1.0 - gy) + sky_glass_top[1] * gy) * rt * cloud_boost
    glass_b = (sky_glass_bot[2] * (1.0 - gy) + sky_glass_top[2] * gy) * rt * cloud_boost

    # Warm sunlit interior room hint on ~25% of windows
    glass_r = np.where(warm_room, glass_r * 0.80 + 38.0, glass_r)
    glass_g = np.where(warm_room, glass_g * 0.82 + 30.0, glass_g)
    glass_b = np.where(warm_room, glass_b * 0.84 + 18.0, glass_b)

    # Light neutral roller blinds / sheer drapes pulled partway down on ~46% of windows
    in_curtain = in_glass & has_curtain & (gy > (1.0 - cd))
    slat = 0.92 + 0.08 * np.sin(gy * 72.0)
    glass_r = np.where(in_curtain, (glass_r * 0.45 + 178.0 * 0.55) * slat, glass_r)
    glass_g = np.where(in_curtain, (glass_g * 0.45 + 176.0 * 0.55) * slat, glass_g)
    glass_b = np.where(in_curtain, (glass_b * 0.45 + 172.0 * 0.55) * slat, glass_b)

    # Recessed lintel/jamb shadow inside glass opening
    top_shadow = np.where(gy > 0.84, 0.62 + 0.38 * ((1.0 - gy) / 0.16), 1.0)
    side_shadow = np.where((gx < 0.06) | (gx > 0.94), 0.78, 1.0)
    glass_r *= top_shadow * side_shadow
    glass_g *= top_shadow * side_shadow
    glass_b *= top_shadow * side_shadow

    # Internal window mullions
    is_mullion = np.zeros((S, S), dtype=bool)
    if mullion_div_x > 1:
        for k in range(1, mullion_div_x):
            is_mullion |= in_glass & (np.abs(gx - k / mullion_div_x) < 0.024)
    if mullion_div_y > 1:
        for k in range(1, mullion_div_y):
            is_mullion |= in_glass & (np.abs(gy - k / mullion_div_y) < 0.026)

    # Horizontal office sun-louvers on modern curtain walls
    if has_louvers:
        louver_band = in_glass & (gy > 0.74) & (((gy * 26.0) % 1.0) < 0.35)
        is_mullion |= louver_band

    # European wrought-iron Juliet balcony railing across bottom 32% of residential windows
    if has_balconies:
        bal_rail_top = (lx >= win_x0 - 0.04) & (lx <= win_x1 + 0.04) & (np.abs(ly - (win_y0 + 0.21)) < 0.015)
        bal_rail_bot = (lx >= win_x0 - 0.04) & (lx <= win_x1 + 0.04) & (np.abs(ly - (win_y0 + 0.02)) < 0.015)
        bal_bars = (lx >= win_x0 - 0.03) & (lx <= win_x1 + 0.03) & (ly >= win_y0 + 0.01) & (ly <= win_y0 + 0.21) & (((lx * 14.0) % 1.0) < 0.16)
        is_balcony = bal_rail_top | bal_rail_bot | bal_bars
    else:
        is_balcony = np.zeros((S, S), dtype=bool)

    pure_glass = in_glass & (~is_mullion) & (~is_balcony)
    albedo[..., 0] = np.where(pure_glass, glass_r, albedo[..., 0])
    albedo[..., 1] = np.where(pure_glass, glass_g, albedo[..., 1])
    albedo[..., 2] = np.where(pure_glass, glass_b, albedo[..., 2])
    for c in range(3):
        albedo[..., c] = np.where(is_mullion, mullion_color[c], albedo[..., c])
        albedo[..., c] = np.where(is_balcony, 34.0 + c * 2.0, albedo[..., c])

    metallic = np.where(pure_glass, glass_metal, metallic)
    smoothness = np.where(pure_glass, glass_smooth, smoothness)
    metallic = np.where(is_mullion | is_balcony, 0.65, metallic)
    smoothness = np.where(is_mullion | is_balcony, 0.48, smoothness)

    pane_tilt_x = rng.uniform(-3.5, 3.5, size=(floors_y, bays_x)).astype(np.float32)[flr_j, bay_i]
    pane_tilt_y = rng.uniform(-2.8, 2.8, size=(floors_y, bays_x)).astype(np.float32)[flr_j, bay_i]
    normal[..., 0] = np.where(pure_glass, 128.0 + pane_tilt_x, normal[..., 0])
    normal[..., 1] = np.where(pure_glass, 128.0 + pane_tilt_y, normal[..., 1])
    normal[..., 2] = np.where(pure_glass, 255.0, normal[..., 2])

    left_bevel = in_outer_frame & (lx >= win_x0 - frame_pad) & (lx < win_x0)
    right_bevel = in_outer_frame & (lx > win_x1) & (lx <= win_x1 + frame_pad)
    top_bevel = in_outer_frame & (ly > win_y1) & (ly <= win_y1 + frame_pad)
    bot_bevel = in_outer_frame & (ly >= win_y0 - frame_pad) & (ly < win_y0)

    normal[..., 0] = np.where(left_bevel, 192.0, np.where(right_bevel, 64.0, normal[..., 0]))
    normal[..., 1] = np.where(bot_bevel, 194.0, np.where(top_bevel, 62.0, normal[..., 1]))
    normal[..., 2] = np.where(is_frame, 226.0, normal[..., 2])

    albedo *= (0.93 + 0.07 * ao[..., None])
    save_unity_pbr_pack(prefix, albedo, normal, metallic, smoothness, ao)
    print(f"[OK] Composited daytime architectural facade -> {prefix}_*")


def main() -> None:
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    RAW_CACHE.mkdir(parents=True, exist_ok=True)

    ph = fetch_polyhaven_assets()

    # Raw structural PBR packs
    export_raw_material("Real_Asphalt", ph["asphalt_02"], tint=(0.76, 0.77, 0.79), metal_val=0.0, smooth_scale=0.38)
    export_raw_material("Real_Concrete", ph["concrete_floor_02"], tint=(0.90, 0.89, 0.86), metal_val=0.0, smooth_scale=0.30)
    export_raw_material("Real_Metal", ph["metal_plate_02"], tint=(0.56, 0.59, 0.62), metal_val=0.80, smooth_scale=0.68)

    # Organic tree bark & foliage PBR packs
    if "bark_brown_02" in ph and "Diffuse" in ph["bark_brown_02"]:
        export_raw_material("Real_TreeBark", ph["bark_brown_02"], tint=(0.88, 0.84, 0.78), metal_val=0.0, smooth_scale=0.16, size=512)
    else:
        generate_fallback_bark_pbr("Real_TreeBark", size=512)
    generate_organic_foliage_pbr("Real_TreeFoliage", size=512)

    # 6 distinct, bright daytime photorealistic architectural facade sheets
    # Style 0: Modern sky-blue reflective glass curtain-wall tower
    composite_architectural_facade(
        prefix="RealFacade_Glass",
        wall_maps=ph["metal_plate_02"],
        wall_tint=(0.72, 0.78, 0.85),
        wall_desat=0.25,
        wall_metal=0.72,
        wall_smooth_mul=0.64,
        sky_glass_top=(118.0, 152.0, 184.0),
        sky_glass_bot=(58.0, 82.0, 106.0),
        glass_metal=0.46,
        glass_smooth=0.92,
        bays_x=6, floors_y=4,
        win_x0=0.05, win_x1=0.95, win_y0=0.14, win_y1=0.91,
        mullion_div_x=2, mullion_div_y=2,
        mullion_color=(122.0, 130.0, 140.0),
        spandrel_color=(92.0, 106.0, 120.0),
        seed=101, tile_repeat=2,
        clean_base_rgb=(132.0, 142.0, 152.0), clean_blend=0.35,
        has_louvers=True,
    )

    # Style 1: Warm European limestone / Haussmann apartment block with balconies
    composite_architectural_facade(
        prefix="RealFacade_Concrete",
        wall_maps=ph["concrete_floor_02"],
        wall_tint=(1.22, 1.18, 1.10),
        wall_desat=0.45,
        wall_metal=0.0,
        wall_smooth_mul=0.20,
        sky_glass_top=(98.0, 126.0, 152.0),
        sky_glass_bot=(48.0, 62.0, 76.0),
        glass_metal=0.30,
        glass_smooth=0.88,
        bays_x=6, floors_y=4,
        win_x0=0.18, win_x1=0.82, win_y0=0.18, win_y1=0.86,
        mullion_div_x=2, mullion_div_y=2,
        mullion_color=(76.0, 78.0, 80.0),
        spandrel_color=(224.0, 218.0, 206.0),
        seed=202, tile_repeat=2,
        clean_base_rgb=(220.0, 212.0, 198.0), clean_blend=0.64,
        has_balconies=True, has_pilasters=True,
    )

    # Style 2: Contemporary charcoal-steel & silver-glazing commercial office tower
    composite_architectural_facade(
        prefix="RealFacade_DarkSteel",
        wall_maps=ph["metal_plate_02"],
        wall_tint=(0.56, 0.60, 0.66),
        wall_desat=0.40,
        wall_metal=0.52,
        wall_smooth_mul=0.52,
        sky_glass_top=(104.0, 134.0, 162.0),
        sky_glass_bot=(52.0, 68.0, 84.0),
        glass_metal=0.42,
        glass_smooth=0.90,
        bays_x=6, floors_y=4,
        win_x0=0.08, win_x1=0.92, win_y0=0.18, win_y1=0.88,
        mullion_div_x=2, mullion_div_y=2,
        mullion_color=(64.0, 69.0, 76.0),
        spandrel_color=(88.0, 94.0, 102.0),
        seed=303, tile_repeat=2,
        clean_base_rgb=(82.0, 88.0, 96.0), clean_blend=0.38,
        has_louvers=True,
    )

    # Style 3: Classic urban terracotta-red brick with cream limestone lintels & Juliet rails
    composite_architectural_facade(
        prefix="RealFacade_Brick",
        wall_maps=ph["brick_wall_003"],
        wall_tint=(1.12, 0.94, 0.82),
        wall_desat=0.15,
        wall_metal=0.0,
        wall_smooth_mul=0.18,
        sky_glass_top=(96.0, 122.0, 146.0),
        sky_glass_bot=(48.0, 58.0, 70.0),
        glass_metal=0.28,
        glass_smooth=0.86,
        bays_x=6, floors_y=4,
        win_x0=0.21, win_x1=0.79, win_y0=0.19, win_y1=0.85,
        mullion_div_x=2, mullion_div_y=2,
        mullion_color=(64.0, 60.0, 58.0),
        spandrel_color=(214.0, 206.0, 192.0),
        seed=404, tile_repeat=4,
        clean_base_rgb=(178.0, 114.0, 88.0), clean_blend=0.30,
        has_balconies=True,
    )

    # Style 4: Mediterranean warm ochre-terracotta stucco / Madrid & Barcelona residential
    composite_architectural_facade(
        prefix="RealFacade_WarmPlaster",
        wall_maps=ph["concrete_floor_02"],
        wall_tint=(1.18, 1.00, 0.82),
        wall_desat=0.35,
        wall_metal=0.0,
        wall_smooth_mul=0.16,
        sky_glass_top=(102.0, 128.0, 150.0),
        sky_glass_bot=(50.0, 62.0, 74.0),
        glass_metal=0.26,
        glass_smooth=0.86,
        bays_x=6, floors_y=4,
        win_x0=0.20, win_x1=0.80, win_y0=0.17, win_y1=0.86,
        mullion_div_x=2, mullion_div_y=2,
        mullion_color=(82.0, 70.0, 62.0),
        spandrel_color=(232.0, 224.0, 208.0),
        seed=505, tile_repeat=2,
        clean_base_rgb=(210.0, 166.0, 128.0), clean_blend=0.68,
        has_balconies=True, has_pilasters=True,
    )

    # Style 5: Modern light travertine / precast concrete European mid-rise with wide ribbon windows
    composite_architectural_facade(
        prefix="RealFacade_LightPrecast",
        wall_maps=ph["concrete_floor_02"],
        wall_tint=(1.12, 1.14, 1.16),
        wall_desat=0.65,
        wall_metal=0.05,
        wall_smooth_mul=0.26,
        sky_glass_top=(112.0, 142.0, 170.0),
        sky_glass_bot=(56.0, 74.0, 92.0),
        glass_metal=0.38,
        glass_smooth=0.90,
        bays_x=6, floors_y=4,
        win_x0=0.10, win_x1=0.90, win_y0=0.24, win_y1=0.84,
        mullion_div_x=3, mullion_div_y=1,
        mullion_color=(94.0, 100.0, 108.0),
        spandrel_color=(212.0, 214.0, 216.0),
        seed=606, tile_repeat=2,
        clean_base_rgb=(204.0, 206.0, 208.0), clean_blend=0.62,
        has_pilasters=True,
    )

    # Verify all 8 satellite orthophotos exist (re-download only if missing)
    manifest = json.loads((OSM_DIR / "manifest.json").read_text())
    for entry in manifest["districts"]:
        did = entry["id"]
        existing = OUT_DIR / f"Ortho_{did}.jpg"
        if existing.exists() and existing.stat().st_size > 200000:
            print(f"[SKIP] Satellite Orthophoto exists -> {existing.name}")
            continue
        dj = json.loads((OSM_DIR / f"{did}.json").read_text())
        out_p = build_satellite_orthophoto(did, dj["lat"], dj["lon"])
        print(f"[OK] Satellite Orthophoto 2048x2048 -> {out_p.name} ({out_p.stat().st_size // 1024} KB)")

    print("\n[DONE] All 6 daytime facades, tree bark/foliage PBR packs, HDRI sky & orthophotos ready!")


if __name__ == "__main__":
    main()
