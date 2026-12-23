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
        in vec2 vWeather; // x = CloudCover, y = PrecipitationRate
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

        void main()
        {
            float cover = vWeather.x;
            if (cover <= 0.02) discard;

            vec3 dir = normalize(vWorldPos);

            // Advect and curl cloud wisps directly along the local Coriolis wind vector
            float phase = fract(uTime * 0.04);
            vec3 flowOffset = vWind * phase * 0.45;
            float baseWisps = fbm(dir * 12.0 - flowOffset);
            float spiralWisps = fbm(dir * 26.0 - flowOffset * 1.8 + vec3(baseWisps * 0.55));
            float wisps = baseWisps * 0.60 + spiralWisps * 0.40;

            float density = smoothstep(0.36, 0.88, cover * (0.50 + 0.85 * wisps));
            if (density <= 0.02) discard;

            // Storm clouds darken when actively precipitating
            vec3 brightCloud = vec3(0.97, 0.98, 1.0);
            vec3 stormCloud  = vec3(0.56, 0.60, 0.67);
            vec3 baseCol = mix(brightCloud, stormCloud, clamp(vWeather.y * 1.2, 0.0, 1.0));

            // Soft wrap lighting so clouds stay luminous near the terminator
            float nDotL = dot(normalize(vNormal), normalize(uDirLightDirection));
            float wrapDiffuse = clamp((nDotL + 0.35) / 1.35, 0.0, 1.0);
            vec3 litColor = baseCol * (uAmbientLightColor * 1.15 + uDirLightColor * wrapDiffuse);

            FragColor = vec4(litColor, density * uCloudOpacity);
        }
        """.TrimStart();

}
