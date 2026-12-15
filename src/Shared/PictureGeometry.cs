using System;

namespace NyangTalk.Shared
{
    /// <summary>Aspect-preserving placement shared by the Unity exporter and the desktop painter.</summary>
    public struct PictureBox
    {
        public double X, Y, Width, Height;
    }

    public static class PictureGeometry
    {
        public static PictureBox Contain(double width, double height, double boxWidth, double boxHeight)
        {
            if (!(width > 0 && height > 0 && boxWidth > 0 && boxHeight > 0) ||
                double.IsInfinity(width + height + boxWidth + boxHeight)) return new PictureBox();
            double scale = Math.Min(boxWidth / width, boxHeight / height);
            double w = width * scale, h = height * scale;
            return new PictureBox { X = (boxWidth - w) / 2, Y = (boxHeight - h) / 2, Width = w, Height = h };
        }
    }
}
