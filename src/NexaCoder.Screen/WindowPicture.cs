using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace NexaCoder.Screen
{
    /// <summary>A text that a window draws itself, found in its picture. It has a number like a control and can be pressed.</summary>
    sealed record Spot(string Text, Rectangle Place);

    /// <summary>
    /// What a window looks like, also when others are in front of it. For a model that sees pictures the numbers of the controls are drawn
    /// into it; the texts of the parts that a program draws itself are read with Windows' own text recognition, for every model.
    /// </summary>
    sealed class WindowPicture
    {
        const int MaxAreas = 12;
        readonly WindowReader _reader;

        public WindowPicture(WindowReader reader) => _reader = reader;

        /// <summary>What <see cref="WindowReader.Read"/> gives, with the texts of the drawn parts, and a picture no side of which is longer than <paramref name="side"/> (0: none).</summary>
        public JsonObject Look(IntPtr handle, int side, int seconds)
        {
            var clock = Stopwatch.StartNew();
            var answer = _reader.Read(handle, null, seconds).AsObject();
            var nodes = answer["nodes"]!.AsArray();
            using var taken = Take(handle, out var window);
            var areas = _reader.Drawn(handle);
            if (areas.Count == 0 && nodes.Count == 0)
            {
                var all = new JsonObject { ["kind"] = "pane", ["drawn"] = true };
                nodes.Add(all);
                areas.Add((all, window));
            }

            foreach (var (node, place) in areas.Take(MaxAreas))
            {
                if (TextReader.Problem is { } problem)
                {
                    node["unread"] = problem;
                    continue;
                }

                if (clock.Elapsed.TotalSeconds > seconds)
                {
                    answer["cut"] = true;
                    break;
                }

                // From the top to the bottom, and those beside each other in one row.
                var texts = new JsonArray();
                int row = 0;
                var again = Texts(taken, window, place, 1.25).ToList();
                foreach (var line in Rows(Texts(taken, window, place).ToList()))
                {
                    row++;
                    foreach (var spot in line)
                    {
                        var text = new JsonObject { ["kind"] = "drawntext", ["name"] = spot.Text, ["row"] = row, ["n"] = _reader.NumberOf(handle, spot) };
                        if (!again.Any(a => a.Text == spot.Text && a.Place.IntersectsWith(spot.Place))) text["unsure"] = true;
                        texts.Add(text);
                    }
                }

                node["in"] = texts;
            }

            if (side <= 0) return answer;
            using var picture = Marked(taken, _reader.Marks(handle, NumbersIn(nodes)), window, side);
            using var file = new MemoryStream();
            picture.Save(file, ImageFormat.Png);
            answer["png"] = Convert.ToBase64String(file.ToArray());
            return answer;
        }

        static IEnumerable<List<Spot>> Rows(IEnumerable<Spot> spots)
        {
            var row = new List<Spot>();
            foreach (var spot in spots.OrderBy(s => s.Place.Y + s.Place.Height / 2))
            {
                if (row.Count > 0 && spot.Place.Y + spot.Place.Height / 2 > row[0].Place.Bottom)
                {
                    yield return row.OrderBy(s => s.Place.X).ToList();
                    row = new List<Spot>();
                }

                row.Add(spot);
            }

            if (row.Count > 0) yield return row.OrderBy(s => s.Place.X).ToList();
        }

        static HashSet<int> NumbersIn(JsonArray nodes)
        {
            var numbers = new HashSet<int>();
            foreach (var node in nodes.OfType<JsonObject>())
            {
                if ((int?)node["n"] is int number) numbers.Add(number);
                if (node["in"] is JsonArray inside) numbers.UnionWith(NumbersIn(inside));
            }

            return numbers;
        }

        /// <summary>
        /// Lets <paramref name="press"/> press a drawn text, if it still stands where it was found, or a place in percent of the picture.
        /// Returns whether the window looks different afterwards.
        /// </summary>
        public bool Press(IntPtr handle, Spot? spot, double x, double y, Action<Point> press)
        {
            using var before = Take(handle, out var window);
            Point at;
            if (spot is null) at = new Point(window.X + (int)(window.Width * x / 100), window.Y + (int)(window.Height * y / 100));
            else if (IsThere(handle, spot, before, window)) at = Middle(spot);
            else throw new ScreenException($"\"{spot.Text}\" does not stand there any more: the window has changed. Look at it again.");
            if (!window.Contains(at)) throw new ScreenException("That place is outside of the window.");
            press(at);
            System.Threading.Thread.Sleep(300);
            if (!WindowList.IsWindow(handle) || WindowList.Describe(handle) is null) return true; // it was closed
            using var after = Take(handle, out var now);
            return now != window || !Pixels(before).SequenceEqual(Pixels(after));
        }

        bool IsThere(IntPtr handle, Spot spot, Bitmap taken, Rectangle window)
        {
            // The whole part once more, as it was read before: a small piece alone is read differently.
            var middle = Middle(spot);
            var areas = _reader.Drawn(handle).Select(d => d.Place).DefaultIfEmpty(window);
            return areas.Where(p => p.Contains(middle)).SelectMany(p => Texts(taken, window, p)).Any(now =>
                now.Text == spot.Text && Math.Abs(Middle(now).X - middle.X) <= spot.Place.Height && Math.Abs(Middle(now).Y - middle.Y) <= spot.Place.Height);
        }

        static Point Middle(Spot spot) => new(spot.Place.X + spot.Place.Width / 2, spot.Place.Y + spot.Place.Height / 2);

        static byte[] Pixels(Bitmap picture)
        {
            var data = picture.LockBits(new Rectangle(0, 0, picture.Width, picture.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                var bytes = new byte[data.Stride * data.Height];
                Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
                return bytes;
            }
            finally
            {
                picture.UnlockBits(data);
            }
        }

        static IEnumerable<Spot> Texts(Bitmap taken, Rectangle window, Rectangle place, double enlarged = 1.5)
        {
            var part = Rectangle.Intersect(new Rectangle(place.X - window.X, place.Y - window.Y, place.Width, place.Height), new Rectangle(0, 0, taken.Width, taken.Height));
            if (part.Width < 8 || part.Height < 8) yield break;

            // The size of letters that programs use on a screen is read best when it is half as large again; more is no better.
            double scale = Math.Min(enlarged, TextReader.MaxSide / (double)Math.Max(part.Width, part.Height));
            using var larger = new Bitmap(Math.Max(1, (int)(part.Width * scale)), Math.Max(1, (int)(part.Height * scale)), PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(larger))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(taken, new Rectangle(0, 0, larger.Width, larger.Height), part, GraphicsUnit.Pixel);
            }

            foreach (var (text, at) in TextReader.Read(larger))
                yield return new Spot(text, new Rectangle(window.X + part.X + (int)(at.X / scale), window.Y + part.Y + (int)(at.Y / scale), Math.Max(1, (int)(at.Width / scale)), Math.Max(1, (int)(at.Height / scale))));
        }

        /// <summary>The window as Windows has it, without what covers it and without its shadow. What a password field shows is painted over.</summary>
        Bitmap Take(IntPtr handle, out Rectangle window)
        {
            if (!WindowList.IsWindow(handle)) throw new ScreenException("The window is not there any more.");
            if (IsIconic(handle)) throw new ScreenException("The window is minimized, so there is no picture of it.");
            if (WindowList.IsHungAppWindow(handle)) throw new ScreenException("The program of this window does not respond at the moment.");
            if (!GetWindowRect(handle, out var r) || r.Right - r.Left < 1 || r.Bottom - r.Top < 1) throw new ScreenException("The window has no size.");
            var all = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            window = DwmGetWindowAttribute(handle, 9, out Box seen, Marshal.SizeOf(typeof(Box))) == 0 // DWMWA_EXTENDED_FRAME_BOUNDS
                ? Rectangle.Intersect(all, Rectangle.FromLTRB(seen.Left, seen.Top, seen.Right, seen.Bottom)) : all;
            if (window.Width < 1 || window.Height < 1) window = all;

            // A program that knows nothing of the scaling of the screen draws itself smaller, and Windows enlarges it.
            double scale = ScaleOf(handle);
            using var drawn = new Bitmap(Math.Max(1, (int)Math.Round(all.Width / scale)), Math.Max(1, (int)Math.Round(all.Height / scale)), PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(drawn))
            {
                var hdc = g.GetHdc();
                bool ok = PrintWindow(handle, hdc, 2); // PW_RENDERFULLCONTENT
                g.ReleaseHdc(hdc);
                if (!ok) throw new ScreenException("Windows gives no picture of this window.");
            }

            var taken = new Bitmap(window.Width, window.Height, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(taken))
            {
                g.InterpolationMode = scale == 1 ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(drawn, new Rectangle(all.X - window.X, all.Y - window.Y, all.Width, all.Height), 0, 0, drawn.Width, drawn.Height, GraphicsUnit.Pixel);
                foreach (var secret in _reader.Secrets(handle)) g.FillRectangle(Brushes.DimGray, secret.X - window.X, secret.Y - window.Y, secret.Width, secret.Height);
            }

            return taken;
        }

        static double ScaleOf(IntPtr handle)
        {
            try
            {
                return GetDpiForMonitor(MonitorFromWindow(handle, 2), 0, out uint monitor, out _) == 0 && GetDpiForWindow(handle) is > 0 and var own && own < monitor ? monitor / (double)own : 1;
            }
            catch (EntryPointNotFoundException)
            {
                return 1; // before Windows 10
            }
        }

        /// <summary>The picture in the size the model gets, with the numbers drawn into it afterwards: so they stay readable.</summary>
        static Bitmap Marked(Bitmap taken, IEnumerable<(int Number, Rectangle Place)> marks, Rectangle window, int side)
        {
            double scale = Math.Min(1, side / (double)Math.Max(taken.Width, taken.Height));
            var picture = new Bitmap(Math.Max(1, (int)Math.Round(taken.Width * scale)), Math.Max(1, (int)Math.Round(taken.Height * scale)), PixelFormat.Format24bppRgb);
            using var g = Graphics.FromImage(picture);
            g.InterpolationMode = scale == 1 ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(taken, new Rectangle(0, 0, picture.Width, picture.Height), 0, 0, taken.Width, taken.Height, GraphicsUnit.Pixel);
            g.PixelOffsetMode = PixelOffsetMode.Default;
            using var font = new Font("Segoe UI", 11, FontStyle.Bold, GraphicsUnit.Pixel);
            using var back = new SolidBrush(Color.FromArgb(235, 255, 221, 51));
            using var edge = new Pen(Color.FromArgb(200, 214, 90, 0));
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            foreach (var (number, place) in marks)
            {
                var at = new Rectangle((int)((place.X - window.X) * scale), (int)((place.Y - window.Y) * scale), (int)(place.Width * scale), (int)(place.Height * scale));
                if (at.Width < 4 || at.Height < 4 || !at.IntersectsWith(new Rectangle(0, 0, picture.Width, picture.Height))) continue;
                g.DrawRectangle(edge, at.X, at.Y, at.Width - 1, at.Height - 1);

                // Beside the control where there is room, else on its corner: its text stays readable.
                var text = number.ToString();
                float width = g.MeasureString(text, font, 100, StringFormat.GenericTypographic).Width + 4, x = at.X >= width ? at.X - width : at.X, y = Math.Max(0, at.Y);
                g.FillRectangle(back, x, y, width, 13);
                g.DrawString(text, font, Brushes.Black, x + 2, y - 1, StringFormat.GenericTypographic);
            }

            return picture;
        }

        /// <summary>Places are given in the pixels of the screens, whatever their scaling.</summary>
        public static void UseRealPixels()
        {
            try
            {
                SetProcessDpiAwarenessContext(new IntPtr(-4)); // per monitor, version 2
            }
            catch (EntryPointNotFoundException)
            {
                // Before Windows 10.
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Box
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr window, out Box box);

        [DllImport("dwmapi.dll")]
        static extern int DwmGetWindowAttribute(IntPtr window, int what, out Box value, int size);

        [DllImport("user32.dll")]
        static extern bool PrintWindow(IntPtr window, IntPtr hdc, uint flags);

        [DllImport("user32.dll")]
        static extern bool IsIconic(IntPtr window);

        [DllImport("user32.dll")]
        static extern bool SetProcessDpiAwarenessContext(IntPtr context);

        [DllImport("user32.dll")]
        static extern uint GetDpiForWindow(IntPtr window);

        [DllImport("user32.dll")]
        static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

        [DllImport("shcore.dll")]
        static extern int GetDpiForMonitor(IntPtr monitor, int kind, out uint x, out uint y);
    }
}
