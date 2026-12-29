using GlmSharp;
using System;

namespace Helion.Render.OpenGL.Renderers.Legacy.World.Shader;

[Flags]
public enum FragColorFunctionOptions
{
    None,
    AddAlpha = 1,
    Alpha = 2,
    Fuzz = 4,
    Colormap = 8,
    VertexGapClampUV = 16,
    Brightmaps = 32,
    Parallax = 64,
    EntityShade = 128,
    Spotlight = 256
}

public enum ColorMapFetchContext { Default, Hud, Entity }

public enum OitOptions
{
    None,
    OitTransparentPass,
    OitCompositePass,
    OitFuzzRefractionPass,
    DirectBlend
}

public enum FuzzRefractionOptions
{
    Hud,
    World
}

public class FragFunction
{
    public static string VertexDistVar3D => "in float dist3D;";

    public static string OitFragVariables(OitOptions options)
    {
        switch (options)
        {
            case OitOptions.OitTransparentPass:
                return @"
                  layout (location = 0) out vec4 accum;
                  layout (location = 1) out vec2 accumCount;
                  layout (location = 2) out float outFuzz;
                ";
            case OitOptions.OitCompositePass:
                return @"
                    uniform sampler2D accum;
                    uniform sampler2D accumCount;

                    // get the max value between three values
                    float max3(vec3 v) 
                    {
	                    return max(max(v.x, v.y), v.z);
                    }
                    ";
            case OitOptions.OitFuzzRefractionPass:
                return @"
                    uniform sampler2D accum;
                    uniform sampler2D accumCount;
                    uniform sampler2D fuzzTexture;
                    uniform sampler2D opaqueTexture;

                    float max3(vec3 v) 
                    {
	                    return max(max(v.x, v.y), v.z);
                    }
                    ";
            default:
                return "";
        }
    }

    public static string FuzzFunction =>
        @"        
        // These two functions are found here:
        // https://gist.github.com/patriciogonzalezvivo/670c22f3966e662d2f83
        float rand(vec2 n) {
            return fract(sin(dot(n, vec2(12.9898, 4.1414))) * 43758.5453);
        }

        float noise(vec2 p) {
            vec2 ip = floor(p);
            vec2 u = fract(p);
            u = u * u * (3.0 - 2.0 * u);

            float res = mix(
	            mix(rand(ip), rand(ip + vec2(1.0, 0.0)), u.x),
	            mix(rand(ip + vec2(0.0, 1.0)), rand(ip + vec2(1.0, 1.0)), u.x), u.y);
            return res * res;
        }";

    public static string AlphaFlag(bool lightLevel)
    {
        if (ShaderVars.PaletteColorMode)
            return "";

        return
            @"
            // Check for the reserved alpha value to indicate a full bright pixel.
            float fullBrightFlag = float(fragColor.w == 0.9960784313725490196078431372549);
            " + (lightLevel ? "lightLevel = mix(lightLevel, 1, fullBrightFlag);\n" : "") +
            "fragColor.w = mix(fragColor.w, 1, fullBrightFlag);\n";
    }

    public static string ColorMapFetch(bool lightLevel, ColorMapFetchContext ctx)
    {
        if (!ShaderVars.PaletteColorMode)
            return "";

        string indexAdd = lightLevel ?
            // sectorColorMapIndexFrag is overriding the colormapIndex uniform
            // Only use brightmap if grayscale to increase the light level
            @"
            ${BrigthmapFetch}

            int useColormap = int(mix(colormapIndex, sectorColorMapIndexFrag.r, float(sectorColorMapIndexFrag.r > 0)));
            ${EntityColorMapFrag}
            int usePalette = paletteIndex;
            int lightLevelOffset = (lightColorIndex * 256);
            lightLevelOffset = int(mix(lightLevelOffset, 32 * 256, float(hasInvulnerability)));"
            .Replace("${EntityColorMapFrag}", ctx == ColorMapFetchContext.Entity ?
                // if useColormap is not default(0) then override with the uniform colormap. This overrides translations with boom colormaps etc.
                @"useColormap = int(mix(useColormap, colorMapTranslationFrag, float(useColormap == 0)));"
                : "")
            .Replace("${BrigthmapFetch}", BrightMapLightColorIndexFetch("texUV"))

            :

            @"
            int useColormap = colormapIndex${HudClearColorMap};
            int usePalette = paletteIndex;
            ${LightOffset}
            lightLevelOffset = int(mix(lightLevelOffset, 32 * 256, float(hasInvulnerability${HudDrawColorMapFrag})));
            ${HudClearPalette}"
            .Replace("${HudClearColorMap}", ctx == ColorMapFetchContext.Hud && ShaderVars.PaletteColorMode ? "* int(drawColorMapFrag)" : "")
            .Replace("${HudDrawColorMapFrag}", ctx == ColorMapFetchContext.Hud ? "* drawColorMapFrag" : "")
            .Replace("${HudClearPalette}", ctx == ColorMapFetchContext.Hud && ShaderVars.PaletteColorMode ?
                @"usePalette = int(mix(0, usePalette, float(drawPaletteFrag)));"
                : "")
            .Replace("${LightOffset}", ctx == ColorMapFetchContext.Hud ?
                @"
                int lightColorIndex = int(hudColorMapIndexFrag);
                ${BrigthmapFetch}
                int lightLevelOffset = lightColorIndex * 256;"
                .Replace("${BrigthmapFetch}", BrightMapLightColorIndexFetch("uvFrag.st"))
                :
                "int lightLevelOffset = 0;");

        // Use the alpha flag to indicate we need to fetch from the colormap buffer since we don't need it for fullbright.
        return @"
                const int paletteSize = 256 * 34;
                const int colormapSize = paletteSize * 14;
                float colormapFetchFlag = float(fragColor.w == 0.9960784313725490196078431372549);                
                fragColor.w = mix(fragColor.w, 1, colormapFetchFlag);
                ${IndexAdd}
                int texIndex = lightLevelOffset + (useColormap * colormapSize) + (usePalette * paletteSize + int(fragColor.r * 255.0));
                vec3 fetchColor = texelFetch(colormapTexture, texIndex).rgb;
                fragColor.rgb = mix(fragColor.rgb, fetchColor, vec3(colormapFetchFlag, colormapFetchFlag, colormapFetchFlag));
                "
                .Replace("${IndexAdd}", indexAdd);
    }

    static string BrightMapLightColorIndexFetch(string uvVar) =>
        @$"
            vec3 brightColor = texture(brightmapTexture, vec3({uvVar}, boundTextureIndex)).rgb;
            float hasBrightColor = float(brightColor.r != 0 && brightColor.r == brightColor.g && brightColor.g == brightColor.b);
            lightColorIndex = int(mix(lightColorIndex, min(int((1 - brightColor.r) * 31), lightColorIndex), hasBrightColor));
        ";

    public static string ParallaxFunction => @"
        vec2 applyParallax(vec2 baseUV, out bool parallaxApplied) {
            parallaxApplied = false;
            if (useParallax == 0 || dist3D > 1024.0)
                return baseUV;

            vec4 hSample = texture(heightmapTexture, vec3(baseUV, boundTextureIndex));
            if (hSample.a < 0.5)
                return baseUV;

            vec3 dp1 = dFdx(worldPosFrag);
            vec3 dp2 = dFdy(worldPosFrag);
            vec2 duv1 = dFdx(uvFrag);
            vec2 duv2 = dFdy(uvFrag);

            vec3 n = cross(dp1, dp2);
            float nLenSq = dot(n, n);
            if (nLenSq < 1e-10)
                return baseUV;
            n *= inversesqrt(nLenSq);

            // Cotangent frame: T aligns with +u, B aligns with +v, N faces the camera
            vec3 dp2perp = cross(dp2, n);
            vec3 dp1perp = cross(n, dp1);
            vec3 t = dp2perp * duv1.x + dp1perp * duv2.x;
            vec3 b = dp2perp * duv1.y + dp1perp * duv2.y;
            float maxTB = max(dot(t, t), dot(b, b));
            if (maxTB < 1e-12)
                return baseUV;
            float invmax = inversesqrt(maxTB);
            mat3 tbn = mat3(t * invmax, b * invmax, n);

            vec3 V = normalize(transpose(tbn) * (worldViewPos - worldPosFrag));
            if (V.z < 0.0)
                V = -V;

            const float parallaxScale = 0.28;
            const float minLayers = 10.0;
            const float maxLayers = 16.0;
            float numLayers = mix(maxLayers, minLayers, clamp(abs(V.z), 0.0, 1.0));
            float layerDepth = 1.0 / numLayers;
            float currentLayerDepth = 0.0;

            vec2 texSize = vec2(textureSize(boundTexture, 0).xy) / max(textureUpscaleFactor, 1.0);
            vec2 aspectUV = vec2(64.0) / max(texSize, vec2(1.0));
            vec2 P = (V.xy / max(V.z, 0.35)) * parallaxScale * aspectUV;
            vec2 deltaTexCoords = P / numLayers;

            vec2 currentTexCoords = baseUV + (P * 0.07);
            float currentDepthMapValue = 0.5 - texture(heightmapTexture, vec3(currentTexCoords, boundTextureIndex)).r;

            for (int step = 0; step < 16; step++) {
                if (currentLayerDepth >= currentDepthMapValue)
                    break;
                currentTexCoords -= deltaTexCoords;
                currentDepthMapValue = 0.5 - texture(heightmapTexture, vec3(currentTexCoords, boundTextureIndex)).r;
                currentLayerDepth += layerDepth;
            }

            deltaTexCoords *= 0.5;
            layerDepth *= 0.5;
            currentTexCoords += deltaTexCoords;
            currentLayerDepth -= layerDepth;

            for (int r = 0; r < 10; r++) {
                float h = 0.5 - texture(heightmapTexture, vec3(currentTexCoords, boundTextureIndex)).r;
                deltaTexCoords *= 0.5;
                layerDepth *= 0.5;
                if (h > currentLayerDepth) {
                    currentTexCoords -= deltaTexCoords;
                    currentLayerDepth += layerDepth;
                } else {
                    currentTexCoords += deltaTexCoords;
                    currentLayerDepth -= layerDepth;
                }
            }

            parallaxApplied = true;
            return currentTexCoords - (P * 0.01);
        }
    ";

    private static string GetTextureMappingClamp(FragColorFunctionOptions options)
    {
        bool clamp = (options & FragColorFunctionOptions.VertexGapClampUV) != 0;
        bool parallax = (options & FragColorFunctionOptions.Parallax) != 0;

        if (parallax && clamp)
            return @"bool _parallaxApplied = false;
        vec2 texUV = applyParallax(uvFrag, _parallaxApplied);
        if (!_parallaxApplied) texUV = clamp(texUV, uvClampMinFrag, uvClampMaxFrag);";
        if (parallax)
            return @"bool _parallaxApplied = false;
        vec2 texUV = applyParallax(uvFrag, _parallaxApplied);";
        if (clamp)
            return @"vec2 texUV = clamp(uvFrag, uvClampMinFrag, uvClampMaxFrag);";

        return "vec2 texUV = uvFrag;";
    }

    public static string FragColorFunction(FragColorFunctionOptions options, ColorMapFetchContext ctx = ColorMapFetchContext.Default,
        OitOptions oitOptions = OitOptions.None, string postProcess = "", bool applyPowerupColormap = true)
    {
        var declareFragColor = oitOptions == OitOptions.OitTransparentPass ? "vec4 fragColor" : "fragColor";
        var textureMappingClamp = GetTextureMappingClamp(options);

        var fragColor = @$"
        {textureMappingClamp}
        {declareFragColor} = texture(boundTexture, vec3(texUV, boundTextureIndex));";

        return
            fragColor +
            ((options & FragColorFunctionOptions.Colormap) != 0 ? ColorMapFetch(true, ctx) : "")
            + AlphaFlag(true) +
            GetEntityStencilShade(options) +
            GetBrightMapBlend(options) +
            ((options & FragColorFunctionOptions.AddAlpha) != 0 ?
                @"fragColor.w = clamp(fragColor.w * alphaFrag + addAlphaFrag, 0.0, 1.0);"
                +
                GetClearAlpha(oitOptions)
                :
                "") +
            ((options & FragColorFunctionOptions.Alpha) != 0 ?
                "\nfragColor.w *= alphaFrag;" :
                "") +
            @"
            if (fragColor.w <= 0.0)
                discard;

            fragColor.rgb *= min(colorMix, 1);
"
            + GetSectorColor(ctx, oitOptions)
            + InvulnerabilityFragColor
            + (oitOptions == OitOptions.DirectBlend ? "" : GammaCorrection())
            + postProcess
            + (applyPowerupColormap ? PowerupColormapFragColor : "")
            + Oit(oitOptions, options);
    }

    private static string GetEntityStencilShade(FragColorFunctionOptions options)
    {
        if ((options & FragColorFunctionOptions.EntityShade) == 0)
            return "";

        return @"
            if (shadeColorFrag.a > 2.5) {
                fragColor.w *= dot(fragColor.rgb, vec3(0.299, 0.587, 0.114));
                fragColor.rgb = shadeColorFrag.rgb;
            } else if (shadeColorFrag.a > 1.5) {
                fragColor.rgb = shadeColorFrag.rgb;
            }";
    }

    private static string GetSectorColor(ColorMapFetchContext ctx, OitOptions oitOptions)
    {
        // If b channel is -1 then r channel is colormap index. if b channel is >= 0 then the rgb values are a true color mix.
        // This is to support Sector_SetColor to have true color mixes when still using palette color mode.
        var colorMapFrag = "fragColor.rgb *= mix(vec3(1), min(sectorColorMapIndexFrag, 1), float(sectorColorMapIndexFrag.b >= 0));";

        // Direct additive/subtractive sprites fade toward black in fog rather than mixing fog color onto black backgrounds.
        var fogBlend = oitOptions == OitOptions.DirectBlend
            ? "fragColor.rgb *= (1.0 - fogFactor);"
            : "fragColor.rgb = mix(fragColor.rgb, sectorFogColorFrag.rgb, fogFactor);";

        var fogFrag =
            $@" 
                float fogFactor = clamp(mix(1.0 - exp(-sectorFogColorFrag.a * dist3D), 0.5, float(useSectorFog == {ShaderUniforms.ViewBlendFog})), 0.0, 1.0);
                {fogBlend}
            "
            // Fog barriers need to ignore texture color and just apply fog color + factor directly. Only relevant to the OIT transparent pass for level geometry.
            + ((oitOptions != OitOptions.OitTransparentPass || ctx == ColorMapFetchContext.Entity) ? "" : "fragColor.rgba = mix(fragColor.rgba, vec4(sectorFogColorFrag.rgb, fogFactor), fogBarrier);");

        var fragColor = "";
        if (ShaderVars.FetchSectorColorMap)
            fragColor += colorMapFrag;
        if (ShaderVars.FetchSectorFog)
            fragColor += fogFrag;
        else
            fragColor += "float fogFactor = 0.0;";

        return fragColor;
    }

    private static string GetBrightMapBlend(FragColorFunctionOptions options)
    {
        bool hasSpotlight = (options & FragColorFunctionOptions.Spotlight) != 0;

        if (ShaderVars.PaletteColorMode)
        {
            string paletteBlend = "\n";
            if ((options & FragColorFunctionOptions.EntityShade) != 0)
            {
                paletteBlend += @"
            if (shadeColorFrag.a > 1.5)
                fragColor.rgb *= clamp(float(colorMaps - lightColorIndex) / float(colorMaps), 0.0, 1.0);";
            }
            if (hasSpotlight)
                paletteBlend += "\n            fragColor.rgb *= spotlightPaletteTint;";
            return paletteBlend;
        }

        string dynamicLight = hasSpotlight ? " + spotlightLight" : "";

        if ((options & FragColorFunctionOptions.Brightmaps) == 0)
        {
            return hasSpotlight
                ? "fragColor.rgb *= clamp(vec3(lightLevel) + spotlightLight, vec3(0.0), vec3(1.0));"
                : "fragColor.rgb *= lightLevel;";
        }

        string baseLight = hasSpotlight
            ? "clamp(vec3(lightLevel) + spotlightLight, vec3(0.0), vec3(1.0))"
            : "lightLevel";

        if ((options & FragColorFunctionOptions.EntityShade) != 0)
        {
            return $@"
            if (useBrightmaps == 1 && shadeColorFrag.a < 1.5)
                fragColor.rgb *= clamp(texture(brightmapTexture, vec3(texUV, boundTextureIndex)).rgb + vec3(lightLevel){dynamicLight}, vec3(0.0), vec3(1.0));
            else
                fragColor.rgb *= {baseLight};";
        }

        return $@"
            if (useBrightmaps == 1)
                fragColor.rgb *= clamp(texture(brightmapTexture, vec3(texUV, boundTextureIndex)).rgb + vec3(lightLevel){dynamicLight}, vec3(0.0), vec3(1.0));
            else
                fragColor.rgb *= {baseLight};";
    }

    private static string GetClearAlpha(OitOptions oitOptions)
    {
        if (oitOptions != OitOptions.None)
            return "";

        return @"// Don't write partially transparent pixels for two-sided middle to fix issues with texture filtering.
                fragColor.w = mix(mix(0.0, 1.0, float(fragColor.a > 0.5)), fragColor.w, addAlphaFrag);";
    }

    private static string FuzzDist(FuzzRefractionOptions options) =>
        options == FuzzRefractionOptions.World ? "fuzzDist" : "1";

    public static string FuzzRefractionFunction(FuzzRefractionOptions options)
    {
        return @"
                ivec2 coords = ivec2(gl_FragCoord.x, gl_FragCoord.y);

                float fuzzDistStep = ceil((fuzzDiv/(max(1, " + FuzzDist(options) + @" / 96))));
                vec2 blockCoordinate = floor(coords / fuzzDistStep);
                float fuzzAlpha = clamp(noise(blockCoordinate * fuzzFrac), 0.2, 0.8);
                float offsetX = mix(-1, 1, float(fuzzAlpha > 0.3)) * int(fuzzDistStep * 4);
                float offsetY = mix(1, -1, float(fuzzAlpha < 0.4)) * int(fuzzDistStep * 4);
                float flipX = mix(1, -1, float(fuzzAlpha > 0.5));
                float flipY = mix(1, -1, float(fuzzAlpha < 0.35));
                float clearOffset = mix(1, 0, float(fuzzAlpha < 0.25));

                ${FuzzRefractCoords}

                ${FuzzRefractTexture}
                
                vec3 color = texelFetch(opaqueTexture, refractCoords, 0).rgb;
                fragColor = vec4(color, 1);

                ${FuzzRefractFragColor}
            "
            .Replace("${FuzzRefractTexture}",
                // Don't pull pixels where fuzz wasn't written and don't refract past threshold
                options == FuzzRefractionOptions.World ?
                @"float fuzz = texelFetch(fuzzTexture, refractCoords, 0).r;
                refractCoords = ivec2(mix(coords, refractCoords, fuzz));
                refractCoords = ivec2(mix(coords, refractCoords, float(dist2D < 800.0)));
                "
                :
                "")
            .Replace("${FuzzRefractFragColor}",
                options == FuzzRefractionOptions.World ?
                @"  
                if (renderFuzzRefractionColor > 0) {
                    if (fuzzAlpha < 0.4)
                        discard;
                    
                    vec4 fuzzColor = vec4(mix(color, ${FuzzBlackColor}, fuzzAlpha), 1);
                    vec2 counter = texelFetch(accumCount, refractCoords, 0).rg;
                    float alphaComponent = counter.r;
                    float countComponent = counter.g;
                    
                    vec4 accumulation = texelFetch(accum, refractCoords, 0);
                    
                    // Modified alpha so the fuzz effect pixels don't overly pop
                    float weight = max(exp(-dist3D * 0.0007), 0.16);
                    vec4 weightColor = vec4(fuzzColor.rgb * fuzzAlpha, fuzzAlpha * 0.9) * weight;

                    accumulation += weightColor;
                    alphaComponent += fuzzAlpha;
                    countComponent += 1;
                    
                    if (isinf(max3(abs(accumulation.rgb)))) 
                      accumulation.rgb = vec3(accumulation.a);
                    
                    vec3 average_color = accumulation.rgb / max(accumulation.a, 0.00001f);
                    fragColor = vec4(average_color, alphaComponent / countComponent);
                    // The original fragColor from the texture is mixed with the fog but is overwritten in this statement so it has to be remixed.
                    fragColor.rgb = mix(fragColor.rgb, sectorFogColorFrag.rgb, fogFactor);
                    // Increase alpha as the fog becomes more dense. Otherwise the fog color pops out too much when blending with other background colors.
                    fragColor.a *= (1 - (fogFactor * 0.5));
                }"
                :
                @"
                fragColor = mix(
                    vec4(${FuzzBlackColor}, fuzzAlpha), 
                    vec4(mix(color, ${FuzzBlackColor}, fuzzAlpha * 0.6), 1), 
                    float(fuzzRefraction)
                );"
                )
            //@"fragColor = vec4(mix(color, ${FuzzBlackColor}, fuzzAlpha * 0.6), 1);")
            .Replace("${FuzzBlackColor}",
                // Fetch black color from current palette. This takes the pre-blended black color with red/yellow/green palettes.
                ShaderVars.PaletteColorMode ?
                "texelFetch(colormapTexture, usePalette * paletteSize + blackColorMapIndex).rgb" :
                "vec3(0, 0, 0)")
            .Replace("${FuzzRefractCoords}", options == FuzzRefractionOptions.World ?
            @"      ivec2 refractCoords = ivec2(
                    clamp(coords.x + (offsetX*clearOffset*flipX), 0, screenBounds.x), 
                    clamp(coords.y + (offsetY*clearOffset*flipY), 0, screenBounds.y));"
            :
            @"      ivec2 refractCoords = ivec2(
                    clamp((coords.x + (offsetX*clearOffset*flipX)) * fuzzSampleFactor.x + fuzzSampleOffset.x, 0, screenBounds.x), 
                    clamp((coords.y + (offsetY*clearOffset*flipY)) * fuzzSampleFactor.y + fuzzSampleOffset.y, 0, screenBounds.y));");
    }

    private static string Oit(OitOptions options, FragColorFunctionOptions fragColorOptions)
    {
        if (options == OitOptions.None)
            return @"";

        if (options == OitOptions.DirectBlend)
            return "\nfragColor.rgb = min(fragColor.rgb, vec3(colorClamp));";

        if (options == OitOptions.OitTransparentPass)
            return // Capping to 0.16 = ~2600 map units. Prevents far objects from being completely dominated by near objects.                
                "float weight = max(exp(-dist3D * 0.0007), 0.16);" +
                ((fragColorOptions & FragColorFunctionOptions.Fuzz) != 0 ?
                @"
                outFuzz = fuzzFrag;
                float weightClear = mix(1, 0, fuzzFrag - renderFuzz);
                " : "const float weightClear = 1;")
                + @"
                accum = vec4(min(fragColor.rgb, vec3(colorClamp)) * fragColor.a, fragColor.a) * weight * weightClear;
                accumCount = vec2(fragColor.a * weightClear, 1 * weightClear);";

        if (options == OitOptions.OitFuzzRefractionPass)
            return FuzzRefractionFunction(FuzzRefractionOptions.World);

        return @"
            ivec2 coords = ivec2(gl_FragCoord.xy);

            // r is accumulated alpha, g is accumulation count
            vec2 counter = texelFetch(accumCount, coords, 0).rg;
            float alphaComponent = counter.r;
            float countComponent = counter.g;

            if (countComponent == 0)
                discard;

	        vec4 accumulation = texelFetch(accum, coords, 0);
	        if (isinf(max3(abs(accumulation.rgb)))) 
		        accumulation.rgb = vec3(accumulation.a);

	        // prevent floating point precision bug
	        vec3 average_color = accumulation.rgb / max(accumulation.a, 0.00001f);
            
	        fragColor = vec4(average_color, clamp(alphaComponent / countComponent, 0.0, 1.0));";
    }

    public static string GammaCorrection() => "fragColor.rgb += vec3(gammaCorrection);";

    public static string InvulnerabilityFragColor => ShaderVars.PaletteColorMode ? "" :
        """
        if (hasInvulnerability != 0)
        {
            {InvulnerabilityFragColorInner}
        }
        """.Replace("{InvulnerabilityFragColorInner}", InvulnerabilityFragColorInner);

    public static string InvulnerabilityFragColorInner => ShaderVars.PaletteColorMode ? "" :
        """
        float gray = fragColor.x * 0.299 + fragColor.y * 0.587 + fragColor.z * 0.144;
        gray = 1 - gray;
        """
        + (!ShaderVars.EmulateInvulnerabilityColorMap
        ? """
        fragColor.xyz = vec3(gray, gray, gray);
        """ : """
        // Map brightness to white + white + gray ramp (32x) + low grays (3x) + black
        // in invuln color map, to emulate palette mode's invuln effect.
        // These grays are not completely evenly spaced (most are 8 apart,
        // some are 4), but it's even enough to work.
        // Since some colormaps customize non-gray colors instead of just
        // mapping to brightness, the degree to which the original effect
        // is matched can vary by WAD.
        const float maxIndex = 38 - 1;
        int indexA = int(gray * maxIndex);
        int indexB = indexA + 1;
        float localPos = (gray - float(indexA) / maxIndex) * maxIndex;

        // [ 0,  1] => [ 4,   4]
        // [ 2, 33] => [80, 111]
        // [34, 36] => [ 5,   7]
        // [37, 37] => [ 0,   0]
        if (indexA <= 1) { indexA = 4; }
        else if (indexA <= 33) { indexA += 78; }
        else if (indexA <= 36) { indexA -= 29; }
        else { indexA = 0; }
        if (indexB <= 1) { indexB = 4; }
        else if (indexB <= 33) { indexB += 78; }
        else if (indexB <= 36) { indexB -= 29; }
        else { indexB = 0; }

        const int colorMapOffset = 256 * 32; // invuln colormap start
        vec3 blendA = texelFetch(colormapTexture, colorMapOffset + indexA).rgb;
        vec3 blendB = texelFetch(colormapTexture, colorMapOffset + indexB).rgb;
        fragColor.rgb = mix(blendA, blendB, localPos);
        """);

    public static string PowerupColormapFragVariables =>
        "uniform int hasPowerupColormap; uniform vec3 powerupColormapStart; uniform vec3 powerupColormapEnd;";

    public static string PowerupColormapFragColorInner =>
        """
        float cmGray = clamp(dot(fragColor.rgb, vec3(0.299, 0.587, 0.114)), 0.0, 1.0);
        fragColor.rgb = clamp(mix(powerupColormapStart, powerupColormapEnd, cmGray), 0.0, 1.0);
        """;

    public static string PowerupColormapFragColor =>
        """
        if (hasPowerupColormap != 0)
        {
            {PowerupColormapFragColorInner}
        }
        """.Replace("{PowerupColormapFragColorInner}", PowerupColormapFragColorInner);

    public static string VertexGapVariables => "flat in vec2 uvClampMinFrag; flat in vec2 uvClampMaxFrag;";
}
