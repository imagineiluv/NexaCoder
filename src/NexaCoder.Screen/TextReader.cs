using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;

namespace NexaCoder.Screen
{
    /// <summary>
    /// The text recognition that is part of Windows 10 and 11: it works without a network, in the languages Windows has. It is called by
    /// name, so that nothing but .NET Framework is needed to build this.
    /// </summary>
    static class TextReader
    {
        const int RulerHeight = 30;

        static readonly Lazy<(object? Engine, string? Problem)> Found = new(Find);

        /// <summary>Why no text can be read, or null.</summary>
        public static string? Problem => Found.Value.Problem;

        public static int MaxSide { get; private set; } = 2600 - RulerHeight;

        /// <summary>The texts in a picture with their places. Words that stand far apart in one line are texts of their own.</summary>
        public static List<(string Text, Rectangle Place)> Read(Bitmap picture)
        {
            var texts = new List<(string, Rectangle)>();
            if (Found.Value.Engine is not { } engine) return texts;
            using var ruled = WithRuler(picture);
            var result = Wait(engine.GetType().GetMethod("RecognizeAsync")!.Invoke(engine, new[] { Copy(ruled) })!, Named("Windows.Media.Ocr.OcrResult", "Windows.Foundation"));
            foreach (var line in (IEnumerable)Get(result, "Lines"))
            {
                var words = new List<(string Text, Rectangle Place)>();
                foreach (var word in (IEnumerable)Get(line, "Words"))
                {
                    var box = Get(word, "BoundingRect");
                    var place = Rectangle.Round(new RectangleF(Side("X"), Side("Y"), Side("Width"), Side("Height")));
                    if (place.Y + place.Height / 2 < picture.Height) words.Add(((string)Get(word, "Text"), place));

                    float Side(string name) => Convert.ToSingle(Get(box, name));
                }

                var together = new List<(string Text, Rectangle Place)>();
                foreach (var word in words)
                {
                    if (together.Count > 0 && word.Place.Left - together[together.Count - 1].Place.Right > Math.Max(word.Place.Height, together[together.Count - 1].Place.Height) * 1.2) End();
                    together.Add(word);
                }

                End();

                void End()
                {
                    if (together.Count > 0) texts.Add((string.Join(" ", together.Select(w => w.Text)), together.Select(w => w.Place).Aggregate(Rectangle.Union)));
                    together.Clear();
                }
            }

            return texts;
        }

        /// <summary>
        /// The picture with a straight line of text below it. A few texts that stand at different heights are taken for a picture that was
        /// scanned askew: then the places are off by up to a line, and the letters are read worse.
        /// </summary>
        static Bitmap WithRuler(Bitmap picture)
        {
            var ruled = new Bitmap(picture.Width, picture.Height + RulerHeight, PixelFormat.Format32bppPArgb);
            using var g = Graphics.FromImage(ruled);
            using var font = new Font("Segoe UI", 18, GraphicsUnit.Pixel);
            g.Clear(Color.White);
            g.DrawImageUnscaled(picture, 0, 0);
            var line = "this line is straight and so is all that is above it ";
            while (g.MeasureString(line, font).Width < ruled.Width) line += line;
            using var one = new StringFormat(StringFormatFlags.NoWrap);
            g.DrawString(line, font, Brushes.Black, new RectangleF(4, picture.Height + 2, Math.Max(1, ruled.Width - 8), RulerHeight - 4), one);
            return ruled;
        }

        static (object? Engine, string? Problem) Find()
        {
            try
            {
                var type = Named("Windows.Media.Ocr.OcrEngine", "Windows.Foundation");
                MaxSide = (int)Math.Min(5000, Convert.ToInt64(type.GetProperty("MaxImageDimension")!.GetValue(null))) - RulerHeight;
                var engine = type.GetMethod("TryCreateFromUserProfileLanguages")!.Invoke(null, null);
                return engine is null ? (null, "Windows has no text recognition for the user's languages (Settings > Time & language > Language: add one with text recognition).") : (engine, null);
            }
            catch (Exception ex) when (ex is TypeLoadException or TargetInvocationException or System.IO.IOException or BadImageFormatException or NullReferenceException or PlatformNotSupportedException)
            {
                return (null, "This Windows has no text recognition.");
            }
        }

        static object Copy(Bitmap picture)
        {
            var data = picture.LockBits(new Rectangle(0, 0, picture.Width, picture.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            var bytes = new byte[picture.Width * picture.Height * 4];
            try
            {
                for (int y = 0; y < picture.Height; y++) Marshal.Copy(data.Scan0 + y * data.Stride, bytes, y * picture.Width * 4, picture.Width * 4);
            }
            finally
            {
                picture.UnlockBits(data);
            }

            var bitmap = Named("Windows.Graphics.Imaging.SoftwareBitmap", "Windows.Foundation");
            var format = Enum.Parse(Named("Windows.Graphics.Imaging.BitmapPixelFormat", "Windows.Foundation"), "Bgra8");
            var create = bitmap.GetMethods().First(m => m.Name == "CreateCopyFromBuffer" && m.GetParameters().Length == 4);
            return create.Invoke(null, new[] { typeof(WindowsRuntimeBufferExtensions).GetMethod("AsBuffer", new[] { typeof(byte[]) })!.Invoke(null, new object[] { bytes }), format, picture.Width, picture.Height })!;
        }

        static object Wait(object operation, Type result)
        {
            var asTask = typeof(WindowsRuntimeSystemExtensions).GetMethods().First(m => m.Name == "AsTask" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1 && m.GetParameters().Length == 1 &&
                m.GetParameters()[0].ParameterType.Name == "IAsyncOperation`1").MakeGenericMethod(result);
            var task = (Task)asTask.Invoke(null, new[] { operation })!;
            if (!task.Wait(10_000)) throw new TimeoutException("the text recognition of Windows took too long");
            return Get(task, "Result");
        }

        static object Get(object from, string name) => from.GetType().GetProperty(name)!.GetValue(from)!;

        static Type Named(string name, string library) => Type.GetType($"{name}, {library}, ContentType=WindowsRuntime", throwOnError: true)!;
    }
}
