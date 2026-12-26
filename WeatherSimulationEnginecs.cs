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
/// 512x256 Semi-Lagrangian Baroclinic Spherical Weather Engine.
/// Solves conserved vorticity, traveling Rossby waves, bulk ocean evaporation,
/// adiabatic uplift, and Kessler precipitation on a regular equirectangular grid,
/// then bilinearly projects smooth fields back onto the planetary icosphere mesh.
/// </summary>
public class WeatherSimulationEngine
{
    // --- Grid Resolution (512 x 256 = 131,072 cells, ~78 km equatorial spacing) ---
    public const int GridWidth = 512;
    public const int GridHeight = 256;
    private const int GridCount = GridWidth * GridHeight;

    // --- Fundamental Physical Constants (SI Units) ---
    private const float AirDensityKgM3 = 1.225f;
    private const float WaterDensityKgM3 = 1000.0f;
    private const float DryAdiabaticLapseCPerKm = 9.8f;
    private const float MoistAdiabaticLapseCPerKm = 6.0f; // Latent heat release once saturated
    private const float AtmosphericScaleHeightM = 8000.0f;
    private const float VaporScaleHeightM = 2400.0f;
    private const float BulkTransferCoeffOcean = 1.2e-3f;          // Standard meteorological C_E
    private const float CloudDropletRadiusM = 1.0e-5f;             // 10 micrometers effective radius
    private const float KesslerAutoconversionRatePerSec = 2.8e-4f; // Kessler (1969) coalescence rate
    private const float KesslerThresholdKgM2 = 0.42f;              // Critical liquid water path (kg/m^2)

    public int NumFaces { get; private set; }

    // --- Simulation Clock ---
    public double TotalSimulatedHours { get; private set; }
    public float TimeOfDayHours => (float)(TotalSimulatedHours % 24.0);
    public float DayOfYear => (float)((TotalSimulatedHours / 24.0) % 365.0);
    public float YearFraction => DayOfYear / 365.0f;
    public Vector3 CurrentSunDirection { get; private set; } = Vector3.UnitX;

    // --- Focus & LOD Classification (Kept for UI/Program compatibility) ---
    public Vector3 FocusDirection { get; private set; } = Vector3.UnitZ;
    public WeatherLodTier[] FaceLodTier { get; private set; } = [];

    // --- Public Per-Face Weather State (Sampled smoothly from the 512x256 grid) ---
    public float[] TemperatureC { get; private set; } = [];
    public float[] AirPressureHpa { get; private set; } = [];
    public float[] AirMoistureKgM2 { get; private set; } = [];
    public float[] CloudWaterKgM2 { get; private set; } = [];
    public float[] CloudCover { get; private set; } = [];
    public float[] PrecipitationRate { get; private set; } = [];
    public float[] PrecipitationMmHr { get; private set; } = [];
    public bool[] IsSnowing { get; private set; } = [];
    public float[] SnowpackDepth { get; private set; } = [];
    public float[] SurfaceWetness { get; private set; } = [];
    public Vector3[] CurrentWind { get; private set; } = [];

    // --- Public Grid Buffers (Ready for Step 2 GPU RGBA16F Texture Upload) ---
    public float[] GridCloudCover => _gridCloudCover;
    public float[] GridPrecipRate => _gridPrecipRate;
    public float[] GridWindU => _gridWindU;
    public float[] GridWindV => _gridWindV;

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

    // --- Internal 512x256 Static Terrain & Geometry Cache ---
    private readonly float[] _gridLat = new float[GridHeight];
    private readonly float[] _gridCosLat = new float[GridHeight];
    private readonly float[] _gridSinLat = new float[GridHeight];
    private readonly float[] _gridLon = new float[GridWidth];
    private readonly Vector3[] _gridUnitDir = new Vector3[GridCount];
    private readonly Vector3[] _gridEast = new Vector3[GridCount];
    private readonly Vector3[] _gridNorth = new Vector3[GridCount];

    private readonly float[] _gridElevation = new float[GridCount];     // Normalized [-1..1]
    private readonly float[] _gridSlopeEast = new float[GridCount];     // dElev / dx (unitless grade)
    private readonly float[] _gridSlopeNorth = new float[GridCount];    // dElev / dy (unitless grade)
    private readonly float[] _gridBaseTempC = new float[GridCount];
    private readonly float[] _gridSeasonAmpC = new float[GridCount];

    // --- Internal 512x256 Dynamic Atmospheric State ---
    private float[] _gridTempC = new float[GridCount];
    private float[] _gridPressureHpa = new float[GridCount];
    private float[] _gridVorticity = new float[GridCount];      // Relative vorticity anomaly (1/s)
    private float[] _gridVaporKgM2 = new float[GridCount];
    private float[] _gridCloudWaterKgM2 = new float[GridCount];
    private float[] _gridCloudCover = new float[GridCount];
    private float[] _gridPrecipMmHr = new float[GridCount];
    private float[] _gridPrecipRate = new float[GridCount];
    private float[] _gridSnowpack = new float[GridCount];
    private float[] _gridWetness = new float[GridCount];
    private float[] _gridWindU = new float[GridCount];          // Eastward m/s
    private float[] _gridWindV = new float[GridCount];          // Northward m/s

    // Double buffers for Semi-Lagrangian advection
    private float[] _advVapor = new float[GridCount];
    private float[] _advCloud = new float[GridCount];
    private float[] _advVorticity = new float[GridCount];
    private float[] _advPressure = new float[GridCount];

    // Precomputed Face-to-Grid UV coordinates for fast bilinear projection
    private float[] _faceGridU = [];
    private float[] _faceGridV = [];


    public void Initialize(PlanetMesh mesh, PlanetClimateBaseline climate, SimConstants constants, double startHour = 12.0)
    {
        NumFaces = mesh.NumFaces;
        TotalSimulatedHours = startHour;

        FaceLodTier = new WeatherLodTier[NumFaces];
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

        _faceGridU = new float[NumFaces];
        _faceGridV = new float[NumFaces];

        BuildSphericalGridGeometry();
        BakeTerrainOntoGrid(mesh, climate);
        ResetGridState(constants);
        UpdateSunDirection(constants);
        ProjectGridToFaces(mesh);

        // 48-hour physical spin-up so baroclinic cyclones & frontal cloud bands are mature on frame 1
        bool prevRun = constants.RunWeatherSimulation;
        float prevScale = constants.WeatherTimeScale;
        constants.RunWeatherSimulation = true;
        constants.WeatherTimeScale = 1.0f;

        for (int step = 0; step < 48; step++)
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

        // The 512x256 semi-Lagrangian grid simulates the entire planet globally every tick (~2-4 ms)
        Array.Fill(FaceLodTier, WeatherLodTier.Lod0Active);
        Lod0Count = NumFaces;
        Lod1Count = 0;
        Lod2Count = 0;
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

        UpdateSunDirection(constants);

        float planetRadiusMeters = MathF.Max(100_000f, constants.PhysicalRadiusKm * 1000.0f);
        float omegaRadPerSec = (2.0f * MathF.PI) / (MathF.Max(1f, constants.RotationPeriodHours) * 3600.0f);
        float yearFrac = YearFraction;
        float seasonPhase = MathF.Cos((yearFrac - 0.5f) * 2f * MathF.PI); // +1 N.Summer, -1 N.Winter
        float solarDeclinationRad = MathF.Sin((yearFrac - 0.25f) * 2f * MathF.PI)
                                  * (constants.AxialTiltDegrees * MathF.PI / 180f);

        float dLonRad = (2.0f * MathF.PI) / GridWidth;
        float dLatRad = MathF.PI / GridHeight;
        float dyMeters = planetRadiusMeters * dLatRad;

        // -------------------------------------------------------------------------
        // PASS 1: Solve Baroclinic Winds (Zonal 3-Cell + Cyclonic Vorticity + PGF)
        // -------------------------------------------------------------------------
        Parallel.For(0, GridHeight, y =>
        {
            float lat = _gridLat[y];
            float cosLat = _gridCosLat[y];
            float sinLat = _gridSinLat[y];
            float dxMeters = MathF.Max(5000f, planetRadiusMeters * cosLat * dLonRad);
            // Seasonal shift of Hadley/Ferrel/Polar cells
            float effLat = lat - solarDeclinationRad * 0.38f;
            float absEffDeg = MathF.Abs(effLat) * (180f / MathF.PI);
            // Smooth transition across the equator instead of a hard -1 / +1 flip
            float hemiSign = MathF.Tanh(effLat * 6.0f);

            // Continuous 3-cell zonal & meridional wind profile (no hard cutoffs at 30° or 62°)
            // sin(3 * effLat) naturally produces:
            //   - 0 at the equator (calm doldrums)
            //   - Easterly Trade Winds peaking around ~15–20°
            //   - 0 around ~30° (calm horse latitudes)
            //   - Westerlies peaking around ~45–50°
            //   - 0 around ~60° (subpolar low transition)
            //   - Polar Easterlies peaking around ~75°
            float absEffRad = MathF.Abs(effLat);
            float cosEnv = MathF.Cos(absEffRad); // smoothly goes to 0 at the poles

            // Zonal wind: easterly (-), westerly (+), easterly (-)
            float zonalBg = -MathF.Sin(3.0f * absEffRad) * cosEnv * 14.5f;

            // Boost mid-latitude westerlies slightly (since Ferrel/jet stream is stronger than polar easterlies)
            float jetBoost = MathF.Exp(-MathF.Pow((absEffRad - 0.80f) / 0.25f, 2f)) * 5.0f;
            zonalBg += jetBoost;

            // Meridional wind: smooth continuous 3-cell overturning (converges gently toward ITCZ, diverges at 30°)
            float meridBg = -MathF.Sin(3.0f * effLat) * MathF.Cos(effLat) * 1.4f;
            
            // Coriolis + gentle equatorial Rayleigh drag (no hard wall at lat = 0)
            float latAbs = MathF.Abs(lat);
            float eqDrag = 2.0e-5f * MathF.Exp(-MathF.Pow(latAbs / 0.35f, 2f));
            float f = 2.0f * omegaRadPerSec * sinLat;

            int yN = Math.Min(GridHeight - 1, y + 1);
            int yS = Math.Max(0, y - 1);
            for (int x = 0; x < GridWidth; x++)
            {
                int idx = y * GridWidth + x;
                int xE = (x + 1) & (GridWidth - 1);
                int xW = (x - 1 + GridWidth) & (GridWidth - 1);
                // Central-difference pressure gradient (Pa/m)
                float dPdx = (_gridPressureHpa[y * GridWidth + xE] - _gridPressureHpa[y * GridWidth + xW]) * 100.0f / (2.0f * dxMeters);
                float dPdy = (_gridPressureHpa[yN * GridWidth + x] - _gridPressureHpa[yS * GridWidth + x]) * 100.0f / (2.0f * dyMeters);
                float pgfU = -dPdx / AirDensityKgM3;
                float pgfV = -dPdy / AirDensityKgM3;
                bool isOcean = _gridElevation[idx] < 0f;
                float elevKm = MathF.Max(0f, _gridElevation[idx]) * constants.MaxElevationKm;
                float cd = (isOcean ? 2.4e-5f : 5.8e-5f + (elevKm / MathF.Max(1f, constants.MaxElevationKm)) * 4.5e-5f) + eqDrag;
                // Analytical Ekman-geostrophic perturbation: v' = (Cd * pgf - f * (k x pgf)) / (Cd^2 + f^2)
                // Note: k x (pgfU, pgfV) = (-pgfV, pgfU)
                float denom = (cd * cd) + (f * f);
                float uPert = (cd * pgfU + f * pgfV) / denom;
                float vPert = (cd * pgfV - f * pgfU) / denom;
                float pertMag = MathF.Sqrt(uPert * uPert + vPert * vPert);
                if (pertMag > 24.0f)
                {
                    float s = 24.0f / pertMag;
                    uPert *= s;
                    vPert *= s;
                }
                float uTarget = zonalBg + uPert;
                float vTarget = meridBg + vPert;
                // Mountain barrier deflection
                if (!isOcean && elevKm > 0.8f)
                {
                    float gx = _gridSlopeEast[idx];
                    float gy = _gridSlopeNorth[idx];
                    float gLenSq = gx * gx + gy * gy;
                    if (gLenSq > 1e-6f)
                    {
                        float dot = uTarget * gx + vTarget * gy;
                        if (dot > 0f)
                        {
                            float block = Math.Clamp(elevKm / MathF.Max(1f, constants.MaxElevationKm), 0f, 0.72f);
                            uTarget -= (dot / gLenSq) * gx * block;
                            vTarget -= (dot / gLenSq) * gy * block;
                        }
                    }
                }
                float relax = Math.Clamp(dtSeconds * 3.0e-4f, 0.15f, 0.90f);
                float uNew = float.Lerp(_gridWindU[idx], uTarget, relax);
                float vNew = float.Lerp(_gridWindV[idx], vTarget, relax);
                float speed = MathF.Sqrt(uNew * uNew + vNew * vNew);
                if (!float.IsFinite(speed))
                {
                    uNew = zonalBg;
                    vNew = meridBg;
                }
                else if (speed > 42.0f)
                {
                    float s = 42.0f / speed;
                    uNew *= s;
                    vNew *= s;
                }
                _gridWindU[idx] = uNew;
                _gridWindV[idx] = vNew;
            }
        });
        // -------------------------------------------------------------------------
        // PASS 2: Semi-Lagrangian Backtracing (Vapor, Cloud Water, Pressure, Vorticity)
        // -------------------------------------------------------------------------
        Parallel.For(0, GridHeight, y =>
        {
            float lat = _gridLat[y];
            float cosLat = _gridCosLat[y];
            float invRadius = 1.0f / planetRadiusMeters;
            for (int x = 0; x < GridWidth; x++)
            {
                int idx = y * GridWidth + x;
                // Midpoint (RK2) semi-Lagrangian backtrace along sphere surface
                float u0 = _gridWindU[idx];
                float v0 = _gridWindV[idx];
                float halfDt = 0.5f * dtSeconds;
                float midLat = Math.Clamp(lat - (v0 * halfDt) * invRadius, -1.555f, 1.555f);
                float midCos = MathF.Max(0.08f, MathF.Cos(midLat));
                float midLon = _gridLon[x] - (u0 * halfDt) * invRadius / midCos;
                float midU = SampleGridBilinear(_gridWindU, midLon, midLat);
                float midV = SampleGridBilinear(_gridWindV, midLon, midLat);
                float depLat = lat - (midV * dtSeconds) * invRadius;
                float depLon = _gridLon[x] - (midU * dtSeconds) * invRadius / MathF.Max(0.08f, cosLat);
                // Reflect cleanly across poles if trajectory crosses +-90 deg
                if (depLat > MathF.PI * 0.5f)
                {
                    depLat = MathF.PI - depLat;
                    depLon += MathF.PI;
                }
                else if (depLat < -MathF.PI * 0.5f)
                {
                    depLat = -MathF.PI - depLat;
                    depLon += MathF.PI;
                }
                _advVapor[idx] = SampleGridBilinear(_gridVaporKgM2, depLon, depLat);
                _advCloud[idx] = SampleGridBilinear(_gridCloudWaterKgM2, depLon, depLat);
                _advPressure[idx] = SampleGridBilinear(_gridPressureHpa, depLon, depLat);
                _advVorticity[idx] = SampleGridBilinear(_gridVorticity, depLon, depLat);
            }
        });
        // -------------------------------------------------------------------------
        // PASS 3: Baroclinic Vorticity, Thermodynamics, Evaporation, Condensation & Rain
        // -------------------------------------------------------------------------
        Parallel.For(0, GridHeight, y =>
        {
            float lat = _gridLat[y];
            float cosLat = _gridCosLat[y];
            float sinLat = _gridSinLat[y];
            float dxMeters = MathF.Max(5000f, planetRadiusMeters * cosLat * dLonRad);
            // Planetary Rossby beta parameter
            float beta = (2.0f * omegaRadPerSec * cosLat) / planetRadiusMeters;
            // Smooth transition across the equator
            float hemiSign = MathF.Tanh(lat * 6.0f);
            int yN = Math.Min(GridHeight - 1, y + 1);
            int yS = Math.Max(0, y - 1);
            for (int x = 0; x < GridWidth; x++)
            {
                int idx = y * GridWidth + x;
                int xE = (x + 1) & (GridWidth - 1);
                int xW = (x - 1 + GridWidth) & (GridWidth - 1);
                float u = _gridWindU[idx];
                float v = _gridWindV[idx];
                float windSpeedMps = MathF.Sqrt(u * u + v * v);
                // Horizontal wind divergence on spherical grid: div(V) = (du/dx + dv/dy - v*tan(lat)/R)
                float dudx = (_gridWindU[y * GridWidth + xE] - _gridWindU[y * GridWidth + xW]) / (2.0f * dxMeters);
                float dvdy = (_gridWindV[yN * GridWidth + x] - _gridWindV[yS * GridWidth + x]) / (2.0f * dyMeters);
                float metricTerm = (v * (sinLat / cosLat)) / planetRadiusMeters;
                float divV = dudx + dvdy - metricTerm;
                // 1. Seasonal + Diurnal Temperature (C)
                float seasonalTemp = _gridBaseTempC[idx] + _gridSeasonAmpC[idx] * seasonPhase * hemiSign;
                float sunDot = Vector3.Dot(_gridUnitDir[idx], CurrentSunDirection);
                bool isOcean = _gridElevation[idx] < 0f;
                float clearSky = 1.0f - (_gridCloudCover[idx] * 0.65f);
                float diurnalOffset = sunDot * (constants.DiurnalTempSwingC * 0.5f) * clearSky * (isOcean ? 0.22f : 1.0f);
                float tempC = seasonalTemp + diurnalOffset;
                _gridTempC[idx] = tempC;
                // 2. Baroclinic Vorticity & Cyclone Evolution
                float dTdy = (_gridTempC[yN * GridWidth + x] - _gridTempC[yS * GridWidth + x]) / (2.0f * dyMeters);
                float baroclinicSource = -hemiSign * dTdy * 3.8e-8f * MathF.Sin(2.0f * MathF.Abs(lat));

                float f = 2.0f * omegaRadPerSec * sinLat;
                float dzetaDt = -beta * v - f * divV * 0.35f + baroclinicSource - _advVorticity[idx] * 8.0e-6f;
                float zeta = Math.Clamp(_advVorticity[idx] + dzetaDt * dtSeconds, -9.0e-5f, 9.0e-5f);
                _gridVorticity[idx] = zeta;

                // Geostrophic pressure anomaly coupled to relative vorticity (strong spiraling cyclones break up zonal bands)
                float vortPressureAnomalyHpa = -(zeta * hemiSign) * 4.2e5f;
                float zonalPressBelt = 1013.25f
                    - 3.5f * MathF.Exp(-MathF.Pow((lat - solarDeclinationRad * 0.4f) / 0.22f, 2f))
                    + 4.0f * MathF.Exp(-MathF.Pow((MathF.Abs(lat) - 0.48f) / 0.20f, 2f))
                    - 3.5f * MathF.Exp(-MathF.Pow((MathF.Abs(lat) - 0.98f) / 0.24f, 2f));
                float targetP = zonalPressBelt + vortPressureAnomalyHpa;
                float newP = float.Lerp(_advPressure[idx], targetP, Math.Clamp(dtHours * 0.18f, 0.02f, 0.65f));
                _gridPressureHpa[idx] = Math.Clamp(newP, 978.0f, 1036.0f);
                // 3. Bulk Aerodynamic Evaporation (Ocean equilibrium ~78% RH)
                float satVaporKgM2 = ComputeSaturationColumnKgM2(tempC, _gridPressureHpa[idx]);
                float qSat = satVaporKgM2 / (AirDensityKgM3 * VaporScaleHeightM);
                float incomingVapor = _advVapor[idx];
                float qAir = incomingVapor / (AirDensityKgM3 * VaporScaleHeightM);
                float qDeficit = MathF.Max(0f, qSat * 0.78f - qAir);
                if (isOcean)
                {
                    float evapRate = AirDensityKgM3 * BulkTransferCoeffOcean * MathF.Max(1.5f, windSpeedMps) * qDeficit;
                    incomingVapor += evapRate * dtSeconds;
                }
                else if (_gridWetness[idx] > 0.01f)
                {
                    float evapRate = AirDensityKgM3 * (BulkTransferCoeffOcean * 0.65f * _gridWetness[idx]) * MathF.Max(1.0f, windSpeedMps) * qDeficit;
                    float evapKgM2 = evapRate * dtSeconds;
                    incomingVapor += evapKgM2;
                    _gridWetness[idx] = MathF.Max(0f, _gridWetness[idx] - evapKgM2 * 0.02f);
                }
                // 4. Continuity Vertical Lift + Orographic Slope Lift + Cyclonic Uplift
                float dynamicLiftKm = Math.Clamp((-divV * AtmosphericScaleHeightM * 400.0f) / 1000.0f, -0.35f, 0.45f);
                float slopeGrade = constants.MaxElevationKm / MathF.Max(1f, constants.PhysicalRadiusKm);
                float orographicLiftKm = !isOcean
                    ? Math.Clamp((u * _gridSlopeEast[idx] + v * _gridSlopeNorth[idx]) * slopeGrade * 6500.0f / 1000.0f, -0.55f, 1.85f)
                    : 0f;
                float cycloneLiftKm = (1013.25f - _gridPressureHpa[idx]) * 0.036f;
                float netLiftKm = dynamicLiftKm + orographicLiftKm + cycloneLiftKm;

                // Blend from dry (9.8 C/km) to moist (6.0 C/km) adiabatic lapse rate when clouds are present
                float effLapse = float.Lerp(DryAdiabaticLapseCPerKm, MoistAdiabaticLapseCPerKm, _gridCloudCover[idx]);
                float parcelTempC = tempC - netLiftKm * effLapse;
                float parcelSatKgM2 = ComputeSaturationColumnKgM2(parcelTempC, _gridPressureHpa[idx]);
                // 5. Saturation Adjustment (Condensation & Sub-cloud Evaporation)
                float excessVapor = incomingVapor - parcelSatKgM2;
                float cloudWater = _advCloud[idx];
                if (excessVapor > 0f)
                {
                    float condensed = excessVapor * 0.85f;
                    incomingVapor -= condensed;
                    cloudWater += condensed;
                }
                else if (cloudWater > 0f)
                {
                    float subSatRatio = Math.Clamp((-excessVapor) / MathF.Max(1f, parcelSatKgM2), 0f, 1f);
                    float evapCloud = MathF.Min(cloudWater, cloudWater * subSatRatio * Math.Clamp(0.07f * dtHours, 0f, 0.45f));
                    cloudWater -= evapCloud;
                    incomingVapor += evapCloud;
                }
                // 6. Kessler (1969) Droplet Autoconversion to Rain / Snow
                float precipMmHr = 0f;
                if (cloudWater > KesslerThresholdKgM2)
                {
                    float excessCloud = cloudWater - KesslerThresholdKgM2;
                    float iceBoost = parcelTempC < 0f ? 1.5f : 1.0f;
                    float falloutFrac = 1.0f - MathF.Exp(-KesslerAutoconversionRatePerSec * iceBoost * dtSeconds);
                    float falloutKgM2 = excessCloud * falloutFrac;
                    cloudWater -= falloutKgM2;
                    precipMmHr = falloutKgM2 / MathF.Max(0.01f, dtHours);
                }
                _gridPrecipMmHr[idx] = precipMmHr;
                _gridPrecipRate[idx] = Math.Clamp(precipMmHr / 6.0f, 0f, 1f);
                if (precipMmHr > 0.15f)
                {
                    if (tempC <= 0.0f)
                    {
                        if (!isOcean)
                            _gridSnowpack[idx] = MathF.Min(3.0f, _gridSnowpack[idx] + (precipMmHr * 0.001f) * dtHours * 10f);
                    }
                    else if (!isOcean)
                    {
                        _gridWetness[idx] = MathF.Min(1.0f, _gridWetness[idx] + (precipMmHr * 0.02f) * dtHours);
                    }
                }
                if (!isOcean && _gridSnowpack[idx] > 0f && tempC > 0.5f)
                {
                    float melt = MathF.Min(_gridSnowpack[idx], (tempC * 0.002f) * dtHours);
                    _gridSnowpack[idx] -= melt;
                    _gridWetness[idx] = MathF.Min(1.0f, _gridWetness[idx] + melt * 4.0f);
                }
                _gridVaporKgM2[idx] = Math.Clamp(incomingVapor, 0.2f, 85.0f);
                _gridCloudWaterKgM2[idx] = Math.Clamp(cloudWater, 0.0f, 4.0f);
                // 7. Two-Stream Radiative Cloud Albedo
                float opticalDepth = (1.5f * _gridCloudWaterKgM2[idx]) / (WaterDensityKgM3 * CloudDropletRadiusM);
                _gridCloudCover[idx] = Math.Clamp(opticalDepth / (opticalDepth + 20.0f), 0.0f, 1.0f);
            }
        });
        // -------------------------------------------------------------------------
        // PASS 4: Project 512x256 Grid Smoothly Back Onto Icosphere Faces & Telemetry
        // -------------------------------------------------------------------------
        // Smooth out single-cell checkerboard noise in cloud cover & vorticity
        // Smooth out single-cell checkerboard noise & equatorial wind shear
        float[] smoothedCloud = new float[GridCount];
        float[] smoothedVort = new float[GridCount];
        float[] smoothedU = new float[GridCount];
        float[] smoothedV = new float[GridCount];

        for (int y = 0; y < GridHeight; y++)
        {
            int yN = Math.Min(GridHeight - 1, y + 1);
            int yS = Math.Max(0, y - 1);
            for (int x = 0; x < GridWidth; x++)
            {
                int xE = (x + 1) & (GridWidth - 1);
                int xW = (x - 1 + GridWidth) & (GridWidth - 1);
                int idx = y * GridWidth + x;

                float cAvg = (_gridCloudCover[y * GridWidth + xE] + _gridCloudCover[y * GridWidth + xW] +
                              _gridCloudCover[yN * GridWidth + x] + _gridCloudCover[yS * GridWidth + x]) * 0.25f;
                float vAvg = (_gridVorticity[y * GridWidth + xE] + _gridVorticity[y * GridWidth + xW] +
                              _gridVorticity[yN * GridWidth + x] + _gridVorticity[yS * GridWidth + x]) * 0.25f;
                float uWindAvg = (_gridWindU[y * GridWidth + xE] + _gridWindU[y * GridWidth + xW] +
                                  _gridWindU[yN * GridWidth + x] + _gridWindU[yS * GridWidth + x]) * 0.25f;
                float vWindAvg = (_gridWindV[y * GridWidth + xE] + _gridWindV[y * GridWidth + xW] +
                                  _gridWindV[yN * GridWidth + x] + _gridWindV[yS * GridWidth + x]) * 0.25f;

                smoothedCloud[idx] = float.Lerp(_gridCloudCover[idx], cAvg, 0.50f);
                smoothedVort[idx] = float.Lerp(_gridVorticity[idx], vAvg, 0.25f);
                smoothedU[idx] = float.Lerp(_gridWindU[idx], uWindAvg, 0.50f);
                smoothedV[idx] = float.Lerp(_gridWindV[idx], vWindAvg, 0.50f);
            }
        }

        Array.Copy(smoothedCloud, _gridCloudCover, GridCount);
        Array.Copy(smoothedVort, _gridVorticity, GridCount);
        Array.Copy(smoothedU, _gridWindU, GridCount);
        Array.Copy(smoothedV, _gridWindV, GridCount);

        ProjectGridToFaces(mesh); LastTickMs = sw.Elapsed.TotalMilliseconds;
    }
    private void BuildSphericalGridGeometry()
    {
        for (int x = 0; x < GridWidth; x++)
        {
            _gridLon[x] = -MathF.PI + ((x + 0.5f) / GridWidth) * (2.0f * MathF.PI);
        }
        for (int y = 0; y < GridHeight; y++)
        {
            float lat = -MathF.PI * 0.5f + ((y + 0.5f) / GridHeight) * MathF.PI;
            _gridLat[y] = lat;
            _gridCosLat[y] = MathF.Max(0.02f, MathF.Cos(lat));
            _gridSinLat[y] = MathF.Sin(lat);
        }
        for (int y = 0; y < GridHeight; y++)
        {
            float cosLat = MathF.Cos(_gridLat[y]);
            float sinLat = _gridSinLat[y];
            for (int x = 0; x < GridWidth; x++)
            {
                int idx = y * GridWidth + x;
                float lon = _gridLon[x];
                Vector3 dir = new(cosLat * MathF.Cos(lon), sinLat, cosLat * MathF.Sin(lon));
                _gridUnitDir[idx] = dir;
                Vector3 east = new(-MathF.Sin(lon), 0f, MathF.Cos(lon));
                _gridEast[idx] = east;
                _gridNorth[idx] = Vector3.Cross(east, dir); // was Cross(dir, east)
            }
        }
    }
    private void BakeTerrainOntoGrid(PlanetMesh mesh, PlanetClimateBaseline climate)
    {
        // Precompute each icosphere face's spherical (u, v) coordinates
        for (int i = 0; i < NumFaces; i++)
        {
            Vector3 c = Vector3.Normalize(new Vector3(
            mesh.Centroids[i * 3 + 0],
            mesh.Centroids[i * 3 + 1],
            mesh.Centroids[i * 3 + 2]));
            float lat = MathF.Asin(Math.Clamp(c.Y, -1f, 1f));
            float lon = MathF.Atan2(c.Z, c.X);
            _faceGridU[i] = ((lon + MathF.PI) / (2.0f * MathF.PI)) * GridWidth - 0.5f;
            _faceGridV[i] = ((lat + MathF.PI * 0.5f) / MathF.PI) * GridHeight - 0.5f;
        }
        // Splat face elevation & climate curves onto the 512x256 grid
        float[] weightSum = new float[GridCount];
        Array.Clear(_gridElevation);
        Array.Clear(_gridBaseTempC);
        Array.Clear(_gridSeasonAmpC);
        for (int i = 0; i < NumFaces; i++)
        {
            int gx = ((int)MathF.Round(_faceGridU[i]) % GridWidth + GridWidth) % GridWidth;
            int gy = Math.Clamp((int)MathF.Round(_faceGridV[i]), 0, GridHeight - 1);
            int idx = gy * GridWidth + gx;
            _gridElevation[idx] += mesh.FaceElevation[i];
            _gridBaseTempC[idx] += climate.MeanAnnualTempC[i];
            _gridSeasonAmpC[idx] += climate.SeasonalTempAmplitudeC[i];
            weightSum[idx] += 1.0f;
        }
        // Fill any empty cells via nearest-neighbor diffusion passes
        for (int idx = 0; idx < GridCount; idx++)
        {
            if (weightSum[idx] > 0f)
            {
                _gridElevation[idx] /= weightSum[idx];
                _gridBaseTempC[idx] /= weightSum[idx];
                _gridSeasonAmpC[idx] /= weightSum[idx];
            }
        }
        for (int pass = 0; pass < 4; pass++)
        {
            for (int y = 0; y < GridHeight; y++)
            {
                int yN = Math.Min(GridHeight - 1, y + 1);
                int yS = Math.Max(0, y - 1);
                for (int x = 0; x < GridWidth; x++)
                {
                    int idx = y * GridWidth + x;
                    if (weightSum[idx] > 0f) continue;
                    int xE = (x + 1) & (GridWidth - 1);
                    int xW = (x - 1 + GridWidth) & (GridWidth - 1);
                    int[] neighbors = [y * GridWidth + xE, y * GridWidth + xW, yN * GridWidth + x, yS * GridWidth + x];
                    float eSum = 0f, tSum = 0f, aSum = 0f, wCount = 0f;
                    foreach (int n in neighbors)
                    {
                        if (weightSum[n] > 0f)
                        {
                            eSum += _gridElevation[n];
                            tSum += _gridBaseTempC[n];
                            aSum += _gridSeasonAmpC[n];
                            wCount += 1f;
                        }
                    }
                    if (wCount > 0f)
                    {
                        _gridElevation[idx] = eSum / wCount;
                        _gridBaseTempC[idx] = tSum / wCount;
                        _gridSeasonAmpC[idx] = aSum / wCount;
                        weightSum[idx] = 1f;
                    }
                }
            }
        }
        // Precompute terrain slope gradients (east/north) for orographic lift
        for (int y = 0; y < GridHeight; y++)
        {
            int yN = Math.Min(GridHeight - 1, y + 1);
            int yS = Math.Max(0, y - 1);
            for (int x = 0; x < GridWidth; x++)
            {
                int idx = y * GridWidth + x;
                int xE = (x + 1) & (GridWidth - 1);
                int xW = (x - 1 + GridWidth) & (GridWidth - 1);
                _gridSlopeEast[idx] = (_gridElevation[y * GridWidth + xE] - _gridElevation[y * GridWidth + xW]) * 0.5f;
                _gridSlopeNorth[idx] = (_gridElevation[yN * GridWidth + x] - _gridElevation[yS * GridWidth + x]) * 0.5f;
            }
        }
    }
    private void ResetGridState(SimConstants constants)
    {
        var rng = new Random(constants.RandomSeed);
        // Seed initial Rossby wave eddies so cyclones immediately spin up organically
        float phase1 = (float)(rng.NextDouble() * Math.PI * 2.0);
        float phase2 = (float)(rng.NextDouble() * Math.PI * 2.0);
        for (int y = 0; y < GridHeight; y++)
        {
            float lat = _gridLat[y];
            float absLat = MathF.Abs(lat);
            float midLatWaveEnv = MathF.Exp(-MathF.Pow((absLat - 0.82f) / 0.28f, 2f));
            for (int x = 0; x < GridWidth; x++)
            {
                int idx = y * GridWidth + x;
                float lon = _gridLon[x];
                bool isOcean = _gridElevation[idx] < 0f;
                float eddy = (MathF.Sin(2f * lon + phase1) * 0.4f + MathF.Cos(3f * lon - phase2) * 0.3f) * midLatWaveEnv;
                _gridVorticity[idx] = eddy * 0.8e-5f;
                _gridPressureHpa[idx] = 1013.25f - eddy * 2.5f; float tempC = _gridBaseTempC[idx];
                _gridTempC[idx] = tempC;
                float sat = ComputeSaturationColumnKgM2(tempC, _gridPressureHpa[idx]);
                float initRh = isOcean ? 0.76f : 0.45f;
                _gridVaporKgM2[idx] = sat * initRh;
                _gridCloudWaterKgM2[idx] = eddy > 0.6f ? 0.35f : 0f;
                _gridCloudCover[idx] = _gridCloudWaterKgM2[idx] > 0f ? 0.45f : 0f;
                _gridPrecipMmHr[idx] = 0f;
                _gridPrecipRate[idx] = 0f;
                _gridSnowpack[idx] = (!isOcean && tempC < -2f) ? Math.Clamp((-tempC) * 0.04f, 0f, 1.0f) : 0f;
                _gridWetness[idx] = isOcean ? 1.0f : 0.3f;
                _gridWindU[idx] = 0f;
                _gridWindV[idx] = 0f;
            }
        }
    }
    private void ProjectGridToFaces(PlanetMesh mesh)
    {
        int rainFaces = 0;
        int snowFaces = 0;
        float minP = float.PositiveInfinity;
        float maxP = float.NegativeInfinity;
        float maxW = 0f;
        Parallel.For(0, NumFaces, i =>
        {
            float u = _faceGridU[i];
            float v = _faceGridV[i];
            float temp = SampleGridUV(_gridTempC, u, v);
            float press = SampleGridUV(_gridPressureHpa, u, v);
            float vapor = SampleGridUV(_gridVaporKgM2, u, v);
            float cWater = SampleGridUV(_gridCloudWaterKgM2, u, v);
            float cCover = SampleGridUV(_gridCloudCover, u, v);
            float pMmHr = SampleGridUV(_gridPrecipMmHr, u, v);
            float pRate = SampleGridUV(_gridPrecipRate, u, v);
            float snow = SampleGridUV(_gridSnowpack, u, v);
            float wet = SampleGridUV(_gridWetness, u, v);
            float wU = SampleGridUV(_gridWindU, u, v);
            float wV = SampleGridUV(_gridWindV, u, v);
            TemperatureC[i] = temp;
            AirPressureHpa[i] = press;
            AirMoistureKgM2[i] = vapor;
            CloudWaterKgM2[i] = cWater;
            CloudCover[i] = cCover;
            PrecipitationMmHr[i] = pMmHr;
            PrecipitationRate[i] = pRate;
            SnowpackDepth[i] = snow;
            SurfaceWetness[i] = wet;
            // Convert grid (wU, wV) into 3D tangent vector on the sphere
            int gx = ((int)MathF.Round(u) % GridWidth + GridWidth) % GridWidth;
            int gy = Math.Clamp((int)MathF.Round(v), 0, GridHeight - 1);
            int gIdx = gy * GridWidth + gx;
            Vector3 wind3D = _gridEast[gIdx] * wU + _gridNorth[gIdx] * wV;
            CurrentWind[i] = wind3D;
            if (pMmHr > 0.15f)
            {
                if (temp <= 0.0f)
                {
                    IsSnowing[i] = true;
                    Interlocked.Increment(ref snowFaces);
                }
                else
                {
                    IsSnowing[i] = false;
                    Interlocked.Increment(ref rainFaces);
                }
            }
            else
            {
                IsSnowing[i] = false;
            }
        });
        for (int idx = 0; idx < GridCount; idx++)
        {
            float p = _gridPressureHpa[idx];
            if (p < minP) minP = p;
            if (p > maxP) maxP = p;
            float w = MathF.Sqrt(_gridWindU[idx] * _gridWindU[idx] + _gridWindV[idx] * _gridWindV[idx]);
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
    }

    /// <summary>
    /// Packs the 512x256 weather grid into a contiguous float[] buffer (R=CloudCover, G=PrecipRate, B=WindU, A=WindV)
    /// for direct GPU RGBA16F/RGBA32F texture upload with hardware bilinear filtering.
    /// </summary>
    public void FillWeatherTextureBuffer(float[] rgbaBuffer)
    {
        for (int i = 0; i < GridCount; i++)
        {
            int o = i * 4;
            rgbaBuffer[o + 0] = _gridCloudCover[i];
            rgbaBuffer[o + 1] = _gridPrecipRate[i];
            rgbaBuffer[o + 2] = _gridWindU[i];
            rgbaBuffer[o + 3] = _gridWindV[i];
        }
    }

    private static float SampleGridBilinear(float[] field, float lonRad, float latRad)
    {
        float u = ((lonRad + MathF.PI) / (2.0f * MathF.PI)) * GridWidth - 0.5f;
        float v = ((latRad + MathF.PI * 0.5f) / MathF.PI) * GridHeight - 0.5f;
        return SampleGridUV(field, u, v);
    }
    private static float SampleGridUV(float[] field, float u, float v)
    {
        int x0 = (int)MathF.Floor(u);
        int y0 = (int)MathF.Floor(v);
        float fx = u - x0;
        float fy = v - y0;
        int ix0 = (x0 % GridWidth + GridWidth) % GridWidth;
        int ix1 = (ix0 + 1) & (GridWidth - 1);
        int iy0 = Math.Clamp(y0, 0, GridHeight - 1);
        int iy1 = Math.Clamp(y0 + 1, 0, GridHeight - 1);
        float v00 = field[iy0 * GridWidth + ix0];
        float v10 = field[iy0 * GridWidth + ix1];
        float v01 = field[iy1 * GridWidth + ix0];
        float v11 = field[iy1 * GridWidth + ix1];
        float top = v00 + (v10 - v00) * fx;
        float bot = v01 + (v11 - v01) * fx;
        return top + (bot - top) * fy;
    }
    private static float ComputeSaturationColumnKgM2(float tempC, float pressureHpa)
    {
        float esHpa = 6.112f * MathF.Exp((17.67f * tempC) / (tempC + 243.5f));
        float tempK = MathF.Max(180f, tempC + 273.15f);
        float rhoVaporSat = (0.622f * (esHpa * 100.0f)) / (287.05f * tempK);
        float pressureFactor = 1013.25f / MathF.Max(500f, pressureHpa);
        return Math.Clamp(rhoVaporSat * VaporScaleHeightM * pressureFactor, 0.5f, 90.0f);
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