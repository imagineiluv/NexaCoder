using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using NexaCoder.Core.Config;
using NexaCoder.Tools.Hosting;

namespace NexaCoder.Desktop.ViewModels
{
    public sealed partial class MainViewModel
    {
        public void OpenGeneralSettings()
        {
            if (BusyGuard()) return;
            try
            {
                var root = _root ?? AppDomain.CurrentDomain.BaseDirectory;
                var window = new GeneralSettingsWindow(
                    () => GeneralSettingsEditor.Open(root,AppHost.AppConfigPath), () => ModelPresetRegistry.Open(),
                    McpServers, HasFolder, () => Zoom, () => ShowSidebar, () => _settings.Editor,
                    (zoom, sidebar, editor) =>
                    {
                        Zoom = zoom; ShowSidebar = sidebar;
                        if (!string.IsNullOrWhiteSpace(editor)) { _settings.Editor = editor; _settings.Save(_settingsPath); }
                    }, OpenRawSettings);
                if(Application.Current?.MainWindow is { IsLoaded:true } owner)window.Owner=owner;
                window.ShowDialog();
                if(window.Saved)Feed.AddNotice("Personal settings saved. Current session unchanged until explicit reload.",NoticeLevel.Success);
                if(window.McpRequested is { } entry)OpenMcpSettings(entry);
                else if(window.ReloadRequested)RunSafely(ReloadAsync);
            }
            catch(InvalidDataException ex){Feed.AddNotice("Settings: "+ex.Message+" Use /settings raw personal to repair the owner file.",NoticeLevel.Error);}
            catch(Exception){Feed.AddNotice("Could not open detailed settings. Check the owning JSON/YAML file.",NoticeLevel.Error);}
        }
        void OpenRawSettings(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                path=NexaConfig.ExistingFile(AppHost.AppConfigPath);
                if(!File.Exists(path)){OpenSettingsFile();return;}
            }
            try
            {
                if (!NexaCoder.Core.Files.PathUtil.IsSafePath(path)) throw new InvalidDataException("Unsafe path.");
                if (!File.Exists(path))
                {
                    if(MessageBox.Show("Create the personal JSON settings file?","Open raw config",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using(var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    {var bytes=System.Text.Encoding.UTF8.GetBytes("{}");stream.Write(bytes,0,bytes.Length);}
                }
                // Notepad opens only the selected local file; never render its credentials in app output.
                Process.Start(new ProcessStartInfo("notepad.exe","\""+path+"\""){UseShellExecute=false});
            }
            catch(Exception){Feed.AddNotice("Could not open the personal settings file.",NoticeLevel.Error);}
        }
    }
}
