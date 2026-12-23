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
    private float[] _edgeInvDist = [];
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
        _edgeInvDist = new float[NumFaces * 3];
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
                    float dist = diff.Length();
                    if (dist > 1e-6f)
                    {
                        _edgeDirs[i * 3 + e] = diff / dist;
                        _edgeInvDist[i * 3 + e] = 1.0f / dist;
                    }
                }
            }
        }

        UpdateSunDirection(constants);

        for (int i = 0; i < NumFaces; i++)
        {
            ResetFaceToBaseline(i, mesh, climate, constants);
        }

        UpdateLodRings(FocusDirection, mesh, climate, constants);
        // Warm up atmosphere for 24 simulated hours so mature cloud bands & pressure lows exist on frame 1
        bool prevRun = constants.RunWeatherSimulation;
        float prevScale = constants.WeatherTimeScale;
        constants.RunWeatherSimulation = true;
        constants.WeatherTimeScale = 1.0f;

        for (int w = 0; w < 24; w++)
        {
            Step(1.0f, mesh, climate, constants);
        }

        constants.RunWeatherSimulation = prevRun;
        constants.WeatherTimeScale = prevScale;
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

        // Pass 1: Emergent Wind Momentum (True Spatial Pressure Gradient + Exact Coriolis Rotation + Implicit Drag)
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

            // Compute true spatial pressure gradient (∇P = ΔP / Δx) across adjacent faces
            Vector3 gradP = Vector3.Zero;
            for (int e = 0; e < 3; e++)
            {
                int adj = mesh.AdjacentFaces[i * 3 + e];
                if (adj < 0 || FaceLodTier[adj] == WeatherLodTier.Lod2Dormant) continue;

                float dP = (AirPressureHpa[adj] - myP) * _edgeInvDist[i * 3 + e];
                gradP += _edgeDirs[i * 3 + e] * dP;
            }

            // Pressure Gradient Force (-∇P) accelerates air from High -> Low pressure
            Vector3 accelPressure = -gradP * 0.028f;

            float subStep = Math.Clamp(effectiveDt * 0.35f, 0f, 0.45f);

            // Exact energy-conserving Coriolis rotation around local surface normal (zero artificial energy gain)
            float coriolisF = 1.85f * MathF.Sin(climate.LatitudeRadians[i]);
            Quaternion coriolisRot = Quaternion.CreateFromAxisAngle(up, -coriolisF * subStep);
            Vector3 vRotated = Vector3.Transform(CurrentWind[i], coriolisRot);

            // Implicit linear drag + gentle nudging toward seasonal planetary circulation
            Vector3 seasonalRef = Vector3.Lerp(climate.WinterWind[i], climate.SummerWind[i], summerBlend);
            bool isOcean = mesh.FaceElevation[i] < 0f;
            float elev = MathF.Max(0f, mesh.FaceElevation[i]);

            float drag = isOcean
                ? 0.14f
                : 0.32f + elev * 0.55f + climate.Slope[i] * 1.6f;

            Vector3 vNext = (vRotated + (accelPressure + seasonalRef * 0.45f) * subStep) / (1.0f + (drag + 0.45f) * subStep);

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
            if (!float.IsFinite(vNext.X) || !float.IsFinite(vNext.Y) || !float.IsFinite(vNext.Z))
                vNext = Vector3.Zero;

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
            // 1. Multi-neighbor upwind advection of Moisture, Clouds, Pressure, and Mass Divergence
            float incomingMoisture = AirMoisture[i];
            float incomingClouds = CloudCover[i];
            float incomingPressure = AirPressureHpa[i];
            float netConvergence = 0f;

            if (wMag > 1e-4f)
            {
                Vector3 upwindDir = -wind / wMag;
                float totalWeight = 0f;
                float weightedMoist = 0f;
                float weightedCloud = 0f;
                float weightedPress = 0f;

                for (int e = 0; e < 3; e++)
                {
                    int adj = mesh.AdjacentFaces[i * 3 + e];
                    if (adj < 0 || FaceLodTier[adj] == WeatherLodTier.Lod2Dormant) continue;

                    Vector3 edgeDir = _edgeDirs[i * 3 + e];
                    netConvergence += Vector3.Dot(CurrentWind[adj] - wind, -edgeDir);

                    float align = Vector3.Dot(edgeDir, upwindDir);
                    if (align > 0.05f)
                    {
                        float w = align * align;
                        weightedMoist += AirMoisture[adj] * w;
                        weightedCloud += CloudCover[adj] * w;
                        weightedPress += AirPressureHpa[adj] * w;
                        totalWeight += w;
                    }
                }

                if (totalWeight > 1e-4f)
                {
                    float transport = Math.Clamp(wMag * 1.15f * effectiveDt, 0f, 0.92f);
                    incomingMoisture = float.Lerp(AirMoisture[i], weightedMoist / totalWeight, transport);
                    incomingClouds = float.Lerp(CloudCover[i], weightedCloud / totalWeight, transport * 0.95f);
                    // Advect synoptic pressure systems downwind so storm fronts physically travel across continents!
                    incomingPressure = float.Lerp(AirPressureHpa[i], weightedPress / totalWeight, transport * 0.65f);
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

            // 3. Evaporation over oceans & wet ground
            float pHpa = incomingPressure;

            // Magnus-Tetens saturation capacity
            float satVapor = 0.24f * MathF.Exp((17.67f * tempC) / (tempC + 243.5f)) * (1013.25f / pHpa);
            satVapor = Math.Clamp(satVapor, 0.04f, 1.80f);

            if (isOcean)
            {
                // Ocean boundary layer charges up to ~95% relative humidity in warm/windy seas
                float deficit = MathF.Max(0f, satVapor * 0.95f - incomingMoisture);
                float windFactor = 0.70f + 0.30f * MathF.Min(2.0f, wMag);
                incomingMoisture += deficit * constants.EvaporationRate * 1.35f * windFactor * effectiveDt;
            }
            else
            {
                // Evapotranspiration from forests & wet soil keeps passing storms fueled inland
                float groundEvap = (0.06f + SurfaceWetness[i] * 0.10f) * Math.Clamp((tempC + 5f) / 35f, 0f, 1f) * effectiveDt;
                incomingMoisture += groundEvap;
                SurfaceWetness[i] = MathF.Max(0f, SurfaceWetness[i] - groundEvap * 0.7f);
            }

            // 4. Adiabatic Lifting & Cooling (Convective thermals + Orographic slope lift + Low-pressure ascent)
            float uphillLift = !isOcean
                ? MathF.Max(0f, Vector3.Dot(wind, -climate.SlopeAspect[i]) * climate.Slope[i] * constants.OrographicLiftStrength * 26f)
                : 0f;
            float leewardDescent = !isOcean
                ? MathF.Min(0f, Vector3.Dot(wind, -climate.SlopeAspect[i]) * climate.Slope[i] * constants.RainShadowStrength * 16f)
                : 0f;

            // Warm thermals lift & cool adiabatically (~2.8°C baseline + strong cooling in low-pressure troughs)
            float convectiveLift = MathF.Max(0f, (tempC + 5f) * 0.085f);
            float synopticVerticalMotion = (1013.0f - pHpa) * 0.65f;

            float parcelTempC = tempC - (convectiveLift + uphillLift + leewardDescent + synopticVerticalMotion);
            float parcelSat = 0.24f * MathF.Exp((17.67f * parcelTempC) / (parcelTempC + 243.5f)) * (1013.25f / pHpa);
            parcelSat = Math.Clamp(parcelSat, 0.03f, 1.80f);

            float supersaturation = incomingMoisture - parcelSat;
            float updatedClouds = incomingClouds;
            float latentCondensation = 0f;

            if (supersaturation > 0f)
            {
                float condensed = supersaturation * Math.Clamp(0.55f * effectiveDt, 0f, 0.85f);
                incomingMoisture -= condensed;
                updatedClouds = MathF.Min(1.0f, updatedClouds + condensed * 2.4f);
                latentCondensation = condensed;
            }
            else
            {
                // Gradual cloud evaporation in dry/sinking air so storm bands travel far inland
                float evapClouds = Math.Min(updatedClouds, (-supersaturation) * Math.Clamp(0.16f * effectiveDt, 0f, 0.45f));
                updatedClouds -= evapClouds;
                incomingMoisture += evapClouds * 0.65f;
            }

            // 5. Droplet Coalescence (Autoconversion ~ CloudWater^2) -> Natural Rain & Snow
            float iceBoost = parcelTempC < 0f ? 1.35f : 1.0f;
            float precipIntensity = Math.Clamp((updatedClouds * updatedClouds) * 1.15f * iceBoost - 0.14f, 0f, 1f);

            if (precipIntensity > 0.01f)
            {
                PrecipitationRate[i] = precipIntensity;
                updatedClouds = MathF.Max(0f, updatedClouds - precipIntensity * 0.16f * effectiveDt);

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
                        SurfaceWetness[i] = MathF.Min(1.0f, SurfaceWetness[i] + precipIntensity * 0.16f * effectiveDt);
                }
            }
            else
            {
                PrecipitationRate[i] = 0f;
                IsSnowing[i] = false;
            }

            // 6. Snowpack Melting Above Freezing
            if (!isOcean && SnowpackDepth[i] > 0f && tempC > 0.5f)
            {
                float melt = MathF.Min(SnowpackDepth[i], (tempC * 0.05f) * constants.SnowMeltRate * effectiveDt);
                SnowpackDepth[i] -= melt;
                SurfaceWetness[i] = MathF.Min(1.0f, SurfaceWetness[i] + melt * 0.8f);
            }

            // 7. Emergent Surface Pressure Tendency (Advected Pressure + Thermal Heating + Latent Heat Cyclone Engine)
            float equilibriumP = 1013.0f - (tempC - 14.0f) * 0.35f;
            float latentHeatDrop = MathF.Min(6.0f, latentCondensation * 14.0f + PrecipitationRate[i] * 1.2f * effectiveDt);
            // Gentle mass damping prevents runaway extremes while allowing Coriolis cyclones to spin up
            float massAdjustment = netConvergence * 0.35f * effectiveDt;

            float newP = incomingPressure
                + (equilibriumP - incomingPressure) * Math.Clamp(0.18f * effectiveDt, 0f, 0.55f)
                - latentHeatDrop
                + massAdjustment;
            if (!float.IsFinite(newP)) newP = 1013.0f;
            if (!float.IsFinite(incomingMoisture)) incomingMoisture = 0.5f;
            if (!float.IsFinite(updatedClouds)) updatedClouds = 0.0f;
            _nextPressure[i] = Math.Clamp(newP, 955.0f, 1050.0f);
            _nextMoisture[i] = Math.Clamp(incomingMoisture, 0.02f, 1.25f);
            _nextClouds[i] = Math.Clamp(updatedClouds, 0.0f, 1.0f);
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
        PrecipitationRate[i] = CloudCover[i] > 0.35f ? 0.35f : 0f;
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