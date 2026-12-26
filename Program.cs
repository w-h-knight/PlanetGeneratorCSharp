using ImGuiNET;
using Silk.NET.Input;
using Silk.NET.Maths;
using Silk.NET.OpenGL;
using Silk.NET.OpenGL.Extensions.ImGui;
using Silk.NET.Windowing;
using System.Numerics;
using static PlanetGeneratorCSharp.SimConstants;

namespace PlanetGeneratorCSharp;

// Key Improvements in the C# Port
// Instant Adjacency Calculation:** Your JS `calculateAdjacency` loop was O(N²), 
// which took ~50+ seconds at tessellation level 6 (`81,920` triangles).
// `PlanetMesh.cs` replaces it with a spatial edge hash map(O(N)),
// building the entire planet and adjacency graph in ** under 50 milliseconds**.
// Full Camera & UI Controls:
// ** Left-click drag orbits,
// right-click drag pans,
// scroll wheel zooms,
// and the ImGui panel lets you tweak tessellation, plate count, opacity, wireframe, and debug lines in real time.

public static class Program
{
    private static IWindow _window = null!;
    private static GL _gl = null!;
    private static IInputContext _input = null!;
    private static ImGuiController _imgui = null!;

    private static readonly SimConstants _constants = new();
    private static readonly PlanetMesh _planet = new();
    private static readonly OrbitCamera _camera = new(new Vector3(0f, 0f, 150f));
    private static PlanetClimateBaseline _climate = new();
    private static List<TectonicPlate> _plates = [];
    private static int _debugVertexCount;

    // OpenGL Handles
    private static uint _planetProgram;
    private static uint _planetVao, _posVbo, _normVbo, _colVbo;

    private static uint _debugProgram;
    private static uint _debugVao, _debugVbo;

    private static bool _pendingRebuild;

    private static readonly WeatherSimulationEngine _weather = new();

    private static uint _cloudProgram;
    private static uint _cloudVao, _cloudPosVbo, _cloudNormVbo, _cloudWeatherVbo;
    private static uint _cloudWindVbo;
    private static float[] _cloudWindData = [];

    private static float[] _cloudWeatherData = [];
    private static float _shaderTime;
    private static float _weatherAccumTime;

    private static uint _weatherTex;
    private static float[] _weatherTexBuffer = [];

    public static void Main()
    {
        var options = WindowOptions.Default with
        {
            Size = new Vector2D<int>(1600, 1000),
            Title = "Planet Generator - Silk.NET OpenGL",
            VSync = true
        };

        _window = Window.Create(options);
        _window.Load += OnLoad;
        _window.Update += OnUpdate;
        _window.Render += OnRender;
        _window.Resize += OnResize;
        _window.Closing += OnClosing;

        _window.Run();
    }

    private static unsafe void OnLoad()
    {
        _gl = _window.CreateOpenGL();
        _input = _window.CreateInput();
        _imgui = new ImGuiController(_gl, _window, _input);

        _camera.AspectRatio = (float)_window.Size.X / _window.Size.Y;

        foreach (var mouse in _input.Mice)
        {
            mouse.MouseDown += (_, btn) =>
                _camera.OnMouseDown(btn, mouse.Position, ImGui.GetIO().WantCaptureMouse);
            mouse.MouseUp += (_, btn) =>
                _camera.OnMouseUp(btn);
            mouse.MouseMove += (_, pos) =>
                _camera.OnMouseMove(pos);
            mouse.Scroll += (_, wheel) =>
                _camera.OnMouseWheel(wheel.Y, ImGui.GetIO().WantCaptureMouse);
        }

        // Compile Shaders
        _planetProgram = CreateShaderProgram(Shaders.PlanetVertexShader, Shaders.PlanetFragmentShader);
        _debugProgram = CreateShaderProgram(Shaders.DebugVertexShader, Shaders.DebugFragmentShader);
        _cloudProgram = CreateShaderProgram(Shaders.CloudVertexShader, Shaders.CloudFragmentShader);

        // Setup Planet VAO & VBOs
        _planetVao = _gl.GenVertexArray();
        _posVbo = _gl.GenBuffer();
        _normVbo = _gl.GenBuffer();
        _colVbo = _gl.GenBuffer();

        // Setup Debug Lines VAO & VBO
        _debugVao = _gl.GenVertexArray();
        _debugVbo = _gl.GenBuffer();

        // Setup Cloud VAO & VBOs
        _cloudVao = _gl.GenVertexArray();
        _cloudPosVbo = _gl.GenBuffer();
        _cloudNormVbo = _gl.GenBuffer();
        _cloudWeatherVbo = _gl.GenBuffer();
        _cloudWindVbo = _gl.GenBuffer();

        // Build initial planet & plates
        RebuildPlanet();

        _gl.Enable(EnableCap.DepthTest);
        _gl.Enable(EnableCap.Blend);
        _gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
    }

    private static unsafe void RebuildPlanet()
    {
        _planet.Build(_constants);
        var debug = new DebugGeometryBuilder();
        _plates = TectonicPlateGenerator.CreatePlates(_planet, _constants, debug);
        _climate.Build(_planet, _constants);
        if (_constants.ViewMode != PlanetViewMode.Geology)
        {
            _planet.ApplyColors(_plates, _constants.ViewMode, _climate);
        }

        // Upload Planet Buffers
        _gl.BindVertexArray(_planetVao);

        UploadBuffer(_posVbo, _planet.Positions, 0, 3);
        UploadBuffer(_normVbo, _planet.Normals, 1, 3);
        UploadBuffer(_colVbo, _planet.Colors, 2, 3, BufferUsageARB.DynamicDraw);

        // Upload Debug Lines Buffer
        float[] debugData = debug.LineVertices.ToArray();
        _debugVertexCount = debugData.Length / 6;

        _gl.BindVertexArray(_debugVao);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _debugVbo);
        fixed (float* ptr = debugData)
        {
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(debugData.Length * sizeof(float)), ptr, BufferUsageARB.StaticDraw);
        }

        uint stride = 6 * sizeof(float);
        _gl.EnableVertexAttribArray(0);
        _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, (void*)0);
        _gl.EnableVertexAttribArray(1);
        _gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, (void*)(3 * sizeof(float)));

        _gl.BindVertexArray(0);
        _weather.Initialize(_planet, _climate, _constants);
        _planet.CacheBaseColorsAndKeys();

        if (_weatherTex == 0)
        {
            _weatherTex = _gl.GenTexture();
            _gl.BindTexture(TextureTarget.Texture2D, _weatherTex);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            _weatherTexBuffer = new float[WeatherSimulationEngine.GridWidth * WeatherSimulationEngine.GridHeight * 4];
        }

        _weather.FillWeatherTextureBuffer(_weatherTexBuffer);
        _gl.BindTexture(TextureTarget.Texture2D, _weatherTex);
        fixed (float* texPtr = _weatherTexBuffer)
        {
            _gl.TexImage2D(
                TextureTarget.Texture2D,
                0,
                InternalFormat.Rgba32f,
                WeatherSimulationEngine.GridWidth,
                WeatherSimulationEngine.GridHeight,
                0,
                PixelFormat.Rgba,
                PixelType.Float,
                texPtr);
        }

        var (cloudPos, cloudNorm) = _planet.BuildCloudShell(_constants);
        _cloudWeatherData = new float[_planet.NumFaces * 6];
        _cloudWindData = new float[_planet.NumFaces * 9];
        _planet.UpdateCloudWeatherBuffer(_weather, _cloudWeatherData, _cloudWindData);

        _gl.BindVertexArray(_cloudVao);
        UploadBuffer(_cloudPosVbo, cloudPos, 0, 3);
        UploadBuffer(_cloudNormVbo, cloudNorm, 1, 3);
        UploadBuffer(_cloudWeatherVbo, _cloudWeatherData, 2, 2, BufferUsageARB.DynamicDraw);
        UploadBuffer(_cloudWindVbo, _cloudWindData, 3, 3, BufferUsageARB.DynamicDraw);
        _gl.BindVertexArray(0);

    }

    private static unsafe void RefreshPlanetColors()
    {
        _planet.ApplyColors(_plates, _constants.ViewMode, _climate);
        _planet.CacheBaseColorsAndKeys();

        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _colVbo);
        fixed (float* ptr = _planet.Colors)
        {
            _gl.BufferSubData(
                BufferTargetARB.ArrayBuffer,
                0,
                (nuint)(_planet.Colors.Length * sizeof(float)),
                ptr);
        }
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
    }

    private static unsafe void UploadBuffer(
        uint vbo,
        float[] data,
        uint attributeIndex,
        int size,
        BufferUsageARB usage = BufferUsageARB.StaticDraw)
    {
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, vbo);
        fixed (float* ptr = data)
        {
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(data.Length * sizeof(float)), ptr, usage);
        }
        _gl.EnableVertexAttribArray(attributeIndex);
        _gl.VertexAttribPointer(attributeIndex, size, VertexAttribPointerType.Float, false, 0, (void*)0);
    }

    private static void OnUpdate(double deltaTime)
    {
        _camera.Update(deltaTime);
        _shaderTime += (float)deltaTime * MathF.Max(0.2f, _constants.WeatherTimeScale * 0.25f);

        if (_constants.RunWeatherSimulation)
        {
            _weatherAccumTime += (float)deltaTime;
            const float weatherUpdateInterval = 0.10f; // 10 updates per second

            if (_weatherAccumTime >= weatherUpdateInterval)
            {
                float stepDt = _weatherAccumTime;
                _weatherAccumTime = 0f;

                Vector3 focusDir = _camera.Position.LengthSquared() > 1e-6f
                    ? Vector3.Normalize(_camera.Position)
                    : Vector3.UnitZ;

                _weather.UpdateLodRings(focusDir, _planet, _climate, _constants);
                _weather.Step(stepDt, _planet, _climate, _constants);

                if (_constants.RenderDynamicSnowAndWater)
                {
                    _planet.ApplyDynamicWeatherOverlay(_weather, _climate, _constants);
                    _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _colVbo);
                    unsafe
                    {
                        fixed (float* ptr = _planet.Colors)
                        {
                            _gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)(_planet.Colors.Length * sizeof(float)), ptr);
                        }
                    }
                }

                if (_constants.RenderClouds)
                {
                    _weather.FillWeatherTextureBuffer(_weatherTexBuffer);
                    _gl.BindTexture(TextureTarget.Texture2D, _weatherTex);
                    unsafe
                    {
                        fixed (float* texPtr = _weatherTexBuffer)
                        {
                            _gl.TexSubImage2D(
                                TextureTarget.Texture2D,
                                0,
                                0,
                                0,
                                WeatherSimulationEngine.GridWidth,
                                WeatherSimulationEngine.GridHeight,
                                PixelFormat.Rgba,
                                PixelType.Float,
                                texPtr);
                        }
                    }
                }
            }
        }

        var io = ImGui.GetIO();
        io.DisplaySize = new Vector2(_window.Size.X, _window.Size.Y);
        _imgui.Update((float)deltaTime);
    }

    private static unsafe void OnRender(double deltaTime)
    {
        var fbSize = _window.FramebufferSize;
        if (fbSize.X <= 0 || fbSize.Y <= 0) return;
        _gl.Disable(EnableCap.ScissorTest);
        _gl.Viewport(0, 0, (uint)fbSize.X, (uint)fbSize.Y);
        _camera.AspectRatio = (float)fbSize.X / fbSize.Y;
        _gl.ClearColor(0.05f, 0.05f, 0.08f, 1.0f);
        _gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

        Matrix4x4 model = Matrix4x4.Identity;
        Matrix4x4 view = _camera.GetViewMatrix();
        Matrix4x4 projection = _camera.GetProjectionMatrix();

        // 1. Render Debug Curves & TectonicPlate Vectors
        if (_constants.ShowDebugLines && _debugVertexCount > 0)
        {
            _gl.UseProgram(_debugProgram);
            SetMatrix4(_debugProgram, "uView", view);
            SetMatrix4(_debugProgram, "uProjection", projection);

            _gl.BindVertexArray(_debugVao);
            _gl.DrawArrays(PrimitiveType.Lines, 0, (uint)_debugVertexCount);
        }

        // 2. Render Planet Mesh
        _gl.PolygonMode(TriangleFace.FrontAndBack, _constants.Wireframe ? PolygonMode.Line : PolygonMode.Fill);
        _gl.Enable(EnableCap.CullFace);
        _gl.CullFace(TriangleFace.Back);

        _gl.UseProgram(_planetProgram);
        SetMatrix4(_planetProgram, "uModel", model);
        SetMatrix4(_planetProgram, "uView", view);
        SetMatrix4(_planetProgram, "uProjection", projection);

        // Normal Matrix (upper-left 3x3 of inverse-transpose model matrix; identity here)
        float* normalMat = stackalloc float[9] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
        int normLoc = _gl.GetUniformLocation(_planetProgram, "uNormalMatrix");
        _gl.UniformMatrix3(normLoc, 1, false, normalMat);

        // Lighting & Shader Uniforms (from fragShader.js)
        Vector3 lightDir = Vector3.Normalize(_constants.SunLightPosition);
        SetVector3(_planetProgram, "uAmbientLightColor", _constants.AmbientLightColor);
        SetVector3(_planetProgram, "uDirLightColor", _constants.SunLightColor * _constants.SunLightIntensity);
        SetVector3(_planetProgram, "uDirLightDirection", lightDir);
        SetVector3(_planetProgram, "uEmissive", _constants.EmissiveColor);
        _gl.Uniform1(_gl.GetUniformLocation(_planetProgram, "uEmissiveScale"), _constants.EmissiveScale);
        _gl.Uniform1(_gl.GetUniformLocation(_planetProgram, "uOpacity"), _constants.PlanetOpacity);

        _gl.BindVertexArray(_planetVao);
        _gl.DrawArrays(PrimitiveType.Triangles, 0, (uint)(_planet.NumFaces * 3));

        _gl.PolygonMode(TriangleFace.FrontAndBack, PolygonMode.Fill);

        //draw clouds if enabled and not in wireframe mode
        // Inside OnRender(), planet pass uniforms:
        SetVector3(_planetProgram, "uCameraPos", _camera.Position);
        _gl.ActiveTexture(TextureUnit.Texture0);
        _gl.BindTexture(TextureTarget.Texture2D, _weatherTex);
        _gl.Uniform1(_gl.GetUniformLocation(_planetProgram, "uWeatherTex"), 0);

        _gl.BindVertexArray(_planetVao);
        _gl.DrawArrays(PrimitiveType.Triangles, 0, (uint)(_planet.NumFaces * 3));

        _gl.PolygonMode(TriangleFace.FrontAndBack, PolygonMode.Fill);

        // Cloud pass (bind uWeatherTex BEFORE DrawArrays):
        if (_constants.RenderClouds && !_constants.Wireframe)
        {
            _gl.DepthMask(false);
            _gl.UseProgram(_cloudProgram);

            _gl.ActiveTexture(TextureUnit.Texture0);
            _gl.BindTexture(TextureTarget.Texture2D, _weatherTex);
            _gl.Uniform1(_gl.GetUniformLocation(_cloudProgram, "uWeatherTex"), 0);

            SetMatrix4(_cloudProgram, "uModel", model);
            SetMatrix4(_cloudProgram, "uView", view);
            SetMatrix4(_cloudProgram, "uProjection", projection);
            SetVector3(_cloudProgram, "uDirLightDirection", lightDir);
            SetVector3(_cloudProgram, "uDirLightColor", _constants.SunLightColor * _constants.SunLightIntensity);
            SetVector3(_cloudProgram, "uAmbientLightColor", _constants.AmbientLightColor);
            _gl.Uniform1(_gl.GetUniformLocation(_cloudProgram, "uCloudOpacity"), _constants.CloudOpacity);
            float angularWindScale = 3600.0f / (MathF.Max(100f, _constants.PhysicalRadiusKm) * 1000.0f);
            _gl.Uniform1(_gl.GetUniformLocation(_cloudProgram, "uSimHours"), (float)_weather.TotalSimulatedHours);
            _gl.Uniform1(_gl.GetUniformLocation(_cloudProgram, "uAngularWindScale"), angularWindScale);
            _gl.BindVertexArray(_cloudVao);
            _gl.DrawArrays(PrimitiveType.Triangles, 0, (uint)(_planet.NumFaces * 3));
            _gl.DepthMask(true);
        }
        // 3. Render ImGui Controls (replaces dat.GUI and Stats.js)
        DrawControlsUI();
        _imgui.Render();
    }

    private static void DrawControlsUI()
    {
        //this is the debug panel window that holds the sim controls, sliders, and buttons
        ImGui.SetNextWindowPos(new Vector2(15, 15), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(360, 920), ImGuiCond.FirstUseEver);

        if (ImGui.Begin("Planet Controls"))
        {
            ImGui.Text($"FPS: {ImGui.GetIO().Framerate:F1} ({1000.0f / MathF.Max(1f, ImGui.GetIO().Framerate):F2} ms)");
            ImGui.Text($"Faces: {_planet.NumFaces:N0} | Plates: {_plates.Count}");
            ImGui.Separator();

            bool rebuildNeeded = false;
            bool recolorOnly = false;

            if (ImGui.CollapsingHeader("Generation", ImGuiTreeNodeFlags.DefaultOpen))
            {
                int tess = _constants.TessellationLevel;
                if (ImGui.SliderInt("Tessellation", ref tess, 0, 7))
                {
                    _constants.TessellationLevel = tess;
                    rebuildNeeded = true;
                }

                float radius = _constants.Radius;
                if (ImGui.SliderFloat("Radius", ref radius, 20f, 120f))
                {
                    _constants.Radius = radius;
                    rebuildNeeded = true;
                }

                int numPlates = _constants.NumOfPlates;
                if (ImGui.SliderInt("Num Plates", ref numPlates, 2, 40))
                {
                    _constants.NumOfPlates = numPlates;
                    rebuildNeeded = true;
                }

                bool growFull = _constants.GrowFullPlates;
                if (ImGui.Checkbox("Grow Full Plates", ref growFull))
                {
                    _constants.GrowFullPlates = growFull;
                    rebuildNeeded = true;
                }

                int seed = _constants.RandomSeed;
                if (ImGui.InputInt("Seed", ref seed))
                {
                    _constants.RandomSeed = seed;
                    rebuildNeeded = true;
                }

                if (ImGui.Button("Randomize Seed", new Vector2(-1, 26)))
                {
                    _constants.RandomSeed = Random.Shared.Next(1, 1_000_000);
                    rebuildNeeded = true;
                }

                if (ImGui.Button("Regenerate Planet", new Vector2(-1, 28)))
                {
                    rebuildNeeded = true;
                }
            }

            if (ImGui.CollapsingHeader("View & Debug", ImGuiTreeNodeFlags.DefaultOpen))
            {
                string[] viewNames = Enum.GetNames<PlanetViewMode>();
                int currentView = (int)_constants.ViewMode;
                if (ImGui.Combo("View Mode", ref currentView, viewNames, viewNames.Length))
                {
                    _constants.ViewMode = (PlanetViewMode)currentView;
                    recolorOnly = true;
                }

                bool drawFaults = _constants.DrawFaultLines;
                if (ImGui.Checkbox("Draw Fault Lines", ref drawFaults))
                {
                    _constants.DrawFaultLines = drawFaults;
                    rebuildNeeded = true;
                }

                float surfOffset = _constants.DebugSurfaceOffset;
                if (ImGui.SliderFloat("Fault Line Offset", ref surfOffset, 1.0005f, 1.015f, "%.4f"))
                {
                    _constants.DebugSurfaceOffset = surfOffset;
                    rebuildNeeded = true;
                }
            }

            if (ImGui.CollapsingHeader("Plate Seeding & Growth"))
            {
                float jitter = _constants.SeedJitterFactor;
                if (ImGui.SliderFloat("Seed Jitter", ref jitter, 0.0f, 0.85f, "%.2f"))
                {
                    _constants.SeedJitterFactor = jitter;
                    rebuildNeeded = true;
                }

                float minWeight = _constants.MinPlateGrowthWeight;
                if (ImGui.SliderFloat("Min Growth Weight", ref minWeight, 0.05f, 1.0f, "%.2f"))
                {
                    _constants.MinPlateGrowthWeight = minWeight;
                    rebuildNeeded = true;
                }

                float contPlates = _constants.ContinentalPlateRatio;
                if (ImGui.SliderFloat("Continental Plate Ratio", ref contPlates, 0.0f, 1.0f, "%.2f"))
                {
                    _constants.ContinentalPlateRatio = contPlates;
                    rebuildNeeded = true;
                }
            }

            if (ImGui.CollapsingHeader("Continents & 3D Noise"))
            {
                float contFrac = _constants.ContinentalFraction;
                if (ImGui.SliderFloat("Land Coverage", ref contFrac, 0.05f, 0.90f, "%.2f"))
                {
                    _constants.ContinentalFraction = contFrac;
                    rebuildNeeded = true;
                }

                float contBias = _constants.ContinentalPlateBias;
                if (ImGui.SliderFloat("Continental Plate Bias", ref contBias, 0.0f, 0.80f, "%.2f"))
                {
                    _constants.ContinentalPlateBias = contBias;
                    rebuildNeeded = true;
                }

                float oceanBias = _constants.OceanicPlateBias;
                if (ImGui.SliderFloat("Oceanic Plate Bias", ref oceanBias, -0.80f, 0.0f, "%.2f"))
                {
                    _constants.OceanicPlateBias = oceanBias;
                    rebuildNeeded = true;
                }

                float warpFreq = _constants.DomainWarpFrequency;
                if (ImGui.SliderFloat("Domain Warp Freq", ref warpFreq, 0.5f, 5.0f, "%.2f"))
                {
                    _constants.DomainWarpFrequency = warpFreq;
                    rebuildNeeded = true;
                }

                float warpStr = _constants.DomainWarpStrength;
                if (ImGui.SliderFloat("Domain Warp Strength", ref warpStr, 0.0f, 1.0f, "%.2f"))
                {
                    _constants.DomainWarpStrength = warpStr;
                    rebuildNeeded = true;
                }

                int warpOct = _constants.DomainWarpOctaves;
                if (ImGui.SliderInt("Domain Warp Octaves", ref warpOct, 1, 6))
                {
                    _constants.DomainWarpOctaves = warpOct;
                    rebuildNeeded = true;
                }

                float contFreq = _constants.ContinentNoiseFrequency;
                if (ImGui.SliderFloat("Continent Noise Freq", ref contFreq, 0.5f, 6.0f, "%.2f"))
                {
                    _constants.ContinentNoiseFrequency = contFreq;
                    rebuildNeeded = true;
                }

                int contOct = _constants.ContinentNoiseOctaves;
                if (ImGui.SliderInt("Continent Noise Octaves", ref contOct, 1, 8))
                {
                    _constants.ContinentNoiseOctaves = contOct;
                    rebuildNeeded = true;
                }

                float landRelief = _constants.InteriorLandReliefScale;
                if (ImGui.SliderFloat("Interior Land Relief", ref landRelief, 0.0f, 0.80f, "%.2f"))
                {
                    _constants.InteriorLandReliefScale = landRelief;
                    rebuildNeeded = true;
                }

                float oceanDepth = _constants.OceanDepthScale;
                if (ImGui.SliderFloat("Ocean Depth Scale", ref oceanDepth, 0.10f, 1.50f, "%.2f"))
                {
                    _constants.OceanDepthScale = oceanDepth;
                    rebuildNeeded = true;
                }
            }

            if (ImGui.CollapsingHeader("Tectonics & Orogeny"))
            {
                float minSpeed = _constants.MinAngularSpeed;
                if (ImGui.SliderFloat("Min Angular Speed", ref minSpeed, 0.0f, _constants.MaxAngularSpeed, "%.2f"))
                {
                    _constants.MinAngularSpeed = minSpeed;
                    rebuildNeeded = true;
                }

                float maxSpeed = _constants.MaxAngularSpeed;
                if (ImGui.SliderFloat("Max Angular Speed", ref maxSpeed, _constants.MinAngularSpeed, 2.5f, "%.2f"))
                {
                    _constants.MaxAngularSpeed = maxSpeed;
                    rebuildNeeded = true;
                }

                float convThresh = _constants.ConvergenceThreshold;
                if (ImGui.SliderFloat("Convergence Threshold", ref convThresh, 0.05f, 0.85f, "%.2f"))
                {
                    _constants.ConvergenceThreshold = convThresh;
                    rebuildNeeded = true;
                }

                int propSteps = _constants.OrogenyPropagationSteps;
                if (ImGui.SliderInt("Orogeny Width (Steps)", ref propSteps, 1, 20))
                {
                    _constants.OrogenyPropagationSteps = propSteps;
                    rebuildNeeded = true;
                }

                float orogenyScale = _constants.OrogenyIntensityScale;
                if (ImGui.SliderFloat("Orogeny Intensity", ref orogenyScale, 0.10f, 1.50f, "%.2f"))
                {
                    _constants.OrogenyIntensityScale = orogenyScale;
                    rebuildNeeded = true;
                }

                float contUplift = _constants.ContinentCollisionUplift;
                if (ImGui.SliderFloat("Continent Collision", ref contUplift, 0.0f, 1.50f, "%.2f"))
                {
                    _constants.ContinentCollisionUplift = contUplift;
                    rebuildNeeded = true;
                }

                float subUplift = _constants.SubductionMountainUplift;
                if (ImGui.SliderFloat("Subduction Uplift", ref subUplift, 0.0f, 1.50f, "%.2f"))
                {
                    _constants.SubductionMountainUplift = subUplift;
                    rebuildNeeded = true;
                }

                float subTrench = _constants.SubductionTrenchDepth;
                if (ImGui.SliderFloat("Subduction Trench", ref subTrench, -1.20f, 0.0f, "%.2f"))
                {
                    _constants.SubductionTrenchDepth = subTrench;
                    rebuildNeeded = true;
                }

                float arcUplift = _constants.IslandArcUplift;
                if (ImGui.SliderFloat("Island Arc Uplift", ref arcUplift, 0.0f, 1.20f, "%.2f"))
                {
                    _constants.IslandArcUplift = arcUplift;
                    rebuildNeeded = true;
                }

                float arcTrench = _constants.IslandArcTrenchDepth;
                if (ImGui.SliderFloat("Island Arc Trench", ref arcTrench, -1.00f, 0.0f, "%.2f"))
                {
                    _constants.IslandArcTrenchDepth = arcTrench;
                    rebuildNeeded = true;
                }

                float ridgeUplift = _constants.MidOceanRidgeUplift;
                if (ImGui.SliderFloat("Mid-Ocean Ridge", ref ridgeUplift, 0.0f, 1.00f, "%.2f"))
                {
                    _constants.MidOceanRidgeUplift = ridgeUplift;
                    rebuildNeeded = true;
                }

                float riftDepth = _constants.ContinentalRiftDepth;
                if (ImGui.SliderFloat("Continental Rift", ref riftDepth, -1.00f, 0.0f, "%.2f"))
                {
                    _constants.ContinentalRiftDepth = riftDepth;
                    rebuildNeeded = true;
                }
            }

            if (ImGui.CollapsingHeader("Geological Time & 3D Relief"))
            {
                int simSteps = _constants.SimulationSteps;
                if (ImGui.SliderInt("Simulation Steps", ref simSteps, 1, 200))
                {
                    _constants.SimulationSteps = simSteps;
                    rebuildNeeded = true;
                }

                float dt = _constants.TimeStepMyr;
                if (ImGui.SliderFloat("Step Size (Myr)", ref dt, 0.1f, 5.0f, "%.2f"))
                {
                    _constants.TimeStepMyr = dt;
                    rebuildNeeded = true;
                }

                float slabPull = _constants.SlabPullStrength;
                if (ImGui.SliderFloat("Slab Pull", ref slabPull, 0.0f, 0.30f, "%.3f"))
                {
                    _constants.SlabPullStrength = slabPull;
                    rebuildNeeded = true;
                }

                float drag = _constants.CollisionDragStrength;
                if (ImGui.SliderFloat("Collision Drag", ref drag, 0.0f, 1.0f, "%.2f"))
                {
                    _constants.CollisionDragStrength = drag;
                    rebuildNeeded = true;
                }

                float erosion = _constants.ErosionRate;
                if (ImGui.SliderFloat("Erosion Rate", ref erosion, 0.0f, 0.08f, "%.3f"))
                {
                    _constants.ErosionRate = erosion;
                    rebuildNeeded = true;
                }

                bool displace = _constants.EnableVertexDisplacement;
                if (ImGui.Checkbox("3D Vertex Displacement", ref displace))
                {
                    _constants.EnableVertexDisplacement = displace;
                    rebuildNeeded = true;
                }

                float dispScale = _constants.ElevationDisplacementScale;
                if (ImGui.SliderFloat("3D Relief Scale", ref dispScale, 0.0f, 15.0f, "%.1f"))
                {
                    _constants.ElevationDisplacementScale = dispScale;
                    rebuildNeeded = true;
                }
            }

            if (ImGui.CollapsingHeader("Climate & Hydrology", ImGuiTreeNodeFlags.DefaultOpen))
            {
                float tilt = _constants.AxialTiltDegrees;
                if (ImGui.SliderFloat("Axial Tilt (deg)", ref tilt, 0.0f, 45.0f, "%.1f"))
                {
                    _constants.AxialTiltDegrees = tilt;
                    rebuildNeeded = true;
                }

                float eqTemp = _constants.EquatorSeaLevelTempC;
                if (ImGui.SliderFloat("Equator Temp (C)", ref eqTemp, 10.0f, 45.0f, "%.1f"))
                {
                    _constants.EquatorSeaLevelTempC = eqTemp;
                    rebuildNeeded = true;
                }

                float poleTemp = _constants.PoleSeaLevelTempC;
                if (ImGui.SliderFloat("Pole Temp (C)", ref poleTemp, -40.0f, 5.0f, "%.1f"))
                {
                    _constants.PoleSeaLevelTempC = poleTemp;
                    rebuildNeeded = true;
                }

                float lapse = _constants.ElevationLapseRateC;
                if (ImGui.SliderFloat("Elevation Lapse (C)", ref lapse, 10.0f, 65.0f, "%.1f"))
                {
                    _constants.ElevationLapseRateC = lapse;
                    rebuildNeeded = true;
                }

                float oroLift = _constants.OrographicLiftStrength;
                if (ImGui.SliderFloat("Orographic Lift", ref oroLift, 0.0f, 5.0f, "%.2f"))
                {
                    _constants.OrographicLiftStrength = oroLift;
                    rebuildNeeded = true;
                }

                float rainShadow = _constants.RainShadowStrength;
                if (ImGui.SliderFloat("Rain Shadow", ref rainShadow, 0.0f, 2.0f, "%.2f"))
                {
                    _constants.RainShadowStrength = rainShadow;
                    rebuildNeeded = true;
                }

                int advSteps = _constants.MoistureAdvectionSteps;
                if (ImGui.SliderInt("Moisture Reach", ref advSteps, 5, 60))
                {
                    _constants.MoistureAdvectionSteps = advSteps;
                    rebuildNeeded = true;
                }

                float riverThresh = _constants.RiverFlowThreshold;
                if (ImGui.SliderFloat("River Threshold", ref riverThresh, 5.0f, 60.0f, "%.1f"))
                {
                    _constants.RiverFlowThreshold = riverThresh;
                    rebuildNeeded = true;
                }
            }

            if (ImGui.CollapsingHeader("Rendering & Shader"))
            {
                float opacity = _constants.PlanetOpacity;
                if (ImGui.SliderFloat("Opacity", ref opacity, 0.05f, 1.0f))
                    _constants.PlanetOpacity = opacity;
                float emissiveScale = _constants.EmissiveScale;
                if (ImGui.SliderFloat("Emissive Scale", ref emissiveScale, 0.0f, 2.0f))
                    _constants.EmissiveScale = emissiveScale;
                Vector3 sunPos = _constants.SunLightPosition;
                if (ImGui.DragFloat3("Sun Position", ref sunPos, 2.0f))
                    _constants.SunLightPosition = sunPos;
                bool wireframe = _constants.Wireframe;
                if (ImGui.Checkbox("Wireframe", ref wireframe))
                    _constants.Wireframe = wireframe;
                bool debugLines = _constants.ShowDebugLines;
                if (ImGui.Checkbox("Show Debug Vectors/Curves", ref debugLines))
                    _constants.ShowDebugLines = debugLines;
                bool autoRotate = _camera.AutoRotate;
                if (ImGui.Checkbox("Auto Rotate", ref autoRotate))
                    _camera.AutoRotate = autoRotate;
            }
            if (ImGui.CollapsingHeader("Runtime Weather (LOD)", ImGuiTreeNodeFlags.DefaultOpen))
            {
                ImGui.Text($"Day: {_weather.DayOfYear:F1} | Hour: {_weather.TimeOfDayHours:F1}h | Tick: {_weather.LastTickMs:F2} ms");
                ImGui.Text($"LOD0: {_weather.Lod0Count:N0} | LOD1: {_weather.Lod1Count:N0} | LOD2: {_weather.Lod2Count:N0}");
                ImGui.Text($"Rain Cells: {_weather.ActiveRainFaces:N0} | Snow Cells: {_weather.ActiveSnowFaces:N0}");
                ImGui.Text($"Pressure: {_weather.MinPressureHpa:F0} - {_weather.MaxPressureHpa:F0} hPa | Max Wind: {_weather.MaxWindSpeedMps:F1} m/s");

                bool runWeather = _constants.RunWeatherSimulation;
                if (ImGui.Checkbox("Run Weather Sim", ref runWeather))
                    _constants.RunWeatherSimulation = runWeather;

                bool globalMode = _constants.GlobalOrbitalWeatherMode;
                if (ImGui.Checkbox("Global Orbital Mode (All Faces)", ref globalMode))
                    _constants.GlobalOrbitalWeatherMode = globalMode;

                float timeScale = _constants.WeatherTimeScale;
                if (ImGui.SliderFloat("Time Scale (hrs/sec)", ref timeScale, 0.1f, 48.0f, "%.1f"))
                    _constants.WeatherTimeScale = timeScale;

                float lod0 = _constants.Lod0RadiusDegrees;
                if (ImGui.SliderFloat("LOD 0 Radius (deg)", ref lod0, 5.0f, 45.0f, "%.1f"))
                    _constants.Lod0RadiusDegrees = lod0;

                float lod1 = _constants.Lod1RadiusDegrees;
                if (ImGui.SliderFloat("LOD 1 Radius (deg)", ref lod1, lod0 + 5f, 120.0f, "%.1f"))
                    _constants.Lod1RadiusDegrees = lod1;

                bool renderClouds = _constants.RenderClouds;
                if (ImGui.Checkbox("Render Clouds", ref renderClouds))
                {
                    _constants.RenderClouds = renderClouds;
                }

                bool renderDynamicSnowAndWater = _constants.RenderDynamicSnowAndWater;
                if (ImGui.Checkbox("Render Dynamic Snow and Water", ref renderDynamicSnowAndWater))
                {
                    _constants.RenderDynamicSnowAndWater = renderDynamicSnowAndWater;
                }

                float cloudOpacity = _constants.CloudOpacity;
                if (ImGui.SliderFloat("Cloud Opacity", ref cloudOpacity, 0.0f, 1.0f, "%.2f"))
                {
                    _constants.CloudOpacity = cloudOpacity;
                }

            }

            if (rebuildNeeded)
            {
                _pendingRebuild = true;
            }

            if (recolorOnly && !_pendingRebuild)
            {
                RefreshPlanetColors();
            }
            else if (_pendingRebuild && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                _pendingRebuild = false;
                RebuildPlanet();
            }
        }
        ImGui.End();
    }
    
    private static void OnResize(Vector2D<int> newSize)
    {
        var fbSize = _window.FramebufferSize;
        if (fbSize.X <= 0 || fbSize.Y <= 0) return;
        _gl.Viewport(0, 0, (uint)fbSize.X, (uint)fbSize.Y);
        _camera.AspectRatio = (float)fbSize.X / fbSize.Y;

       // _gl.Viewport(newSize);
       // if (newSize.Y > 0)
       //     _camera.AspectRatio = (float)newSize.X / newSize.Y;
    }
    
    private static void OnClosing()
    {
        _imgui.Dispose();
        _input.Dispose();
        _gl.DeleteProgram(_planetProgram);
        _gl.DeleteProgram(_debugProgram);
        _gl.DeleteProgram(_cloudProgram);

        _gl.DeleteVertexArray(_planetVao);
        _gl.DeleteVertexArray(_debugVao);
        _gl.DeleteVertexArray(_cloudVao);

        _gl.DeleteBuffer(_posVbo);
        _gl.DeleteBuffer(_normVbo);
        _gl.DeleteBuffer(_colVbo);
        _gl.DeleteBuffer(_debugVbo);
        _gl.DeleteBuffer(_cloudPosVbo);
        _gl.DeleteBuffer(_cloudNormVbo);
        _gl.DeleteBuffer(_cloudWeatherVbo);
        _gl.DeleteBuffer(_cloudWindVbo);

        _gl.Dispose();
    }
    
    private static unsafe void SetMatrix4(uint program, string name, Matrix4x4 mat)
    {
        int loc = _gl.GetUniformLocation(program, name);
        _gl.UniformMatrix4(loc, 1, false, (float*)&mat);
    }
    
    private static void SetVector3(uint program, string name, Vector3 vec)
    {
        int loc = _gl.GetUniformLocation(program, name);
        _gl.Uniform3(loc, vec.X, vec.Y, vec.Z);
    }
    
    private static uint CreateShaderProgram(string vsSource, string fsSource)
    {
        uint vs = CompileShader(ShaderType.VertexShader, vsSource);
        uint fs = CompileShader(ShaderType.FragmentShader, fsSource);
        uint program = _gl.CreateProgram();
        _gl.AttachShader(program, vs);
        _gl.AttachShader(program, fs);
        _gl.LinkProgram(program);
        _gl.GetProgram(program, ProgramPropertyARB.LinkStatus, out int status);
        if (status == 0)
            throw new Exception($"Shader link error: {_gl.GetProgramInfoLog(program)}");
        _gl.DetachShader(program, vs);
        _gl.DetachShader(program, fs);
        _gl.DeleteShader(vs);
        _gl.DeleteShader(fs);
        return program;
    }
    private static uint CompileShader(ShaderType type, string source)
    {
        uint shader = _gl.CreateShader(type);
        _gl.ShaderSource(shader, source);
        _gl.CompileShader(shader);
        _gl.GetShader(shader, ShaderParameterName.CompileStatus, out int status);
        if (status == 0)
            throw new Exception($"{type} compile error: {_gl.GetShaderInfoLog(shader)}");
        return shader;
    }

}