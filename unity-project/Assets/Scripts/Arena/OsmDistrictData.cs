using System;
using System.Collections.Generic;
using UnityEngine;

namespace RLSwarm.Arena
{
    [Serializable]
    public struct OsmPoint2D
    {
        public float x;
        public float z;

        public Vector2 ToVector2() => new Vector2(x, z);
        public Vector3 ToVector3(float y = 0f) => new Vector3(x, y, z);
    }

    [Serializable]
    public class OsmBuildingData
    {
        public List<OsmPoint2D> points = new List<OsmPoint2D>();
        public List<OsmPolygonAreaData> holes = new List<OsmPolygonAreaData>();
        public float height = 21f;
        public int style;
        public bool isOuterSkyline;
    }

    [Serializable]
    public class OsmRoadData
    {
        public List<OsmPoint2D> points = new List<OsmPoint2D>();
        public float width = 8f;
        public float elevation;
        public bool isBridge;
        public bool isMajor;
        public bool isRoundabout;
    }

    [Serializable]
    public class OsmRailData
    {
        public List<OsmPoint2D> points = new List<OsmPoint2D>();
        public float width = 4.2f;
        public float elevation;
        public bool isBridge;
    }

    [Serializable]
    public class OsmPolygonAreaData
    {
        public List<OsmPoint2D> points = new List<OsmPoint2D>();
    }

    [Serializable]
    public class OsmCrossingData
    {
        public float x;
        public float z;
        public float yawDeg;
    }

    [Serializable]
    public class OsmDistrictJson
    {
        public string id;
        public string displayName;
        public float lat;
        public float lon;
        public int difficulty = 2;
        public string split = "train";
        public float arenaSize = 550f;
        public List<OsmBuildingData> buildings = new List<OsmBuildingData>();
        public List<OsmRoadData> roads = new List<OsmRoadData>();
        public List<OsmRailData> railways = new List<OsmRailData>();
        public List<OsmCrossingData> levelCrossings = new List<OsmCrossingData>();
        public List<OsmPolygonAreaData> parks = new List<OsmPolygonAreaData>();
        public List<OsmPolygonAreaData> waters = new List<OsmPolygonAreaData>();
        public List<OsmPoint2D> trees = new List<OsmPoint2D>();
        public List<OsmPoint2D> helipadCandidates = new List<OsmPoint2D>();
        public int elevationGridSize;
        public float elevationSpanMeters = 760f;
        public float maxElevation;
        public List<float> elevationGrid = new List<float>();
    }

    [Serializable]
    public class OsmManifestEntry
    {
        public string id;
        public string displayName;
        public int difficulty;
        public string split = "train";
    }

    [Serializable]
    public class OsmManifestJson
    {
        public List<OsmManifestEntry> districts = new List<OsmManifestEntry>();
    }

    [Serializable]
    public struct OsmHolePolygonData
    {
        public Vector2[] polygon;
    }

    [Serializable]
    public struct OsmFootprintColliderData
    {
        public Vector2[] polygon;
        public OsmHolePolygonData[] holes;
        public float minX;
        public float maxX;
        public float minZ;
        public float maxZ;
        public float baseY;
        public float height;
    }

    [Serializable]
    public struct OsmViaductSpanData
    {
        public Vector2 a;
        public Vector2 b;
        public float halfWidth;
        public float elevation;
    }

    [Serializable]
    public struct OsmObstacleCylinderData
    {
        public float x;
        public float z;
        public float radius;
        public float baseY;
        public float topY;
    }

    [Serializable]
    public struct OsmCableSpanData
    {
        public Vector3 a;
        public Vector3 b;
        public float sag;
    }

    [Serializable]
    public class OsmTrafficLaneData
    {
        public Vector3[] points;
        public float totalLength;
        public float speedLimit;
        public float laneWidth;
        public bool isMajor;
    }
}
