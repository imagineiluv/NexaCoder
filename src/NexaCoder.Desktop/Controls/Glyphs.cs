using NexaCoder.Core.Tools;

namespace NexaCoder.Desktop.Controls
{
    /// <summary>
    /// The icons of the app: characters of the icon font that Windows brings (Segoe Fluent Icons on Windows 11, Segoe MDL2 Assets
    /// on Windows 10; the same codes in both), shown with the Icon style of Theme.xaml. The logo is a drawing in Theme.xaml, and
    /// Assets/nexacoder.ico is the program's icon.
    /// </summary>
    public static class Glyphs
    {
        public const string Add = "\uE710";
        public const string Agent = "\uE99A";
        public const string Attach = "\uE723";
        public const string Back = "\uE72B";
        public const string Build = "\uE90F";
        public const string Cancel = "\uE711";
        public const string Chat = "\uE8BD";
        public const string Check = "\uE73E";
        public const string Checklist = "\uE9D5";
        public const string Commands = "\uE8FD";
        public const string Compare = "\uE8AB";
        public const string Compress = "\uE92C";
        public const string Context = "\uE9D9";
        public const string Document = "\uE8A5";
        public const string Edit = "\uE70F";
        public const string Error = "\uEA39";
        public const string Flag = "\uE7C1";
        public const string Folder = "\uED25";
        public const string Help = "\uE897";
        public const string History = "\uE81C";
        public const string Info = "\uE946";
        public const string Length = "\uE8CB";
        public const string Library = "\uE8F1";
        public const string Model = "\uE950";
        public const string NewFolder = "\uE8F4";
        public const string Open = "\uE8A7";
        public const string Picture = "\uE91B";
        public const string Pin = "\uE840";
        public const string Plug = "\uE74C";
        public const string Power = "\uE7E8";
        public const string Redo = "\uE7A6";
        public const string Refresh = "\uE72C";
        public const string Search = "\uE721";
        public const string Send = "\uE724";
        public const string Database = "\uEDA2";
        public const string Settings = "\uE713";
        public const string Shield = "\uEA18";
        public const string Sidebar = "\uE90C";
        public const string Skill = "\uE7BE";
        public const string Stop = "\uE71A";
        public const string Subagent = "\uE716";
        public const string Terminal = "\uE756";
        public const string TextSize = "\uE8D2";
        public const string Tools = "\uEC7A";
        public const string Undo = "\uE7A7";
        public const string Warning = "\uE7BA";
        public const string Web = "\uE774";
        public const string Screen = "\uE7F4";

        /// <summary>A tool call in the conversation.</summary>
        public static string ForTool(string name) => ToolRegistry.CanonicalName(name) switch
        {
            "read" or "outline" => Document,
            "glob" or "grep" or "find_symbol" or "find_references" => Search,
            "compare_projects" or "changes" => Compare,
            "edit" or "write" or "replace_symbol" or "rename_symbol" or "move_symbol" => Edit,
            "run_command" => Terminal,
            "sqlite_query" or "sqlite_execute" => Database,
            "build" => Build,
            "test" => Checklist,
            "todo_write" => Commands,
            "web_fetch" or "web_search" => Web,
            "screen_windows" or "screen_read" or "screen_table" or "screen_look" or "screen_act" => Screen,
            "wiki_read" or "wiki_search" => Library,
            "remember" => Pin,
            "subagent" => Subagent,
            _ => Plug,
        };

        /// <summary>A command of the palette and of the list after '/'; <see cref="Commands"/> for one without its own icon.</summary>
        public static string ForCommand(string name) => name.Split(' ')[0] switch
        {
            "/new" => Add,
            "/sessions" => History,
            "/undo" or "/revert" => Undo,
            "/redo" => Redo,
            "/plan" => Search,
            "/build" => Build,
            "/compact" => Compress,
            "/init" or "/changes" => Document,
            "/remember" or "/memory" => Pin,
            "/skills" => Skill,
            "/diff" => Compare,
            "/auto" or "/permissions" => Shield,
            "/web" => Web,
            "/computer" => Screen,
            "/model" => Model,
            "/output" => Length,
            "/open" => Folder,
            "/add-dir" => NewFolder,
            "/attach" => Attach,
            "/editor" => Edit,
            "/settings" => Settings,
            "/reload" => Refresh,
            "/status" => Info,
            "/mcp" => Plug,
            "/tools" => Tools,
            "/goal" => Flag,
            "/agent" => Subagent,
            "/help" => Help,
            "/exit" => Power,
            _ => Commands,
        };
    }
}
