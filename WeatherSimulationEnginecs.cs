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
/// Dynamic runtime weather engine using physical SI units (m/s, Pa, K, kg/m^2, mm/hr).
/// Driven by Pressure Gradient Force, Coriolis rotation, conserved water mass, and 9.8 C/km adiabatic cooling.
/// </summary>
public class WeatherSimulationEngine
{
    // Fundamental Physical Constants (SI Units)
    private const float AirDensityKgM3 = 1.225f;
    private const float WaterDensityKgM3 = 1000.0f;
    private const float DryAdiabaticLapseCPerKm = 9.8f;
    private const float AtmosphericScaleHeightM = 8000.0f;
    private const float VaporScaleHeightM = 2400.0f;
    private const float BulkTransferCoeffOcean = 1.2e-3f;      // Standard meteorological C_E
    private const float CloudDropletRadiusM = 1.0e-5f;         // 10 micrometers effective radius
    private const float KesslerAutoconversionRatePerSec = 2.5e-4f; // Kessler (1969) coalescence timescale (~1 hr)
    private const float KesslerThresholdKgM2 = 0.45f;          // Critical liquid water path (~0.45 kg/m^2)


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

    // --- Dynamic Per-Face Weather State (SI Units) ---
    public float[] TemperatureC { get; private set; } = [];
    public float[] AirPressureHpa { get; private set; } = [];      // hPa (1 hPa = 100 Pa)
    public float[] AirMoistureKgM2 { get; private set; } = [];     // Precipitable water vapor column (kg/m^2)
    public float[] CloudWaterKgM2 { get; private set; } = [];      // Condensed liquid/ice cloud water (kg/m^2)
    public float[] CloudCover { get; private set; } = [];          // Normalized visual optical thickness [0..1]
    public float[] PrecipitationRate { get; private set; } = [];   // Normalized intensity [0..1] (1.0 = >= 10 mm/hr)
    public float[] PrecipitationMmHr { get; private set; } = [];   // Physical rainfall/snowfall rate (mm/hr)
    public bool[] IsSnowing { get; private set; } = [];
    public float[] SnowpackDepth { get; private set; } = [];       // Snow water equivalent (meters)
    public float[] SurfaceWetness { get; private set; } = [];      // Soil moisture saturation [0..1]
    public Vector3[] CurrentWind { get; private set; } = [];       // True tangent wind velocity in m/s

    // --- Telemetry ---
    public int Lod0Count { get; private set; }
    public int Lod1Count { get; private set; }
    public int Lod2Count { get; private set; }
    public int ActiveRainFaces { get; private set; }
    public int ActiveSnowFaces { get; private set; }
    public float MinPressureHpa { get; private set; } = 1013f;
    public float MaxPressureHpa { get; private set; } = 1013f;
    public float MaxWindSpeedMps { get; private set; }
    public double LastTickMs { get; private set; }

    private Vector3[] _unitDirs = [];
    private Vector3[] _edgeDirs = [];
    private float[] _edgeArcRadians = [];
    private float[] _nextPressure = [];
    private float[] _nextMoisture = [];
    private float[] _nextCloudWater = [];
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
        AirMoistureKgM2 = new float[NumFaces];
        CloudWaterKgM2 = new float[NumFaces];
        CloudCover = new float[NumFaces];
        PrecipitationRate = new float[NumFaces];
        PrecipitationMmHr = new float[NumFaces];
        IsSnowing = new bool[NumFaces];
        SnowpackDepth = new float[NumFaces];
        SurfaceWetness = new float[NumFaces];
        CurrentWind = new Vector3[NumFaces];

        _unitDirs = new Vector3[NumFaces];
        _edgeDirs = new Vector3[NumFaces * 3];
        _edgeArcRadians = new float[NumFaces * 3];
        _nextPressure = new float[NumFaces];
        _nextMoisture = new float[NumFaces];
        _nextCloudWater = new float[NumFaces];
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
                    float chord = diff.Length();
                    if (chord > 1e-6f)
                    {
                        _edgeDirs[i * 3 + e] = diff / chord;
                        _edgeArcRadians[i * 3 + e] = 2.0f * MathF.Asin(Math.Clamp(chord * 0.5f, 0f, 1f));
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

        // 24-hour physical warmup so synoptic pressure systems & clouds are mature on frame 1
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

        float dtSeconds = dtHours * 3600.0f;
        TotalSimulatedHours += dtHours;
        _tickCounter++;

        UpdateSunDirection(constants);

        float planetRadiusMeters = MathF.Max(100_000f, constants.PhysicalRadiusKm * 1000.0f);
        float omegaRadPerSec = (2.0f * MathF.PI) / (MathF.Max(1f, constants.RotationPeriodHours) * 3600.0f);
        float yearFrac = YearFraction;
        float summerBlend = 0.5f + 0.5f * MathF.Cos((yearFrac - 0.5f) * 2f * MathF.PI);

        Array.Copy(AirPressureHpa, _nextPressure, NumFaces);
        Array.Copy(AirMoistureKgM2, _nextMoisture, NumFaces);
        Array.Copy(CloudWaterKgM2, _nextCloudWater, NumFaces);
        Array.Copy(CurrentWind, _nextWind, NumFaces);

        int lod1Slice = _tickCounter % 4;
        int rainFaces = 0;
        int snowFaces = 0;

        // Pass 1: Analytical Ekman-Geostrophic Momentum Balance (Exact Inverse Operator)
        Parallel.For(0, NumFaces, i =>
        {
            WeatherLodTier tier = FaceLodTier[i];
            if (tier == WeatherLodTier.Lod2Dormant) return;

            if (tier == WeatherLodTier.Lod1Regional && (i & 3) != lod1Slice)
                return;

            Vector3 up = _unitDirs[i];
            float myPressurePa = AirPressureHpa[i] * 100.0f;

            // Spatial pressure gradient (Pa/m)
            Vector3 gradPressurePaM = Vector3.Zero;
            int validNeighbors = 0;
            for (int e = 0; e < 3; e++)
            {
                int adj = mesh.AdjacentFaces[i * 3 + e];
                if (adj < 0 || FaceLodTier[adj] == WeatherLodTier.Lod2Dormant) continue;

                float distMeters = _edgeArcRadians[i * 3 + e] * planetRadiusMeters;
                if (distMeters > 1.0f)
                {
                    float dP_dX = ((AirPressureHpa[adj] * 100.0f) - myPressurePa) / distMeters;
                    gradPressurePaM += _edgeDirs[i * 3 + e] * dP_dX;
                    validNeighbors++;
                }
            }
            if (validNeighbors > 0)
                gradPressurePaM *= (2.0f / validNeighbors);

            // Project pressure gradient onto local tangent plane
            gradPressurePaM -= Vector3.Dot(gradPressurePaM, up) * up;
            Vector3 pgfAccel = -gradPressurePaM / AirDensityKgM3;

            // Planetary 3-cell thermal wind background (Hadley/Ferrel/Polar, ~12 m/s)
            Vector3 thermalWind = Vector3.Lerp(climate.WinterWind[i], climate.SummerWind[i], summerBlend) * 12.0f;
            if (!float.IsFinite(thermalWind.X) || !float.IsFinite(thermalWind.Y) || !float.IsFinite(thermalWind.Z))
                thermalWind = Vector3.Zero;
            thermalWind -= Vector3.Dot(thermalWind, up) * up;

            bool isOcean = mesh.FaceElevation[i] < 0f;
            float elevKm = MathF.Max(0f, mesh.FaceElevation[i]) * constants.MaxElevationKm;

            // Ekman friction coefficient Cd (1/s): includes equatorial convective momentum damping near f -> 0
            float latAbs = MathF.Abs(climate.LatitudeRadians[i]);
            float equatorialDrag = 9.5e-5f * MathF.Exp(-MathF.Pow(latAbs / 0.18f, 2f));
            float cd = (isOcean ? 2.5e-5f : 6.0e-5f + (elevKm / MathF.Max(1f, constants.MaxElevationKm)) * 5.0e-5f) + equatorialDrag;
            float f = 2.0f * omegaRadPerSec * MathF.Sin(climate.LatitudeRadians[i]);

            // Exact Ekman-geostrophic response to local pressure gradients + planetary background wind:
            // v_target = v_thermal + (Cd * pgf - f * (up x pgf)) / (Cd^2 + f^2)
            float denom = (cd * cd) + (f * f);
            Vector3 kCrossPgf = Vector3.Cross(up, pgfAccel);
            Vector3 vPerturbation = (cd * pgfAccel - f * kCrossPgf) / MathF.Max(1e-12f, denom);

            // Cap synoptic storm perturbation to realistic 25 m/s
            float pertSpeed = vPerturbation.Length();
            if (pertSpeed > 25.0f)
                vPerturbation *= (25.0f / pertSpeed);

            Vector3 vTarget = thermalWind + vPerturbation;

            // Smooth inertial relaxation toward Ekman-geostrophic equilibrium
            float relax = Math.Clamp(dtSeconds * 2.0e-4f, 0.08f, 0.85f);
            Vector3 vNext = Vector3.Lerp(CurrentWind[i], vTarget, relax);
            vNext -= Vector3.Dot(vNext, up) * up;

            // Mountain barrier deflection
            if (!isOcean && elevKm > 1.0f && climate.Slope[i] > 0.001f)
            {
                Vector3 uphill = -climate.SlopeAspect[i];
                float headOn = Vector3.Dot(vNext, uphill);
                if (headOn > 0f)
                {
                    float block = Math.Clamp(elevKm / MathF.Max(1f, constants.MaxElevationKm), 0f, 0.75f);
                    vNext -= uphill * (headOn * block);
                }
            }

            float speed = vNext.Length();
            if (!float.IsFinite(speed))
                vNext = thermalWind;
            else if (speed > 42.0f)
                vNext *= (42.0f / speed);

            _nextWind[i] = vNext;
        });

        Array.Copy(_nextWind, CurrentWind, NumFaces);

        // Pass 2: First-Principles Continuity, Bulk Evaporation, Adiabatic Saturation & Beer-Lambert Optics
        Parallel.For(0, NumFaces, i =>
        {
            WeatherLodTier tier = FaceLodTier[i];
            if (tier == WeatherLodTier.Lod2Dormant) return;

            float effectiveDtHours = dtHours;
            float effectiveDtSec = dtSeconds;
            if (tier == WeatherLodTier.Lod1Regional)
            {
                if ((i & 3) != lod1Slice) return;
                effectiveDtHours = dtHours * 4.0f;
                effectiveDtSec = dtSeconds * 4.0f;
            }

            Vector3 wind = CurrentWind[i];
            float windSpeedMps = wind.Length();

            // 1. Upwind Courant Advection & Horizontal Wind Divergence (div V)
            float incomingVapor = AirMoistureKgM2[i];
            float incomingCloudWater = CloudWaterKgM2[i];
            float incomingPressure = AirPressureHpa[i];
            float divV = 0f; // 1/s (positive = divergence/subsidence, negative = convergence/uplift)

            if (windSpeedMps > 0.05f)
            {
                Vector3 upwindDir = -wind / windSpeedMps;
                float totalWeight = 0f;
                float weightedVapor = 0f;
                float weightedCloud = 0f;
                float weightedPress = 0f;
                float weightedEdgeMeters = 0f;
                int edgeCount = 0;

                for (int e = 0; e < 3; e++)
                {
                    int adj = mesh.AdjacentFaces[i * 3 + e];
                    if (adj < 0 || FaceLodTier[adj] == WeatherLodTier.Lod2Dormant) continue;

                    float edgeMeters = _edgeArcRadians[i * 3 + e] * planetRadiusMeters;
                    Vector3 edgeDir = _edgeDirs[i * 3 + e];

                    if (edgeMeters > 1.0f)
                    {
                        divV += Vector3.Dot(CurrentWind[adj] - wind, edgeDir) / edgeMeters;
                        edgeCount++;
                    }

                    float align = Vector3.Dot(edgeDir, upwindDir);
                    if (align > 0.10f)
                    {
                        float w = align * align;
                        weightedVapor += AirMoistureKgM2[adj] * w;
                        weightedCloud += CloudWaterKgM2[adj] * w;
                        weightedPress += AirPressureHpa[adj] * w;
                        weightedEdgeMeters += edgeMeters * w;
                        totalWeight += w;
                    }
                }

                if (edgeCount > 0)
                    divV *= (2.0f / edgeCount);

                if (totalWeight > 1e-4f)
                {
                    float avgCellSizeM = weightedEdgeMeters / totalWeight;
                    float travelMeters = windSpeedMps * effectiveDtSec;
                    float courant = Math.Clamp(travelMeters / MathF.Max(1000f, avgCellSizeM), 0f, 0.85f);

                    incomingVapor = float.Lerp(AirMoistureKgM2[i], weightedVapor / totalWeight, courant);
                    incomingCloudWater = float.Lerp(CloudWaterKgM2[i], weightedCloud / totalWeight, courant);
                    incomingPressure = float.Lerp(AirPressureHpa[i], weightedPress / totalWeight, courant * 0.75f);
                }
            }

            // 2. Seasonal + Diurnal Temperature (C)
            float seasonalTemp = climate.EvaluateSeasonalTempC(i, yearFrac);
            float sunDot = Vector3.Dot(_unitDirs[i], CurrentSunDirection);
            bool isOcean = mesh.FaceElevation[i] < 0f;

            float clearSkyFactor = 1.0f - (CloudCover[i] * 0.65f);
            float surfaceDamping = isOcean ? 0.22f : 1.0f;
            float diurnalOffset = sunDot * (constants.DiurnalTempSwingC * 0.5f) * clearSkyFactor * surfaceDamping;
            float tempC = seasonalTemp + diurnalOffset;
            TemperatureC[i] = tempC;

            // 3. Magnus-Tetens Saturation Vapor Column (kg/m^2)
            float satVaporKgM2 = ComputeSaturationColumnKgM2(tempC, incomingPressure);

            // 4. Bulk Aerodynamic Evaporation (bounded by marine boundary-layer equilibrium RH ~78%)
            float qSat = satVaporKgM2 / (AirDensityKgM3 * VaporScaleHeightM);
            float qAir = incomingVapor / (AirDensityKgM3 * VaporScaleHeightM);
            float qEquilibrium = qSat * 0.80f; // Marine boundary layer equilibrates near ~80% RH
            float qDeficit = MathF.Max(0f, qEquilibrium - qAir);

            if (isOcean)
            {
                float evapRateKgM2Sec = AirDensityKgM3 * BulkTransferCoeffOcean * MathF.Max(1.5f, windSpeedMps) * qDeficit;
                incomingVapor += evapRateKgM2Sec * effectiveDtSec;
            }
            else if (SurfaceWetness[i] > 0.01f)
            {
                float evapRateKgM2Sec = AirDensityKgM3 * (BulkTransferCoeffOcean * 0.65f * SurfaceWetness[i]) * MathF.Max(1.0f, windSpeedMps) * qDeficit;
                float evapKgM2 = evapRateKgM2Sec * effectiveDtSec;
                incomingVapor += evapKgM2;
                SurfaceWetness[i] = MathF.Max(0f, SurfaceWetness[i] - evapKgM2 * 0.02f);
            }

            // 5. Continuity Vertical Motion: w = -H * div(V) + Orographic Lift + Clear-Sky Radiative Subsidence
            // Lifting condensation level (LCL) for ~80% RH air requires ~0.42 km of uplift
            float dynamicLiftKm = Math.Clamp((-divV * AtmosphericScaleHeightM * 3600.0f) / 1000.0f, -1.2f, 2.0f);
            float slopeGrade = (climate.Slope[i] * constants.MaxElevationKm) / MathF.Max(1f, constants.PhysicalRadiusKm);
            float orographicLiftKm = !isOcean
                ? Math.Clamp((Vector3.Dot(wind, -climate.SlopeAspect[i]) * slopeGrade * 3600.0f) / 1000.0f, -0.8f, 2.0f)
                : 0f;
            const float radiativeSubsidenceKm = -0.28f;

            float netLiftKm = dynamicLiftKm + orographicLiftKm + radiativeSubsidenceKm;
            float parcelTempC = tempC - netLiftKm * DryAdiabaticLapseCPerKm;
            float parcelSatKgM2 = ComputeSaturationColumnKgM2(parcelTempC, incomingPressure);

            // 6. Saturation Adjustment (Condensation above parcelSat, Sub-cloud Evaporation below)
            float excessVapor = incomingVapor - parcelSatKgM2;
            float cloudWater = incomingCloudWater;
            float condensedKgM2 = 0f;
            if (excessVapor > 0f)
            {
                // Excess supersaturated vapor condenses directly into cloud droplets
                condensedKgM2 = excessVapor * 0.85f;
                incomingVapor -= condensedKgM2;
                cloudWater += condensedKgM2;
            }
            else if (cloudWater > 0f)
            {
                // Cloud droplets evaporate proportionally to relative humidity deficit
                float subSatRatio = Math.Clamp((-excessVapor) / MathF.Max(1f, parcelSatKgM2), 0f, 1f);
                float evapCloud = MathF.Min(cloudWater, cloudWater * subSatRatio * Math.Clamp(0.25f * effectiveDtHours, 0f, 0.75f));
                cloudWater -= evapCloud;
                incomingVapor += evapCloud;
            }
            // 7. Kessler (1969) Droplet Autoconversion to Precipitation
            float precipMmHr = 0f;
            if (cloudWater > KesslerThresholdKgM2)
            {
                float excessCloud = cloudWater - KesslerThresholdKgM2;
                float iceBoost = parcelTempC < 0f ? 1.5f : 1.0f; // Bergeron-Findeisen ice-crystal precipitation boost
                float falloutFraction = 1.0f - MathF.Exp(-KesslerAutoconversionRatePerSec * iceBoost * effectiveDtSec);
                float falloutKgM2 = excessCloud * falloutFraction;
                cloudWater -= falloutKgM2;
                precipMmHr = falloutKgM2 / MathF.Max(0.01f, effectiveDtHours);
            }
            PrecipitationMmHr[i] = precipMmHr;
            PrecipitationRate[i] = Math.Clamp(precipMmHr / 6.0f, 0f, 1f);
            if (precipMmHr > 0.15f)
            {
                if (tempC <= 0.0f)
                {
                    IsSnowing[i] = true;
                    Interlocked.Increment(ref snowFaces);
                    if (!isOcean)
                        SnowpackDepth[i] = MathF.Min(3.0f, SnowpackDepth[i] + (precipMmHr * 0.001f) * effectiveDtHours * 10f);
                }
                else
                {
                    IsSnowing[i] = false;
                    Interlocked.Increment(ref rainFaces);
                    if (!isOcean)
                        SurfaceWetness[i] = MathF.Min(1.0f, SurfaceWetness[i] + (precipMmHr * 0.02f) * effectiveDtHours);
                }
            }
            else
            {
                IsSnowing[i] = false;
            }
            // 8. Snowpack Melting Above Freezing
            if (!isOcean && SnowpackDepth[i] > 0f && tempC > 0.5f)
            {
                float melt = MathF.Min(SnowpackDepth[i], (tempC * 0.002f) * effectiveDtHours);
                SnowpackDepth[i] -= melt;
                SurfaceWetness[i] = MathF.Min(1.0f, SurfaceWetness[i] + melt * 4.0f);
            }
            // 9. Traveling Baroclinic Pressure Tendency (Advected pressure + weak thermal steering)
            // Low thermal relaxation (0.015/hr) allows cyclones & highs to travel thousands of km across oceans & continents!
            float thermalEquilibriumHpa = 1013.25f - (tempC - 14.0f) * 0.22f;
            float dP_massHpa = Math.Clamp(-incomingPressure * divV * effectiveDtSec * 0.22f, -4.0f, 4.0f);
            float dP_latentHpa = -MathF.Min(3.5f, condensedKgM2 * 1.6f);
            float dP_thermalHpa = (thermalEquilibriumHpa - incomingPressure) * Math.Clamp(0.015f * effectiveDtHours, 0f, 0.12f);

            float newP = incomingPressure + dP_massHpa + dP_latentHpa + dP_thermalHpa;

            if (!float.IsFinite(newP)) newP = 1013.25f;
            if (!float.IsFinite(incomingVapor)) incomingVapor = 10.0f;
            if (!float.IsFinite(cloudWater)) cloudWater = 0.0f;

            _nextPressure[i] = Math.Clamp(newP, 975.0f, 1040.0f);
            _nextMoisture[i] = Math.Clamp(incomingVapor, 0.2f, 85.0f);
            _nextCloudWater[i] = Math.Clamp(cloudWater, 0.0f, 4.0f);

            // 10. Two-Stream Cloud Albedo: A = tau / (tau + 13) [Bohren & Clothiaux radiative transfer]
            float opticalDepth = (1.5f * _nextCloudWater[i]) / (WaterDensityKgM3 * CloudDropletRadiusM);
            CloudCover[i] = Math.Clamp(opticalDepth / (opticalDepth + 22.0f), 0.0f, 1.0f);
        });
        Array.Copy(_nextPressure, AirPressureHpa, NumFaces);
        Array.Copy(_nextMoisture, AirMoistureKgM2, NumFaces);
        Array.Copy(_nextCloudWater, CloudWaterKgM2, NumFaces);
        float minP = float.PositiveInfinity, maxP = float.NegativeInfinity, maxW = 0f;
        for (int i = 0; i < NumFaces; i++)
        {
            if (FaceLodTier[i] == WeatherLodTier.Lod2Dormant) continue;
            float p = AirPressureHpa[i];
            if (p < minP) minP = p;
            if (p > maxP) maxP = p;
            float w = CurrentWind[i].Length();
            if (w > maxW) maxW = w;
        }
        if (minP <= maxP)
        {
            MinPressureHpa = minP;
            MaxPressureHpa = maxP;
        }
        MaxWindSpeedMps = maxW;
        ActiveRainFaces = rainFaces;
        ActiveSnowFaces = snowFaces;
        sw.Stop();
        LastTickMs = sw.Elapsed.TotalMilliseconds;
    }
    private static float ComputeSaturationColumnKgM2(float tempC, float pressureHpa)
    {
        // Magnus-Tetens saturation vapor pressure (hPa)
        float esHpa = 6.112f * MathF.Exp((17.67f * tempC) / (tempC + 243.5f));
        // Saturation vapor density at surface (kg/m^3) integrated over vapor scale height (2400 m)
        float tempK = MathF.Max(180f, tempC + 273.15f);
        float rhoVaporSat = (0.622f * (esHpa * 100.0f)) / (287.05f * tempK);
        float pressureFactor = 1013.25f / MathF.Max(500f, pressureHpa);
        return Math.Clamp(rhoVaporSat * VaporScaleHeightM * pressureFactor, 0.5f, 90.0f);
    }
    private void ResetFaceToBaseline(int i, PlanetMesh mesh, PlanetClimateBaseline climate, SimConstants constants)
    {
        float yearFrac = YearFraction;
        float seasonalTemp = climate.EvaluateSeasonalTempC(i, yearFrac);
        float sunDot = Vector3.Dot(_unitDirs[i], CurrentSunDirection);
        bool isOcean = mesh.FaceElevation[i] < 0f;
        TemperatureC[i] = seasonalTemp + sunDot * (constants.DiurnalTempSwingC * 0.5f) * (isOcean ? 0.22f : 1.0f);
        AirPressureHpa[i] = 1013.25f - (TemperatureC[i] - 14.0f) * 0.35f;
        float sat = ComputeSaturationColumnKgM2(TemperatureC[i], AirPressureHpa[i]);
        float initRh = isOcean ? 0.78f : Math.Clamp(climate.AnnualPrecipitation[i] * 0.75f, 0.25f, 0.85f);
        AirMoistureKgM2[i] = sat * initRh;
        CloudWaterKgM2[i] = initRh > 0.72f ? (initRh - 0.72f) * 1.4f : 0f;
        CloudCover[i] = Math.Clamp(CloudWaterKgM2[i] / 0.45f, 0f, 1f);
        PrecipitationMmHr[i] = CloudWaterKgM2[i] > 0.22f ? 1.5f : 0f;
        PrecipitationRate[i] = Math.Clamp(PrecipitationMmHr[i] / 6.0f, 0f, 1f);
        IsSnowing[i] = PrecipitationRate[i] > 0f && TemperatureC[i] <= 0f;
        SnowpackDepth[i] = (!isOcean && seasonalTemp < -2f) ? Math.Clamp((-seasonalTemp) * 0.04f, 0f, 1.0f) : 0f;
        SurfaceWetness[i] = isOcean ? 1.0f : Math.Clamp(climate.AnnualPrecipitation[i] * 0.5f, 0f, 0.8f);
        float summerBlend = 0.5f + 0.5f * MathF.Cos((yearFrac - 0.5f) * 2f * MathF.PI);
        CurrentWind[i] = Vector3.Lerp(climate.WinterWind[i], climate.SummerWind[i], summerBlend) * 12.0f;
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