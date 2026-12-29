using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Llm
{
    /// <summary>What a picture of a number showed about a model.</summary>
    public sealed class PictureCheckResult
    {
        public PictureCheckResult(bool? sees, string answer, string? problem, int? statusCode = null)
        {
            Sees = sees;
            Answer = answer;
            Problem = problem;
            StatusCode = statusCode;
        }

        /// <summary>True: it read the number. False: the server refused the picture, or dropped it. null: not known, there was no real answer.</summary>
        public bool? Sees { get; }

        public string Answer { get; }

        /// <summary>The server's error; null when it answered.</summary>
        public string? Problem { get; }

        public int? StatusCode { get; }

        /// <summary>The result in a sentence, e.g. "qwen3 does not see pictures: the server refused a test picture (...)".</summary>
        public string Describe(string model) => Sees switch
        {
            true => $"{model} sees pictures",
            false => $"{model} does not see pictures: " + (Problem is null ? $"the number in a test picture was not in its answer ({Short(Answer)})" : $"the server refused a test picture ({Short(Problem)})"),
            null => $"it is not known whether {model} sees pictures: " + (Problem is null ? "it did not finish its answer about a test picture" : $"the test picture got no answer ({Short(Problem)})"),
        };

        static string Short(string text)
        {
            var line = string.Join(" ", text.Split(new[] { '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries));
            return line.Length == 0 ? "empty" : line.Length <= 160 ? line : line.Substring(0, 157) + "...";
        }
    }

    /// <summary>
    /// Finds out whether a model sees pictures: a picture of a number is sent, and the number asked for. A server may refuse
    /// pictures, or drop them without a word, and the model's name need not say what it can do.
    /// </summary>
    public static class PictureCheck
    {
        static readonly Random Random = new();

        public static string NewNumber()
        {
            lock (Random) return Random.Next(1000, 10000).ToString(CultureInfo.InvariantCulture);
        }

        /// <param name="llm">Whose model gets the picture; it is not changed.</param>
        public static async Task<PictureCheckResult> RunAsync(LlmOptions llm, string number, CancellationToken cancellationToken)
        {
            var options = llm.Clone();
            options.Vision = true;
            var question = ChatMessage.User("Which number is in the picture? Answer with the number only.");
            question.Images = new[] { ImageFile.WithText(number) };
            try
            {
                using var client = new OpenAiChatClient(options);
                var answer = await client.CompleteAsync(new ChatRequest { Messages = new[] { question }, ThinkLess = true }, null, cancellationToken).ConfigureAwait(false);
                bool sees = answer.Content.IndexOf(number, StringComparison.Ordinal) >= 0;

                // It thought until there was no room left: that says nothing about pictures.
                return new PictureCheckResult(sees ? true : answer.Content.Trim().Length == 0 ? null : false, answer.Content, null);
            }
            catch (LlmException ex)
            {
                // The error about pictures comes with advice around it. Not let in, busy or gone says nothing about pictures.
                var server = ex.InnerException as LlmException ?? ex;
                bool refused = ex.StatusCode is 400 or 415 or 422 or 501 || (ex.StatusCode == 500 && OpenAiChatClient.ImageError.IsMatch(server.Message));
                return new PictureCheckResult(refused ? false : null, "", server.Message, ex.StatusCode);
            }
        }
    }
}
