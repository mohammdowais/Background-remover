using System;
using System.Threading.Tasks;

namespace testing_in_app.Services
{
    /// <summary>
    /// Pure C# implementation of Fast Blur Fusion Foreground Color Estimation
    /// (FB_blur_fusion_foreground_estimator_2) to remove background color bleed on soft edges.
    /// Reuses scratch buffers to minimize memory pressure on high-resolution images.
    /// </summary>
    public static class FastForegroundEstimator
    {
        public static byte[] EstimateForegroundBgra(
            byte[] sourceBgraStraight,
            float[] alpha,
            int width,
            int height)
        {
            int count = width * height;
            var imgB = new float[count];
            var imgG = new float[count];
            var imgR = new float[count];

            Parallel.For(0, count, i =>
            {
                int p = i * 4;
                imgB[i] = sourceBgraStraight[p] / 255f;
                imgG[i] = sourceBgraStraight[p + 1] / 255f;
                imgR[i] = sourceBgraStraight[p + 2] / 255f;
            });

            var scratch = new float[count];
            var blurredAlpha = new float[count];
            var work1 = new float[count];
            var work2 = new float[count];
            var work3 = new float[count];

            var fB = new float[count];
            var fG = new float[count];
            var fR = new float[count];
            var bB = new float[count];
            var bG = new float[count];
            var bR = new float[count];

            int r1 = Math.Clamp((int)(Math.Max(width, height) * 0.045f), 24, 90);

            // Pass 1: F=img, B=img -> outputs fB/fG/fR and bB/bG/bR
            BlurFusionPass(
                imgB, imgG, imgR,
                imgB, imgG, imgR,
                imgB, imgG, imgR,
                alpha, width, height, r1,
                scratch, blurredAlpha, work1, work2, work3,
                fB, fG, fR, bB, bG, bR);

            // Pass 2 (fine radius=6): refine F using Pass 1 F & B
            BlurFusionPass(
                imgB, imgG, imgR,
                fB, fG, fR,
                bB, bG, bR,
                alpha, width, height, 6,
                scratch, blurredAlpha, work1, work2, work3,
                fB, fG, fR, bB, bG, bR);

            var output = new byte[count * 4];
            Parallel.For(0, count, i =>
            {
                float a = Math.Clamp(alpha[i], 0f, 1f);
                byte alphaByte = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
                int p = i * 4;

                if (alphaByte == 0)
                {
                    output[p] = 0;
                    output[p + 1] = 0;
                    output[p + 2] = 0;
                    output[p + 3] = 0;
                }
                else if (alphaByte >= 254)
                {
                    output[p] = sourceBgraStraight[p];
                    output[p + 1] = sourceBgraStraight[p + 1];
                    output[p + 2] = sourceBgraStraight[p + 2];
                    output[p + 3] = 255;
                }
                else
                {
                    output[p] = (byte)Math.Clamp((int)MathF.Round(fB[i] * 255f), 0, 255);
                    output[p + 1] = (byte)Math.Clamp((int)MathF.Round(fG[i] * 255f), 0, 255);
                    output[p + 2] = (byte)Math.Clamp((int)MathF.Round(fR[i] * 255f), 0, 255);
                    output[p + 3] = alphaByte;
                }
            });

            return output;
        }

        private static void BlurFusionPass(
            float[] imgB, float[] imgG, float[] imgR,
            float[] inFB, float[] inFG, float[] inFR,
            float[] inBB, float[] inBG, float[] inBR,
            float[] alpha, int width, int height, int radius,
            float[] scratch, float[] blurredAlpha,
            float[] blurFaB, float[] blurFaG, float[] blurFaR,
            float[] outFB, float[] outFG, float[] outFR,
            float[] outBB, float[] outBG, float[] outBR)
        {
            int count = width * height;
            BoxBlur(alpha, blurredAlpha, scratch, width, height, radius);

            // Blur F * alpha
            Parallel.For(0, count, i =>
            {
                float a = alpha[i];
                blurFaB[i] = inFB[i] * a;
                blurFaG[i] = inFG[i] * a;
                blurFaR[i] = inFR[i] * a;
            });
            BoxBlur(blurFaB, blurFaB, scratch, width, height, radius);
            BoxBlur(blurFaG, blurFaG, scratch, width, height, radius);
            BoxBlur(blurFaR, blurFaR, scratch, width, height, radius);

            // Blur B * (1 - alpha) into outBB/outBG/outBR
            Parallel.For(0, count, i =>
            {
                float invA = 1f - alpha[i];
                outBB[i] = inBB[i] * invA;
                outBG[i] = inBG[i] * invA;
                outBR[i] = inBR[i] * invA;
            });
            BoxBlur(outBB, outBB, scratch, width, height, radius);
            BoxBlur(outBG, outBG, scratch, width, height, radius);
            BoxBlur(outBR, outBR, scratch, width, height, radius);

            Parallel.For(0, count, i =>
            {
                float ba = blurredAlpha[i];
                float denomF = ba + 1e-5f;
                float denomB = (1f - ba) + 1e-5f;

                float bfB = blurFaB[i] / denomF;
                float bfG = blurFaG[i] / denomF;
                float bfR = blurFaR[i] / denomF;

                float bbB = outBB[i] / denomB;
                float bbG = outBG[i] / denomB;
                float bbR = outBR[i] / denomB;

                float a = alpha[i];
                float invA = 1f - a;

                outFB[i] = Math.Clamp(bfB + a * (imgB[i] - a * bfB - invA * bbB), 0f, 1f);
                outFG[i] = Math.Clamp(bfG + a * (imgG[i] - a * bfG - invA * bbG), 0f, 1f);
                outFR[i] = Math.Clamp(bfR + a * (imgR[i] - a * bfR - invA * bbR), 0f, 1f);

                outBB[i] = bbB;
                outBG[i] = bbG;
                outBR[i] = bbR;
            });
        }

        private static void BoxBlur(float[] src, float[] dst, float[] horiz, int width, int height, int radius)
        {
            if (radius <= 0)
            {
                if (!ReferenceEquals(src, dst))
                    Array.Copy(src, dst, src.Length);
                return;
            }

            int r = Math.Max(1, radius / 2);
            float window = 2 * r + 1;

            Parallel.For(0, height, y =>
            {
                int rowOffset = y * width;
                float sum = 0f;
                for (int kx = -r; kx <= r; kx++)
                {
                    int sx = Math.Clamp(kx, 0, width - 1);
                    sum += src[rowOffset + sx];
                }
                horiz[rowOffset] = sum / window;

                for (int x = 1; x < width; x++)
                {
                    int addX = Math.Min(x + r, width - 1);
                    int remX = Math.Max(x - r - 1, 0);
                    sum += src[rowOffset + addX] - src[rowOffset + remX];
                    horiz[rowOffset + x] = sum / window;
                }
            });

            Parallel.For(0, width, x =>
            {
                float sum = 0f;
                for (int ky = -r; ky <= r; ky++)
                {
                    int sy = Math.Clamp(ky, 0, height - 1);
                    sum += horiz[sy * width + x];
                }
                dst[x] = sum / window;

                for (int y = 1; y < height; y++)
                {
                    int addY = Math.Min(y + r, height - 1);
                    int remY = Math.Max(y - r - 1, 0);
                    sum += horiz[addY * width + x] - horiz[remY * width + x];
                    dst[y * width + x] = sum / window;
                }
            });
        }
    }
}
