using Silk.NET.Maths;
using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.Intrinsics.X86;
using static PlanetGeneratorCSharp.PlanetMesh;
using static PlanetGeneratorCSharp.TectonicPlate;

namespace PlanetGeneratorCSharp;

public static class TectonicPlateGenerator
{

    public static float SampleMicroDetail(Vector3 p, int seed) =>
    SampleFbm3D(p, octaves: 4, seed);

    public static Vector3 ConvertToRectangularCoords(Vector3 sphericalCoords)
    {
        float a = sphericalCoords.X * MathF.Sin(sphericalCoords.Y);
        float x = a * MathF.Cos(sphericalCoords.Z);
        float y = sphericalCoords.X * MathF.Cos(sphericalCoords.Y);
        float z = a * MathF.Sin(sphericalCoords.Z);
        return new Vector3(x, y, z);
    }

    public static Vector3 HslToRgb(float h, float s, float l)
    {
        h = ((h % 1.0f) + 1.0f) % 1.0f;
        s = Math.Clamp(s, 0f, 1f);
        l = Math.Clamp(l, 0f, 1f);

        if (s == 0f) return new Vector3(l, l, l);

        static float Hue2Rgb(float p, float q, float t)
        {
            if (t < 0f) t += 1f;
            if (t > 1f) t -= 1f;
            if (t < 1f / 6f) return p + (q - p) * 6f * t;
            if (t < 1f / 2f) return q;
            if (t < 2f / 3f) return p + (q - p) * 6f * (2f / 3f - t);
            return p;
        }

        float q = l <= 0.5f ? l * (1f + s) : l + s - (l * s);
        float p = 2f * l - q;
        return new Vector3(
            Hue2Rgb(p, q, h + 1f / 3f),
            Hue2Rgb(p, q, h),
            Hue2Rgb(p, q, h - 1f / 3f)
        );
    }

    /// <summary>
    /// Generates evenly distributed spherical seed points across the entire globe
    /// using a jittered Fibonacci spiral so neither hemisphere is biased.
    /// </summary>
    public static List<Vector3> PickPlatePositions(SimConstants constants, DebugGeometryBuilder debug)
    {
        int numPlates = Math.Max(2, constants.NumOfPlates);
        var platePositions = new List<Vector3>(numPlates);
        var rng = new Random(constants.RandomSeed);

        float goldenAngle = MathF.PI * (3f - MathF.Sqrt(5f)); // ~2.39996 radians
        float jitterScale = MathF.Sqrt(4f * MathF.PI / numPlates) * constants.SeedJitterFactor;

        for (int i = 0; i < numPlates; i++)
        {
            // Normalized height y from +1 (north pole) to -1 (south pole)
            float y = 1f - (2f * (i + 0.5f) / numPlates);
            float elevation = MathF.Acos(Math.Clamp(y, -1f, 1f));
            float polar = (i * goldenAngle) % (2f * MathF.PI);

            // Apply organic angular jitter while keeping poles valid
            elevation = Math.Clamp(
                elevation + ((float)rng.NextDouble() * 2f - 1f) * jitterScale,
                0.02f,
                MathF.PI - 0.02f);

            polar = (polar + ((float)rng.NextDouble() * 2f - 1f) * jitterScale + 2f * MathF.PI) % (2f * MathF.PI);

            var sphericalPos = new Vector3(constants.Radius, elevation, polar);
            platePositions.Add(sphericalPos);

            float hue = (float)i / numPlates;
            Vector3 lineColor = HslToRgb(hue, 1.0f, 0.75f);
            debug.AddLine(Vector3.Zero, ConvertToRectangularCoords(sphericalPos), lineColor);
        }

        return platePositions;
    }

    public static List<TectonicPlate> CreatePlates(PlanetMesh mesh, SimConstants constants, DebugGeometryBuilder debug)
    {
        var sw = Stopwatch.StartNew();
        var rng = new Random(constants.RandomSeed + 1);

        int numOfFaces = mesh.NumFaces;
        // 0 = unclaimed, otherwise stores (plate.Index + 1)
        int[] usedFaces = new int[numOfFaces];
        var allAvailFaces = new List<List<int>>();

        var sphericalPlatePositions = PickPlatePositions(constants, debug);
        int plateCount = sphericalPlatePositions.Count;
        var plates = new List<TectonicPlate>(plateCount);

        for (int ctr = 0; ctr < plateCount; ctr++)
        {
            // Skewed power-law-like weight: produces a few huge plates and several smaller ones
            float rawRand = (float)rng.NextDouble();
            float minW = constants.MinPlateGrowthWeight;
            float growthWeight = minW + (1.0f - minW) * (rawRand * rawRand);
            // Random unit axis * random angular speed (0.2 to 1.0)
            Vector3 randomAxis = Vector3.Normalize(new Vector3(
                (float)rng.NextDouble() * 2f - 1f,
                (float)rng.NextDouble() * 2f - 1f,
                (float)rng.NextDouble() * 2f - 1f));
            float angularSpeed = constants.MinAngularSpeed + (float)rng.NextDouble() * (constants.MaxAngularSpeed - constants.MinAngularSpeed);

            var plate = new TectonicPlate
            {
                Index = ctr,
                Name = $"Plate_{ctr}",
                DominantCrust = rng.NextDouble() < constants.ContinentalPlateRatio ? CrustType.Continental : CrustType.Oceanic,
                Position = ConvertToRectangularCoords(sphericalPlatePositions[ctr]),
                GrowthWeight = growthWeight,
                AngularVelocity = randomAxis * angularSpeed
            };

            float range = 1.0f / plateCount;
            float hue = (float)rng.NextDouble() * range + ctr * range;
            plate.Color = HslToRgb(hue, 1.0f, 0.75f);

            debug.AddSphereMarker(1.2f, plate.Color, plate.Position);

            int firstPlateFace = FindNearestFace(plate.Position, mesh.Centroids);

            // Fallback in case two jittered seeds land on the exact same triangle
            if (usedFaces[firstPlateFace] != 0)
            {
                firstPlateFace = FindFirstUnclaimedFace(usedFaces);
                if (firstPlateFace < 0) break;
            }

            plate.Faces.Add(firstPlateFace);
            usedFaces[firstPlateFace] = ctr + 1;

            var availFaces = new List<int>(6);
            for (int e = 0; e < 3; e++)
            {
                int adj = mesh.AdjacentFaces[firstPlateFace * 3 + e];
                if (adj >= 0 && usedFaces[adj] == 0)
                    availFaces.Add(adj);
            }
            allAvailFaces.Add(availFaces);

            mesh.ColorFace(firstPlateFace, plate.Color);
            plates.Add(plate);
        }

        if (!constants.GrowFullPlates)
            return plates;

        // Track fractional growth budget per plate so weights smoothly govern expansion rate
        float[] growthAccumulators = new float[plates.Count];
        bool hasAvailableFaces = true;

        while (hasAvailableFaces)
        {
            hasAvailableFaces = false;

            for (int ctr = 0; ctr < plates.Count; ctr++)
            {
                var frontier = allAvailFaces[ctr];
                if (frontier.Count == 0) continue;

                growthAccumulators[ctr] += plates[ctr].GrowthWeight;

                // Plates with higher GrowthWeight claim multiple faces per round;
                // smaller plates skip turns until their accumulator reaches 1.0
                while (growthAccumulators[ctr] >= 1.0f && frontier.Count > 0)
                {
                    int availIdx = rng.Next(frontier.Count);
                    int candidateFace = frontier[availIdx];

                    // Swap-remove in O(1) instead of shifting the list
                    frontier[availIdx] = frontier[^1];
                    frontier.RemoveAt(frontier.Count - 1);

                    // Skip if another plate already claimed this face
                    if (usedFaces[candidateFace] != 0)
                        continue;

                    growthAccumulators[ctr] -= 1.0f;

                    plates[ctr].Faces.Add(candidateFace);
                    mesh.ColorFace(candidateFace, plates[ctr].Color);
                    usedFaces[candidateFace] = ctr + 1;

                    for (int idx = 0; idx < 3; idx++)
                    {
                        int adjFace = mesh.AdjacentFaces[candidateFace * 3 + idx];
                        if (adjFace >= 0 && usedFaces[adjFace] == 0)
                        {
                            frontier.Add(adjFace);
                        }
                    }
                }

                if (frontier.Count > 0)
                    hasAvailableFaces = true;
            }
        }

        PopulatePlateBoundaries(mesh, plates, usedFaces);
        for (int i = 0; i < numOfFaces; i++)
        {
            mesh.FacePlateIndices[i] = usedFaces[i] - 1;
        }

        GenerateHybridCrust(mesh, plates, constants);
        var faultEdges = RunGeologicalSimulation(mesh, plates, constants);

        var smoothVertexElev = mesh.ComputeSmoothedVertexElevations(constants.RandomSeed);
        mesh.ApplyColors(plates, constants.ViewMode, climate: null, smoothVertexElev);
        mesh.ApplyVertexDisplacement(constants, smoothVertexElev);

        if (constants.DrawFaultLines)
        {
            foreach (var (faceIdx, edgeSlot, color) in faultEdges)
            {
                EmitFaultLine(mesh, faceIdx, edgeSlot, color, 1.002f, debug);
            }
        }

        sw.Stop();
        Console.WriteLine($"Time to create plates = {sw.ElapsedMilliseconds} ms");
        return plates;
    }

    /// <summary>
    /// Scans all mesh faces once to record boundary triangles, neighboring plates,
    /// and emit border line segments into the debug geometry builder.
    /// </summary>
    private static void PopulatePlateBoundaries(
        PlanetMesh mesh,
        List<TectonicPlate> plates,
        int[] usedFaces)
    {
        Vector3 borderColor = new(0.08f, 0.08f, 0.1f); // Dark charcoal border line
        //const float surfaceOffset = 1.002f; // Slight outward lift to prevent z-fighting

        for (int faceIdx = 0; faceIdx < mesh.NumFaces; faceIdx++)
        {
            int ownerId = usedFaces[faceIdx];
            if (ownerId == 0) continue;

            int plateIndex = ownerId - 1;
            TectonicPlate currentPlate = plates[plateIndex];
            bool isBoundaryFace = false;

            for (int e = 0; e < 3; e++)
            {
                int adjFace = mesh.AdjacentFaces[faceIdx * 3 + e];
                if (adjFace < 0) continue;

                int adjOwnerId = usedFaces[adjFace];
                if (adjOwnerId != 0 && adjOwnerId != ownerId)
                {
                    isBoundaryFace = true;
                    currentPlate.NeighborPlates.Add(adjOwnerId - 1);
                }
            }

            if (isBoundaryFace)
            {
                currentPlate.Boundaries.Add(faceIdx);
            }
        }
    }
    
    private static int FindFirstUnclaimedFace(int[] usedFaces)
    {
        for (int i = 0; i < usedFaces.Length; i++)
        {
            if (usedFaces[i] == 0) return i;
        }
        return -1;
    }
    
    public static int FindNearestFace(Vector3 searchPosition, float[] centroids)
    {
        int closestFace = -1;
        float minDistSq = float.PositiveInfinity;
        for (int idx = 0; idx < centroids.Length; idx += 3)
        {
            Vector3 c = new(centroids[idx], centroids[idx + 1], centroids[idx + 2]);
            float dSq = Vector3.DistanceSquared(c, searchPosition);
            if (dSq < minDistSq)
            {
                minDistSq = dSq;
                closestFace = idx / 3;
            }
        }
        return closestFace;
    }

    /// <summary>
    /// Blends plate-level buoyancy bias with 3D multi-octave noise to assign
    /// coherent Continental and Oceanic crust per triangle.
    /// </summary>
    public static void GenerateHybridCrust(
        PlanetMesh mesh,
        List<TectonicPlate> plates,
        SimConstants constants)
    {
        int numFaces = mesh.NumFaces;
        int seed = constants.RandomSeed + 2;
        float[] rawScores = new float[numFaces];
        float[] sortedScores = new float[numFaces];

        for (int face = 0; face < numFaces; face++)
        {
            int plateIdx = mesh.FacePlateIndices[face];
            float plateBias = 0f;

            if (plateIdx >= 0 && plateIdx < plates.Count)
            {
                // Continental plates lift landmasses above sea level; oceanic plates depress basins
                plateBias = plates[plateIdx].DominantCrust == CrustType.Continental ? constants.ContinentalPlateBias : constants.OceanicPlateBias;
            }

            // Normalize centroid onto unit sphere so noise frequency is independent of planet radius
            Vector3 c = new(
                mesh.Centroids[face * 3 + 0],
                mesh.Centroids[face * 3 + 1],
                mesh.Centroids[face * 3 + 2]);
            Vector3 dir = Vector3.Normalize(c);

            // Domain-warped 3D fBm noise for organic coastlines and archipelagos
            float warp = SampleFbm3D(dir * constants.DomainWarpFrequency, octaves: constants.DomainWarpOctaves, seed + 101) * constants.DomainWarpStrength;
            float continentNoise = SampleFbm3D((dir + new Vector3(warp)) * constants.ContinentNoiseFrequency, octaves: constants.ContinentNoiseOctaves, seed);

            float score = plateBias + continentNoise;
            rawScores[face] = score;
            sortedScores[face] = score;
        }

        // Find the exact sea-level threshold that yields the target land percentage
        Array.Sort(sortedScores);
        int cutoffIndex = Math.Clamp((int)((1.0f - constants.ContinentalFraction) * numFaces), 0, numFaces - 1);
        float seaLevelThreshold = sortedScores[cutoffIndex];

        for (int face = 0; face < numFaces; face++)
        {
            float relativeElev = rawScores[face] - seaLevelThreshold;
            if (relativeElev >= 0f)
            {
                mesh.FaceCrust[face] = CrustType.Continental;
                mesh.FaceElevation[face] = 0.015f + relativeElev * constants.InteriorLandReliefScale;
            }
            else
            {
                mesh.FaceCrust[face] = CrustType.Oceanic;
                // Two-stage bathymetry: gentle continental shelf near shore, steeper continental slope into abyss
                if (relativeElev > -0.22f)
                {
                    // Shallow shelf (0.0 down to -0.075)
                    float shelfT = relativeElev / -0.22f;
                    mesh.FaceElevation[face] = -0.075f * (shelfT * shelfT);
                }
                else
                {
                    // Continental slope down to abyssal plain (-0.075 down to -0.95)
                    float abyssT = (relativeElev + 0.22f) / -0.65f;
                    mesh.FaceElevation[face] = Math.Clamp(-0.075f - abyssT * constants.OceanDepthScale, -0.95f, -0.075f);
                }
            }
        }
    }

    private static float SampleFbm3D(Vector3 p, int octaves, int seed)
    {
        float total = 0f;
        float amplitude = 0.5f;
        float frequency = 1.0f;
        float maxAmp = 0f;

        for (int i = 0; i < octaves; i++)
        {
            total += ValueNoise3D(p * frequency, seed + i * 31) * amplitude;
            maxAmp += amplitude;
            amplitude *= 0.5f;
            frequency *= 2.05f;
        }

        // Normalize to [-1, 1]
        return (total / maxAmp) * 2.0f - 1.0f;
    }

    private static float ValueNoise3D(Vector3 p, int seed)
    {
        int xi = (int)MathF.Floor(p.X);
        int yi = (int)MathF.Floor(p.Y);
        int zi = (int)MathF.Floor(p.Z);

        float xf = p.X - xi;
        float yf = p.Y - yi;
        float zf = p.Z - zi;

        // Quintic smoothstep interpolation
        float u = xf * xf * xf * (xf * (xf * 6f - 15f) + 10f);
        float v = yf * yf * yf * (yf * (yf * 6f - 15f) + 10f);
        float w = zf * zf * zf * (zf * (zf * 6f - 15f) + 10f);

        float c000 = Hash3D(xi, yi, zi, seed);
        float c100 = Hash3D(xi + 1, yi, zi, seed);
        float c010 = Hash3D(xi, yi + 1, zi, seed);
        float c110 = Hash3D(xi + 1, yi + 1, zi, seed);
        float c001 = Hash3D(xi, yi, zi + 1, seed);
        float c101 = Hash3D(xi + 1, yi, zi + 1, seed);
        float c011 = Hash3D(xi, yi + 1, zi + 1, seed);
        float c111 = Hash3D(xi + 1, yi + 1, zi + 1, seed);

        float x00 = c000 + u * (c100 - c000);
        float x10 = c010 + u * (c110 - c010);
        float x01 = c001 + u * (c101 - c001);
        float x11 = c011 + u * (c111 - c011);

        float y0 = x00 + v * (x10 - x00);
        float y1 = x01 + v * (x11 - x01);

        return y0 + w * (y1 - y0);
    }

    private static float Hash3D(int x, int y, int z, int seed)
    {
        unchecked
        {
            uint h = (uint)(x * 374761393 + y * 668265263 + z * 2147483647 + seed * 1274126177);
            h = (h ^ (h >> 13)) * 1274126177;
            h ^= h >> 16;
            return (h & 0x00FFFFFF) / 16777216.0f;
        }
    }


    public static List<(int faceIdx, int edgeSlot, Vector3 color)> RunGeologicalSimulation(
        PlanetMesh mesh,
        List<TectonicPlate> plates,
        SimConstants constants)
    {
        int steps = Math.Max(1, constants.SimulationSteps);
        float dt = constants.TimeStepMyr;
        int numFaces = mesh.NumFaces;
        int plateCount = plates.Count;
        int ridgeSeed = constants.RandomSeed + 777;

        var finalFaultEdges = new List<(int faceIdx, int edgeSlot, Vector3 color)>();

        // Precompute ridged multifractal detail per face so mountain belts have sharp peaks & valleys
        float[] ridgeDetail = new float[numFaces];
        float[] volcanoPeak = new float[numFaces];
        for (int i = 0; i < numFaces; i++)
        {
            Vector3 dir = Vector3.Normalize(new Vector3(
                mesh.Centroids[i * 3 + 0],
                mesh.Centroids[i * 3 + 1],
                mesh.Centroids[i * 3 + 2]));

            float n = SampleFbm3D(dir * 7.5f, octaves: 4, ridgeSeed);
            float ridge = 1.0f - MathF.Abs(n);
            ridgeDetail[i] = ridge * ridge;

            // Sharp, localized volcanic peaks for island arcs
            float vNoise = (SampleFbm3D(dir * 24.0f, octaves: 3, ridgeSeed + 313) + 1.0f) * 0.5f;
            volcanoPeak[i] = MathF.Pow(vNoise, 3.5f); // Mostly low, with sharp isolated spikes
        }

        float[] nextElev = new float[numFaces];
        Vector3[] plateTorques = new Vector3[plateCount];

        static float Approach(float current, float target, float amount) =>
            current + (target - current) * Math.Clamp(amount, 0f, 1f);

        for (int step = 0; step < steps; step++)
        {
            bool isFinalStep = (step == steps - 1);
            Array.Clear(plateTorques, 0, plateCount);
            Array.Copy(mesh.FaceElevation, nextElev, numFaces);

            // 1. Boundary Interactions: Mountain Building, Subduction, Rifting & Plate Torques
            for (int faceIdx = 0; faceIdx < numFaces; faceIdx++)
            {
                int plateAIdx = mesh.FacePlateIndices[faceIdx];
                if (plateAIdx < 0) continue;

                Vector3 cA = new(
                    mesh.Centroids[faceIdx * 3 + 0],
                    mesh.Centroids[faceIdx * 3 + 1],
                    mesh.Centroids[faceIdx * 3 + 2]);

                for (int e = 0; e < 3; e++)
                {
                    int adjFace = mesh.AdjacentFaces[faceIdx * 3 + e];
                    if (adjFace < 0 || faceIdx >= adjFace) continue;

                    int plateBIdx = mesh.FacePlateIndices[adjFace];
                    if (plateBIdx < 0 || plateAIdx == plateBIdx) continue;

                    Vector3 cB = new(
                        mesh.Centroids[adjFace * 3 + 0],
                        mesh.Centroids[adjFace * 3 + 1],
                        mesh.Centroids[adjFace * 3 + 2]);

                    Vector3 midpoint = (cA + cB) * 0.5f;
                    Vector3 velA = Vector3.Cross(plates[plateAIdx].AngularVelocity, midpoint);
                    Vector3 velB = Vector3.Cross(plates[plateBIdx].AngularVelocity, midpoint);
                    Vector3 relVel = velA - velB;

                    Vector3 surfaceNormal = Vector3.Normalize(midpoint);
                    Vector3 dirAtoB = Vector3.Normalize(cB - cA - Vector3.Dot(cB - cA, surfaceNormal) * surfaceNormal);

                    float normalSpeed = Vector3.Dot(relVel, dirAtoB);
                    float totalSpeed = relVel.Length();
                    float convergenceRatio = totalSpeed > 1e-5f ? normalSpeed / totalSpeed : 0f;

                    CrustType crustA = mesh.FaceCrust[faceIdx];
                    CrustType crustB = mesh.FaceCrust[adjFace];
                    float stepFactor = Math.Clamp(MathF.Abs(normalSpeed) * constants.OrogenyIntensityScale * 0.08f * dt, 0f, 0.14f);

                    if (convergenceRatio > constants.ConvergenceThreshold)
                    {
                        if (isFinalStep)
                            finalFaultEdges.Add((faceIdx, e, new Vector3(0.95f, 0.20f, 0.15f)));

                        if (crustA == CrustType.Continental && crustB == CrustType.Continental)
                        {
                            float peakA = Math.Clamp((0.40f + MathF.Abs(normalSpeed) * 0.55f) * (0.55f + 0.65f * ridgeDetail[faceIdx]), 0.25f, 1.0f);
                            float peakB = Math.Clamp((0.40f + MathF.Abs(normalSpeed) * 0.55f) * (0.55f + 0.65f * ridgeDetail[adjFace]), 0.25f, 1.0f);
                            nextElev[faceIdx] = Approach(nextElev[faceIdx], peakA, stepFactor * constants.ContinentCollisionUplift);
                            nextElev[adjFace] = Approach(nextElev[adjFace], peakB, stepFactor * constants.ContinentCollisionUplift);

                            Vector3 dragForceOnA = -dirAtoB * (constants.CollisionDragStrength * stepFactor);
                            plateTorques[plateAIdx] += Vector3.Cross(midpoint, dragForceOnA);
                            plateTorques[plateBIdx] -= Vector3.Cross(midpoint, dragForceOnA);
                        }
                        else if (crustA == CrustType.Oceanic && crustB == CrustType.Continental)
                        {
                            float trenchTarget = Math.Clamp(-0.45f + constants.SubductionTrenchDepth * MathF.Abs(normalSpeed) * 0.5f, -0.95f, -0.35f);
                            float mtnTarget = Math.Clamp((0.32f + MathF.Abs(normalSpeed) * 0.50f) * (0.55f + 0.65f * ridgeDetail[adjFace]), 0.20f, 0.92f);

                            nextElev[faceIdx] = Approach(nextElev[faceIdx], trenchTarget, stepFactor);
                            nextElev[adjFace] = Approach(nextElev[adjFace], mtnTarget, stepFactor * constants.SubductionMountainUplift);
                            plateTorques[plateAIdx] += Vector3.Cross(midpoint, dirAtoB * constants.SlabPullStrength);
                        }
                        else if (crustA == CrustType.Continental && crustB == CrustType.Oceanic)
                        {
                            float trenchTarget = Math.Clamp(-0.45f + constants.SubductionTrenchDepth * MathF.Abs(normalSpeed) * 0.5f, -0.95f, -0.35f);
                            float mtnTarget = Math.Clamp((0.32f + MathF.Abs(normalSpeed) * 0.50f) * (0.55f + 0.65f * ridgeDetail[faceIdx]), 0.20f, 0.92f);

                            nextElev[faceIdx] = Approach(nextElev[faceIdx], mtnTarget, stepFactor * constants.SubductionMountainUplift);
                            nextElev[adjFace] = Approach(nextElev[adjFace], trenchTarget, stepFactor);
                            plateTorques[plateBIdx] += Vector3.Cross(midpoint, -dirAtoB * constants.SlabPullStrength);
                        }
                        else
                        {
                            // Ocean-Ocean convergence: deep trench on subducting plate + chain of discrete volcanic islands on overriding plate
                            float trenchTarget = Math.Clamp(-0.55f + constants.IslandArcTrenchDepth * MathF.Abs(normalSpeed) * 0.45f, -0.95f, -0.45f);
                            nextElev[faceIdx] = Approach(nextElev[faceIdx], trenchTarget, stepFactor);

                            // Step one triangle inland on the overriding plate so the volcanic arc sits behind the trench
                            int arcFace = adjFace;
                            for (int subE = 0; subE < 3; subE++)
                            {
                                int inland = mesh.AdjacentFaces[adjFace * 3 + subE];
                                if (inland >= 0 && inland != faceIdx && mesh.FacePlateIndices[inland] == plateBIdx)
                                {
                                    arcFace = inland;
                                    break;
                                }
                            }

                            // Submarine ridge base (-0.22) with isolated volcanic cones poking above sea level (+0.05 to +0.42)
                            float islandHeight = -0.22f + volcanoPeak[arcFace] * (0.45f + MathF.Abs(normalSpeed) * 0.45f) * constants.IslandArcUplift;
                            float arcTarget = Math.Clamp(islandHeight, -0.25f, 0.50f);
                            nextElev[arcFace] = Approach(nextElev[arcFace], arcTarget, stepFactor * 1.4f);

                            plateTorques[plateAIdx] += Vector3.Cross(midpoint, dirAtoB * (constants.SlabPullStrength * 0.7f));
                        }
                    }
                    else if (convergenceRatio < -constants.ConvergenceThreshold)
                    {
                        if (isFinalStep)
                            finalFaultEdges.Add((faceIdx, e, new Vector3(0.15f, 0.85f, 0.95f)));

                        if (crustA == CrustType.Oceanic && crustB == CrustType.Oceanic)
                        {
                            float ridgeTarget = Math.Clamp(-0.35f + constants.MidOceanRidgeUplift * 0.4f, -0.45f, -0.12f);
                            nextElev[faceIdx] = Approach(nextElev[faceIdx], ridgeTarget, stepFactor * 1.5f);
                            nextElev[adjFace] = Approach(nextElev[adjFace], ridgeTarget, stepFactor * 1.5f);
                        }
                        else
                        {
                            // Keep continental rifts slightly above sea level (0.015 to 0.045) so they render as dry rift valleys
                            // rather than triggering glowing turquoise/tan shoreline halos inside continents
                            float riftTarget = Math.Clamp(0.045f + constants.ContinentalRiftDepth * 0.08f, 0.015f, 0.05f);
                            nextElev[faceIdx] = Approach(nextElev[faceIdx], riftTarget, stepFactor);
                            nextElev[adjFace] = Approach(nextElev[adjFace], riftTarget, stepFactor);
                        }
                    }
                    else if (isFinalStep)
                    {
                        finalFaultEdges.Add((faceIdx, e, new Vector3(0.95f, 0.85f, 0.15f)));
                    }
                }
            }

            // 2. Integrate Plate Angular Velocities (latitude-weighted inertia + mantle damping)
            for (int p = 0; p < plateCount; p++)
            {
                Vector3 pDir = Vector3.Normalize(plates[p].Position);
                // Distance from rotation axis approximates equatorial vs. polar moment of inertia
                float axisDistSq = MathF.Max(0.25f, pDir.X * pDir.X + pDir.Z * pDir.Z);
                float inertia = MathF.Max(50f, plates[p].Faces.Count * 0.25f * axisDistSq);

                plates[p].AngularVelocity += (plateTorques[p] / inertia) * dt;
                plates[p].AngularVelocity *= constants.MantleDamping;

                float speed = plates[p].AngularVelocity.Length();
                if (speed > constants.MaxAngularSpeed && speed > 1e-5f)
                {
                    plates[p].AngularVelocity = Vector3.Normalize(plates[p].AngularVelocity) * constants.MaxAngularSpeed;
                }
            }

            // 3. Same-Plate Mountain Belt Diffusion, Thermal Seafloor Cooling & Slope Erosion
            for (int faceIdx = 0; faceIdx < numFaces; faceIdx++)
            {
                int pIdx = mesh.FacePlateIndices[faceIdx];
                float elev = nextElev[faceIdx];

                if (mesh.FaceCrust[faceIdx] == CrustType.Oceanic)
                {
                    if (elev >= -0.10f)
                    {
                        float neighborAvg = 0f;
                        int validNeighbors = 0;
                        for (int e = 0; e < 3; e++)
                        {
                            int adj = mesh.AdjacentFaces[faceIdx * 3 + e];
                            if (adj >= 0 && mesh.FacePlateIndices[adj] == pIdx)
                            {
                                neighborAvg += nextElev[adj];
                                validNeighbors++;
                            }
                        }
                        if (validNeighbors > 0)
                            elev = float.Lerp(elev, neighborAvg / validNeighbors, 0.08f);
                    }
                    else if (elev > -0.82f)
                    {
                        // Thermal subsidence slows down as seafloor approaches abyssal depth
                        float coolingTerm = MathF.Sqrt(MathF.Max(0.01f, elev + 0.85f));
                        elev -= constants.SeafloorCoolingRate * dt * coolingTerm * 0.65f;
                    }
                }
                else if (elev > 0.05f && constants.ErosionRate > 0f)
                {
                    // Apply continental peak erosion toward base lowland elevation
                    float neighborAvg = 0f;
                    int validNeighbors = 0;
                    for (int e = 0; e < 3; e++)
                    {
                        int adj = mesh.AdjacentFaces[faceIdx * 3 + e];
                        if (adj >= 0)
                        {
                            neighborAvg += nextElev[adj];
                            validNeighbors++;
                        }
                    }
                    float localSlope = validNeighbors > 0 ? MathF.Max(0f, elev - (neighborAvg / validNeighbors)) : elev * 0.2f;
                    elev -= (constants.ErosionRate * dt * (0.35f * elev + 1.5f * localSlope));
                }

                mesh.FaceElevation[faceIdx] = Math.Clamp(elev, -1.0f, 1.0f);
            }
        }
        return finalFaultEdges;
    }
    private static void EmitFaultLine(
    PlanetMesh mesh,
    int faceIdx,
    int edgeSlot,
    Vector3 color,
    float surfaceOffset,
    DebugGeometryBuilder debug)
    {
        int baseIdx = faceIdx * 9;
        int vA = edgeSlot;
        int vB = (edgeSlot + 1) % 3;
        Vector3 pA = new(
        mesh.Positions[baseIdx + vA * 3 + 0],
        mesh.Positions[baseIdx + vA * 3 + 1],
        mesh.Positions[baseIdx + vA * 3 + 2]);
        Vector3 pB = new(
        mesh.Positions[baseIdx + vB * 3 + 0],
        mesh.Positions[baseIdx + vB * 3 + 1],
        mesh.Positions[baseIdx + vB * 3 + 2]);
        debug.AddLine(pA * surfaceOffset, pB * surfaceOffset, color);
    }

}