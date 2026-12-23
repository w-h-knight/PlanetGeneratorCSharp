
Procedural Planet Generator & LOD Weather Engine (.NET 10 / Silk.NET / OpenGL)

A data-oriented procedural planet generator and real-time Level-of-Detail (LOD) weather simulation built in C# (.NET 10) using Silk.NET (OpenGL 3.3 Core) and Dear ImGui (ImGui.NET).
The engine generates geologically plausible worlds from tectonic plate kinematics, bakes a static planetary climatology and hydrology baseline, and executes an incremental runtime weather simulation with 3D cloud rendering, seasonal snowpack, and dynamic river swell.

1. Tech Stack & Project Structure

• Runtime: .NET 10 (net10.0)
• Graphics & Windowing: Silk.NET.Windowing, Silk.NET.OpenGL, Silk.NET.Input
• UI Overlay: Silk.NET.OpenGL.Extensions.ImGui (ImGuiNET)

Core Source Files


File	Responsibility
Program.cs	Application entry point, OpenGL VAO/VBO management, render loop, window/DPI resize handling, and ImGui control panel.
SimConstants.cs	Centralized configuration object holding all tunable seed, mesh, tectonic, climate, LOD weather, and rendering parameters.
PlanetMesh.cs	Subdivided icosphere mesh generator, O(N) spatial edge adjacency builder, per-vertex color/normal smoothing, 3D elevation displacement, dynamic weather color overlay, and concentric cloud shell builder.
TectonicPlate.cs	Data model for a tectonic plate (Index, DominantCrust, GrowthWeight, AngularVelocity, Faces, Boundaries, NeighborPlates).
TectonicPlateGenerator.cs	Fibonacci-sphere plate seeding, weighted flood-fill growth, hybrid 3D fBm crust generation, multi-step geological simulation, and fault-line emission.
PlanetClimateBaseline.cs	Static world-gen climate & hydrology solver (latitude, slope/aspect, coast distance, seasonal temperature curves, 3-cell prevailing winds, orographic rain shadows, downhill river routing, and emergent biomes).
WeatherSimulationEngine.cs	Dynamic runtime weather engine operating on spatial LOD rings (LOD 0, LOD 1, LOD 2) around a 3D focus direction.
Shaders.cs	OpenGL 3.3 GLSL vertex and fragment shaders for the lit planet surface (HSV lighting model), unlit debug lines, and procedural 3D fBm cloud shell.
OrbitCamera.cs	Spherical orbit, pan, zoom, and auto-rotate camera controller with ImGui mouse-capture awareness.
DebugGeometryBuilder.cs	Line-segment vertex buffer builder for seed markers and color-coded tectonic fault lines.

Core Source FilesExport to Sheets

2. Generation & Simulation Pipeline

When Program.RebuildPlanet() runs, the world is constructed in six deterministic stages seeded from SimConstants.RandomSeed:

Stage 1: Icosphere Mesh & O(N) Adjacency (PlanetMesh.Build)

• Subdivides a 20-face regular icosahedron TessellationLevel times (NumFaces = 20 * 4^level, e.g., 81,920 triangles at level 6) and projects vertices onto a sphere of radius Radius.
• Builds the triangle neighbor graph (AdjacentFaces) in O(N) time using a quantized 3D edge-pair spatial hash map.

Stage 2: Tectonic Plate Seeding & Weighted Growth (TectonicPlateGenerator.CreatePlates)

• Jittered Fibonacci Spiral (PickPlatePositions): Distributes NumOfPlates seed points evenly from pole to pole without hemisphere clustering, adding bounded angular jitter (SeedJitterFactor).
• Power-Law Size Distribution: Assigns each plate a GrowthWeight in [MinPlateGrowthWeight, 1.0] using a squared random distribution, producing a realistic mix of large major plates and smaller microplates during round-robin flood fill.
• Rigid-Body Kinematics: Assigns each plate a 3D AngularVelocity vector (omega), where linear surface velocity at point p is v = Cross(omega, p).

Stage 3: Hybrid Crust & Two-Stage Bathymetry (GenerateHybridCrust)

• Blends plate-level buoyancy bias (ContinentalPlateBias vs. OceanicPlateBias) with domain-warped 3D Fractal Brownian Motion (SampleFbm3D) sampled at each triangle centroid.
• Sorts scores to determine the exact seaLevelThreshold matching ContinentalFraction (default 0.30 = 30% land / 70% ocean).
• Applies a two-stage bathymetric curve below sea level: a gentle continental shelf near shore (0.0 to -0.075) followed by a steeper continental slope down to abyssal ocean basins (-0.075 to -0.95).

Stage 4: Geological Time Simulation & 3D Relief (RunGeologicalSimulation & ApplyVertexDisplacement)

• Steps forward SimulationSteps geological epochs (TimeStepMyr million years per step):
	• Boundary Classification: Evaluates relative velocity vA - vB across every inter-plate edge to classify faults as Convergent (Red), Divergent (Cyan), or Transform (Yellow).
	• Orogeny & Subduction:
		• Continent–Continent: Asymptotically builds broad, ridged mountain belts (ridgeDetail) and applies opposing collision drag torque to decelerate colliding plates.
		• Ocean–Continent: Carves a deep subduction trench on the oceanic face, raises coastal cordilleras on the continental face, and applies slab-pull torque.
		• Ocean–Ocean: Carves a trench and steps one triangle inland on the overriding plate to raise discrete volcanic island arcs (volcanoPeak).
		• Divergent: Raises submarine mid-ocean ridges on oceanic boundaries and carves dry rift valleys on continental boundaries.
	• Cooling & Erosion: Deep seafloor cools and subsides over time, while continental elevations undergo same-plate diffusion and peak erosion.
• 3D Vertex Displacement & Smooth Normals: Averages elevations and triangle normals across shared quantized vertex positions so the mesh remains watertight with crisp directional lighting.

Stage 5: Static Climate & Hydrology Baseline (PlanetClimateBaseline.Build)

• Topography & Coast Distance: Computes triangle slope, downhill aspect (SlopeAspect), and BFS graph distance from the nearest ocean (DistanceToOcean).
• Seasonal Temperature Curves: Computes MeanAnnualTempC (latitude insolation minus elevation lapse rate) and SeasonalTempAmplitudeC (scaled by AxialTiltDegrees and damped near oceans).
• Three-Cell Prevailing Winds: Models Hadley (0°–30°), Ferrel (30°–60°), and Polar (60°–90°) wind belts for both SummerWind and WinterWind, deflected around high mountain slopes.
• Moisture Advection & Rain Shadows: Propagates ocean evaporation along prevailing winds over MoistureAdvectionSteps, boosting rainfall on windward slopes (OrographicLiftStrength) and drying leeward basins (RainShadowStrength).
• Hydrology & Emergent Biomes: Sorts land faces highest-to-lowest to route runoff downhill (RiverFlux and inland IsLake basins), then classifies each face into one of 15 BiomeType categories.

Stage 6: Runtime LOD Weather & Cloud Rendering (WeatherSimulationEngine & Shaders)

• Spatial LOD Rings: Partitions faces by angular distance from the focus direction (UpdateLodRings):
	• LOD 0 (0° to Lod0RadiusDegrees): Full per-tick diurnal sun heating, wind turbulence, moisture advection, cloud condensation, rain/snowfall, surface wetness, and snowpack accumulation/melt.
	• LOD 1 (Lod0 to Lod1RadiusDegrees): Amortized regional moisture & storm advection (updates 1/4 of cells per tick at 4x dt).
	• LOD 2 (> Lod1RadiusDegrees): Dormant (zero CPU cost per tick); automatically hydrates from PlanetClimateBaseline when entering LOD 1 or LOD 0.
• Visual Overlays:
	• ApplyDynamicWeatherOverlay blends live snowpack, wet soil darkening, and seasonal river/lake swell onto the terrain color VBO.
	• CloudFragmentShader renders a translucent concentric cloud shell driven by smoothed per-vertex CloudCover and PrecipitationRate, modulated by animated 3D fBm wisps.

3. Controls & UI Reference


Camera Controls

• Left-Click + Drag: Orbit around the planet.
• Right-Click + Drag: Pan camera center.
• Scroll Wheel: Zoom in / out.

ImGui Control Panel (Planet Controls)

Note: Slider changes affecting planet generation are deferred until the left mouse button is released to prevent frame stuttering during dragging.

Generation

• Tessellation (0–7): Icosphere subdivision depth (6 = 81,920 faces).
• Radius (20–120): Base planet radius in world units.
• Num Plates (2–40): Number of tectonic plates generated.
• Grow Full Plates: Expands plates across the entire sphere (uncheck to view initial seed triangles).
• Seed / Randomize Seed / Regenerate Planet: Deterministic RNG seed input and rebuild triggers.

View & Debug

• View Mode: Switches surface coloration between Geology, Biomes, Precipitation, Temperature, and Plates.
• Draw Fault Lines: Toggles Red (Convergent), Cyan (Divergent), and Yellow (Transform) boundary lines.
• Fault Line Offset: Radial lift multiplier for debug lines above the surface.

Plate Seeding & Growth

• Seed Jitter: Random angular displacement applied to Fibonacci seed points.
• Min Growth Weight: Minimum expansion rate for minor/microplates relative to major plates.
• Continental Plate Ratio: Fraction of plates biased toward continental buoyancy.

Continents & 3D Noise

• Land Coverage: Target fraction of the planet surface above sea level (0.30 = Earth-like).
• Continental / Oceanic Plate Bias: Elevation offsets applied to continental vs. oceanic plates before noise thresholding.
• Domain Warp Freq / Strength / Octaves: Controls coastline twisting and archipelago complexity.
• Continent Noise Freq / Octaves: Controls primary landmass scale and detail.
• Interior Land Relief / Ocean Depth Scale: Scales base continental hilliness and abyssal ocean depth.

Tectonics & Orogeny

• Min / Max Angular Speed: Initial plate rotation speed range.
• Convergence Threshold: Normal-velocity ratio cutoff separating convergent, divergent, and transform boundaries.
• Orogeny Intensity: Global multiplier on boundary uplift/subsidence rates.
• Continent Collision / Subduction Uplift / Subduction Trench: Controls mountain height and trench depth at convergent margins.
• Island Arc Uplift / Trench: Controls submarine ridge and volcanic island height at ocean–ocean boundaries.
• Mid-Ocean Ridge / Continental Rift: Controls spreading-center elevation and inland rift valley depth.

Geological Time & 3D Relief

• Simulation Steps / Step Size (Myr): Number of tectonic epochs and simulated million years per step.
• Slab Pull / Collision Drag: Torque forces accelerating subducting oceanic plates and braking colliding continents.
• Erosion Rate: Rate at which high peaks wear down toward base continental elevation.
• 3D Vertex Displacement / 3D Relief Scale: Toggles physical radial vertex displacement and sets max relief height in world units.

Climate & Hydrology

• Axial Tilt (deg): Controls seasonal temperature swing and wind-belt migration (23.5° = Earth-like).
• Equator / Pole Temp (C): Baseline sea-level temperatures at the equator and poles.
• Elevation Lapse (C): Temperature drop from sea level to maximum mountain height.
• Orographic Lift / Rain Shadow: Controls windward mountain rainfall amplification and leeward desert drying.
• Moisture Reach: Number of advection steps moist ocean air travels inland.
• River Threshold: Minimum accumulated runoff (RiverFlux) required to classify a face as a river.

Rendering & Shader

• Opacity / Emissive Scale / Sun Position: Controls surface alpha, emissive glow, and directional sunlight vector.
• Wireframe / Show Debug Vectors/Curves / Auto Rotate: Toggles triangle wireframe, debug lines, and automatic camera spin.

Runtime Weather (LOD)

• Telemetry Readout: Displays simulated Day, Hour, Tick duration (ms), face counts per LOD tier, and active rain/snow cell counts.
• Run Weather Sim: Pauses or resumes the runtime weather clock.
• Global Orbital Mode (All Faces): Forces all faces into LOD 0 so global cloud bands and seasonal snowpack can be observed across the entire sphere simultaneously.
• Time Scale (hrs/sec): Speed of simulated in-game hours per real-time second.
• LOD 0 / LOD 1 Radius (deg): Angular radii around the camera/player focus direction defining active local vs. regional weather tiers.
• Render Clouds / Cloud Opacity: Toggles the translucent 3D cloud shell and sets its maximum alpha.
• Render Dynamic Snow and Water: Toggles live snowpack accumulation, wet-soil darkening, and seasonal river swell on the terrain surface.

4. Game Integration Notes

To integrate this generator into a gameplay loop:
1. World Generation (Loading Screen): Run PlanetMesh.Build, TectonicPlateGenerator.CreatePlates, and PlanetClimateBaseline.Build once using a world seed. Serialize PlanetMesh geometry and PlanetClimateBaseline arrays as immutable world data.
2. Runtime Gameplay Loop: Instantiate WeatherSimulationEngine, call UpdateLodRings(playerUnitSpherePos, ...) as the player moves across the planet, and call Step(deltaTime, ...) each tick. Query TemperatureC, PrecipitationRate, SnowpackDepth, SurfaceWetness, and CurrentWind at the player's current triangle index to drive local weather VFX, audio, survival mechanics, and AI behavior.
