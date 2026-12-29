using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Desktop.Services;
using NexaCoder.Desktop.Text;
using NexaCoder.Tools.Hosting;

namespace NexaCoder.Desktop.ViewModels
{
    /// <summary>A picture the request in the prompt names: shown small above the prompt.</summary>
    public sealed class PromptPicture
    {
        internal PromptPicture(string mention, string path, string display, Action<PromptPicture> remove)
        {
            Mention = mention;
            Path = path;
            Display = display;
            RemoveCommand = new RelayCommand(() => remove(this));
        }

        /// <summary>What follows the @ in the prompt.</summary>
        internal string Mention { get; }

        public string Path { get; }

        /// <summary>The path as the prompt has it.</summary>
        public string Display { get; }

        public string Name => System.IO.Path.GetFileName(Path);

        /// <summary>Read by the binding, in the background.</summary>
        public ImageSource? Preview => Thumbnail.Read(Path, 160);

        public ICommand RemoveCommand { get; }
    }

    /// <summary>Pictures of a request: attaching them, showing them, and finding out whether the model sees them.</summary>
    public sealed partial class MainViewModel
    {
        /// <summary>Pictures that are turned into PNG when they are attached, as the server gets PNG or JPEG.</summary>
        static readonly string[] Converted = { ".webp", ".heic", ".heif", ".avif" };

        string _pictureNote = "";
        bool _pictureProblem, _canTryPictures;

        /// <summary>The pictures named in the prompt.</summary>
        public ObservableCollection<PromptPicture> PromptPictures { get; } = new();

        /// <summary>What happens with them, when that is not simply that the model sees them.</summary>
        public string PictureNote { get => _pictureNote; private set => Set(ref _pictureNote, value); }

        /// <summary>The model will not get them.</summary>
        public bool HasPictureProblem { get => _pictureProblem; private set => Set(ref _pictureProblem, value); }

        public bool CanTryPictures { get => _canTryPictures; private set => Set(ref _canTryPictures, value); }

        public ICommand TryPicturesCommand { get; }

        /// <summary>The number in the test picture.</summary>
        public Func<string> PictureNumber { get; set; } = PictureCheck.NewNumber;

        /// <summary>The mentions the shown pictures were read from: they are looked up only when these change.</summary>
        string _picturesFor = "";

        void UpdatePictures()
        {
            var app = _app;
            var mentions = app is null || _prompt.IndexOf('@') < 0
                ? new List<Mention>()
                : Mentions.Find(_prompt).Take(Mentions.MaxPerRequest).Where(m => m.Candidates().Any(c => ImageFile.IsImage(c.Path))).ToList();
            var key = string.Join("\n", mentions.Select(m => m.Text));
            if (key == _picturesFor) return;
            _picturesFor = key;

            var pictures = new List<PromptPicture>();
            foreach (var mention in mentions)
            {
                if (PictureOf(app!.Context, mention) is not { } path || pictures.Any(p => p.Path.Equals(path, PathUtil.Comparison))) continue;
                pictures.Add(PromptPictures.FirstOrDefault(p => p.Mention == mention.Text && p.Path == path) ?? new PromptPicture(mention.Text, path, app.Context.Display(path), RemovePicture));
            }

            if (PromptPictures.SequenceEqual(pictures)) return;
            for (int i = PromptPictures.Count - 1; i >= 0; i--)
            {
                if (!pictures.Contains(PromptPictures[i])) PromptPictures.RemoveAt(i);
            }

            for (int i = 0; i < pictures.Count; i++)
            {
                int at = PromptPictures.IndexOf(pictures[i]);
                if (at < 0) PromptPictures.Insert(i, pictures[i]);
                else if (at != i) PromptPictures.Move(at, i);
            }

            ShowPictureNote();
            if (PromptPictures.Count > 0 && !IsBusy && NeedsTrying() && _tried is null) RunSafely(TryPicturesAsync);
        }

        static string? PictureOf(ToolContext context, Mention mention)
        {
            foreach (var candidate in mention.Candidates().Where(c => ImageFile.IsImage(c.Path)))
            {
                try
                {
                    var path = context.ResolvePath(candidate.Path);
                    if (File.Exists(path)) return path;
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or ToolArgException)
                {
                    // Not a path.
                }
            }

            return null;
        }

        /// <summary>The × on a picture: its mention goes, the rest of the request stays.</summary>
        void RemovePicture(PromptPicture picture)
        {
            var text = _prompt;
            foreach (var mention in Mentions.Find(text).Where(m => m.Text == picture.Mention).Reverse())
            {
                int end = mention.Index + mention.Length;
                if (end < text.Length && text[end] == ' ') end++;
                text = text.Remove(mention.Index, end - mention.Index);
            }

            SetPrompt(text);
        }

        // ---- whether the model sees them -------------------------------------------------

        readonly object _tryLock = new();
        Task<PictureCheckResult>? _trying;
        string _tryingModel = "";
        CancellationTokenSource? _tryingStop;

        /// <summary>The last result for the model in use, when it did not see the test picture or did not answer.</summary>
        PictureCheckResult? _tried;

        bool NeedsTrying() => _config?.Llm is { KnowsSight: false, VisionModel: null };

        void ShowPictureNote()
        {
            bool problem = false, canTry = false;
            var note = "";
            if (PromptPictures.Count > 0 && _config?.Llm is { } llm)
            {
                if (llm.SeesImages) note = "";
                else if (llm.VisionModel is not null) note = $"{llm.ForPictures()!.Model} describes {(PromptPictures.Count == 1 ? "it" : "them")} for {llm.Model}, which sees no pictures.";
                else if (llm.Vision == false) (note, problem) = ($"Not sent: llm.vision is false in the settings for {llm.Model}.", true);
                else if (_trying is not null) note = $"Trying whether {llm.Model} sees pictures...";
                else if (_tried is { } tried)
                {
                    note = (tried.Sees == false ? "Not sent: " : "") + tried.Describe(llm.Model) + (tried.Sees is null ? ". It is tried again when the request is sent." : ". A model that describes pictures for it can be named in llm.visionModel.");
                    (problem, canTry) = (tried.Sees == false, true);
                }
                else note = $"{llm.Model} may not see pictures: that is tried when the request is sent.";
            }

            PictureNote = note.Length > 1 ? char.ToUpperInvariant(note[0]) + note.Substring(1) : note;
            HasPictureProblem = problem;
            CanTryPictures = canTry;
            CommandManager.InvalidateRequerySuggested();
        }

        async Task TryPicturesAsync()
        {
            try
            {
                await TryPicturesAsync(CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                // Another folder was opened.
            }
        }

        /// <summary>
        /// Sends the model a test picture, once for all who ask at the same time: the prompt as soon as a picture is attached, and the
        /// agent when the request goes out. On any thread.
        /// </summary>
        async Task<PictureCheckResult> TryPicturesAsync(CancellationToken cancellationToken)
        {
            Task<PictureCheckResult> running;
            lock (_tryLock)
            {
                var llm = _config?.Llm ?? throw new OperationCanceledException();
                if (_trying is null || _tryingModel != llm.Model)
                {
                    _tryingModel = llm.Model;
                    var stop = _tryingStop = new CancellationTokenSource();
                    var number = PictureNumber();
                    var asked = llm.Clone();
                    _trying = Task.Run(() => PictureCheck.RunAsync(asked, number, stop.Token));
                    var mine = _trying;
                    mine.ContinueWith(_ => _post(() => Tried(mine, llm, asked.Model)), TaskScheduler.Default);
                }

                running = _trying;
            }

            _post(ShowPictureNote);
            var cancelled = new TaskCompletionSource<bool>();
            using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
            {
                if (await Task.WhenAny(running, cancelled.Task).ConfigureAwait(false) != running) throw new OperationCanceledException(cancellationToken);
            }

            return await running.ConfigureAwait(false);
        }

        void Tried(Task<PictureCheckResult> task, LlmOptions llm, string model)
        {
            lock (_tryLock)
            {
                if (!ReferenceEquals(task, _trying)) return;
                _trying = null;
            }

            if (task.Status == TaskStatus.RanToCompletion && ReferenceEquals(llm, _config?.Llm) && llm.Model == model)
            {
                var result = task.Result;
                _tried = result.Sees == true ? null : result;
                if (result.Sees is bool sees) llm.FoundSight(sees);
                KeepSight();
            }

            ShowPictureNote();
        }

        /// <summary>Remembers that the model in use sees pictures, for the next start; or no longer, after the server refused one.</summary>
        void KeepSight()
        {
            if (_config?.Llm is not { Vision: null } llm) return;
            bool changed = llm.KnowsSight && llm.SeesImages ? _settings.SeeingModels.Add(llm.Model) : _settings.SeeingModels.Remove(llm.Model);
            if (changed) _settings.Save(_settingsPath);
        }

        /// <summary>For another model or folder: what is known about it from before.</summary>
        void ApplySight()
        {
            _tried = null;
            if (_config is null) return;
            _config.Llm.FoundSight(_settings.SeeingModels.Contains(_config.Llm.Model) ? true : null);
            ShowPictureNote();
        }

        void TryPicturesAgain()
        {
            _tried = null;
            _config?.Llm.FoundSight(null);
            RunSafely(TryPicturesAsync);
        }

        void ForgetPictures()
        {
            _tryingStop?.Cancel();
            _tried = null;
            _picturesFor = "";
            PromptPictures.Clear();
            ShowPictureNote();
        }
    }
}
