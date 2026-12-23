using System.Diagnostics;
using System.Numerics;
using System.Runtime.Intrinsics.X86;

namespace PlanetGeneratorCSharp;

public enum WeatherLodTier : byte
{
    Lod0Active = 0,
    Lod1Regional = 1,
    Lod2Dormant = 2
}

/// <summary>
/// Dynamic runtime weather engine driven by emergent Pressure Gradient Force,
/// Coriolis deflection, thermal heating, and latent heat release from condensation.
/// </summary>
public class WeatherSimulationEngine
{
    public int NumFaces { get; private set; }

    // --- Simulation Clock ---
    public double TotalSimulatedHours { get; private set; }
    public float TimeOfDayHours => (float)(TotalSimulatedHours % 24.0);
    public float DayOfYear => (float)((TotalSimulatedHours / 24.0) % 365.0);
    public float YearFraction => DayOfYear / 365.0f;
    public Vector3 CurrentSunDirection { get; private set; } = Vector3.UnitX;

    // --- Focus & LOD Classification ---
    public Vector3 FocusDirection { get; private set; } = Vector3.UnitZ;
    public WeatherLodTier[] FaceLodTier { get; private set; } = [];
    private WeatherLodTier[] _prevLodTier = [];

    // --- Dynamic Per-Face Weather State ---
    public float[] TemperatureC { get; private set; } = [];
    public float[] AirPressureHpa { get; private set; } = []; // Emergent synoptic pressure (~980..1040 hPa)
    public float[] AirMoisture { get; private set; } = [];
    public float[] CloudCover { get; private set; } = [];
    public float[] PrecipitationRate { get; private set; } = [];
    public bool[] IsSnowing { get; private set; } = [];
    public float[] SnowpackDepth { get; private set; } = [];
    public float[] SurfaceWetness { get; private set; } = [];
    public Vector3[] CurrentWind { get; private set; } = [];

    // --- Telemetry for UI & Tuning ---
    public int Lod0Count { get; private set; }
    public int Lod1Count { get; private set; }
    public int Lod2Count { get; private set; }
    public int ActiveRainFaces { get; private set; }
    public int ActiveSnowFaces { get; private set; }
    public float MinPressureHpa { get; private set; } = 1013f;
    public float MaxPressureHpa { get; private set; } = 1013f;
    public double LastTickMs { get; private set; }

    private Vector3[] _unitDirs = [];
    private Vector3[] _edgeDirs = [];
    private float[] _nextPressure = [];
    private float[] _nextMoisture = [];
    private float[] _nextClouds = [];
    private Vector3[] _nextWind = [];
    private int _tickCounter;

    public void Initialize(PlanetMesh mesh, PlanetClimateBaseline climate, SimConstants constants, double startHour = 12.0)
    {
        NumFaces = mesh.NumFaces;
        TotalSimulatedHours = startHour;
        _tickCounter = 0;

        FaceLodTier = new WeatherLodTier[NumFaces];
        _prevLodTier = new WeatherLodTier[NumFaces];

        TemperatureC = new float[NumFaces];
        AirPressureHpa = new float[NumFaces];
        AirMoisture = new float[NumFaces];
        CloudCover = new float[NumFaces];
        PrecipitationRate = new float[NumFaces];
        IsSnowing = new bool[NumFaces];
        SnowpackDepth = new float[NumFaces];
        SurfaceWetness = new float[NumFaces];
        CurrentWind = new Vector3[NumFaces];

        _unitDirs = new Vector3[NumFaces];
        _edgeDirs = new Vector3[NumFaces * 3];
        _nextPressure = new float[NumFaces];
        _nextMoisture = new float[NumFaces];
        _nextClouds = new float[NumFaces];
        _nextWind = new Vector3[NumFaces];

        for (int i = 0; i < NumFaces; i++)
        {
            Vector3 c = new(mesh.Centroids[i * 3 + 0], mesh.Centroids[i * 3 + 1], mesh.Centroids[i * 3 + 2]);
            _unitDirs[i] = Vector3.Normalize(c);
            FaceLodTier[i] = WeatherLodTier.Lod2Dormant;
            _prevLodTier[i] = WeatherLodTier.Lod2Dormant;
        }

        for (int i = 0; i < NumFaces; i++)
        {
            for (int e = 0; e < 3; e++)
            {
                int adj = mesh.AdjacentFaces[i * 3 + e];
                if (adj >= 0)
                {
                    Vector3 diff = _unitDirs[adj] - _unitDirs[i];
                    _edgeDirs[i * 3 + e] = diff.LengthSquared() > 1e-10f
                        ? Vector3.Normalize(diff)
                        : Vector3.Zero;
                }
            }
        }

        UpdateSunDirection(constants);

        for (int i = 0; i < NumFaces; i++)
        {
            ResetFaceToBaseline(i, mesh, climate, constants);
        }

        UpdateLodRings(FocusDirection, mesh, climate, constants);
    }

    public void UpdateLodRings(
        Vector3 focusDir,
        PlanetMesh mesh,
        PlanetClimateBaseline climate,
        SimConstants constants)
    {
        if (focusDir.LengthSquared() > 1e-6f)
            FocusDirection = Vector3.Normalize(focusDir);

        Array.Copy(FaceLodTier, _prevLodTier, NumFaces);

        if (constants.GlobalOrbitalWeatherMode)
        {
            Array.Fill(FaceLodTier, WeatherLodTier.Lod0Active);
            Lod0Count = NumFaces;
            Lod1Count = 0;
            Lod2Count = 0;

            for (int i = 0; i < NumFaces; i++)
            {
                if (_prevLodTier[i] == WeatherLodTier.Lod2Dormant)
                    ResetFaceToBaseline(i, mesh, climate, constants);
            }
            return;
        }

        float cosLod0 = MathF.Cos(constants.Lod0RadiusDegrees * (MathF.PI / 180f));
        float cosLod1 = MathF.Cos(constants.Lod1RadiusDegrees * (MathF.PI / 180f));

        int c0 = 0, c1 = 0, c2 = 0;

        for (int i = 0; i < NumFaces; i++)
        {
            float dot = Vector3.Dot(_unitDirs[i], FocusDirection);

            WeatherLodTier newTier;
            if (dot >= cosLod0)
            {
                newTier = WeatherLodTier.Lod0Active;
                c0++;
            }
            else if (dot >= cosLod1)
            {
                newTier = WeatherLodTier.Lod1Regional;
                c1++;
            }
            else
            {
                newTier = WeatherLodTier.Lod2Dormant;
                c2++;
            }

            FaceLodTier[i] = newTier;

            if (_prevLodTier[i] == WeatherLodTier.Lod2Dormant && newTier != WeatherLodTier.Lod2Dormant)
            {
                ResetFaceToBaseline(i, mesh, climate, constants);
            }
        }

        Lod0Count = c0;
        Lod1Count = c1;
        Lod2Count = c2;
    }

    public void Step(
        float deltaTimeSeconds,
        PlanetMesh mesh,
        PlanetClimateBaseline climate,
        SimConstants constants)
    {
        if (!constants.RunWeatherSimulation || NumFaces == 0) return;

        var sw = Stopwatch.StartNew();

        float dtHours = Math.Clamp(deltaTimeSeconds * constants.WeatherTimeScale, 0f, 6.0f);
        if (dtHours <= 1e-5f) return;

        TotalSimulatedHours += dtHours;
        _tickCounter++;

        UpdateSunDirection(constants);

        float yearFrac = YearFraction;
        float summerBlend = 0.5f + 0.5f * MathF.Cos((yearFrac - 0.5f) * 2f * MathF.PI);

        Array.Copy(AirPressureHpa, _nextPressure, NumFaces);
        Array.Copy(AirMoisture, _nextMoisture, NumFaces);
        Array.Copy(CloudCover, _nextClouds, NumFaces);
        Array.Copy(CurrentWind, _nextWind, NumFaces);

        int lod1Slice = _tickCounter % 4;
        int rainFaces = 0;
        int snowFaces = 0;

        // Pass 1: Emergent Wind Momentum (Pressure Gradient + Coriolis Force + Terrain Drag)
        Parallel.For(0, NumFaces, i =>
        {
            WeatherLodTier tier = FaceLodTier[i];
            if (tier == WeatherLodTier.Lod2Dormant) return;

            float effectiveDt = dtHours;
            if (tier == WeatherLodTier.Lod1Regional)
            {
                if ((i & 3) != lod1Slice) return;
                effectiveDt = dtHours * 4.0f;
            }

            Vector3 up = _unitDirs[i];
            float myP = AirPressureHpa[i];

            // Compute local pressure gradient (∇P) across adjacent faces
            Vector3 gradP = Vector3.Zero;
            for (int e = 0; e < 3; e++)
            {
                int adj = mesh.AdjacentFaces[i * 3 + e];
                if (adj < 0 || FaceLodTier[adj] == WeatherLodTier.Lod2Dormant) continue;

                float dP = AirPressureHpa[adj] - myP;
                gradP += _edgeDirs[i * 3 + e] * dP;
            }

            // Pressure Gradient Force (-∇P) accelerates air from High -> Low pressure
            Vector3 accelPressure = -gradP * 0.42f;

            // Coriolis deflection: f = 2 * Omega * sin(lat) -> twists inflow into CCW (North) / CW (South) cyclones
            Vector3 v = CurrentWind[i];
            float coriolisF = 1.85f * MathF.Sin(climate.LatitudeRadians[i]);
            Vector3 accelCoriolis = -Vector3.Cross(up, v) * coriolisF;

            // Gentle nudging toward seasonal planetary circulation + surface friction (smooth oceans vs rough mountains)
            Vector3 seasonalRef = Vector3.Lerp(climate.WinterWind[i], climate.SummerWind[i], summerBlend);
            bool isOcean = mesh.FaceElevation[i] < 0f;
            float elev = MathF.Max(0f, mesh.FaceElevation[i]);

            float drag = isOcean
                ? 0.09f // Low drag over oceans allows strong cyclonic rotation to spin up
                : 0.24f + elev * 0.45f + climate.Slope[i] * 1.4f;

            float subStep = Math.Clamp(effectiveDt * 0.35f, 0f, 0.45f);
            Vector3 vNext = v + (accelPressure + accelCoriolis + (seasonalRef - v) * 0.08f - v * drag) * subStep;

            // Keep tangent to sphere and deflect around steep mountain barriers
            vNext -= Vector3.Dot(vNext, up) * up;
            if (!isOcean && elev > 0.18f && climate.Slope[i] > 0.001f)
            {
                Vector3 uphill = -climate.SlopeAspect[i];
                float headOn = Vector3.Dot(vNext, uphill);
                if (headOn > 0f)
                {
                    vNext -= uphill * (headOn * Math.Clamp(elev * 1.1f, 0f, 0.70f));
                }
            }
            // Cap max storm wind speed for numerical stability
            float maxWind = 3.2f * MathF.Max(0.2f, constants.PrevailingWindStrength);
            float speed = vNext.Length();
            if (speed > maxWind)
                vNext = (vNext / speed) * maxWind;
            _nextWind[i] = vNext;
        });
        Array.Copy(_nextWind, CurrentWind, NumFaces);
        // Pass 2: Advection, Temperature, Cloud Condensation, Latent Heat & Pressure Tendency
        Parallel.For(0, NumFaces, i =>
        {
            WeatherLodTier tier = FaceLodTier[i];
            if (tier == WeatherLodTier.Lod2Dormant) return;
            float effectiveDt = dtHours;
            if (tier == WeatherLodTier.Lod1Regional)
            {
                if ((i & 3) != lod1Slice) return;
                effectiveDt = dtHours * 4.0f;
            }
            Vector3 wind = CurrentWind[i];
            float wMag = wind.Length();
            // 1. Multi-neighbor upwind advection of Moisture, Clouds, and Mass Divergence
            float incomingMoisture = AirMoisture[i];
            float incomingClouds = CloudCover[i];
            float netConvergence = 0f; // Positive = air piling in (raises pressure), Negative = air diverging (lowers pressure)
            if (wMag > 1e-4f)
            {
                Vector3 upwindDir = -wind / wMag;
                float totalWeight = 0f;
                float weightedMoist = 0f;
                float weightedCloud = 0f;
                for (int e = 0; e < 3; e++)
                {
                    int adj = mesh.AdjacentFaces[i * 3 + e];
                    if (adj < 0 || FaceLodTier[adj] == WeatherLodTier.Lod2Dormant) continue;
                    Vector3 edgeDir = _edgeDirs[i * 3 + e];
                    // Mass flux across edge: neighbor wind blowing toward me minus my wind blowing toward neighbor
                    netConvergence += Vector3.Dot(CurrentWind[adj] - wind, -edgeDir);
                    float align = Vector3.Dot(edgeDir, upwindDir);
                    if (align > 0.05f)
                    {
                        float w = align * align;
                        weightedMoist += AirMoisture[adj] * w;
                        weightedCloud += CloudCover[adj] * w;
                        totalWeight += w;
                    }
                }
                if (totalWeight > 1e-4f)
                {
                    float transport = Math.Clamp(wMag * 0.40f * effectiveDt, 0f, 0.85f);
                    incomingMoisture = float.Lerp(AirMoisture[i], weightedMoist / totalWeight, transport);
                    incomingClouds = float.Lerp(CloudCover[i], weightedCloud / totalWeight, transport * 0.90f);
                }
            }
            // 2. Seasonal + Diurnal Temperature
            float seasonalTemp = climate.EvaluateSeasonalTempC(i, yearFrac);
            float sunDot = Vector3.Dot(_unitDirs[i], CurrentSunDirection);
            bool isOcean = mesh.FaceElevation[i] < 0f;
            float clearSkyFactor = 1.0f - (incomingClouds * 0.65f);
            float surfaceDamping = isOcean ? 0.22f : 1.0f;
            float diurnalOffset = sunDot * (constants.DiurnalTempSwingC * 0.5f) * clearSkyFactor * surfaceDamping;
            float tempC = seasonalTemp + diurnalOffset;
            TemperatureC[i] = tempC;
            // 3. Evaporation vs. Orographic Cloud Condensation & Precipitation
            if (isOcean)
            {
                float warmth = Math.Clamp((tempC + 10f) / 40f, 0.10f, 1.0f);
                // Wind speed enhances ocean evaporation (warm, windy seas fuel tropical cyclones)
                float windEvapBoost = 0.70f + 0.30f * MathF.Min(2.0f, wMag);
                float maxCap = 0.42f + 0.52f * warmth;
                incomingMoisture = MathF.Min(maxCap, incomingMoisture + constants.EvaporationRate * 0.26f * warmth * windEvapBoost * effectiveDt);
            }
            else
            {
                float groundEvap = (SurfaceWetness[i] * 0.05f) * Math.Clamp((tempC + 5f) / 35f, 0f, 1f) * effectiveDt;
                incomingMoisture += groundEvap;
                SurfaceWetness[i] = MathF.Max(0f, SurfaceWetness[i] - groundEvap * 1.4f);
            }
            float tempCapacity = Math.Clamp(0.58f + (tempC + 15f) / 75f, 0.32f, 1.15f);
            float uphillLift = !isOcean
            ? MathF.Max(0f, Vector3.Dot(wind, -climate.SlopeAspect[i]) * climate.Slope[i] * constants.OrographicLiftStrength * 16f)
            : 0f;
            float leewardDry = !isOcean
            ? MathF.Min(0f, Vector3.Dot(wind, -climate.SlopeAspect[i]) * climate.Slope[i] * constants.RainShadowStrength * 10f)
            : 0f;
            // Low pressure systems also draw air upward (cyclonic lift), enhancing cloud formation
            float cyclonicLift = MathF.Max(0f, (1013.0f - AirPressureHpa[i]) * 0.018f);
            float relativeHumidity = (incomingMoisture / tempCapacity) + uphillLift + leewardDry + cyclonicLift;
            float condTarget = Math.Clamp(
            (relativeHumidity - constants.CloudCondensationThreshold) / (1.02f - constants.CloudCondensationThreshold),
            0f,
            1f);
            float condRate = condTarget > incomingClouds ? 0.30f : 0.14f;
            float updatedClouds = float.Lerp(incomingClouds, condTarget, Math.Clamp(condRate * effectiveDt, 0f, 1f));
            float latentCondensation = MathF.Max(0f, updatedClouds - incomingClouds);
            // 4. Active Rain / Snow & Snowpack Accumulation
            if (updatedClouds > constants.PrecipitationThreshold)
            {
                float precipIntensity = Math.Clamp(
                (updatedClouds - constants.PrecipitationThreshold) / (1.0f - constants.PrecipitationThreshold),
                0f,
                1f);
                PrecipitationRate[i] = precipIntensity;
                float moistureUsed = precipIntensity * 0.18f * effectiveDt;
                incomingMoisture = MathF.Max(0.05f, incomingMoisture - moistureUsed);
                updatedClouds = MathF.Max(0f, updatedClouds - precipIntensity * 0.10f * effectiveDt);
                if (tempC <= 0.0f)
                {
                    IsSnowing[i] = true;
                    Interlocked.Increment(ref snowFaces);
                    if (!isOcean)
                        SnowpackDepth[i] = MathF.Min(2.0f, SnowpackDepth[i] + precipIntensity * constants.SnowAccumulationRate * effectiveDt);
                }
                else
                {
                    IsSnowing[i] = false;
                    Interlocked.Increment(ref rainFaces);
                    if (!isOcean)
                        SurfaceWetness[i] = MathF.Min(1.0f, SurfaceWetness[i] + precipIntensity * 0.14f * effectiveDt);
                }
            }
            else
            {
                PrecipitationRate[i] = 0f;
                IsSnowing[i] = false;
            }
            // 5. Snowpack Melting Above Freezing
            if (!isOcean && SnowpackDepth[i] > 0f && tempC > 0.5f)
            {
                float melt = MathF.Min(SnowpackDepth[i], (tempC * 0.05f) * constants.SnowMeltRate * effectiveDt);
                SnowpackDepth[i] -= melt;
                SurfaceWetness[i] = MathF.Min(1.0f, SurfaceWetness[i] + melt * 0.8f);
            }
            // 6. Emergent Surface Pressure Tendency (Thermal Heating + Latent Heat Drop + Mass Convergence)
            float equilibriumP = 1013.0f - (tempC - 12.0f) * 0.35f;
            float latentHeatDrop = latentCondensation * 18.0f + PrecipitationRate[i] * 2.2f * effectiveDt;
            float massAdjustment = netConvergence * 1.4f * effectiveDt;
            float newP = AirPressureHpa[i]
            + (equilibriumP - AirPressureHpa[i]) * Math.Clamp(0.12f * effectiveDt, 0f, 0.5f)
            - latentHeatDrop
            + massAdjustment;
            _nextPressure[i] = Math.Clamp(newP, 955.0f, 1050.0f);
            _nextMoisture[i] = Math.Clamp(incomingMoisture, 0.02f, 1.25f);
            _nextClouds[i] = updatedClouds;
        });
        Array.Copy(_nextPressure, AirPressureHpa, NumFaces);
        Array.Copy(_nextMoisture, AirMoisture, NumFaces);
        Array.Copy(_nextClouds, CloudCover, NumFaces);
        // Track global min/max pressure for telemetry
        float minP = float.PositiveInfinity, maxP = float.NegativeInfinity;
        for (int i = 0; i < NumFaces; i++)
        {
            if (FaceLodTier[i] == WeatherLodTier.Lod2Dormant) continue;
            float p = AirPressureHpa[i];
            if (p < minP) minP = p;
            if (p > maxP) maxP = p;
        }
        if (minP <= maxP)
        {
            MinPressureHpa = minP;
            MaxPressureHpa = maxP;
        }
        ActiveRainFaces = rainFaces;
        ActiveSnowFaces = snowFaces;
        sw.Stop();
        LastTickMs = sw.Elapsed.TotalMilliseconds;
    }
    private void ResetFaceToBaseline(int i, PlanetMesh mesh, PlanetClimateBaseline climate, SimConstants constants)
    {
        float yearFrac = YearFraction;
        float seasonalTemp = climate.EvaluateSeasonalTempC(i, yearFrac);
        float sunDot = Vector3.Dot(_unitDirs[i], CurrentSunDirection);
        bool isOcean = mesh.FaceElevation[i] < 0f;
        TemperatureC[i] = seasonalTemp + sunDot * (constants.DiurnalTempSwingC * 0.5f) * (isOcean ? 0.22f : 1.0f);
        AirPressureHpa[i] = 1013.0f - (TemperatureC[i] - 12.0f) * 0.35f;
        AirMoisture[i] = isOcean ? 0.72f : Math.Clamp(climate.AnnualPrecipitation[i] * 0.75f, 0.12f, 0.90f);
        CloudCover[i] = Math.Clamp((AirMoisture[i] - 0.50f) * 1.2f, 0f, 0.80f);
        PrecipitationRate[i] = CloudCover[i] > constants.PrecipitationThreshold ? 0.35f : 0f;
        IsSnowing[i] = PrecipitationRate[i] > 0f && TemperatureC[i] <= 0f;
        SnowpackDepth[i] = (!isOcean && seasonalTemp < -2f) ? Math.Clamp((-seasonalTemp) * 0.06f, 0f, 1.2f) : 0f;
        SurfaceWetness[i] = isOcean ? 1.0f : Math.Clamp(climate.AnnualPrecipitation[i] * 0.5f, 0f, 0.8f);
        float summerBlend = 0.5f + 0.5f * MathF.Cos((yearFrac - 0.5f) * 2f * MathF.PI);
        CurrentWind[i] = Vector3.Lerp(climate.WinterWind[i], climate.SummerWind[i], summerBlend);
    }
    private void UpdateSunDirection(SimConstants constants)
    {
        float hourAngle = (TimeOfDayHours / 24.0f) * 2f * MathF.PI;
        float tiltRad = constants.AxialTiltDegrees * (MathF.PI / 180f);
        float seasonDeclination = MathF.Sin((YearFraction - 0.25f) * 2f * MathF.PI) * tiltRad;
        float cosDec = MathF.Cos(seasonDeclination);
        CurrentSunDirection = Vector3.Normalize(new Vector3(
        MathF.Cos(hourAngle) * cosDec,
        MathF.Sin(seasonDeclination),
        MathF.Sin(hourAngle) * cosDec));
    }
}