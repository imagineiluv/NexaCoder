using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using NexaCoder.Core.Llm;

namespace NexaCoder.Core.Files
{
    /// <summary>Reads picture files for the model: scaled down when they are large, as PNG or JPEG.</summary>
    public static class ImageFile
    {
        static readonly string[] Extensions = { ".png", ".jpg", ".jpeg", ".jfif", ".gif", ".bmp", ".tif", ".tiff", ".webp" };

        public const long MaxBytes = 50_000_000;

        /// <summary>A small file can hold a picture that takes gigabytes once unpacked.</summary>
        const long MaxPixels = 100_000_000;

        /// <summary>A larger PNG is sent as JPEG: the whole conversation goes to the server with every step.</summary>
        const int MaxPngBytes = 1_500_000;

        /// <summary>Vision models refuse pictures smaller than one of their tiles (28 or 32 pixels): white is added around them.</summary>
        const int MinSide = 64;

        /// <summary>EXIF: how the camera was held.</summary>
        const int OrientationTag = 0x0112;

        public static bool IsImage(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Reads a picture for the model, no side longer than <paramref name="maxSide"/> pixels. <paramref name="size"/> says how
        /// large it is, e.g. "1280x720" or "1600x900, scaled down from 3840x2160". Throws IOException, UnauthorizedAccessException, or
        /// InvalidDataException with the reason.
        /// </summary>
        public static ChatImage Read(string fullPath, string display, int maxSide, out string size)
        {
            byte[] bytes;
            using (var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (file.Length > MaxBytes) throw new InvalidDataException($"the picture is too large ({file.Length / 1_000_000:N0} MB; at most {MaxBytes / 1_000_000} MB)");
                using var memory = new MemoryStream((int)file.Length);
                file.CopyTo(memory);
                bytes = memory.ToArray();
            }

            return Read(bytes, display, maxSide, out size);
        }

        public static ChatImage Read(byte[] bytes, string display, int maxSide, out string size)
        {
            if (bytes.LongLength > MaxBytes) throw new InvalidDataException("The picture is too large.");
            try
            {
                // The stream has to stay open as long as the picture is used.
                using var source = new MemoryStream(bytes);
                using var picture = Image.FromStream(source, useEmbeddedColorManagement: false, validateImageData: false);
                if ((long)picture.Width * picture.Height > MaxPixels) throw new InvalidDataException($"the picture is too large ({picture.Width}x{picture.Height})");

                bool turned = Turn(picture);
                int width = picture.Width, height = picture.Height;
                double scale = Math.Min(1.0, Math.Max(MinSide, maxSide) / (double)Math.Max(width, height));
                bool png = picture.RawFormat.Guid == ImageFormat.Png.Guid;
                bool jpeg = picture.RawFormat.Guid == ImageFormat.Jpeg.Guid;
                bool asItIs = scale == 1.0 && !turned && Math.Min(width, height) >= MinSide && (jpeg || (png && bytes.Length <= MaxPngBytes));

                int newWidth = Math.Max(1, (int)Math.Round(width * scale));
                int newHeight = Math.Max(1, (int)Math.Round(height * scale));
                size = scale == 1.0 ? $"{width}x{height}" : $"{newWidth}x{newHeight}, scaled down from {width}x{height}";

                // Drawn in any case: this unpacks the picture, so a damaged file is found here and not by the server.
                using var drawn = Draw(picture, newWidth, newHeight);
                if (asItIs) return new ChatImage(display, png ? "image/png" : "image/jpeg", width, height, bytes);
                var data = Encode(drawn, out var mediaType);
                return new ChatImage(display, mediaType, drawn.Width, drawn.Height, data);
            }
            catch (Exception ex) when (ex is ArgumentException or ExternalException or OutOfMemoryException)
            {
                // GDI+ says "out of memory" and "a generic error" about files it cannot read.
                throw new InvalidDataException("it cannot be read as a picture; save it as .png or .jpg", ex);
            }
        }

        /// <summary>A white picture with this text on it, to ask a model whether it sees pictures.</summary>
        public static ChatImage WithText(string text)
        {
            using var bitmap = new Bitmap(448, 224, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(bitmap))
            using (var font = new Font(FontFamily.GenericSansSerif, 64, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                graphics.Clear(Color.White);
                graphics.DrawString(text, font, Brushes.Black, new RectangleF(0, 0, bitmap.Width, bitmap.Height), center);
            }

            return new ChatImage("test.png", "image/png", bitmap.Width, bitmap.Height, Encode(bitmap, out _));
        }

        static Bitmap Draw(Image picture, int width, int height)
        {
            var result = new Bitmap(Math.Max(MinSide, width), Math.Max(MinSide, height), PixelFormat.Format24bppRgb);
            try
            {
                using var graphics = Graphics.FromImage(result);
                using var edges = new ImageAttributes();
                edges.SetWrapMode(WrapMode.TileFlipXY); // otherwise the background shines through at the edges
                graphics.Clear(Color.White); // behind transparent parts
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.DrawImage(picture, new Rectangle(0, 0, width, height), 0, 0, picture.Width, picture.Height, GraphicsUnit.Pixel, edges);
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        static byte[] Encode(Bitmap bitmap, out string mediaType)
        {
            using var png = new MemoryStream();
            bitmap.Save(png, ImageFormat.Png);
            mediaType = "image/png";
            if (png.Length <= MaxPngBytes) return png.ToArray();

            using var jpeg = new MemoryStream();
            using var quality = new EncoderParameters(1);
            quality.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 90L);
            bitmap.Save(jpeg, ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid), quality);
            mediaType = "image/jpeg";
            return jpeg.ToArray();
        }

        /// <summary>Turns a photo upright; true when it had to be turned.</summary>
        static bool Turn(Image picture)
        {
            if (!picture.PropertyIdList.Contains(OrientationTag)) return false;
            var value = picture.GetPropertyItem(OrientationTag)?.Value;
            var turn = (value is { Length: >= 2 } ? BitConverter.ToUInt16(value, 0) : 1) switch
            {
                2 => RotateFlipType.RotateNoneFlipX,
                3 => RotateFlipType.Rotate180FlipNone,
                4 => RotateFlipType.Rotate180FlipX,
                5 => RotateFlipType.Rotate90FlipX,
                6 => RotateFlipType.Rotate90FlipNone,
                7 => RotateFlipType.Rotate270FlipX,
                8 => RotateFlipType.Rotate270FlipNone,
                _ => RotateFlipType.RotateNoneFlipNone,
            };
            if (turn == RotateFlipType.RotateNoneFlipNone) return false;
            picture.RotateFlip(turn);
            return true;
        }
    }
}
