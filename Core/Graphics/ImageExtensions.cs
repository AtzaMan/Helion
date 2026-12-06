using Helion.Geometry;
﻿using Helion.Geometry.Vectors;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using System;
using System.Buffers;
using System.IO;

namespace Helion.Graphics;

public static class ImageExtensions
{
    public static bool SavePng(this Image image, string path)
    {
        using FileStream fs = new(path, FileMode.CreateNew);
        return SavePng(image, fs, null);
    }

    public static bool SavePng(this Image image, Stream stream, Dimension? resize)
    {
        byte[]? data = null;
        try
        {
            int pixelCount = Math.Min(image.Dimension.Area, image.Pixels.Length);
            if (pixelCount <= 0 || image.Width <= 0 || image.Height <= 0)
                return false;

            var pixels = image.Pixels[..pixelCount];
            int byteCount = pixelCount * 4;
            data = ArrayPool<byte>.Shared.Rent(byteCount); // rgba -> [r, g, b, a]

            if (image.ImageType == ImageType.Rgba)
            {
                for (int i = 0; i < pixelCount; i++)
                {
                    uint pixel = pixels[i];
                    int offset = i * 4;
                    data[offset] = (byte)((pixel) & 0xFF);
                    data[offset + 1] = (byte)((pixel >> 8) & 0xFF);
                    data[offset + 2] = (byte)((pixel >> 16) & 0xFF);
                    data[offset + 3] = 255;
                }
            }
            else
            {
                for (int i = 0; i < pixelCount; i++)
                {
                    uint pixel = pixels[i];
                    int offset = i * 4;
                    data[offset] = (byte)((pixel >> 16) & 0xFF);
                    data[offset + 1] = (byte)((pixel >> 8) & 0xFF);
                    data[offset + 2] = (byte)((pixel) & 0xFF);
                    data[offset + 3] = 255;
                }
            }

            using var pixelImage = SixLabors.ImageSharp.Image.LoadPixelData<Rgba32>(data.AsSpan(0, byteCount), image.Width, image.Height);
            ArrayPool<byte>.Shared.Return(data);
            data = null;

            if (resize.HasValue)
            {
                var resizeOptions = new ResizeOptions
                {
                    Size = new Size(resize.Value.Width, resize.Value.Height),
                    Mode = ResizeMode.Crop,
                    PadColor = SixLabors.ImageSharp.Color.Black
                };

                pixelImage.Mutate(x => x.Resize(resizeOptions));
            }

            pixelImage.SaveAsPng(stream, null);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (data != null)
                ArrayPool<byte>.Shared.Return(data);
        }
    }

    public static Color GetAverageColor(this Image image)
    {
        int pixelCount = 0;
        Vec3F color = Vec3F.Zero;
        for (int x = 0; x < image.Width; x++)
        {
            for (int y = 0; y < image.Height; y++)
            {
                var pixelColor = image.GetPixel(x, y);
                if (pixelColor.A == 0)
                    continue;

                color.X += pixelColor.R;
                color.Y += pixelColor.G;
                color.Z += pixelColor.B;
                pixelCount++;
            }
        }

        color.X = color.X / pixelCount / 255;
        color.Y = color.Y / pixelCount / 255;
        color.Z = color.Z / pixelCount / 255;
        return new Color(new Vec4F(1, color.X, color.Y, color.Z));
    }
}
