namespace PlanetGeneratorCSharp;

public static class Shaders
{
    public static readonly string PlanetVertexShader = """
        #version 330 core
        layout (location = 0) in vec3 aPosition;
        layout (location = 1) in vec3 aNormal;
        layout (location = 2) in vec3 aColor;

        uniform mat4 uModel;
        uniform mat4 uView;
        uniform mat4 uProjection;
        uniform mat3 uNormalMatrix;

        out vec3 vNormal;
        out vec3 vColor;
        out vec3 vWorldPos;

        void main()
        {
            vColor = aColor;
            vNormal = normalize(uNormalMatrix * aNormal);
            vec4 worldPos = uModel * vec4(aPosition, 1.0);
            vWorldPos = worldPos.xyz;
            gl_Position = uProjection * uView * worldPos;
        }
        """.TrimStart();

    public static readonly string PlanetFragmentShader = """
        #version 330 core
        in vec3 vNormal;
        in vec3 vColor;
        in vec3 vWorldPos;

        uniform sampler2D uWeatherTex;
        uniform vec3 uCameraPos;
        uniform vec3 uAmbientLightColor;
        uniform vec3 uDirLightColor;
        uniform vec3 uDirLightDirection;
        uniform vec3 uEmissive;
        uniform float uEmissiveScale;
        uniform float uOpacity;

        out vec4 FragColor;

        const float PI = 3.14159265359;

        float hash31(vec3 p)
        {
            p = fract(p * 0.1031);
            p += dot(p, p.yzx + 33.33);
            return fract((p.x + p.y) * p.z);
        }

        float noise3D(vec3 p)
        {
            vec3 i = floor(p);
            vec3 f = fract(p);
            f = f * f * (3.0 - 2.0 * f);

            return mix(
                mix(mix(hash31(i + vec3(0,0,0)), hash31(i + vec3(1,0,0)), f.x),
                    mix(hash31(i + vec3(0,1,0)), hash31(i + vec3(1,1,0)), f.x), f.y),
                mix(mix(hash31(i + vec3(0,0,1)), hash31(i + vec3(1,0,1)), f.x),
                    mix(hash31(i + vec3(0,1,1)), hash31(i + vec3(1,1,1)), f.x), f.y),
                f.z);
        }

        float fbmDetail(vec3 p)
        {
            float v = 0.0;
            float a = 0.5;
            for (int i = 0; i < 3; i++)
            {
                v += a * noise3D(p);
                p = p * 2.13 + vec3(0.17);
                a *= 0.5;
            }
            return v;
        }

        void main()
        {
            vec3 n = normalize(vNormal);
            vec3 lDir = normalize(uDirLightDirection);
            vec3 dir = normalize(vWorldPos);
            vec3 viewDir = normalize(uCameraPos - vWorldPos);

            // Surface grain to break up triangle faceting
            float grain = fbmDetail(dir * 95.0) - 0.5;
            vec3 baseCol = clamp(vColor * (1.0 + grain * 0.16), 0.0, 1.0);

            // Soft cloud shadow projected slightly along sun direction
            vec3 shadowDir = normalize(dir + lDir * 0.025);
            float sLat = asin(clamp(shadowDir.y, -1.0, 1.0));
            float sLon = atan(shadowDir.z, shadowDir.x);
            vec2 sUv = vec2((sLon + PI) / (2.0 * PI), (sLat + 0.5 * PI) / PI);
            float cloudCover = texture(uWeatherTex, sUv).r;
            float cloudShadow = 1.0 - smoothstep(0.15, 0.85, cloudCover) * 0.45;

            // Ocean specular sun glint
            float isWater = smoothstep(0.05, 0.20, vColor.b - max(vColor.r, vColor.g));
            vec3 halfVec = normalize(lDir + viewDir);
            float spec = pow(max(dot(n, halfVec), 0.0), 42.0) * isWater * 0.35 * cloudShadow;

            float diff = max(dot(n, lDir), 0.0);
            vec3 lighting = uAmbientLightColor + (uDirLightColor * diff * cloudShadow) + (uEmissive * uEmissiveScale);
            vec3 litColor = baseCol * lighting + uDirLightColor * spec;

            // Rayleigh-style blue atmospheric rim glow on the sunlit side
            float fresnel = pow(1.0 - max(dot(n, viewDir), 0.0), 3.2);
            float sunSide = smoothstep(-0.25, 0.45, dot(dir, lDir));
            vec3 atmoColor = vec3(0.28, 0.56, 1.0) * fresnel * sunSide * 0.90;
            litColor += atmoColor;

            // Linear to sRGB gamma correction
            vec3 finalColor = pow(clamp(litColor, 0.0, 1.0), vec3(1.0 / 2.2));
            FragColor = vec4(finalColor, uOpacity);
        }
        """.TrimStart();

    // Simple unlit vertex-colored shader for debug lines, curves, and markers
    public static readonly string DebugVertexShader = """
        #version 330 core
        layout (location = 0) in vec3 aPosition;
        layout (location = 1) in vec3 aColor;

        uniform mat4 uView;
        uniform mat4 uProjection;

        out vec3 vColor;

        void main()
        {
            vColor = aColor;
            gl_Position = uProjection * uView * vec4(aPosition, 1.0);
        }
        """.TrimStart();

    public static readonly string DebugFragmentShader = """
        #version 330 core
        in vec3 vColor;
        out vec4 FragColor;

        void main()
        {
            FragColor = vec4(vColor, 1.0);
        }
        """.TrimStart();

    public static readonly string CloudVertexShader = """
        #version 330 core
        layout (location = 0) in vec3 aPosition;
        layout (location = 1) in vec3 aNormal;
        layout (location = 2) in vec2 aWeather; // x = CloudCover [0..1], y = PrecipitationRate [0..1]
        layout (location = 3) in vec3 aWind;    // 3D tangent wind velocity vector

        uniform mat4 uModel;
        uniform mat4 uView;
        uniform mat4 uProjection;

        out vec3 vWorldPos;
        out vec3 vNormal;
        out vec2 vWeather;
        out vec3 vWind;

        void main()
        {
            vec4 worldPos = uModel * vec4(aPosition, 1.0);
            vWorldPos = worldPos.xyz;
            vNormal = normalize(mat3(uModel) * aNormal);
            vWeather = aWeather;
            vWind = aWind;
            gl_Position = uProjection * uView * worldPos;
        }
        """.TrimStart();

    public static readonly string CloudFragmentShader = """
        #version 330 core
        in vec3 vWorldPos;
        in vec3 vNormal;
        in vec2 vWeather;
        in vec3 vWind;

        uniform sampler2D uWeatherTex; // R=CloudCover, G=PrecipRate, B=WindU (m/s), A=WindV (m/s)
        uniform vec3 uDirLightDirection;
        uniform vec3 uDirLightColor;
        uniform vec3 uAmbientLightColor;
        uniform float uCloudOpacity;
        uniform float uSimHours;
        uniform float uAngularWindScale;

        out vec4 FragColor;

        const float PI = 3.14159265359;

        float hash31(vec3 p)
        {
            p = fract(p * 0.1031);
            p += dot(p, p.yzx + 33.33);
            return fract((p.x + p.y) * p.z);
        }

        float noise3D(vec3 p)
        {
            vec3 i = floor(p);
            vec3 f = fract(p);
            f = f * f * (3.0 - 2.0 * f);

            return mix(
                mix(mix(hash31(i + vec3(0,0,0)), hash31(i + vec3(1,0,0)), f.x),
                    mix(hash31(i + vec3(0,1,0)), hash31(i + vec3(1,1,0)), f.x), f.y),
                mix(mix(hash31(i + vec3(0,0,1)), hash31(i + vec3(1,0,1)), f.x),
                    mix(hash31(i + vec3(0,1,1)), hash31(i + vec3(1,1,1)), f.x), f.y),
                f.z);
        }
        float fbm(vec3 p)
        {
            float v = 0.0;
            float a = 0.5;
            for (int i = 0; i < 4; i++) // 4 octaves instead of 5
            {
                v += a * noise3D(p);
                p = p * 2.07 + vec3(0.13);
                a *= 0.5;
            }
            return v;
        }

        // Fast 1-octave curl noise (~10x faster than 5-octave fbm curl!)
        vec3 curlNoise3D(vec3 p)
        {
            const float e = 0.12;
            vec3 dx = vec3(e, 0.0, 0.0);
            vec3 dy = vec3(0.0, e, 0.0);
            vec3 dz = vec3(0.0, 0.0, e);

            vec3 o1 = vec3(17.3, 41.9, 11.2);
            vec3 o2 = vec3(53.1, 19.7, 83.4);
            vec3 o3 = vec3(29.8, 71.3, 37.6);

            float p1_y1 = noise3D(p + dy + o1), p1_y0 = noise3D(p - dy + o1);
            float p1_z1 = noise3D(p + dz + o1), p1_z0 = noise3D(p - dz + o1);

            float p2_x1 = noise3D(p + dx + o2), p2_x0 = noise3D(p - dx + o2);
            float p2_z1 = noise3D(p + dz + o2), p2_z0 = noise3D(p - dz + o2);

            float p3_x1 = noise3D(p + dx + o3), p3_x0 = noise3D(p - dx + o3);
            float p3_y1 = noise3D(p + dy + o3), p3_y0 = noise3D(p - dy + o3);

            float x = (p3_y1 - p3_y0) - (p2_z1 - p2_z0);
            float y = (p1_z1 - p1_z0) - (p3_x1 - p3_x0);
            float z = (p2_x1 - p2_x0) - (p1_y1 - p1_y0);

            return vec3(x, y, z) / (2.0 * e);
        }

        float sampleCloudField(vec3 dir, vec3 flowShift, vec3 windDir, float windSpeed, float hemiSign)
        {
            vec3 basePos = dir * 3.8 - flowShift;

            vec3 curl = curlNoise3D(basePos * 0.85);
            curl -= dot(curl, dir) * dir;

            float midLatBelt = smoothstep(0.15, 0.55, abs(dir.y)) * (1.0 - smoothstep(0.75, 0.95, abs(dir.y)));
            vec3 swirledPos = basePos + curl * (0.35 + 0.45 * midLatBelt);

            float windStretch = clamp(windSpeed * 0.035, 0.0, 0.50);
            vec3 stretchedPos = swirledPos - windDir * dot(swirledPos, windDir) * windStretch;

            float macroFronts = fbm(stretchedPos * 0.95);
            float fineWisps = fbm(stretchedPos * 2.8 - windDir * 1.2);

            return macroFronts * 0.65 + fineWisps * 0.35;
        }

        void main()
        {
            vec3 dir = normalize(vWorldPos);
            float hemiSign = clamp(dir.y * 2.5, -1.0, 1.0);

            // Sample 512x256 weather grid directly per-pixel via spherical UV (zero triangle edge artifacts!)
            float lat = asin(clamp(dir.y, -1.0, 1.0));
            float lon = atan(dir.z, dir.x);
            vec2 uv = vec2((lon + PI) / (2.0 * PI), (lat + 0.5 * PI) / PI);

            //vec4 wx = texture(uWeatherTex, uv);
            //float simCover = clamp(wx.r, 0.0, 1.0);
            vec4 wx = texture(uWeatherTex, uv);
            float simCover = 0.55; // bypass uWeatherTex for 1 run

            float precipRate = clamp(wx.g, 0.0, 1.0);
            float windU = wx.b;
            float windV = wx.a;
            //float windU = 0.0; 
            //float windV = 0.0;

            // Convert grid (windU, windV) into 3D world tangent vector
            vec3 east = normalize(vec3(-sin(lon), 0.0, cos(lon)) + vec3(1e-6, 0.0, 0.0));
            vec3 north = cross(east, dir);

            // Smoothly damp meridional wind shear right at the equator so opposite flows don't rip the noise
            float eqSmooth = smoothstep(0.0, 0.18, abs(dir.y));
            vec3 wind3D = east * windU + north * (windV * eqSmooth);
            float windSpeed = length(wind3D);

            // Smooth blend toward 'east' instead of a hard ternary jump at 0.05
            vec3 windDir = normalize(mix(east, wind3D / max(windSpeed, 0.001), smoothstep(0.05, 0.5, windSpeed)));

            // Wrap cycleHours cleanly with mod() so uSimHours never overflows precision after hundreds of hours
            const float cycleHours = 36.0;
            float wrappedHours = mod(uSimHours, cycleHours * 2.0);
            float cyclePhase = wrappedHours / cycleHours;
            float phase0 = fract(cyclePhase);
            float phase1 = fract(cyclePhase + 0.5);
            float blend = abs(2.0 * phase0 - 1.0);

            vec3 angularDisplacement = wind3D * uAngularWindScale * cycleHours * 1.2; // gentler than 3.2            
            float field0 = sampleCloudField(dir, angularDisplacement * phase0, windDir, windSpeed, hemiSign);
            float field1 = sampleCloudField(dir, angularDisplacement * phase1, windDir, windSpeed, hemiSign);
            float cloudStructure = mix(field0, field1, blend);

            // Carve softer cumulonimbus clusters, frontal arcs & wispy cirrus out of smooth simCover
            // Boost coverage response so clouds form swirling bands instead of fading out
            float boostedCover = clamp(simCover * 1.45, 0.0, 1.0);
            float threshold = mix(0.68, 0.18, boostedCover);
            float rawDensity = smoothstep(threshold - 0.14, threshold + 0.24, cloudStructure);
            float density = rawDensity * smoothstep(0.04, 0.30, boostedCover);

            float alphaWeight = mix(0.65, 1.0, smoothstep(0.15, 0.75, precipRate + boostedCover * 0.5));
            density *= alphaWeight;

            if (density <= 0.015) discard;

            vec3 brightCloud = vec3(0.98, 0.99, 1.0);
            vec3 stormCloud  = vec3(0.55, 0.60, 0.70);
            float stormFactor = clamp(precipRate * 0.85 + smoothstep(0.62, 0.82, cloudStructure) * 0.30 * boostedCover, 0.0, 1.0);
            vec3 baseCol = mix(brightCloud, stormCloud, stormFactor);

            float nDotL = dot(normalize(vNormal), normalize(uDirLightDirection));
            float wrapDiffuse = clamp((nDotL + 0.20) / 1.20, 0.0, 1.0);
            vec3 litLinear = baseCol * (uAmbientLightColor + uDirLightColor * wrapDiffuse);

            // Match the planet shader's linear-to-sRGB gamma curve
            vec3 litColor = pow(clamp(litLinear, 0.0, 1.0), vec3(1.0 / 2.2));
            FragColor = vec4(litColor, density * uCloudOpacity);        }
        """.TrimStart();

}
