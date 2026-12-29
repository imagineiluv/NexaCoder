using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Subagents;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Desktop.Text;

namespace NexaCoder.Desktop.ViewModels
{
    /// <summary>
    /// The conversation as the view shows it. Called on the UI thread only (UiObserver moves agent events there).
    /// </summary>
    public sealed class ChatFeed
    {
        readonly Dictionary<string, ToolItem> _tools = new();
        AssistantItem? _text;
        ReasoningItem? _reasoning;

        /// <summary>The steps the next tool call or reasoning joins; anything else shown ends them.</summary>
        StepsItem? _steps;

        public ObservableCollection<ChatItem> Items { get; } = new();

        /// <summary>Show the model's reasoning expanded (agent.showReasoning); otherwise one line to click.</summary>
        public bool ExpandReasoning { get; set; }

        /// <summary>Raised when an approval request is added, so the view can move the keyboard focus to it.</summary>
        public event Action<PermissionItem>? PermissionAdded;

        public PermissionItem? PendingPermission => Items.OfType<PermissionItem>().LastOrDefault(p => p.IsPending);

        /// <summary>Raised when it is asked where a piece of work is to be done.</summary>
        public event Action<WorkPlaceItem>? ChoiceAdded;

        public WorkPlaceItem? PendingChoice => Items.OfType<WorkPlaceItem>().LastOrDefault(c => c.IsPending);

        public void Clear()
        {
            EndStreaming();
            _tools.Clear();
            CloseSteps();
            Items.Clear();
        }

        /// <summary>Adds an item that is not a step: the steps so far stay folded above it.</summary>
        void Add(ChatItem item)
        {
            CloseSteps();
            Items.Add(item);
        }

        public void AddUser(string text, bool isPlan)
        {
            EndStreaming();
            Add(new UserItem(text, isPlan));
        }

        /// <summary>The open repository: pictures attached from it are shown.</summary>
        public string? Root { get; set; }

        /// <summary>Shows the files named with @ under the latest request.</summary>
        public void SetAttachments(IReadOnlyList<AttachedFile> files)
        {
            if (files.Count == 0) return;
            if (Items.OfType<UserItem>().LastOrDefault() is { } request) request.Attachments = files.Select(f => new AttachmentChip(f, Root)).ToList();
        }

        public void AppendText(string text)
        {
            if (text.Length == 0) return;
            if (_reasoning is not null)
            {
                _reasoning.IsStreaming = false;
                _reasoning = null;
            }

            if (_text is null)
            {
                // Models often start with blank lines; they would show as an empty first line.
                text = text.TrimStart('\r', '\n');
                if (text.Length == 0) return;
                _text = new AssistantItem();
                Add(_text);
            }

            _text.Append(text);
        }

        public void AppendReasoning(string text)
        {
            if (text.Length == 0) return;
            if (_reasoning is null)
            {
                if (text.Trim().Length == 0) return;
                EndText();
                _reasoning = new ReasoningItem(ExpandReasoning);
                if (_steps is not null) _steps.Add(_reasoning);
                else Items.Add(_reasoning);
            }

            _reasoning.Append(text);
        }

        /// <summary>A new step or a tool call: the next text starts a new answer block.</summary>
        public void EndStreaming()
        {
            EndText();
            if (_reasoning is not null)
            {
                _reasoning.IsStreaming = false;
                _reasoning = null;
            }
        }

        void EndText()
        {
            if (_text is null) return;
            _text.IsStreaming = false;
            _text = null;
        }

        public ToolItem AddTool(string id, string name, string summary, FileLocation? location = null)
        {
            EndStreaming();
            var item = new ToolItem(id, name, summary, location);
            _tools[id] = item;
            if (_steps is null)
            {
                _steps = new StepsItem();

                // The thinking that led to the first call is a step too.
                if (Items.Count > 0 && Items[Items.Count - 1] is ReasoningItem thought)
                {
                    Items.RemoveAt(Items.Count - 1);
                    _steps.Add(thought);
                }

                Items.Add(_steps);
            }

            _steps.Add(item);
            return item;
        }

        /// <summary>What a running tool call is doing now, e.g. the last call of a subagent.</summary>
        public void ReportTool(string id, string message)
        {
            if (_tools.TryGetValue(id, out var item)) item.Report(message);
        }

        /// <summary>Fills in the result of a tool call; a result without a shown call (blocked, unknown tool) gets its own line.</summary>
        public void CompleteTool(string id, string name, string output, bool isError, IReadOnlyList<DiffLine>? diff)
        {
            if (!_tools.TryGetValue(id, out var item)) item = AddTool(id, name, name);
            item.Complete(output, isError, diff);
        }

        /// <summary>The task ended (done, stopped, or an error): tool calls still marked running stop spinning, and the steps close.</summary>
        public void EndRun()
        {
            foreach (var tool in _tools.Values.Where(t => t.IsRunning)) tool.Stop();
            CloseSteps();
        }

        void CloseSteps()
        {
            if (_steps is null) return;
            _steps.IsOpen = false;
            _steps = null;
        }

        public void AddNotice(string text, NoticeLevel level = NoticeLevel.Info, string? actionText = null, Action? action = null)
        {
            EndStreaming();
            Add(new NoticeItem(text, level, actionText, action));
        }

        /// <summary>The MCP servers; those shown further up go, as they would show the same.</summary>
        public void AddMcpStatus(McpStatusItem item)
        {
            EndStreaming();
            foreach (var shown in Items.OfType<McpStatusItem>().ToList()) Items.Remove(shown);
            Add(item);
        }

        public void AddPermissions(PermissionsItem item)
        {
            EndStreaming();
            Items.Remove(item);
            Add(item);
        }

        public PermissionItem AddPermission(PermissionRequest request, Action<ApprovalDecision> answer)
        {
            EndStreaming();
            var item = new PermissionItem(request, answer);
            Add(item);
            PermissionAdded?.Invoke(item);
            return item;
        }

        public WorkPlaceItem AddChoice(SubagentOffer offer, Action<SubagentChoice> answer)
        {
            EndStreaming();
            var item = new WorkPlaceItem(offer, answer);
            Add(item);
            ChoiceAdded?.Invoke(item);
            return item;
        }

        public void AddFooter(bool isPlan, string text, bool problem)
        {
            EndStreaming();
            Add(new FooterItem(isPlan, text, problem));
        }

        public void AddDiff(string path, string stats, string diffText, ICommand? revert = null)
        {
            EndStreaming();
            Add(new DiffItem(path, stats, diffText, revert));
        }

        /// <summary>
        /// Adds a saved conversation: requests, answers, tool calls with their results, and markers for summaries.
        /// <paramref name="describe"/> gives the label of a tool call ("read src/A.cs"), <paramref name="locate"/> the file it opens.
        /// </summary>
        public void LoadHistory(IEnumerable<ChatMessage> history, Func<ToolCall, string> describe, Func<ToolCall, FileLocation?>? locate = null)
        {
            EndStreaming();
            IReadOnlyList<AttachedFile>? attached = null;
            foreach (var message in history)
            {
                switch (message.Role)
                {
                    case Roles.User when message.Kind == MessageKind.Attachment:
                        attached = Mentions.ReadMessage(message.Content); // sent just before its request
                        break;
                    case Roles.User when message.Kind == MessageKind.Normal:
                        AddUser(message.Content ?? "", isPlan: false);
                        if (attached is not null) SetAttachments(attached);
                        attached = null;
                        break;
                    case Roles.User when message.Kind == MessageKind.Summary:
                        AddNotice("Earlier messages were summarized to free context.");
                        break;
                    case Roles.Assistant:
                        if (!string.IsNullOrWhiteSpace(message.Reasoning))
                        {
                            AppendReasoning(message.Reasoning!);
                            EndStreaming();
                        }

                        if (!string.IsNullOrWhiteSpace(message.Content))
                        {
                            AppendText(message.Content!.Trim());
                            EndStreaming();
                        }

                        foreach (var call in message.ToolCalls ?? Array.Empty<ToolCall>()) AddTool(call.Id, call.Name, describe(call), locate?.Invoke(call));
                        break;
                    case Roles.Tool when message.ToolCallId is not null:
                        var output = message.Content ?? "";
                        CompleteTool(message.ToolCallId, message.ToolName ?? "tool", output, output.StartsWith("ERROR:", StringComparison.Ordinal), null);
                        break;
                }
            }

            EndStreaming();
            EndRun();
        }
    }
}
