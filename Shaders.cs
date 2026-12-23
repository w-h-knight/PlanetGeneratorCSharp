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

        uniform vec3 uAmbientLightColor;
        uniform vec3 uDirLightColor;
        uniform vec3 uDirLightDirection;
        uniform vec3 uEmissive;
        uniform float uEmissiveScale;
        uniform float uOpacity;

        out vec4 FragColor;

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

            // High-frequency procedural surface grain eliminates close-up triangle faceting
            float grain = fbmDetail(dir * 95.0) - 0.5;
            vec3 baseCol = clamp(vColor * (1.0 + grain * 0.16), 0.0, 1.0);

            // Subtle specular glint on water surfaces (where blue channel dominates)
            float isWater = smoothstep(0.05, 0.20, vColor.b - max(vColor.r, vColor.g));
            vec3 viewDir = normalize(-vWorldPos);
            vec3 halfVec = normalize(lDir + viewDir);
            float spec = pow(max(dot(n, halfVec), 0.0), 32.0) * isWater * 0.25;

            float diff = max(dot(n, lDir), 0.0);
            vec3 lighting = uAmbientLightColor + uDirLightColor * diff + uEmissive * uEmissiveScale;
            vec3 finalColor = baseCol * lighting + uDirLightColor * spec;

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
        in vec2 vWeather; // x = CloudCover [0..1], y = PrecipitationRate [0..1]
        in vec3 vWind;

        uniform vec3 uDirLightDirection;
        uniform vec3 uDirLightColor;
        uniform vec3 uAmbientLightColor;
        uniform float uCloudOpacity;
        uniform float uTime;

        out vec4 FragColor;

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
            for (int i = 0; i < 4; i++)
            {
                v += a * noise3D(p);
                p = p * 2.07 + vec3(0.13);
                a *= 0.5;
            }
            return v;
        }

        // Divergence-free 3D curl noise via finite differences for swirling Coriolis eddies
        vec3 curlNoise3D(vec3 p)
        {
            const float e = 0.08;
            vec3 dx = vec3(e, 0.0, 0.0);
            vec3 dy = vec3(0.0, e, 0.0);
            vec3 dz = vec3(0.0, 0.0, e);

            // Three decorrelated scalar potentials
            vec3 o1 = vec3(17.3, 41.9, 11.2);
            vec3 o2 = vec3(53.1, 19.7, 83.4);
            vec3 o3 = vec3(29.8, 71.3, 37.6);

            float p1_y1 = fbm(p + dy + o1), p1_y0 = fbm(p - dy + o1);
            float p1_z1 = fbm(p + dz + o1), p1_z0 = fbm(p - dz + o1);

            float p2_x1 = fbm(p + dx + o2), p2_x0 = fbm(p - dx + o2);
            float p2_z1 = fbm(p + dz + o2), p2_z0 = fbm(p - dz + o2);

            float p3_x1 = fbm(p + dx + o3), p3_x0 = fbm(p - dx + o3);
            float p3_y1 = fbm(p + dy + o3), p3_y0 = fbm(p - dy + o3);

            float x = (p3_y1 - p3_y0) - (p2_z1 - p2_z0);
            float y = (p1_z1 - p1_z0) - (p3_x1 - p3_x0);
            float z = (p2_x1 - p2_x0) - (p1_y1 - p1_y0);

            return vec3(x, y, z) / (2.0 * e);
        }

        // Evaluates curl-warped cloud filaments at a given flow-advected coordinate
        float sampleCloudField(vec3 dir, vec3 flowShift, float hemiSign)
        {
            vec3 basePos = dir * 4.2 - flowShift;

            // Curl vortex distortion twists cloud bands into swirling cyclonic arms
            vec3 curl = curlNoise3D(basePos * 0.85);
            // Project curl onto sphere tangent plane and bias rotation by hemisphere Coriolis sign
            curl -= dot(curl, dir) * dir;
            vec3 swirledPos = basePos + curl * (0.55 * (0.4 + 0.6 * abs(hemiSign)));

            float macroBand = fbm(swirledPos);
            float fineWisps = fbm(swirledPos * 2.6 + curl * 0.35);
            return macroBand * 0.68 + fineWisps * 0.32;
        }

        void main()
        {
            vec3 dir = normalize(vWorldPos);
            float hemiSign = clamp(dir.y * 2.5, -1.0, 1.0);

            // Dual-phase flow mapping: two half-cycle offset layers cross-fade smoothly
            // so clouds stream continuously along vWind with zero coordinate stretching
            float cycleSpeed = uTime * 0.035;
            float phase0 = fract(cycleSpeed);
            float phase1 = fract(cycleSpeed + 0.5);
            float blend = abs(2.0 * phase0 - 1.0); // 0 at phase0=0.5, 1 at phase0=0 or 1

            vec3 windVec = vWind * 0.65;
            float field0 = sampleCloudField(dir, windVec * phase0, hemiSign);
            float field1 = sampleCloudField(dir, windVec * phase1, hemiSign);
            float cloudStructure = mix(field0, field1, blend);

            // Combine CPU weather moisture/storm signal with global curl-swirled cloud bands
            // so clear skies open up between swirling cyclone arms and continents get realistic cover
            float weatherBoost = clamp(vWeather.x * 0.55 + vWeather.y * 0.45, 0.0, 1.0);
            float combined = cloudStructure * (0.72 + 0.48 * weatherBoost);

            float density = smoothstep(0.54, 0.84, combined);
            if (density <= 0.02) discard;

            // Storm cores darken slightly where precipitation is active
            vec3 brightCloud = vec3(0.97, 0.98, 1.0);
            vec3 stormCloud  = vec3(0.58, 0.62, 0.69);
            float stormFactor = clamp(vWeather.y * 1.1 + smoothstep(0.72, 0.88, combined) * 0.45, 0.0, 1.0);
            vec3 baseCol = mix(brightCloud, stormCloud, stormFactor);

            // Soft wrap lighting for smooth day/night terminator transition
            float nDotL = dot(normalize(vNormal), normalize(uDirLightDirection));
            float wrapDiffuse = clamp((nDotL + 0.35) / 1.35, 0.0, 1.0);
            vec3 litColor = baseCol * (uAmbientLightColor * 1.15 + uDirLightColor * wrapDiffuse);

            FragColor = vec4(litColor, density * uCloudOpacity);
        }
        """.TrimStart();

}
