using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NexaCoder.Desktop.Services
{
    /// <summary>A picture on the clipboard (a screenshot taken with win+shift+s, "copy image" in a browser) as a PNG file.</summary>
    public static class ClipboardPicture
    {
        /// <summary>The picture; null when there is none, or text to paste as well (cells copied in Excel are both), or another program has the clipboard open.</summary>
        public static byte[]? Read()
        {
            try
            {
                return Clipboard.GetDataObject() is { } data && !data.GetDataPresent(DataFormats.UnicodeText) ? From(data) : null;
            }
            catch (ExternalException)
            {
                return null;
            }
        }

        internal static byte[]? From(IDataObject data)
        {
            // Browsers and the snipping tool offer the file itself.
            if (data.GetDataPresent("PNG") && data.GetData("PNG") is MemoryStream png && png.ToArray() is var bytes && IsPng(bytes)) return bytes;

            // Others a bitmap. Many leave its transparency at zero, which would make all of it invisible: it is dropped.
            if (!data.GetDataPresent(DataFormats.Bitmap) || data.GetData(DataFormats.Bitmap) is not BitmapSource bitmap) return null;
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(bitmap, PixelFormats.Bgr24, null, 0)));
            using var file = new MemoryStream();
            encoder.Save(file);
            return file.ToArray();
        }

        static readonly byte[] Signature = { 0x89, (byte)'P', (byte)'N', (byte)'G' };

        static bool IsPng(byte[] bytes) => bytes.Take(4).SequenceEqual(Signature);
    }
}
