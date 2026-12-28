"""Integrity & train/eval hold-out isolation tests for the 20 real OSM + DEM urban districts."""
from __future__ import annotations

import json
import math
from pathlib import Path

import pytest

REPO_ROOT = Path(__file__).resolve().parents[2]
OSM_DIR = REPO_ROOT / "unity-project" / "Assets" / "Resources" / "OsmDistricts"
MANIFEST_PATH = OSM_DIR / "manifest.json"


def _haversine_km(lat1: float, lon1: float, lat2: float, lon2: float) -> float:
    r = 6371.0
    p1, p2 = math.radians(lat1), math.radians(lat2)
    dp = math.radians(lat2 - lat1)
    dl = math.radians(lon2 - lon1)
    a = math.sin(dp / 2) ** 2 + math.cos(p1) * math.cos(p2) * math.sin(dl / 2) ** 2
    return 2.0 * r * math.asin(math.sqrt(a))


def test_manifest_split_and_zero_leakage() -> None:
    manifest = json.loads(MANIFEST_PATH.read_text(encoding="utf-8"))
    entries = manifest["districts"]
    ids = [e["id"] for e in entries]
    assert len(ids) == len(set(ids)), "Duplicate district IDs in manifest.json"

    train_entries = [e for e in entries if e.get("split", "train") == "train"]
    eval_entries = [e for e in entries if e.get("split") == "eval"]
    assert len(train_entries) == 16, f"Expected 16 train districts, got {len(train_entries)}"
    assert len(eval_entries) == 4, f"Expected 4 zero-shot hold-out eval districts, got {len(eval_entries)}"

    # Verify hold-out cities are geographically disjoint (> 50 km from every training city)
    train_coords = []
    for e in train_entries:
        d = json.loads((OSM_DIR / f"{e['id']}.json").read_text(encoding="utf-8"))
        train_coords.append((e["id"], d["lat"], d["lon"]))

    for e in eval_entries:
        d = json.loads((OSM_DIR / f"{e['id']}.json").read_text(encoding="utf-8"))
        for tid, tlat, tlon in train_coords:
            dist_km = _haversine_km(d["lat"], d["lon"], tlat, tlon)
            assert dist_km > 50.0, f"Eval city {e['id']} is too close ({dist_km:.1f} km) to train city {tid}"


def _load_manifest_entries() -> list[dict]:
    return json.loads(MANIFEST_PATH.read_text(encoding="utf-8"))["districts"]


@pytest.mark.parametrize("entry", _load_manifest_entries(), ids=lambda e: e["id"])
def test_district_geometry_and_dem_validity(entry: dict) -> None:
    path = OSM_DIR / f"{entry['id']}.json"
    assert path.exists(), f"Missing district JSON: {path}"
    data = json.loads(path.read_text(encoding="utf-8"))

    assert data["id"] == entry["id"]
    assert data.get("split", "train") == entry.get("split", "train")
    assert len(data["buildings"]) >= 100, f"{entry['id']} has unexpectedly few buildings"
    assert len(data["helipadCandidates"]) >= 1, f"{entry['id']} has no verified helipad plaza"

    # Bare-earth DEM grid invariants (65x65 = 4225 samples, finite, shifted to >= 0, capped <= 26m)
    grid_n = data["elevationGridSize"]
    grid = data["elevationGrid"]
    assert grid_n == 65
    assert len(grid) == grid_n * grid_n
    assert all(math.isfinite(v) for v in grid)
    assert min(grid) >= -0.01
    assert max(grid) <= 26.05
    assert abs(max(grid) - data["maxElevation"]) <= 0.05

    # Every building polygon has >= 3 finite vertices within outer skyline bounds
    for b in data["buildings"][:200]:
        pts = b["points"]
        assert len(pts) >= 3
        assert 2.0 <= b["height"] <= 260.0
        for p in pts:
            assert math.isfinite(p["x"]) and math.isfinite(p["z"])
            assert abs(p["x"]) <= 375.0 and abs(p["z"]) <= 375.0
