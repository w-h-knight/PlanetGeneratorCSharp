using System.Diagnostics;
using System.Numerics;
using System.Runtime.Intrinsics.X86;
using static PlanetGeneratorCSharp.PlanetMesh;

namespace PlanetGeneratorCSharp;

public enum BiomeType : byte
{
    DeepOcean,
    CoastalShelf,
    PolarIceCap,
    AlpineRockAndIce,
    Tundra,
    BorealTaiga,
    TemperateRainforest,
    TemperateForest,
    TemperateGrassland,
    ColdDesert,
    HotDesert,
    TropicalSavanna,
    TropicalRainforest,
    River,
    Lake
}


/// <summary>
/// Immutable, baked planetary climate and hydrology snapshot generated once after tectonics.
/// Feeds the runtime LOD weather engine with seasonal curves, wind vectors, and drainage.
/// </summary>
public class PlanetClimateBaseline
{
    public int NumFaces { get; private set; }

    // --- Topographic & Hydrologic Constants ---
    public float[] LatitudeRadians { get; private set; } = [];
    public float[] Slope { get; private set; } = [];
    public Vector3[] SlopeAspect { get; private set; } = []; // Downhill tangent vector
    public float[] DistanceToOcean { get; private set; } = []; // Graph hops from nearest ocean face
    public float[] RiverFlux { get; private set; } = []; // Accumulated upstream runoff
    public bool[] IsLake { get; private set; } = [];

    // --- Seasonal Climatology Curves ---
    public float[] MeanAnnualTempC { get; private set; } = [];
    public float[] SeasonalTempAmplitudeC { get; private set; } = []; // Half of peak-to-peak swing
    public Vector3[] SummerWind { get; private set; } = []; // Tangent vector on sphere
    public Vector3[] WinterWind { get; private set; } = []; // Tangent vector on sphere
    public float[] AnnualPrecipitation { get; private set; } = []; // Normalized [0..1+]
    public float[] SeasonalMoistureBias { get; private set; } = []; // +Summer wet (monsoon), -Winter wet

    public BiomeType[] BaseBiomes { get; private set; } = [];

    /// <summary>
    /// Fast helper for the runtime LOD engine to evaluate baseline temperature at any time of year [0..1].
    /// (0.0 = Northern Winter Solstice, 0.5 = Northern Summer Solstice)
    /// </summary>
    public float EvaluateSeasonalTempC(int faceIdx, float yearFraction)
    {
        float phase = MathF.Cos((yearFraction - 0.5f) * 2f * MathF.PI); // +1 in Northern Summer, -1 in Winter
        float hemiSign = LatitudeRadians[faceIdx] >= 0f ? 1f : -1f;
        return MeanAnnualTempC[faceIdx] + SeasonalTempAmplitudeC[faceIdx] * phase * hemiSign;
    }

    public void Build(PlanetMesh mesh, SimConstants constants)
    {
        var sw = Stopwatch.StartNew();

        NumFaces = mesh.NumFaces;
        LatitudeRadians = new float[NumFaces];
        Slope = new float[NumFaces];
        SlopeAspect = new Vector3[NumFaces];
        DistanceToOcean = new float[NumFaces];
        RiverFlux = new float[NumFaces];
        IsLake = new bool[NumFaces];

        MeanAnnualTempC = new float[NumFaces];
        SeasonalTempAmplitudeC = new float[NumFaces];
        SummerWind = new Vector3[NumFaces];
        WinterWind = new Vector3[NumFaces];
        AnnualPrecipitation = new float[NumFaces];
        SeasonalMoistureBias = new float[NumFaces];
        BaseBiomes = new BiomeType[NumFaces];

        Vector3[] unitDirs = new Vector3[NumFaces];
        for (int i = 0; i < NumFaces; i++)
        {
            Vector3 c = new(mesh.Centroids[i * 3 + 0], mesh.Centroids[i * 3 + 1], mesh.Centroids[i * 3 + 2]);
            unitDirs[i] = Vector3.Normalize(c);
            LatitudeRadians[i] = MathF.Asin(Math.Clamp(unitDirs[i].Y, -1f, 1f));
        }

        ComputeTopographyAndCoastDistance(mesh, unitDirs);
        ComputeTemperatureCurves(mesh, constants);
        ComputePrevailingWinds(mesh, unitDirs, constants);
        ComputeMoistureAndRainShadows(mesh, unitDirs, constants);
        ComputeHydrologyAndRivers(mesh, constants);
        ClassifyBaseBiomes(mesh, constants);

        sw.Stop();
        Console.WriteLine($"Climate & hydrology baseline baked in {sw.ElapsedMilliseconds} ms");
    }

    private void ComputeTopographyAndCoastDistance(PlanetMesh mesh, Vector3[] unitDirs)
    {
        Array.Fill(DistanceToOcean, float.PositiveInfinity);
        var queue = new Queue<int>();

        for (int i = 0; i < NumFaces; i++)
        {
            bool isOcean = mesh.FaceElevation[i] < 0f;
            if (isOcean)
            {
                DistanceToOcean[i] = 0f;
                queue.Enqueue(i);
            }

            // Compute downhill gradient vector and slope magnitude across adjacent faces
            Vector3 grad = Vector3.Zero;
            float myElev = mesh.FaceElevation[i];

            for (int e = 0; e < 3; e++)
            {
                int adj = mesh.AdjacentFaces[i * 3 + e];
                if (adj < 0) continue;

                float dElev = myElev - mesh.FaceElevation[adj]; // Positive if neighbor is lower
                Vector3 toAdj = unitDirs[adj] - unitDirs[i];
                // Project onto local tangent plane
                toAdj -= Vector3.Dot(toAdj, unitDirs[i]) * unitDirs[i];
                if (toAdj.LengthSquared() > 1e-8f)
                {
                    grad += Vector3.Normalize(toAdj) * dElev;
                }
            }

            Slope[i] = grad.Length();
            SlopeAspect[i] = Slope[i] > 1e-6f ? Vector3.Normalize(grad) : Vector3.Zero;
        }

        // BFS from coastlines to compute maritime vs. continental interior distance
        while (queue.Count > 0)
        {
            int curr = queue.Dequeue();
            float nextDist = DistanceToOcean[curr] + 1f;

            for (int e = 0; e < 3; e++)
            {
                int adj = mesh.AdjacentFaces[curr * 3 + e];
                if (adj >= 0 && nextDist < DistanceToOcean[adj])
                {
                    DistanceToOcean[adj] = nextDist;
                    queue.Enqueue(adj);
                }
            }
        }
    }

    private void ComputeTemperatureCurves(PlanetMesh mesh, SimConstants constants)
    {
        float tiltScale = constants.AxialTiltDegrees / 23.5f;

        for (int i = 0; i < NumFaces; i++)
        {
            float absLat = MathF.Abs(LatitudeRadians[i]);
            float latFactor = MathF.Cos(absLat); // 1.0 at equator -> 0.0 at poles
            // Smooth pole-to-equator curve (slightly steeper cooling near high latitudes)
            float insolation = MathF.Pow(latFactor, 0.85f);

            float seaLevelTemp = float.Lerp(constants.PoleSeaLevelTempC, constants.EquatorSeaLevelTempC, insolation);
            float elevAboveSea = MathF.Max(0f, mesh.FaceElevation[i]);
            float lapseDrop = elevAboveSea * constants.ElevationLapseRateC;

            MeanAnnualTempC[i] = seaLevelTemp - lapseDrop;

            // Seasonal amplitude grows with latitude & axial tilt, damped near oceans
            float maritimeFactor = MathF.Exp(-DistanceToOcean[i] * 0.15f); // 1 at ocean -> 0 deep inland
            float oceanDamping = 1.0f - (constants.OceanThermalModeration * maritimeFactor);
            float latSeasonality = MathF.Sin(absLat) * constants.BaseSeasonalSwingC * tiltScale;

            SeasonalTempAmplitudeC[i] = latSeasonality * oceanDamping;
        }
    }

    private void ComputePrevailingWinds(PlanetMesh mesh, Vector3[] unitDirs, SimConstants constants)
    {
        float tiltRad = constants.AxialTiltDegrees * (MathF.PI / 180f);

        // Solve emergent winds for Northern Summer (+tilt) and Northern Winter (-tilt)
        SummerWind = SolveEmergentSeasonalWind(mesh, unitDirs, +tiltRad, constants);
        WinterWind = SolveEmergentSeasonalWind(mesh, unitDirs, -tiltRad, constants);
    }

    private Vector3[] SolveEmergentSeasonalWind(
        PlanetMesh mesh,
        Vector3[] unitDirs,
        float solarDeclinationRad,
        SimConstants constants)
    {
        float[] pressure = new float[NumFaces];
        Vector3[] wind = new Vector3[NumFaces];
        Vector3[] nextWind = new Vector3[NumFaces];

        // 1. Compute seasonal thermal surface pressure field (in hPa)
        for (int i = 0; i < NumFaces; i++)
        {
            float lat = LatitudeRadians[i];
            float absLat = MathF.Abs(lat);

            // Effective angle from the seasonal solar zenith latitude
            float solarAngle = MathF.Abs(lat - solarDeclinationRad);
            float solarHeat = MathF.Pow(MathF.Cos(Math.Clamp(solarAngle, 0f, MathF.PI * 0.5f)), 0.85f);

            float seaLevelSeasonalTemp = float.Lerp(constants.PoleSeaLevelTempC, constants.EquatorSeaLevelTempC, solarHeat);
            bool isOcean = mesh.FaceElevation[i] < 0f;

            // Land heats up and cools down much faster than oceans (drives seasonal monsoons!)
            float continentalThermalBoost = !isOcean
                ? (seaLevelSeasonalTemp - MeanAnnualTempC[i]) * (1.0f - MathF.Exp(-DistanceToOcean[i] * 0.2f)) * 0.65f
                : 0f;

            float surfaceTemp = seaLevelSeasonalTemp + continentalThermalBoost - MathF.Max(0f, mesh.FaceElevation[i]) * constants.ElevationLapseRateC;

            // Warm air rises -> Low Pressure; Cold air sinks -> High Pressure
            float thermalPressure = 1013.0f - (surfaceTemp - 10.0f) * 0.45f;

            // Subtropical subsidence belt (~28° from thermal equator) where Hadley cell air descends
            float subtropicalDist = (solarAngle - 0.48f) / 0.22f;
            float subtropicalHigh = 8.5f * MathF.Exp(-subtropicalDist * subtropicalDist);

            pressure[i] = thermalPressure + subtropicalHigh;
        }

        // Smooth pressure slightly so discrete triangle steps form clean synoptic pressure gradients
        float[] smoothPressure = new float[NumFaces];
        for (int pass = 0; pass < 3; pass++)
        {
            for (int i = 0; i < NumFaces; i++)
            {
                float sum = pressure[i] * 2f;
                float weight = 2f;
                for (int e = 0; e < 3; e++)
                {
                    int adj = mesh.AdjacentFaces[i * 3 + e];
                    if (adj >= 0)
                    {
                        sum += pressure[adj];
                        weight += 1f;
                    }
                }
                smoothPressure[i] = sum / weight;
            }
            (pressure, smoothPressure) = (smoothPressure, pressure);
        }

        // 2. Integrate Pressure Gradient Force + Exact Coriolis Rotation + Terrain Friction
        const int relaxationSteps = 36;
        const float dt = 0.20f;

        for (int step = 0; step < relaxationSteps; step++)
        {
            for (int i = 0; i < NumFaces; i++)
            {
                Vector3 up = unitDirs[i];
                float myP = pressure[i];

                // True spatial pressure gradient (∇P = ΔP / Δx) across adjacent faces
                Vector3 gradP = Vector3.Zero;
                for (int e = 0; e < 3; e++)
                {
                    int adj = mesh.AdjacentFaces[i * 3 + e];
                    if (adj < 0) continue;

                    Vector3 diff = unitDirs[adj] - up;
                    float dist = diff.Length();
                    if (dist > 1e-5f)
                    {
                        float dP = (pressure[adj] - myP) / dist;
                        Vector3 tangentDir = diff - Vector3.Dot(diff, up) * up;
                        if (tangentDir.LengthSquared() > 1e-8f)
                        {
                            gradP += Vector3.Normalize(tangentDir) * dP;
                        }
                    }
                }

                // Pressure Gradient Force (-∇P)
                Vector3 accelPressure = -gradP * 0.008f;

                // Exact energy-conserving Coriolis rotation around local surface normal (zero artificial energy gain)
                float coriolisF = 1.65f * MathF.Sin(LatitudeRadians[i]);
                Quaternion coriolisRot = Quaternion.CreateFromAxisAngle(up, -coriolisF * dt);
                Vector3 vRotated = Vector3.Transform(wind[i], coriolisRot);

                // Implicit-style linear drag: v / (1 + drag * dt) is unconditionally stable
                float elev = MathF.Max(0f, mesh.FaceElevation[i]);
                float drag = mesh.FaceElevation[i] < 0f
                    ? 0.25f
                    : 0.45f + elev * 0.65f + Slope[i] * 2.0f;

                Vector3 vNext = (vRotated + accelPressure * dt) / (1.0f + drag * dt);

                // Project onto tangent plane and deflect around steep mountain walls
                vNext -= Vector3.Dot(vNext, up) * up;
                if (elev > 0.18f && Slope[i] > 0.001f)
                {
                    Vector3 uphill = -SlopeAspect[i];
                    float headOn = Vector3.Dot(vNext, uphill);
                    if (headOn > 0f)
                    {
                        vNext -= uphill * (headOn * Math.Clamp(elev * 1.1f, 0f, 0.70f));
                    }
                }

                nextWind[i] = vNext;
            }

            (wind, nextWind) = (nextWind, wind);
        }

        // Sanitize any non-finite vectors and normalize wind speeds around PrevailingWindStrength
        float avgSpeed = 0f;
        int validCount = 0;
        for (int i = 0; i < NumFaces; i++)
        {
            float len = wind[i].Length();
            if (float.IsFinite(len))
            {
                avgSpeed += len;
                validCount++;
            }
            else
            {
                wind[i] = Vector3.Zero;
            }
        }
        avgSpeed = (validCount > 0 && float.IsFinite(avgSpeed))
            ? MathF.Max(1e-4f, avgSpeed / validCount)
            : 1.0f;

        float normFactor = constants.PrevailingWindStrength / avgSpeed;
        for (int i = 0; i < NumFaces; i++)
        {
            wind[i] *= normFactor;
        }

        return wind;
    }

    private Vector3 EvaluateCirculationCellWind(
        float effectiveLat,
        Vector3 east,
        Vector3 north,
        PlanetMesh mesh,
        int faceIdx,
        SimConstants constants)
    {
        // Three-cell atmospheric circulation (Hadley 0..30°, Ferrel 30..60°, Polar 60..90°)
        float absDeg = MathF.Abs(effectiveLat) * (180f / MathF.PI);
        float hemiSign = effectiveLat >= 0f ? 1f : -1f;

        float zonalEast;       // +East, -West
        float meridionalNorth; // +North, -South

        if (absDeg < 30f)
        {
            // Trade winds: blow westward and toward the thermal equator
            float t = absDeg / 30f;
            zonalEast = -MathF.Sin(t * MathF.PI * 0.85f + 0.25f);
            meridionalNorth = -hemiSign * MathF.Sin(t * MathF.PI) * 0.55f;
        }
        else if (absDeg < 60f)
        {
            // Mid-latitude westerlies: blow eastward and poleward
            float t = (absDeg - 30f) / 30f;
            zonalEast = MathF.Sin(t * MathF.PI) * 1.15f;
            meridionalNorth = hemiSign * MathF.Sin(t * MathF.PI) * 0.45f;
        }
        else
        {
            // Polar easterlies: blow westward and equatorward
            float t = Math.Clamp((absDeg - 60f) / 30f, 0f, 1f);
            zonalEast = -MathF.Sin(t * MathF.PI * 0.8f) * 0.75f;
            meridionalNorth = -hemiSign * MathF.Sin(t * MathF.PI) * 0.40f;
        }

        Vector3 wind = (east * zonalEast + north * meridionalNorth) * constants.PrevailingWindStrength;

        // Topographic deflection: high mountain slopes steer wind around ridges
        float elev = MathF.Max(0f, mesh.FaceElevation[faceIdx]);
        if (elev > 0.15f && Slope[faceIdx] > 0.001f)
        {
            Vector3 uphill = -SlopeAspect[faceIdx];
            float headOn = Vector3.Dot(wind, uphill);
            if (headOn > 0f)
            {
                float blockFactor = Math.Clamp(elev * 1.2f, 0f, 0.75f);
                wind -= uphill * (headOn * blockFactor);
            }
        }

        return wind;
    }

    private void ComputeMoistureAndRainShadows(PlanetMesh mesh, Vector3[] unitDirs, SimConstants constants)
    {
        float[] summerRain = SimulateSeasonalMoisture(mesh, unitDirs, SummerWind, constants);
        float[] winterRain = SimulateSeasonalMoisture(mesh, unitDirs, WinterWind, constants);

        for (int i = 0; i < NumFaces; i++)
        {
            AnnualPrecipitation[i] = (summerRain[i] + winterRain[i]) * 0.5f;
            float total = summerRain[i] + winterRain[i];
            SeasonalMoistureBias[i] = total > 1e-4f ? (summerRain[i] - winterRain[i]) / total : 0f;
        }
    }

    private float[] SimulateSeasonalMoisture(
        PlanetMesh mesh,
        Vector3[] unitDirs,
        Vector3[] windField,
        SimConstants constants)
    {
        float[] moisture = new float[NumFaces];
        float[] nextMoisture = new float[NumFaces];
        float[] precip = new float[NumFaces];

        // Initialize air column moisture from ocean temperature (warm oceans evaporate more)
        for (int i = 0; i < NumFaces; i++)
        {
            if (mesh.FaceElevation[i] < 0f)
            {
                float warmth = Math.Clamp((MeanAnnualTempC[i] + 10f) / 40f, 0.15f, 1.0f);
                moisture[i] = 0.45f + 0.55f * warmth;
            }
            else
            {
                moisture[i] = 0.15f;
            }
        }

        int steps = Math.Max(4, constants.MoistureAdvectionSteps);

        for (int step = 0; step < steps; step++)
        {
            for (int i = 0; i < NumFaces; i++)
            {
                Vector3 w = windField[i];
                float wMag = w.Length();

                // Gather advected moisture from upwind neighbor(s)
                float incoming = moisture[i];
                if (wMag > 1e-4f)
                {
                    Vector3 upwindDir = Vector3.Normalize(-w);
                    int bestUpwind = -1;
                    float bestDot = 0.15f;

                    for (int e = 0; e < 3; e++)
                    {
                        int adj = mesh.AdjacentFaces[i * 3 + e];
                        if (adj < 0) continue;

                        Vector3 toAdj = Vector3.Normalize(unitDirs[adj] - unitDirs[i]);
                        float d = Vector3.Dot(toAdj, upwindDir);
                        if (d > bestDot)
                        {
                            bestDot = d;
                            bestUpwind = adj;
                        }
                    }

                    if (bestUpwind >= 0)
                    {
                        float blend = Math.Clamp(wMag * 0.45f * bestDot, 0f, 0.65f);
                        incoming = float.Lerp(moisture[i], moisture[bestUpwind], blend);
                    }
                }

                float elev = mesh.FaceElevation[i];
                if (elev < 0f)
                {
                    // Ocean recharge via evaporation
                    float warmth = Math.Clamp((MeanAnnualTempC[i] + 10f) / 40f, 0.15f, 1.0f);
                    float maxCap = 0.50f + 0.50f * warmth;
                    incoming = MathF.Min(maxCap, incoming + constants.EvaporationRate * warmth);
                    precip[i] += incoming * 0.03f;
                }
                else
                {
                    // Orographic lift: wind blowing uphill forces condensation -> heavy rain + dries out air
                    float uphillWind = Vector3.Dot(w, -SlopeAspect[i]) * Slope[i];
                    float orographicFactor = uphillWind > 0f
                        ? uphillWind * constants.OrographicLiftStrength * 18f
                        : uphillWind * constants.RainShadowStrength * 10f; // Negative on leeward descent

                    float baseCondensation = 0.045f + elev * 0.08f;
                    float rainOut = Math.Clamp(incoming * (baseCondensation + orographicFactor), 0f, incoming * 0.65f);

                    precip[i] += rainOut;
                    incoming -= rainOut;
                }

                nextMoisture[i] = Math.Clamp(incoming, 0.01f, 1.2f);
            }

            (moisture, nextMoisture) = (nextMoisture, moisture);
        }

        // Normalize precipitation across the globe so 0.5 = moderate rainfall, 1.0+ = rainforest
        float avgLandPrecip = 0f;
        int landCount = 0;
        for (int i = 0; i < NumFaces; i++)
        {
            if (mesh.FaceElevation[i] >= 0f)
            {
                avgLandPrecip += precip[i];
                landCount++;
            }
        }

        float normScale = (landCount > 0 && avgLandPrecip > 1e-5f)
            ? 0.48f / (avgLandPrecip / landCount)
            : 1.0f;

        for (int i = 0; i < NumFaces; i++)
        {
            precip[i] = Math.Clamp(precip[i] * normScale, 0f, 1.5f);
        }

        return precip;
    }

    private void ComputeHydrologyAndRivers(PlanetMesh mesh, SimConstants constants)
    {
        // Sort land faces highest-to-lowest so water flows downhill in a single topological pass
        var landIndices = new List<int>(NumFaces / 2);
        for (int i = 0; i < NumFaces; i++)
        {
            if (mesh.FaceElevation[i] >= 0f)
            {
                landIndices.Add(i);
                // Initial runoff proportional to precipitation minus evaporation
                float evapLoss = Math.Clamp((MeanAnnualTempC[i] + 5f) / 45f, 0.05f, 0.55f);
                RiverFlux[i] = MathF.Max(0.05f, AnnualPrecipitation[i] * (1.15f - evapLoss));
            }
        }

        landIndices.Sort((a, b) => mesh.FaceElevation[b].CompareTo(mesh.FaceElevation[a]));

        foreach (int face in landIndices)
        {
            float myElev = mesh.FaceElevation[face];
            int lowestAdj = -1;
            float lowestElev = myElev;

            for (int e = 0; e < 3; e++)
            {
                int adj = mesh.AdjacentFaces[face * 3 + e];
                if (adj < 0) continue;

                if (mesh.FaceElevation[adj] < lowestElev)
                {
                    lowestElev = mesh.FaceElevation[adj];
                    lowestAdj = adj;
                }
            }

            if (lowestAdj >= 0)
            {
                // Route accumulated runoff downhill
                RiverFlux[lowestAdj] += RiverFlux[face];
            }
            else if (RiverFlux[face] > constants.RiverFlowThreshold * 0.6f)
            {
                // Endorheic basin / local depression collects into an inland lake
                IsLake[face] = true;
            }
        }
    }

    private void ClassifyBaseBiomes(PlanetMesh mesh, SimConstants constants)
    {
        for (int i = 0; i < NumFaces; i++)
        {
            float elev = mesh.FaceElevation[i];
            float temp = MeanAnnualTempC[i];
            float rain = AnnualPrecipitation[i];

            if (elev < -0.085f)
            {
                BaseBiomes[i] = temp < -10f ? BiomeType.PolarIceCap : BiomeType.DeepOcean;
                continue;
            }
            if (elev < 0f)
            {
                BaseBiomes[i] = temp < -8f ? BiomeType.PolarIceCap : BiomeType.CoastalShelf;
                continue;
            }

            if (IsLake[i])
            {
                BaseBiomes[i] = BiomeType.Lake;
                continue;
            }
            if (RiverFlux[i] >= constants.RiverFlowThreshold && temp > -6f)
            {
                BaseBiomes[i] = BiomeType.River;
                continue;
            }

            // Emergent Whittaker-style biome classification from Temperature + Precipitation + Elevation
            if (temp < -8f)
            {
                BaseBiomes[i] = elev > 0.35f ? BiomeType.AlpineRockAndIce : BiomeType.PolarIceCap;
            }
            else if (elev > 0.42f && temp < 4f)
            {
                BaseBiomes[i] = BiomeType.AlpineRockAndIce;
            }
            else if (temp < 0f)
            {
                BaseBiomes[i] = BiomeType.Tundra;
            }
            else if (temp < 8f)
            {
                BaseBiomes[i] = rain < 0.22f ? BiomeType.ColdDesert : BiomeType.BorealTaiga;
            }
            else if (temp < 20f)
            {
                if (rain < 0.20f)
                    BaseBiomes[i] = BiomeType.ColdDesert;
                else if (rain < 0.42f)
                    BaseBiomes[i] = BiomeType.TemperateGrassland;
                else if (rain < 0.85f)
                    BaseBiomes[i] = BiomeType.TemperateForest;
                else
                    BaseBiomes[i] = BiomeType.TemperateRainforest;
            }
            else
            {
                if (rain < 0.24f)
                    BaseBiomes[i] = BiomeType.HotDesert;
                else if (rain < 0.58f)
                    BaseBiomes[i] = BiomeType.TropicalSavanna;
                else
                    BaseBiomes[i] = BiomeType.TropicalRainforest;
            }
        }
    }
}