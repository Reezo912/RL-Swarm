#!/usr/bin/env python3
"""
Downloads 8 real, non-grid OpenStreetMap urban districts via Overpass API and exports
accurate metric-local JSON files for Unity (unity-project/Assets/Resources/OsmDistricts/).

Key geometric fidelity guarantees:
- Strict type=multipolygon handling (never concatenates type=building grouping relations)
- Strictly closed outer & inner courtyard hole rings (never closes open chains with diagonal chords)
- Real courtyard holes exported as building.holes[{points:[...]}] for hollow European perimeter blocks
- Filters out underground structures (location=underground, layer < 0, tunnel, ruins, min_height > 4m)
- Exact Sutherland-Hodgman clipping only at ±OUTER_HALF (never distorts playable buildings by vertex clamping)
- Crisp architectural silhouettes (eps=0.35m, up to 120 vertices per footprint)

Playable district: 550m x 100m x 550m (half = 275m)
Real surrounding metropolis skyline: 740m x 740m (half = 370m)
"""
from __future__ import annotations

import argparse
import io
import json
import math
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Any

import numpy as np
from PIL import Image

OVERPASS_ENDPOINTS = [
    "https://overpass-api.de/api/interpreter",
    "https://overpass.kumi.systems/api/interpreter",
    "https://lz4.overpass-api.de/api/interpreter",
]

TERRARIUM_URL = "https://s3.amazonaws.com/elevation-tiles-prod/terrarium/{z}/{x}/{y}.png"
DEM_ZOOM = 14
DEM_GRID_SIZE = 65
DEM_SPAN_METERS = 760.0
DEM_MAX_RELIEF_METERS = 26.0

DISTRICTS = [
    {
        "id": "madrid_atocha_delicias",
        "displayName": "Madrid - Atocha, Vias & Delicias",
        "lat": 40.4024,
        "lon": -3.6888,
        "difficulty": 2,
        "defaultHeight": 24.5,
    },
    {
        "id": "madrid_nuevos_ministerios",
        "displayName": "Madrid - Nuevos Ministerios & AZCA",
        "lat": 40.4464,
        "lon": -3.6948,
        "difficulty": 3,
        "defaultHeight": 31.5,
    },
    {
        "id": "bilbao_abando_ria",
        "displayName": "Bilbao - Ria, Puentes & Abando",
        "lat": 43.2616,
        "lon": -2.9278,
        "difficulty": 1,
        "defaultHeight": 24.5,
    },
    {
        "id": "paris_bastille",
        "displayName": "Paris - Place de la Bastille & Canal",
        "lat": 48.8532,
        "lon": 2.3692,
        "difficulty": 2,
        "defaultHeight": 24.5,
    },
    {
        "id": "london_borough_viaducts",
        "displayName": "London - Borough Rail Viaducts & Shard",
        "lat": 51.5042,
        "lon": -0.0888,
        "difficulty": 3,
        "defaultHeight": 31.5,
    },
    {
        "id": "tokyo_shibuya",
        "displayName": "Tokyo - Shibuya Scramble & Overpass",
        "lat": 35.6596,
        "lon": 139.6998,
        "difficulty": 3,
        "defaultHeight": 35.0,
    },
    {
        "id": "barcelona_clot_diagonal",
        "displayName": "Barcelona - Clot, Diagonal & Tranvia",
        "lat": 41.4068,
        "lon": 2.1892,
        "difficulty": 1,
        "defaultHeight": 24.5,
    },
    {
        "id": "zurich_limmat_rail",
        "displayName": "Zurich - Limmat Bridges, Trams & Old Town",
        "lat": 47.3765,
        "lon": 8.5418,
        "difficulty": 2,
        "defaultHeight": 21.0,
    },
    {
        "id": "lisbon_baixa_chiado",
        "displayName": "Lisbon - Baixa, Rossio & Chiado Hills",
        "lat": 38.7117,
        "lon": -9.1394,
        "difficulty": 3,
        "defaultHeight": 21.0,
    },
    {
        "id": "san_francisco_nob_hill",
        "displayName": "San Francisco - Nob Hill & Financial",
        "lat": 37.7918,
        "lon": -122.4112,
        "difficulty": 3,
        "defaultHeight": 31.5,
    },
    {
        "id": "granada_centro_albaicin",
        "displayName": "Granada - Darro Valley & Albaicin",
        "lat": 37.1778,
        "lon": -3.5955,
        "difficulty": 2,
        "defaultHeight": 17.5,
    },
    {
        "id": "rome_trastevere_tiber",
        "displayName": "Rome - Tiber Bridges & Trastevere",
        "lat": 41.8902,
        "lon": 12.4730,
        "difficulty": 2,
        "defaultHeight": 21.0,
    },
    {
        "id": "seoul_gangnam_teheran",
        "displayName": "Seoul - Gangnam & Teheran-ro",
        "lat": 37.5008,
        "lon": 127.0366,
        "difficulty": 2,
        "defaultHeight": 35.0,
    },
    {
        "id": "new_york_midtown_east",
        "displayName": "New York - Midtown & Grand Central",
        "lat": 40.7527,
        "lon": -73.9772,
        "difficulty": 3,
        "defaultHeight": 45.5,
    },
    {
        "id": "edinburgh_old_town",
        "displayName": "Edinburgh - Old Town Ridge & Bridges",
        "lat": 55.9501,
        "lon": -3.1883,
        "difficulty": 3,
        "defaultHeight": 21.0,
    },
    {
        "id": "prague_malastrana_vltava",
        "displayName": "Prague - Vltava Bridges & Mala Strana",
        "lat": 50.0875,
        "lon": 14.4095,
        "difficulty": 1,
        "defaultHeight": 21.0,
        "split": "train",
    },
    # --- Zero-shot hold-out evaluation districts (never sampled during training; district_split=1) ---
    {
        "id": "hong_kong_central_midlevels",
        "displayName": "Hong Kong - Central & Mid-Levels Slope (Eval)",
        "lat": 22.2800,
        "lon": 114.1558,
        "difficulty": 3,
        "defaultHeight": 52.0,
        "split": "eval",
    },
    {
        "id": "amsterdam_jordaan_canals",
        "displayName": "Amsterdam - Jordaan Canals & Bridges (Eval)",
        "lat": 52.3745,
        "lon": 4.8838,
        "difficulty": 2,
        "defaultHeight": 17.5,
        "split": "eval",
    },
    {
        "id": "istanbul_galata_karakoy",
        "displayName": "Istanbul - Galata Ridge & Golden Horn (Eval)",
        "lat": 41.0256,
        "lon": 28.9741,
        "difficulty": 3,
        "defaultHeight": 21.0,
        "split": "eval",
    },
    {
        "id": "chicago_loop_river",
        "displayName": "Chicago - Loop L-Viaducts & River Canyon (Eval)",
        "lat": 41.8868,
        "lon": -87.6308,
        "difficulty": 3,
        "defaultHeight": 45.5,
        "split": "eval",
    },
]

ARENA_HALF = 275.0  # Playable 550m x 550m geofence
OUTER_HALF = 370.0  # Real surrounding city skyline (740m x 740m total)
FLOOR_HEIGHT = 3.5

ROAD_WIDTHS = {
    "motorway": 14.0,
    "motorway_link": 10.0,
    "trunk": 13.0,
    "trunk_link": 9.5,
    "primary": 11.5,
    "primary_link": 8.5,
    "secondary": 9.5,
    "secondary_link": 7.5,
    "tertiary": 8.0,
    "tertiary_link": 6.5,
    "residential": 6.5,
    "unclassified": 6.5,
    "living_street": 5.5,
    "pedestrian": 5.2,
}

SKIP_BUILDING_TYPES = {
    "no", "underground", "ruins", "demolished", "razed", "construction",
    "bunker", "tunnel", "bridge", "carport", "greenhouse",
}


def latlon_to_local(lat: float, lon: float, lat0: float, lon0: float) -> tuple[float, float]:
    m_per_deg_lat = 111320.0
    m_per_deg_lon = 111320.0 * math.cos(math.radians(lat0))
    return (round((lon - lon0) * m_per_deg_lon, 2), round((lat - lat0) * m_per_deg_lat, 2))


def query_overpass(lat: float, lon: float, half_m: float = 470.0) -> dict[str, Any]:
    dlat = half_m / 111320.0
    dlon = half_m / (111320.0 * math.cos(math.radians(lat)))
    s, w, n, e = lat - dlat, lon - dlon, lat + dlat, lon + dlon
    bbox = f"{s:.6f},{w:.6f},{n:.6f},{e:.6f}"

    query = f"""
[out:json][timeout:90];
(
  way["building"]({bbox});
  way["building:part"]({bbox});
  relation["building"]["type"="multipolygon"]({bbox});
  relation["building:part"]["type"="multipolygon"]({bbox});
  way["highway"~"^(motorway|motorway_link|trunk|trunk_link|primary|primary_link|secondary|secondary_link|tertiary|tertiary_link|residential|unclassified|living_street|pedestrian)$"]({bbox});
  way["railway"~"^(rail|light_rail|tram|subway|monorail)$"]({bbox});
  node["railway"="level_crossing"]({bbox});
  way["leisure"~"^(park|garden|pitch|playground)$"]({bbox});
  way["landuse"~"^(grass|meadow|forest|recreation_ground|village_green)$"]({bbox});
  way["natural"~"^(water|wood)$"]({bbox});
  relation["natural"="water"]["type"="multipolygon"]({bbox});
  way["waterway"~"^(riverbank|river|canal|dock)$"]({bbox});
  node["natural"="tree"]({bbox});
);
out body;
>;
out skel qt;
""".strip()

    data = urllib.parse.urlencode({"data": query}).encode("utf-8")
    last_err = None
    for attempt in range(5):
        endpoint = OVERPASS_ENDPOINTS[attempt % len(OVERPASS_ENDPOINTS)]
        req = urllib.request.Request(
            endpoint,
            data=data,
            headers={"User-Agent": "RL-Swarm-CUAS-Simulator/2.0 (research)"},
        )
        try:
            with urllib.request.urlopen(req, timeout=80) as resp:
                return json.loads(resp.read().decode("utf-8"))
        except (urllib.error.URLError, TimeoutError, json.JSONDecodeError) as exc:
            last_err = exc
            time.sleep(3.0 + attempt * 3.0)
    raise RuntimeError(f"Overpass query failed for ({lat}, {lon}): {last_err}")


def signed_area(pts: list[tuple[float, float]]) -> float:
    a = 0.0
    n = len(pts)
    for i in range(n):
        x1, y1 = pts[i]
        x2, y2 = pts[(i + 1) % n]
        a += x1 * y2 - x2 * y1
    return 0.5 * a


def simplify_polyline(pts: list[tuple[float, float]], eps: float) -> list[tuple[float, float]]:
    if len(pts) <= 2:
        return pts
    x1, y1 = pts[0]
    x2, y2 = pts[-1]
    dx, dy = x2 - x1, y2 - y1
    denom = math.hypot(dx, dy)
    max_d = -1.0
    idx = 0
    for i in range(1, len(pts) - 1):
        px, py = pts[i]
        d = math.hypot(px - x1, py - y1) if denom < 1e-6 else abs(dy * px - dx * py + x2 * y1 - y2 * x1) / denom
        if d > max_d:
            max_d = d
            idx = i
    if max_d > eps:
        left = simplify_polyline(pts[: idx + 1], eps)
        right = simplify_polyline(pts[idx:], eps)
        return left[:-1] + right
    return [pts[0], pts[-1]]


def clip_polygon_to_box(pts: list[tuple[float, float]], half: float) -> list[tuple[float, float]]:
    """Exact Sutherland-Hodgman 2D polygon clipping against [-half, +half]^2."""
    def clip_edge(poly: list[tuple[float, float]], inside_fn, intersect_fn) -> list[tuple[float, float]]:
        if not poly:
            return []
        out: list[tuple[float, float]] = []
        s = poly[-1]
        s_in = inside_fn(s)
        for e in poly:
            e_in = inside_fn(e)
            if e_in:
                if not s_in:
                    out.append(intersect_fn(s, e))
                out.append(e)
            elif s_in:
                out.append(intersect_fn(s, e))
            s, s_in = e, e_in
        return out

    def ix_x(a, b, x_val):
        dx = b[0] - a[0]
        t = 0.0 if abs(dx) < 1e-9 else (x_val - a[0]) / dx
        return (round(x_val, 2), round(a[1] + t * (b[1] - a[1]), 2))

    def ix_z(a, b, z_val):
        dz = b[1] - a[1]
        t = 0.0 if abs(dz) < 1e-9 else (z_val - a[1]) / dz
        return (round(a[0] + t * (b[0] - a[0]), 2), round(z_val, 2))

    poly = list(pts)
    poly = clip_edge(poly, lambda p: p[0] >= -half, lambda a, b: ix_x(a, b, -half))
    poly = clip_edge(poly, lambda p: p[0] <= +half, lambda a, b: ix_x(a, b, +half))
    poly = clip_edge(poly, lambda p: p[1] >= -half, lambda a, b: ix_z(a, b, -half))
    poly = clip_edge(poly, lambda p: p[1] <= +half, lambda a, b: ix_z(a, b, +half))
    return poly


def clean_polygon(
    pts: list[tuple[float, float]],
    min_edge: float = 0.65,
    eps: float = 0.35,
    min_area: float = 16.0,
    max_verts: int = 120,
) -> list[tuple[float, float]]:
    if len(pts) < 3:
        return []
    if math.hypot(pts[0][0] - pts[-1][0], pts[0][1] - pts[-1][1]) < 0.05:
        pts = pts[:-1]
    if len(pts) < 3:
        return []

    closed = pts + [pts[0]]
    simp = simplify_polyline(closed, eps)
    if len(simp) > 1 and math.hypot(simp[0][0] - simp[-1][0], simp[0][1] - simp[-1][1]) < 0.05:
        simp = simp[:-1]

    dedup: list[tuple[float, float]] = []
    for p in simp:
        if not dedup or math.hypot(p[0] - dedup[-1][0], p[1] - dedup[-1][1]) >= min_edge:
            dedup.append((round(p[0], 2), round(p[1], 2)))
    if len(dedup) >= 2 and math.hypot(dedup[0][0] - dedup[-1][0], dedup[0][1] - dedup[-1][1]) < min_edge:
        dedup.pop()
    if len(dedup) < 3:
        return []

    cleaned: list[tuple[float, float]] = []
    n = len(dedup)
    for i in range(n):
        p0 = dedup[(i - 1) % n]
        p1 = dedup[i]
        p2 = dedup[(i + 1) % n]
        v1 = (p1[0] - p0[0], p1[1] - p0[1])
        v2 = (p2[0] - p1[0], p2[1] - p1[1])
        l1 = math.hypot(*v1)
        l2 = math.hypot(*v2)
        if l1 < 1e-4 or l2 < 1e-4:
            continue
        if abs(v1[0] * v2[1] - v1[1] * v2[0]) / (l1 * l2) > 0.03:
            cleaned.append(p1)

    if len(cleaned) < 3:
        cleaned = dedup
    if len(cleaned) < 3:
        return []

    area = signed_area(cleaned)
    if abs(area) < min_area:
        return []
    if area < 0:
        cleaned.reverse()

    if len(cleaned) > max_verts and eps < 2.2:
        return clean_polygon(cleaned, min_edge=min_edge * 1.45, eps=eps * 1.75, min_area=min_area, max_verts=max_verts)
    return cleaned


def is_underground_or_non_building(tags: dict[str, str], is_part: bool = False) -> bool:
    bval = (tags.get("building:part") if is_part else tags.get("building") or "").lower().strip()
    if bval in SKIP_BUILDING_TYPES:
        return True
    if (tags.get("location") or "").lower() in ("underground", "subterranean"):
        return True
    if (tags.get("tunnel") or "").lower() not in ("", "no", "false"):
        return True
    if "demolished:building" in tags or "razed:building" in tags:
        return True

    # Reject negative-layer underground structures (metro concourses, underground parking)
    layer_raw = tags.get("layer")
    if layer_raw:
        try:
            if float(layer_raw.split(";")[0].strip()) < 0:
                return True
        except ValueError:
            pass

    # Reject explicitly zero above-ground levels
    lvl_raw = tags.get("building:levels")
    if lvl_raw:
        try:
            if float(lvl_raw.strip().replace(",", ".").split(";")[0]) <= 0.0:
                return True
        except ValueError:
            pass

    # Reject floating aerial bridges / skywalks starting high off the ground
    min_h_raw = tags.get("min_height") or tags.get("building:min_height")
    if min_h_raw:
        try:
            if float(min_h_raw.strip().lower().replace("m", "").replace(",", ".").split(";")[0]) > 4.5:
                return True
        except ValueError:
            pass
    min_lvl_raw = tags.get("building:min_level")
    if min_lvl_raw:
        try:
            if float(min_lvl_raw.strip().replace(",", ".").split(";")[0]) > 1.2:
                return True
        except ValueError:
            pass

    return False


def snap_floors(h: float) -> float:
    floors = max(2, min(22, round(h / FLOOR_HEIGHT)))
    return round(floors * FLOOR_HEIGHT, 2)


def parse_height(tags: dict[str, str], default_h: float, seed_val: int) -> float:
    raw_h = tags.get("height") or tags.get("building:height")
    if raw_h:
        s = raw_h.strip().lower().replace("m", "").replace(",", ".").split(";")[0].strip()
        try:
            h = float(s)
            if 3.5 <= h <= 320.0:
                return snap_floors(min(h, 77.0))
        except ValueError:
            pass

    raw_lvl = tags.get("building:levels")
    if raw_lvl:
        s = raw_lvl.strip().replace(",", ".").split(";")[0].strip()
        try:
            lvl = float(s)
            if 1.0 <= lvl <= 70.0:
                return snap_floors(min(lvl * FLOOR_HEIGHT, 77.0))
        except ValueError:
            pass

    btype = (tags.get("building") or tags.get("building:part") or "yes").lower()
    if btype in ("roof", "garage", "garages", "kiosk", "shed"):
        base = 7.0
    elif btype in ("train_station", "station", "transportation"):
        base = 17.5
    elif btype in ("office", "commercial", "hotel", "tower", "skyscraper"):
        base = default_h * 1.25
    elif btype in ("industrial", "warehouse", "retail"):
        base = 14.0
    else:
        base = default_h

    jitter = ((seed_val % 7) - 3) * FLOOR_HEIGHT * 0.65
    return snap_floors(max(10.5, min(73.5, base + jitter)))


def infer_style(tags: dict[str, str], height: float, seed_val: int) -> int:
    mat = (tags.get("building:material") or "").lower()
    btype = (tags.get("building") or tags.get("building:part") or "").lower()
    if "glass" in mat or "mirror" in mat:
        return 0
    if "brick" in mat or "terracotta" in mat:
        return 3
    if "metal" in mat or "steel" in mat:
        return 2
    if "stone" in mat or "concrete" in mat or "plaster" in mat or "sandstone" in mat:
        return 1
    if height >= 42.0:
        return 0 if (seed_val % 2 == 0) else 2
    if btype in ("office", "commercial", "hotel", "train_station"):
        return seed_val % 3
    if btype in ("apartments", "residential", "house"):
        return 1 if (seed_val % 2 == 0) else 3
    return seed_val % 4


def parse_elevation(tags: dict[str, str], is_rail: bool = False) -> tuple[bool, float]:
    bridge = tags.get("bridge", "").lower() not in ("", "no", "false")
    tunnel = tags.get("tunnel", "").lower() not in ("", "no", "false")
    layer_raw = tags.get("layer", "0")
    try:
        layer = int(float(layer_raw.split(";")[0]))
    except ValueError:
        layer = 0

    if tunnel or layer < 0:
        return (False, -1.0)

    if bridge or layer >= 1:
        elev = 7.5 + min(2, max(0, layer - 1)) * 3.5
        if is_rail:
            elev = max(elev, 8.5)
        return (True, elev)
    return (False, 0.0)


def point_in_poly(px: float, pz: float, poly: list[tuple[float, float]]) -> bool:
    inside = False
    n = len(poly)
    j = n - 1
    for i in range(n):
        xi, zi = poly[i]
        xj, zj = poly[j]
        if ((zi > pz) != (zj > pz)) and (px < (xj - xi) * (pz - zi) / ((zj - zi) + 1e-12) + xi):
            inside = not inside
        j = i
    return inside


def dist_point_to_segment(px: float, pz: float, ax: float, az: float, bx: float, bz: float) -> float:
    dx, dz = bx - ax, bz - az
    l2 = dx * dx + dz * dz
    if l2 < 1e-8:
        return math.hypot(px - ax, pz - az)
    t = max(0.0, min(1.0, ((px - ax) * dx + (pz - az) * dz) / l2))
    return math.hypot(px - (ax + t * dx), pz - (az + t * dz))


def dist_to_poly_boundary(px: float, pz: float, poly: list[tuple[float, float]], holes: list[list[tuple[float, float]]] | None = None) -> float:
    in_outer = point_in_poly(px, pz, poly)
    if in_outer:
        if holes:
            for h in holes:
                if point_in_poly(px, pz, h):
                    # Point is inside an open courtyard hole -> clear of solid building!
                    best_h = 1e9
                    for i in range(len(h)):
                        d = dist_point_to_segment(px, pz, h[i][0], h[i][1], h[(i + 1) % len(h)][0], h[(i + 1) % len(h)][1])
                        if d < best_h:
                            best_h = d
                    return best_h
        return -1.0
    best = 1e9
    n = len(poly)
    for i in range(n):
        a = poly[i]
        b = poly[(i + 1) % n]
        d = dist_point_to_segment(px, pz, a[0], a[1], b[0], b[1])
        if d < best:
            best = d
    return best


def segment_intersection(
    a1: tuple[float, float], a2: tuple[float, float],
    b1: tuple[float, float], b2: tuple[float, float],
) -> tuple[float, float] | None:
    x1, y1 = a1
    x2, y2 = a2
    x3, y3 = b1
    x4, y4 = b2
    denom = (x1 - x2) * (y3 - y4) - (y1 - y2) * (x3 - x4)
    if abs(denom) < 1e-6:
        return None
    t = ((x1 - x3) * (y3 - y4) - (y1 - y3) * (x3 - x4)) / denom
    u = -((x1 - x2) * (y1 - y3) - (y1 - y2) * (x1 - x3)) / denom
    if 0.0 <= t <= 1.0 and 0.0 <= u <= 1.0:
        return (round(x1 + t * (x2 - x1), 2), round(y1 + t * (y2 - y1), 2))
    return None


def assemble_closed_rings(
    member_ways: list[list[int]],
    nodes: dict[int, tuple[float, float]],
    min_area: float = 16.0,
) -> list[list[tuple[float, float]]]:
    """
    Chains OSM way node-ID lists into STRICTLY CLOSED polygon rings.
    Open / broken chains are discarded so an incomplete relation never draws a giant diagonal chord across streets!
    """
    chains = [list(w) for w in member_ways if len(w) >= 2]
    rings: list[list[int]] = []

    while chains:
        cur = chains.pop(0)
        changed = True
        while changed and cur[0] != cur[-1]:
            changed = False
            for idx, ch in enumerate(chains):
                if cur[-1] == ch[0]:
                    cur.extend(ch[1:])
                    chains.pop(idx)
                    changed = True
                    break
                if cur[-1] == ch[-1]:
                    cur.extend(reversed(ch[:-1]))
                    chains.pop(idx)
                    changed = True
                    break
                if cur[0] == ch[-1]:
                    cur = ch[:-1] + cur
                    chains.pop(idx)
                    changed = True
                    break
                if cur[0] == ch[0]:
                    cur = list(reversed(ch[1:])) + cur
                    chains.pop(idx)
                    changed = True
                    break

        if len(cur) < 4:
            continue

        # STRICT closure requirement: same node ID OR physical gap < 1.0m
        is_closed = (cur[0] == cur[-1])
        if not is_closed and cur[0] in nodes and cur[-1] in nodes:
            p0, p1 = nodes[cur[0]], nodes[cur[-1]]
            if math.hypot(p0[0] - p1[0], p0[1] - p1[1]) <= 1.0:
                is_closed = True
        if is_closed:
            rings.append(cur)

    polys: list[list[tuple[float, float]]] = []
    for ring in rings:
        pts = [nodes[nid] for nid in ring if nid in nodes]
        cp = clean_polygon(pts, min_area=min_area)
        if cp:
            polys.append(cp)
    return polys


def process_district(cfg: dict[str, Any], raw: dict[str, Any]) -> dict[str, Any]:
    lat0, lon0 = cfg["lat"], cfg["lon"]
    nodes: dict[int, tuple[float, float]] = {}
    way_nodes: dict[int, list[int]] = {}
    ways: list[dict[str, Any]] = []
    relations: list[dict[str, Any]] = []
    crossing_nodes: list[tuple[float, float]] = []
    tree_nodes: list[tuple[float, float]] = []

    for el in raw.get("elements", []):
        etype = el.get("type")
        if etype == "node":
            p = latlon_to_local(el["lat"], el["lon"], lat0, lon0)
            nodes[el["id"]] = p
            tags = el.get("tags") or {}
            if tags.get("railway") == "level_crossing":
                if abs(p[0]) <= ARENA_HALF and abs(p[1]) <= ARENA_HALF:
                    crossing_nodes.append(p)
            if tags.get("natural") == "tree":
                if abs(p[0]) <= ARENA_HALF + 25 and abs(p[1]) <= ARENA_HALF + 25:
                    tree_nodes.append(p)
        elif etype == "way":
            way_nodes[el["id"]] = el.get("nodes", [])
            if el.get("tags"):
                ways.append(el)
        elif etype == "relation":
            if el.get("tags"):
                relations.append(el)

    buildings: list[dict[str, Any]] = []
    building_parts: list[tuple[list[tuple[float, float]], list[list[tuple[float, float]]], float, int]] = []
    roads: list[dict[str, Any]] = []
    railways: list[dict[str, Any]] = []
    parks: list[dict[str, Any]] = []
    waters: list[dict[str, Any]] = []
    used_building_way_ids: set[int] = set()

    def add_building(
        poly: list[tuple[float, float]],
        h: float,
        style: int,
        holes: list[list[tuple[float, float]]] | None = None,
    ) -> None:
        # Exact Sutherland-Hodgman clip ONLY at OUTER_HALF (never warp playable buildings!)
        clipped = clip_polygon_to_box(poly, OUTER_HALF)
        clipped = clean_polygon(clipped, min_edge=0.6, eps=0.35, min_area=16.0)
        if not clipped:
            return

        xs = [p[0] for p in clipped]
        zs = [p[1] for p in clipped]
        cx = sum(xs) / len(xs)
        cz = sum(zs) / len(zs)
        if abs(cx) > OUTER_HALF or abs(cz) > OUTER_HALF:
            return

        touches_playable = (max(xs) > -ARENA_HALF + 2.0 and min(xs) < ARENA_HALF - 2.0 and
                            max(zs) > -ARENA_HALF + 2.0 and min(zs) < ARENA_HALF - 2.0)
        is_outer = not touches_playable

        clean_holes: list[dict[str, Any]] = []
        if holes:
            outer_area = abs(signed_area(clipped))
            for hr in holes:
                # Clip courtyard hole slightly inside OUTER_HALF and ensure strictly inside clipped outer polygon
                hc = clip_polygon_to_box(hr, OUTER_HALF - 1.0)
                hc = clean_polygon(hc, min_edge=0.6, eps=0.35, min_area=20.0)
                if not hc:
                    continue
                if abs(signed_area(hc)) >= outer_area * 0.88:
                    continue
                # Verify all vertices of hole stay strictly inside outer ring (with >= 0.45m wall thickness)
                if all(point_in_poly(p[0], p[1], clipped) and dist_to_poly_boundary(p[0], p[1], clipped) < 0 for p in hc):
                    # Verify hole boundary doesn't touch outer boundary
                    min_wall = min(
                        min(dist_point_to_segment(p[0], p[1], clipped[i][0], clipped[i][1], clipped[(i + 1) % len(clipped)][0], clipped[(i + 1) % len(clipped)][1])
                            for i in range(len(clipped)))
                        for p in hc
                    )
                    if min_wall >= 0.65:
                        clean_holes.append({"points": [{"x": p[0], "z": p[1]} for p in hc]})

        entry: dict[str, Any] = {
            "points": [{"x": p[0], "z": p[1]} for p in clipped],
            "height": h,
            "style": style,
            "isOuterSkyline": is_outer,
        }
        if clean_holes:
            entry["holes"] = clean_holes
        buildings.append(entry)

    # 1. Collect building:part ways (gives stepped skyscrapers & complex landmarks like AZCA, Shard, Atocha!)
    for w in ways:
        tags = w.get("tags", {})
        if "building:part" in tags and "building" not in tags:
            if is_underground_or_non_building(tags, is_part=True):
                continue
            pts = [nodes[nid] for nid in w.get("nodes", []) if nid in nodes]
            if len(pts) < 4 or math.hypot(pts[0][0] - pts[-1][0], pts[0][1] - pts[-1][1]) > 1.0:
                continue
            poly = clean_polygon(pts)
            if not poly:
                continue
            h = parse_height(tags, cfg["defaultHeight"], w["id"])
            style = infer_style(tags, h, w["id"])
            building_parts.append((poly, [], h, style))

    # 2. Strict type=multipolygon relations ONLY (courtyard buildings with real inner holes & water bodies)
    for rel in relations:
        tags = rel.get("tags", {})
        if tags.get("type") != "multipolygon":
            continue
        is_bldg = "building" in tags
        is_bldg_part = ("building:part" in tags) and not is_bldg
        is_water = tags.get("natural") == "water" or tags.get("waterway") in ("riverbank", "dock")
        if not (is_bldg or is_bldg_part or is_water):
            continue
        if is_bldg and is_underground_or_non_building(tags, is_part=False):
            continue
        if is_bldg_part and is_underground_or_non_building(tags, is_part=True):
            continue

        outer_refs: list[list[int]] = []
        inner_refs: list[list[int]] = []
        for m in rel.get("members", []):
            if m.get("type") != "way":
                continue
            role = m.get("role", "")
            wid = m["ref"]
            if wid not in way_nodes:
                continue
            if role in ("outer", ""):
                outer_refs.append(way_nodes[wid])
                if is_bldg:
                    used_building_way_ids.add(wid)
            elif role == "inner":
                inner_refs.append(way_nodes[wid])
                if is_bldg:
                    used_building_way_ids.add(wid)

        outer_polys = assemble_closed_rings(outer_refs, nodes, min_area=16.0)
        inner_polys = assemble_closed_rings(inner_refs, nodes, min_area=20.0) if (is_bldg or is_bldg_part) else []

        # Match each inner courtyard hole to its smallest enclosing outer ring
        outer_holes: list[list[list[tuple[float, float]]]] = [[] for _ in outer_polys]
        for hp in inner_polys:
            hcx = sum(p[0] for p in hp) / len(hp)
            hcz = sum(p[1] for p in hp) / len(hp)
            best_o = -1
            best_area = 1e18
            for oi, op in enumerate(outer_polys):
                oa = abs(signed_area(op))
                if oa < best_area and point_in_poly(hcx, hcz, op):
                    best_area = oa
                    best_o = oi
            if best_o >= 0:
                outer_holes[best_o].append(hp)

        for oi, poly in enumerate(outer_polys):
            if is_bldg:
                h = parse_height(tags, cfg["defaultHeight"], rel["id"] + oi)
                style = infer_style(tags, h, rel["id"] + oi)
                add_building(poly, h, style, outer_holes[oi])
            elif is_bldg_part:
                h = parse_height(tags, cfg["defaultHeight"], rel["id"] + oi)
                style = infer_style(tags, h, rel["id"] + oi)
                building_parts.append((poly, outer_holes[oi], h, style))
            elif is_water:
                clipped_w = clean_polygon(clip_polygon_to_box(poly, OUTER_HALF), min_edge=1.2, eps=1.0, min_area=30.0)
                if clipped_w:
                    waters.append({"points": [{"x": p[0], "z": p[1]} for p in clipped_w]})

    # 3. Ways (closed buildings, roads, railways, parks, water)
    for w in ways:
        wid = w["id"]
        tags = w.get("tags", {})
        pts = [nodes[nid] for nid in w.get("nodes", []) if nid in nodes]
        if len(pts) < 2:
            continue

        if "building" in tags and wid not in used_building_way_ids:
            if is_underground_or_non_building(tags, is_part=False):
                continue
            # Require strictly closed building way
            if len(pts) < 4 or math.hypot(pts[0][0] - pts[-1][0], pts[0][1] - pts[-1][1]) > 1.0:
                continue
            poly = clean_polygon(pts)
            if not poly:
                continue
            h = parse_height(tags, cfg["defaultHeight"], wid)
            style = infer_style(tags, h, wid)
            add_building(poly, h, style)

        elif "highway" in tags:
            hw = tags["highway"]
            if hw not in ROAD_WIDTHS:
                continue
            is_bridge, elev = parse_elevation(tags, is_rail=False)
            if elev < 0:
                continue
            simp = simplify_polyline(pts, 0.8)
            if len(simp) < 2:
                continue
            if all(abs(p[0]) > OUTER_HALF or abs(p[1]) > OUTER_HALF for p in simp):
                continue
            width = ROAD_WIDTHS[hw]
            if tags.get("lanes"):
                try:
                    lanes = int(float(tags["lanes"].split(";")[0]))
                    width = max(5.5, min(18.0, lanes * 3.4 + 1.5))
                except ValueError:
                    pass
            roads.append({
                "points": [{"x": p[0], "z": p[1]} for p in simp],
                "width": round(width, 2),
                "elevation": elev,
                "isBridge": is_bridge,
                "isMajor": hw in ("motorway", "trunk", "primary", "secondary", "tertiary"),
                "isRoundabout": tags.get("junction") == "roundabout",
            })

        elif "railway" in tags:
            rw = tags["railway"]
            if rw not in ("rail", "light_rail", "tram", "subway", "monorail"):
                continue
            is_bridge, elev = parse_elevation(tags, is_rail=True)
            if elev < 0:
                continue
            simp = simplify_polyline(pts, 1.0)
            if len(simp) < 2:
                continue
            if all(abs(p[0]) > OUTER_HALF or abs(p[1]) > OUTER_HALF for p in simp):
                continue
            railways.append({
                "points": [{"x": p[0], "z": p[1]} for p in simp],
                "width": 4.4 if rw in ("rail", "subway") else 3.4,
                "elevation": elev,
                "isBridge": is_bridge,
            })

        elif tags.get("leisure") in ("park", "garden", "pitch", "playground") or tags.get("landuse") in ("grass", "meadow", "forest", "recreation_ground", "village_green") or tags.get("natural") == "wood":
            if len(pts) < 4 or math.hypot(pts[0][0] - pts[-1][0], pts[0][1] - pts[-1][1]) > 2.0:
                continue
            poly = clean_polygon(clip_polygon_to_box(pts, OUTER_HALF), min_edge=1.2, eps=1.0, min_area=30.0)
            if not poly:
                continue
            parks.append({"points": [{"x": p[0], "z": p[1]} for p in poly]})

        elif tags.get("natural") == "water" or tags.get("waterway") in ("riverbank", "dock"):
            if len(pts) < 4 or math.hypot(pts[0][0] - pts[-1][0], pts[0][1] - pts[-1][1]) > 2.0:
                continue
            poly = clean_polygon(clip_polygon_to_box(pts, OUTER_HALF), min_edge=1.2, eps=1.0, min_area=30.0)
            if not poly:
                continue
            waters.append({"points": [{"x": p[0], "z": p[1]} for p in poly]})

        elif tags.get("waterway") in ("river", "canal") and len(pts) >= 2:
            simp = simplify_polyline(pts, 1.5)
            half_w = 13.0 if tags.get("waterway") == "river" else 8.0
            left_pts, right_pts = [], []
            for i, p in enumerate(simp):
                p_prev = simp[max(0, i - 1)]
                p_next = simp[min(len(simp) - 1, i + 1)]
                tx, tz = p_next[0] - p_prev[0], p_next[1] - p_prev[1]
                tl = math.hypot(tx, tz) + 1e-6
                nx, nz = -tz / tl, tx / tl
                left_pts.append((round(p[0] + nx * half_w, 2), round(p[1] + nz * half_w, 2)))
                right_pts.append((round(p[0] - nx * half_w, 2), round(p[1] - nz * half_w, 2)))
            ribbon = clean_polygon(clip_polygon_to_box(left_pts + list(reversed(right_pts)), OUTER_HALF), min_edge=1.0, eps=1.0)
            if ribbon:
                waters.append({"points": [{"x": p[0], "z": p[1]} for p in ribbon]})

    # Add taller building:part shafts (stepped skyscrapers & articulated landmarks)
    for poly, holes, h, style in building_parts:
        if h >= 10.5:
            add_building(poly, h, style, holes)

    # 4. Detect surface level crossings
    level_crossings: list[dict[str, float]] = []

    def add_crossing(x: float, z: float, yaw_deg: float) -> None:
        if abs(x) > ARENA_HALF - 10.0 or abs(z) > ARENA_HALF - 10.0:
            return
        for c in level_crossings:
            if math.hypot(c["x"] - x, c["z"] - z) < 12.0:
                return
        level_crossings.append({"x": round(x, 2), "z": round(z, 2), "yawDeg": round(yaw_deg, 1)})

    for cx, cz in crossing_nodes:
        add_crossing(cx, cz, 0.0)

    surface_roads = [r for r in roads if not r["isBridge"]]
    surface_rails = [r for r in railways if not r["isBridge"]]
    for rd in surface_roads:
        rpts = [(p["x"], p["z"]) for p in rd["points"]]
        for rl in surface_rails:
            tpts = [(p["x"], p["z"]) for p in rl["points"]]
            for i in range(len(rpts) - 1):
                for j in range(len(tpts) - 1):
                    inter = segment_intersection(rpts[i], rpts[i + 1], tpts[j], tpts[j + 1])
                    if inter is not None:
                        yaw = math.degrees(math.atan2(rpts[i + 1][0] - rpts[i][0], rpts[i + 1][1] - rpts[i][1]))
                        add_crossing(inter[0], inter[1], yaw)

    # 5. Verified open plaza candidates for grounded Helipads (clear of solid buildings & water; open courtyards ok!)
    inner_bldg_shapes = [
        (
            [(p["x"], p["z"]) for p in b["points"]],
            [[(hp["x"], hp["z"]) for hp in h["points"]] for h in b.get("holes", [])],
        )
        for b in buildings
        if not b["isOuterSkyline"]
    ]
    water_polys = [[(p["x"], p["z"]) for p in w["points"]] for w in waters]

    scored_spots: list[tuple[float, float, float]] = []
    for gx in range(-112, 116, 14):
        for gz in range(-112, 116, 14):
            px, pz = float(gx), float(gz)
            if any(point_in_poly(px, pz, wp) for wp in water_polys):
                continue
            min_d = 999.0
            inside_any = False
            for poly, b_holes in inner_bldg_shapes:
                d = dist_to_poly_boundary(px, pz, poly, b_holes)
                if d < 0:
                    inside_any = True
                    break
                if d < min_d:
                    min_d = d
            if inside_any or min_d < 10.5:
                continue
            center_bonus = max(0.0, 28.0 - math.hypot(px, pz) * 0.18)
            scored_spots.append((min_d + center_bonus, px, pz))

    scored_spots.sort(reverse=True)
    helipads: list[dict[str, float]] = []
    for _, px, pz in scored_spots:
        if all(math.hypot(px - h["x"], pz - h["z"]) >= 46.0 for h in helipads):
            helipads.append({"x": px, "z": pz})
            if len(helipads) >= 12:
                break

    if not helipads:
        helipads = [{"x": 0.0, "z": 0.0}]

    trees_out = [{"x": p[0], "z": p[1]} for p in tree_nodes[:220]]
    inner_bldg_count = sum(1 for b in buildings if not b["isOuterSkyline"])
    outer_bldg_count = len(buildings) - inner_bldg_count
    courtyard_count = sum(len(b.get("holes", [])) for b in buildings)
    bridge_count = sum(1 for r in roads if r["isBridge"]) + sum(1 for r in railways if r["isBridge"])

    return {
        "id": cfg["id"],
        "displayName": cfg["displayName"],
        "lat": lat0,
        "lon": lon0,
        "difficulty": cfg["difficulty"],
        "arenaSize": ARENA_HALF * 2.0,
        "buildings": buildings,
        "roads": roads,
        "railways": railways,
        "levelCrossings": level_crossings,
        "parks": parks,
        "waters": waters,
        "trees": trees_out,
        "helipadCandidates": helipads,
        "stats": {
            "innerBuildings": inner_bldg_count,
            "outerSkylineBuildings": outer_bldg_count,
            "courtyardHoles": courtyard_count,
            "roads": len(roads),
            "railways": len(railways),
            "elevatedBridges": bridge_count,
            "levelCrossings": len(level_crossings),
            "parks": len(parks),
            "waters": len(waters),
            "trees": len(trees_out),
            "helipadCandidates": len(helipads),
        },
    }


def _latlon_to_tile_float(lat: float, lon: float, zoom: int) -> tuple[float, float]:
    n = 1 << zoom
    x = (lon + 180.0) / 360.0 * n
    lat_rad = math.radians(lat)
    y = (1.0 - math.asinh(math.tan(lat_rad)) / math.pi) / 2.0 * n
    return x, y


def _fetch_terrarium_tile(zoom: int, tx: int, ty: int, cache: dict[tuple[int, int, int], np.ndarray]) -> np.ndarray:
    key = (zoom, tx, ty)
    if key in cache:
        return cache[key]
    url = TERRARIUM_URL.format(z=zoom, x=tx, y=ty)
    last_err = None
    for attempt in range(4):
        try:
            req = urllib.request.Request(url, headers={"User-Agent": "RL-Swarm-CUAS-Simulator/2.0 (research)"})
            with urllib.request.urlopen(req, timeout=25) as resp:
                img = Image.open(io.BytesIO(resp.read())).convert("RGB")
                rgb = np.asarray(img, dtype=np.float64)
                elev = (rgb[:, :, 0] * 256.0 + rgb[:, :, 1] + rgb[:, :, 2] / 256.0) - 32768.0
                cache[key] = elev
                return elev
        except (urllib.error.URLError, TimeoutError, OSError) as exc:
            last_err = exc
            time.sleep(1.5 * (attempt + 1))
    raise RuntimeError(f"Terrarium DEM fetch failed for {url}: {last_err}")


def _bare_earth_filter(grid: np.ndarray, radius: int = 4, pct: float = 15.0, smooth_passes: int = 6) -> np.ndarray:
    """
    Removes skyscraper/canopy radar spikes from urban DSM tiles (SRTM/ALOS Terrarium) using a
    circular lower-envelope percentile filter (~95m diameter) followed by separable Gaussian smoothing,
    preserving true bare-earth hills, valleys, and smooth realistic street slopes.
    """
    h, w = grid.shape
    padded = np.pad(grid, radius, mode="edge")
    windows = []
    for dy in range(-radius, radius + 1):
        for dx in range(-radius, radius + 1):
            if dy * dy + dx * dx <= radius * radius + 1:
                windows.append(padded[radius + dy : radius + dy + h, radius + dx : radius + dx + w])
    low_env = np.percentile(np.stack(windows, axis=0), pct, axis=0)

    kernel = np.array([0.06, 0.24, 0.40, 0.24, 0.06], dtype=np.float64)
    out = low_env
    for _ in range(smooth_passes):
        p = np.pad(out, ((0, 0), (2, 2)), mode="edge")
        out = sum(kernel[k] * p[:, k : k + w] for k in range(5))
        p = np.pad(out, ((2, 2), (0, 0)), mode="edge")
        out = sum(kernel[k] * p[k : k + h, :] for k in range(5))
    return out


def fetch_dem_elevation_grid(
    lat0: float,
    lon0: float,
    grid_size: int = DEM_GRID_SIZE,
    span_m: float = DEM_SPAN_METERS,
    max_relief_m: float = DEM_MAX_RELIEF_METERS,
) -> tuple[list[float], float, float]:
    """
    Samples real AWS Mapzen Terrarium elevation tiles across [-span_m/2, +span_m/2]^2,
    extracts clean bare-earth urban topography (stripping skyscraper DSM spikes),
    shifts min elevation to 0.0m, and caps extreme relief proportionally.
    Returns (row_major_grid, effective_max_relief, raw_bare_earth_relief).
    """
    half = span_m * 0.5
    m_per_deg_lat = 111320.0
    m_per_deg_lon = 111320.0 * math.cos(math.radians(lat0))
    tile_cache: dict[tuple[int, int, int], np.ndarray] = {}
    raw_grid = np.zeros((grid_size, grid_size), dtype=np.float64)

    for iz in range(grid_size):
        local_z = -half + (iz / (grid_size - 1)) * span_m
        lat = lat0 + local_z / m_per_deg_lat
        for ix in range(grid_size):
            local_x = -half + (ix / (grid_size - 1)) * span_m
            lon = lon0 + local_x / m_per_deg_lon
            xf, yf = _latlon_to_tile_float(lat, lon, DEM_ZOOM)
            tx, ty = int(math.floor(xf)), int(math.floor(yf))
            tile = _fetch_terrarium_tile(DEM_ZOOM, tx, ty, tile_cache)
            px = np.clip((xf - tx) * 255.0, 0.0, 255.0)
            py = np.clip((yf - ty) * 255.0, 0.0, 255.0)
            x0, y0 = int(math.floor(px)), int(math.floor(py))
            x1, y1 = min(255, x0 + 1), min(255, y0 + 1)
            fx, fy = px - x0, py - y0
            h00, h10 = tile[y0, x0], tile[y0, x1]
            h01, h11 = tile[y1, x0], tile[y1, x1]
            raw_grid[iz, ix] = (
                (1.0 - fx) * (1.0 - fy) * h00
                + fx * (1.0 - fy) * h10
                + (1.0 - fx) * fy * h01
                + fx * fy * h11
            )

    smooth = _bare_earth_filter(raw_grid)
    smooth = smooth - float(np.min(smooth))
    raw_relief = float(np.max(smooth))
    if raw_relief > max_relief_m and raw_relief > 1e-3:
        smooth = smooth * (max_relief_m / raw_relief)
    eff_max = float(np.max(smooth))
    flat_rounded = [round(float(v), 2) for v in smooth.reshape(-1)]
    return flat_rounded, round(eff_max, 2), round(raw_relief, 2)


def attach_dem_to_district(district: dict[str, Any], lat0: float, lon0: float) -> tuple[float, float]:
    grid, eff_max, raw_relief = fetch_dem_elevation_grid(lat0, lon0)
    district["elevationGridSize"] = DEM_GRID_SIZE
    district["elevationSpanMeters"] = DEM_SPAN_METERS
    district["maxElevation"] = eff_max
    district["elevationGrid"] = grid
    return eff_max, raw_relief


def main() -> None:
    parser = argparse.ArgumentParser(description="Fetch real OSM + DEM elevation districts for RL-Swarm.")
    parser.add_argument("--refresh-existing", action="store_true", help="Re-query Overpass even if district JSON exists.")
    parser.add_argument("--refresh-dem", action="store_true", help="Re-fetch Terrarium DEM even if elevationGrid already exists.")
    args = parser.parse_args()

    repo_root = Path(__file__).resolve().parents[2]
    out_dir = repo_root / "unity-project" / "Assets" / "Resources" / "OsmDistricts"
    out_dir.mkdir(parents=True, exist_ok=True)

    valid_ids = {cfg["id"] for cfg in DISTRICTS}
    for old_json in out_dir.glob("*.json"):
        if old_json.stem != "manifest" and old_json.stem not in valid_ids:
            old_json.unlink()

    manifest = []
    for idx, cfg in enumerate(DISTRICTS):
        split = cfg.get("split", "train")
        out_path = out_dir / f"{cfg['id']}.json"
        reused_osm = False
        if out_path.exists() and not args.refresh_existing:
            district = json.loads(out_path.read_text(encoding="utf-8"))
            reused_osm = True
        else:
            print(f"[{idx + 1}/{len(DISTRICTS)}] Fetching OSM + DEM ({split}): {cfg['displayName']} ({cfg['lat']}, {cfg['lon']})...", flush=True)
            raw = query_overpass(cfg["lat"], cfg["lon"])
            district = process_district(cfg, raw)

        district["split"] = split
        has_dem = isinstance(district.get("elevationGrid"), list) and len(district["elevationGrid"]) == DEM_GRID_SIZE * DEM_GRID_SIZE
        if args.refresh_dem or not has_dem:
            eff_max, raw_relief = attach_dem_to_district(district, cfg["lat"], cfg["lon"])
        else:
            eff_max = float(district.get("maxElevation", 0.0))
            raw_relief = eff_max

        out_path.write_text(json.dumps(district, separators=(",", ":")), encoding="utf-8")
        st = district.get("stats", {})
        print(
            f"    [{split:5s}] {out_path.name} ({out_path.stat().st_size // 1024} KB) | "
            f"DEM relief={eff_max:.1f}m (raw {raw_relief:.1f}m) | "
            f"bldgs={st.get('innerBuildings', '?')}+{st.get('outerSkylineBuildings', '?')}out | "
            f"roads={st.get('roads', '?')} | bridges={st.get('elevatedBridges', '?')} | pads={st.get('helipadCandidates', '?')}",
            flush=True,
        )
        manifest.append({
            "id": cfg["id"],
            "displayName": cfg["displayName"],
            "difficulty": cfg["difficulty"],
            "split": split,
        })
        if not reused_osm and idx < len(DISTRICTS) - 1:
            time.sleep(2.5)

    (out_dir / "manifest.json").write_text(json.dumps({"districts": manifest}, indent=2), encoding="utf-8")
    n_train = sum(1 for m in manifest if m["split"] == "train")
    n_eval = sum(1 for m in manifest if m["split"] == "eval")
    print(f"\n[OK] All {len(manifest)} real 550m OSM + DEM districts saved ({n_train} train, {n_eval} hold-out eval) to {out_dir}")


if __name__ == "__main__":
    main()
