using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NexaCoder.Core.Config;

namespace NexaCoder.Desktop.ViewModels
{
    /// <summary>Local settings only. A project reload is a separate, explicit action.</summary>
    internal sealed class GeneralSettingsWindow : Window
    {
        readonly Func<GeneralSettingsEditor> _open;

        readonly McpEntry[] _mcp;
        readonly Func<double> _zoom;
        readonly Func<bool> _sidebar;
        readonly Func<string> _editorChoice;
        readonly Action<double,bool,string> _saveUi;
        readonly Action<string> _raw;
        readonly bool _canReload;
        readonly Dictionary<string,(CheckBox Edit,Func<string> Read)> _values = new();
        readonly TextBlock _status = new() { TextWrapping=TextWrapping.Wrap, Margin=new Thickness(0,10,0,8) };
        readonly TextBlock _source = new() { TextWrapping=TextWrapping.Wrap, Margin=new Thickness(0,0,0,12) };
        readonly Button _reload;
        GeneralSettingsEditor _editor;
        ModelPresetRegistry? _registry;
        ModelPreset? _selected;
        bool _presetDirty;
        bool _suppressPreset;
        bool _saved;
        bool _bypassClosing;
        ListBox _presets = null!;
        StackPanel _presetForm = null!;
        Dictionary<string,TextBox> _presetBoxes = new();
        public TabControl Tabs { get; } = new();
        public bool Saved => _saved;
        public bool ReloadRequested { get; private set; }
        public McpEntry? McpRequested { get; private set; }

        public GeneralSettingsWindow(Func<GeneralSettingsEditor> open, Func<ModelPresetRegistry> openRegistry,
            IEnumerable<McpEntry> mcp, bool canReload, Func<double> zoom, Func<bool> sidebar, Func<string> editorChoice,
            Action<double,bool,string> saveUi, Action<string> raw)
        {
            _open=open; _mcp=mcp.ToArray(); _canReload=canReload;
            _zoom=zoom; _sidebar=sidebar; _editorChoice=editorChoice; _saveUi=saveUi; _raw=raw;
            _editor=open();
            try{_registry=openRegistry();}catch(InvalidDataException){_registry=null;}
            Title="NexaCoder Settings"; Width=1080; Height=760; MinWidth=700; MinHeight=480;
            WindowStartupLocation=WindowStartupLocation.CenterOwner; ShowInTaskbar=false;
            SetResourceReference(BackgroundProperty,"PanelBrush"); SetResourceReference(ForegroundProperty,"TextBrush");
            var layout=new DockPanel { Margin=new Thickness(18) };
            var header=new StackPanel();
            header.Children.Add(new TextBlock { Text="Settings",FontSize=24,FontWeight=FontWeights.SemiBold });
            header.Children.Add(new TextBlock { Text="Local client configuration • no server changes • save and reload are separate",Margin=new Thickness(0,4,0,10),TextWrapping=TextWrapping.Wrap });
            header.Children.Add(_source);
            DockPanel.SetDock(header,Dock.Top);layout.Children.Add(header);
            var footer=new WrapPanel { HorizontalAlignment=HorizontalAlignment.Right };
            footer.Children.Add(Button("Save settings",SaveSettings));
            _reload=Button("Reload project",Reload);_reload.IsEnabled=false; footer.Children.Add(_reload);
            footer.Children.Add(Button("Close",Close)); DockPanel.SetDock(footer,Dock.Bottom);layout.Children.Add(footer);
            DockPanel.SetDock(_status,Dock.Bottom);layout.Children.Add(_status);
            layout.Children.Add(Tabs);Content=layout;
            BuildTabs();
        }
        static TextBlock Label(string text) => new() { Text=text,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,3,0,5) };
        static Button Button(string title,Action action)
        {
            var b=new Button { Content=title,Padding=new Thickness(12,6,12,6), Margin=new Thickness(3),MinHeight=30 };
            b.Click+=(_,_)=>action();return b;
        }
        static TextBox Box(string name,string value,bool multiline=false)
        {
            var t=new TextBox { Text=value,Padding=new Thickness(6),MinHeight=30, Margin=new Thickness(0,3,0,4),
                AcceptsReturn=multiline,TextWrapping=multiline?TextWrapping.Wrap:TextWrapping.NoWrap };
            if(multiline){t.MinHeight=65;t.MaxHeight=170;t.VerticalScrollBarVisibility=ScrollBarVisibility.Auto;}
            AutomationProperties.SetName(t,name);return t;
        }
        static ScrollViewer Scroll(FrameworkElement e)=>new() { Content=e,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled };
        void Tab(string name,FrameworkElement body) => Tabs.Items.Add(new TabItem { Header=name,Content=body,Padding=new Thickness(8,4,8,4) });
        void Status(string text) => _status.Text=text;
        void Guard(Action work)
        {
            try{work();}
            catch(InvalidDataException ex){Status(ex.Message);}
            catch(Exception){Status("Could not complete that settings operation. Verify the selected file and access permissions.");}
        }
        bool Dirty()=>_values.Values.Any(v=>v.Edit.IsChecked==true)||_presetDirty;
        bool ConfirmDiscard()=>!Dirty()||MessageBox.Show(this,"Discard unsaved settings or model preset edits?","Unsaved changes",MessageBoxButton.YesNo,MessageBoxImage.Question)==MessageBoxResult.Yes;
        protected override void OnClosing(CancelEventArgs e)
        {
            if(!_bypassClosing&&!ConfirmDiscard()){e.Cancel=true;return;}
            base.OnClosing(e);
        }

        void BuildTabs(int selected=0)
        {
            _source.Text="Personal file: "+_editor.TargetPath+"   •   Existing raw YAML/JSON structure preserved; comments/format may change (backup).";
            _values.Clear();Tabs.Items.Clear();
            Tab("Models",BuildModels());
            Tab("Model roles",BuildFields("Model roles","Primary model, escalation, vision and subagent override. For unused roles, leave unset; use the role toggle to disable an existing alternate model."));
            Tab("Agent & reasoning",BuildFields("Agent & reasoning","Client profiles and model rules, reasoning, routing, skills, subagents, goal, recovery and verification."));
            Tab("Build & limits",BuildFields("Build & limits","Build/test command changes are not executed here. Resource limits apply on project reload."));
            Tab("MCP & integrations",BuildMcp());
            Tab("Permissions & network",BuildFields("Permissions & network","Changes affect only personal settings. Repository deny rules and company policy remain in force. Review any permission increase before saving."));
            Tab("UI & files",BuildUi());
            Tabs.SelectedIndex=selected;
        }

        FrameworkElement BuildFields(string name,string description)
        {
            var page=new StackPanel { Margin=new Thickness(12) };
            page.Children.Add(Label(description));
            page.Children.Add(Label("Tick Change for each field you want to write. Blank in a credential field explicitly clears it; use ${ENVIRONMENT_VARIABLE} for authentication. Hidden values are never copied into editors."));
            if(name=="Permissions & network")
                page.Children.Add(Label("Company policy (read-only): "+(string.IsNullOrWhiteSpace(CompanyPolicy.Current.Summary)?"No installed restriction file reported":CompanyPolicy.Current.Summary)));
            var groups=_editor.Fields.Where(f=>f.Tab==name).GroupBy(f=>f.Kind=="role"?f.Key:f.Key.Contains(".")?f.Key.Substring(0,f.Key.LastIndexOf('.')):"General").ToList();
            foreach(var group in groups)
            {
                var fields=new StackPanel { Margin=new Thickness(8) };
                foreach(var f in group)
                {
                    var row=new Grid { Margin=new Thickness(0,4,0,8) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(185) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
                    var edit=new CheckBox { Content=f.Kind=="role"?"Enable role":f.Key.Split('.').Last(),VerticalAlignment=VerticalAlignment.Top,Margin=new Thickness(0,7,5,0),ToolTip=f.Key };
                    AutomationProperties.SetName(edit,"Change "+f.Key);row.Children.Add(edit);
                    var valuePanel=new StackPanel();Grid.SetColumn(valuePanel,1);row.Children.Add(valuePanel);
                    var provenance=Label("Personal: "+f.Configured+"   |   Effective: "+f.Effective+"   |   Source: "+f.Source+(f.Shadowed?" (overridden)":""));
                    provenance.MaxHeight=100;provenance.ToolTip=provenance.Text;valuePanel.Children.Add(provenance);
                    string start=f.Kind.StartsWith("masked")||f.Credential||f.Configured.StartsWith("(")? "" : f.Configured;
                    if(start.Length==0 && !f.Kind.StartsWith("masked") && !f.Credential && !f.Effective.StartsWith("("))start=f.Effective;
                    Func<string> read;
                    Control value;
                    var options=Choices(f);
                    if(options!=null)
                    {
                        var combo=new ComboBox { ItemsSource=options,IsEditable=false,MinHeight=30,Margin=new Thickness(0,3,0,4) };
                        combo.SelectedItem=options.Contains(start)?start:options.FirstOrDefault();
                        value=combo;read=()=>combo.SelectedItem?.ToString()??"";
                    }
                    else
                    {
                        var box=Box(f.Key,start,f.Kind.EndsWith("Json")||f.Kind=="json");value=box;read=()=>box.Text;
                    }
                    value.IsEnabled=false;AutomationProperties.SetName(value,f.Key);
                    edit.Checked+=(_,_)=>value.IsEnabled=true;edit.Unchecked+=(_,_)=>value.IsEnabled=false;
                    valuePanel.Children.Add(value);
                    if(f.Credential)valuePanel.Children.Add(Label("Blank = clear; ${NAME} = environment reference"));
                    if(f.Kind=="role")valuePanel.Children.Add(Label("False disables role. True requires a model ID in that role."));
                    _values[f.Key]=(edit,read);fields.Children.Add(row);
                }
                page.Children.Add(new Expander { Header=group.Key,Content=fields,IsExpanded=group==groups.FirstOrDefault(),Margin=new Thickness(0,5,0,5) });
            }
            return Scroll(page);
        }
        static string[]? Choices(GeneralSettingsField f)
        {
            if(f.Kind=="effect")return new[]{"allow","ask","deny"};
            if(f.Kind=="bool"||f.Kind=="role")return new[]{"true","false"};
            if(f.Kind=="nullableBool")return new[]{"","true","false"};
            if(f.Key=="agent.profile")return new[]{"auto","small","full","gpt-oss"};
            if(f.Key.EndsWith(".toolMode"))return new[]{"native","text"};
            if(f.Key=="agent.thinking")return new[]{"always","adaptive"};
            if(f.Key=="agent.fileTaskContract")return new[]{"auto","on","off"};
            if(f.Key=="agent.router.reroute")return new[]{"turn","session"};
            if(f.Key=="agent.subagent.offer")return new[]{"ask","here","subagent"};
            if(f.Key=="web.search.provider")return new[]{"none","google","searxng","serper","brave","tavily","gemini"};
            return null;
        }

        FrameworkElement BuildModels()
        {
            var dock=new DockPanel { Margin=new Thickness(12) };
            if(_registry==null)
            {
                var error=new StackPanel();error.Children.Add(Label("The local model registry is invalid. Repair its raw JSON file, then reopen settings. Other settings remain available."));
                error.Children.Add(Button("Open raw model registry",()=>_raw(Path.Combine(NexaConfig.UserFolder,"models.json"))));return error;
            }
            var note=Label("Save a named local model, then explicitly use it as the default. This does not create, download, delete, or modify models on a server.");
            var summary=new StackPanel();summary.Children.Add(note);
            summary.Children.Add(Label("Effective model: "+_editor.Fields.First(f=>f.Key=="llm.model").Effective+"   |   Endpoint: "+_editor.Fields.First(f=>f.Key=="llm.baseUrl").Effective));
            DockPanel.SetDock(summary,Dock.Top);dock.Children.Add(summary);
            var left=new DockPanel { Width=250, Margin=new Thickness(0,0,12,0) };
            var actions=new WrapPanel();DockPanel.SetDock(actions,Dock.Bottom);left.Children.Add(actions);
            actions.Children.Add(Button("Add",()=>BeginPreset(null)));
            actions.Children.Add(Button("Duplicate",()=>{if(_selected!=null){var p=Copy(_selected);p.Name+=" copy";BeginPreset(p,true);}}));
            actions.Children.Add(Button("Remove",RemovePreset));
            _presets=new ListBox { DisplayMemberPath="Name",MinHeight=150 };
            _presets.SelectionChanged+=(_,_)=>{if(!_suppressPreset&&_presets.SelectedItem is ModelPreset p)BeginPreset(p);};
            left.Children.Add(_presets);
            DockPanel.SetDock(left,Dock.Left);dock.Children.Add(left);
            _presetForm=new StackPanel();dock.Children.Add(Scroll(_presetForm));
            RefreshPresets();RenderPreset(_selected);
            return dock;
        }
        static ModelPreset Copy(ModelPreset p)=>new() {Name=p.Name,Model=p.Model,BaseUrl=p.BaseUrl,Credential=p.Credential,Profile=p.Profile,ContextWindow=p.ContextWindow,MaxOutputTokens=p.MaxOutputTokens,Temperature=p.Temperature,TopP=p.TopP,TopK=p.TopK,RepetitionPenalty=p.RepetitionPenalty,Vision=p.Vision,ToolMode=p.ToolMode,ReasoningEffort=p.ReasoningEffort};
        void RefreshPresets()
        {
            _suppressPreset=true;_presets.ItemsSource=_registry!.Entries.ToArray();_presets.SelectedItem=_selected;_suppressPreset=false;
        }
        void BeginPreset(ModelPreset? preset,bool duplicate=false)
        {
            if(_presetDirty&&MessageBox.Show(this,"Discard unsaved model edits?","Model preset",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)
            {RefreshPresets();return;}
            _selected=duplicate?null:preset;_presetDirty=false;RenderPreset(preset);
        }
        void RenderPreset(ModelPreset? preset)
        {
            _presetForm.Children.Clear();_presetBoxes.Clear();
            var p=preset??new ModelPreset();
            _presetForm.Children.Add(new TextBlock { Text=preset==null?"New model preset":"Edit local model preset",FontSize=19,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,8) });
            _presetForm.Children.Add(Label("Credential references only; leaving the field blank means no key when this preset is activated."));
            void Field(string key,string label,object? value)
            {
                _presetForm.Children.Add(Label(label));var box=Box(label,Convert.ToString(value,CultureInfo.InvariantCulture)??"");
                box.TextChanged+=(_,_)=>_presetDirty=true;_presetBoxes[key]=box;_presetForm.Children.Add(box);
            }
            Field("Name","Display name",p.Name);Field("Model","Exact server model ID",p.Model);Field("BaseUrl","OpenAI-compatible endpoint (include /v1)",p.BaseUrl);
            Field("Credential","Authentication reference (blank or ${NAME})",p.Credential);Field("Profile","Client profile: auto / small / full / gpt-oss",p.Profile);
            Field("ContextWindow","Context window",p.ContextWindow);Field("MaxOutputTokens","Maximum output tokens",p.MaxOutputTokens);
            Field("Temperature","Temperature (blank = omit)",p.Temperature);Field("TopP","Top P",p.TopP);Field("TopK","Top K",p.TopK);
            Field("RepetitionPenalty","Repetition penalty",p.RepetitionPenalty);Field("Vision","Vision: blank / true / false",p.Vision);
            Field("ToolMode","Tool mode: native / text",p.ToolMode);Field("ReasoningEffort","Reasoning effort (optional)",p.ReasoningEffort);
            var buttons=new WrapPanel();buttons.Children.Add(Button("Save model preset",SavePreset));buttons.Children.Add(Button("Use saved model as default",ActivatePreset));_presetForm.Children.Add(buttons);
        }
        ModelPreset ReadPreset()
        {
            string S(string k)=>_presetBoxes[k].Text.Trim();
            double? D(string k)=>S(k).Length==0?null:double.Parse(S(k),CultureInfo.InvariantCulture);
            int? I(string k)=>S(k).Length==0?null:int.Parse(S(k),CultureInfo.InvariantCulture);
            return new ModelPreset {Name=S("Name"),Model=S("Model"),BaseUrl=S("BaseUrl"),Credential=S("Credential"),Profile=S("Profile"),
                ContextWindow=I("ContextWindow")??0,MaxOutputTokens=I("MaxOutputTokens")??0,Temperature=D("Temperature"),TopP=D("TopP"),TopK=I("TopK"),
                RepetitionPenalty=D("RepetitionPenalty"),Vision=S("Vision").Length==0?null:bool.Parse(S("Vision")),ToolMode=S("ToolMode"),ReasoningEffort=S("ReasoningEffort")};
        }
        void SavePreset()=>Guard(()=>
        {
            ModelPreset p;
            try{p=ReadPreset();}catch(FormatException){throw new InvalidDataException("Check the model's numeric and true/false fields.");}
            var models=_registry!.Entries.Where(x=>x!=_selected).Concat(new[]{p}).ToArray();
            _registry!.Save(models);_selected=p;_presetDirty=false;RefreshPresets();RenderPreset(p);
            Status("Model preset saved locally. Current model is unchanged until explicit activation and reload.");
        });
        void RemovePreset()=>Guard(()=>
        {
            if(_selected==null)return;
            if(MessageBox.Show(this,"Remove this local model preset? The server and current model are unchanged.","Remove preset",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
            _registry!.Save(_registry!.Entries.Where(x=>x!=_selected));_selected=null;_presetDirty=false;RefreshPresets();RenderPreset(null);Status("Local model preset removed.");
        });
        void ActivatePreset()=>Guard(()=>
        {
            if(_selected==null||_presetDirty){Status("Save the model preset first.");return;}
            if(_values.Values.Any(v=>v.Edit.IsChecked==true)){Status("Save or clear the other selected settings first.");return;}
            if(MessageBox.Show(this,"Apply the selected model, automatic model-specific profile and authentication reference to personal settings? Blank authentication clears the configured key. No server will be contacted until an explicit reload or subsequent use.","Use model",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
            if(_editor.Activate(_selected))_saved=true;
            _editor=_open();_reload.IsEnabled=_canReload&&_saved;BuildTabs();
            Status("Default model saved. Reload the project to use it.");
        });

        FrameworkElement BuildMcp()
        {
            var panel=new StackPanel { Margin=new Thickness(12) };
            panel.Children.Add(Label("Manage PLC, SECS, SVN, TestBench and configured MCP endpoints in the existing dedicated settings editor. Opening it does not start a server."));
            if(_mcp.Length==0)panel.Children.Add(Label("Open a project to see available MCP integrations. Advanced definitions can also be configured in the raw owner file."));
            foreach(var entry in _mcp)
            {
                var row=new DockPanel { Margin=new Thickness(0,5,0,5) };
                var b=Button("Open editor",()=>
                {
                    if(!ConfirmDiscard())return;
                    McpRequested=entry;_bypassClosing=true;Close();
                });
                DockPanel.SetDock(b,Dock.Right);row.Children.Add(b);
                row.Children.Add(Label(entry.Name+" • "+entry.SidebarState));panel.Children.Add(row);
            }
            return Scroll(panel);
        }

        FrameworkElement BuildUi()
        {
            var panel=new StackPanel { Margin=new Thickness(12) };
            panel.Children.Add(Label("Desktop preferences are saved separately from model and agent settings."));
            panel.Children.Add(Label("Text zoom (0.7 – 2.0)"));var zoom=Box("Text zoom",_zoom().ToString(CultureInfo.InvariantCulture));panel.Children.Add(zoom);
            var sidebar=new CheckBox { Content="Show sidebar",IsChecked=_sidebar(),Margin=new Thickness(0,8,0,8) };panel.Children.Add(sidebar);
            panel.Children.Add(Label("File editor (custom commands are configured explicitly via /editor)"));
            var options=new[]{"auto","vs","vs2019","vs2022","code","notepad++","system"};
            var combo=new ComboBox { ItemsSource=options,SelectedItem=options.Contains(_editorChoice())?_editorChoice():null,MinHeight=30 };
            AutomationProperties.SetName(combo,"File editor");panel.Children.Add(combo);
            panel.Children.Add(Button("Save desktop preferences",()=>Guard(()=>
            {
                if(!double.TryParse(zoom.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out var z)||double.IsNaN(z)||double.IsInfinity(z)||z<0.7||z>2)throw new InvalidDataException("Zoom must be between 0.7 and 2.");
                _saveUi(z,sidebar.IsChecked==true,combo.SelectedItem?.ToString()??"");
                Status("Desktop preferences saved independently.");
            })));
            panel.Children.Add(Label("Configuration layers and precedence"));panel.Children.Add(Label(_editor.Sources));
            panel.Children.Add(Button("Open raw personal config",()=>_raw(_editor.TargetPath)));
            panel.Children.Add(Button("Open raw application config",()=>_raw("")));
            if(File.Exists(_editor.ProjectPath))panel.Children.Add(Button("Open raw project config",()=>_raw(_editor.ProjectPath)));
            panel.Children.Add(Label("Advanced unknown fields are preserved by the structured editor. To edit them, open their owning file. Reopen this window afterwards; external changes are detected."));
            return Scroll(panel);
        }
        void SaveSettings()=>Guard(()=>
        {
            if(_presetDirty){Status("Save or discard the model preset edits first.");return;}
            var changes=_values.Where(p=>p.Value.Edit.IsChecked==true).ToDictionary(p=>p.Key,p=>p.Value.Read());
            if(changes.Count==0){Status("Select the fields you want to change first.");return;}
            if(MessageBox.Show(this,"Save selected personal configuration changes? Formatting/comments may be normalized and the original file will be backed up. The current session and MCP connections remain unchanged.","Save settings",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
            if(_editor.Save(changes))_saved=true;
            _editor=_open();var index=Tabs.SelectedIndex;_reload.IsEnabled=_canReload&&_saved;
            BuildTabs(index);Status("Configuration saved. Reload the project when ready.");
        });
        void Reload()
        {
            if(!ConfirmDiscard())return;
            if(MessageBox.Show(this,"Reload reopens the project and may stop/start configured MCP servers. Continue?","Reload project",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
            ReloadRequested=true;_bypassClosing=true;Close();
        }
    }
}
