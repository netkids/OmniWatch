namespace OmniWatch.AI.Services;

public enum EnhancementPreset
{
    AutoBest = 0,
    NightPlateAntiGlare = 1,
    FaceClarity = 2,
    ExtremeSharpen = 3
}

public sealed record ImageEnhanceOptions(
    double UpscaleFactor = 3.0,
    double RotationDegrees = 0.0,
    double HorizontalKeystone = 0.0,
    double VerticalKeystone = 0.0,
    double Gamma = 1.15,
    double Contrast = 1.25,
    double SharpenStrength = 1.20,
    double DenoiseStrength = 0.45,
    bool EnableLocalContrast = true);

public sealed record EnhancedImageResult(
    byte[] BgraPixels,
    int Width,
    int Height);

/// <summary>
/// Pure C# high-precision forensic image enhancement pipeline for cropped CCTV regions
/// (license plates &amp; faces):
/// - Bilinear / Bicubic-quality supersampling upscale + arbitrary-angle deskew rotation
/// - Edge-preserving bilateral denoise (removes night high-ISO grain without blurring text/faces)
/// - Local contrast equalization + dynamic percentile stretch + anti-glare gamma
/// - Multi-scale Unsharp Mask sharpening
/// </summary>
public static class ForensicImageEnhancer
{
    public static ImageEnhanceOptions GetPreset(EnhancementPreset preset) => preset switch
    {
        EnhancementPreset.NightPlateAntiGlare => new ImageEnhanceOptions(
            UpscaleFactor: 3.5, RotationDegrees: 0, Gamma: 1.48, Contrast: 1.45, SharpenStrength: 1.55, DenoiseStrength: 0.40, EnableLocalContrast: true),
        EnhancementPreset.FaceClarity => new ImageEnhanceOptions(
            UpscaleFactor: 3.0, RotationDegrees: 0, Gamma: 0.88, Contrast: 1.18, SharpenStrength: 0.90, DenoiseStrength: 0.70, EnableLocalContrast: true),
        EnhancementPreset.ExtremeSharpen => new ImageEnhanceOptions(
            UpscaleFactor: 4.0, RotationDegrees: 0, Gamma: 1.25, Contrast: 1.55, SharpenStrength: 2.10, DenoiseStrength: 0.30, EnableLocalContrast: true),
        _ => new ImageEnhanceOptions(
            UpscaleFactor: 3.0, RotationDegrees: 0, Gamma: 1.12, Contrast: 1.25, SharpenStrength: 1.25, DenoiseStrength: 0.45, EnableLocalContrast: true)
    };

    /// <summary>
    /// Crops a normalized (0..1) region from a BGRA frame with optional upscale, rotation,
    /// and horizontal/vertical perspective keystone correction (for angled roadside plates).
    /// </summary>
    public static EnhancedImageResult CropRegion(
        byte[] srcBgra,
        int srcWidth,
        int srcHeight,
        float normX,
        float normY,
        float normW,
        float normH,
        double upscaleFactor = 1.0,
        double rotationDegrees = 0.0,
        int maxDimension = 1280,
        double horizontalKeystone = 0.0,
        double verticalKeystone = 0.0)
    {
        int rx = Math.Clamp((int)MathF.Floor(normX * srcWidth), 0, Math.Max(0, srcWidth - 2));
        int ry = Math.Clamp((int)MathF.Floor(normY * srcHeight), 0, Math.Max(0, srcHeight - 2));
        int rw = Math.Clamp((int)MathF.Ceiling(normW * srcWidth), 2, srcWidth - rx);
        int rh = Math.Clamp((int)MathF.Ceiling(normH * srcHeight), 2, srcHeight - ry);

        double scale = Math.Clamp(upscaleFactor, 1.0, 6.0);
        int outW = Math.Max(4, (int)Math.Round(rw * scale));
        int outH = Math.Max(4, (int)Math.Round(rh * scale));

        if (outW > maxDimension || outH > maxDimension)
        {
            double shrink = maxDimension / (double)Math.Max(outW, outH);
            outW = Math.Max(4, (int)Math.Round(outW * shrink));
            outH = Math.Max(4, (int)Math.Round(outH * shrink));
        }

        var dst = new byte[outW * outH * 4];
        float centerX = rx + rw * 0.5f;
        float centerY = ry + rh * 0.5f;
        float halfRw = rw * 0.5f;
        float halfRh = rh * 0.5f;

        float rad = (float)(-rotationDegrees * Math.PI / 180.0);
        float cosA = MathF.Cos(rad);
        float sinA = MathF.Sin(rad);
        float hKey = (float)Math.Clamp(horizontalKeystone, -0.40, 0.40);
        float vKey = (float)Math.Clamp(verticalKeystone, -0.40, 0.40);

        for (int dy = 0; dy < outH; dy++)
        {
            // Normalized coordinates in [-1, 1]
            float ny = (dy + 0.5f) / outH * 2f - 1f;
            int dstRow = dy * outW * 4;

            for (int dx = 0; dx < outW; dx++)
            {
                float nx = (dx + 0.5f) / outW * 2f - 1f;

                // Apply perspective trapezoid / keystone rectification in normalized space:
                // - hKey > 0 widens the right edge & narrows left (corrects left-angled cameras)
                // - vKey > 0 widens the bottom edge & narrows top (corrects high-mounted cameras)
                float py = ny * (1f + hKey * nx);
                float px = nx * (1f + vKey * ny);

                float lx = px * halfRw;
                float ly = py * halfRh;

                float sx = centerX + lx * cosA - ly * sinA;
                float sy = centerY + lx * sinA + ly * cosA;

                SampleBicubicBgra(srcBgra, srcWidth, srcHeight, sx, sy, out byte b, out byte g, out byte r);
                int p = dstRow + dx * 4;
                dst[p] = b;
                dst[p + 1] = g;
                dst[p + 2] = r;
                dst[p + 3] = 255;
            }
        }

        return new EnhancedImageResult(dst, outW, outH);
    }

    /// <summary>
    /// Exact 4-point perspective (3x3 Homography) rectification.
    /// Maps an arbitrary user-marked quadrilateral (TL, TR, BR, BL in normalized 0..1 coordinates
    /// relative to the input BGRA image) into a perfectly level, distortion-free rectangular image
    /// using Gaussian elimination for the 8-DOF projective transform and Catmull-Rom bicubic sampling.
    /// </summary>
    public static EnhancedImageResult WarpQuadPerspective(
        byte[] srcBgra,
        int srcWidth,
        int srcHeight,
        (float X, float Y) tl,
        (float X, float Y) tr,
        (float X, float Y) br,
        (float X, float Y) bl,
        int minOutWidth = 360,
        int maxDimension = 1200)
    {
        float x0 = tl.X * srcWidth, y0 = tl.Y * srcHeight;
        float x1 = tr.X * srcWidth, y1 = tr.Y * srcHeight;
        float x2 = br.X * srcWidth, y2 = br.Y * srcHeight;
        float x3 = bl.X * srcWidth, y3 = bl.Y * srcHeight;

        float topW = float.Hypot(x1 - x0, y1 - y0);
        float botW = float.Hypot(x2 - x3, y2 - y3);
        float leftH = float.Hypot(x3 - x0, y3 - y0);
        float rightH = float.Hypot(x2 - x1, y2 - y1);

        float estW = MathF.Max(16f, MathF.Max(topW, botW));
        float estH = MathF.Max(10f, MathF.Max(leftH, rightH));

        // Upscale neatly so small plates become crisp high-res rectangles preserving natural aspect ratio
        float scale = estW < minOutWidth ? minOutWidth / estW : 1.0f;
        int outW = Math.Clamp((int)MathF.Round(estW * scale), 32, maxDimension);
        int outH = Math.Clamp((int)MathF.Round(estH * scale), 16, maxDimension);

        if (outW > maxDimension || outH > maxDimension)
        {
            double shrink = maxDimension / (double)Math.Max(outW, outH);
            outW = Math.Max(32, (int)Math.Round(outW * shrink));
            outH = Math.Max(16, (int)Math.Round(outH * shrink));
        }

        // Solve 3x3 Homography H mapping destination rectangle [0..outW-1, 0..outH-1] -> source quad (x0..x3)
        double[] dstX = [0, outW - 1.0, outW - 1.0, 0];
        double[] dstY = [0, 0, outH - 1.0, outH - 1.0];
        double[] srcX = [x0, x1, x2, x3];
        double[] srcY = [y0, y1, y2, y3];

        var h = ComputeHomography(dstX, dstY, srcX, srcY);
        var dst = new byte[outW * outH * 4];

        for (int dy = 0; dy < outH; dy++)
        {
            int dstRow = dy * outW * 4;
            for (int dx = 0; dx < outW; dx++)
            {
                double denom = h[6] * dx + h[7] * dy + 1.0;
                if (Math.Abs(denom) < 1e-8) denom = 1e-8;
                float sx = (float)((h[0] * dx + h[1] * dy + h[2]) / denom);
                float sy = (float)((h[3] * dx + h[4] * dy + h[5]) / denom);

                SampleBicubicBgra(srcBgra, srcWidth, srcHeight, sx, sy, out byte b, out byte g, out byte r);
                int p = dstRow + dx * 4;
                dst[p] = b;
                dst[p + 1] = g;
                dst[p + 2] = r;
                dst[p + 3] = 255;
            }
        }

        return new EnhancedImageResult(dst, outW, outH);
    }

    /// <summary>
    /// Computes fast edge-gradient sharpness score (Laplacian energy) of a BGRA frame
    /// so we can automatically pick the sharpest non-blurred frame when pausing for forensic ROI marking.
    /// </summary>
    public static double ComputeSharpnessScore(byte[] bgra, int width, int height)
    {
        if (width < 16 || height < 16 || bgra.Length < width * height * 4)
            return 0;

        // Sample a 160x90 grid across the frame for <0.5ms evaluation speed
        int stepX = Math.Max(1, width / 160);
        int stepY = Math.Max(1, height / 90);
        double energy = 0;
        int samples = 0;

        for (int y = stepY; y < height - stepY; y += stepY)
        {
            int row = y * width * 4;
            int up = (y - stepY) * width * 4;
            int dn = (y + stepY) * width * 4;

            for (int x = stepX; x < width - stepX; x += stepX)
            {
                int off = x * 4;
                int c = (bgra[row + off] * 29 + bgra[row + off + 1] * 150 + bgra[row + off + 2] * 77) >> 8;
                int l = (bgra[row + off - stepX * 4] * 29 + bgra[row + off - stepX * 4 + 1] * 150 + bgra[row + off - stepX * 4 + 2] * 77) >> 8;
                int r = (bgra[row + off + stepX * 4] * 29 + bgra[row + off + stepX * 4 + 1] * 150 + bgra[row + off + stepX * 4 + 2] * 77) >> 8;
                int u = (bgra[up + off] * 29 + bgra[up + off + 1] * 150 + bgra[up + off + 2] * 77) >> 8;
                int d = (bgra[dn + off] * 29 + bgra[dn + off + 1] * 150 + bgra[dn + off + 2] * 77) >> 8;

                int lap = 4 * c - l - r - u - d;
                energy += lap * lap;
                samples++;
            }
        }

        return samples > 0 ? energy / samples : 0;
    }

    private static double[] ComputeHomography(double[] fromX, double[] fromY, double[] toX, double[] toY)
    {
        // Solve A * h = b for 8 unknowns (h0..h7, with h8 = 1)
        var a = new double[8, 9];
        for (int i = 0; i < 4; i++)
        {
            double x = fromX[i], y = fromY[i];
            double u = toX[i], v = toY[i];

            int r1 = i * 2;
            a[r1, 0] = x; a[r1, 1] = y; a[r1, 2] = 1;
            a[r1, 3] = 0; a[r1, 4] = 0; a[r1, 5] = 0;
            a[r1, 6] = -u * x; a[r1, 7] = -u * y; a[r1, 8] = u;

            int r2 = r1 + 1;
            a[r2, 0] = 0; a[r2, 1] = 0; a[r2, 2] = 0;
            a[r2, 3] = x; a[r2, 4] = y; a[r2, 5] = 1;
            a[r2, 6] = -v * x; a[r2, 7] = -v * y; a[r2, 8] = v;
        }

        // Gaussian elimination with partial pivoting
        for (int col = 0; col < 8; col++)
        {
            int pivot = col;
            double maxAbs = Math.Abs(a[col, col]);
            for (int r = col + 1; r < 8; r++)
            {
                double v = Math.Abs(a[r, col]);
                if (v > maxAbs) { maxAbs = v; pivot = r; }
            }

            if (pivot != col)
            {
                for (int c = col; c < 9; c++)
                    (a[col, c], a[pivot, c]) = (a[pivot, c], a[col, c]);
            }

            double diag = a[col, col];
            if (Math.Abs(diag) < 1e-10)
                return [1, 0, 0, 0, 1, 0, 0, 0];

            for (int c = col; c < 9; c++)
                a[col, c] /= diag;

            for (int r = 0; r < 8; r++)
            {
                if (r == col) continue;
                double factor = a[r, col];
                for (int c = col; c < 9; c++)
                    a[r, c] -= factor * a[col, c];
            }
        }

        var h = new double[8];
        for (int i = 0; i < 8; i++)
            h[i] = a[i, 8];
        return h;
    }

    /// <summary>
    /// Applies full forensic clarity enhancement (upscale + deskew + keystone + bilateral denoise + contrast/gamma + unsharp mask).
    /// </summary>
    public static EnhancedImageResult EnhanceRegion(
        byte[] srcBgra,
        int srcWidth,
        int srcHeight,
        float normX,
        float normY,
        float normW,
        float normH,
        ImageEnhanceOptions options)
    {
        var baseImg = CropRegion(
            srcBgra, srcWidth, srcHeight,
            normX, normY, normW, normH,
            options.UpscaleFactor,
            options.RotationDegrees,
            maxDimension: 1200,
            options.HorizontalKeystone,
            options.VerticalKeystone);

        return EnhanceBgraBuffer(baseImg.BgraPixels, baseImg.Width, baseImg.Height, options);
    }

    public static EnhancedImageResult EnhanceBgraBuffer(byte[] bgra, int width, int height, ImageEnhanceOptions options)
    {
        int pixelCount = width * height;
        var rBuf = new float[pixelCount];
        var gBuf = new float[pixelCount];
        var bBuf = new float[pixelCount];

        for (int i = 0; i < pixelCount; i++)
        {
            int p = i * 4;
            bBuf[i] = bgra[p];
            gBuf[i] = bgra[p + 1];
            rBuf[i] = bgra[p + 2];
        }

        // Step 1: Edge-preserving fast bilateral denoise (3x3) if requested
        if (options.DenoiseStrength > 0.05)
        {
            float rangeSigma = (float)(18.0 + options.DenoiseStrength * 34.0);
            float invTwoSigmaSq = 1f / (2f * rangeSigma * rangeSigma);
            float blend = (float)Math.Clamp(options.DenoiseStrength, 0, 1);

            var rOut = new float[pixelCount];
            var gOut = new float[pixelCount];
            var bOut = new float[pixelCount];

            for (int y = 0; y < height; y++)
            {
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    int idx = row + x;
                    float cr = rBuf[idx], cg = gBuf[idx], cb = bBuf[idx];
                    float sumR = 0, sumG = 0, sumB = 0, sumW = 0;

                    for (int ky = -1; ky <= 1; ky++)
                    {
                        int ny = Math.Clamp(y + ky, 0, height - 1);
                        int nRow = ny * width;
                        for (int kx = -1; kx <= 1; kx++)
                        {
                            int nx = Math.Clamp(x + kx, 0, width - 1);
                            int nIdx = nRow + nx;
                            float dr = rBuf[nIdx] - cr;
                            float dg = gBuf[nIdx] - cg;
                            float db = bBuf[nIdx] - cb;
                            float distSq = (dr * dr + dg * dg + db * db) * 0.3333f;
                            float spatial = (kx == 0 && ky == 0) ? 1.0f : (kx == 0 || ky == 0) ? 0.7f : 0.45f;
                            float w = spatial * MathF.Exp(-distSq * invTwoSigmaSq);
                            sumR += rBuf[nIdx] * w;
                            sumG += gBuf[nIdx] * w;
                            sumB += bBuf[nIdx] * w;
                            sumW += w;
                        }
                    }

                    float invW = 1f / MathF.Max(1e-5f, sumW);
                    rOut[idx] = cr + (sumR * invW - cr) * blend;
                    gOut[idx] = cg + (sumG * invW - cg) * blend;
                    bOut[idx] = cb + (sumB * invW - cb) * blend;
                }
            }

            rBuf = rOut;
            gBuf = gOut;
            bBuf = bOut;
        }

        // Step 2: Luminance dynamic percentile stretch + gamma + optional local contrast (CLAHE-like)
        var luma = new float[pixelCount];
        var sorted = new float[pixelCount];
        for (int i = 0; i < pixelCount; i++)
        {
            float yv = 0.299f * rBuf[i] + 0.587f * gBuf[i] + 0.114f * bBuf[i];
            luma[i] = yv;
            sorted[i] = yv;
        }

        Array.Sort(sorted);
        float pLow = sorted[Math.Clamp((int)(pixelCount * 0.02), 0, pixelCount - 1)];
        float pHigh = sorted[Math.Clamp((int)(pixelCount * 0.98), 0, pixelCount - 1)];
        float range = MathF.Max(16f, pHigh - pLow);
        float gamma = (float)Math.Clamp(options.Gamma, 0.4, 2.5);
        float contrast = (float)Math.Clamp(options.Contrast, 0.6, 2.5);

        // Optional local mean luminance for local detail enhancement (CLAHE approximation)
        float[]? localMean = null;
        if (options.EnableLocalContrast)
        {
            localMean = ComputeBoxMean(luma, width, height, radius: Math.Clamp(Math.Min(width, height) / 14, 4, 18));
        }

        for (int i = 0; i < pixelCount; i++)
        {
            float yOrig = luma[i];
            float yNorm = Math.Clamp((yOrig - pLow) / range, 0f, 1f);
            float yGamma = MathF.Pow(yNorm, gamma);

            // S-curve contrast around 0.5
            float yContrasted = Math.Clamp((yGamma - 0.5f) * contrast + 0.5f, 0f, 1f);

            if (localMean is not null)
            {
                float localDelta = (yOrig - localMean[i]) / 255f;
                yContrasted = Math.Clamp(yContrasted + localDelta * 0.42f, 0f, 1f);
            }

            float yTarget = yContrasted * 255f;
            float ratio = yOrig > 1.5f ? Math.Clamp(yTarget / yOrig, 0.25f, 3.2f) : 1f;

            // Preserve natural color balance while applying luminance gain
            rBuf[i] = Math.Clamp(yOrig <= 1.5f ? yTarget : rBuf[i] * ratio, 0f, 255f);
            gBuf[i] = Math.Clamp(yOrig <= 1.5f ? yTarget : gBuf[i] * ratio, 0f, 255f);
            bBuf[i] = Math.Clamp(yOrig <= 1.5f ? yTarget : bBuf[i] * ratio, 0f, 255f);
        }

        // Step 3: Multi-scale Unsharp Mask sharpening on luminance channel
        if (options.SharpenStrength > 0.05)
        {
            var curY = new float[pixelCount];
            for (int i = 0; i < pixelCount; i++)
                curY[i] = 0.299f * rBuf[i] + 0.587f * gBuf[i] + 0.114f * bBuf[i];

            var blurFine = ComputeBoxMean(curY, width, height, radius: 1);
            var blurMid = ComputeBoxMean(curY, width, height, radius: 2);
            float strength = (float)Math.Clamp(options.SharpenStrength, 0, 3.0);

            for (int i = 0; i < pixelCount; i++)
            {
                float detailFine = curY[i] - blurFine[i];
                float detailMid = curY[i] - blurMid[i];
                float boost = (detailFine * 0.65f + detailMid * 0.35f) * strength;
                rBuf[i] = Math.Clamp(rBuf[i] + boost, 0f, 255f);
                gBuf[i] = Math.Clamp(gBuf[i] + boost, 0f, 255f);
                bBuf[i] = Math.Clamp(bBuf[i] + boost, 0f, 255f);
            }
        }

        var result = new byte[pixelCount * 4];
        for (int i = 0; i < pixelCount; i++)
        {
            int p = i * 4;
            result[p] = (byte)Math.Clamp((int)MathF.Round(bBuf[i]), 0, 255);
            result[p + 1] = (byte)Math.Clamp((int)MathF.Round(gBuf[i]), 0, 255);
            result[p + 2] = (byte)Math.Clamp((int)MathF.Round(rBuf[i]), 0, 255);
            result[p + 3] = 255;
        }

        return new EnhancedImageResult(result, width, height);
    }

    private static float[] ComputeBoxMean(float[] src, int width, int height, int radius)
    {
        var tmp = new float[width * height];
        var dst = new float[width * height];

        // Horizontal pass (sliding window O(N))
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            float sum = 0f;
            int count = 0;
            for (int x = 0; x <= Math.Min(width - 1, radius); x++)
            {
                sum += src[row + x];
                count++;
            }
            for (int x = 0; x < width; x++)
            {
                tmp[row + x] = sum / count;
                int addX = x + radius + 1;
                if (addX < width) { sum += src[row + addX]; count++; }
                int remX = x - radius;
                if (remX >= 0) { sum -= src[row + remX]; count--; }
            }
        }

        // Vertical pass (sliding window O(N))
        for (int x = 0; x < width; x++)
        {
            float sum = 0f;
            int count = 0;
            for (int y = 0; y <= Math.Min(height - 1, radius); y++)
            {
                sum += tmp[y * width + x];
                count++;
            }
            for (int y = 0; y < height; y++)
            {
                dst[y * width + x] = sum / count;
                int addY = y + radius + 1;
                if (addY < height) { sum += tmp[addY * width + x]; count++; }
                int remY = y - radius;
                if (remY >= 0) { sum -= tmp[remY * width + x]; count--; }
            }
        }

        return dst;
    }

    private static void SampleBicubicBgra(
        byte[] bgra,
        int width,
        int height,
        float fx,
        float fy,
        out byte b,
        out byte g,
        out byte r)
    {
        fx = Math.Clamp(fx, 0f, width - 1.001f);
        fy = Math.Clamp(fy, 0f, height - 1.001f);

        int x0 = (int)MathF.Floor(fx);
        int y0 = (int)MathF.Floor(fy);
        float tx = fx - x0;
        float ty = fy - y0;

        float accB = 0f, accG = 0f, accR = 0f;
        for (int j = -1; j <= 2; j++)
        {
            int sy = Math.Clamp(y0 + j, 0, height - 1);
            float wy = CubicWeight(ty - j);
            int row = sy * width * 4;

            for (int i = -1; i <= 2; i++)
            {
                int sx = Math.Clamp(x0 + i, 0, width - 1);
                float w = wy * CubicWeight(tx - i);
                int p = row + sx * 4;
                accB += bgra[p] * w;
                accG += bgra[p + 1] * w;
                accR += bgra[p + 2] * w;
            }
        }

        b = (byte)Math.Clamp((int)MathF.Round(accB), 0, 255);
        g = (byte)Math.Clamp((int)MathF.Round(accG), 0, 255);
        r = (byte)Math.Clamp((int)MathF.Round(accR), 0, 255);
    }

    // Catmull-Rom cubic kernel (a = -0.5) for crisp detail-preserving upscaling
    private static float CubicWeight(float x)
    {
        x = MathF.Abs(x);
        if (x <= 1f)
            return 1.5f * x * x * x - 2.5f * x * x + 1f;
        if (x < 2f)
            return -0.5f * x * x * x + 2.5f * x * x - 4f * x + 2f;
        return 0f;
    }
}
