// Headless cross-platform shims for GDI+ System.Drawing & System.IO.Packaging types.
using System;
using System.IO;
using OpenCvSharp;

namespace System.IO
{
    public class FileFormatException : FormatException
    {
        public FileFormatException() { }
        public FileFormatException(string? message) : base(message) { }
        public FileFormatException(string? message, Exception? innerException) : base(message, innerException) { }
    }
}

namespace System.Drawing.Imaging
{
    public sealed class ImageFormat
    {
        public static ImageFormat Png { get; } = new("png");
        public static ImageFormat Jpeg { get; } = new("jpg");
        public static ImageFormat Bmp { get; } = new("bmp");
        public string Name { get; }
        private ImageFormat(string name) => Name = name;
    }
}

namespace System.Drawing
{
    [Flags]
    public enum FontStyle { Regular = 0, Bold = 1, Italic = 2, Underline = 4, Strikeout = 8 }
    public enum GraphicsUnit { World = 0, Display = 1, Pixel = 2, Point = 3, Inch = 4, Document = 5, Millimeter = 6 }
    public enum StringAlignment { Near = 0, Center = 1, Far = 2 }
    [Flags]
    public enum StringFormatFlags { DirectionRightToLeft = 1, DirectionVertical = 2, FitBlackBox = 4, DisplayFormatControl = 32, NoFontFallback = 1024, MeasureTrailingSpaces = 2048, NoWrap = 4096, LineLimit = 8192, NoClip = 16384 }
    public enum StringTrimming { None = 0, Character = 1, Word = 2, EllipsisCharacter = 3, EllipsisWord = 4, EllipsisPath = 5 }

    public sealed class Font : IDisposable
    {
        public Font(string familyName, float emSize, FontStyle style = FontStyle.Regular, GraphicsUnit unit = GraphicsUnit.Point) { }
        public void Dispose() { }
    }

    public abstract class Brush : IDisposable
    {
        public virtual void Dispose() { }
    }

    public sealed class SolidBrush : Brush
    {
        public Color Color { get; set; }
        public SolidBrush(Color color) => Color = color;
    }

    public sealed class StringFormat : IDisposable
    {
        public StringAlignment Alignment { get; set; }
        public StringAlignment LineAlignment { get; set; }
        public StringFormatFlags FormatFlags { get; set; }
        public StringTrimming Trimming { get; set; }
        public void Dispose() { }
    }

    public sealed class Pen : IDisposable
    {
        public Color Color { get; set; }
        public float Width { get; set; }

        public Pen(Color color, float width = 1f)
        {
            Color = color;
            Width = width;
        }

        public void Dispose() { }
    }

    public static class Pens
    {
        public static Pen Red { get; } = new(Color.Red);
        public static Pen Green { get; } = new(Color.Green);
        public static Pen Blue { get; } = new(Color.Blue);
        public static Pen Yellow { get; } = new(Color.Yellow);
        public static Pen White { get; } = new(Color.White);
        public static Pen Black { get; } = new(Color.Black);
        public static Pen Lime { get; } = new(Color.Lime);
        public static Pen LimeGreen { get; } = new(Color.LimeGreen);
        public static Pen Cyan { get; } = new(Color.Cyan);
        public static Pen Orange { get; } = new(Color.Orange);
        public static Pen LightPink { get; } = new(Color.LightPink);
        public static Pen Magenta { get; } = new(Color.Magenta);
        public static Pen Gold { get; } = new(Color.Gold);
        public static Pen Pink { get; } = new(Color.Pink);
    }

    public sealed class Graphics : IDisposable
    {
        public static Graphics FromImage(Image image) => new();
        public void Clear(Color color) { }
        public void FillRectangle(Brush brush, float x, float y, float width, float height) { }
        public void FillRectangle(Brush brush, Rectangle rect) { }
        public void FillRectangle(Brush brush, RectangleF rect) { }
        public void DrawRectangle(Pen pen, float x, float y, float width, float height) { }
        public void DrawRectangle(Pen pen, Rectangle rect) { }
        public void DrawImage(Image image, int x, int y) { }
        public void DrawImage(Image image, int x, int y, int width, int height) { }
        public void DrawImage(Image image, Rectangle rect) { }
        public void DrawString(string? s, Font font, Brush brush, float x, float y, StringFormat? format = null) { }
        public void DrawString(string? s, Font font, Brush brush, RectangleF layoutRectangle, StringFormat? format = null) { }
        public void Dispose() { }
    }

    public abstract class Image : IDisposable
    {
        public abstract int Width { get; }
        public abstract int Height { get; }
        public Size Size => new(Width, Height);
        public abstract void Dispose();
    }

    public sealed class Bitmap : Image
    {
        public Mat? BackingMat { get; private set; }

        public Bitmap(int width, int height)
        {
            BackingMat = new Mat(Math.Max(1, height), Math.Max(1, width), MatType.CV_8UC3, Scalar.Black);
        }

        public Bitmap(string filename)
        {
            BackingMat = Cv2.ImRead(filename, ImreadModes.Unchanged);
        }

        public Bitmap(Stream stream)
        {
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            BackingMat = Cv2.ImDecode(ms.ToArray(), ImreadModes.Unchanged);
        }

        public Bitmap(Mat mat)
        {
            BackingMat = mat.Clone();
        }

        public override int Width => BackingMat?.Width ?? 0;
        public override int Height => BackingMat?.Height ?? 0;

        public void Save(string filename, Imaging.ImageFormat? format = null)
        {
            if (BackingMat is not null && !BackingMat.Empty())
            {
                Cv2.ImWrite(filename, BackingMat);
            }
        }

        public void Save(Stream stream, Imaging.ImageFormat? format = null)
        {
            if (BackingMat is not null && !BackingMat.Empty())
            {
                var ext = format == Imaging.ImageFormat.Jpeg ? ".jpg" : ".png";
                var bytes = BackingMat.ImEncode(ext);
                stream.Write(bytes, 0, bytes.Length);
            }
        }

        public override void Dispose()
        {
            BackingMat?.Dispose();
            BackingMat = null;
        }
    }
}

namespace BetterGenshinImpact.Helpers.Extensions
{
    public static class HeadlessDrawingExtensions
    {
        public static Scalar ToScalar(this System.Drawing.Color color) => new(color.B, color.G, color.R, color.A);
    }
}
