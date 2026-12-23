using Silk.NET.Maths;
using System.Diagnostics;
using System.Numerics;
using static PlanetGeneratorCSharp.SimConstants;

namespace PlanetGeneratorCSharp;

public class PlanetMesh
{
    public enum CrustType
    {
        Oceanic,
        Continental
    }
    public float[] Positions { get; private set; } = [];
    public float[] Normals { get; private set; } = [];
    public float[] Colors { get; private set; } = [];
    public float[] Centroids { get; private set; } = [];
    public int[] AdjacentFaces { get; private set; } = [];
    public int NumFaces { get; private set; }
    public int[] FacePlateIndices { get; private set; } = [];
    public CrustType[] FaceCrust { get; private set; } = [];
    public float[] FaceElevation { get; private set; } = [];
    private float[] _baseColors = [];
    private (long, long, long)[] _vertexQuantKeys = [];

    private float[] _uniqueSnowSum = [];
    private float[] _uniqueWetSum = [];
    private float[] _uniqueRiverSum = [];

    private int[] _vertexUniqueId = [];
    private int _uniqueVertexCount;
    private float[] _uniqueCoverSum = [];
    private float[] _uniquePrecipSum = [];
    private int[] _uniqueVertCount = [];
    private Vector3[] _uniqueWindSum = [];

    public void Build(SimConstants constants)
    {
        var sw = Stopwatch.StartNew();

        int tessFactor = (int)Math.Pow(4, constants.TessellationLevel);
        NumFaces = 20 * tessFactor;
        int arraySize = NumFaces * 9;

        Positions = new float[arraySize];
        Normals = new float[arraySize];
        Colors = new float[arraySize];
        Centroids = new float[NumFaces * 3];
        AdjacentFaces = new int[NumFaces * 3];
        FacePlateIndices = new int[NumFaces];
        FaceCrust = new CrustType[NumFaces];
        FaceElevation = new float[NumFaces];

        float pt2 = constants.Radius / MathF.Sqrt(1.0f + SimConstants.GoldenRatio * SimConstants.GoldenRatio);
        float pt1 = SimConstants.GoldenRatio * pt2;

        // 12 Base Icosahedron Vertices
        Vector3 v0 = new(-pt2, pt1, 0);
        Vector3 v1 = new(pt2, pt1, 0);
        Vector3 v2 = new(0, pt2, pt1);
        Vector3 v3 = new(-pt1, 0, pt2);
        Vector3 v4 = new(-pt1, 0, -pt2);
        Vector3 v5 = new(0, pt2, -pt1);
        Vector3 v6 = new(pt1, 0, pt2);
        Vector3 v7 = new(0, -pt2, pt1);
        Vector3 v8 = new(-pt2, -pt1, 0);
        Vector3 v9 = new(0, -pt2, -pt1);
        Vector3 v10 = new(pt1, 0, -pt2);
        Vector3 v11 = new(pt2, -pt1, 0);

        int idx = 0;

        void AddSubdividedFace(Vector3 a, Vector3 b, Vector3 c)
        {
            SubDivide(a, b, c, constants.TessellationLevel, constants.Radius, ref idx);
        }

        // 5 triangles around vertex 0
        AddSubdividedFace(v2, v1, v0);
        AddSubdividedFace(v3, v2, v0);
        AddSubdividedFace(v4, v3, v0);
        AddSubdividedFace(v5, v4, v0);
        AddSubdividedFace(v1, v5, v0);

        // 5 adjacent triangles to triangles around vertex 0
        AddSubdividedFace(v1, v2, v6);
        AddSubdividedFace(v2, v3, v7);
        AddSubdividedFace(v3, v4, v8);
        AddSubdividedFace(v4, v5, v9);
        AddSubdividedFace(v5, v1, v10);

        // 5 triangles around point 11
        AddSubdividedFace(v11, v6, v7);
        AddSubdividedFace(v11, v7, v8);
        AddSubdividedFace(v11, v8, v9);
        AddSubdividedFace(v11, v9, v10);
        AddSubdividedFace(v11, v10, v6);

        // 5 adjacent triangles to triangles around vertex 11
        AddSubdividedFace(v7, v6, v2);
        AddSubdividedFace(v8, v7, v3);
        AddSubdividedFace(v9, v8, v4);
        AddSubdividedFace(v10, v9, v5);
        AddSubdividedFace(v6, v10, v1);

        // Initialize default brush color and calculate centroids
        for (int face = 0; face < NumFaces; face++)
        {
            int cIdx = face * 9;
            for (int v = 0; v < 3; v++)
            {
                Colors[cIdx + v * 3 + 0] = constants.SurfaceBrush.X;
                Colors[cIdx + v * 3 + 1] = constants.SurfaceBrush.Y;
                Colors[cIdx + v * 3 + 2] = constants.SurfaceBrush.Z;
            }

            Vector3 p0 = new(Positions[cIdx], Positions[cIdx + 1], Positions[cIdx + 2]);
            Vector3 p1 = new(Positions[cIdx + 3], Positions[cIdx + 4], Positions[cIdx + 5]);
            Vector3 p2 = new(Positions[cIdx + 6], Positions[cIdx + 7], Positions[cIdx + 8]);

            Vector3 centroid = (p0 + p1 + p2) / 3.0f;
            Centroids[face * 3 + 0] = centroid.X;
            Centroids[face * 3 + 1] = centroid.Y;
            Centroids[face * 3 + 2] = centroid.Z;
        }

        CalculateAdjacency();

        sw.Stop();
        Console.WriteLine($"Planet built: {NumFaces:N0} faces in {sw.ElapsedMilliseconds} ms");
    }

    private void SubDivide(Vector3 v1, Vector3 v2, Vector3 v3, int depth, float radius, ref int idx)
    {
        if (depth == 0)
        {
            Vector3 normal = Vector3.Normalize(Vector3.Cross(v2 - v1, v3 - v1));

            WriteVertex(v1, normal, ref idx);
            WriteVertex(v2, normal, ref idx);
            WriteVertex(v3, normal, ref idx);
            return;
        }

        Vector3 v12 = Vector3.Normalize(v1 + v2) * radius;
        Vector3 v23 = Vector3.Normalize(v2 + v3) * radius;
        Vector3 v31 = Vector3.Normalize(v3 + v1) * radius;

        SubDivide(v1, v12, v31, depth - 1, radius, ref idx);
        SubDivide(v2, v23, v12, depth - 1, radius, ref idx);
        SubDivide(v3, v31, v23, depth - 1, radius, ref idx);
        SubDivide(v12, v23, v31, depth - 1, radius, ref idx);
    }

    private void WriteVertex(Vector3 v, Vector3 n, ref int idx)
    {
        Positions[idx] = v.X;
        Normals[idx] = n.X;
        idx++;

        Positions[idx] = v.Y;
        Normals[idx] = n.Y;
        idx++;

        Positions[idx] = v.Z;
        Normals[idx] = n.Z;
        idx++;
    }

    // Spatial hash edge matching (O(N) replacement for the O(N^2) nested JS loop so high tessellations run instantly)
    private void CalculateAdjacency()
    {
        Array.Fill(AdjacentFaces, -1);
        var edgeMap = new Dictionary<(long, long, long, long, long, long), (int face, int edgeSlot)>(NumFaces * 2);

        static (long, long, long) Quantize(float x, float y, float z) =>
            ((long)Math.Round(x * 10000.0), (long)Math.Round(y * 10000.0), (long)Math.Round(z * 10000.0));

        for (int face = 0; face < NumFaces; face++)
        {
            int baseIdx = face * 9;
            var p0 = Quantize(Positions[baseIdx + 0], Positions[baseIdx + 1], Positions[baseIdx + 2]);
            var p1 = Quantize(Positions[baseIdx + 3], Positions[baseIdx + 4], Positions[baseIdx + 5]);
            var p2 = Quantize(Positions[baseIdx + 6], Positions[baseIdx + 7], Positions[baseIdx + 8]);

            ((long, long, long) a, (long, long, long) b, int slot)[] edges =
            [
                (p0, p1, 0),
                (p1, p2, 1),
                (p2, p0, 2)
            ];

            foreach (var (a, b, slot) in edges)
            {
                var reverseKey = (b.Item1, b.Item2, b.Item3, a.Item1, a.Item2, a.Item3);
                if (edgeMap.TryGetValue(reverseKey, out var neighbor))
                {
                    AdjacentFaces[face * 3 + slot] = neighbor.face;
                    AdjacentFaces[neighbor.face * 3 + neighbor.edgeSlot] = face;
                    edgeMap.Remove(reverseKey);
                }
                else
                {
                    var forwardKey = (a.Item1, a.Item2, a.Item3, b.Item1, b.Item2, b.Item3);
                    edgeMap[forwardKey] = (face, slot);
                }
            }
        }
    }

    public void ColorFace(int faceIndex, Vector3 rgb)
    {
        int cIdx = faceIndex * 9;
        for (int v = 0; v < 3; v++)
        {
            Colors[cIdx + v * 3 + 0] = rgb.X;
            Colors[cIdx + v * 3 + 1] = rgb.Y;
            Colors[cIdx + v * 3 + 2] = rgb.Z;
        }
    }

    /// <summary>
    /// Computes smooth per-vertex elevations by averaging shared vertices across adjacent triangles,
    /// plus high-frequency 3D detail noise so coastlines and mountain ridges look crisp instead of blurry.
    /// </summary>
    public Dictionary<(long, long, long), float> ComputeSmoothedVertexElevations(int seed = 12345)
    {
        static (long, long, long) Quantize(float x, float y, float z) =>
            ((long)Math.Round(x * 10000.0), (long)Math.Round(y * 10000.0), (long)Math.Round(z * 10000.0));

        var accum = new Dictionary<(long, long, long), (float sum, int count, Vector3 pos)>(NumFaces / 2);

        for (int face = 0; face < NumFaces; face++)
        {
            float elev = FaceElevation[face];
            int baseIdx = face * 9;

            for (int v = 0; v < 3; v++)
            {
                int idx = baseIdx + v * 3;
                Vector3 p = new(Positions[idx], Positions[idx + 1], Positions[idx + 2]);
                var key = Quantize(p.X, p.Y, p.Z);

                if (accum.TryGetValue(key, out var entry))
                    accum[key] = (entry.sum + elev, entry.count + 1, entry.pos);
                else
                    accum[key] = (elev, 1, p);
            }
        }

        var result = new Dictionary<(long, long, long), float>(accum.Count);
        foreach (var kvp in accum)
        {
            float avg = kvp.Value.sum / kvp.Value.count;
            Vector3 dir = Vector3.Normalize(kvp.Value.pos);

            // Combine medium ridge detail with high-frequency crag detail to eliminate airbrushed shading
            float medDetail = TectonicPlateGenerator.SampleMicroDetail(dir * 14.0f, seed + 555);
            float fineDetail = TectonicPlateGenerator.SampleMicroDetail(dir * 34.0f, seed + 888);
            float detail = medDetail * 0.65f + fineDetail * 0.35f;

            float amp = avg >= 0f ? (0.025f + avg * 0.16f) : 0.02f;
            result[kvp.Key] = Math.Clamp(avg + detail * amp, -1.0f, 1.0f);
        }
        return result;
    }

    public void ApplyColors(
        List<TectonicPlate> plates,
        PlanetViewMode viewMode,
        PlanetClimateBaseline? climate = null,
        Dictionary<(long, long, long), float>? smoothVertexElev = null)
    {
        static (long, long, long) Quantize(float x, float y, float z) =>
            ((long)Math.Round(x * 10000.0), (long)Math.Round(y * 10000.0), (long)Math.Round(z * 10000.0));

        static float SmoothStep(float t)
        {
            t = Math.Clamp(t, 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        if (viewMode == PlanetViewMode.Geology)
        {
            smoothVertexElev ??= ComputeSmoothedVertexElevations();
        }

        // Geology palette
        Vector3 deepOcean = new(0.03f, 0.11f, 0.30f);
        Vector3 midOcean = new(0.08f, 0.26f, 0.54f);
        Vector3 shallowShelf = new(0.16f, 0.48f, 0.68f);
        Vector3 beachTan = new(0.74f, 0.68f, 0.50f);
        Vector3 lowlandGreen = new(0.20f, 0.44f, 0.19f);
        Vector3 highlandBrown = new(0.45f, 0.35f, 0.22f);
        Vector3 mountainGrey = new(0.55f, 0.55f, 0.58f);

        // Smooth per-vertex color averaging for Biomes, Precipitation, Temperature, and Plates
        if (viewMode != PlanetViewMode.Geology)
        {
            var vertColorAccum = new Dictionary<(long, long, long), (Vector3 sum, int count)>(NumFaces / 2);

            for (int face = 0; face < NumFaces; face++)
            {
                int plateIdx = FacePlateIndices[face];
                if (plateIdx < 0 || plateIdx >= plates.Count) continue;

                Vector3 faceColor = viewMode switch
                {
                    PlanetViewMode.Plates => Vector3.Clamp(
                        plates[plateIdx].Color * (FaceElevation[face] >= 0f ? 1.05f : 0.78f),
                        Vector3.Zero,
                        Vector3.One),

                    PlanetViewMode.Biomes when climate != null => GetBiomeColor(climate.BaseBiomes[face]),

                    PlanetViewMode.Precipitation when climate != null => FaceElevation[face] < 0f
                        ? new Vector3(0.06f, 0.14f, 0.28f)
                        : Vector3.Lerp(
                            new Vector3(0.86f, 0.76f, 0.48f),
                            new Vector3(0.10f, 0.42f, 0.85f),
                            Math.Clamp(climate.AnnualPrecipitation[face] / 1.1f, 0f, 1f)),

                    PlanetViewMode.Temperature when climate != null => GetTemperatureColor(climate.MeanAnnualTempC[face]),

                    _ => new Vector3(0.5f, 0.5f, 0.5f)
                };

                // Keep Plates mode crisp per-triangle so plate borders stay razor-sharp
                if (viewMode == PlanetViewMode.Plates)
                {
                    ColorFace(face, faceColor);
                    continue;
                }

                int baseIdx = face * 9;
                for (int v = 0; v < 3; v++)
                {
                    int idx = baseIdx + v * 3;
                    var key = Quantize(Positions[idx], Positions[idx + 1], Positions[idx + 2]);
                    if (vertColorAccum.TryGetValue(key, out var entry))
                        vertColorAccum[key] = (entry.sum + faceColor, entry.count + 1);
                    else
                        vertColorAccum[key] = (faceColor, 1);
                }
            }

            if (viewMode != PlanetViewMode.Plates)
            {
                for (int face = 0; face < NumFaces; face++)
                {
                    int baseIdx = face * 9;
                    for (int v = 0; v < 3; v++)
                    {
                        int idx = baseIdx + v * 3;
                        var key = Quantize(Positions[idx], Positions[idx + 1], Positions[idx + 2]);
                        if (vertColorAccum.TryGetValue(key, out var entry))
                        {
                            Vector3 avg = entry.sum / entry.count;
                            Colors[idx + 0] = avg.X;
                            Colors[idx + 1] = avg.Y;
                            Colors[idx + 2] = avg.Z;
                        }
                    }
                }
            }
            return;
        }

        for (int face = 0; face < NumFaces; face++)
        {
            int plateIdx = FacePlateIndices[face];
            if (plateIdx < 0 || plateIdx >= plates.Count) continue;

            int baseIdx = face * 9;
            // Smooth per-vertex coloring for Geology mode
            for (int v = 0; v < 3; v++)
            {
                int idx = baseIdx + v * 3;
                var key = Quantize(Positions[idx], Positions[idx + 1], Positions[idx + 2]);
                float elev = smoothVertexElev!.TryGetValue(key, out float vElev) ? vElev : FaceElevation[face];

                Vector3 color;
                if (elev < -0.085f)
                {
                    float t = SmoothStep((elev + 0.85f) / 0.765f);
                    color = Vector3.Lerp(deepOcean, midOcean, t);
                }
                else if (elev < 0.0f)
                {
                    float t = SmoothStep((elev + 0.085f) / 0.085f);
                    color = Vector3.Lerp(midOcean, shallowShelf, t);
                }
                else if (elev < 0.012f)
                {
                    float t = SmoothStep(elev / 0.012f);
                    color = Vector3.Lerp(beachTan, lowlandGreen, t);
                }
                else if (elev < 0.14f)
                {
                    float t = SmoothStep((elev - 0.012f) / 0.128f);
                    color = Vector3.Lerp(lowlandGreen, highlandBrown, t);
                }
                else
                {
                    float t = SmoothStep((elev - 0.14f) / 0.22f);
                    color = Vector3.Lerp(highlandBrown, mountainGrey, t);
                }

                Colors[idx + 0] = color.X;
                Colors[idx + 1] = color.Y;
                Colors[idx + 2] = color.Z;
            }
        }
    }

    private static Vector3 GetBiomeColor(BiomeType biome) => biome switch
    {
        BiomeType.DeepOcean => new(0.03f, 0.11f, 0.30f),
        BiomeType.CoastalShelf => new(0.14f, 0.44f, 0.65f),
        BiomeType.PolarIceCap => new(0.92f, 0.95f, 0.98f),
        BiomeType.AlpineRockAndIce => new(0.72f, 0.74f, 0.78f),
        BiomeType.Tundra => new(0.52f, 0.56f, 0.48f),
        BiomeType.BorealTaiga => new(0.16f, 0.34f, 0.22f),
        BiomeType.TemperateRainforest => new(0.10f, 0.42f, 0.20f),
        BiomeType.TemperateForest => new(0.22f, 0.52f, 0.22f),
        BiomeType.TemperateGrassland => new(0.56f, 0.68f, 0.30f),
        BiomeType.ColdDesert => new(0.68f, 0.62f, 0.48f),
        BiomeType.HotDesert => new(0.88f, 0.78f, 0.48f),
        BiomeType.TropicalSavanna => new(0.72f, 0.74f, 0.28f),
        BiomeType.TropicalRainforest => new(0.06f, 0.36f, 0.12f),
        BiomeType.River => new(0.18f, 0.56f, 0.88f),
        BiomeType.Lake => new(0.14f, 0.48f, 0.82f),
        _ => new(0.5f, 0.5f, 0.5f)
    };

    private static Vector3 GetTemperatureColor(float tempC)
    {
        // -20°C (deep blue) -> 0°C (cyan) -> 15°C (green) -> 30°C (red/orange)
        float t = Math.Clamp((tempC + 20f) / 50f, 0f, 1f);
        if (t < 0.4f)
            return Vector3.Lerp(new(0.10f, 0.25f, 0.85f), new(0.20f, 0.80f, 0.85f), t / 0.4f);
        if (t < 0.7f)
            return Vector3.Lerp(new(0.20f, 0.80f, 0.85f), new(0.95f, 0.85f, 0.20f), (t - 0.4f) / 0.3f);
        return Vector3.Lerp(new(0.95f, 0.85f, 0.20f), new(0.90f, 0.18f, 0.12f), (t - 0.7f) / 0.3f);
    }

    public void ApplyVertexDisplacement(
        SimConstants constants,
        Dictionary<(long, long, long), float>? smoothVertexElev = null)
    {
        if (!constants.EnableVertexDisplacement) return;

        static (long, long, long) Quantize(float x, float y, float z) =>
            ((long)Math.Round(x * 10000.0), (long)Math.Round(y * 10000.0), (long)Math.Round(z * 10000.0));

        smoothVertexElev ??= ComputeSmoothedVertexElevations(constants.RandomSeed);

        float radius = constants.Radius;
        float scale = constants.ElevationDisplacementScale;

        // 1. Displace vertex positions and accumulate smooth vertex normals across shared vertices
        var normalAccum = new Dictionary<(long, long, long), Vector3>(NumFaces / 2);
        var origKeys = new (long, long, long)[NumFaces * 3];

        for (int face = 0; face < NumFaces; face++)
        {
            int baseIdx = face * 9;
            Vector3[] displaced = new Vector3[3];

            for (int v = 0; v < 3; v++)
            {
                int idx = baseIdx + v * 3;
                Vector3 pos = new(Positions[idx], Positions[idx + 1], Positions[idx + 2]);
                var key = Quantize(pos.X, pos.Y, pos.Z);
                origKeys[face * 3 + v] = key;

                float vElev = smoothVertexElev.TryGetValue(key, out float e) ? e : FaceElevation[face];
                Vector3 radialDir = Vector3.Normalize(pos);
                displaced[v] = radialDir * (radius + vElev * scale);

                Positions[idx + 0] = displaced[v].X;
                Positions[idx + 1] = displaced[v].Y;
                Positions[idx + 2] = displaced[v].Z;
            }

            Vector3 faceNormal = Vector3.Normalize(Vector3.Cross(displaced[1] - displaced[0], displaced[2] - displaced[0]));
            for (int v = 0; v < 3; v++)
            {
                var key = origKeys[face * 3 + v];
                if (normalAccum.TryGetValue(key, out var nSum))
                    normalAccum[key] = nSum + faceNormal;
                else
                    normalAccum[key] = faceNormal;
            }
        }

        // 2. Write normalized smooth vertex normals so mountain ridges catch crisp directional sunlight
        for (int face = 0; face < NumFaces; face++)
        {
            int baseIdx = face * 9;
            for (int v = 0; v < 3; v++)
            {
                int idx = baseIdx + v * 3;
                Vector3 smoothN = Vector3.Normalize(normalAccum[origKeys[face * 3 + v]]);
                Normals[idx + 0] = smoothN.X;
                Normals[idx + 1] = smoothN.Y;
                Normals[idx + 2] = smoothN.Z;
            }
        }
    }

    /// <summary>
    /// Call right after ApplyColors() whenever the base view mode or planet rebuilds.
    /// </summary>
    /// <summary>
    /// Call right after ApplyColors() whenever the base view mode or planet rebuilds.
    /// Precomputes unique shared-vertex IDs so dynamic weather overlays run with zero allocations.
    /// </summary>
    public void CacheBaseColorsAndKeys()
    {
        _baseColors = (float[])Colors.Clone();
        _vertexQuantKeys = new (long, long, long)[NumFaces * 3];

        static (long, long, long) Quantize(float x, float y, float z) =>
            ((long)Math.Round(x * 10000.0), (long)Math.Round(y * 10000.0), (long)Math.Round(z * 10000.0));

        var keyToUnique = new Dictionary<(long, long, long), int>(NumFaces / 2);
        _vertexUniqueId = new int[NumFaces * 3];

        for (int face = 0; face < NumFaces; face++)
        {
            int baseIdx = face * 9;
            for (int v = 0; v < 3; v++)
            {
                int idx = baseIdx + v * 3;
                Vector3 dir = Vector3.Normalize(new Vector3(Positions[idx], Positions[idx + 1], Positions[idx + 2]));
                var key = Quantize(dir.X, dir.Y, dir.Z);
                _vertexQuantKeys[face * 3 + v] = key;

                if (!keyToUnique.TryGetValue(key, out int uId))
                {
                    uId = keyToUnique.Count;
                    keyToUnique[key] = uId;
                }
                _vertexUniqueId[face * 3 + v] = uId;
            }
        }

        _uniqueVertexCount = keyToUnique.Count;
        _uniqueCoverSum = new float[_uniqueVertexCount];
        _uniquePrecipSum = new float[_uniqueVertexCount];
        _uniqueWindSum = new Vector3[_uniqueVertexCount];
        _uniqueVertCount = new int[_uniqueVertexCount];
        _uniqueSnowSum = new float[_uniqueVertexCount];
        _uniqueWetSum = new float[_uniqueVertexCount];
        _uniqueRiverSum = new float[_uniqueVertexCount];
    }

    /// <summary>
    /// Blends dynamic snowpack accumulation, wet soil darkening, and river/water swell
    /// over the cached base terrain/biome colors.
    /// </summary>
    public void ApplyDynamicWeatherOverlay(
        WeatherSimulationEngine weather,
        PlanetClimateBaseline climate,
        SimConstants constants)
    {
        if (_baseColors.Length != Colors.Length || _uniqueVertexCount == 0) return;

        Array.Copy(_baseColors, Colors, Colors.Length);
        if (!constants.RenderDynamicSnowAndWater) return;

        Array.Clear(_uniqueSnowSum, 0, _uniqueVertexCount);
        Array.Clear(_uniqueWetSum, 0, _uniqueVertexCount);
        Array.Clear(_uniqueRiverSum, 0, _uniqueVertexCount);

        // 1. Accumulate snow, wetness, and river runoff per unique vertex
        for (int face = 0; face < NumFaces; face++)
        {
            if (weather.FaceLodTier[face] == WeatherLodTier.Lod2Dormant) continue;
            if (FaceElevation[face] < 0f) continue;

            float snow = weather.SnowpackDepth[face];
            float wetness = weather.SurfaceWetness[face];
            float dynamicRunoff = climate.RiverFlux[face] * (0.65f + wetness * 0.95f);
            float riverIntensity = climate.IsLake[face]
                ? 1.0f
                : Math.Clamp((dynamicRunoff - constants.RiverFlowThreshold) / (constants.RiverFlowThreshold * 1.2f), 0f, 1f);

            int keyBase = face * 3;
            for (int v = 0; v < 3; v++)
            {
                int uId = _vertexUniqueId[keyBase + v];
                _uniqueSnowSum[uId] += snow;
                _uniqueWetSum[uId] += wetness;
                _uniqueRiverSum[uId] += riverIntensity;
            }
        }

        Vector3 snowColor = new(0.95f, 0.97f, 1.0f);
        Vector3 riverWaterColor = new(0.14f, 0.50f, 0.86f);

        // 2. Apply smoothed per-vertex weather overlays so there are zero hard-edged snow/river triangles
        for (int vIdx = 0; vIdx < _vertexUniqueId.Length; vIdx++)
        {
            int uId = _vertexUniqueId[vIdx];
            float invCount = 1.0f / _uniqueVertCount[uId];

            float avgSnow = _uniqueSnowSum[uId] * invCount;
            float avgWet = _uniqueWetSum[uId] * invCount;
            float avgRiver = _uniqueRiverSum[uId] * invCount;

            if (float.IsNaN(avgSnow) || float.IsNaN(avgWet) || float.IsNaN(avgRiver)) continue;
            if (avgSnow <= 0.005f && avgWet <= 0.005f && avgRiver <= 0.005f) continue;

            int cIdx = vIdx * 3;
            Vector3 c = new(Colors[cIdx], Colors[cIdx + 1], Colors[cIdx + 2]);

            // Darken wet soil
            c *= (1.0f - avgWet * 0.16f);

            // Smooth river/lake blend
            if (avgRiver > 0.05f && avgSnow < 0.25f)
            {
                c = Vector3.Lerp(c, riverWaterColor, Math.Clamp(avgRiver * 0.85f, 0f, 0.88f));
            }

            // Smooth snowpack blend
            if (avgSnow > 0.01f)
            {
                float snowBlend = Math.Clamp(avgSnow / 0.35f, 0f, 0.96f);
                c = Vector3.Lerp(c, snowColor, snowBlend);
            }

            Colors[cIdx + 0] = c.X;
            Colors[cIdx + 1] = c.Y;
            Colors[cIdx + 2] = c.Z;
        }
    }

    /// <summary>
    /// Builds a concentric sphere shell for the cloud layer using the planet's radial directions.
    /// </summary>
    public (float[] cloudPositions, float[] cloudNormals) BuildCloudShell(SimConstants constants)
    {
        float cloudRadius = constants.Radius +
            (constants.EnableVertexDisplacement ? constants.ElevationDisplacementScale : 0f) +
            constants.CloudAltitudeOffset;

        float[] cloudPos = new float[Positions.Length];
        float[] cloudNorm = new float[Normals.Length];

        for (int i = 0; i < Positions.Length; i += 3)
        {
            Vector3 dir = Vector3.Normalize(new Vector3(Positions[i], Positions[i + 1], Positions[i + 2]));
            cloudNorm[i + 0] = dir.X;
            cloudNorm[i + 1] = dir.Y;
            cloudNorm[i + 2] = dir.Z;

            cloudPos[i + 0] = dir.X * cloudRadius;
            cloudPos[i + 1] = dir.Y * cloudRadius;
            cloudPos[i + 2] = dir.Z * cloudRadius;
        }

        return (cloudPos, cloudNorm);
    }

    /// <summary>
    /// Writes smoothed per-vertex [CloudCover, PrecipitationRate] into cloudWeatherData (NumFaces * 6 floats)
    /// and smoothed per-vertex [WindX, WindY, WindZ] into cloudWindData (NumFaces * 9 floats).
    /// </summary>
    public void UpdateCloudWeatherBuffer(
        WeatherSimulationEngine weather,
        float[] cloudWeatherData,
        float[] cloudWindData)
    {
        if (_uniqueVertexCount == 0) return;

        Array.Clear(_uniqueCoverSum, 0, _uniqueVertexCount);
        Array.Clear(_uniquePrecipSum, 0, _uniqueVertexCount);
        Array.Clear(_uniqueWindSum, 0, _uniqueVertexCount);
        Array.Clear(_uniqueVertCount, 0, _uniqueVertexCount);

        for (int face = 0; face < NumFaces; face++)
        {
            float cover = weather.CloudCover[face];
            float precip = weather.PrecipitationRate[face];
            Vector3 wind = weather.CurrentWind[face];
            int keyBase = face * 3;

            for (int v = 0; v < 3; v++)
            {
                int uId = _vertexUniqueId[keyBase + v];
                _uniqueCoverSum[uId] += cover;
                _uniquePrecipSum[uId] += precip;
                _uniqueWindSum[uId] += wind;
                _uniqueVertCount[uId]++;
            }
        }

        for (int vIdx = 0; vIdx < _vertexUniqueId.Length; vIdx++)
        {
            int uId = _vertexUniqueId[vIdx];
            float invCount = 1.0f / _uniqueVertCount[uId];

            cloudWeatherData[vIdx * 2 + 0] = _uniqueCoverSum[uId] * invCount;
            cloudWeatherData[vIdx * 2 + 1] = _uniquePrecipSum[uId] * invCount;

            Vector3 avgWind = _uniqueWindSum[uId] * invCount;
            cloudWindData[vIdx * 3 + 0] = avgWind.X;
            cloudWindData[vIdx * 3 + 1] = avgWind.Y;
            cloudWindData[vIdx * 3 + 2] = avgWind.Z;
        }
    }

}
