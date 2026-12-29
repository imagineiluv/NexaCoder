using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NexaCoder.Desktop.Services
{
    /// <summary>Picture files made small, for showing; and kinds of pictures the model's side cannot read, as PNG.</summary>
    public static class Thumbnail
    {
        /// <summary>The picture, at most <paramref name="height"/> pixels high; null when it cannot be read. For a background thread.</summary>
        public static ImageSource? Read(string path, int height)
        {
            try
            {
                using var file = Open(path);
                int full = BitmapDecoder.Create(file, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0].PixelHeight;
                file.Position = 0;
                var small = new BitmapImage();
                small.BeginInit();
                small.CacheOption = BitmapCacheOption.OnLoad;
                small.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                if (full > height) small.DecodePixelHeight = height;
                small.StreamSource = file;
                small.EndInit();
                small.Freeze();
                return small;
            }
            catch (Exception ex) when (IsUnreadable(ex))
            {
                return null;
            }
        }

        /// <summary>
        /// A picture as PNG, for the kinds Windows reads with a codec of its own (WebP, HEIC, AVIF); null when it has none for this one.
        /// </summary>
        public static byte[]? ToPng(string path)
        {
            try
            {
                using var file = Open(path);
                var frame = BitmapDecoder.Create(file, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(frame));
                using var png = new MemoryStream();
                encoder.Save(png);
                return png.ToArray();
            }
            catch (Exception ex) when (IsUnreadable(ex))
            {
                return null;
            }
        }

        static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        static bool IsUnreadable(Exception ex) =>
            ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or InvalidOperationException
                or System.Runtime.InteropServices.ExternalException or OverflowException;
    }
}
