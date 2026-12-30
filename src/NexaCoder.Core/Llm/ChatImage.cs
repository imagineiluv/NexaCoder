using System;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Llm
{
    /// <summary>A picture that goes to the model with a message, as the bytes of a PNG or JPEG file.</summary>
    public sealed class ChatImage
    {
        public ChatImage(string path, string mediaType, int width, int height, byte[] data)
        {
            Path = path;
            MediaType = mediaType;
            Width = width;
            Height = height;
            Data = data;
        }

        /// <summary>The file it was read from, as shown to the user.</summary>
        public string Path { get; }

        /// <summary>"image/png" or "image/jpeg".</summary>
        public string MediaType { get; }

        public int Width { get; }

        public int Height { get; }

        public byte[] Data { get; }

        /// <summary>False for a picture of the user's screen: it is not written into the saved session.</summary>
        public bool Kept { get; set; } = true;

        /// <summary>
        /// About how much of the context window it takes: one token per 28x28 pixels, as Qwen2.5-VL counts (Qwen3-VL: 32x32).
        /// The estimates are corrected by what the server reports, like those of text.
        /// </summary>
        public int Tokens => ((Width + 27) / 28) * ((Height + 27) / 28) + 4;

        /// <summary>What image_url takes: the file itself, so the server fetches nothing.</summary>
        public string DataUrl => "data:" + MediaType + ";base64," + Convert.ToBase64String(Data);

        static readonly Regex VisionName = new(
            @"(^|[^a-z])(vl|vlm|vision|omni|llava|pixtral|gemini)([^a-z]|$)|internvl|qwen[\d.]*vl|glm[-_ ]*5[._-]?3[-_ ]*flash",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>True for a model whose name says that it sees pictures ("Qwen3-VL-32B", "pixtral-12b"). Others may too: llm.vision tells.</summary>
        public static bool NameSaysVision(string? model) => model is not null && VisionName.IsMatch(model);
    }
}
