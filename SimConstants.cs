using System.Numerics;

namespace PlanetGeneratorCSharp;

public class SimConstants
{
    public int RandomSeed { get; set; } = 12345;

    public const float GoldenRatio = 1.618033988749895f;

    public float Radius { get; set; } = 63.70f;
    public int TessellationLevel { get; set; } = 6;
    public Vector3 SurfaceBrush { get; set; } = new(0f, 0f, 1f); // 0x0000FF

    public int NumOfPlates { get; set; } = 15;
    public bool GrowFullPlates { get; set; } = true;
    public bool ShowDebugLines { get; set; } = true;
    public bool Wireframe { get; set; } = false;

    // Camera & Scene
    public Vector3 Origin { get; } = Vector3.Zero;
    public float CameraNearPlane { get; } = 0.1f;
    public float CameraFarPlane { get; } = 1000.0f;
    public float CameraFOV { get; } = 45.0f;
    public Vector3 CameraStartPosition { get; } = new(0f, 0f, 150.0f);

    // Lighting & Shader
    public Vector3 AmbientLightColor { get; set; } = new(0.03f, 0.04f, 0.07f); // Deep dark-blue space ambient
    public float SunLightIntensity { get; set; } = 1.25f;                      // Crisp sunlit contrast
    public Vector3 SunLightColor { get; set; } = new(1.0f, 1.0f, 1.0f);
    public Vector3 SunLightPosition { get; set; } = new(100.0f, 0.0f, 100.0f);
    public Vector3 EmissiveColor { get; set; } = new(0.15f, 0.15f, 0.15f);
    public float EmissiveScale { get; set; } = 0.0f;
    public float PlanetOpacity { get; set; } = 0.99f; // Original shader used 0.3

    // --- View & Debug Visualization ---
    public enum PlanetViewMode
    {
        Geology,
        Biomes,
        Precipitation,
        Temperature,
        Plates
    }
    public bool ShowCrustView { get; set; } = true;
    public PlanetViewMode ViewMode { get; set; } = PlanetViewMode.Biomes;
    public bool ShowWindVectors { get; set; } = false;
    public bool DrawFaultLines { get; set; } = false;
    public float DebugSurfaceOffset { get; set; } = 1.003f;

    // --- TectonicPlate Seeding & Growth ---
    public float SeedJitterFactor { get; set; } = 0.35f;
    public float MinPlateGrowthWeight { get; set; } = 0.15f;
    public float ContinentalPlateRatio { get; set; } = 0.35f;

    // --- Hybrid Crust & 3D Noise ---
    public float ContinentalFraction { get; set; } = 0.30f;
    public float ContinentalPlateBias { get; set; } = 0.32f;
    public float OceanicPlateBias { get; set; } = -0.25f;
    public float DomainWarpFrequency { get; set; } = 1.8f;
    public float DomainWarpStrength { get; set; } = 0.35f;
    public int DomainWarpOctaves { get; set; } = 3;
    public float ContinentNoiseFrequency { get; set; } = 2.2f;
    public int ContinentNoiseOctaves { get; set; } = 5;
    public float InteriorLandReliefScale { get; set; } = 0.25f;
    public float OceanDepthScale { get; set; } = 0.85f;

    // --- Kinematics & Tectonic Orogeny ---
    public float MinAngularSpeed { get; set; } = 0.20f;
    public float MaxAngularSpeed { get; set; } = 1.00f;
    public float ConvergenceThreshold { get; set; } = 0.35f;
    public int OrogenyPropagationSteps { get; set; } = 6;
    public float OrogenyIntensityScale { get; set; } = 0.25f;
    public float ContinentCollisionUplift { get; set; } = 0.95f;
    public float SubductionMountainUplift { get; set; } = 0.85f;
    public float SubductionTrenchDepth { get; set; } = -0.55f;
    public float IslandArcUplift { get; set; } = 0.55f;
    public float IslandArcTrenchDepth { get; set; } = -0.45f;
    public float MidOceanRidgeUplift { get; set; } = 0.40f;
    public float ContinentalRiftDepth { get; set; } = -0.35f;

    // --- Geological Time Simulation ---
    public int SimulationSteps { get; set; } = 40;
    public float TimeStepMyr { get; set; } = 1.0f; // Millions of years per step
    public float SlabPullStrength { get; set; } = 0.08f;
    public float CollisionDragStrength { get; set; } = 0.25f;
    public float MantleDamping { get; set; } = 0.96f;
    public float ErosionRate { get; set; } = 0.035f;
    public float SeafloorCoolingRate { get; set; } = 0.012f;

    // --- 3D Vertex Elevation Displacement ---
    public bool EnableVertexDisplacement { get; set; } = true;
    public float ElevationDisplacementScale { get; set; } = 3.8f; // Up from 1.8f so ridges catch sunlight

    // --- Climate & Environment Baseline (Phase 1) ---
    public float AxialTiltDegrees { get; set; } = 23.5f;
    public float EquatorSeaLevelTempC { get; set; } = 30.0f;
    public float PoleSeaLevelTempC { get; set; } = -18.0f;
    public float ElevationLapseRateC { get; set; } = 38.0f; // °C drop from sea level (0.0) to max peak (1.0)
    public float OceanThermalModeration { get; set; } = 0.45f; // Reduces seasonal swing near oceans
    public float BaseSeasonalSwingC { get; set; } = 24.0f; // Mid-latitude continental summer-to-winter swing

    public float PrevailingWindStrength { get; set; } = 1.0f;
    public float OrographicLiftStrength { get; set; } = 2.4f; // Windward mountain rainfall boost
    public float RainShadowStrength { get; set; } = 0.75f; // Leeward drying behind mountain barriers
    public float EvaporationRate { get; set; } = 0.14f; // Ocean moisture pickup per propagation step
    public int MoistureAdvectionSteps { get; set; } = 28; // How far moist ocean air penetrates inland

    public float RiverFlowThreshold { get; set; } = 18.0f; // Accumulated runoff needed to form a visible river

    // --- Runtime LOD Weather Engine (Phase 2) ---
    public bool RunWeatherSimulation { get; set; } = true;
    public bool GlobalOrbitalWeatherMode { get; set; } = true; // True = simulate whole planet; False = LOD rings around focus
    public float WeatherTimeScale { get; set; } = 1.0f; // Simulated in-game hours per real second
    public float Lod0RadiusDegrees { get; set; } = 18.0f; // Full per-tick local physics radius
    public float Lod1RadiusDegrees { get; set; } = 55.0f; // Amortized regional storm advection radius

    public float DiurnalTempSwingC { get; set; } = 9.0f; // Day-to-night temperature swing on clear land
    public float CloudCondensationThreshold { get; set; } = 0.64f; // Relative humidity threshold where clouds form
    public float PrecipitationThreshold { get; set; } = 0.78f; // Cloud density threshold where rain/snow falls
    public float WindTurbulenceStrength { get; set; } = 0.25f; // Local gust & storm swirl intensity
    public float SnowAccumulationRate { get; set; } = 0.04f; // Snowpack buildup per hour below 0°C
    public float SnowMeltRate { get; set; } = 0.03f; // Snowpack melt per hour above 0°C

    // --- Cloud Layer & Dynamic Surface Rendering ---
    public bool RenderClouds { get; set; } = true;
    public float CloudAltitudeOffset { get; set; } = 1.6f; // Height above max mountain peak
    public float CloudOpacity { get; set; } = 0.85f;
    public bool RenderDynamicSnowAndWater { get; set; } = true;

    // --- Physical Planetary SI Constants ---
    public float PhysicalRadiusKm { get; set; } = 6371.0f;      // 1 render unit (63.70) = 100 km
    public float MaxElevationKm { get; set; } = 8.85f;          // Elevation 1.0 = 8.85 km (Everest scale)
    public float RotationPeriodHours { get; set; } = 24.0f;     // Sets exact Coriolis angular rate Omega
    public float SolarConstantWm2 { get; set; } = 1361.0f;      // Top-of-atmosphere solar irradiance (W/m^2)

}
